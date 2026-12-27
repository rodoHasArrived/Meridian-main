using System.Text.Json.Serialization;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>The single term of the alternative that a break-even solve varies.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArrangementBreakEvenTerm>))]
public enum ArrangementBreakEvenTerm
{
    /// <summary>The alternative's fixed contractual rate (fixed-rate templates without rate revisions).</summary>
    FixedRate,
    /// <summary>The alternative's spread over its reference index (floating-rate template).</summary>
    FloatingSpread,
    /// <summary>An additional fixed-amount upfront fee charged on the alternative's start date.</summary>
    UpfrontFee
}

/// <summary>
/// Solve one term of <paramref name="Alternative"/> so its discounted payments equal those of
/// <paramref name="Baseline"/> at one analytical discount rate. Both arrangements must fund the same
/// principal on the same start date from the same perspective and currency. <paramref name="Term"/> is
/// required in JSON: an omitted term is refused rather than defaulting to the fixed rate.
/// </summary>
public sealed record FinancialArrangementBreakEvenRequest(
    FinancialArrangementDefinition Baseline,
    FinancialArrangementDefinition Alternative,
    [property: JsonRequired] ArrangementBreakEvenTerm Term,
    decimal? DiscountRate,
    ArrangementRateUnit? DiscountRateUnit,
    DateTimeOffset? KnowledgeCutoff = null,
    StructuredCashFlowScenario RateScenario = StructuredCashFlowScenario.Base,
    IReadOnlyList<CashFlowCurvePin>? CurvePins = null);

/// <summary>
/// A break-even term. <see cref="SolvedValue"/> is in <see cref="Unit"/>: the alternative's rate unit
/// for a rate or spread, the currency for an upfront fee. The solved definition is a new hypothetical
/// definition; neither input is changed and nothing is recorded, offered or priced at fair value.
/// </summary>
/// <remarks>
/// <para><c>StatedValue</c>: The alternative's own value of the solved term (zero for an additional upfront fee).</para>
/// <para><c>Residual</c>: Achieved minus baseline discounted payments after re-calculating the solved definition. A residual above <c>Tolerance</c> is a blocking diagnostic, so the result is not solved.</para>
/// </remarks>
public sealed record FinancialArrangementBreakEven(
    ArrangementBreakEvenTerm Term,
    string? Unit,
    decimal? StatedValue,
    decimal? SolvedValue,
    decimal? ChangeFromStated,
    DateOnly? AsOfDate,
    decimal? DiscountRateFraction,
    decimal? BaselinePresentValue,
    decimal? AlternativePresentValue,
    decimal? AchievedPresentValue,
    decimal? Residual,
    decimal? Tolerance,
    FinancialArrangementDefinition? SolvedDefinition,
    string? SolvedDefinitionHash,
    int Evaluations,
    string Methodology,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool IsFairValue => false;
    public bool IsSolved => SolvedValue is not null
        && Diagnostics.All(d => d.Severity is not (ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported));
}

/// <summary>
/// Finds the value of one alternative term at which two arrangements cost the same in discounted
/// payments. It reuses the builder preview for every evaluation and the comparison's analytical
/// present value, so the solve adds no calculation path of its own: cash flows, fees, fixings and
/// curves are exactly what a preview of the solved definition shows. Pure and hypothetical.
/// </summary>
public static class FinancialArrangementBreakEvenSolver
{
    public const string UpfrontFeeId = "break-even-upfront-fee";

    /// <summary>Lowest and highest rate or spread searched, as fractions.</summary>
    public const decimal SearchLow = 0m, SearchHigh = 1m;

    // Bisection stops at 1e-16 of a fraction, so rate rounding moves discounted payments by far less than a cent
    // even on very large principals; a residual above the bound still blocks the result.
    private const decimal Precision = 0.0000000000000001m;
    private const int SolvedDecimals = 16;
    private const int MaxIterations = 120;

    public const string Methodology =
        "Break-even equates discounted payments: each payment on or after the common start date is discounted at one user-supplied "
        + "annual-compounded rate over Act/365F years (the comparison's analytical present value), excluding the identical principal advance and "
        + "non-cash capitalized interest. A rate or spread is searched between 0% and 100% by bisection over full re-calculations of the "
        + "alternative and is monotone non-decreasing there; an upfront fee is the start-date present-value gap rounded to the currency's minor unit. "
        + "The solved definition is re-calculated and its residual reported. Analytical only: not fair value, no credit, curve or optionality adjustment.";

    public static FinancialArrangementBreakEven Solve(FinancialArrangementBreakEvenRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var diagnostics = new List<ArrangementDiagnostic>();
        void Add(string code, ArrangementDiagnosticSeverity severity, string field, string message) => diagnostics.Add(new(code, severity, field, message));
        var term = request.Term;
        FinancialArrangementBreakEven Refused(DateOnly? asOfDate = null, decimal? discountFraction = null, decimal? baselinePv = null,
            decimal? alternativePv = null, decimal? stated = null, string? unit = null, int evaluations = 0)
            => new(term, unit, stated, null, null, asOfDate, discountFraction, baselinePv, alternativePv, null, null, null, null, null,
                evaluations, Methodology, diagnostics);

        if (!Enum.IsDefined(term))
        {
            Add("BreakEvenTermUnknown", ArrangementDiagnosticSeverity.Error, "term", "Solve the FixedRate, FloatingSpread or UpfrontFee term.");
            return Refused();
        }
        if (request.Baseline is not { } baseline || request.Alternative is not { } alternative)
        {
            Add("BreakEvenArrangementsRequired", ArrangementDiagnosticSeverity.Error, "alternative", "A baseline and an alternative arrangement are required.");
            return Refused();
        }
        if (!string.Equals(baseline.Currency, alternative.Currency, StringComparison.OrdinalIgnoreCase))
            Add("CurrencyMismatch", ArrangementDiagnosticSeverity.Error, "alternative.currency",
                "Arrangements in different currencies are not compared; amounts are never converted without an explicit FX methodology.");
        if (baseline.Perspective != alternative.Perspective)
            Add("PerspectiveMismatch", ArrangementDiagnosticSeverity.Error, "alternative.perspective", "Solve from one perspective (both lender or both borrower).");
        if (baseline.Principal != alternative.Principal || baseline.StartDate != alternative.StartDate
            || !FinancialArrangementDelayedDraw.Advances(baseline).SequenceEqual(FinancialArrangementDelayedDraw.Advances(alternative)))
            Add("FundingMismatch", ArrangementDiagnosticSeverity.Error, "alternative",
                "Break-even compares offers for the same funding: both must advance the same principal on the same dates.");
        decimal? discount = null;
        if (request.DiscountRate is null)
            Add("DiscountRateRequired", ArrangementDiagnosticSeverity.Error, "discountRate", "State the analytical discount rate; no default is assumed.");
        else if ((discount = FinancialArrangementBuilder.ToFraction(request.DiscountRate, request.DiscountRateUnit)) is null)
            Add("RateUnitRequired", ArrangementDiagnosticSeverity.Error, "discountRateUnit", "State the discount rate's unit.");
        else if (discount is < 0m or > 1m)
            Add("DiscountRateOutOfRange", ArrangementDiagnosticSeverity.Error, "discountRate", "The analytical discount rate must lie between 0% and 100%.");

        var template = FinancialArrangementTemplates.Find(alternative.TemplateId);
        string? unit = term == ArrangementBreakEvenTerm.UpfrontFee ? alternative.Currency?.ToUpperInvariant() : alternative.RateUnit?.ToString();
        decimal? stated = term switch
        {
            ArrangementBreakEvenTerm.FixedRate => alternative.FixedRate,
            ArrangementBreakEvenTerm.FloatingSpread => alternative.Floating?.Spread,
            _ => 0m
        };
        switch (term)
        {
            case ArrangementBreakEvenTerm.FixedRate when template is null || template.FloatingRate:
                Add("BreakEvenTermNotApplicable", ArrangementDiagnosticSeverity.Unsupported, "term", "A fixed rate can be solved only for a fixed-rate template.");
                break;
            case ArrangementBreakEvenTerm.FixedRate when alternative.RateRevisions is { Count: > 0 }:
                Add("BreakEvenWithRateRevisionsUnsupported", ArrangementDiagnosticSeverity.Unsupported, "alternative.rateRevisions",
                    "With dated rate revisions, which rate to solve is ambiguous; solve an alternative without revisions.");
                break;
            case ArrangementBreakEvenTerm.FloatingSpread when template is not { FloatingRate: true }:
                Add("BreakEvenTermNotApplicable", ArrangementDiagnosticSeverity.Unsupported, "term", "A spread can be solved only for a floating-rate template.");
                break;
            case ArrangementBreakEvenTerm.UpfrontFee when (alternative.Fees ?? []).Any(f => f is not null && f.FeeId == UpfrontFeeId):
                Add("FeeIdDuplicate", ArrangementDiagnosticSeverity.Error, "alternative.fees", $"The fee identifier {UpfrontFeeId} is reserved for the solved fee.");
                break;
        }
        if (diagnostics.Count > 0)
            return Refused(stated: stated, unit: unit);

        var asOf = baseline.StartDate;
        var r = discount!.Value;
        var evaluations = 0;
        var decimals = CurrencyMinorUnits.GetPrecision(alternative.Currency);
        (decimal? Pv, FinancialArrangementPreview Preview) Evaluate(FinancialArrangementDefinition definition)
        {
            evaluations++;
            var preview = FinancialArrangementBuilder.Preview(
                new(definition, asOf, request.KnowledgeCutoff, request.RateScenario, request.CurvePins), calendars, curves);
            return (preview.IsCalculated ? FinancialArrangementAnalysis.PresentValue(preview.CashFlows, asOf, r, definition.Perspective) : null, preview);
        }
        bool Calculated((decimal? Pv, FinancialArrangementPreview Preview) result, string role)
        {
            if (result.Pv is not null)
                return true;
            Add($"{role}NotCalculated", ArrangementDiagnosticSeverity.Error, role.ToLowerInvariant(),
                $"The {role.ToLowerInvariant()} could not be calculated at its stated terms: "
                + string.Join(" ", result.Preview.Diagnostics.Where(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported)
                    .Select(x => $"{x.Code}: {x.Message}")));
            return false;
        }

        var baselineResult = Evaluate(baseline);
        var alternativeResult = Evaluate(alternative);
        var baselineOk = Calculated(baselineResult, "Baseline");
        var alternativeOk = Calculated(alternativeResult, "Alternative");
        if (!baselineOk || !alternativeOk)
            return Refused(asOf, r, baselineResult.Pv, alternativeResult.Pv, stated, unit, evaluations);
        var target = baselineResult.Pv!.Value;
        var statedPv = alternativeResult.Pv!.Value;

        decimal solved;
        FinancialArrangementDefinition solvedDefinition;
        if (term == ArrangementBreakEvenTerm.UpfrontFee)
        {
            // A start-date fee is undiscounted at the start-date as-of, so the fee is the gap itself.
            var gap = decimal.Round(target - statedPv, decimals, MidpointRounding.AwayFromZero);
            if (gap < 0)
            {
                Add("BreakEvenNoNonnegativeFee", ArrangementDiagnosticSeverity.Error, "term",
                    $"At stated terms the alternative's discounted payments already exceed the baseline's by {(-gap).ToString($"N{decimals}")}; no nonnegative upfront fee equalizes them.");
                return Refused(asOf, r, target, statedPv, stated, unit, evaluations);
            }
            solved = gap;
            solvedDefinition = gap == 0 ? alternative : alternative with
            {
                Fees = [.. alternative.Fees ?? [], new ArrangementFee(UpfrontFeeId, ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, gap)]
            };
        }
        else
        {
            var factor = alternative.RateUnit switch
            {
                ArrangementRateUnit.Percent => 100m,
                ArrangementRateUnit.BasisPoints => 10000m,
                _ => 1m
            };
            FinancialArrangementDefinition WithFraction(decimal fraction) => term == ArrangementBreakEvenTerm.FixedRate
                ? alternative with { FixedRate = fraction * factor }
                : alternative with { Floating = alternative.Floating! with { Spread = fraction * factor } };
            decimal? Gap(decimal fraction) => Evaluate(WithFraction(fraction)).Pv - target;

            var low = SearchLow;
            var high = SearchHigh;
            if (Gap(low) is not { } lowGap || Gap(high) is not { } highGap)
            {
                Add("BreakEvenEvaluationFailed", ArrangementDiagnosticSeverity.Error, "term",
                    "The alternative could not be calculated at the ends of the 0%–100% search range.");
                return Refused(asOf, r, target, statedPv, stated, unit, evaluations);
            }
            if (lowGap > highGap)
            {
                Add("BreakEvenNotMonotonic", ArrangementDiagnosticSeverity.Unsupported, "term",
                    "Discounted payments fall as the term rises, so a bisection solve is not defined for this alternative.");
                return Refused(asOf, r, target, statedPv, stated, unit, evaluations);
            }
            if (lowGap > 0 || highGap < 0)
            {
                Add(lowGap > 0 ? "BreakEvenBelowSearchRange" : "BreakEvenAboveSearchRange", ArrangementDiagnosticSeverity.Error, "term",
                    lowGap > 0
                        ? "Even at 0% the alternative's discounted payments exceed the baseline's; no break-even exists in the 0%–100% range."
                        : "Even at 100% the alternative's discounted payments fall short of the baseline's (for example under a binding cap); no break-even exists in range.");
                return Refused(asOf, r, target, statedPv, stated, unit, evaluations);
            }
            for (var i = 0; i < MaxIterations && high - low > Precision; i++)
            {
                var mid = (low + high) / 2m;
                if (Gap(mid) is not { } midGap)
                {
                    Add("BreakEvenEvaluationFailed", ArrangementDiagnosticSeverity.Error, "term", $"The alternative could not be calculated at {mid * factor} {alternative.RateUnit}.");
                    return Refused(asOf, r, target, statedPv, stated, unit, evaluations);
                }
                if (midGap < 0)
                    low = mid;
                else
                    high = mid;
            }
            var fractionSolved = decimal.Round((low + high) / 2m, SolvedDecimals, MidpointRounding.AwayFromZero);
            solved = fractionSolved * factor;
            solvedDefinition = WithFraction(fractionSolved);
        }

        var achieved = Evaluate(solvedDefinition);
        if (!Calculated(achieved, "Alternative"))
            return Refused(asOf, r, target, statedPv, stated, unit, evaluations);
        var residual = achieved.Pv!.Value - target;
        // A solved fee is rounded to the currency's minor unit and a solved rate to sixteen decimals of a fraction; one minor
        // unit per cash date bounds the residual. A result outside the bound is blocking, so it is never offered as solved terms.
        var tolerance = new decimal(1, 0, 0, false, (byte)decimals) * Math.Max(1, achieved.Preview.CashFlows
            .Where(l => l.Component is not (ArrangementCashFlowComponent.CapitalizedInterest or ArrangementCashFlowComponent.Drawdown)).Select(l => l.Date).Distinct().Count());
        if (Math.Abs(residual) > tolerance)
            Add("BreakEvenResidualAboveTolerance", ArrangementDiagnosticSeverity.Error, "term",
                $"The solved definition misses the baseline by {residual.ToString($"N{decimals + 2}")}, more than the {tolerance.ToString($"N{decimals}")} bound of one minor unit of the currency per cash date; inspect the alternative for discontinuities.");
        Add("BreakEvenIsAnalytical", ArrangementDiagnosticSeverity.Info, "methodology",
            "The solved value equalizes discounted payments at the stated discount rate only; it is not a price, offer or fair value.");
        return new(term, unit, stated, solved, solved - stated, asOf, r, target, statedPv, achieved.Pv, residual, tolerance,
            solvedDefinition, FinancialArrangementBuilder.Hash(solvedDefinition), evaluations, Methodology, diagnostics);
    }
}
