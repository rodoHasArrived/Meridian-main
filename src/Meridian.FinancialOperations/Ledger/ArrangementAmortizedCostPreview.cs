using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>
/// An amortized-cost schedule for a hypothetical fixed-rate loan under explicit policy elections, with
/// illustrative entries on the chart's registered loan roles. Preparation material only: it reads no
/// ledger, resolves no policy and creates no journal, accrual or lot.
/// </summary>
public static class ArrangementAmortizedCostPreview
{
    public const string UnamortizedDeferral = "UnamortizedDeferral";

    public const string Methodology =
        "The carrying amount starts at the principal less deferred fees collected on the start date. One yield, stated on the loan's own day count, "
        + "discounts every later principal, interest and deferred exit payment back to that amount. The carrying amount after each payment is the later payments discounted at that yield, "
        + "rounded to the currency's minor unit, so rounding does not build up. A loan at par with one coupon and no deferred fee stays at its contractual principal. Each period's effective interest is the closing carrying amount plus cash received less the opening carrying amount. Amortization is effective interest less contractual interest. Fees elected as incurred stay outside the yield. "
        + "Entries are illustrative for a lender. Policy approval, impairment, classification, modification accounting and accruals between payment dates are not determined.";

    private static readonly string[] AlwaysUnresolved =
    [
        "Approval of the named accounting policy for this book and date.",
        "Classification at amortized cost, including whether the terms qualify.",
        "Expected credit losses or impairment.",
        "Accruals between payment dates, such as a month-end close."
    ];

    public static ArrangementAccountingPreview Build(ArrangementAccountingRequest request, IBusinessDayCalendarSource? calendars = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        var d = request.Definition;
        var diagnostics = new List<ArrangementDiagnostic>();
        void Refuse(string code, string field, string message, ArrangementDiagnosticSeverity severity = ArrangementDiagnosticSeverity.Unsupported) => diagnostics.Add(new(code, severity, field, message));
        ArrangementAccountingPreview Refused() => new(FinancialArrangementBuilder.Hash(d), request.PolicyReference ?? "", null, null, 0m, 0m, 0m, 0m, [], [], AlwaysUnresolved, diagnostics, Methodology);

        if (string.IsNullOrWhiteSpace(request.PolicyReference))
            Refuse("PolicyReferenceRequired", "policyReference", "Name the accounting policy and version these elections come from.", ArrangementDiagnosticSeverity.Error);
        if (d.Floating is not null)
            Refuse("FloatingYieldUnsupported", "definition.floating", "How a floating loan's yield is re-estimated at each reset is a policy choice that is not modeled.");
        if (d.DelayedDraw is not null)
            Refuse("DelayedDrawAccountingUnsupported", "definition.delayedDraw", "Deferral of commitment and draw fees over an uncertain draw period is not modeled.");
        if (d.FixedRate < 0 || (d.RateRevisions ?? []).Any(r => r?.Rate < 0))
            Refuse("NegativeInterestUnsupported", "definition.fixedRate", "Negative contractual interest is outside this method.");
        var elections = request.FeeElections ?? [];
        var fees = (d.Fees ?? []).Where(f => f is not null).ToArray();
        if (elections.Any(e => e is null || !Enum.IsDefined(e.Treatment) || fees.All(f => f.FeeId != e.FeeId)) || elections.Select(e => e?.FeeId).Distinct().Count() != elections.Count)
            Refuse("FeeElectionInvalid", "feeElections", "Each election names one of the arrangement's fees, once.", ArrangementDiagnosticSeverity.Error);
        foreach (var fee in fees.Where(f => elections.All(e => e?.FeeId != f.FeeId)))
            Refuse("FeeElectionRequired", "feeElections", $"Elect how fee {fee.FeeId} is recognized. No treatment is assumed.", ArrangementDiagnosticSeverity.Error);
        var deferred = fees.Where(f => elections.Any(e => e?.FeeId == f.FeeId && e.Treatment == ArrangementFeeTreatment.EffectiveInterest)).ToArray();
        foreach (var fee in deferred.Where(f => f.Kind is not (ArrangementFeeKind.Upfront or ArrangementFeeKind.Exit)))
            Refuse("FeeDeferralUnsupported", "feeElections", $"Fee {fee.FeeId} recurs with service over the term. Only upfront and exit fees can be part of the yield here.");
        if (diagnostics.Count > 0)
            return Refused();

        FinancialArrangementPreview preview;
        try
        { preview = FinancialArrangementBuilder.Preview(new(d), calendars); }
        catch (OverflowException)
        {
            Refuse("NumericRangeExceeded", "definition", "The arrangement exceeds the supported decimal range.", ArrangementDiagnosticSeverity.Error);
            return Refused();
        }
        if (!preview.IsCalculated)
        {
            diagnostics.AddRange(preview.Diagnostics.Where(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported));
            return Refused();
        }
        var periods = FinancialArrangementAccruals.Periods(d, calendars);
        var ends = periods.Select(p => p.End).ToHashSet();
        if (periods.Count == 0 || periods.Any(p => p.PaymentDate != p.End || p.YearFraction <= 0) || preview.CashFlows.Any(l => l.Date != d.StartDate && !ends.Contains(l.Date)))
        {
            Refuse("CashOutsidePeriodEnds", "definition", "Every payment must fall on the end of an accrual period. Payment lags, adjusted payment dates and repayments inside a period need accrual rules that are not modeled.");
            return Refused();
        }

        var precision = CurrencyMinorUnits.GetPrecision(d.Currency);
        decimal Money(decimal value) => decimal.Round(value, precision, MidpointRounding.AwayFromZero);
        var direction = d.Perspective == ArrangementPerspective.Borrower ? -1m : 1m;
        var deferredIds = deferred.Select(f => f.FeeId).ToHashSet(StringComparer.Ordinal);
        decimal On(DateOnly date, ArrangementCashFlowComponent component) => direction * preview.CashFlows.Where(l => l.Date == date && l.Component == component).Sum(l => l.Amount);
        decimal Fees(DateOnly date, bool isDeferred) => Money(direction * preview.CashFlows.Where(l => l.Date == date && l.Component == ArrangementCashFlowComponent.Fee && deferredIds.Contains(l.ComponentId) == isDeferred).Sum(l => l.Amount));

        // Principal is rounded cumulatively, so rounded movements always add back to the amount lent.
        var principal = Money(d.Principal);
        var movements = new List<(ArrangementAccrualPeriod Period, decimal Interest, decimal Capitalized, decimal Repaid, decimal DeferredFee, decimal IncurredFee)>();
        decimal rawCapitalized = 0m, rawRepaid = 0m, bookedCapitalized = 0m, bookedRepaid = 0m;
        foreach (var period in periods)
        {
            rawCapitalized += On(period.End, ArrangementCashFlowComponent.CapitalizedInterest);
            rawRepaid += On(period.End, ArrangementCashFlowComponent.Principal);
            var capitalized = Money(rawCapitalized) - bookedCapitalized;
            bookedCapitalized += capitalized;
            var repaid = (period == periods[^1] ? principal + bookedCapitalized : Money(rawRepaid)) - bookedRepaid;
            bookedRepaid += repaid;
            movements.Add((period, Money(On(period.End, ArrangementCashFlowComponent.Interest)), capitalized, repaid, Fees(period.End, true), Fees(period.End, false)));
        }
        var initial = principal - Fees(d.StartDate, true);
        if (initial <= 0m || Yield(initial) is not { } yield)
        {
            Refuse("YieldUnavailable", "definition", "No single yield between 0% and 1000% equates the initial carrying amount with later payments.");
            return Refused();
        }

        var rows = new List<ArrangementAmortizedCostRow>();
        var entries = new List<ArrangementIllustrativeEntry>();
        var lends = d.Perspective == ArrangementPerspective.Lender;
        Entry(d.StartDate, "Loan advanced", (LedgerAccountRole.LoanPrincipal, principal), (LedgerAccountRole.Cash, -initial), (null, initial - principal));
        Entry(d.StartDate, "Fee recognized as incurred", (LedgerAccountRole.Cash, Fees(d.StartDate, false)), (LedgerAccountRole.LoanFeeIncome, -Fees(d.StartDate, false)));
        // Discounted back from the last payment at full precision, and rounded once per payment date. Rolling a rounded
        // balance forward would compound its rounding at the yield, by whole currency units on a long high-rate loan.
        var exact = new decimal[movements.Count];
        for (var i = movements.Count - 1; i > 0; i--)
            exact[i - 1] = (exact[i] + movements[i].Interest + movements[i].Repaid + movements[i].DeferredFee) / (1m + yield * movements[i].Period.YearFraction);
        // At par with one coupon the yield is that coupon and there is nothing to amortize. Discounting its rounded
        // coupons would show stray minor units of amortization, so it stays at contractual principal.
        var par = initial == principal && d.RateRevisions is not { Count: > 0 } && movements.All(m => m.DeferredFee == 0m);
        decimal carrying = initial, contractual = principal, incurred = Fees(d.StartDate, false);
        foreach (var (index, m) in movements.Index())
        {
            var cash = m.Interest + m.Repaid + m.DeferredFee;
            contractual += m.Capitalized - m.Repaid;
            var closing = par ? contractual : Money(exact[index]);
            var income = closing + cash - carrying;
            var contractualInterest = m.Interest + m.Capitalized;
            rows.Add(new(m.Period.Start, m.Period.End, carrying, income, contractualInterest, income - contractualInterest, cash, closing, contractual, contractual - closing));
            Entry(m.Period.End, "Interest received", (LedgerAccountRole.Cash, m.Interest), (LedgerAccountRole.LoanInterestIncome, -m.Interest));
            Entry(m.Period.End, "Interest capitalized", (LedgerAccountRole.LoanPrincipal, m.Capitalized), (LedgerAccountRole.LoanPikInterestIncome, -m.Capitalized));
            Entry(m.Period.End, "Yield adjustment", (null, income - contractualInterest), (LedgerAccountRole.LoanInterestIncome, contractualInterest - income));
            Entry(m.Period.End, "Deferred fee received", (LedgerAccountRole.Cash, m.DeferredFee), (null, -m.DeferredFee));
            Entry(m.Period.End, "Fee recognized as incurred", (LedgerAccountRole.Cash, m.IncurredFee), (LedgerAccountRole.LoanFeeIncome, -m.IncurredFee));
            Entry(m.Period.End, "Principal received", (LedgerAccountRole.Cash, m.Repaid), (LedgerAccountRole.LoanPrincipal, -m.Repaid));
            carrying = closing;
            incurred += m.IncurredFee;
        }
        // Rounding the two balances moves a period's income by at most half a unit each, the opening half also earning
        // yield. Half a unit more covers the yield search. The allowance does not grow with the number of periods.
        var unit = Meridian.Core.Currency.CurrencyMinorUnits.OneMinorUnit(d.Currency);
        if (!par && rows.Zip(periods).Any(x => Math.Abs(x.First.EffectiveInterest - x.First.OpeningCarryingAmount * yield * x.Second.YearFraction) > unit * (1.5m + yield * x.Second.YearFraction / 2m))
            || entries.Any(e => !e.Balances))
        {
            Refuse("ScheduleDoesNotReconcile", "definition", "The amortized-cost schedule does not follow its yield within rounding, so it is not shown.", ArrangementDiagnosticSeverity.Error);
            return Refused();
        }
        List<string> unresolved = [.. AlwaysUnresolved];
        if (entries.Any(e => e.Lines.Any(l => !l.HasRegisteredRole)))
            unresolved.Add("A chart-of-accounts role for unamortized deferred fees and yield adjustments; the ledger has none for loans.");
        if (!lends)
            unresolved.Add("Entries for a borrower: the chart registers lender loan accounts only, so the schedule is shown without entries.");
        if (d.RateRevisions is { Count: > 0 })
            unresolved.Add("Whether a dated rate revision was an original term or a modification. The schedule treats it as an original term.");
        return new(preview.DefinitionHash, request.PolicyReference.Trim(), decimal.Round(yield, 10, MidpointRounding.AwayFromZero), initial, rows.Sum(r => r.EffectiveInterest), rows.Sum(r => r.ContractualInterest),
            rows.Sum(r => r.Amortization), incurred, rows, entries, unresolved, diagnostics, Methodology);

        // Signed amounts: positive is a debit. A null role is the unamortized deferral.
        void Entry(DateOnly date, string description, params (LedgerAccountRole? Role, decimal Amount)[] lines)
        {
            if (lends && lines.Any(l => l.Amount != 0m))
                entries.Add(new(date, description, lines.Where(l => l.Amount != 0m)
                    .Select(l => new ArrangementEntryLine(l.Role?.ToString() ?? UnamortizedDeferral, Math.Max(l.Amount, 0m), Math.Max(-l.Amount, 0m), l.Role is not null)).ToArray()));
        }

        decimal? Yield(decimal amount)
        {
            decimal Present(decimal rate)
            {
                decimal factor = 1m, total = 0m;
                foreach (var m in movements)
                {
                    factor /= 1m + rate * m.Period.YearFraction;
                    total += factor * (m.Interest + m.Repaid + m.DeferredFee);
                }
                return total;
            }
            decimal low = 0m, high = 10m;
            if (Present(low) < amount || Present(high) > amount)
                return null;
            for (var i = 0; i < 90; i++)
            {
                var middle = (low + high) / 2m;
                if (Present(middle) > amount)
                    low = middle;
                else
                    high = middle;
            }
            return (low + high) / 2m;
        }
    }
}
