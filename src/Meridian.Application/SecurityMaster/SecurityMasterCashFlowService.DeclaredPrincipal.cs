using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterCashFlowService
{
    private sealed record DeclaredPrincipalHistory(decimal Opening,
        IReadOnlyList<StructuredPrincipalScheduleEntry> Payments, decimal Redemption);

    // V12. The resolver has already combined same-date installments and ordered them by cash date.
    // Keep the contractual decimals through validation and accrual. The output rows allocate rounding.
    private static string? ReconcileDeclaredPrincipal(SecurityDetailDto security, StructuredCashFlowTerms terms,
        ScheduleGenerationResult schedule, SecurityPrincipalBalance.Opening opening, DateOnly asOf,
        out DeclaredPrincipalHistory? history)
    {
        history = null;
        var issue = schedule.Spec.EffectiveDate;
        var maturity = schedule.Spec.TerminationDate;
        var redemptionDate = schedule.Periods[^1].PaymentDate;
        var payments = (terms.PrincipalSchedule ?? [])
            .Where(row => row.PaymentDate >= issue && row.PaymentDate <= maturity).ToArray();

        // An undated scalar already reflects completed cash. Starting the walk there would
        // apply those payments again. Only accept a balance explained by the retained terms.
        var undated = opening.FactorSource == "Scalar" && opening.FactorDate is null;
        var initial = undated ? opening.Basis : opening.Exact;
        var remaining = initial;
        var atCutoff = initial;
        foreach (var payment in payments)
        {
            if (payment.Amount > remaining)
                return "A contractual payment exceeds the remaining principal.";
            remaining -= payment.Amount;
            if (payment.PaymentDate < asOf)
                atCutoff = remaining;
        }
        if (undated && !terms.FactorSchedule.Any(point => point.AsOfDate <= asOf)
            && RoundCash(atCutoff) != RoundCash(opening.Exact))
            return "The undated current factor cannot be reconciled to original face and completed payments. Supply dated opening evidence.";

        // The implicit residual is paid once on the final coupon's adjusted cash date.
        // An explicit installment is always paid on its own contractual date.
        var through = redemptionDate > maturity ? redemptionDate : maturity;
        var index = 0;
        var balance = initial;
        foreach (var point in DeclaredFactors(security, terms, true).OrderBy(point => point.Date))
        {
            if (point.Date < issue || point.Date > through)
                continue;
            while (index < payments.Length && payments[index].PaymentDate <= point.Date)
                balance -= payments[index++].Amount;
            var expected = point.Date >= redemptionDate ? balance - remaining : balance;
            if ((expected == 0m) != (point.Factor == 0m) || RoundCash(expected) != RoundCash(opening.Basis * point.Factor))
                return "Dated factor changes require matching contractual principal payments or the final redemption.";
        }
        history = new(initial, payments, remaining);
        return null;
    }

    // Replay prior contracts with the historical payment cap, rounding points and scalar precedence.
    private static string? LegacyDeclaredPrincipal(SecurityDetailDto security, StructuredCashFlowTerms terms,
        ScheduleGenerationResult schedule, IReadOnlyList<SchedulePeriod> periods, DateOnly asOf, decimal basis,
        decimal opening, bool declaredFactorHistory, out DeclaredPrincipalHistory? history)
    {
        history = null;
        var firstStart = periods.Count == 0 ? asOf : periods[0].AccrualStart;
        var balanceStart = firstStart < asOf ? firstStart : asOf;
        var principal = terms.PrincipalSchedule!
            .Where(entry => entry.PaymentDate >= schedule.Spec.EffectiveDate
                && entry.PaymentDate <= schedule.Spec.TerminationDate && entry.PaymentDate >= balanceStart)
            .GroupBy(entry => entry.PaymentDate)
            .Select(group => new StructuredPrincipalScheduleEntry(group.Key, RoundCash(group.Sum(entry => entry.Amount))))
            .OrderBy(entry => entry.PaymentDate)
            .ToArray();
        var completed = principal.Where(entry => entry.PaymentDate < asOf).Sum(entry => entry.Amount);
        var accrualOpening = Math.Min(Math.Max(basis, opening), opening + completed);
        var applied = new List<StructuredPrincipalScheduleEntry>(principal.Length);
        var balance = accrualOpening;
        foreach (var payment in principal)
        {
            if (declaredFactorHistory && payment.Amount > balance)
            {
                return "A contractual payment exceeds the remaining principal.";
            }
            var amount = Math.Min(balance, payment.Amount);
            applied.Add(new(payment.PaymentDate, amount));
            balance = RoundCash(balance - amount);
        }
        if (RoundCash(accrualOpening - applied.Where(payment => payment.PaymentDate < asOf).Sum(payment => payment.Amount)) != opening)
        {
            return "Current factor and completed principal payments do not establish a consistent accrual balance.";
        }

        // Every retained change in the projected interval must be explained by the dated payments.
        var datedFactors = DeclaredFactors(security, terms, declaredFactorHistory);
        if (datedFactors.Any(factor => factor.Date <= balanceStart)
            && SecurityPrincipalBalance.Calculate(security, terms, balanceStart,
                includeDatedScalar: declaredFactorHistory).Schedule != accrualOpening)
        {
            return "Retained factor history contradicts the reconstructed opening accrual balance.";
        }
        foreach (var factor in datedFactors.Where(factor => factor.Date >= balanceStart && factor.Date <= schedule.Spec.TerminationDate))
        {
            var expected = RoundCash(accrualOpening - applied.Where(payment => payment.PaymentDate <= factor.Date).Sum(payment => payment.Amount));
            if (expected != RoundCash(basis * factor.Factor))
            {
                return "Retained factor changes require matching dated principal movements.";
            }
        }

        var redemption = RoundCash(opening - applied.Where(payment => payment.PaymentDate >= asOf).Sum(payment => payment.Amount));
        history = new(accrualOpening, applied, redemption);
        return null;
    }
}
