using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// Values a hypothetical arrangement and measures its rate and spread sensitivity by full revaluation.
/// Cash comes from the arrangement builder, discount factors from <see cref="SecurityCurveRules"/> and
/// shifts, duration, convexity and key-rate shapes from <see cref="AlmEconomics"/>, so an arrangement is
/// measured the way bonds and liabilities already are. Pure: no clock, I/O, persistence or posting.
/// </summary>
public static class ArrangementValuationEngine
{
    public const string Version = "arrangement-discounted-cash-flow-v1";
    public const int MaxArrangements = 25;
    private const decimal ParallelBps = 100m;

    public const string Methodology =
        "Each payment after the valuation date is discounted on the pinned curve, rebased to that date, times a continuously compounded credit spread over ACT/365 years. "
        + "Cash due on the valuation date is reported separately. The value includes accrued interest; the clean value deducts it. Later stated draws are outflows. "
        + "DV01 is half the difference between full revaluations at −1bp and +1bp, moving the discount curve and, for floating loans, the forward curve together; observed fixings stay fixed. "
        + "Spread DV01 moves only the credit spread. Convexity uses ±100bp. The credit spread is the caller's assertion, so the value rests on an unobservable input. "
        + "It is an estimate for analysis: not a quoted price, an approved mark or a basis for posting.";

    public static ArrangementValuation Value(ArrangementValuationRequest request, IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ArgumentNullException.ThrowIfNull(request.Basis);
        var d = request.Definition;
        var date = request.ValuationDate;
        var basis = request.Basis;
        var currency = (d.Currency ?? "").ToUpperInvariant();
        var hash = FinancialArrangementBuilder.Hash(d);
        var diagnostics = new List<ArrangementDiagnostic>();
        void Error(string code, string field, string message) => diagnostics.Add(new(code, ArrangementDiagnosticSeverity.Error, field, message));
        ArrangementValuation Refused() => new(hash, d.Name ?? "", currency, date, null, null, null, null, null, 0m, 0m, null, basis.CreditSpreadBps, basis.CreditSpreadSource ?? "", [], [], null, diagnostics, Methodology);

        if (string.IsNullOrWhiteSpace(basis.CreditSpreadSource))
            Error("CreditSpreadSourceRequired", "basis.creditSpreadSource", "State where the credit spread comes from, even when it is zero.");
        if (basis.CreditSpreadBps is < -10_000m or > 10_000m)
            Error("CreditSpreadOutOfRange", "basis.creditSpreadBps", "The credit spread must lie within ±10,000 basis points.");
        if (date < d.StartDate || date >= d.MaturityDate)
            Error("ValuationDateOutsideTerm", "valuationDate", "Value the arrangement on or after its start date and before maturity.");
        var tenors = request.KeyRateTenorsYears ?? [];
        if (tenors.Count > 20 || tenors.Any(t => t is < 1 or > 100) || tenors.Distinct().Count() != tenors.Count)
            Error("KeyRateTenorsInvalid", "keyRateTenorsYears", "Key-rate tenors are at most 20 distinct whole years between 1 and 100.");
        var discount = (curves ?? []).FirstOrDefault(c => basis.DiscountCurve is { } pin && c.Definition.CurveId == pin.CurveId && c.Version.CurveVersionId == pin.CurveVersionId);
        if (discount is null)
            Error("DiscountCurveUnavailable", "basis.discountCurve", "Pin one retained discount curve version that is known at the valuation date.");
        else if (discount.Definition.Kind != SecurityCurveKind.Discount || !string.Equals(discount.Definition.Currency, currency, StringComparison.OrdinalIgnoreCase))
            Error("DiscountCurveUnsuitable", "basis.discountCurve", $"The discount basis must be a Discount curve in {currency}.");
        if (diagnostics.Count > 0)
            return Refused();

        try
        {
            var preview = Project(0m);
            if (!preview.IsCalculated)
            {
                diagnostics.AddRange(preview.Diagnostics.Where(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported));
                return Refused();
            }
            var cash = Later(preview);
            if (cash.FirstOrDefault(l => SecurityCurveRules.DiscountFactorAt(discount!.Version, date, l.Date) is null) is { } uncovered)
            {
                Error("DiscountCurveCoverage", "basis.discountCurve", FormattableString.Invariant($"The payment on {uncovered.Date:yyyy-MM-dd} lies beyond the discount curve's last date. Factors are never extrapolated."));
                return Refused();
            }
            var lines = cash.Select(l =>
            {
                var factor = Factor(l.Date, 0m, null);
                return new ArrangementValuationLine(l.Date, l.Component, l.ComponentId, l.Amount, factor, decimal.Round(l.Amount * factor, 8, MidpointRounding.AwayFromZero));
            }).ToArray();
            var value = lines.Sum(l => l.PresentValue);
            var sign = d.Perspective == ArrangementPerspective.Borrower ? -1m : 1m;
            decimal Scheduled(ArrangementCashFlowComponent component) => sign * preview.CashFlows.Where(l => l.Component == component && l.Date > date).Sum(l => l.Amount);
            // Later capitalized interest and draws are repaid as principal but are not owed yet.
            var outstanding = Scheduled(ArrangementCashFlowComponent.Principal) - Scheduled(ArrangementCashFlowComponent.CapitalizedInterest) + Scheduled(ArrangementCashFlowComponent.Drawdown);
            var accrued = d.CapitalizedInterest is null ? FinancialArrangementAccruals.AccruedInterest(preview, date, calendars) : null;
            if (accrued is null)
                diagnostics.Add(new("AccruedInterestUnavailable", ArrangementDiagnosticSeverity.Info, "valuationDate",
                    "Accrued interest is not separated, because the balance or rate changes inside the running period or part of the interest is capitalized. No clean value is shown."));
            var clean = value - accrued;

            decimal Total(decimal curveBps, decimal spreadBps, IReadOnlyList<BondWorkflowRatePillar>? pillars = null)
            {
                var projected = curveBps == 0m || d.Floating is null ? preview : Project(curveBps);
                return projected.IsCalculated
                    ? Later(projected).Sum(l => l.Amount * Factor(l.Date, curveBps + spreadBps, pillars))
                    : throw new ArgumentException("The arrangement could not be projected under a shifted curve.");
            }
            var dv01 = (Total(-1m, 0m) - Total(1m, 0m)) / 2m;
            var spreadDv01 = (Total(0m, -1m) - Total(0m, 1m)) / 2m;
            var up = Total(ParallelBps, 0m);
            var down = Total(-ParallelBps, 0m);
            var keyRates = new List<ArrangementKeyRate>();
            if (tenors.Count > 0 && d.Floating is not null)
                diagnostics.Add(new("KeyRatesFixedOnly", ArrangementDiagnosticSeverity.Info, "keyRateTenorsYears", "Key-rate sensitivities are calculated for fixed-rate arrangements only; the parallel measures still apply."));
            else if (tenors.Count > 0)
            {
                var vertices = AlmEconomics.KeyRates(date, tenors);
                for (var i = 0; i < vertices.Count; i++)
                    keyRates.Add(new(vertices[i].Tenor, vertices[i].Date, Round((Total(0m, 0m, AlmEconomics.KeyRatePillars(vertices, i, -1m)) - Total(0m, 0m, AlmEconomics.KeyRatePillars(vertices, i, 1m))) / 2m)));
            }
            var risk = new ArrangementRiskMeasures(Round(dv01), Round(spreadDv01), Rounded(AlmEconomics.Duration(dv01, value)), Rounded(AlmEconomics.Duration(spreadDv01, value)),
                Rounded(AlmEconomics.Convexity(value, up, down, ParallelBps)), Round(up), Round(down), keyRates);
            var due = preview.CashFlows.Where(l => l.Date == date && l.Component is not (ArrangementCashFlowComponent.CapitalizedInterest or ArrangementCashFlowComponent.Drawdown)).Sum(l => l.Amount);
            var undrawn = preview.Commitment is { } c && date <= c.CommitmentTerminationDate
                ? c.Commitment - (d.DelayedDraw!.Draws.Where(x => x.Date <= date).Sum(x => x.Amount) + (d.DelayedDraw.Reductions ?? []).Where(x => x.Date <= date).Sum(x => x.Amount)) : 0m;
            return new(hash, d.Name, currency, date, value, accrued, clean, outstanding, outstanding > 0 && clean is { } net ? Round(sign * net / outstanding * 100m) : null,
                due, undrawn, new(discount!.Version.CurveKey, discount.Version.CurveVersionId, discount.Version.Version, discount.Version.AsOf, discount.Version.ContentSha256),
                basis.CreditSpreadBps, basis.CreditSpreadSource.Trim(), Excluded(d, undrawn, date), lines, risk, diagnostics, Methodology);
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentException)
        {
            Error("ValuationRejected", "basis", ex is OverflowException ? "The value exceeds the supported decimal range." : ex.Message);
            return Refused();
        }

        FinancialArrangementPreview Project(decimal forwardBps)
            => FinancialArrangementBuilder.Preview(new(d, date, request.KnowledgeCutoff, CurvePins: request.CurvePins), calendars, ForwardCurves(forwardBps));
        IReadOnlyList<CashFlowCurveSnapshot> ForwardCurves(decimal bps)
            => (curves ?? []).Where(c => c.Definition.Kind == SecurityCurveKind.Forward && (request.CurvePins ?? []).Any(p => p.CurveVersionId == c.Version.CurveVersionId))
                .Select(c => bps == 0m ? c : c with { Version = c.Version with { Points = c.Version.Points.Select(p => p with { Value = p.Value + bps / 10_000m }).ToArray() } }).ToArray();
        ArrangementCashFlowLine[] Later(FinancialArrangementPreview preview)
            => preview.CashFlows.Where(l => l.Date > date && l.Component != ArrangementCashFlowComponent.CapitalizedInterest).ToArray();
        decimal Factor(DateOnly payment, decimal shiftBps, IReadOnlyList<BondWorkflowRatePillar>? pillars)
            => SecurityCurveRules.DiscountFactorAt(discount!.Version, date, payment)!.Value
                * AlmEconomics.ShiftMultiplier((basis.CreditSpreadBps + shiftBps + (pillars is null ? 0m : AlmEconomics.PillarShiftBps(pillars, payment))) / 10_000m, date, payment);
    }

    /// <summary>
    /// Several valued arrangements together. Values and sensitivities add within one currency; exposure
    /// and maturities keep lending and borrowing apart. Currencies are never combined.
    /// </summary>
    public static ArrangementPortfolioRisk Portfolio(IReadOnlyList<(ArrangementPerspective Perspective, ArrangementValuation Valuation)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var diagnostics = new List<ArrangementDiagnostic>();
        if (items.Count is 0 or > MaxArrangements)
            diagnostics.Add(new("ArrangementCount", ArrangementDiagnosticSeverity.Error, "arrangements", $"Measure between one and {MaxArrangements} arrangements."));
        if (items.Select(i => i.Valuation.ValuationDate).Distinct().Count() > 1)
            diagnostics.Add(new("ValuationDatesDiffer", ArrangementDiagnosticSeverity.Error, "arrangements", "Use one valuation date; sensitivities on different dates are not added."));
        if (diagnostics.Count > 0)
            return new(items.Select(i => i.Valuation).ToArray(), [], diagnostics, Methodology);
        if (items.Any(i => !i.Valuation.IsCalculated))
            diagnostics.Add(new("ArrangementExcluded", ArrangementDiagnosticSeverity.Warning, "arrangements", "At least one arrangement could not be valued and is left out of the totals; its row carries the reasons."));
        ArrangementCurrencyRisk[] currencies;
        try
        {
            currencies = Totals(items);
        }
        catch (OverflowException)
        {
            currencies = [];
            diagnostics.Add(new("NumericRangeExceeded", ArrangementDiagnosticSeverity.Error, "arrangements", "The combined amounts exceed the supported decimal range, so no totals are shown."));
        }
        return new(items.Select(i => i.Valuation).ToArray(), currencies, diagnostics, Methodology);
    }

    private static ArrangementCurrencyRisk[] Totals(IReadOnlyList<(ArrangementPerspective Perspective, ArrangementValuation Valuation)> items)
        => items.Where(i => i.Valuation.IsCalculated).GroupBy(i => i.Valuation.Currency).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
        {
            var lent = g.Where(i => i.Perspective == ArrangementPerspective.Lender).Select(i => i.Valuation).ToArray();
            var borrowed = g.Where(i => i.Perspective == ArrangementPerspective.Borrower).Select(i => i.Valuation).ToArray();
            var lentTotal = lent.Sum(v => v.OutstandingPrincipal ?? 0m);
            return new ArrangementCurrencyRisk(g.Key, g.Sum(i => i.Valuation.Value!.Value), g.Sum(i => i.Valuation.Risk!.Dv01), g.Sum(i => i.Valuation.Risk!.SpreadDv01),
                lentTotal, borrowed.Sum(v => v.OutstandingPrincipal ?? 0m), lent.Sum(v => v.UndrawnCommitment),
                lentTotal > 0m ? Round(lent.Max(v => v.OutstandingPrincipal ?? 0m) / lentTotal * 100m) : null, Maturities(lent), Maturities(borrowed));
        }).ToArray();

    private static ArrangementMaturityBucket[] Maturities(IReadOnlyList<ArrangementValuation> valuations)
    {
        var principal = valuations.SelectMany(v => v.Lines).Where(l => l.Component == ArrangementCashFlowComponent.Principal).ToArray();
        var total = principal.Sum(l => Math.Abs(l.Amount));
        return principal.GroupBy(l => l.Date.Year).OrderBy(g => g.Key).Select(g => (g.Key, Amount: g.Sum(l => Math.Abs(l.Amount))))
            .Select(x => new ArrangementMaturityBucket(x.Key, x.Amount, Round(x.Amount / total * 100m))).ToArray();
    }

    private static IReadOnlyList<string> Excluded(FinancialArrangementDefinition d, decimal undrawn, DateOnly date)
    {
        var excluded = new List<string>();
        if (d.Calls is { Count: > 0 })
            excluded.Add("The issuer's call right: cash runs to maturity.");
        if (d.Puts is { Count: > 0 })
            excluded.Add("The holder's put right: cash runs to maturity.");
        if (d.Prepayment is not null)
            excluded.Add("The borrower's prepayment right: no prepayment is assumed.");
        if (d.Floating is { } f && (f.Floor is not null || f.Cap is not null || f.BoundSteps is { Count: > 0 }))
            excluded.Add("The time value of the floor and cap: only their effect on the forward curve is included.");
        if (undrawn > 0m)
            excluded.Add(FormattableString.Invariant($"The borrower's choice over {undrawn} undrawn on {date:yyyy-MM-dd}: only the stated draws are included."));
        return excluded;
    }

    private static decimal Round(decimal value) => decimal.Round(value, 8, MidpointRounding.AwayFromZero);
    private static decimal? Rounded(decimal? value) => value is { } v ? Round(v) : null;
}
