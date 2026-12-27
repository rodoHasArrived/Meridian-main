using System.Text.Json.Serialization;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <remarks>
/// <para><c>AsOfDate</c>: Common as-of date for every shift; defaults to the start date.</para>
/// <para><c>CurvePins</c>: Governed forward curves for resets on or after the as-of date; keyed by the floating index name.</para>
/// </remarks>
public sealed record FinancialArrangementRateShiftRequest(
    FinancialArrangementDefinition Definition,
    DateOnly? AsOfDate = null,
    DateTimeOffset? KnowledgeCutoff = null,
    IReadOnlyList<CashFlowCurvePin>? CurvePins = null);

/// <summary>Which contractual bound (on the basis the definition states) changed a period's interest under a shift.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArrangementRateBound>))]
public enum ArrangementRateBound { None, Floor, Cap }

/// <summary>
/// One interest period under one shift. <paramref name="UnboundedInterest"/> is the same period
/// calculated by the engine with the floor and cap removed, so <see cref="BoundEffect"/> is exactly
/// what the contractual bounds add (floor) or remove (cap). Amounts are positive payments for the
/// definition's perspective.
/// </summary>
public sealed record ArrangementRateShiftPeriod(
    DateOnly PaymentDate,
    DateOnly? AccrualStart,
    DateOnly? AccrualEnd,
    decimal OpeningBalance,
    string RateBasis,
    decimal Interest,
    decimal UnboundedInterest,
    decimal InterestDeltaVsBase,
    ArrangementRateBound Bound)
{
    public decimal BoundEffect => Interest - UnboundedInterest;
}

/// <summary>
/// The arrangement under one parallel shift of its projected reference rate. Observed fixings never
/// move. <paramref name="BoundEffect"/> is the total interest the floor adds or the cap removes.
/// </summary>
public sealed record ArrangementRateShiftScenario(
    [property: JsonConverter(typeof(JsonStringEnumConverter<StructuredCashFlowScenario>))] StructuredCashFlowScenario Scenario,
    int ShiftBasisPoints,
    bool Calculated,
    ArrangementCashFlowTotals? Totals,
    decimal? InterestDeltaVsBase,
    decimal? TotalPaymentsDeltaVsBase,
    decimal? BoundEffect,
    int FloorBindingPeriods,
    int CapBindingPeriods,
    IReadOnlyList<ArrangementRateShiftPeriod> Periods,
    string? EngineOutputHash,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics);

/// <summary>
/// A floating arrangement's contractual interest under the shared engine's parallel reference-rate
/// shifts, with the effect of its floor and cap (on the stated basis) separated period by period. It is a
/// deterministic what-if over contractual terms: not a risk measure, not a probability, not fair value.
/// </summary>
public sealed record FinancialArrangementRateShiftGrid(
    string DefinitionHash,
    DateOnly AsOfDate,
    string? IndexName,
    string Methodology,
    int CurveProjectedPeriods,
    int ObservedFixingPeriods,
    IReadOnlyList<ArrangementRateShiftScenario> Scenarios,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool IsFairValue => false;
    public bool IsRiskMeasure => false;
    public bool GrantsTransactionAuthority => false;
}

/// <summary>
/// Runs a floating arrangement through every parallel shift the shared engine defines and, when the
/// definition states a floor or cap, through the same shifts without them. Both runs are the engine's
/// own arithmetic; this class only aligns periods and labels the difference. Pure: no clock, I/O,
/// persistence, ledger or execution effects.
/// </summary>
public static class FinancialArrangementRateShifts
{
    /// <summary>The engine's parallel shifts, lowest first. <see cref="StructuredCashFlowScenario.Stress"/> needs an explicit path and is excluded.</summary>
    public static IReadOnlyList<(StructuredCashFlowScenario Scenario, int BasisPoints)> Shifts { get; } =
    [
        (StructuredCashFlowScenario.Down300, -300), (StructuredCashFlowScenario.Down200, -200), (StructuredCashFlowScenario.Down100, -100),
        (StructuredCashFlowScenario.Base, 0),
        (StructuredCashFlowScenario.Up100, 100), (StructuredCashFlowScenario.Up200, 200), (StructuredCashFlowScenario.Up300, 300)
    ];

    public const string Methodology =
        "Each shift adds a parallel amount to the pinned forward-curve value at every reset on or after the as-of date, before the "
        + "contractual spread is added and before the stated floor and cap are applied, exactly as the shared engine projects rate "
        + "scenarios. A reference-rate floor or cap bounds the shifted reference before the spread (in force on each reset date) is added; "
        + "an all-in floor or cap bounds reference plus spread. Observed fixings dated on or before the as-of date never move. Shifted reference rates are not truncated at zero; "
        + "only the contractual floor bounds the rate. The floor and cap effect of each period is the engine's interest with the "
        + "stated bounds less the engine's interest for the same terms with both bounds removed: positive means the floor raised "
        + "interest, negative means the cap lowered it. Principal does not depend on the rate in floating templates, so periods and "
        + "balances align across shifts. Deterministic what-if only: no probability, volatility, option value, fair value or risk limit.";

    public static FinancialArrangementRateShiftGrid Grid(FinancialArrangementRateShiftRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        var d = request.Definition;
        var hash = FinancialArrangementBuilder.Hash(d);
        var asOf = request.AsOfDate ?? d.StartDate;
        if (d.Floating is not { } floating || FinancialArrangementTemplates.Find(d.TemplateId) is not { FloatingRate: true })
            return new(hash, asOf, null, Methodology, 0, 0, [],
                [new("RateShiftsNotApplicable", ArrangementDiagnosticSeverity.Info, "floating", "Only a floating-rate arrangement has a projected reference rate to shift; fixed cash flows do not change.")]);

        var bounded = floating.Floor is not null || floating.Cap is not null || floating.BoundSteps is not null;
        var unboundedDefinition = bounded ? d with { Floating = floating with { Floor = null, Cap = null, BoundSteps = null } } : d;
        FinancialArrangementPreview Run(FinancialArrangementDefinition definition, StructuredCashFlowScenario scenario)
            => FinancialArrangementBuilder.Preview(new(definition, asOf, request.KnowledgeCutoff, scenario, request.CurvePins), calendars, curves);

        var basePreview = Run(d, StructuredCashFlowScenario.Base);
        if (!basePreview.IsCalculated || basePreview.Totals is null)
            return new(hash, asOf, floating.IndexName?.Trim(), Methodology, 0, 0, [],
                [.. basePreview.Diagnostics, new("BaseCaseNotCalculated", ArrangementDiagnosticSeverity.Error, "definition",
                    "The unshifted projection could not be calculated, so no shift is shown. Supply the missing fixings or pin a forward curve.")]);

        var sign = d.Perspective == ArrangementPerspective.Borrower ? -1m : 1m;
        var baseInterest = InterestLines(basePreview).ToDictionary(x => x.Key, x => sign * x.Value.Amount);
        var requirements = FinancialArrangementScenarios.FixingRequirements(
            new(d, asOf, request.KnowledgeCutoff, CurvePins: request.CurvePins), calendars, curves).Requirements
            .Where(r => r.PaymentInView).ToArray();
        var projected = requirements.Where(r => r.Status == ArrangementFixingStatus.ForwardCurveAvailable)
            .Select(r => r.PeriodId).Distinct().Count();
        var observed = requirements.Where(r => r.Status == ArrangementFixingStatus.Observed)
            .Select(r => r.PeriodId).Distinct().Count();
        var diagnostics = new List<ArrangementDiagnostic>(basePreview.Diagnostics);
        if (projected == 0)
            diagnostics.Add(new("NoProjectedResets", ArrangementDiagnosticSeverity.Info, "asOfDate",
                "Every period in view uses an observed fixing, so no shift changes the interest."));

        var scenarios = new List<ArrangementRateShiftScenario>();
        foreach (var (scenario, bps) in Shifts)
        {
            var shifted = scenario == StructuredCashFlowScenario.Base ? basePreview : Run(d, scenario);
            var unbounded = bounded ? Run(unboundedDefinition, scenario) : shifted;
            var issues = shifted.Diagnostics.Where(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported).ToList();
            if (bounded && !unbounded.IsCalculated)
                issues.AddRange(unbounded.Diagnostics.Where(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported)
                    .Select(x => x with { Code = "UnboundedComparisonNotCalculated", Message = $"Without floor and cap: {x.Message}" }));
            if (!shifted.IsCalculated || shifted.Totals is null || !unbounded.IsCalculated)
            {
                scenarios.Add(new(scenario, bps, false, null, null, null, null, 0, 0, [], null, issues));
                continue;
            }
            // The builder emits an interest line only for non-zero cash interest, so a rate pinned at exactly
            // 0% has no line on that side. Alignment is therefore judged on the engine's accrual periods, and a
            // period with a line on only one side counts the other side as zero interest.
            var boundedPeriods = AccrualPeriods(shifted);
            var unboundedPeriods = AccrualPeriods(unbounded);
            var periods = new List<ArrangementRateShiftPeriod>();
            if (!boundedPeriods.SetEquals(unboundedPeriods))
            {
                // Diverging schedules are refused, never zero-filled.
                var first = boundedPeriods.Except(unboundedPeriods).Concat(unboundedPeriods.Except(boundedPeriods)).Min();
                issues.Add(new("RateShiftPeriodsMisaligned", ArrangementDiagnosticSeverity.Error, "floating",
                    $"The {first.Item1:yyyy-MM-dd} accrual period has no counterpart without floor and cap; the bound effect is not reported."));
            }
            else
            {
                var boundedLines = InterestLines(shifted);
                var unboundedLines = InterestLines(unbounded);
                foreach (var key in boundedLines.Keys.Union(unboundedLines.Keys).Order())
                {
                    var line = boundedLines.GetValueOrDefault(key) ?? unboundedLines[key];
                    var interest = boundedLines.TryGetValue(key, out var b) ? sign * b.Amount : 0m;
                    var free = unboundedLines.TryGetValue(key, out var u) ? sign * u.Amount : 0m;
                    var effect = interest - free;
                    periods.Add(new(line.Date, line.AccrualStart, line.AccrualEnd, line.OpeningBalance ?? 0m, line.RateBasis, interest, free,
                        interest - baseInterest.GetValueOrDefault(key),
                        effect > 0 ? ArrangementRateBound.Floor : effect < 0 ? ArrangementRateBound.Cap : ArrangementRateBound.None));
                }
            }
            if (issues.Count > 0)
            {
                scenarios.Add(new(scenario, bps, false, null, null, null, null, 0, 0, [], null, issues));
                continue;
            }
            scenarios.Add(new(scenario, bps, true, shifted.Totals,
                shifted.Totals.Interest - basePreview.Totals.Interest,
                shifted.Totals.TotalPayments - basePreview.Totals.TotalPayments,
                periods.Sum(p => p.BoundEffect),
                periods.Count(p => p.Bound == ArrangementRateBound.Floor),
                periods.Count(p => p.Bound == ArrangementRateBound.Cap),
                periods, shifted.EngineResult?.Evidence.OutputHash, issues));
        }
        return new(hash, asOf, floating.IndexName.Trim(), Methodology, projected, observed, scenarios, diagnostics);
    }

    private static Dictionary<(DateOnly, DateOnly?), ArrangementCashFlowLine> InterestLines(FinancialArrangementPreview preview)
        => preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
            .ToDictionary(l => (l.Date, l.AccrualStart));

    /// <summary>The engine's accrual periods (payment date, accrual start), with or without cash interest.</summary>
    private static HashSet<(DateOnly, DateOnly?)> AccrualPeriods(FinancialArrangementPreview preview)
        => (preview.EngineResult?.Events ?? []).Where(e => e.AccrualStart is not null)
            .Select(e => (e.Date, e.AccrualStart)).ToHashSet();
}
