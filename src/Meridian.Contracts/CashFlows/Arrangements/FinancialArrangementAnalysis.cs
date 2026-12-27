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
        + "reduce payments. Annual cost is unavailable if any later date has a net receipt or the solution falls outside –99% to 1000%. "
        + "Delayed draws are proceeds, not payments: totals and present value exclude them, and annual cost equates every dated draw with "
        + "every dated payment, or is unavailable when the borrower's cumulative cash does not change sign exactly once. "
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
        if (alternatives.Any(a => a.DelayedDraw is not null))
        {
            if (alternatives.Skip(1).Any(a => !FinancialArrangementDelayedDraw.Advances(a).SequenceEqual(FinancialArrangementDelayedDraw.Advances(alternatives[0]))))
                diagnostics.Add(new("AdvanceScheduleDiffers", ArrangementDiagnosticSeverity.Warning, "alternatives",
                    "These arrangements advance principal in different amounts or on different dates. Total payments and discounted payments exclude advances, so compare their effective annual cost, which counts them."));
            if (previews.Zip(rows).Any(x => x.First.Definition.DelayedDraw is not null && x.Second.Calculated && x.Second.EffectiveAnnualCost is null && asOf == x.First.Definition.StartDate))
                diagnostics.Add(new("EffectiveAnnualCostNotUnique", ArrangementDiagnosticSeverity.Info, "alternatives",
                    "A delayed-draw arrangement has no single defensible annual cost, for example because fees are paid before the first draw. None is shown."));
        }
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
        foreach (var line in lines.Where(l => l.Component is not (ArrangementCashFlowComponent.CapitalizedInterest or ArrangementCashFlowComponent.Drawdown) && l.Date >= asOf))
            total += normalize(line.Amount) * DecimalMath.Power(baseFactor, (line.Date.DayNumber - asOf.DayNumber) / 365m);
        return decimal.Round(total, 8, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Annual-compounded rate equating start-date net proceeds (principal less start-date fees) with
    /// later net payments, by bisection. Requires a positive initial advance and nonnegative net
    /// payments on each later date so that discounted payments decrease monotonically with the rate.
    /// </summary>
    public static decimal? EffectiveAnnualCost(FinancialArrangementPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var start = preview.Definition.StartDate;
        if (!preview.IsCalculated || preview.AsOfDate != start)
            return null;
        if (preview.Definition.DelayedDraw is not null)
            return FinancialArrangementDelayedDraw.EffectiveAnnualCost(preview);
        var direction = preview.Definition.Perspective == ArrangementPerspective.Borrower ? -1m : 1m;
        var proceeds = (double)(preview.Definition.Principal - preview.CashFlows
            .Where(l => l.Date == start && l.Component == ArrangementCashFlowComponent.Fee).Sum(l => direction * l.Amount));
        var flows = preview.CashFlows
            .Where(l => l.Date > start && l.Component != ArrangementCashFlowComponent.CapitalizedInterest)
            .GroupBy(l => l.Date)
            .Select(g => (Years: (g.Key.DayNumber - start.DayNumber) / 365d, Amount: (double)g.Sum(l => direction * l.Amount)))
            .ToArray();
        if (proceeds <= 0 || flows.Any(f => f.Amount < 0) || !flows.Any(f => f.Amount > 0))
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
        return decimal.Round((decimal)((low + high) / 2d), 8, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Previews an effective-dated amendment against the unchanged original. A fixed-rate change becomes a
    /// dated contractual rate revision, a spread change a dated spread step and a cancellation a dated
    /// commitment reduction, so each reuses the term the builder already calculates; a maturity change is
    /// either bullet or states how remaining principal is repaid. A fee, floor or cap change is a dated step. Any
    /// change to a line dated before the effective date is a rewrite of history and is refused.
    /// </summary>
    public static FinancialArrangementAmendmentPreview PreviewAmendment(FinancialArrangementAmendmentRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Original);
        ArgumentNullException.ThrowIfNull(request.Amendment);
        var original = request.Original;
        var amendment = request.Amendment;
        var asOf = request.AsOfDate ?? original.StartDate;
        FinancialArrangementPreview Calculate(FinancialArrangementDefinition terms)
            => FinancialArrangementBuilder.Preview(new(terms, asOf, request.KnowledgeCutoff, CurvePins: request.CurvePins), calendars, curves);
        var amended = original;
        // Lines a later as-of date hides are still checked. Fixed terms need no observation, so their whole life is
        // compared: a level payment, for one, is set from every rate at once and moves when a later rate does.
        // Floating terms cannot be repriced before the as-of date, and no floating repayment depends on a rate.
        bool HiddenHistoryPreserved()
        {
            if (original.Floating is not null)
                return PeriodsPaidBefore(original, asOf, calendars).SequenceEqual(PeriodsPaidBefore(amended, asOf, calendars));
            FinancialArrangementPreview FullLife(FinancialArrangementDefinition terms)
                => FinancialArrangementBuilder.Preview(new(terms, terms.StartDate, request.KnowledgeCutoff), calendars);
            return Before(FullLife(original), amendment.EffectiveDate).SequenceEqual(Before(FullLife(amended), amendment.EffectiveDate));
        }
        var originalPreview = Calculate(original);
        var diagnostics = new List<ArrangementDiagnostic>();
        void Error(string code, ArrangementDiagnosticSeverity severity, string field, string message) => diagnostics.Add(new(code, severity, field, message));

        if (!originalPreview.IsValid)
            Error("OriginalInvalid", ArrangementDiagnosticSeverity.Error, "original", "The original arrangement must be valid before it can be amended.");
        if (string.IsNullOrWhiteSpace(amendment.Reason))
            Error("AmendmentReasonRequired", ArrangementDiagnosticSeverity.Error, "amendment.reason", "Record why the terms change.");
        if (amendment is { NewRate: null, NewMaturityDate: null, NewSpread: null, CancelCommitment: null, NewFee: null, NewBounds: null })
            Error("AmendmentEmpty", ArrangementDiagnosticSeverity.Error, "amendment", "Change the rate, the spread, a fee, the floor and cap or the maturity, or cancel undrawn commitment.");
        if (amendment.EffectiveDate <= original.StartDate || amendment.EffectiveDate >= original.MaturityDate)
            Error("AmendmentEffectiveDateOutsideTerm", ArrangementDiagnosticSeverity.Error, "amendment.effectiveDate", "An amendment takes effect strictly inside the current term.");
        else if (asOf > amendment.EffectiveDate)
            Error("AsOfAfterEffectiveDate", ArrangementDiagnosticSeverity.Error, "asOfDate", "Choose an as-of date on or before the effective date; otherwise the amendment would change cash that is not in view.");
        if (amendment.NewRate is { } rate)
        {
            if (original.Floating is not null)
                Error("RateAmendmentUnsupportedForFloating", ArrangementDiagnosticSeverity.Unsupported, "amendment.newRate", "Fixed-rate revisions do not apply to a floating arrangement.");
            else if ((original.RateRevisions ?? []).Any(r => r?.EffectiveDate >= amendment.EffectiveDate))
                Error("AmendmentPrecedesExistingRevision", ArrangementDiagnosticSeverity.Error, "amendment.effectiveDate", "Amendments are recorded in effective-date order; a revision already takes effect on or after this date.");
            else
                amended = amended with { RateRevisions = [.. original.RateRevisions ?? [], new ArrangementRateRevision(amendment.EffectiveDate, rate, amendment.Reason)] };
        }
        if (amendment.NewSpread is { } spread)
        {
            if (original.Floating is not { } floating)
                Error("SpreadAmendmentRequiresFloating", ArrangementDiagnosticSeverity.Unsupported, "amendment.newSpread", "A spread change applies to a floating arrangement only; change the fixed rate instead.");
            else if ((floating.SpreadSteps ?? []).Any(s => s?.EffectiveDate >= amendment.EffectiveDate))
                Error("AmendmentPrecedesExistingSpreadStep", ArrangementDiagnosticSeverity.Error, "amendment.effectiveDate",
                    "A contractual spread step already takes effect on or after this date. The amendment does not say whether that step still applies, so state the full new terms as a new definition.");
            else
                amended = amended with { Floating = floating with { SpreadSteps = [.. floating.SpreadSteps ?? [], new ArrangementSpreadStep(amendment.EffectiveDate, spread, amendment.Reason)] } };
        }
        if (amendment.CancelCommitment is { } cancelled)
        {
            if (original.DelayedDraw is not { } commitment)
                Error("CancellationRequiresDelayedDraw", ArrangementDiagnosticSeverity.Unsupported, "amendment.cancelCommitment", "Only a delayed-draw arrangement has undrawn commitment to cancel.");
            else
                amended = amended with { DelayedDraw = commitment with { Reductions = [.. commitment.Reductions ?? [], new ArrangementCommitmentReduction(amendment.EffectiveDate, cancelled, amendment.Reason)] } };
        }
        if (amendment.NewBounds is { } bounds)
        {
            if (amended.Floating is not { } floating)
                Error("BoundsAmendmentRequiresFloating", ArrangementDiagnosticSeverity.Unsupported, "amendment.newBounds", "Only a floating arrangement has a floor or cap.");
            else if ((floating.BoundSteps ?? []).Any(s => s?.EffectiveDate >= amendment.EffectiveDate))
                Error("AmendmentPrecedesExistingBoundStep", ArrangementDiagnosticSeverity.Error, "amendment.effectiveDate",
                    "A floor and cap change already takes effect on or after this date, and the amendment does not say whether it still applies.");
            else
                amended = amended with { Floating = floating with { BoundSteps = [.. floating.BoundSteps ?? [], new ArrangementBoundStep(amendment.EffectiveDate, bounds.Floor, bounds.Cap, amendment.Reason)] } };
        }
        if (amendment.NewFee is { } newFee)
        {
            var fee = (amended.Fees ?? []).FirstOrDefault(f => f is not null && string.Equals(f.FeeId, newFee.FeeId?.Trim(), StringComparison.Ordinal));
            if (fee is null)
                Error("AmendedFeeUnknown", ArrangementDiagnosticSeverity.Error, "amendment.newFee", $"The arrangement has no fee '{newFee.FeeId}'. An amendment changes an existing fee; it does not add one.");
            else if ((fee.Steps ?? []).Any(s => s?.EffectiveDate >= amendment.EffectiveDate))
                Error("AmendmentPrecedesExistingFeeStep", ArrangementDiagnosticSeverity.Error, "amendment.effectiveDate",
                    $"Fee {fee.FeeId} already changes on or after this date, and the amendment does not say whether that change still applies.");
            else
                amended = amended with
                {
                    Fees = amended.Fees!.Select(f => ReferenceEquals(f, fee)
                        ? f with { Steps = [.. f.Steps ?? [], new ArrangementFeeStep(amendment.EffectiveDate, newFee.Amount, amendment.Reason)] } : f).ToArray()
                };
        }
        if (amendment.Reamortization is not null)
        {
            if (amendment.NewMaturityDate is null && amendment.NewRate is null)
                Error("ReamortizationWithoutChange", ArrangementDiagnosticSeverity.Error, "amendment.reamortization", "Remaining installments are restated together with a new maturity or a new fixed rate.");
            else if (originalPreview.IsValid && !diagnostics.Any(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported))
            {
                (FinancialArrangementDefinition? restated, ArrangementDiagnostic? refusal) = (null, null);
                try
                { (restated, refusal) = FinancialArrangementReamortization.Apply(original, amended, amendment, calendars); }
                catch (OverflowException) { refusal = new("NumericRangeExceeded", ArrangementDiagnosticSeverity.Error, "amendment.reamortization", "The installments exceed the supported decimal range."); }
                if (restated is null)
                    diagnostics.Add(refusal!);
                else
                    amended = restated;
            }
        }
        else if (amendment.NewRate is not null && original.Repayment?.RecastFormula?.Kind == ArrangementRepaymentKind.LevelPayment)
            Error("LevelRepricingNeedsElection", ArrangementDiagnosticSeverity.Unsupported, "amendment.reamortization",
                "This schedule was recast to a level payment. State how remaining principal is repaid at the new rate; otherwise payments would stop being level.");
        else if (amendment.NewMaturityDate is { } maturity)
        {
            if (original.Repayment?.Kind != ArrangementRepaymentKind.Bullet)
                Error("MaturityAmendmentRequiresBullet", ArrangementDiagnosticSeverity.Unsupported, "amendment.newMaturityDate",
                    "Changing the term of an amortizing schedule changes its remaining installments. State whether they are preserved, recast or listed.");
            else if (maturity <= amendment.EffectiveDate || maturity == original.MaturityDate)
                Error("AmendmentMaturityInvalid", ArrangementDiagnosticSeverity.Error, "amendment.newMaturityDate", "The new maturity must differ from the current one and follow the effective date.");
            else
                amended = amended with { MaturityDate = maturity };
        }
        if (diagnostics.Any(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported))
            return new(originalPreview, null, amendment, false, [], diagnostics, AmendmentAccountingImpact);

        var amendedPreview = Calculate(amended);
        if (!amendedPreview.IsCalculated || !originalPreview.IsCalculated)
        {
            Error("AmendmentNotCalculated", ArrangementDiagnosticSeverity.Error, "amendment", "The amended arrangement could not be calculated; see its diagnostics.");
            return new(originalPreview, amendedPreview, amendment, false, [], diagnostics, AmendmentAccountingImpact);
        }
        static IEnumerable<(DateOnly, ArrangementCashFlowComponent, string, decimal)> Before(FinancialArrangementPreview p, DateOnly date)
            // Interest and principal due on the effective date belong to the period before it.
            => p.CashFlows.Where(l => l.Date < date || (l.Date == date && l.Component is (ArrangementCashFlowComponent.Interest or ArrangementCashFlowComponent.Principal))).Select(l => (l.Date, l.Component, l.ComponentId, l.Amount));
        var preserved = Before(originalPreview, amendment.EffectiveDate).SequenceEqual(Before(amendedPreview, amendment.EffectiveDate))
            && (asOf <= original.StartDate || HiddenHistoryPreserved());
        if (!preserved)
            Error("AmendmentRewritesHistory", ArrangementDiagnosticSeverity.Error, "amendment",
                "The amended terms change cash dated before the effective date, or interest or principal due on it; history is never rewritten.");
        var originalByKey = originalPreview.CashFlows.GroupBy(l => (l.Date, l.Component)).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
        var amendedByKey = amendedPreview.CashFlows.GroupBy(l => (l.Date, l.Component)).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
        var deltas = originalByKey.Keys.Union(amendedByKey.Keys)
            .OrderBy(k => k.Date).ThenBy(k => k.Component)
            .Select(k => new ArrangementCashDelta(k.Date, k.Component, originalByKey.GetValueOrDefault(k), amendedByKey.GetValueOrDefault(k)))
            .Where(x => x.Delta != 0)
            .ToArray();
        return new(originalPreview, amendedPreview, amendment, preserved, deltas, diagnostics, AmendmentAccountingImpact);
    }

    /// <summary>
    /// The schedule behind floating lines a later as-of date hides. Every amended term is dated from the
    /// effective date, so these earlier amounts can only move if the schedule itself does.
    /// </summary>
    private static ContractualSchedulePeriodView[] PeriodsPaidBefore(FinancialArrangementDefinition definition, DateOnly asOf, IBusinessDayCalendarSource? calendars)
        => FinancialArrangementBuilder.BuildEngineContract(definition, calendars).Contract is { } contract
            ? ContractualCashFlowEngine.AccrualPeriods(contract, contract.Streams[0], calendars).Where(p => p.PaymentDate < asOf).ToArray()
            : [];

    private static FinancialArrangementComparison Refused(IReadOnlyList<ArrangementDiagnostic> diagnostics)
        => new(null, null, null, null, ComparisonMethodology, [], diagnostics);
}
