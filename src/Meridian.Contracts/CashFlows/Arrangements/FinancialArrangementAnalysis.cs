using Meridian.Contracts.Calendars;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// Comparison and amendment previews over builder arrangements. Both are hypothetical reads: they
/// never persist, post, convert currency or change any record.
/// </summary>
public static class FinancialArrangementAnalysis
{
    public const string ComparisonMethodology =
        "Contractual cash from the shared engine, per component, from a common as-of date. Present value discounts each payment at one "
        + "user-supplied annual-compounded rate over Act/365F years from the as-of date. Effective annual cost solves the same discounting "
        + "for the rate that equates start-date net proceeds (principal less start-date fees) with later net payments. Reverse cash flows "
        + "reduce payments. Planned draws after the start date are not payments: totals exclude them, and present value and annual cost net each one "
        + "against payments on its date. Annual cost is unavailable if any later date has another net receipt, if draws leave more than one "
        + "possible solution, or if the solution falls outside –99% to 1000%. "
        + "Analytical only: not fair value, no credit, "
        + "curve or optionality adjustment, and no currency conversion.";

    public const string AmendmentAccountingImpact =
        "NotDetermined: an amendment preview is not an accounting adjustment. No journal, accrual or cost-basis change is produced; "
        + "a real amendment is recognized only through the governed accounting workflow.";

    public static FinancialArrangementComparison Compare(FinancialArrangementComparisonRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
        => CompareWithPreviews(request, calendars, curves).Comparison;

    /// <summary>
    /// The comparison together with the previews its rows were built from, so a period-level
    /// explanation reads exactly the same cash lines as the totals it reconciles to.
    /// </summary>
    internal static (FinancialArrangementComparison Comparison, IReadOnlyList<FinancialArrangementPreview> Previews) CompareWithPreviews(
        FinancialArrangementComparisonRequest request, IBusinessDayCalendarSource? calendars, IReadOnlyList<CashFlowCurveSnapshot>? curves)
    {
        ArgumentNullException.ThrowIfNull(request);
        var diagnostics = new List<ArrangementDiagnostic>();
        var alternatives = request.Alternatives ?? [];
        if (alternatives.Count is < 2 or > 10 || alternatives.Any(a => a is null))
        {
            diagnostics.Add(new("AlternativesCount", ArrangementDiagnosticSeverity.Error, "alternatives", "Compare between two and ten arrangements."));
            return (Refused(diagnostics), []);
        }
        var currencies = alternatives.Select(a => a.Currency?.ToUpperInvariant()).Distinct().ToArray();
        if (currencies.Length > 1)
            diagnostics.Add(new("CurrencyMismatch", ArrangementDiagnosticSeverity.Error, "alternatives",
                "Arrangements in different currencies are not compared; amounts are never converted without an explicit FX methodology."));
        var perspectives = alternatives.Select(a => a.Perspective).Distinct().ToArray();
        if (perspectives.Length > 1)
            diagnostics.Add(new("PerspectiveMismatch", ArrangementDiagnosticSeverity.Error, "alternatives", "Compare arrangements from one perspective (all lender or all borrower)."));
        decimal? discount = null;
        if (request.DiscountRate is not null)
        {
            discount = FinancialArrangementBuilder.ToFraction(request.DiscountRate, request.DiscountRateUnit);
            if (discount is null)
                diagnostics.Add(new("RateUnitRequired", ArrangementDiagnosticSeverity.Error, "discountRateUnit", "State the discount rate's unit."));
            else if (discount is < 0m or > 1m)
                diagnostics.Add(new("DiscountRateOutOfRange", ArrangementDiagnosticSeverity.Error, "discountRate", "The analytical discount rate must lie between 0% and 100%."));
        }
        if (diagnostics.Count > 0)
            return (Refused(diagnostics), []);

        var asOf = request.AsOfDate ?? alternatives.Min(a => a.StartDate);
        var previews = alternatives.Select(a => FinancialArrangementBuilder.Preview(
            new(a, asOf, request.KnowledgeCutoff, request.RateScenario, request.CurvePins), calendars, curves)).ToArray();
        // The cost comparison uses absolute payments. A reversed coupon on a competing
        // offer must not inflate its cost relative to the servicing-fee offer.
        if (alternatives.Any(FinancialArrangementBuilder.HasOpeningBalanceFee)
            && previews.Any(p => p.IsCalculated && p.CashFlows.Any(l => l.Component == ArrangementCashFlowComponent.Interest
                && (p.Definition.Perspective == ArrangementPerspective.Lender ? l.Amount < 0 : l.Amount > 0))))
        {
            diagnostics.Add(new("NegativeCouponComparisonUnsupported", ArrangementDiagnosticSeverity.Unsupported, "alternatives",
                "Opening-balance fee comparisons require interest cash flows in the same direction as the loan payments."));
            return (Refused(diagnostics), []);
        }
        var rows = new List<ArrangementComparisonRow>();
        ArrangementComparisonRow? baseline = null;
        foreach (var preview in previews)
        {
            var calculated = preview.IsCalculated && preview.Totals is not null;
            decimal? pv = calculated && discount is { } r ? PresentValue(preview.CashFlows, asOf, r, preview.Definition.Perspective) : null;
            decimal? cost = calculated && asOf == preview.Definition.StartDate ? EffectiveAnnualCost(preview) : null;
            var row = new ArrangementComparisonRow(preview.Definition.Name, preview.Definition.TemplateId, preview.DefinitionHash, calculated,
                preview.Totals, pv, cost, null, null, null, null, preview.Diagnostics, preview.EngineResult?.Blockers ?? []);
            if (baseline is null)
                baseline = row;
            else if (baseline.Calculated && calculated)
                row = row with
                {
                    TotalPaymentsDelta = row.Totals!.TotalPayments - baseline.Totals!.TotalPayments,
                    InterestDelta = row.Totals.Interest - baseline.Totals.Interest,
                    FeesDelta = row.Totals.Fees - baseline.Totals.Fees,
                    PresentValueDelta = pv - baseline.PresentValue
                };
            rows.Add(row);
        }
        if (rows.Any(r => !r.Calculated))
            diagnostics.Add(new("AlternativeNotCalculated", ArrangementDiagnosticSeverity.Warning, "alternatives",
                "At least one arrangement could not be calculated; its row carries the reasons and no deltas."));
        return (new(currencies[0], perspectives[0], asOf, discount, ComparisonMethodology, rows, diagnostics), previews);
    }

    /// <summary>Discounted magnitude of cash lines for callers without a perspective.</summary>
    public static decimal PresentValue(IReadOnlyList<ArrangementCashFlowLine> lines, DateOnly asOf, decimal annualRate)
        => PresentValue(lines, asOf, annualRate, Math.Abs);

    /// <summary>Discounted net payments from the specified perspective.</summary>
    public static decimal PresentValue(IReadOnlyList<ArrangementCashFlowLine> lines, DateOnly asOf, decimal annualRate,
        ArrangementPerspective perspective)
        => PresentValue(lines, asOf, annualRate, amount => perspective == ArrangementPerspective.Borrower ? -amount : amount);

    private static decimal PresentValue(IReadOnlyList<ArrangementCashFlowLine> lines, DateOnly asOf, decimal annualRate,
        Func<decimal, decimal> normalize)
    {
        if (annualRate < 0m)
            throw new ArgumentOutOfRangeException(nameof(annualRate), "Analytical discounting supports non-negative rates.");
        var baseFactor = 1m / (1m + annualRate);
        var total = 0m;
        foreach (var line in lines.Where(l => l.Component != ArrangementCashFlowComponent.CapitalizedInterest && l.Date >= asOf))
            total += normalize(line.Amount) * DecimalMath.Power(baseFactor, (line.Date.DayNumber - asOf.DayNumber) / 365m);
        return decimal.Round(total, 8, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Annual-compounded rate equating start-date net proceeds (principal less start-date fees) with
    /// later net payments, by bisection. Requires a positive initial advance and nonnegative net
    /// payments on each later date so that discounted payments decrease monotonically with the rate.
    /// Planned draws are later advances, so with them the solution is returned only when the balance
    /// compounded at that rate never turns negative before the last payment, which makes it unique.
    /// </summary>
    public static decimal? EffectiveAnnualCost(FinancialArrangementPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var start = preview.Definition.StartDate;
        if (!preview.IsCalculated || preview.AsOfDate != start)
            return null;
        var direction = preview.Definition.Perspective == ArrangementPerspective.Borrower ? -1m : 1m;
        var proceeds = (double)(preview.Definition.Principal - preview.CashFlows
            .Where(l => l.Date == start && l.Component == ArrangementCashFlowComponent.Fee).Sum(l => direction * l.Amount));
        var flows = preview.CashFlows
            .Where(l => l.Date > start && l.Component != ArrangementCashFlowComponent.CapitalizedInterest)
            .GroupBy(l => l.Date)
            .Select(g => (Years: (g.Key.DayNumber - start.DayNumber) / 365d, Amount: (double)g.Sum(l => direction * l.Amount)))
            .ToArray();
        var hasDraws = FinancialArrangementDrawdowns.HasPlannedDraws(preview.Definition);
        if (proceeds <= 0 || (!hasDraws && flows.Any(f => f.Amount < 0)) || !flows.Any(f => f.Amount > 0))
            return null;
        double Gap(double rate) => flows.Sum(f => f.Amount / Math.Pow(1d + rate, f.Years)) - proceeds;
        double low = -0.99, high = 10d;
        if (Gap(low) < 0 || Gap(high) > 0)
            return null;
        for (var i = 0; i < 200 && high - low > 1e-14; i++)
        {
            var mid = (low + high) / 2d;
            if (Gap(mid) <= 0)
                high = mid;
            else
                low = mid;
        }
        var solution = (low + high) / 2d;
        if (hasDraws && !KeepsBalanceNonNegative(proceeds, flows, solution))
            return null;
        return decimal.Round((decimal)solution, 8, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Whether the outstanding balance compounded at <paramref name="rate"/> stays nonnegative before the
    /// last flow. A higher rate then only raises every later balance and a lower one only reduces it, so no
    /// other rate can end at zero and the internal rate is unique.
    /// </summary>
    private static bool KeepsBalanceNonNegative(double proceeds, IEnumerable<(double Years, double Amount)> flows, double rate)
    {
        var balance = proceeds;
        var years = 0d;
        var ordered = flows.OrderBy(f => f.Years).ToArray();
        foreach (var flow in ordered.SkipLast(1))
        {
            balance = balance * Math.Pow(1d + rate, flow.Years - years) - flow.Amount;
            years = flow.Years;
            if (balance < -1e-9 * proceeds)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Previews an effective-dated amendment against the unchanged original. A rate change becomes a
    /// dated contractual rate revision; a maturity change is limited to bullet repayment, whose earlier
    /// periods do not depend on the term. Any change to a line dated before the effective date is a
    /// rewrite of history and is refused.
    /// </summary>
    public static FinancialArrangementAmendmentPreview PreviewAmendment(FinancialArrangementAmendmentRequest request,
        IBusinessDayCalendarSource? calendars = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Original);
        ArgumentNullException.ThrowIfNull(request.Amendment);
        var original = request.Original;
        var amendment = request.Amendment;
        var originalPreview = FinancialArrangementBuilder.Preview(new(original, original.StartDate, request.KnowledgeCutoff), calendars);
        var diagnostics = new List<ArrangementDiagnostic>();
        void Error(string code, ArrangementDiagnosticSeverity severity, string field, string message) => diagnostics.Add(new(code, severity, field, message));

        if (!originalPreview.IsValid)
            Error("OriginalInvalid", ArrangementDiagnosticSeverity.Error, "original", "The original arrangement must be valid before it can be amended.");
        if (string.IsNullOrWhiteSpace(amendment.Reason))
            Error("AmendmentReasonRequired", ArrangementDiagnosticSeverity.Error, "amendment.reason", "Record why the terms change.");
        if (amendment.NewRate is null && amendment.NewMaturityDate is null)
            Error("AmendmentEmpty", ArrangementDiagnosticSeverity.Error, "amendment", "Change the rate, the maturity or both.");
        if (amendment.EffectiveDate <= original.StartDate || amendment.EffectiveDate >= original.MaturityDate)
            Error("AmendmentEffectiveDateOutsideTerm", ArrangementDiagnosticSeverity.Error, "amendment.effectiveDate", "An amendment takes effect strictly inside the current term.");
        var amended = original;
        if (amendment.NewRate is { } rate)
        {
            if (original.Floating is not null)
                Error("RateAmendmentUnsupportedForFloating", ArrangementDiagnosticSeverity.Unsupported, "amendment.newRate", "Fixed-rate revisions do not apply to a floating arrangement.");
            else if ((original.RateRevisions ?? []).Any(r => r.EffectiveDate >= amendment.EffectiveDate))
                Error("AmendmentPrecedesExistingRevision", ArrangementDiagnosticSeverity.Error, "amendment.effectiveDate", "Amendments are recorded in effective-date order; a revision already takes effect on or after this date.");
            else
                amended = amended with { RateRevisions = [.. original.RateRevisions ?? [], new ArrangementRateRevision(amendment.EffectiveDate, rate, amendment.Reason)] };
        }
        if (amendment.NewMaturityDate is { } maturity)
        {
            if (original.Repayment?.Kind != ArrangementRepaymentKind.Bullet)
                Error("MaturityAmendmentRequiresBullet", ArrangementDiagnosticSeverity.Unsupported, "amendment.newMaturityDate",
                    "Changing the term of an amortizing schedule changes every installment; only bullet repayment supports a maturity amendment here.");
            else if (maturity <= amendment.EffectiveDate || maturity == original.MaturityDate)
                Error("AmendmentMaturityInvalid", ArrangementDiagnosticSeverity.Error, "amendment.newMaturityDate", "The new maturity must differ from the current one and follow the effective date.");
            else
                amended = amended with { MaturityDate = maturity };
        }
        if (diagnostics.Any(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported))
            return new(originalPreview, null, amendment, false, [], diagnostics, AmendmentAccountingImpact);

        var amendedPreview = FinancialArrangementBuilder.Preview(new(amended, amended.StartDate, request.KnowledgeCutoff), calendars);
        if (!amendedPreview.IsCalculated || !originalPreview.IsCalculated)
        {
            Error("AmendmentNotCalculated", ArrangementDiagnosticSeverity.Error, "amendment", "The amended arrangement could not be calculated; see its diagnostics.");
            return new(originalPreview, amendedPreview, amendment, false, [], diagnostics, AmendmentAccountingImpact);
        }
        static IEnumerable<(DateOnly, ArrangementCashFlowComponent, string, decimal)> Before(FinancialArrangementPreview p, DateOnly date)
            => p.CashFlows.Where(l => l.Date < date).Select(l => (l.Date, l.Component, l.ComponentId, l.Amount));
        var preserved = Before(originalPreview, amendment.EffectiveDate).SequenceEqual(Before(amendedPreview, amendment.EffectiveDate));
        if (!preserved)
            Error("AmendmentRewritesHistory", ArrangementDiagnosticSeverity.Error, "amendment",
                "The amended terms change cash dated before the effective date; history is never rewritten.");
        var originalByKey = originalPreview.CashFlows.GroupBy(l => (l.Date, l.Component)).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
        var amendedByKey = amendedPreview.CashFlows.GroupBy(l => (l.Date, l.Component)).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
        var deltas = originalByKey.Keys.Union(amendedByKey.Keys)
            .OrderBy(k => k.Date).ThenBy(k => k.Component)
            .Select(k => new ArrangementCashDelta(k.Date, k.Component, originalByKey.GetValueOrDefault(k), amendedByKey.GetValueOrDefault(k)))
            .Where(x => x.Delta != 0)
            .ToArray();
        return new(originalPreview, amendedPreview, amendment, preserved, deltas, diagnostics, AmendmentAccountingImpact);
    }

    private static FinancialArrangementComparison Refused(IReadOnlyList<ArrangementDiagnostic> diagnostics)
        => new(null, null, null, null, ComparisonMethodology, [], diagnostics);
}
