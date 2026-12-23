using System.Globalization;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// Dated replacements of a fee, or of a floating floor and cap. Each keeps the original term and adds a
/// step, so the terms before the effective date stay on record. Pure: no clock, I/O or persistence.
/// </summary>
internal static class FinancialArrangementDatedTerms
{
    private const int MaxSteps = 1200;
    private const string BoundsField = "floating.boundSteps";
    private const string FeesField = "fees";

    /// <summary>The fee's amount or rate in force on <paramref name="date"/>.</summary>
    internal static decimal AmountOn(ArrangementFee fee, DateOnly date)
        => (fee.Steps ?? []).Where(s => s.EffectiveDate <= date).OrderBy(s => s.EffectiveDate).LastOrDefault()?.Amount ?? fee.Amount;

    /// <summary>Charges measured over accrual periods, which cannot change inside one without a split method.</summary>
    private static bool FollowsPeriods(ArrangementFeeKind kind)
        => kind is ArrangementFeeKind.PeriodicFixed or ArrangementFeeKind.AnnualOpeningBalance or ArrangementFeeKind.Commitment;

    internal static void Validate(FinancialArrangementDefinition d, List<ArrangementDiagnostic> issues)
    {
        void Error(string code, string field, string message) => issues.Add(new(code, ArrangementDiagnosticSeverity.Error, field, message));
        void Rate(decimal? value, string field)
        {
            if (FinancialArrangementBuilder.ToFraction(value, d.RateUnit) is > 1m or < -1m)
                Error("RateOutOfRange", field, string.Create(CultureInfo.InvariantCulture, $"{value} {d.RateUnit} is above 100%; check the rate unit."));
        }
        bool Dates(IReadOnlyList<(DateOnly Date, string? Reason)?> steps, string field, string noun)
        {
            if (steps.Count is 0 or > MaxSteps || steps.Any(s => s is null))
                Error("DatedStepsInvalid", field, $"State between one and {MaxSteps} {noun} steps, or omit them.");
            else if (steps.Any(s => s!.Value.Date <= d.StartDate || s.Value.Date >= d.MaturityDate))
                Error("DatedStepOutsideTerm", field, $"Each {noun} step must take effect strictly inside the term.");
            else if (steps.Any(s => string.IsNullOrWhiteSpace(s!.Value.Reason)))
                Error("DatedStepReasonRequired", field, $"Each {noun} step records the clause or amendment it comes from.");
            else if (steps.Select(s => s!.Value.Date).Distinct().Count() != steps.Count)
                Error("DatedStepDuplicate", field, $"Two {noun} steps cannot take effect on the same date.");
            else
                return true;
            return false;
        }

        if (d.Repayment.RecastFormula is { } formula && (d.Repayment.Kind != ArrangementRepaymentKind.ExplicitSchedule
            || formula.Kind is not (ArrangementRepaymentKind.EqualPrincipal or ArrangementRepaymentKind.LevelPayment or ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal)
            || (formula.Kind == ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal) != (formula.InterestOnlyPeriods is > 0)))
            Error("RecastFormulaInvalid", "repayment.recastFormula", "A recast formula accompanies an explicit schedule and names equal principal, level payment, or interest-only periods with their count.");
        if (d.Floating?.BoundSteps is { } bounds && Dates(bounds.Select(s => s is null ? ((DateOnly, string?)?)null : (s.EffectiveDate, s.Reason)).ToArray(), BoundsField, "floor and cap"))
        {
            foreach (var step in bounds)
            {
                Rate(step.Floor, BoundsField);
                Rate(step.Cap, BoundsField);
                if (step.Floor > step.Cap)
                    Error("FloorAboveCap", BoundsField, "The floor exceeds the cap.");
            }
        }
        foreach (var fee in (d.Fees ?? []).Where(f => f?.Steps is not null))
        {
            if (!Dates(fee.Steps!.Select(s => s is null ? ((DateOnly, string?)?)null : (s.EffectiveDate, s.Reason)).ToArray(), FeesField, $"fee {fee.FeeId}"))
                continue;
            if (fee.Kind == ArrangementFeeKind.Upfront)
                Error("UpfrontFeeCannotChange", FeesField, $"Fee {fee.FeeId} is charged once on the start date, so a later step cannot change it.");
            foreach (var step in fee.Steps!)
            {
                if (step.Amount < 0)
                    Error("FeeNegative", FeesField, "A fee amount cannot be negative.");
                if (fee.Basis != ArrangementFeeBasis.FixedAmount)
                    Rate(step.Amount, FeesField);
            }
        }
    }

    /// <summary>Steps that fall inside an accrual period, which no stated method splits.</summary>
    internal static ArrangementDiagnostic? BoundaryIssue(FinancialArrangementDefinition d, Func<IReadOnlySet<DateOnly>> accrualStarts)
    {
        var dated = (d.Floating?.BoundSteps ?? []).Select(s => (s.EffectiveDate, Field: BoundsField, Code: "BoundStepNotOnAccrualStart"))
            .Concat((d.Fees ?? []).Where(f => FollowsPeriods(f.Kind)).SelectMany(f => (f.Steps ?? []).Select(s => (s.EffectiveDate, Field: FeesField, Code: "FeeStepNotOnAccrualStart"))))
            .ToArray();
        if (dated.Length == 0)
            return null;
        var starts = accrualStarts();
        var off = dated.Where(s => !starts.Contains(s.EffectiveDate)).ToArray();
        return off.Length == 0
            ? null
            : new(off[0].Code, ArrangementDiagnosticSeverity.Error, off[0].Field, string.Create(CultureInfo.InvariantCulture,
                $"The change dated {off[0].EffectiveDate:yyyy-MM-dd} falls inside an accrual period. It must take effect on an accrual period start."));
    }

    internal static IEnumerable<string> Assumptions(FinancialArrangementDefinition d)
    {
        if (d.Floating?.BoundSteps is { } bounds)
            yield return $"Floor and cap changes: {string.Join("; ", bounds.Where(s => s is not null).OrderBy(s => s.EffectiveDate).Select(s => string.Create(CultureInfo.InvariantCulture, $"from {s.EffectiveDate:yyyy-MM-dd} floor {s.Floor?.ToString(CultureInfo.InvariantCulture) ?? "none"}, cap {s.Cap?.ToString(CultureInfo.InvariantCulture) ?? "none"} {d.RateUnit} ({s.Reason?.Trim()})")))}. Each replaces both bounds.";
        foreach (var fee in (d.Fees ?? []).Where(f => f?.Steps is not null))
            yield return $"Fee {fee.FeeId} changes: {string.Join("; ", fee.Steps!.Where(s => s is not null).OrderBy(s => s.EffectiveDate).Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.Amount} from {s.EffectiveDate:yyyy-MM-dd} ({s.Reason?.Trim()})")))}. Its kind and basis do not change.";
    }
}
