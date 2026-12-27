using System.Text.Json.Serialization;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <remarks>
/// <para><c>AsOfDate</c>: Common as-of date for every scenario; defaults to the start date. Effective annual rates need the full life.</para>
/// <para><c>ExerciseDates</c>: Optional subset of eligible call dates; omitted means every eligible date on or after the as-of date.</para>
/// <para><c>DiscountRate</c>: Optional single annual-compounded analytical discount rate in <paramref name="DiscountRateUnit"/>.</para>
/// </remarks>
public sealed record ArrangementCallScenarioRequest(
    FinancialArrangementDefinition Definition,
    DateOnly? AsOfDate = null,
    DateTimeOffset? KnowledgeCutoff = null,
    IReadOnlyList<DateOnly>? ExerciseDates = null,
    decimal? DiscountRate = null,
    ArrangementRateUnit? DiscountRateUnit = null);

/// <summary>
/// One projection of a callable arrangement: either the contractual run to maturity, or a hypothetical
/// whole redemption on one eligible call date. A call scenario is never a confirmed redemption.
/// </summary>
/// <remarks>
/// <para><c>EffectiveAnnualRate</c>: Annual-compounded rate (Act/365F) equating start-date net proceeds with the scenario's later payments; the holder's return for a lender, the cost for a borrower. Full-life view only.</para>
/// <para><c>InterestDeltaVsMaturity</c>: Scenario interest less to-maturity interest, by the perspective's payment convention.</para>
/// </remarks>
public sealed record ArrangementCallScenario(
    string ScenarioId,
    DateOnly? ExerciseDate,
    DateOnly? CallEntryStartDate,
    decimal? CallPricePercentOfPar,
    IReadOnlyList<ArrangementCashFlowLine> CashFlows,
    ArrangementCashFlowTotals Totals,
    decimal? PresentValue,
    decimal? EffectiveAnnualRate,
    decimal? InterestDeltaVsMaturity,
    decimal? TotalPaymentsDeltaVsMaturity,
    string EngineOutputHash)
{
    public bool IsHypothetical => true;
    public bool IsConfirmedRedemption => false;
}

/// <summary>
/// The to-maturity base case beside each hypothetical call. Nothing here exercises, records or values
/// the option: the scenarios are contractual cash under a stated selection, not option value or fair value.
/// </summary>
public sealed record FinancialArrangementCallScenarios(
    string DefinitionHash,
    DateOnly AsOfDate,
    decimal? DiscountRateFraction,
    string Methodology,
    ArrangementCallScenario? ToMaturity,
    IReadOnlyList<ArrangementCallScenario> Calls,
    string? LowestEffectiveRateScenarioId,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool IsOptionValue => false;
    public bool IsFairValue => false;
    public bool GrantsTransactionAuthority => false;
}

[JsonConverter(typeof(JsonStringEnumConverter<ArrangementFixingStatus>))]
public enum ArrangementFixingStatus
{
    /// <summary>An observed fixing with provenance is dated on or before the as-of date.</summary>
    Observed,
    /// <summary>The reset is before the as-of date and no observation was supplied. Blocks the calculation.</summary>
    MissingObservation,
    /// <summary>The reset is on or after the as-of date and a pinned forward curve covers it.</summary>
    ForwardCurveAvailable,
    /// <summary>The reset is on or after the as-of date and no resolved forward curve covers it. Blocks the calculation.</summary>
    ForwardCurveRequired
}

/// <summary>
/// One reference-rate observation the shared engine needs. <paramref name="ResetDate"/> governs accrual
/// from that date to the next reset or the accrual end.
/// </summary>
/// <remarks>
/// <para><c>ObservedRate</c>: The supplied fixing in the definition's rate unit; null unless observed.</para>
/// <para><c>AllInRateFraction</c>: The reference after any reference-rate floor and cap, plus the spread in force on the reset date, after any all-in floor and cap, as a fraction; null unless observed.</para>
/// <para><c>BoundApplied</c>: <c>ReferenceFloor</c>, <c>ReferenceCap</c>, <c>AllInFloor</c> or <c>AllInCap</c> when a stated bound changed the rate.</para>
/// <para><c>PaymentInView</c>: Whether the period pays on or after the as-of date. Earlier periods are still required to reconstruct the schedule from origination.</para>
/// </remarks>
public sealed record ArrangementFixingRequirement(
    string PeriodId,
    DateOnly AccrualStart,
    DateOnly AccrualEnd,
    DateOnly PaymentDate,
    DateOnly ResetDate,
    ArrangementFixingStatus Status,
    decimal? ObservedRate,
    string? Source,
    decimal? AllInRateFraction,
    string? BoundApplied,
    bool PaymentInView,
    string Reason);

/// <summary>Every reference-rate observation a floating arrangement needs, with its status at the as-of date.</summary>
public sealed record FinancialArrangementFixingInventory(
    string DefinitionHash,
    DateOnly AsOfDate,
    string? IndexName,
    string Methodology,
    IReadOnlyList<ArrangementFixingRequirement> Requirements,
    IReadOnlyList<ArrangementRateFixing> UnusedFixings,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public int ObservedCount => Requirements.Count(r => r.Status == ArrangementFixingStatus.Observed);
    public int MissingObservationCount => Requirements.Count(r => r.Status == ArrangementFixingStatus.MissingObservation);
    public int ForwardCurveRequiredCount => Requirements.Count(r => r.Status == ArrangementFixingStatus.ForwardCurveRequired);
    /// <summary>True when every requirement is observed or covered by a resolved curve. Zero is never substituted.</summary>
    public bool Complete => Requirements.Count > 0 && MissingObservationCount == 0 && ForwardCurveRequiredCount == 0;
}

/// <summary>
/// Contingent-provision scenarios and observation requirements over builder arrangements. Both reuse
/// the shared contractual engine: call scenarios pass a hypothetical exercise selection to the engine's
/// existing exercise pricing, and the fixing inventory reads the engine's accrual periods and reset
/// selection rules. Pure: no clock, I/O, persistence, ledger or execution effects.
/// </summary>
public static partial class FinancialArrangementScenarios
{
    public const int MaxCallScenarios = 120;

    public const string CallScenarioMethodology =
        "Base case: the contractual projection to maturity; the call is not assumed. Each call scenario passes one hypothetical, "
        + "whole-balance issuer call to the shared engine on an eligible Bermudan coupon date, with the notice treated as given on the "
        + "exercise date. The engine pays the coupon due that date, redeems the outstanding principal and pays the call price above par "
        + "as a separate premium line; no later cash follows. Present value discounts at one user-supplied annual-compounded rate over "
        + "Act/365F years; the effective annual rate equates start-date net proceeds with later payments. Analytical only: no option "
        + "value, exercise probability, optimal-exercise rule, curve or credit adjustment, and never a confirmed redemption.";

    public const string FixingMethodology =
        "Each accrual period from the shared engine's schedule needs a reference rate from its accrual start, and again from each "
        + "supplied fixing dated inside the period. A reset dated before the as-of date needs an observed fixing with provenance; a reset "
        + "on the as-of date uses an observed fixing when supplied; any other reset on or after the as-of date needs a pinned forward curve "
        + "that covers it without extrapolation. Periods paid before the as-of date are still required because the engine reconstructs "
        + "the schedule from origination. Zero is never substituted for a missing observation. For an observed fixing the all-in rate "
        + "is the reference after any reference-rate floor and cap, plus the spread in force on the reset date (the latest spread step "
        + "on or before it, else the base spread), after any all-in floor and cap. Periods before a delayed-draw loan's first draw need no rate.";

    /// <summary>
    /// Projects a callable fixed-rate bullet to maturity and under each selected hypothetical call. Fee
    /// kinds whose treatment on early redemption is not stated (periodic and exit fees) are refused
    /// rather than truncated or accelerated.
    /// </summary>
    public static FinancialArrangementCallScenarios CallScenarios(ArrangementCallScenarioRequest request,
        IBusinessDayCalendarSource? calendars = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        var run = RunExerciseScenarios(CashFlowExerciseSide.Call, request.Definition, request.AsOfDate, request.KnowledgeCutoff,
            request.ExerciseDates, request.DiscountRate, request.DiscountRateUnit, calendars);
        var calls = run.Exercises.Select(x => Scenario($"call:{x.Date:yyyy-MM-dd}", x.Date, x.EntryStart, x.Price, x.Preview, run.ToMaturity, run.Discount, run.Full)).ToArray();
        var toMaturity = run.ToMaturity;
        var lowest = toMaturity is null ? null : new[] { toMaturity }.Concat(calls).Where(s => s.EffectiveAnnualRate is not null)
            .OrderBy(s => s.EffectiveAnnualRate).ThenBy(s => s.ExerciseDate ?? DateOnly.MaxValue).FirstOrDefault()?.ScenarioId;
        return new(run.Hash, run.AsOf, run.Discount, CallScenarioMethodology, toMaturity, calls, lowest, run.Diagnostics);
    }

    internal sealed record ExerciseScenarioRun(
        string Hash, DateOnly AsOf, decimal? Discount, bool Full, ArrangementCallScenario? ToMaturity,
        IReadOnlyList<(DateOnly Date, DateOnly EntryStart, decimal Price, FinancialArrangementPreview Preview)> Exercises,
        IReadOnlyList<ArrangementDiagnostic> Diagnostics);

    /// <summary>
    /// The shared exercise-scenario path for issuer calls and holder puts: the contractual base case,
    /// then one whole-balance hypothetical exercise per eligible Bermudan date of the requested side,
    /// each priced by the shared engine. Codes and messages name the side.
    /// </summary>
    internal static ExerciseScenarioRun RunExerciseScenarios(CashFlowExerciseSide side, FinancialArrangementDefinition d,
        DateOnly? requestedAsOf, DateTimeOffset? cutoff, IReadOnlyList<DateOnly>? exerciseDates, decimal? discountRate,
        ArrangementRateUnit? discountRateUnit, IBusinessDayCalendarSource? calendars)
    {
        var noun = side == CashFlowExerciseSide.Call ? "call" : "put";
        var title = side == CashFlowExerciseSide.Call ? "Call" : "Put";
        var hash = FinancialArrangementBuilder.Hash(d);
        var asOf = requestedAsOf ?? d.StartDate;
        var diagnostics = new List<ArrangementDiagnostic>();
        void Issue(string code, ArrangementDiagnosticSeverity severity, string field, string message) => diagnostics.Add(new(code, severity, field, message));
        ExerciseScenarioRun Refused() => new(hash, asOf, null, false, null, [], diagnostics);
        var provisions = side == CashFlowExerciseSide.Call
            ? (d.Calls ?? []).Where(c => c is not null).Select(c => (Start: c.FirstCallDate, Price: c.CleanPricePercentOfPar)).ToArray()
            : (d.Puts ?? []).Where(p => p is not null).Select(p => (Start: p.FirstPutDate, Price: p.CleanPricePercentOfPar)).ToArray();
        var field = side == CashFlowExerciseSide.Call ? "calls" : "puts";

        if (provisions.Length == 0)
            Issue($"{title}ProvisionRequired", ArrangementDiagnosticSeverity.Error, field, $"{title} scenarios need at least one {noun} provision in the definition.");
        foreach (var fee in d.Fees ?? [])
            if (fee is { Kind: ArrangementFeeKind.PeriodicFixed or ArrangementFeeKind.Exit })
                Issue($"{title}ScenarioFeeTreatmentUndetermined", ArrangementDiagnosticSeverity.Unsupported, "fees",
                    $"The {fee.FeeId} {fee.Kind} fee has no stated treatment on early redemption; it is neither dropped nor accelerated.");
        decimal? discount = null;
        if (discountRate is not null)
        {
            discount = FinancialArrangementBuilder.ToFraction(discountRate, discountRateUnit);
            if (discount is null)
                Issue("RateUnitRequired", ArrangementDiagnosticSeverity.Error, "discountRateUnit", "State the discount rate's unit.");
            else if (discount is < 0m or > 1m)
                Issue("DiscountRateOutOfRange", ArrangementDiagnosticSeverity.Error, "discountRate", "The analytical discount rate must lie between 0% and 100%.");
        }
        if (exerciseDates is { Count: > MaxCallScenarios })
            Issue("TooManyScenarios", ArrangementDiagnosticSeverity.Error, "exerciseDates", $"At most {MaxCallScenarios} {noun} scenarios are calculated at once.");
        if (Blocking(diagnostics))
            return Refused();

        var previewRequest = new FinancialArrangementPreviewRequest(d, asOf, cutoff);
        var basePreview = FinancialArrangementBuilder.CalculatePreview(previewRequest, calendars, null, exercises: null);
        diagnostics.AddRange(basePreview.Diagnostics);
        if (!basePreview.IsCalculated || basePreview.Totals is null || basePreview.EngineResult is null)
        {
            Issue("BaseCaseNotCalculated", ArrangementDiagnosticSeverity.Error, "definition", $"The to-maturity projection could not be calculated; no {noun} scenario is shown.");
            return Refused();
        }
        var full = asOf == d.StartDate;
        var toMaturity = Scenario("to-maturity", null, null, null, basePreview, null, discount, full);

        var finalPayment = basePreview.EngineResult.Events.Count > 0 ? basePreview.EngineResult.Events[^1].Date : d.MaturityDate;
        var eligible = basePreview.EngineResult.ExerciseEligibility
            .Where(e => e.Side == side)
            .SelectMany(e => e.Dates.Select(date => (Date: date, Entry: e.EntryStartDate)))
            .Where(x => x.Date >= asOf && x.Date < finalPayment)
            .GroupBy(x => x.Date).Select(g => g.First())
            .OrderBy(x => x.Date)
            .ToArray();
        if (exerciseDates is { Count: > 0 } requested)
        {
            foreach (var date in requested.Distinct().Where(r => eligible.All(e => e.Date != r)))
                Issue("ExerciseDateNotEligible", ArrangementDiagnosticSeverity.Error, "exerciseDates",
                    $"{date:yyyy-MM-dd} is not an eligible {noun} date on or after the as-of date and before the final payment.");
            if (Blocking(diagnostics))
                return Refused();
            eligible = eligible.Where(e => requested.Contains(e.Date)).ToArray();
        }
        if (eligible.Length == 0)
            Issue($"NoEligible{title}Date", ArrangementDiagnosticSeverity.Info, field, $"No {noun} date remains on or after the as-of date and before the final payment.");
        else if (eligible.Length > MaxCallScenarios)
        {
            Issue($"{title}ScenariosTruncated", ArrangementDiagnosticSeverity.Warning, field,
                $"{eligible.Length} {noun} dates are eligible; the first {MaxCallScenarios} are shown. Select exercise dates to see later ones.");
            eligible = eligible[..MaxCallScenarios];
        }

        var results = new List<(DateOnly, DateOnly, decimal, FinancialArrangementPreview)>();
        foreach (var (date, entryStart) in eligible)
        {
            // Bullet repayment keeps the full principal outstanding until maturity; the engine refuses
            // any amount other than the outstanding balance for a whole-only exercise.
            var selection = new SelectedCashFlowExercise(side, entryStart, FinancialArrangementBuilder.StreamId,
                date, date, d.Principal, HypotheticalNotice: true);
            var scenario = FinancialArrangementBuilder.CalculatePreview(previewRequest, calendars, null, [selection]);
            if (!scenario.IsCalculated || scenario.Totals is null)
            {
                foreach (var issue in scenario.Diagnostics.Where(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported))
                    Issue($"{title}ScenarioNotCalculated", ArrangementDiagnosticSeverity.Warning, field, $"{date:yyyy-MM-dd}: {issue.Message}");
                continue;
            }
            var price = provisions.Where(c => c.Start <= date).OrderBy(c => c.Start).Last().Price;
            results.Add((date, entryStart, price, scenario));
        }
        return new(hash, asOf, discount, full, toMaturity, results, diagnostics);
    }

    internal static ArrangementCallScenario Scenario(string id, DateOnly? date, DateOnly? entryStart, decimal? price,
        FinancialArrangementPreview preview, ArrangementCallScenario? baseline, decimal? discount, bool full)
    {
        var totals = preview.Totals!;
        decimal? pv = discount is { } rate ? FinancialArrangementAnalysis.PresentValue(preview.CashFlows, preview.AsOfDate, rate, preview.Definition.Perspective) : null;
        decimal? effective = full ? FinancialArrangementAnalysis.EffectiveAnnualCost(preview) : null;
        return new(id, date, entryStart, price, preview.CashFlows, totals, pv, effective,
            baseline is null ? null : totals.Interest - baseline.Totals.Interest,
            baseline is null ? null : totals.TotalPayments - baseline.Totals.TotalPayments,
            preview.EngineResult!.Evidence.OutputHash);
    }

    /// <summary>
    /// Lists the reference-rate observations a floating arrangement needs and whether each is observed,
    /// missing, or covered by a resolved forward curve at the as-of date.
    /// </summary>
    public static FinancialArrangementFixingInventory FixingRequirements(FinancialArrangementPreviewRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        var d = request.Definition;
        var hash = FinancialArrangementBuilder.Hash(d);
        var asOf = request.AsOfDate ?? d.StartDate;
        if (d.Floating is not { } floating || FinancialArrangementTemplates.Find(d.TemplateId) is not { FloatingRate: true })
            return new(hash, asOf, null, FixingMethodology, [], [],
                [new("FixingsNotApplicable", ArrangementDiagnosticSeverity.Info, "floating", "Only a floating-rate arrangement needs reference-rate observations.")]);
        var (contract, diagnostics) = FinancialArrangementBuilder.Build(d, calendars);
        if (contract is null)
            return new(hash, asOf, floating.IndexName, FixingMethodology, [], [], diagnostics);
        IReadOnlyList<ContractualSchedulePeriodView> periods;
        try
        {
            periods = ContractualCashFlowEngine.AccrualPeriods(contract, contract.Streams[0], calendars);
        }
        catch (ArgumentException ex)
        {
            return new(hash, asOf, floating.IndexName, FixingMethodology, [], [],
                [.. diagnostics, new("ScheduleRejected", ArrangementDiagnosticSeverity.Error, "conventions", ex.Message)]);
        }
        var unit = d.RateUnit;
        var stream = contract.Streams[0];
        var index = floating.IndexName.Trim();
        var fixings = (floating.Fixings ?? []).Where(x => x is not null).ToDictionary(x => x.ResetDate);
        var used = new HashSet<DateOnly>();
        var requirements = new List<ArrangementFixingRequirement>();
        // The engine reads no rate while nothing is outstanding, so a delayed-draw loan needs no
        // observation for a slice that ends before its first draw.
        var firstDraw = d.DelayedDraw is null ? DateOnly.MinValue : FinancialArrangementDelayedDraw.Advances(d)[0].Date;
        foreach (var period in periods.Where(p => p.AccrualEnd > firstDraw))
        {
            // The engine's reset for any accrual slice is the latest supplied fixing dated in
            // [accrual start, slice start]; with none, the accrual start itself is the reset.
            var resets = new[] { period.AccrualStart }
                .Concat(fixings.Keys.Where(r => r > period.AccrualStart && r < period.AccrualEnd))
                .Distinct().Order().ToArray();
            resets = resets.Where((_, i) => i == resets.Length - 1 || resets[i + 1] > firstDraw).ToArray();
            foreach (var reset in resets)
            {
                fixings.TryGetValue(reset, out var fixing);
                ArrangementFixingStatus status;
                string reason;
                if (fixing is not null && reset <= asOf)
                {
                    status = ArrangementFixingStatus.Observed;
                    reason = $"Observed {index} fixing from {fixing.Source}.";
                    used.Add(reset);
                }
                else if (reset < asOf)
                {
                    status = ArrangementFixingStatus.MissingObservation;
                    reason = $"The {reset:yyyy-MM-dd} reset precedes the as-of date; supply the observed {index} fixing and its source.";
                }
                else if (ContractualCashFlowEngine.ForwardCurveCovers(curves ?? [], request.CurvePins, index, reset))
                {
                    status = ArrangementFixingStatus.ForwardCurveAvailable;
                    reason = $"Projected from the resolved {index} forward curve{(request.RateScenario == StructuredCashFlowScenario.Base ? "" : $" under {request.RateScenario}")}.";
                }
                else
                {
                    status = ArrangementFixingStatus.ForwardCurveRequired;
                    reason = $"The {reset:yyyy-MM-dd} reset is on or after the as-of date; pin a governed {index} forward curve, known by the cutoff, that covers it.";
                }
                decimal? allIn = null;
                string? bound = null;
                if (status == ArrangementFixingStatus.Observed && FinancialArrangementBuilder.ToFraction(fixing!.Rate, unit) is { } reference)
                {
                    // Same order as the engine: reference bounds, then the spread in force, then all-in bounds.
                    var boundedReference = ContractualCashFlowEngine.BoundReference(stream, reference, reset);
                    if (boundedReference > reference)
                        bound = "ReferenceFloor";
                    else if (boundedReference < reference)
                        bound = "ReferenceCap";
                    allIn = boundedReference + ContractualCashFlowEngine.SpreadBpsOn(stream, reset) / 10000m;
                    var inForce = ContractualCashFlowEngine.BoundsOn(stream, reset);
                    if (inForce.Floor is { } f && allIn < f)
                    { allIn = f; bound = "AllInFloor"; }
                    if (inForce.Cap is { } c && allIn > c)
                    { allIn = c; bound = "AllInCap"; }
                }
                requirements.Add(new(period.PeriodId, period.AccrualStart, period.AccrualEnd, period.PaymentDate, reset, status,
                    status == ArrangementFixingStatus.Observed ? fixing!.Rate : null,
                    status == ArrangementFixingStatus.Observed ? fixing!.Source : null,
                    allIn, bound, period.PaymentDate >= asOf, reason));
            }
        }
        var unused = fixings.Values.Where(x => !used.Contains(x.ResetDate)).OrderBy(x => x.ResetDate).ToArray();
        var output = diagnostics.ToList();
        foreach (var fixing in unused.Where(x => x.ResetDate > asOf))
            output.Add(new("FixingAfterAsOfNotObserved", ArrangementDiagnosticSeverity.Warning, "floating.fixings",
                $"The {fixing.ResetDate:yyyy-MM-dd} fixing is after the as-of date, so it is not an observation and is not used."));
        return new(hash, asOf, index, FixingMethodology, requirements, unused, output);
    }

    private static bool Blocking(IEnumerable<ArrangementDiagnostic> diagnostics)
        => diagnostics.Any(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported);
}
