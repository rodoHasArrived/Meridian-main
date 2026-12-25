using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.PortfolioRecords.FundAccounts;

/// <summary>Preserves statement lineage before either storage implementation accepts a batch.</summary>
internal static class FundAccountStatementValidation
{
    internal static void Validate(IngestCustodianStatementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request.Lines);
        if (request.BatchId == Guid.Empty || request.AccountId == Guid.Empty || request.AsOfDate == default)
            throw new ArgumentException("Custodian statements require account, batch and date identities.");
        if (request.Authority is { } authority && (authority.Revision <= 0
            || string.IsNullOrWhiteSpace(authority.SourceEvidenceId)
            || string.IsNullOrWhiteSpace(authority.SourceContentSha256)
            || authority.SourceContentSha256.Length != 64 || authority.SourceContentSha256.Any(c => !Uri.IsHexDigit(c))
            || authority.SupersedesBatchId == request.BatchId))
            throw new ArgumentException("Custodian statement authority requires positive revision and retained source evidence/hash.");
        var identities = new HashSet<Guid>();
        foreach (var line in request.Lines)
        {
            if (line is null || line.AccountId != request.AccountId || line.BatchId != request.BatchId
                || line.AsOfDate != request.AsOfDate)
            {
                throw new ArgumentException(
                    "Every custodian statement line must belong to the requested account, batch, and as-of date.",
                    nameof(request.Lines));
            }
            if (line.LineId == Guid.Empty || !identities.Add(line.LineId))
                throw new ArgumentException("Custodian statement line identities must be nonempty and unique.");
            if (line.Bond is { } bond)
            {
                if (line.SecurityId is null || line.SecurityId == Guid.Empty)
                    throw new ArgumentException("A normalized bond holding requires resolved Security Master identity.");
                var normalized = BondHoldingNormalization.Calculate(bond, line.Currency);
                if (Meridian.Contracts.Ledger.LedgerCurrencyRounding.RoundCurrency(line.MarketValue, line.Currency)
                    != Meridian.Contracts.Ledger.LedgerCurrencyRounding.RoundCurrency(normalized.Dirty, line.Currency))
                    throw new ArgumentException("Bond holding market value must use dirty cash value.");
            }
        }
    }

    internal static void Validate(IngestBankStatementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request.Lines);
        if (request.StatementRevision <= 0)
        {
            throw new ArgumentException("A bank statement revision must be positive.", nameof(request.StatementRevision));
        }

        // Authority selectors only see retained lines. An empty higher revision would keep its batch
        // header but leave the lower revision's cash flows and closing balance authoritative.
        if (request.Lines.Count == 0 && request.RemovedFeedLineIds is not { Count: > 0 })
        {
            throw new ArgumentException("A bank statement revision must contain at least one line.", nameof(request.Lines));
        }

        var sequences = new HashSet<int>();
        var lineIds = new HashSet<Guid>();
        var index = 0;
        foreach (var line in request.Lines)
        {
            if (line is null || line.AccountId != request.AccountId || line.BatchId != request.BatchId)
            {
                throw new ArgumentException(
                    "Every bank statement line must belong to the requested account and batch.",
                    nameof(request.Lines));
            }

            // The columns hold six decimals. PostgreSQL would round a finer amount without a warning.
            if (!BankStatementLineDto.CanRetainAmount(line.Amount)
                || line.ClosingBalance is { } closingBalance && !BankStatementLineDto.CanRetainAmount(closingBalance))
            {
                throw new ArgumentException(
                    "A bank statement amount or closing balance is too large or has more than six decimal places.",
                    nameof(request.Lines));
            }

            var sequence = line.LineSequence ?? index + 1;
            if (sequence <= 0 || !sequences.Add(sequence) || !lineIds.Add(line.LineId))
            {
                throw new ArgumentException("Bank statement lines require unique identities and positive, unique source sequences.", nameof(request.Lines));
            }
            index++;
        }
        if (request.RemovedFeedLineIds is { } removals && (!request.IsTransactionFeed
            || request.AccountId == Guid.Empty || request.BatchId == Guid.Empty || string.IsNullOrWhiteSpace(request.BankName)
            || removals.Any(id => id == Guid.Empty || !lineIds.Add(id))))
            throw new ArgumentException("A feed delivery requires scoped and disjoint transaction and removal identities.");
    }

    internal static bool StatesMinorUnit(IngestBankStatementRequest request) =>
        request.Lines.Any(static line => !ProviderCurrencyCodes.TryNormalizeMajorUnit(line.Currency, out _, out _));

    /// <summary>
    /// Refuses a line stated in a minor unit. Readers compare currencies without regard to case, so a
    /// <c>GBp</c> line would count as pounds. An unchanged line that is already retained can be sent again.
    /// </summary>
    internal static void RequireMajorUnits(IngestBankStatementRequest request, IReadOnlyCollection<BankStatementLineDto> retained)
    {
        foreach (var line in request.Lines)
        {
            if (!retained.Any(kept => kept.LineId == line.LineId && kept.BatchId == line.BatchId
                    && kept.Currency == line.Currency && kept.Amount == line.Amount && kept.ClosingBalance == line.ClosingBalance))
                RequireMajorUnit(line.Currency, nameof(request.Lines));
        }
    }

    internal static string RequireMajorUnit(string currency, string parameter) =>
        ProviderCurrencyCodes.TryNormalizeMajorUnit(currency, out _, out var refusal)
            ? currency
            : throw new ArgumentException(refusal, parameter);

    internal static BankFeedDeliveryReceiptDto? FeedReceipt(IngestBankStatementRequest request)
    {
        if (request.RemovedFeedLineIds is not { } removals)
            return null;

        var removedIds = removals.Order().ToArray();
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            request.AccountId,
            request.BatchId,
            request.BankName,
            request.StatementDate,
            request.StatementRevision,
            request.Lines,
            Removed = removedIds
        });
        return new BankFeedDeliveryReceiptDto(Sha256Digest.Compute(bytes), removedIds);
    }

    internal static IReadOnlyList<BankStatementLineDto> RetainAuthority(IngestBankStatementRequest request) =>
        request.Lines.Select((line, index) => line with
        {
            LineSequence = line.LineSequence ?? index + 1,
            StatementRevision = request.StatementRevision,
            StatementAsOfDate = request.StatementDate,
            IsTransactionFeed = request.IsTransactionFeed ? true : null
        }).ToArray();
}
