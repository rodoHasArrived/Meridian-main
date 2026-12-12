using System.Text.Json;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Application.SecurityMaster.Valuation;

/// <summary>Reads original native posted lines. No balance, attribution or accounting policy is manufactured.</summary>
internal static partial class AssetPositionValuationAccounting
{
    internal sealed record Balance(decimal? Principal, decimal? Accrued,
        IReadOnlyList<AssetValuationAccountingContributionDto> Contributions,
        IReadOnlyList<AssetPositionMarketValuationBlockerDto> Blockers, JsonElement? Evidence = null);
    private sealed record ScopedLine(LedgerJournalEntryRecord Journal, LedgerEntry Line, string Component);

    public static async Task<Balance> ReadAsync(ILedgerJournalStore? ledger,
        IBondIncomePreparationEvidenceStore? incomeEvidence, AccountCashForecastScopeDto? owner,
        AssetPositionMarketValuationRequest request, LedgerBookDto book, PositionEconomicStateDto state,
        SecurityDetailDto security, DateOnly accrualStart, DateOnly accrualEnd, CancellationToken ct)
    {
        var blockers = new List<AssetPositionMarketValuationBlockerDto>();
        var contributions = new List<AssetValuationAccountingContributionDto>();
        var rows = new List<ScopedLine>();
        decimal? principal = null, accrued = null;
        var invalid = new HashSet<string>(StringComparer.Ordinal);
        JsonElement? evidence = null;
        void Block(string code, string reason, string metric = "UnrealizedPnl") => blockers.Add(new(code, reason, metric));
        Balance Result() => new(principal, accrued, contributions, blockers, evidence);
        if (ledger is null)
        { Block("PostedBalancesUnavailable", "Configure the canonical ledger read service; projection carrying amounts alone do not prove posted balances."); return Result(); }
        try
        {
            var authoritative = await ledger.GetLedgerBookAsync(request.LedgerBookId, ct).ConfigureAwait(false);
            if (authoritative is null || authoritative.LedgerBookId != book.LedgerBookId
                || authoritative.FundProfileId != book.FundProfileId || authoritative.FundStructureNodeId != book.FundStructureNodeId
                || authoritative.FundStructureNodeKind != book.FundStructureNodeKind || authoritative.BaseCurrency != book.BaseCurrency
                || authoritative.AccountingBasis != book.AccountingBasis || authoritative.AccountingPolicyId != book.AccountingPolicyId
                || authoritative.AccountingPolicyVersion != book.AccountingPolicyVersion)
            { Block("PostedBookMismatch", "Reload the authoritative book; the ledger's owner, currency or accounting policy differs from this valuation scope."); return Result(); }
            // Query a whole scoped book. Filtering to position here would hide unattributed legacy
            // lines for the same instrument/account and silently overstate balance completeness.
            var journals = await ledger.QueryAsync(new(LedgerBookId: request.LedgerBookId,
                EffectiveTo: request.ValuationDate), ct).ConfigureAwait(false);
            IReadOnlyList<LedgerTaxLotRecord> retainedLots = [];
            try
            {
                retainedLots = await ledger.ListOpenTaxLotsByAssetScopeAsync(book.LedgerBookId,
                    request.SecurityId, request.PositionId, request.ValuationDate, ct).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            { Block("CanonicalLotsUnavailable", "Canonical historical lot reads are required to identify original carrying accounts and prove complete face coverage."); }
            var principalNames = new HashSet<string>(StringComparer.Ordinal) { LedgerAccounts.SecuritiesAccountName };
            foreach (var lot in retainedLots.Where(lot => lot.SecurityId == request.SecurityId
                && lot.BookPositionId == request.PositionId && lot.LedgerBookId == book.LedgerBookId
                && string.Equals(lot.Account.FinancialAccountId, request.AccountId, StringComparison.OrdinalIgnoreCase)))
                principalNames.Add(lot.Account.Name);
            var accruedNames = new HashSet<string>(StringComparer.Ordinal) { LedgerAccounts.AccruedInterestReceivableAccountName };
            // Names belong to original native postings, not today's mutable chart. Learn every
            // retained coupon mapping first so earlier unproved/manual legs under that name cannot hide.
            if (incomeEvidence is not null && owner is not null && ledger is IBondCouponRecognitionStore receipts)
                foreach (var journal in journals.Where(journal => journal.Entry.Metadata.EffectiveDate <= request.ValuationDate
                    && journal.Entry.Lines.Any(line => line.Dimensions?.PositionId == request.PositionId)))
                {
                    try
                    {
                        var sources = journal.Entry.Metadata.EvidenceReferences.Where(source => source.SourceSystem == "Meridian.BondCouponRecognition").ToArray();
                        if (sources.Length != 1 || journal.SourceEventId is not { } eventId || sources[0].EvidenceVersion is not > 0)
                            continue;
                        var artifact = await incomeEvidence.ReadVerifiedAsync(ToRetained(sources[0]), owner, journal.PeriodId,
                            eventId, sources[0].EvidenceVersion!.Value, ct).ConfigureAwait(false);
                        if (artifact.CouponRecognition is not { } instruction || instruction.Scope != owner
                            || instruction.IncomeInstruction.ExpectedLot.SecurityId != request.SecurityId
                            || instruction.IncomeInstruction.ExpectedLot.BookPositionId != request.PositionId
                            || instruction.AccountMappings is not { } mapping)
                            throw new InvalidOperationException("The original coupon account mapping does not match the exact valuation scope.");
                        var receipt = await receipts.GetCouponRecognitionReceiptAsync(owner,
                            instruction.IncomeInstruction.ExpectedLot.TaxLotRecordId,
                            BondCouponRecognitionCalculator.Fingerprint(instruction), ct).ConfigureAwait(false);
                        var receivable = instruction.Accounts.SingleOrDefault(account => account.Path == mapping.Receivable);
                        if (receipt?.JournalEntryId != journal.Entry.JournalEntryId || !Same(receipt.Instruction, instruction)
                            || receivable is null || receivable.AccountType != "Asset" || string.IsNullOrWhiteSpace(receivable.LedgerName))
                            throw new InvalidOperationException("The posted coupon receipt does not prove its original receivable account mapping.");
                        accruedNames.Add(receivable.LedgerName);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException or JsonException or IOException or InvalidDataException)
                    { Block("AccruedBasisUnavailable", "The original posted coupon account mapping could not be verified. Restore its retained source and receipt before comparing."); }
                }
            if (principalNames.Overlaps(accruedNames))
                throw new InvalidOperationException("Retained principal and accrued account roles overlap; reconcile the original mappings before comparison.");
            var periods = new Dictionary<Guid, LedgerAccountingPeriod?>();
            foreach (var journal in journals.OrderBy(item => item.GlobalSequence).ThenBy(item => item.Entry.JournalEntryId))
            {
                if (journal.Entry.Metadata.EffectiveDate > request.ValuationDate)
                    continue;
                foreach (var line in journal.Entry.Lines.OrderBy(item => item.EntryId))
                {
                    var securityIds = new[] { line.Account.SecurityId, line.Dimensions?.InstrumentId, journal.Entry.Metadata.SecurityId }
                        .Where(id => id is not null).ToArray();
                    var accountIds = new[] { line.Account.FinancialAccountId, line.Dimensions?.AccountId, journal.Entry.Metadata.FinancialAccountId }
                        .Where(id => !string.IsNullOrWhiteSpace(id)).ToArray();
                    string? positionText = null;
                    var hasPositionTag = journal.Entry.Metadata.Tags?.TryGetValue("bookPositionId", out positionText) == true;
                    Guid? taggedPosition = hasPositionTag && Guid.TryParse(positionText, out var parsedPosition) ? parsedPosition : null;
                    if (line.Dimensions?.PositionId != request.PositionId && taggedPosition != request.PositionId && (securityIds.Length > 0 && securityIds.All(id => id != request.SecurityId)
                        || accountIds.Length > 0 && accountIds.All(id => !string.Equals(id, request.AccountId, StringComparison.OrdinalIgnoreCase))))
                        continue;
                    if (line.Dimensions?.PositionId is { } otherPosition && otherPosition != request.PositionId
                        && (!hasPositionTag || taggedPosition == otherPosition))
                        continue;
                    var component = principalNames.Contains(line.Account.Name) ? "Principal"
                        : accruedNames.Contains(line.Account.Name) ? "AccruedInterest" : null;
                    if (component is null)
                    {
                        // An unknown role must not hide a potentially relevant adjustment merely
                        // because its legacy position dimension is absent or inconsistent. The
                        // canonical acquisition's offset is checked with its retained birth below.
                        if (line.Account.AccountType == LedgerAccountType.Asset
                            && !retainedLots.Any(lot => lot.SourceJournalEntryId == journal.Entry.JournalEntryId))
                        {
                            invalid.Add("Principal");
                            invalid.Add("AccruedInterest");
                            Block("UnclassifiedPositionAsset", "A potentially relevant asset line is outside the retained principal/accrued account mappings. Resolve its canonical position and original accounting role before comparing.");
                        }
                        continue;
                    }
                    void Refuse(string code, string reason)
                    { invalid.Add(component); Block(code, reason); }
                    if (securityIds.Length == 0 || securityIds.Any(id => id != request.SecurityId)
                        || accountIds.Length == 0 || accountIds.Any(id => !string.Equals(id, request.AccountId, StringComparison.OrdinalIgnoreCase))
                        || line.Dimensions?.InstrumentId != request.SecurityId
                        || line.Dimensions.PositionId != request.PositionId || line.Account.AccountType != LedgerAccountType.Asset
                        || hasPositionTag && taggedPosition != request.PositionId
                        || !Guid.TryParse(line.Dimensions.BookId, out var lineBook) || lineBook != book.LedgerBookId
                        || line.Dimensions.FundId is { } fundId && fundId != book.FundProfileId)
                    { Refuse("PostedBalanceScopeUnavailable", "A relevant carrying line lacks consistent canonical security, account, position, fund or book attribution. Resolve its retained scope before comparing."); continue; }
                    if (journal.Entry.Metadata.EffectiveDate is not { } effective)
                    { Refuse("PostedEffectiveDateUnavailable", "A relevant carrying journal has no explicit effective date; its timestamp cannot substitute for the accounting cutoff."); continue; }
                    if (!periods.TryGetValue(journal.PeriodId, out var period))
                    { period = await ledger.GetPeriodAsync(journal.PeriodId, ct).ConfigureAwait(false); periods[journal.PeriodId] = period; }
                    if (period is null || period.LedgerBookId != book.LedgerBookId || effective < period.StartDate || effective > period.EndDate
                        || journal.AccountingBasis != book.AccountingBasis || journal.AccountingPolicyId != book.AccountingPolicyId
                        || journal.AccountingPolicyVersion != book.AccountingPolicyVersion)
                    { Refuse("PostedPolicyScopeMismatch", "A relevant posted balance uses another period/book or accounting policy. Select a compatible retained scope; current chart mappings do not rewrite posted accounts."); continue; }
                    if (line.Currency is not { } currency || currency.TransactionCurrency != state.Currency
                        || currency.FunctionalCurrency != state.Currency || currency.FxRateToFunctional != 1m
                        || currency.TransactionDebit != line.Debit || currency.TransactionCredit != line.Credit)
                    { Refuse("PostedCurrencyUnavailable", "A carrying line lacks explicit matching native/functional currency amounts. No FX conversion or currency inference is supplied."); continue; }
                    rows.Add(new(journal, line, component));
                    contributions.Add(new(component, journal.Entry.JournalEntryId, line.EntryId, journal.PeriodId,
                        journal.GlobalSequence, effective, journal.CreatedAt, line.Account.Name, currency.TransactionCurrency,
                        line.Debit, line.Credit, journal.AccountingPolicyId, journal.AccountingPolicyVersion,
                        Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(journal, AssetPositionValuationIdentity.JsonOptions))));
                }
            }
            decimal? Sum(string component) => !invalid.Contains(component) && rows.Any(row => row.Component == component)
                ? rows.Where(row => row.Component == component).Sum(row => row.Line.Debit - row.Line.Credit) : null;
            principal = Sum("Principal");
            accrued = Sum("AccruedInterest");
            if (principal is null)
                Block("PrincipalCarryingUnavailable", "No complete posted principal balance is available in this exact scope. A missing balance is not zero.");
            if (accrued is null)
                Block("AccruedCarryingUnavailable", "No complete recorded accrued-interest balance is available in this exact scope. Record or reconcile its evidence; a missing balance is not zero.");
            if (principal < 0m || accrued < 0m)
                Block("UnsupportedCarryingSign", "This positive holder-asset explanation does not compare a credit principal or accrued balance.");
            if (principal is { } posted && state.CarryingAmount is { } projected && posted != projected)
                Block("PrincipalProjectionMismatch", "The retained position carrying amount differs from its posted principal. Reconcile the position projection before comparing.");
            if (blockers.Count == 0)
                evidence = await VerifyAccruedBasisAsync(ledger, incomeEvidence, owner, request, book, security,
                    retainedLots, rows, state.OriginalFaceAmount!.Value, accrued!.Value, accrualStart, accrualEnd, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException or JsonException or LedgerValidationException)
        { Block("AccruedBasisUnavailable", "Compatible carrying evidence is unavailable: " + ex.Message); }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        { Block("AccruedBasisUnavailable", "Retained accounting evidence is unreadable or corrupt. Restore its original source before comparing; observed amounts are not substituted."); }
        return Result();
    }
}
