using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// One dealt unit movement in a single share class: a subscription that issued
/// <see cref="Units"/> for <see cref="CashAmount"/>, or a redemption that cancelled
/// <see cref="Units"/> for <see cref="CashAmount"/> of proceeds, both at <see cref="NavPerUnit"/>.
/// These are the figures a dealing strike produced, not requests.
/// </summary>
public sealed record FundUnitMovement(
    string MovementId,
    string InvestorId,
    DateOnly DealingDate,
    FundDealingOrderKind Kind,
    decimal NavPerUnit,
    decimal CashAmount,
    decimal Units);

/// <summary>
/// Validates and folds dealt unit movements into per-investor unit holdings at a date.
/// </summary>
/// <remarks>
/// A movement on a date is part of the holdings at the close of that date. Every movement on one
/// date is applied before holdings are checked, so same-day subscriptions and redemptions do not
/// depend on submission order. The register is inconsistent, and is refused, when an identifier
/// repeats, when a movement's units and cash do not agree at its own dealing price under
/// <see cref="NavPerUnitCalculator"/>, or when any investor's units would fall below zero.
/// </remarks>
public static class FundUnitMovementRegister
{
    /// <summary>
    /// Returns the movements trimmed and ordered by dealing date then identifier. A list this method
    /// already returned for the same currency is returned as it is: it cannot have changed since.
    /// </summary>
    /// <exception cref="ArgumentException">The register is inconsistent.</exception>
    public static IReadOnlyList<FundUnitMovement> Normalize(IReadOnlyList<FundUnitMovement>? movements, string currency)
    {
        if (movements is NormalizedMovements known && string.Equals(known.Currency, currency, StringComparison.Ordinal))
            return known;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<FundUnitMovement>();
        foreach (var movement in movements ?? [])
        {
            if (movement is null || string.IsNullOrWhiteSpace(movement.MovementId) || string.IsNullOrWhiteSpace(movement.InvestorId))
                throw new ArgumentException("Every unit movement needs a movement identifier and an investor.", nameof(movements));
            var id = movement.MovementId.Trim();
            if (!ids.Add(id))
                throw new ArgumentException($"Unit movement '{id}' appears more than once; a repeated movement would count its units twice.", nameof(movements));
            if (!Enum.IsDefined(movement.Kind))
                throw new ArgumentException($"Unit movement '{id}' is neither a subscription nor a redemption.", nameof(movements));
            // A dust redemption can deal with proceeds that round to zero; a subscription always brings cash.
            var cashFloorBreached = movement.Kind == FundDealingOrderKind.Subscription ? movement.CashAmount <= 0m : movement.CashAmount < 0m;
            if (movement.NavPerUnit <= 0m || cashFloorBreached || movement.Units <= 0m)
                throw new ArgumentException($"Unit movement '{id}' needs a positive dealing price and unit quantity, and cash that is positive for a subscription and not negative for a redemption.", nameof(movements));
            if (NavPerUnitCalculator.RoundUnits(movement.Units) != movement.Units)
                throw new ArgumentException($"Unit movement '{id}' has more unit precision than the register keeps ({NavPerUnitCalculator.UnitDecimals} decimals).", nameof(movements));
            if (LedgerCurrencyRounding.RoundCurrency(movement.CashAmount, currency) != movement.CashAmount)
                throw new ArgumentException($"Unit movement '{id}' has more cash precision than {currency} allows.", nameof(movements));

            var consistent = movement.Kind == FundDealingOrderKind.Subscription
                ? NavPerUnitCalculator.UnitsForSubscription(movement.CashAmount, movement.NavPerUnit) == movement.Units
                : NavPerUnitCalculator.CashForRedemption(movement.Units, movement.NavPerUnit, currency) == movement.CashAmount;
            if (!consistent)
                throw new ArgumentException($"Unit movement '{id}' does not agree with its own dealing price: units and cash must follow from {movement.NavPerUnit}.", nameof(movements));

            normalized.Add(movement with { MovementId = id, InvestorId = movement.InvestorId.Trim() });
        }

        var ordered = normalized.OrderBy(static movement => movement.DealingDate)
            .ThenBy(static movement => movement.MovementId, StringComparer.Ordinal)
            .ToArray();

        // Fold once through every date so an over-redemption anywhere in history is refused.
        var running = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var day in ordered.GroupBy(static movement => movement.DealingDate))
        {
            foreach (var movement in day)
                running[movement.InvestorId] = running.GetValueOrDefault(movement.InvestorId) + Signed(movement);
            var negative = running.Where(static pair => pair.Value < 0m).Select(static pair => pair.Key)
                .OrderBy(static id => id, StringComparer.Ordinal).FirstOrDefault();
            if (negative is not null)
                throw new ArgumentException($"Investor '{negative}' redeems more units than held at the close of {day.Key:yyyy-MM-dd}.", nameof(movements));
        }

        return new NormalizedMovements(ordered, currency);
    }

    /// <summary>Units each investor holds at the close of <paramref name="asOf"/>, investors ordinal-ordered.</summary>
    public static IReadOnlyDictionary<string, decimal> HoldingsAt(IReadOnlyList<FundUnitMovement> normalized, DateOnly asOf) =>
        Fold(normalized, movement => movement.DealingDate <= asOf);

    /// <summary>Units each investor holds before any dealing on <paramref name="date"/>, investors ordinal-ordered.</summary>
    internal static IReadOnlyDictionary<string, decimal> HoldingsBefore(IReadOnlyList<FundUnitMovement> normalized, DateOnly date) =>
        Fold(normalized, movement => movement.DealingDate < date);

    private static SortedDictionary<string, decimal> Fold(IReadOnlyList<FundUnitMovement> normalized, Func<FundUnitMovement, bool> included)
    {
        var holdings = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var movement in normalized)
            if (included(movement))
                holdings[movement.InvestorId] = holdings.GetValueOrDefault(movement.InvestorId) + Signed(movement);
        return new SortedDictionary<string, decimal>(holdings, StringComparer.Ordinal);
    }

    // Never hands out its array, so holding one is proof that Normalize accepted these movements.
    private sealed class NormalizedMovements(FundUnitMovement[] ordered, string currency) : IReadOnlyList<FundUnitMovement>
    {
        public string Currency { get; } = currency;
        public int Count => ordered.Length;
        public FundUnitMovement this[int index] => ordered[index];
        public IEnumerator<FundUnitMovement> GetEnumerator() => ((IEnumerable<FundUnitMovement>)ordered).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal static decimal Signed(FundUnitMovement movement) =>
        movement.Kind == FundDealingOrderKind.Subscription ? movement.Units : -movement.Units;

    // 1.50 and 1.5 are the same amount; a digest must not depend on how a caller wrote it.
    internal static string Canonical(decimal value) =>
        value.ToString("G29", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Appends one length-prefixed field, so identifiers containing delimiters cannot make two
    /// different inputs produce the same digest text.
    /// </summary>
    internal static System.Text.StringBuilder Field(this System.Text.StringBuilder builder, string value) =>
        builder.Append(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('#').Append(value).Append(';');

    internal static void AppendDigest(System.Text.StringBuilder builder, IReadOnlyList<FundUnitMovement> normalized)
    {
        foreach (var movement in normalized)
            builder.Field("m").Field(movement.MovementId).Field(movement.InvestorId)
                .Field(movement.DealingDate.ToString("O")).Field(movement.Kind.ToString())
                .Field(Canonical(movement.NavPerUnit)).Field(Canonical(movement.CashAmount))
                .Field(Canonical(movement.Units));
    }
}
