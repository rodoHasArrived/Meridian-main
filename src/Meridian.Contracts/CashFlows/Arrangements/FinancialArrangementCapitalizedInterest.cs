namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// The payment-in-kind (PIK) component. The shared engine already capitalizes a fixed share of each
/// accrual period's interest into the balance at the accrual end (<see cref="ContractualCashFlowStream.PikFraction"/>);
/// this component owns only what the engine cannot know: the explicit share unit, the supported
/// combinations and the statement of what the arrangement layer does and does not determine.
/// </summary>
/// <remarks>
/// Supported: fixed or floating interest with bullet repayment, so the accreted balance is repaid at
/// maturity. Refused rather than approximated: amortizing repayment (how capitalized amounts are
/// repaid is a separate contractual term), calls (a call price in percent of par does not say whether
/// par is original or accreted principal), holder puts (the same par ambiguity), a prepayment right (whether prepayment covers the accreted
/// balance is unstated), and any coupon that could be negative (capitalizing a negative amount would
/// reduce principal). Borrower PIK toggles are not represented.
/// </remarks>
public static class FinancialArrangementCapitalizedInterest
{
    public const string CapabilityName = "CapitalizedInterest";

    /// <summary>The engine's PIK fraction for a definition; zero when no PIK term is stated.</summary>
    public static decimal Fraction(FinancialArrangementDefinition definition)
        => definition.CapitalizedInterest is { } terms ? terms.CapitalizedSharePercent / 100m : 0m;

    internal static void Validate(FinancialArrangementDefinition d, FinancialArrangementTemplateDescriptor template, List<ArrangementDiagnostic> issues)
    {
        if (d.CapitalizedInterest is not { } terms)
            return;
        void Add(string code, ArrangementDiagnosticSeverity severity, string field, string message) => issues.Add(new(code, severity, field, message));
        const string Field = "capitalizedInterest";
        if (!template.AllowsCapitalizedInterest)
            Add("CapitalizedInterestNotSupportedByTemplate", ArrangementDiagnosticSeverity.Unsupported, Field,
                $"Payment-in-kind interest is not part of the {template.Title} template.");
        if (terms.CapitalizedSharePercent is <= 0m or > 100m)
            Add("CapitalizedShareOutOfRange", ArrangementDiagnosticSeverity.Error, $"{Field}.capitalizedSharePercent",
                "State the capitalized share as a percent above 0 and at most 100; omit the term when all interest is paid in cash.");
        if (d.Repayment?.Kind is not ArrangementRepaymentKind.Bullet)
            Add("CapitalizedInterestRequiresBullet", ArrangementDiagnosticSeverity.Unsupported, Field,
                "Payment-in-kind interest is supported with bullet repayment only; how capitalized amounts amortize is a separate term that is not modeled.");
        if (d.Calls is { Count: > 0 })
            Add("CapitalizedInterestWithCallsUnsupported", ArrangementDiagnosticSeverity.Unsupported, Field,
                "A call price in percent of par does not state whether par is original or accreted principal, so calls are not combined with payment-in-kind interest.");
        if (d.Puts is { Count: > 0 })
            Add("CapitalizedInterestWithPutsUnsupported", ArrangementDiagnosticSeverity.Unsupported, Field,
                "A put price in percent of par does not state whether par is original or accreted principal, so holder puts are not combined with payment-in-kind interest.");
        if (d.Prepayment is not null)
            Add("CapitalizedInterestWithPrepaymentUnsupported", ArrangementDiagnosticSeverity.Unsupported, Field,
                "Whether a voluntary prepayment covers capitalized interest is not stated, so a prepayment right is not combined with payment-in-kind interest.");
        if (d.Floating is { } floating)
        {
            // With a reference-rate floor the lowest all-in rate is the floor plus the lowest stated spread.
            // Every floor that is ever in force must hold the line, so an amended floor counts too.
            var floors = (floating.BoundSteps ?? []).Where(step => step is not null).Select(step => step.Floor).Append(floating.Floor).ToArray();
            var lowestFloor = floors.Any(floor => floor is null) ? null : floors.Min();
            var lowestAllIn = floating.FloorCapBasis == ArrangementFloorCapBasis.ReferenceRate && lowestFloor is { } referenceFloor
                ? referenceFloor + (floating.SpreadSteps ?? []).Where(step => step is not null).Select(step => step.Spread).Append(floating.Spread).Min()
                : lowestFloor;
            if (FinancialArrangementBuilder.ToFraction(lowestAllIn, d.RateUnit) is not >= 0m)
                Add("CapitalizedInterestFloorRequired", ArrangementDiagnosticSeverity.Unsupported, "floating.floor",
                    "Floating payment-in-kind interest needs a floor that keeps the all-in rate at or above zero (an all-in floor of at least zero, or a reference-rate floor plus the lowest stated spread of at least zero) so capitalization can never reduce principal.");
        }
        else if (d.FixedRate < 0 || (d.RateRevisions ?? []).Any(r => r?.Rate < 0))
            Add("CapitalizedInterestNegativeRateUnsupported", ArrangementDiagnosticSeverity.Unsupported, Field,
                "Capitalizing a negative coupon would reduce principal; payment-in-kind interest requires nonnegative contractual rates.");
    }

    /// <summary>
    /// The accreted balance must be repaid with the final principal payment. A business-day convention
    /// can move the final payment before the accrual end (for example <c>Preceding</c> with unadjusted
    /// accruals), which would capitalize interest after principal is repaid; that ordering is refused.
    /// </summary>
    internal static void ValidateResolvedSchedule(ContractualCashFlowResult result, List<ArrangementDiagnostic> issues)
    {
        var events = result.Events;
        if (events.Count == 0)
            return;
        var lastRepayment = events.Where(e => e.ScheduledPrincipal + e.RedeemedPrincipal + e.ForecastPrepayment != 0)
            .Select(e => (DateOnly?)e.Date).Max();
        var capitalizedAfterRepayment = events.Any(e => e.CapitalizedInterest != 0 && (lastRepayment is null || e.Date > lastRepayment));
        if (capitalizedAfterRepayment || events[^1].ClosingBalance != 0)
            issues.Add(new("CapitalizedInterestAfterFinalRepayment", ArrangementDiagnosticSeverity.Unsupported, "capitalizedInterest",
                "The resolved schedule capitalizes interest on or after the final principal repayment (for example when a business-day convention moves the last payment before the accrual end), so the accreted balance would never be repaid. This ordering is not supported."));
    }

    internal static string Assumption(ArrangementCapitalizedInterestTerms terms)
        => $"Payment-in-kind: {terms.CapitalizedSharePercent}% of each period's interest is added to principal at the accrual end and the rest is paid in cash. "
           + "Later interest accrues on the accreted balance, and the principal repaid at maturity equals original principal plus capitalized interest. "
           + "Fees stated as a percent of original principal stay on original principal.";

    internal static ArrangementCapability Capability(bool calculated)
        => new(CapabilityName, calculated ? ArrangementSupportLevel.Supported : ArrangementSupportLevel.Unsupported,
            "Capitalized interest is shown as its own non-cash line and the accreted balance is repaid at maturity. "
            + "PIK income recognition, accretion accounting and credit impairment are not determined.");
}
