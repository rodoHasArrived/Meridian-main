using System.Globalization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using static Meridian.Contracts.Ledger.LedgerCurrencyRounding;
using DomainLedger = Meridian.Ledger.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Everything one calculated recurring occurrence may read. The accrual window is the inclusive
/// date range this occurrence owns: it starts the day after the previous occurrence (or at the
/// start of the covering accounting period for the first occurrence) and ends on the effective
/// date, so consecutive occurrences never accrue the same day twice.
/// </summary>
public sealed record RecurringJournalCalculationContext(
    RecurringJournalScope Scope,
    string ScheduleId,
    DateOnly EffectiveDate,
    DateOnly? WindowStart,
    DateTimeOffset OccurredAtUtc,
    string PeriodId,
    IReadOnlyDictionary<string, decimal> Parameters,
    IReadOnlyDictionary<string, string> Inputs,
    IReadOnlyList<JournalEvidenceReference> Evidence)
{
    /// <summary>What other occurrences settled for this book; supplied only to the depreciation calculation.</summary>
    public FixedAssetDepreciationHistory? DepreciationHistory { get; init; }

    /// <summary>
    /// The book's earlier crystallizing performance-fee occurrences that needed no journal, because
    /// their whole fee was already accrued, with the fee each settled; supplied only to the performance fee calculation.
    /// </summary>
    public IReadOnlyList<SettledCrystallization> SettledCrystallizations { get; init; } = [];

    /// <summary>Terms still being entered can simply be changed, so a refusal does not name how to replace a schedule.</summary>
    public bool IsPreview { get; init; }

    /// <summary>The first day of the accrual window; fails closed when the period has no start date.</summary>
    public DateOnly RequireWindowStart()
        => WindowStart ?? throw new InvalidOperationException(
            "The covering accounting period has no start date, so the first accrual window cannot be determined.");

    /// <summary>Inclusive number of days in the accrual window.</summary>
    public int WindowDays => EffectiveDate.DayNumber - RequireWindowStart().DayNumber + 1;

    /// <summary>A numeric schedule term. Terms are never defaulted: a missing term blocks the draft.</summary>
    public decimal RequireParameter(string name)
        => Parameters.TryGetValue(name, out var value)
            ? value
            : throw new InvalidOperationException($"The recurring schedule is missing the required term '{name}'.");

    public string RequireInput(string name)
        => Inputs.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"The calculated template is missing the required input '{name}'.");

    public string? OptionalInput(string name)
        => Inputs.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>An explicit day-count year basis; the accrual refuses to guess one.</summary>
    public int RequireYearBasisDays()
    {
        var basis = RequireParameter("yearBasisDays");
        return basis is 360m or 365m or 366m
            ? (int)basis
            : throw new InvalidOperationException("The schedule term 'yearBasisDays' must be 360, 365 or 366.");
    }
}

/// <summary>
/// The outcome of a posting calculation: a balanced draft for human approval, or a recorded reason
/// why this occurrence has nothing to post.
/// </summary>
public sealed record RecurringJournalCalculationResult(AutomatedJournalDraft? Draft, string Summary)
{
    /// <summary>Optional stable economic obligations pinned before intake, independent of schedule and model versions.</summary>
    public IReadOnlyList<string> EconomicObligationKeys { get; init; } = [];

    /// <summary>The fee a crystallizing performance fee occurrence settled without a draft, retained with that occurrence.</summary>
    public SettledPerformanceFee? SettledPerformanceFee { get; init; }

    /// <summary>What a person should check in the terms; shown while they are still being entered.</summary>
    public string? Warning { get; init; }

    public static RecurringJournalCalculationResult NothingDue(string reason) => new(null, reason);
}

/// <summary>
/// A posting calculation the recurring-journal runner can run for a calculated template. An
/// implementation reads authoritative inputs, returns one balanced draft (or nothing due), and
/// throws <see cref="InvalidOperationException"/> to block the occurrence when an input is missing.
/// It never submits, approves or posts.
/// </summary>
public interface IRecurringJournalCalculation
{
    string Kind { get; }

    /// <summary>
    /// True when the amount depends on what earlier occurrences posted (a balance, net assets or a
    /// carrying value). The runner then calculates an occurrence only after the previous one is
    /// posted, rejected or needed no draft, so two periods that come due together cannot both be
    /// measured against a ledger that holds neither.
    /// </summary>
    bool DependsOnPostedHistory => false;

    /// <summary>
    /// True when the amount is measured from balances or holdings at the close of the effective
    /// date. Such an occurrence is calculated only after that day has ended, so journals posted
    /// later the same day are not left out of an amount that is then never recalculated.
    /// </summary>
    bool ReadsClosingState => DependsOnPostedHistory;

    /// <summary>Template inputs this calculation cannot run without; checked when a schedule is registered.</summary>
    IReadOnlyList<string> RequiredInputs => [];

    Task<RecurringJournalCalculationResult> CalculateAsync(RecurringJournalCalculationContext context, CancellationToken ct);
}

/// <summary>Authoritative ledger reads for posting calculations.</summary>
public interface IRecurringJournalCalculationInputs
{
    /// <summary>The scope's ledger book including everything recorded through the end of <paramref name="asOf"/>.</summary>
    Task<IReadOnlyLedger> HydrateLedgerAsOfAsync(RecurringJournalScope scope, DateOnly asOf, CancellationToken ct);

    /// <summary>
    /// Face-value lots of <paramref name="securityId"/> open at the end of <paramref name="asOf"/>.
    /// With a book position the quantities are reconstructed for that date; without one only
    /// today's lot state is known, so a date in the past is refused.
    /// </summary>
    Task<IReadOnlyList<LedgerTaxLot>> ListOpenLotsAsync(RecurringJournalScope scope, LedgerAccount account, Guid securityId,
        Guid? bookPositionId, DateOnly asOf, CancellationToken ct);

    /// <summary>
    /// Retained daily face and factor evidence, including interest earned through a full paydown.
    /// The caller reads from the coupon start so cumulative rounding is stable across windows.
    /// </summary>
    Task<IReadOnlyList<FaceValueAccrualHolding>> ListAccrualHoldingsAsync(RecurringJournalScope scope,
        Guid securityId, Guid bookPositionId, DateOnly from, DateOnly through, CancellationToken ct)
        => Task.FromException<IReadOnlyList<FaceValueAccrualHolding>>(
            new NotSupportedException("The ledger input source does not support retained accrual holdings."));
}

/// <summary>Reads calculation inputs from the durable ledger journal store.</summary>
public sealed class LedgerRecurringJournalCalculationInputs(ILedgerJournalStore? journalStore = null, TimeProvider? timeProvider = null)
    : IRecurringJournalCalculationInputs
{
    public async Task<IReadOnlyLedger> HydrateLedgerAsOfAsync(RecurringJournalScope scope, DateOnly asOf, CancellationToken ct)
        => await Store().HydrateLedgerAsOfAsync(scope.LedgerBookId, RecurringJournalCalculationMath.EndOfDay(asOf), ct: ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<LedgerTaxLot>> ListOpenLotsAsync(RecurringJournalScope scope, LedgerAccount account, Guid securityId,
        Guid? bookPositionId, DateOnly asOf, CancellationToken ct)
    {
        IReadOnlyList<LedgerTaxLotRecord> records;
        if (bookPositionId is { } position)
        {
            // Reconstructs open quantity at the end of the date and fails closed without evidence.
            records = await Store().ListOpenTaxLotsByAssetScopeAsync(scope.LedgerBookId, securityId, position, asOf, ct).ConfigureAwait(false);
        }
        else
        {
            var today = DateOnly.FromDateTime((timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime);
            if (asOf < today)
                throw new InvalidOperationException(
                    $"Lots held on {asOf:yyyy-MM-dd} cannot be established from today's lot state. Add the 'bookPositionId' input so the holding is reconstructed for that date.");
            records = (await Store().ListOpenTaxLotsAsync(scope.LedgerBookId, account, ct).ConfigureAwait(false))
                .Where(record => record.SecurityId == securityId).ToArray();
        }

        var held = records
            .Where(record => record.OpenQuantity > 0m && record.AcquiredDate <= asOf)
            // Only face-value lots (quantity in units of 100 par, unit cost as a price per 100)
            // carry a premium or discount; other lots are ignored rather than misread as bonds.
            .Where(record => record.HasFaceValueTerms)
            .ToArray();
        // A lot booked or paid down at a pool factor below one holds more original par than its
        // face shows, so its share of a factor-adjusted coupon cannot be read from quantity alone.
        if (held.FirstOrDefault(static record => record.BookedFactor != 1m || (record.CurrentFactor ?? 1m) != 1m) is { } factored)
            throw new InvalidOperationException(
                $"Lot '{factored.LotId}' is carried at a pool factor other than 1 (booked {factored.BookedFactor}, current {factored.CurrentFactor ?? factored.BookedFactor}); accruals for factored lots are not supported.");
        return held
            .Select(record => new LedgerTaxLot(record.LotId, record.AcquiredDate, record.OpenQuantity, record.UnitCost,
                record.SecurityId == Guid.Empty ? null : record.SecurityId)
            { UnitKind = SecurityLotUnitKind.FaceValue, Multiplier = LedgerTaxLotFaceValueTerms.LedgerLotParBasis })
            .ToArray();
    }

    public Task<IReadOnlyList<FaceValueAccrualHolding>> ListAccrualHoldingsAsync(RecurringJournalScope scope,
        Guid securityId, Guid bookPositionId, DateOnly from, DateOnly through, CancellationToken ct)
        => Store().ListTaxLotAccrualSnapshotsAsync(scope.LedgerBookId, securityId, bookPositionId, from, through, ct);

    private ILedgerJournalStore Store() => journalStore ?? throw new InvalidOperationException(
        "The durable ledger is unavailable; calculated recurring journals are blocked.");
}

internal static class RecurringJournalCalculationMath
{
    public static DateTimeOffset EndOfDay(DateOnly date) => new(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);

    public static decimal NetAssets(IReadOnlyLedger ledger, DateOnly asOf)
    {
        var statements = LedgerFinancialStatementBuilder.BuildAsOf(ledger, EndOfDay(asOf));
        return statements.TotalAssets - statements.TotalLiabilities;
    }

    /// <summary>
    /// A fund-level accrual has no investor capital account. The approval flow treats a fund-event
    /// identity as private-capital context that must name one, so the draft is identified by its
    /// recurring occurrence, activity type and fund/period tags instead.
    /// </summary>
    public static AutomatedJournalDraft FundLevel(AutomatedJournalDraft draft, string description)
        => draft with { Description = description, Metadata = draft.Metadata with { FundEventId = null, FundEventType = null } };

    public static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    public static string Rate(decimal rate) => rate.ToString("0.########", CultureInfo.InvariantCulture);
}

/// <summary>
/// Day-weighted management fee on the net assets the ledger held at the close of the day before the
/// accrual window. Terms: <c>annualRate</c>, <c>yearBasisDays</c>.
/// </summary>
public sealed class ManagementFeeAccrualCalculation(IRecurringJournalCalculationInputs inputs) : IRecurringJournalCalculation
{
    public const string CalculationKind = "management-fee-accrual";

    public string Kind => CalculationKind;

    public bool DependsOnPostedHistory => true;

    public async Task<RecurringJournalCalculationResult> CalculateAsync(RecurringJournalCalculationContext context, CancellationToken ct)
    {
        var annualRate = context.RequireParameter("annualRate");
        if (annualRate is <= 0m or > 1m)
            throw new InvalidOperationException("The schedule term 'annualRate' must be greater than 0 and at most 1.");
        var yearBasisDays = context.RequireYearBasisDays();
        var navDate = context.RequireWindowStart().AddDays(-1);
        var ledger = await inputs.HydrateLedgerAsOfAsync(context.Scope, navDate, ct).ConfigureAwait(false);
        var netAssets = RecurringJournalCalculationMath.NetAssets(ledger, navDate);
        if (netAssets <= 0m)
            return RecurringJournalCalculationResult.NothingDue(
                $"Net assets were {RecurringJournalCalculationMath.Money(netAssets)} at {navDate:yyyy-MM-dd}; no management fee accrues.");

        var draft = FundEconomicsJournalFactory.BuildManagementFeeAccrualDraft(context.Scope.FundProfileId, netAssets,
            annualRate, context.WindowDays, yearBasisDays, context.EffectiveDate, context.OccurredAtUtc, context.PeriodId, context.Evidence,
            context.Scope.Currency);
        var description = FormattableString.Invariant(
            $"{draft.Description}; rate {RecurringJournalCalculationMath.Rate(annualRate)} on net assets {RecurringJournalCalculationMath.Money(netAssets)} at {navDate:yyyy-MM-dd}, accrual {context.RequireWindowStart():yyyy-MM-dd} to {context.EffectiveDate:yyyy-MM-dd}");
        return new(RecurringJournalCalculationMath.FundLevel(draft, description), description);
    }
}

/// <summary>
/// Performance fee accrued to its cumulative amount above the high-water mark and hurdle, on
/// performance only. The fee base is the ledger's net assets at the close of the mark date plus
/// the income earned since, so subscriptions, redemptions and distributions after the mark neither
/// earn nor reduce a fee. Only the change from the fee already booked since the mark is drafted.
/// Terms: <c>performanceFeeRate</c>, <c>highWaterMark</c>, <c>highWaterMarkDate</c> (yyyyMMdd, the
/// close the mark was measured at), <c>hurdleAmount</c>, <c>crystallize</c> (0 or 1), and optionally
/// <c>hurdleRate</c> (annual, simple, on the mark) with <c>yearBasisDays</c>, and
/// <c>openingBalanceDate</c> (yyyyMMdd) when the mark was measured before the books start.
/// A crystallizing occurrence records the mark it sets, whether it posts a journal or finds the whole
/// fee already accrued, and later occurrences measure from it, so the schedule needs no new version
/// after a crystallization.
/// </summary>
public sealed class PerformanceFeeAccrualCalculation(IRecurringJournalCalculationInputs inputs) : IRecurringJournalCalculation
{
    public const string CalculationKind = "performance-fee-accrual";

    public string Kind => CalculationKind;

    public bool DependsOnPostedHistory => true;

    public async Task<RecurringJournalCalculationResult> CalculateAsync(RecurringJournalCalculationContext context, CancellationToken ct)
    {
        var ledger = await inputs.HydrateLedgerAsOfAsync(context.Scope, context.EffectiveDate, ct).ConfigureAwait(false);
        try
        {
            return Calculate(context, ledger);
        }
        catch (InvalidOperationException exception) when (!context.IsPreview)
        {
            // An occurrence stays with the schedule version that claimed it, so a new version of the
            // same schedule does not release it. A new schedule does.
            throw new InvalidOperationException(FormattableString.Invariant(
                $"{exception.Message} To change a term, register a new schedule with the corrected terms, first due on {context.EffectiveDate:yyyy-MM-dd} or, if later, on the first accrual date after its mark and opening balance dates, and end this one."), exception);
        }
    }

    private static RecurringJournalCalculationResult Calculate(RecurringJournalCalculationContext context, IReadOnlyLedger ledger)
    {
        var rate = context.RequireParameter("performanceFeeRate");
        var highWaterMark = context.RequireParameter("highWaterMark");
        var markDate = PerformanceFeeBasis.ParseDateTerm(context.RequireParameter("highWaterMarkDate"), "highWaterMarkDate");
        DateOnly? openingBalanceDate = context.Parameters.TryGetValue("openingBalanceDate", out var opening)
            ? PerformanceFeeBasis.ParseDateTerm(opening, "openingBalanceDate") : null;
        var hurdle = context.RequireParameter("hurdleAmount");
        var hurdleRate = context.Parameters.GetValueOrDefault("hurdleRate");
        var crystallize = context.RequireParameter("crystallize") switch
        {
            0m => false,
            1m => true,
            _ => throw new InvalidOperationException("The schedule term 'crystallize' must be 0 or 1.")
        };
        if (rate is <= 0m or > 1m)
            throw new InvalidOperationException("The schedule term 'performanceFeeRate' must be greater than 0 and at most 1.");
        if (highWaterMark < 0m || hurdle < 0m)
            throw new InvalidOperationException("The schedule terms 'highWaterMark' and 'hurdleAmount' cannot be negative.");
        if (hurdleRate is < 0m or > 1m)
            throw new InvalidOperationException("The schedule term 'hurdleRate' must be between 0 and 1.");
        int? yearBasisDays = hurdleRate > 0m ? context.RequireYearBasisDays() : null;

        var fund = context.Scope.FundProfileId;
        var currency = context.Scope.Currency;
        var mark = PerformanceFeeBasis.CurrentMark(ledger, fund, highWaterMark, markDate, context.EffectiveDate,
            entry => IsCrystallization(entry.Metadata, fund), context.SettledCrystallizations, openingBalanceDate);
        var basis = PerformanceFeeBasis.Measure(ledger, mark, context.EffectiveDate, hurdle, hurdleRate, yearBasisDays, currency);
        var alreadyAccrued = Math.Max(0m, basis.FeeAccruedSinceMark);

        var result = FundEconomicsJournalFactory.BuildPerformanceFeeAccrualDraft(fund, basis.NavBeforeFee, mark.HighWaterMark, basis.Hurdle,
            rate, crystallize, context.EffectiveDate, context.OccurredAtUtc, context.PeriodId, context.Evidence, alreadyAccrued, currency);
        var money = RecurringJournalCalculationMath.Money;
        var source = mark.JournalEntryId is { } crystallized ? $"set by journal {crystallized:D}"
            : mark.MarkDate != markDate ? "set by the crystallizing occurrence of that date" : "from the schedule terms";
        var readAt = mark.OpeningBalanceDate is { } opened ? FormattableString.Invariant($"at the opening balance of {opened:yyyy-MM-dd}") : "at the mark";
        var basisText = FormattableString.Invariant(
            $"net asset value before fee {money(basis.NavBeforeFee)} at {context.EffectiveDate:yyyy-MM-dd} (net assets {money(basis.NetAssetsAtMark)} {readAt} plus performance {money(basis.PerformanceSinceMark)}; capital movement {money(basis.CapitalMovementSinceMark)} excluded), high-water mark {money(mark.HighWaterMark)} at {mark.MarkDate:yyyy-MM-dd} {source}, hurdle {money(basis.Hurdle)}, rate {RecurringJournalCalculationMath.Rate(rate)}, already accrued {money(alreadyAccrued)}");

        var crystallizes = crystallize && result.PerformanceFee > 0m;
        var crystallizedText = crystallizes ? FormattableString.Invariant(
            $"; crystallized, next high-water mark {money(PerformanceFeeBasis.MarkAfterCrystallization(basis, result.PerformanceFee))} at {context.EffectiveDate:yyyy-MM-dd}") : "";
        // With the whole fee already accrued, a crystallizing occurrence completes without a journal and
        // later occurrences take the mark from its date while the fee it settled stays booked.
        var warning = basis.HeldBeforeOpening is { } held ? FormattableString.Invariant(
            $"The ledger already holds net assets of {money(held.NetAssets)} at the close of {held.Date:yyyy-MM-dd}{(held.NetAssets >= mark.HighWaterMark ? ", which reaches the high-water mark" : "")}. The opening balance date counts everything posted through {mark.ReadFrom:yyyy-MM-dd} as held at the mark, so money paid in by then would be charged as a gain. {(held.Date == mark.MarkDate ? "Leave it empty unless the books were still incomplete at the mark date" : $"Enter {held.Date:yyyy-MM-dd} unless the books were still incomplete that day")}.") : null;
        if (result.Draft is null)
            return RecurringJournalCalculationResult.NothingDue(
                $"Cumulative performance fee {money(result.PerformanceFee)} needs no further accrual ({basisText}){crystallizedText}.") with
            {
                SettledPerformanceFee = crystallizes ? new(basis.FeeAccruedSinceMark, mark.ReadFrom, mark.MarkDate == markDate) : null,
                Warning = warning
            };

        var description = FormattableString.Invariant($"{result.Draft.Description}; {basisText}{crystallizedText}");
        return new(RecurringJournalCalculationMath.FundLevel(result.Draft, description), description) { Warning = warning };
    }

    /// <summary>
    /// A posted journal drafted by a crystallizing performance-fee schedule of the fund, read from
    /// the recurring provenance it carries. Provenance that does not verify is not trusted as a mark.
    /// </summary>
    internal static bool IsCrystallization(JournalEntryMetadata metadata, string fundId)
    {
        var tags = metadata.Tags;
        if (tags is null || !tags.TryGetValue(RecurringJournalEvidenceGuard.EvidenceTag, out var json)
            || !Sha256Digest.FixedEquals(tags.GetValueOrDefault(RecurringJournalEvidenceGuard.DigestTag), Sha256Digest.ComputeUtf8(json)))
            return false;
        try
        {
            var evidence = RecurringJournalEvidenceGuard.Deserialize(json);
            if (evidence is null || !string.Equals(evidence.FundProfileId?.Trim(), fundId.Trim(), StringComparison.OrdinalIgnoreCase)
                || RecurringJournalIdentity.DeserializeTemplate(evidence.TemplateDefinitionJson).Template.Calculation?.Kind != CalculationKind)
                return false;
            return RecurringJournalIdentity.DeserializeSchedule(evidence.ScheduleDefinitionJson).Schedule.Parameters.GetValueOrDefault("crystallize") == 1m;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// Straight-line accrual of an annual fund expense over the accrual window. Terms:
/// <c>annualAmount</c>, <c>yearBasisDays</c>. Input: <c>expenseId</c>.
/// </summary>
public sealed class FundExpenseAccrualCalculation : IRecurringJournalCalculation
{
    public const string CalculationKind = "fund-expense-accrual";

    public string Kind => CalculationKind;

    public Task<RecurringJournalCalculationResult> CalculateAsync(RecurringJournalCalculationContext context, CancellationToken ct)
    {
        var annualAmount = context.RequireParameter("annualAmount");
        if (annualAmount <= 0m)
            throw new InvalidOperationException("The schedule term 'annualAmount' must be positive.");
        var draft = FundEconomicsJournalFactory.BuildExpenseAccrualDraft(context.Scope.FundProfileId,
            context.RequireInput("expenseId"), annualAmount, context.WindowDays, context.RequireYearBasisDays(),
            context.EffectiveDate, context.OccurredAtUtc, context.PeriodId, context.Evidence, context.Scope.Currency);
        var description = FormattableString.Invariant(
            $"{draft.Description}; annual amount {RecurringJournalCalculationMath.Money(annualAmount)}, accrual {context.RequireWindowStart():yyyy-MM-dd} to {context.EffectiveDate:yyyy-MM-dd}");
        return Task.FromResult(new RecurringJournalCalculationResult(RecurringJournalCalculationMath.FundLevel(draft, description), description));
    }
}

/// <summary>
/// Depreciation of every asset the fixed-asset register holds for the fund book, in one draft. Each
/// asset period is charged once: an occurrence owns the periods it drafts, whichever schedule ran it.
/// Units-of-production assets need period output that the register does not hold, so they block it.
/// </summary>
public sealed class FixedAssetDepreciationCalculation(IFixedAssetRegister? register = null) : IRecurringJournalCalculation
{
    public const string CalculationKind = FixedAssetDepreciationPlanner.CalculationKind;

    public string Kind => CalculationKind;

    public async Task<RecurringJournalCalculationResult> CalculateAsync(RecurringJournalCalculationContext context, CancellationToken ct)
    {
        if (register is null)
            throw new InvalidOperationException("The fixed-asset register is unavailable; depreciation is blocked.");
        var scope = context.Scope;
        var windowStart = context.RequireWindowStart();
        var entries = await register.ListAsync(scope.TenantId, scope.CompanyId, scope.FundProfileId, scope.LedgerBookId, ct).ConfigureAwait(false);
        if (entries.Count == 0)
            return RecurringJournalCalculationResult.NothingDue("The fixed-asset register holds no assets for this fund book.");

        var planned = FixedAssetDepreciationPlanner.Plan(scope, entries, windowStart, context.EffectiveDate, context.DepreciationHistory);
        var charges = planned.Select(charge => new DepreciationInput(charge.Entry.Asset.AssetId,
            LedgerAccounts.FixedAssetCostFor(charge.Entry.Asset.AssetId.ToString("D")), charge.Amount,
            charge.Entry.Asset.FinancialAccountId, $"Depreciation for {charge.Entry.Asset.DisplayName}")).ToArray();
        var draft = FixedAssetDepreciationDraftBuilder.BuildDraft(context.EffectiveDate, context.OccurredAtUtc, charges, scope.FundProfileId);
        if (draft is null)
            return RecurringJournalCalculationResult.NothingDue(
                $"No registered asset has uncharged depreciation for {windowStart:yyyy-MM-dd} to {context.EffectiveDate:yyyy-MM-dd}.");
        var earlier = planned.Sum(static charge => charge.EarlierAmount);
        var description = FormattableString.Invariant(
            $"{draft.Description}; {charges.Length} of {entries.Count} registered asset(s), {RecurringJournalCalculationMath.Money(draft.TotalDebits)} for {windowStart:yyyy-MM-dd} to {context.EffectiveDate:yyyy-MM-dd}");
        if (earlier > 0m)
            description += FormattableString.Invariant($", including {RecurringJournalCalculationMath.Money(earlier)} for earlier periods not charged before");
        return new(draft with { Description = description }, description)
        {
            EconomicObligationKeys = context.DepreciationHistory is null ? [] : planned.SelectMany(static charge => charge.ObligationKeys).ToArray()
        };
    }
}

/// <summary>
/// Unrealized FX revaluation of foreign-currency asset and liability accounts without a security
/// symbol at the effective date. The foreign balance is the sum of the legs recorded in that currency.
/// Its carrying value combines the book-currency amounts on those legs with earlier revaluations,
/// so each occurrence drafts only the change since the last one. The rate must come with its evidence
/// (quote date, derivation and table revision) and be no older than the schedule term
/// <c>maxRateAgeDays</c>; a missing, undated or stale rate blocks the draft. The memo records the
/// evidence of every rate used.
/// </summary>
public sealed class FxRevaluationCalculation(
    IRecurringJournalCalculationInputs inputs,
    IReconciliationFxRateProvider? rates = null) : IRecurringJournalCalculation
{
    public const string CalculationKind = "fx-revaluation";

    public string Kind => CalculationKind;

    public bool DependsOnPostedHistory => true;

    public async Task<RecurringJournalCalculationResult> CalculateAsync(RecurringJournalCalculationContext context, CancellationToken ct)
    {
        if (rates is null)
            throw new InvalidOperationException("No FX rate source is available; FX revaluation is blocked.");
        var maxRateAgeDays = context.RequireParameter("maxRateAgeDays");
        if (maxRateAgeDays < 0m || maxRateAgeDays != decimal.Truncate(maxRateAgeDays))
            throw new InvalidOperationException("The schedule term 'maxRateAgeDays' must be a whole number of days, zero or more.");
        var bookCurrency = context.Scope.Currency.Trim().ToUpperInvariant();
        var asOf = RecurringJournalCalculationMath.EndOfDay(context.EffectiveDate);
        var ledger = await inputs.HydrateLedgerAsOfAsync(context.Scope, context.EffectiveDate, ct).ConfigureAwait(false);

        var journals = ledger.Journal.Where(journal => journal.Timestamp <= asOf).ToArray();
        var foreignLegs = journals
            .SelectMany(journal => journal.Lines)
            // Monetary accounts only: no symbol, or a currency-scoped cash account whose symbol is
            // its own currency. An instrument's account also carries fair-value marks in book
            // currency, so its balance cannot be compared with its foreign cost legs.
            .Where(line => line.Currency is { IsFunctionalCurrency: false } currency &&
                (string.IsNullOrWhiteSpace(line.Account.Symbol) ||
                 (string.Equals(line.Account.Symbol.Trim(), currency.TransactionCurrency, StringComparison.OrdinalIgnoreCase) &&
                  !LedgerAccounts.UsesInstrumentSymbol(line.Account))) &&
                line.Account.AccountType is LedgerAccountType.Asset or LedgerAccountType.Liability)
            .GroupBy(line => line.Account)
            .ToArray();
        if (foreignLegs.Length == 0)
            return RecurringJournalCalculationResult.NothingDue(
                $"No eligible asset or liability account carries a foreign-currency balance at {context.EffectiveDate:yyyy-MM-dd}.");

        var foreignAccounts = foreignLegs.Select(legs => legs.Key).ToHashSet();
        var priorAdjustments = journals
            .Where(journal => journal.Lines.Any(line => foreignAccounts.Contains(line.Account)) && IsPriorRevaluation(journal.Metadata))
            .SelectMany(journal => journal.Lines)
            .Where(line => foreignAccounts.Contains(line.Account) && line.Currency is not { IsFunctionalCurrency: false })
            .ToLookup(line => line.Account);

        var localBalances = new Dictionary<LedgerAccount, decimal>();
        var accountCurrencies = new Dictionary<LedgerAccount, string>();
        var carrying = new Dictionary<LedgerAccount, decimal>();
        foreach (var legs in foreignLegs)
        {
            var currencies = legs.Select(line => line.Currency!.TransactionCurrency).Distinct(StringComparer.Ordinal).ToArray();
            if (currencies.Length != 1)
                throw new InvalidOperationException(
                    $"Account '{legs.Key.Name}' holds legs in {string.Join(", ", currencies)}; revaluation requires one foreign currency per account.");
            if (legs.Any(line => !string.Equals(line.Currency!.FunctionalCurrency, bookCurrency, StringComparison.Ordinal)))
                throw new InvalidOperationException(
                    $"Account '{legs.Key.Name}' has legs whose functional currency is not the book currency {bookCurrency}.");
            localBalances[legs.Key] = DomainLedger.CalculateNetBalance(legs.Key,
                legs.Sum(line => line.Currency!.TransactionDebit), legs.Sum(line => line.Currency!.TransactionCredit));
            accountCurrencies[legs.Key] = currencies[0];
            var adjustments = priorAdjustments[legs.Key];
            carrying[legs.Key] = DomainLedger.CalculateNetBalance(legs.Key,
                legs.Sum(line => line.Debit) + adjustments.Sum(line => line.Debit),
                legs.Sum(line => line.Credit) + adjustments.Sum(line => line.Credit));
        }

        var ratesToBook = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var rateEvidence = new List<string>();
        foreach (var currency in accountCurrencies.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!rates.TryResolveRate(currency, bookCurrency, context.EffectiveDate, out var resolved) || resolved.Rate <= 0m)
                throw new InvalidOperationException(
                    $"No {currency}/{bookCurrency} FX rate with a quote date and source is available for {context.EffectiveDate:yyyy-MM-dd}; FX revaluation is blocked.");
            var ageDays = context.EffectiveDate.DayNumber - resolved.RateDate.DayNumber;
            if (ageDays < 0 || ageDays > maxRateAgeDays)
                throw new InvalidOperationException(
                    $"The {currency}/{bookCurrency} FX rate is dated {resolved.RateDate:yyyy-MM-dd}, {ageDays} day(s) from {context.EffectiveDate:yyyy-MM-dd}; the schedule allows {maxRateAgeDays:0}. FX revaluation is blocked.");
            ratesToBook[currency] = resolved.Rate;
            rateEvidence.Add(FormattableString.Invariant(
                $"{currency}/{bookCurrency} {RecurringJournalCalculationMath.Rate(resolved.Rate)} dated {resolved.RateDate:yyyy-MM-dd} ({resolved.Method}, {resolved.Source})"));
        }

        var translation = MultiCurrencyLedgerTranslator.Translate(localBalances, bookCurrency, ratesToBook, accountCurrencies, carrying);
        // Each exposure yields a debit/credit pair for the same amount, so rounding every line to
        // the book currency keeps the draft balanced.
        var lines = MultiCurrencyLedgerTranslator.BuildUnrealizedFxRevaluationLines(translation)
            .Select(line => (line.account, debit: RoundCurrency(line.debit, bookCurrency), credit: RoundCurrency(line.credit, bookCurrency),
                dimensions: (LedgerLineDimensionSet?)null))
            .Where(line => line.debit != 0m || line.credit != 0m)
            .ToArray();
        var rateText = string.Join("; ", rateEvidence);
        if (lines.Length == 0)
            return RecurringJournalCalculationResult.NothingDue(
                $"Foreign-currency balances already carry their {context.EffectiveDate:yyyy-MM-dd} value ({rateText}).");

        var total = lines.Sum(line => line.debit);
        var description = FormattableString.Invariant(
            $"Unrealized FX revaluation at {context.EffectiveDate:yyyy-MM-dd} for {foreignLegs.Length} account(s), {RecurringJournalCalculationMath.Money(total)}; {rateText}");
        var journalEvent = new AutomatedJournalEvent(AutomatedJournalEventKind.RecurringTemplate, bookCurrency, total,
            context.OccurredAtUtc, Description: description, EffectiveDate: context.EffectiveDate);
        var metadata = new JournalEntryMetadata(ActivityType: CalculationKind, EffectiveDate: context.EffectiveDate);
        return new(new AutomatedJournalDraft(journalEvent, description, lines, metadata), description);
    }

    internal static bool IsPriorRevaluation(JournalEntryMetadata metadata)
    {
        if (metadata.ActivityType == CalculationKind)
            return true;

        // Workbench posting records ManualJournalEntry as the activity for recurring drafts and
        // their corrections. The retained template is the source of the original calculation kind.
        var tags = metadata.Tags;
        if (tags is null || !tags.TryGetValue(RecurringJournalEvidenceGuard.EvidenceTag, out var json))
            return false;
        if (!Sha256Digest.FixedEquals(tags.GetValueOrDefault(RecurringJournalEvidenceGuard.DigestTag),
                Sha256Digest.ComputeUtf8(json)))
            throw new InvalidOperationException("A posted journal has invalid recurring calculation provenance.");
        var evidence = RecurringJournalEvidenceGuard.Deserialize(json)
            ?? throw new InvalidOperationException("A posted journal is missing its recurring calculation provenance.");
        return RecurringJournalIdentity.DeserializeTemplate(evidence.TemplateDefinitionJson).Template.Calculation?.Kind == CalculationKind;
    }
}
