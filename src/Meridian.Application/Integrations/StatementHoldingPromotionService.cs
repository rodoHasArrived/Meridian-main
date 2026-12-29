using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.Accounts;

namespace Meridian.Application.Integrations;

/// <summary>The reviewed statement or account changed, so the operator has to review it again.</summary>
public sealed class StatementHoldingReviewException(string message) : InvalidOperationException(message);

/// <summary>
/// Turns one reviewed statement import into the account's positions and balance. It never changes a lot,
/// a journal or an accounting period.
/// </summary>
public sealed class StatementHoldingPromotionService(
    StatementHoldingEvidenceReader evidence,
    IAccountQueryService accounts,
    IAccountManagementService management,
    TimeProvider? timeProvider = null)
{
    private const string SourceFormat = "accepted-statement-holdings-v1";
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // Both writes and their checks run one at a time, so two accepts cannot both see "no balance yet".
    private readonly SemaphoreSlim _accept = new(1, 1);

    /// <summary>Returns null when the import is not retained for this account.</summary>
    public async Task<StatementHoldingPromotionDto?> PreviewAsync(
        string runId, Guid accountId, string actor, CancellationToken ct = default)
        => (await ReviewAsync(runId, accountId, actor, ct).ConfigureAwait(false))?.View;

    /// <summary>
    /// Writes the position lines, then the balance. Both identities come from the import, so repeating
    /// an interrupted accept completes the pair and never adds a second one. <paramref name="ownsSource"/>
    /// confirms that the account still belongs to the institution and account number of the import.
    /// </summary>
    public async Task<StatementHoldingPromotionDto?> AcceptAsync(
        string runId, Guid accountId, string reviewToken, string actor,
        Func<CanonicalStatementImport, Task<bool>> ownsSource, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentNullException.ThrowIfNull(ownsSource);
        await _accept.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await ReviewAsync(runId, accountId, actor, ct).ConfigureAwait(false) is not { } review)
                return null;
            if (!await ownsSource(review.Evidence.Import).ConfigureAwait(false))
                throw new UnauthorizedAccessException("The statement source does not belong to this account.");
            var view = review.View;
            if (view.Status == StatementHoldingPromotionStatus.Accepted)
                return view;
            if (view.Status == StatementHoldingPromotionStatus.Refused)
                throw new StatementHoldingReviewException(string.Join(" ", view.Refusals));
            if (!string.Equals(view.ReviewToken, reviewToken, StringComparison.Ordinal))
                throw new StatementHoldingReviewException("The statement or the account balance changed after this review. Review it again before accepting.");

            var import = review.Evidence.Import;
            var asOf = view.AsOfDate!.Value;
            if (view.Status == StatementHoldingPromotionStatus.Ready)
            {
                await management.IngestCustodianStatementAsync(new(review.BatchId, accountId, asOf,
                    import.SourceInstitution, SourceFormat, null,
                    [.. view.Positions.Select((position, index) => new CustodianPositionLineDto(
                        Identity(import.ImportId, accountId, FormattableString.Invariant($"line/{index}")), review.BatchId,
                        accountId, asOf, position.Symbol, review.IdentifierTypes[index], position.Quantity, position.MarketValue,
                        view.Currency, position.Name, position.AssetClass, position.Quantity < 0m,
                        ContractMultiplier: position.ContractMultiplier, AccruedInterest: position.AccruedInterest))],
                    actor,
                    Authority: new(review.Prior is { } prior ? prior.Revision + 1 : 1, StatementBalanceSource.EvidenceFor(import.ImportId),
                        import.SourceFileHash, SupersedesBatchId: review.Prior?.BatchId)), ct).ConfigureAwait(false);
            }

            await management.RecordBalanceSnapshotAsync(new(accountId, asOf, view.Currency, view.Cash!.Value,
                StatementBalanceSource.For(review.Evidence.Artifact.ConnectorId), actor,
                SecuritiesMarketValue: view.Securities, AccruedInterest: view.AccruedInterest, ExternalReference: import.ImportId), ct).ConfigureAwait(false);
            return (await ReviewAsync(runId, accountId, actor, ct).ConfigureAwait(false))?.View;
        }
        finally
        {
            _accept.Release();
        }
    }

    private async Task<Review?> ReviewAsync(string runId, Guid accountId, string actor, CancellationToken ct)
    {
        if (await evidence.ReadAsync(runId, ct).ConfigureAwait(false) is not { } read
            || !Guid.TryParse(read.Import.FundAccountId, out var owner) || owner != accountId
            || await accounts.GetAccountAsync(accountId, ct).ConfigureAwait(false) is not { } account)
            return null;

        var import = read.Import;
        var statement = Read(read, account, DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime));
        var latest = await accounts.GetLatestBalanceSnapshotAsync(accountId, ct).ConfigureAwait(false);
        var batchId = Identity(import.ImportId, accountId, "batch");
        PriorStatement? prior = null;
        CustodianStatementBatchDto? ownBatch = null;
        AccountBalanceSnapshotDto? ownBalance = null;
        if (statement.AsOf is { } asOf)
        {
            var source = StatementBalanceSource.For(read.Artifact.ConnectorId);
            ownBalance = (await accounts.GetBalanceTimelineAsync(accountId, asOf, asOf, ct).ConfigureAwait(false))
                .FirstOrDefault(row => row.Source == source && row.ExternalReference == import.ImportId);
            var retained = (await accounts.GetCustodianSnapshotAsync(accountId, asOf, ct: ct).ConfigureAwait(false))?.Batch;
            if (retained?.BatchId == batchId)
                ownBatch = retained;
            else if (retained?.AsOfDate == asOf)
                prior = new(retained.BatchId, retained.Authority!.Revision);
        }

        // A newer statement for the same date can supersede the lines; the retained balance still proves
        // that this one was accepted.
        var status = ownBalance is not null ? StatementHoldingPromotionStatus.Accepted
            : statement.Refusals.Count > 0 ? StatementHoldingPromotionStatus.Refused
            : ownBatch is not null ? StatementHoldingPromotionStatus.Unfinished
            : StatementHoldingPromotionStatus.Ready;
        var current = latest is null ? null : new StatementHoldingCurrentBalanceDto(latest.AsOfDate, latest.Source, latest.Currency,
            latest.CashBalance + (latest.SecuritiesMarketValue ?? 0m) + (latest.AccruedInterest ?? 0m) + (latest.PendingSettlement ?? 0m));
        var total = statement.Cash + statement.Securities + (statement.Accrued ?? 0m);
        var becomesCurrent = status is StatementHoldingPromotionStatus.Ready or StatementHoldingPromotionStatus.Unfinished
            && (latest is null || statement.AsOf >= latest.AsOfDate);
        var cautions = new List<string>(statement.Cautions);
        if (latest is not null && status is StatementHoldingPromotionStatus.Ready or StatementHoldingPromotionStatus.Unfinished)
        {
            if (latest.AsOfDate > statement.AsOf)
                cautions.Add("The account already has a newer balance, so this statement adds history and does not change the current total.");
            else if (latest.AsOfDate == statement.AsOf)
                cautions.Add("The account already has a balance for this date. Accepting replaces it as the current balance; the earlier one is kept.");
        }
        if (prior is not null && status == StatementHoldingPromotionStatus.Ready)
            cautions.Add("Another statement was already accepted for this date. Accepting replaces its positions; the earlier ones are kept.");

        var acceptedBy = ownBatch?.LoadedBy;
        var reviewer = status == StatementHoldingPromotionStatus.Accepted ? acceptedBy : actor;
        var view = new StatementHoldingPromotionDto(
            import.ImportId, accountId, account.DisplayName, status, account.BaseCurrency, statement.AsOf,
            statement.Cash, statement.Securities, total, statement.Equity, statement.Positions,
            status == StatementHoldingPromotionStatus.Accepted ? [] : statement.Refusals, cautions, current,
            becomesCurrent && total.HasValue && (current is null || SameCurrency(current.Currency, account.BaseCurrency))
                ? total - (current?.Total ?? 0m) : null,
            becomesCurrent, Attest(reviewer, import.ImportedBy),
            status is StatementHoldingPromotionStatus.Ready or StatementHoldingPromotionStatus.Unfinished
                ? Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
                {
                    accountId,
                    import.ImportId,
                    import.SourceFileHash,
                    import.CanonicalArtifactHash,
                    account.BaseCurrency,
                    statement.AsOf,
                    statement.Cash,
                    statement.Positions,
                    statement.Accrued,
                    Current = latest?.SnapshotId,
                    Prior = prior?.BatchId ?? ownBatch?.Authority?.SupersedesBatchId
                })) : null,
            status == StatementHoldingPromotionStatus.Accepted ? acceptedBy : null, ownBalance?.RecordedAt)
        {
            AccruedInterest = statement.Accrued
        };
        return new Review(view, read, batchId, prior, statement.IdentifierTypes);
    }

    private static StatementReading Read(StatementHoldingEvidence read, AccountSummaryDto account, DateOnly today)
    {
        var import = read.Import;
        var refusals = new List<string>();
        var cautions = new List<string>();
        if (read.IncompleteReason is { } gap)
            refusals.Add(gap);
        if (account.AccountType == AccountTypeDto.Bank)
            refusals.Add("Bank statements have their own import; this step is for accounts that hold securities.");

        var positions = read.Records.Where(static row => row.Kind == StatementRecordKind.Position).ToArray();
        // A zero in another currency adds nothing, and some reports list one for every currency ever held.
        var cash = read.Records.Where(row => row.Kind == StatementRecordKind.CashBalance
            && (row.CashAmount != 0m || SameCurrency(row.Currency, account.BaseCurrency))).ToArray();
        var rows = positions.Concat(cash).ToArray();

        if (rows.Any(row => !Same(row.Account, import.ExternalAccountId)))
            refusals.Add("The statement names a different account from the one it was imported for.");
        if (rows.Any(row => !SameCurrency(row.Currency, account.BaseCurrency)))
            refusals.Add($"The statement holds a currency other than {account.BaseCurrency}. Amounts are not converted, so accounts with several currencies are not supported yet.");
        if (cash.Length == 0)
            refusals.Add("The statement gives no closing cash balance. Include the cash report when you export it.");
        else if (cash.Length > 1)
            refusals.Add("The statement gives more than one cash balance, so the closing one is unclear.");

        var dates = rows.Select(static row => row.TradeDate).Distinct().ToArray();
        DateOnly? asOf = dates.Length == 1 ? dates[0] : null;
        if (dates.Length > 1)
            refusals.Add("The cash and positions are dated on different days, so they do not describe one balance.");
        else if (asOf < import.StatementPeriodStart || asOf > import.StatementPeriodEnd || asOf > today)
            refusals.Add($"The balances are dated {asOf:yyyy-MM-dd}, which is outside the statement period or in the future.");

        var holdings = positions.Select(row => StatementHoldingValuation.Read(row, asOf))
            .OrderBy(static holding => holding.Identifier, StringComparer.OrdinalIgnoreCase).ToArray();
        if (holdings.GroupBy(static holding => holding.Identifier, StringComparer.OrdinalIgnoreCase).FirstOrDefault(static group => group.Count() > 1) is { } repeated)
            refusals.Add($"{repeated.Key} is listed more than once, so it may be counted twice. Export positions as a summary, without tax lots.");
        if (positions.FirstOrDefault(static row => Math.Sign(row.Quantity) * Math.Sign(row.CashAmount) < 0
            || row.Quantity == 0m && row.CashAmount != 0m) is { } contradictory)
            refusals.Add($"The quantity and value of {contradictory.Symbol} contradict each other.");

        // Connectors report a missing equity as zero, so zero is read as "not stated".
        var equity = (read.Artifact.AccountSnapshots ?? [])
            .Where(snapshot => Same(snapshot.AccountId, import.ExternalAccountId) && snapshot.Equity != 0m
                && SameCurrency(snapshot.Currency, account.BaseCurrency))
            .Select(static snapshot => (decimal?)snapshot.Equity).FirstOrDefault();
        var securities = holdings.Sum(static holding => holding.Value);
        decimal? accrued = holdings.Any(static holding => holding.AccruedInterest is not null)
            ? holdings.Sum(static holding => holding.AccruedInterest ?? 0m) : null;
        // Each row can be rounded by up to a cent.
        bool AddsUp(decimal interest) => equity is { } stated && cash.Length == 1
            && Math.Abs(cash[0].CashAmount + securities + interest - stated)
                <= 0.01m * (rows.Length + holdings.Count(static holding => holding.AccruedInterest is not null));
        var adds = AddsUp(accrued ?? 0m);
        if (!adds && accrued is not null && AddsUp(0m))
        {
            adds = true;
            cautions.Add($"The account value on the statement does not add {accrued:#,##0.00} {account.BaseCurrency} of accrued interest separately, so it is not counted here either.");
            accrued = null;
            holdings = [.. holdings.Select(static holding => holding with { AccruedInterest = null })];
        }
        if (equity is not null && cash.Length == 1 && !adds)
            refusals.Add("The cash and positions do not add up to the account value the statement gives. It may include accrued income or holdings that were not exported.");
        foreach (var holding in holdings)
        {
            // Parts that add up to the stated account value settle a value that its price does not explain.
            if (holding.Problem is { } problem)
                (adds && !Unsupported(holding) ? cautions : refusals).Add(problem);
            else if (!adds && holding.AccruedBasisUnknown)
                refusals.Add($"{holding.Name ?? holding.Identifier}: the statement does not show whether its value includes the accrued interest, so it could be counted twice.");
            if (holding.Caution is { } caution)
                cautions.Add(caution);
        }
        if (!adds)
        {
            if (positions.FirstOrDefault(static row => row.Quantity != 0m && row.CashAmount == 0m) is { } unvalued)
                refusals.Add($"{unvalued.Symbol} has no market value, and the statement gives no account value that shows it is worth nothing.");
            if (positions.Length == 0)
                refusals.Add("The statement lists no positions, and gives no account value that shows there are none. Include open positions when you export it.");
        }
        if (equity is null)
            cautions.Add("The statement gives no account value, so the total could not be checked against one.");

        return new StatementReading(asOf, cash.Length == 1 ? cash[0].CashAmount : null,
            positions.Length > 0 || adds ? securities : null, accrued, equity,
            [.. holdings.Select(static holding => new StatementHoldingPositionDto(holding.Identifier, holding.Quantity, holding.Value,
                holding.Name, holding.AssetClass, holding.ContractMultiplier, holding.AccruedInterest))],
            [.. holdings.Select(static holding => holding.IdentifierType)], refusals, cautions);
    }

    private static bool Unsupported(StatementHolding holding)
        => holding.AssetClass is SecurityAssetClassNames.Future or SecurityAssetClassNames.Cfd;

    private static string Attest(string? reviewer, string importedBy)
        => reviewer is null ? "The reviewer of this statement is not shown because a newer statement replaced its positions."
            : Same(reviewer, importedBy) ? "Self-attested: the person who imported the statement also accepts it. Not independently reviewed."
            : "Accepted by a different user from the one who imported it.";

    private static Guid Identity(string importId, Guid accountId, string part)
        => new(Sha256Digest.ComputeBytesUtf8($"statement-holdings/{accountId:D}/{importId}/{part}").AsSpan(0, 16));

    private static bool Same(string? left, string? right)
        => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SameCurrency(string? left, string? right) => !string.IsNullOrWhiteSpace(left) && Same(left, right);

    private sealed record PriorStatement(Guid BatchId, int Revision);

    private sealed record Review(StatementHoldingPromotionDto View, StatementHoldingEvidence Evidence, Guid BatchId, PriorStatement? Prior,
        IReadOnlyList<string> IdentifierTypes);

    private sealed record StatementReading(
        DateOnly? AsOf, decimal? Cash, decimal? Securities, decimal? Accrued, decimal? Equity,
        IReadOnlyList<StatementHoldingPositionDto> Positions, IReadOnlyList<string> IdentifierTypes, IReadOnlyList<string> Refusals, IReadOnlyList<string> Cautions);
}
