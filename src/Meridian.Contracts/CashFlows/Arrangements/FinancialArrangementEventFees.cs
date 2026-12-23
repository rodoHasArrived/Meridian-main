using System.Globalization;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// The event-fee component: a fee triggered by a dated movement of a commitment. The amount is fixed per
/// event or a percent of what moved, and is due on the event date. The same rule serves draws and
/// cancellations; another event kind only has to say which dated movements trigger it. Pure: no clock,
/// I/O, persistence, ledger or execution effects.
/// </summary>
internal static class FinancialArrangementEventFees
{
    internal static bool IsEventFee(ArrangementFeeKind kind) => kind is ArrangementFeeKind.PerDraw or ArrangementFeeKind.PerCancellation;

    internal static bool HasEventFee(FinancialArrangementDefinition d) => (d.Fees ?? []).Any(f => f is not null && IsEventFee(f.Kind));

    /// <summary>Whether <paramref name="line"/> is a fee triggered by a stated draw or cancellation.</summary>
    internal static bool IsEventFeeLine(FinancialArrangementDefinition d, ArrangementCashFlowLine line)
        => line.Component == ArrangementCashFlowComponent.Fee
            && (d.Fees ?? []).Any(f => f is not null && IsEventFee(f.Kind) && string.Equals(f.FeeId, line.ComponentId, StringComparison.Ordinal));

    /// <summary>
    /// Checks the kind and basis pairing for a delayed-draw arrangement. Returns true when the fee was
    /// handled here, so the commitment-fee rules do not judge it a second time.
    /// </summary>
    internal static bool ValidateBasis(FinancialArrangementDefinition d, ArrangementFee fee, List<ArrangementDiagnostic> issues)
    {
        var isEvent = IsEventFee(fee.Kind);
        if (!isEvent && fee.Basis != ArrangementFeeBasis.PercentOfEventAmount)
            return false;
        if (!isEvent || fee.Basis is not (ArrangementFeeBasis.FixedAmount or ArrangementFeeBasis.PercentOfEventAmount))
            issues.Add(new("EventFeeBasisInvalid", ArrangementDiagnosticSeverity.Error, "fees",
                "A fee on each draw or cancellation is a fixed amount per event or a percent of the amount drawn or cancelled, and only those fees use the event amount."));
        else if (Events(d, fee.Kind).Count == 0)
            issues.Add(new("EventFeeNotTriggered", ArrangementDiagnosticSeverity.Info, "fees",
                $"Fee {fee.FeeId} is retained, but no commitment reduction is stated, so nothing is charged. Commitment that expires undrawn is not a cancellation."));
        return true;
    }

    internal static IEnumerable<ArrangementCashFlowLine> Lines(FinancialArrangementDefinition d, DateOnly asOf, decimal sign)
    {
        foreach (var fee in (d.Fees ?? []).Where(f => IsEventFee(f.Kind)))
        {
            foreach (var (date, moved) in Events(d, fee.Kind).Where(e => e.Date >= asOf))
            {
                var stated = FinancialArrangementDatedTerms.AmountOn(fee, date);
                var amount = fee.Basis == ArrangementFeeBasis.FixedAmount
                    ? stated
                    : decimal.Round(moved * FinancialArrangementBuilder.ToFraction(stated, d.RateUnit)!.Value, 8, MidpointRounding.AwayFromZero);
                if (amount != 0)
                    yield return new(date, ArrangementCashFlowComponent.Fee, fee.FeeId, sign * amount, null, null, null, null, $"{fee.Kind}:{fee.Basis}");
            }
        }
    }

    internal static string? Assumption(FinancialArrangementDefinition d)
    {
        var fees = (d.Fees ?? []).Where(f => f is not null && IsEventFee(f.Kind)).ToArray();
        return fees.Length == 0
            ? null
            : $"Event fees: {string.Join("; ", fees.Select(Describe))}. Each is due on the event date and paid separately, never netted from the advance or added to principal. Commitment that expires undrawn triggers none.";

        string Describe(ArrangementFee fee) => string.Create(CultureInfo.InvariantCulture,
            $"{fee.FeeId} is {(fee.Basis == ArrangementFeeBasis.FixedAmount ? $"{fee.Amount} {d.Currency}" : $"{fee.Amount} {d.RateUnit} of the amount {(fee.Kind == ArrangementFeeKind.PerDraw ? "drawn" : "cancelled")}")} on each {(fee.Kind == ArrangementFeeKind.PerDraw ? "draw" : "cancellation")}");
    }

    private static IReadOnlyList<(DateOnly Date, decimal Amount)> Events(FinancialArrangementDefinition d, ArrangementFeeKind kind)
        => d.DelayedDraw is null ? []
            : kind == ArrangementFeeKind.PerDraw
                ? FinancialArrangementDelayedDraw.Advances(d).Select(x => (x.Date, x.Amount)).ToArray()
                : FinancialArrangementDelayedDraw.Reductions(d).Select(x => (x.Date, x.Amount)).ToArray();
}
