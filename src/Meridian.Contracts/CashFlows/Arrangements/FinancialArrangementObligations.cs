using System.Text.Json.Serialization;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// One alternative's contractual cash on one payment date, on the same basis as
/// <see cref="ArrangementCashFlowTotals"/>: a payment by the borrower (a receipt by the lender) is
/// positive. Capitalized interest is not cash and is excluded.
/// </summary>
public sealed record ArrangementPeriodAmounts(decimal Interest, decimal Principal, decimal Fees)
{
    public decimal Net => Interest + Principal + Fees;
}

/// <remarks>
/// <para><c>Amounts</c>: One entry per alternative, in request order. An alternative with nothing due on the date has zeros.</para>
/// <para><c>Deltas</c>: Alternative minus the first (baseline) alternative; null for the baseline itself.</para>
/// <para><c>CumulativeNetDelta</c>: Running sum of net deltas through this date; null for the baseline.</para>
/// </remarks>
public sealed record ArrangementPeriodComparisonRow(
    DateOnly Date,
    IReadOnlyList<ArrangementPeriodAmounts> Amounts,
    IReadOnlyList<ArrangementPeriodAmounts?> Deltas,
    IReadOnlyList<decimal?> CumulativeNetDelta);

/// <summary>
/// Proof that the period deltas for one alternative add back to the comparison's total deltas, and
/// a description of when the difference arises. A positive cumulative delta means the alternative
/// has paid more than the baseline by that date.
/// </summary>
/// <remarks>
/// <para><c>CumulativeSignChanges</c>: Dates on which the running net difference crosses from paying more to paying less than the baseline, or back.</para>
/// </remarks>
public sealed record ArrangementPeriodReconciliation(
    int AlternativeIndex,
    string Name,
    decimal InterestDelta,
    decimal PrincipalDelta,
    decimal FeesDelta,
    decimal NetDelta,
    decimal TotalsInterestDelta,
    decimal TotalsPrincipalDelta,
    decimal TotalsFeesDelta,
    decimal TotalsPaymentsDelta,
    bool Reconciles,
    DateOnly? FirstDivergenceDate,
    IReadOnlyList<DateOnly> CumulativeSignChanges,
    decimal LargestCumulativeExcess,
    DateOnly? LargestCumulativeExcessDate,
    decimal LargestCumulativeShortfall,
    DateOnly? LargestCumulativeShortfallDate);

/// <summary>
/// The summary comparison explained date by date. Built from exactly the previews the summary
/// totals came from; every reconciliation must hold or the explanation is reported incomplete.
/// </summary>
public sealed record FinancialArrangementPeriodComparison(
    FinancialArrangementComparison Summary,
    IReadOnlyList<ArrangementPeriodComparisonRow> Periods,
    IReadOnlyList<ArrangementPeriodReconciliation> Reconciliations,
    string Methodology,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool IsFairValue => false;
    public bool IsComplete => Periods.Count > 0 && Reconciliations.Count > 0 && Reconciliations.All(r => r.Reconciles);
}

[JsonConverter(typeof(JsonStringEnumConverter<ArrangementLadderBucket>))]
public enum ArrangementLadderBucket { Month, Quarter, Year }

/// <summary>
/// How an amount is known. <see cref="Contractual"/> follows from stated terms or an observed
/// fixing with provenance; <see cref="ProjectedFromCurve"/> depends on a pinned forward curve for a
/// reset after the as-of date and changes when the curve does. <see cref="ProjectedFromAssumedDraws"/>
/// rests on a delayed-draw schedule the borrower can still change; it takes precedence when the amount
/// also depends on a curve. Contingent rights (calls) are never amounts in the ladder; they are listed
/// on their source.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArrangementObligationCertainty>))]
public enum ArrangementObligationCertainty { Contractual, ProjectedFromCurve, ProjectedFromAssumedDraws }

/// <summary><see cref="Advance"/> is the principal exchanged on a start date or stated draw date on or after the as-of date.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArrangementObligationComponent>))]
public enum ArrangementObligationComponent { Advance, Interest, Principal, Fee }

/// <remarks>
/// <para><c>Arrangements</c>: One to 25 hypothetical arrangements. Lender and borrower arrangements may be mixed; each line keeps its own direction.</para>
/// <para><c>AsOfDate</c>: Required. Cash dated earlier is excluded, and resets after it need a pinned forward curve.</para>
/// <para><c>CurvePins</c>: Governed forward curves; each arrangement uses only pinned curves in its own currency.</para>
/// </remarks>
public sealed record FinancialArrangementObligationLadderRequest(
    IReadOnlyList<FinancialArrangementDefinition> Arrangements,
    DateOnly? AsOfDate = null,
    DateTimeOffset? KnowledgeCutoff = null,
    ArrangementLadderBucket Bucket = ArrangementLadderBucket.Month,
    StructuredCashFlowScenario RateScenario = StructuredCashFlowScenario.Base,
    IReadOnlyList<CashFlowCurvePin>? CurvePins = null);

/// <summary>
/// One dated obligation in its native currency. <paramref name="CashAmount"/> is signed for the
/// analyst holding the arrangement: positive is cash received, negative is cash paid.
/// </summary>
public sealed record ArrangementObligationLine(
    int ArrangementIndex,
    DateOnly Date,
    string Currency,
    ArrangementObligationComponent Component,
    string ComponentId,
    ArrangementObligationCertainty Certainty,
    decimal CashAmount,
    string Basis);

/// <summary>
/// Signed component sums for one currency, bucket and certainty. <see cref="Receipts"/> and
/// <see cref="Payments"/> are magnitudes of the positive and negative lines respectively.
/// </summary>
public sealed record ArrangementLadderRow(
    string Currency,
    DateOnly BucketStart,
    DateOnly BucketEnd,
    ArrangementObligationCertainty Certainty,
    decimal Advances,
    decimal Interest,
    decimal Principal,
    decimal Fees,
    decimal Receipts,
    decimal Payments,
    int LineCount)
{
    public decimal Net => Receipts - Payments;
}

/// <summary>Per-currency totals. Different currencies are never added together.</summary>
public sealed record ArrangementLadderCurrencyTotal(
    string Currency,
    decimal ContractualNet,
    decimal ProjectedNet,
    decimal Receipts,
    decimal Payments)
{
    public decimal Net => ContractualNet + ProjectedNet;
}

/// <remarks>
/// <para><c>NetCash</c>: Signed sum of this arrangement's ladder lines, including any advance; null when excluded.</para>
/// <para><c>Reconciles</c>: The ladder lines, less any advance, equal the preview's total payments in the arrangement's direction.</para>
/// <para><c>ExcludedContingencies</c>: Rights retained by the terms but deliberately not projected as cash.</para>
/// </remarks>
public sealed record ArrangementLadderSource(
    int Index,
    string Name,
    string DefinitionHash,
    string Currency,
    ArrangementPerspective Perspective,
    bool Included,
    decimal? AdvanceAmount,
    decimal? NetCash,
    bool Reconciles,
    IReadOnlyList<string> ExcludedContingencies,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics);

/// <summary>
/// Expected contractual obligations across several hypothetical arrangements, by native currency,
/// period and certainty. It is a forecast of modeled cash, not settled cash, not fair value and
/// not an instruction: nothing is booked, reserved, posted or paid.
/// </summary>
public sealed record FinancialArrangementObligationLadder(
    DateOnly? AsOfDate,
    ArrangementLadderBucket Bucket,
    IReadOnlyList<ArrangementLadderRow> Rows,
    IReadOnlyList<ArrangementLadderCurrencyTotal> CurrencyTotals,
    IReadOnlyList<ArrangementLadderSource> Sources,
    IReadOnlyList<ArrangementObligationLine> Lines,
    string Methodology,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool IsSettledCash => false;
    public bool IsFairValue => false;
    public bool GrantsTransactionAuthority => false;
    public bool IsComplete => Sources.Count > 0 && Sources.All(s => s.Included && s.Reconciles)
        && !Diagnostics.Any(d => d.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported);
}

/// <summary>
/// Explains comparisons by period and lays several arrangements' obligations on one dated ladder.
/// Both read only the shared builder's previews (and so the shared contractual engine); neither
/// recalculates interest, principal or fees, converts currency, or changes any record.
/// </summary>
public static class FinancialArrangementObligations
{
    public const int MaximumLadderArrangements = 25;

    public const string PeriodComparisonMethodology =
        "Each alternative's preview cash lines (interest, principal and fees; capitalized interest is not cash and delayed draws are proceeds, not payments) are summed by payment date "
        + "on the comparison's common perspective, where a payment by the borrower is positive. Each delta is the alternative minus the first "
        + "(baseline) alternative on that date, and the cumulative delta is the running sum of net deltas. The period deltas must add back "
        + "exactly to the summary total deltas. Dates are not discounted or shifted, and amounts are never converted between currencies.";

    public const string LadderMethodology =
        "Each arrangement is previewed from the common as-of date through the shared contractual engine. Cash lines dated on or after the "
        + "as-of date are signed for the holder (lender receipts and borrower proceeds are positive; lender advances and borrower payments are "
        + "negative). A start date on or after the as-of date adds the principal advance; a delayed-draw loan adds each stated draw instead. Interest on a reset after the as-of date depends on a "
        + "pinned forward curve and is labelled projected; terms and observed fixings are contractual. While a commitment can still be drawn, its draws and "
        + "the interest, principal and commitment fees that depend on them are labelled as resting on the assumed draw schedule. Call rights are listed, never assumed "
        + "exercised. Lines are grouped by native currency and calendar bucket. Currencies are never combined, and capitalized interest is not cash. "
        + "Modeled obligations only: not settled cash, not fair value, and not available liquidity.";

    /// <summary>Explains a same-currency, same-perspective comparison date by date.</summary>
    public static FinancialArrangementPeriodComparison ComparePeriods(FinancialArrangementComparisonRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (summary, previews) = FinancialArrangementAnalysis.CompareWithPreviews(request, calendars, curves);
        var diagnostics = new List<ArrangementDiagnostic>();
        if (summary.Rows.Count == 0 || previews.Count != summary.Rows.Count)
            return new(summary, [], [], PeriodComparisonMethodology, diagnostics);
        if (summary.Rows.Any(r => !r.Calculated || r.Totals is null))
        {
            diagnostics.Add(new("PeriodComparisonIncomplete", ArrangementDiagnosticSeverity.Error, "alternatives",
                "Every alternative must be calculated before differences can be explained by period; partial explanations are not produced."));
            return new(summary, [], [], PeriodComparisonMethodology, diagnostics);
        }

        var perspective = summary.Perspective ?? ArrangementPerspective.Lender;
        decimal Normalize(decimal amount) => perspective == ArrangementPerspective.Borrower ? -amount : amount;
        var byDate = previews.Select(p => p.CashFlows
                .Where(l => l.Component is not (ArrangementCashFlowComponent.CapitalizedInterest or ArrangementCashFlowComponent.Drawdown))
                .GroupBy(l => l.Date)
                .ToDictionary(g => g.Key, g => new ArrangementPeriodAmounts(
                    g.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Sum(l => Normalize(l.Amount)),
                    g.Where(l => l.Component == ArrangementCashFlowComponent.Principal).Sum(l => Normalize(l.Amount)),
                    g.Where(l => l.Component == ArrangementCashFlowComponent.Fee).Sum(l => Normalize(l.Amount)))))
            .ToArray();
        var zero = new ArrangementPeriodAmounts(0m, 0m, 0m);
        var dates = byDate.SelectMany(d => d.Keys).Distinct().Order().ToArray();
        var running = new decimal[previews.Count];
        var rows = new List<ArrangementPeriodComparisonRow>(dates.Length);
        foreach (var date in dates)
        {
            var amounts = byDate.Select(d => d.GetValueOrDefault(date, zero)).ToArray();
            var deltas = new ArrangementPeriodAmounts?[amounts.Length];
            var cumulative = new decimal?[amounts.Length];
            for (var i = 1; i < amounts.Length; i++)
            {
                deltas[i] = new(amounts[i].Interest - amounts[0].Interest, amounts[i].Principal - amounts[0].Principal, amounts[i].Fees - amounts[0].Fees);
                running[i] += deltas[i]!.Net;
                cumulative[i] = running[i];
            }
            rows.Add(new(date, amounts, deltas, cumulative));
        }

        var baseline = summary.Rows[0].Totals!;
        var reconciliations = new List<ArrangementPeriodReconciliation>();
        for (var i = 1; i < previews.Count; i++)
        {
            var totals = summary.Rows[i].Totals!;
            var interest = rows.Sum(r => r.Deltas[i]!.Interest);
            var principal = rows.Sum(r => r.Deltas[i]!.Principal);
            var fees = rows.Sum(r => r.Deltas[i]!.Fees);
            var net = rows.Sum(r => r.Deltas[i]!.Net);
            var expected = (Interest: totals.Interest - baseline.Interest, Principal: totals.Principal - baseline.Principal,
                Fees: totals.Fees - baseline.Fees, Payments: totals.TotalPayments - baseline.TotalPayments);
            var reconciles = interest == expected.Interest && principal == expected.Principal && fees == expected.Fees && net == expected.Payments;
            var signChanges = new List<DateOnly>();
            var lastSign = 0;
            DateOnly? firstDivergence = null, excessDate = null, shortfallDate = null;
            decimal excess = 0m, shortfall = 0m;
            foreach (var row in rows)
            {
                if (firstDivergence is null && row.Deltas[i]!.Net != 0m)
                    firstDivergence = row.Date;
                var value = row.CumulativeNetDelta[i]!.Value;
                var sign = Math.Sign(value);
                if (sign != 0 && lastSign != 0 && sign != lastSign)
                    signChanges.Add(row.Date);
                if (sign != 0)
                    lastSign = sign;
                if (value > excess)
                { excess = value; excessDate = row.Date; }
                if (value < shortfall)
                { shortfall = value; shortfallDate = row.Date; }
            }
            reconciliations.Add(new(i, summary.Rows[i].Name, interest, principal, fees, net,
                expected.Interest, expected.Principal, expected.Fees, expected.Payments, reconciles,
                firstDivergence, signChanges, excess, excessDate, shortfall, shortfallDate));
            if (!reconciles)
                diagnostics.Add(new("PeriodDeltasDoNotReconcile", ArrangementDiagnosticSeverity.Error, "alternatives",
                    $"The period differences for '{summary.Rows[i].Name}' do not add back to its total differences; the explanation is withheld as incomplete."));
        }
        return new(summary, rows, reconciliations, PeriodComparisonMethodology, diagnostics);
    }

    /// <summary>Lays the obligations of several hypothetical arrangements on one dated, per-currency ladder.</summary>
    public static FinancialArrangementObligationLadder Ladder(FinancialArrangementObligationLadderRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var diagnostics = new List<ArrangementDiagnostic>();
        var arrangements = request.Arrangements ?? [];
        if (arrangements.Count is < 1 or > MaximumLadderArrangements || arrangements.Any(a => a is null))
            diagnostics.Add(new("ArrangementsCount", ArrangementDiagnosticSeverity.Error, "arrangements",
                $"Supply between one and {MaximumLadderArrangements} arrangements."));
        if (request.AsOfDate is null)
            diagnostics.Add(new("AsOfDateRequired", ArrangementDiagnosticSeverity.Error, "asOfDate",
                "State the as-of date. Arrangements starting on different dates have no implied common view."));
        if (!Enum.IsDefined(request.Bucket))
            diagnostics.Add(new("BucketUnknown", ArrangementDiagnosticSeverity.Error, "bucket", "Use Month, Quarter or Year buckets."));
        if (!Enum.IsDefined(request.RateScenario))
            diagnostics.Add(new("RateScenarioUnknown", ArrangementDiagnosticSeverity.Error, "rateScenario", "Unknown rate scenario."));
        if (diagnostics.Count > 0)
            return new(request.AsOfDate, request.Bucket, [], [], [], [], LadderMethodology, diagnostics);

        var asOf = request.AsOfDate!.Value;
        var lines = new List<ArrangementObligationLine>();
        var sources = new List<ArrangementLadderSource>();
        for (var index = 0; index < arrangements.Count; index++)
        {
            var definition = arrangements[index];
            var currency = (definition.Currency ?? "").Trim().ToUpperInvariant();
            var ownCurves = (curves ?? []).Where(c => string.Equals(c.Definition.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToArray();
            FinancialArrangementPreview preview;
            try
            {
                preview = FinancialArrangementBuilder.Preview(new(definition, asOf, request.KnowledgeCutoff, request.RateScenario, request.CurvePins), calendars, ownCurves);
            }
            catch (OverflowException)
            {
                sources.Add(new(index, definition.Name ?? "", FinancialArrangementBuilder.Hash(definition), currency, definition.Perspective, false, null, null, false,
                    Contingencies(definition, asOf), [new("NumericRangeExceeded", ArrangementDiagnosticSeverity.Error, "definition", "The arrangement exceeds the supported decimal range.")]));
                continue;
            }
            var contingencies = Contingencies(definition, asOf);
            if (!preview.IsCalculated || preview.Totals is null)
            {
                sources.Add(new(index, definition.Name ?? "", preview.DefinitionHash, currency, definition.Perspective, false, null, null, false,
                    contingencies, preview.Diagnostics));
                continue;
            }

            var own = new List<ArrangementObligationLine>();
            decimal? advance = null;
            if (definition.DelayedDraw is null && definition.StartDate >= asOf)
            {
                // The lender pays the principal out; the borrower receives it as proceeds.
                advance = definition.Perspective == ArrangementPerspective.Lender ? -definition.Principal : definition.Principal;
                own.Add(new(index, definition.StartDate, currency, ArrangementObligationComponent.Advance, "principal-advance",
                    ArrangementObligationCertainty.Contractual, advance.Value, "Advance:StartDate"));
            }
            // Payment-in-kind: a curve-dependent capitalization changes the accreted balance, so every later
            // interest payment and the principal repaid on or after it inherit that curve dependence.
            var firstProjectedCapitalization = preview.CashFlows
                .Where(l => l.Component == ArrangementCashFlowComponent.CapitalizedInterest && DependsOnCurve(definition, l, asOf))
                .Select(l => (DateOnly?)l.Date)
                .Min();
            foreach (var line in preview.CashFlows.Where(l => l.Component != ArrangementCashFlowComponent.CapitalizedInterest))
            {
                var component = line.Component switch
                {
                    ArrangementCashFlowComponent.Interest => ArrangementObligationComponent.Interest,
                    ArrangementCashFlowComponent.Principal => ArrangementObligationComponent.Principal,
                    ArrangementCashFlowComponent.Fee => ArrangementObligationComponent.Fee,
                    ArrangementCashFlowComponent.Drawdown => ArrangementObligationComponent.Advance,
                    _ => (ArrangementObligationComponent?)null
                };
                if (component is null)
                {
                    own.Clear();
                    break;
                }
                var inheritsProjectedBalance = firstProjectedCapitalization is { } capitalized
                    && (line.Component == ArrangementCashFlowComponent.Principal ? line.Date >= capitalized
                        : line.Component == ArrangementCashFlowComponent.Interest && line.Date > capitalized);
                var certainty = FinancialArrangementDelayedDraw.DependsOnAssumedDraws(definition, line, asOf)
                    ? ArrangementObligationCertainty.ProjectedFromAssumedDraws
                    : inheritsProjectedBalance
                    || (line.Component == ArrangementCashFlowComponent.Interest && DependsOnCurve(definition, line, asOf))
                    ? ArrangementObligationCertainty.ProjectedFromCurve
                    : ArrangementObligationCertainty.Contractual;
                own.Add(new(index, line.Date, currency, component.Value, line.ComponentId, certainty, line.Amount, line.RateBasis));
            }
            if (definition.DelayedDraw is not null && own.Any(l => l.Component == ArrangementObligationComponent.Advance))
                advance = own.Where(l => l.Component == ArrangementObligationComponent.Advance).Sum(l => l.CashAmount);
            var direction = definition.Perspective == ArrangementPerspective.Borrower ? -1m : 1m;
            var expected = direction * preview.Totals.TotalPayments;
            var reconciles = own.Count > 0 && own.Where(l => l.Component != ArrangementObligationComponent.Advance).Sum(l => l.CashAmount) == expected;
            var sourceDiagnostics = preview.Diagnostics.ToList();
            if (preview.EngineResult!.Evidence.Warnings.Any(w => w.StartsWith("CalendarCoverageExceeded:", StringComparison.Ordinal)))
                sourceDiagnostics.Add(new("CalendarCoverageExceeded", ArrangementDiagnosticSeverity.Warning, "conventions",
                    "Payment dates fall outside declared calendar coverage. Resolve calendar evidence before checking funding."));
            if (!reconciles)
            {
                sourceDiagnostics.Add(new("LadderDoesNotReconcile", ArrangementDiagnosticSeverity.Error, "definition",
                    "This arrangement's ladder lines do not add back to its previewed total payments, so it is excluded."));
                sources.Add(new(index, definition.Name ?? "", preview.DefinitionHash, currency, definition.Perspective, false, advance, null, false,
                    contingencies, sourceDiagnostics));
                continue;
            }
            lines.AddRange(own);
            sources.Add(new(index, definition.Name ?? "", preview.DefinitionHash, currency, definition.Perspective, true, advance,
                own.Sum(l => l.CashAmount), true, contingencies, sourceDiagnostics));
        }

        if (sources.Any(s => !s.Included))
            diagnostics.Add(new("ArrangementExcluded", ArrangementDiagnosticSeverity.Warning, "arrangements",
                "At least one arrangement could not be calculated and is excluded; the ladder is incomplete. Each source carries its reasons."));
        if (sources.Where(s => s.Included).Select(s => s.Currency).Distinct().Count() > 1)
            diagnostics.Add(new("MultipleCurrenciesNotCombined", ArrangementDiagnosticSeverity.Info, "arrangements",
                "Obligations are shown in their native currencies. No reporting-currency total is produced without a stated FX methodology and dated rates."));
        if (request.RateScenario != StructuredCashFlowScenario.Base)
            diagnostics.Add(new("RateScenarioApplied", ArrangementDiagnosticSeverity.Info, "rateScenario",
                $"Projected floating interest uses the {request.RateScenario} curve scenario; contractual amounts are unchanged."));

        var ordered = lines.OrderBy(l => l.Currency, StringComparer.Ordinal).ThenBy(l => l.Date).ThenBy(l => l.ArrangementIndex)
            .ThenBy(l => l.Component).ThenBy(l => l.ComponentId, StringComparer.Ordinal).ToArray();
        var rows = ordered
            .GroupBy(l => (l.Currency, Start: BucketStart(l.Date, request.Bucket), l.Certainty))
            .OrderBy(g => g.Key.Currency, StringComparer.Ordinal).ThenBy(g => g.Key.Start).ThenBy(g => g.Key.Certainty)
            .Select(g => new ArrangementLadderRow(g.Key.Currency, g.Key.Start, BucketEnd(g.Key.Start, request.Bucket), g.Key.Certainty,
                Sum(g, ArrangementObligationComponent.Advance), Sum(g, ArrangementObligationComponent.Interest),
                Sum(g, ArrangementObligationComponent.Principal), Sum(g, ArrangementObligationComponent.Fee),
                g.Where(l => l.CashAmount > 0).Sum(l => l.CashAmount), -g.Where(l => l.CashAmount < 0).Sum(l => l.CashAmount), g.Count()))
            .ToArray();
        var totals = rows.GroupBy(r => r.Currency).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ArrangementLadderCurrencyTotal(g.Key,
                g.Where(r => r.Certainty == ArrangementObligationCertainty.Contractual).Sum(r => r.Net),
                g.Where(r => r.Certainty != ArrangementObligationCertainty.Contractual).Sum(r => r.Net),
                g.Sum(r => r.Receipts), g.Sum(r => r.Payments)))
            .ToArray();
        return new(asOf, request.Bucket, rows, totals, sources, ordered, LadderMethodology, diagnostics);
    }

    internal static DateOnly BucketStart(DateOnly date, ArrangementLadderBucket bucket) => bucket switch
    {
        ArrangementLadderBucket.Year => new(date.Year, 1, 1),
        ArrangementLadderBucket.Quarter => new(date.Year, (date.Month - 1) / 3 * 3 + 1, 1),
        _ => new(date.Year, date.Month, 1)
    };

    internal static DateOnly BucketEnd(DateOnly start, ArrangementLadderBucket bucket) => bucket switch
    {
        ArrangementLadderBucket.Year => start.AddYears(1).AddDays(-1),
        ArrangementLadderBucket.Quarter => start.AddMonths(3).AddDays(-1),
        _ => start.AddMonths(1).AddDays(-1)
    };

    /// <summary>
    /// A floating coupon is contractual only when every rate segment in its accrual period is set
    /// by an observed fixing on or before the as-of date. The engine splits a period at each reset
    /// date and prices any segment whose reset is after the as-of date (or has no observation) from
    /// the pinned curve, so a single curve-priced segment makes the whole coupon projected. The
    /// builder's rate-basis text names only the observed fixings and cannot be used alone.
    /// </summary>
    private static bool DependsOnCurve(FinancialArrangementDefinition definition, ArrangementCashFlowLine line, DateOnly asOf)
    {
        if (line.RateBasis.StartsWith("ForwardCurve:", StringComparison.Ordinal))
            return true;
        if (definition.Floating is not { } floating || line.AccrualStart is not { } start || line.AccrualEnd is not { } end)
            return false;
        var fixings = (floating.Fixings ?? []).Where(f => f is not null).ToArray();
        var segmentResets = fixings.Select(f => f.ResetDate).Where(d => d > start && d < end).Append(start);
        return segmentResets.Any(reset => reset > asOf || !fixings.Any(f => f.ResetDate == reset));
    }

    private static decimal Sum(IEnumerable<ArrangementObligationLine> lines, ArrangementObligationComponent component)
        => lines.Where(l => l.Component == component).Sum(l => l.CashAmount);

    private static IReadOnlyList<string> Contingencies(FinancialArrangementDefinition definition, DateOnly asOf)
        => (definition.Calls ?? []).Where(c => c is not null)
            .Select(c => FormattableString.Invariant(
                $"Issuer call from {c.FirstCallDate:yyyy-MM-dd} at {c.CleanPricePercentOfPar}% of par: retained, not exercised. The ladder runs to scheduled maturity."))
            .Concat((definition.Puts ?? []).Where(p => p is not null)
                .Select(p => FormattableString.Invariant(
                    $"Holder put from {p.FirstPutDate:yyyy-MM-dd} at {p.CleanPricePercentOfPar}% of par: retained, not exercised. The ladder runs to scheduled maturity.")))
            .Concat(definition.DelayedDraw is { } terms && UnscheduledDraws(definition, asOf) is > 0m and var undrawn
                ? [FormattableString.Invariant($"Undrawn commitment of {undrawn}, available through {terms.CommitmentTerminationDate:yyyy-MM-dd}: not in the stated draw schedule and not projected.")]
                : [])
            .ToArray();

    /// <summary>Commitment still available at the as-of date that no stated draw or reduction uses. An invalid definition reports none; its source carries the reasons.</summary>
    private static decimal UnscheduledDraws(FinancialArrangementDefinition definition, DateOnly asOf)
    {
        try
        {
            return FinancialArrangementDelayedDraw.UnscheduledUndrawn(definition, asOf);
        }
        catch (OverflowException) { return 0m; }
    }
}
