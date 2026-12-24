using System.Globalization;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// Restates the remaining principal of an amortizing arrangement when its maturity or fixed rate changes.
/// Principal already scheduled through the effective date is kept exactly, and what follows becomes an
/// explicit schedule, so the amended terms still run through the ordinary builder and engine. Schedules,
/// level payments and past principal are all read from the engine; nothing here computes interest.
/// </summary>
internal static class FinancialArrangementReamortization
{
    private const string Field = "amendment.reamortization";

    /// <param name="original">The terms before the amendment.</param>
    /// <param name="amended">The same terms with every other change of this amendment applied.</param>
    internal static (FinancialArrangementDefinition? Definition, ArrangementDiagnostic? Refusal) Apply(FinancialArrangementDefinition original,
        FinancialArrangementDefinition amended, ArrangementAmendment amendment, IBusinessDayCalendarSource? calendars)
    {
        static (FinancialArrangementDefinition?, ArrangementDiagnostic?) Refuse(string code, string message,
            ArrangementDiagnosticSeverity severity = ArrangementDiagnosticSeverity.Error) => (null, new(code, severity, Field, message));
        var effective = amendment.EffectiveDate;
        var election = amendment.Reamortization!.Election;
        var stated = amendment.Reamortization.Installments ?? [];
        var kind = original.Repayment.Kind;
        var formula = original.Repayment.RecastFormula ?? (kind == ArrangementRepaymentKind.ExplicitSchedule ? null : new ArrangementRecastFormula(kind, original.Repayment.InterestOnlyPeriods));
        var maturity = amendment.NewMaturityDate ?? original.MaturityDate;
        if (!Enum.IsDefined(election))
            return Refuse("ReamortizationElectionInvalid", "Choose whether installments are preserved, recast or stated.");
        if (kind == ArrangementRepaymentKind.Bullet)
            return Refuse("ReamortizationNotApplicable", "A bullet arrangement has no installments to restate; change its maturity alone.", ArrangementDiagnosticSeverity.Unsupported);
        if (maturity <= effective)
            return Refuse("AmendmentMaturityInvalid", "The new maturity must follow the effective date.");
        if ((election == ArrangementReamortizationElection.StateInstallments) != (stated.Count > 0))
            return Refuse("InstallmentsMismatch", "List installments only, and always, when the amendment states them.");
        if (original.DelayedDraw is { } commitment && effective <= commitment.CommitmentTerminationDate)
            return Refuse("ReamortizationBeforeCommitmentEnds", "Remaining principal can be restated only after the commitment terminates, when the amount drawn is settled.");

        if (election == ArrangementReamortizationElection.PreserveInstallments && amendment.NewRate is not null && formula?.Kind == ArrangementRepaymentKind.LevelPayment)
            return Refuse("LevelRepricingAmbiguous", "Keeping installments at a new rate does not say whether the payment or its principal stays the same. Recast or state the installments.", ArrangementDiagnosticSeverity.Unsupported);

        var periods = Periods(original, calendars);
        if (!periods.Any(p => p.PaymentDate == effective) || !periods.Any(p => p.AccrualStart == effective))
            return Refuse("ReamortizationNotOnPaymentDate", "Remaining principal is restated from a payment date on which a new accrual period starts.");
        if (Principal(original, calendars) is not { } scheduled)
            return Refuse("ReamortizationNotCalculated", "The original principal schedule could not be calculated.");
        var past = scheduled.Where(p => p.PaymentDate <= effective).ToArray();
        var outstanding = FinancialArrangementDelayedDraw.TotalAdvanced(original) - past.Sum(p => p.Amount);
        if (outstanding <= 0)
            return Refuse("NothingOutstanding", "No principal remains after the effective date.");

        // The installments the terms schedule, without the balance a schedule leaves for maturity.
        var installments = kind == ArrangementRepaymentKind.ExplicitSchedule ? original.Repayment.Schedule! : scheduled;
        IReadOnlyList<StructuredPrincipalScheduleEntry> future;
        switch (election)
        {
            case ArrangementReamortizationElection.PreserveInstallments:
                future = installments.Where(p => p.PaymentDate > effective && p.PaymentDate <= maturity).OrderBy(p => p.PaymentDate).ToArray();
                if (maturity > original.MaturityDate && future.Sum(p => p.Amount) == outstanding)
                    return Refuse("MaturityAmendmentHasNoEffect", "The preserved installments already repay everything before the new maturity. Recast or state the installments to use the longer term.");
                break;
            case ArrangementReamortizationElection.StateInstallments:
                if (stated.Any(p => p is null || p.Amount <= 0 || p.PaymentDate <= effective || p.PaymentDate > maturity) || stated.Select(p => p.PaymentDate).Distinct().Count() != stated.Count)
                    return Refuse("InstallmentsInvalid", "Each stated installment needs a positive amount and its own date after the effective date and by the new maturity.");
                future = stated.OrderBy(p => p.PaymentDate).ToArray();
                break;
            default:
                if (formula is null)
                    return Refuse("RecastNeedsFormula", "An explicit schedule has no formula to recast. State the remaining installments instead.", ArrangementDiagnosticSeverity.Unsupported);
                var dates = Periods(Bullet(amended, maturity), calendars).Select(p => p.PaymentDate).Distinct().Order().ToArray();
                var remaining = dates.Where(date => date > effective).ToArray();
                if (formula.Kind == ArrangementRepaymentKind.LevelPayment)
                {
                    if (Level(amended, effective, maturity, outstanding, calendars) is not { } level || !level.All(p => remaining.Contains(p.PaymentDate)))
                        return Refuse("RecastDatesMisaligned", "A level payment cannot be recast on this calendar without moving payment dates. State the remaining installments instead.", ArrangementDiagnosticSeverity.Unsupported);
                    // The final installment absorbs the engine's eight-decimal rounding, so the total is exactly what is owed.
                    future = [.. level[..^1], level[^1] with { Amount = outstanding - level[..^1].Sum(p => p.Amount) }];
                    break;
                }
                // Interest-only periods already served count; only those left delay the first installment.
                var interestOnlyLeft = Math.Max(0, (formula.InterestOnlyPeriods ?? 0) - periods.Select(p => p.PaymentDate).Distinct().Count(date => date <= effective));
                var paying = remaining.Skip(interestOnlyLeft).ToArray();
                if (paying.Length == 0)
                    return Refuse("InterestOnlyPeriodsExceedTerm", "No payment date remains after the interest-only periods.");
                var regular = decimal.Round(outstanding / paying.Length, CurrencyMinorUnits.GetPrecision(original.Currency), MidpointRounding.AwayFromZero);
                future = paying.Select((date, i) => new StructuredPrincipalScheduleEntry(date, i == paying.Length - 1 ? outstanding - regular * (paying.Length - 1) : regular)).ToArray();
                if (future[^1].Amount <= 0)
                    return Refuse("InstallmentsInvalid", "The outstanding principal is too small to spread over the remaining payment dates.");
                break;
        }
        if (future.Sum(p => p.Amount) > outstanding)
            return Refuse("InstallmentsExceedOutstanding", string.Create(CultureInfo.InvariantCulture, $"The remaining installments exceed the {outstanding} outstanding on {effective:yyyy-MM-dd}."));
        // Business days can move the last payment past the maturity date. The engine repays the balance then anyway.
        StructuredPrincipalScheduleEntry[] schedule = [.. past, .. future.Where(p => p.PaymentDate <= maturity)];
        if (schedule.Length == 0)
            return Refuse("InstallmentsInvalid", "No installment is left to schedule before the new maturity.");
        return (amended with
        {
            MaturityDate = maturity,
            Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: schedule)
            { RecastFormula = election == ArrangementReamortizationElection.StateInstallments ? null : formula },
            // The interest-only template has no explicit schedule; the amortizing template carries the same terms.
            TemplateId = original.TemplateId == FinancialArrangementTemplates.InterestOnlyThenAmortizingLoan ? FinancialArrangementTemplates.FixedRateAmortizingLoan : original.TemplateId
        }, null);
    }

    private static IReadOnlyList<ContractualSchedulePeriodView> Periods(FinancialArrangementDefinition definition, IBusinessDayCalendarSource? calendars)
        => FinancialArrangementBuilder.BuildEngineContract(definition, calendars).Contract is { } contract
            ? ContractualCashFlowEngine.AccrualPeriods(contract, contract.Streams[0], calendars) : [];

    /// <summary>
    /// Every principal repayment over the full life. Floating repayment never depends on the rate, so a
    /// zero-rate fixed twin gives the same principal without needing past fixings or a curve.
    /// </summary>
    private static StructuredPrincipalScheduleEntry[]? Principal(FinancialArrangementDefinition d, IBusinessDayCalendarSource? calendars)
    {
        var twin = d with { Fees = null, Prepayment = null };
        if (d.Floating is not null)
            twin = twin with
            {
                Floating = null,
                FixedRate = 0m,
                TemplateId = d.DelayedDraw is not null ? FinancialArrangementTemplates.FixedRateDelayedDrawLoan
                    : d.Repayment.Kind == ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal ? FinancialArrangementTemplates.InterestOnlyThenAmortizingLoan
                    : FinancialArrangementTemplates.FixedRateAmortizingLoan
            };
        return PrincipalLines(FinancialArrangementBuilder.Preview(new(twin), calendars));
    }

    /// <summary>The outstanding balance as its own level-payment loan from the effective date, at the amended rates.</summary>
    private static StructuredPrincipalScheduleEntry[]? Level(FinancialArrangementDefinition d, DateOnly effective, DateOnly maturity, decimal outstanding, IBusinessDayCalendarSource? calendars)
    {
        var revisions = (d.RateRevisions ?? []).OrderBy(r => r.EffectiveDate).ToArray();
        var later = revisions.Where(r => r.EffectiveDate > effective && r.EffectiveDate < maturity).ToArray();
        return PrincipalLines(FinancialArrangementBuilder.Preview(new(d with
        {
            StartDate = effective,
            MaturityDate = maturity,
            Principal = outstanding,
            Repayment = new(ArrangementRepaymentKind.LevelPayment),
            FixedRate = revisions.LastOrDefault(r => r.EffectiveDate <= effective)?.Rate ?? d.FixedRate,
            RateRevisions = later.Length > 0 ? later : null,
            Fees = null,
            Prepayment = null,
            Conventions = d.Conventions is { } c ? c with { FirstRegularDate = null } : null
        }), calendars));
    }

    private static FinancialArrangementDefinition Bullet(FinancialArrangementDefinition d, DateOnly maturity)
        => new(FinancialArrangementTemplates.FixedRateBullet, d.Name, d.Currency, d.StartDate, maturity, d.Principal, d.PaymentMonths, d.DayCount,
            ArrangementRateUnit.Fraction, new(ArrangementRepaymentKind.Bullet), FixedRate: 0m, Conventions: d.Conventions);

    private static StructuredPrincipalScheduleEntry[]? PrincipalLines(FinancialArrangementPreview preview)
        => preview.IsCalculated
            ? preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal).Select(l => new StructuredPrincipalScheduleEntry(l.Date, Math.Abs(l.Amount))).ToArray()
            : null;
}
