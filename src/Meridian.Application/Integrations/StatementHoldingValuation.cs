using System.Globalization;
using System.Text.RegularExpressions;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Application.Integrations;

/// <summary>
/// One statement position in the units a balance needs. <paramref name="Value"/> never includes accrued interest.
/// </summary>
/// <param name="Problem">Why the stated value contradicts the stated quantity and price, or null.</param>
/// <param name="Caution">What could not be checked, or null.</param>
internal sealed record StatementHolding(
    string Identifier, string IdentifierType, string? Name, string? AssetClass, decimal Quantity, decimal Value,
    decimal? ContractMultiplier, decimal? AccruedInterest, string? Problem, string? Caution)
{
    /// <summary>True when nothing shows whether the stated value already contains the accrued interest.</summary>
    public bool AccruedBasisUnknown { get; init; }
}

/// <summary>
/// Checks the stated value of an option or a bond against its quantity and price. An option's price is per share
/// and a bond's is a percentage of face, so a wrong unit changes the value by a factor of 100.
/// </summary>
internal static partial class StatementHoldingValuation
{
    private const decimal StandardContract = 100m;

    public static StatementHolding Read(StatementCanonicalRecord row, DateOnly? asOf)
    {
        var symbol = row.Symbol.Trim();
        var terms = row.Instrument;
        var assetClass = terms?.AssetClass ?? (OccSymbol(symbol) is null ? null : SecurityAssetClassNames.Option);
        var plain = new StatementHolding(symbol, "Symbol", terms?.Name, assetClass, row.Quantity, row.CashAmount,
            null, terms?.AccruedInterest is 0m ? null : terms?.AccruedInterest, null, null);
        return assetClass switch
        {
            SecurityAssetClassNames.Option => ReadOption(row, plain, asOf),
            SecurityAssetClassNames.Bond or SecurityAssetClassNames.TreasuryBill => ReadBond(row, plain),
            // Their stated value is the exposure, not what the position is worth.
            SecurityAssetClassNames.Future or SecurityAssetClassNames.Cfd => plain with
            {
                Problem = $"{symbol} is a {(assetClass == SecurityAssetClassNames.Future ? "future" : "contract for difference")}. "
                    + "Its stated value is exposure rather than wealth, so these positions are not supported yet."
            },
            _ => plain
        };
    }

    /// <summary>
    /// One spelling per security. Institutions write one share class as "ABC B", "ABC.B", "ABC/B" or "ABC-B", pad an
    /// option's root with spaces, and name a US or Canadian bond by CUSIP or by the ISIN that contains it.
    /// </summary>
    public static string CanonicalSymbol(string symbol)
    {
        if (OccSymbol(symbol) is { } option)
            return option;
        var upper = symbol.Trim().ToUpperInvariant();
        if ((upper.StartsWith("US", StringComparison.Ordinal) || upper.StartsWith("CA", StringComparison.Ordinal))
            && SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.Isin, upper, out _))
            return upper[2..11];
        return string.Join('.', upper.Split([' ', '.', '/', '-'], StringSplitOptions.RemoveEmptyEntries));
    }

    private static StatementHolding ReadOption(StatementCanonicalRecord row, StatementHolding holding, DateOnly? asOf)
    {
        var occ = OccSymbol(holding.Identifier);
        // An adjusted contract, whose root ends in a digit, can deliver something other than 100 shares.
        var multiplier = row.Instrument?.ContractMultiplier ?? (occ is not null && !char.IsAsciiDigit(occ[^16]) ? StandardContract : null);
        var expiry = row.Instrument?.Expiration ?? (occ is not null
            && DateOnly.TryParseExact(occ[^15..^9], "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stated) ? stated : null);
        holding = holding with { ContractMultiplier = multiplier, AccruedInterest = null };
        if (row.Quantity != 0m && expiry < asOf)
            holding = holding with { Caution = $"{holding.Identifier} expired on {expiry:yyyy-MM-dd}, before the statement date." };
        if (multiplier is not { } size || row.Price == 0m)
        {
            return row.Quantity == 0m ? holding : holding with
            {
                Caution = holding.Caution ?? $"{holding.Identifier}: the statement gives no {(multiplier is null ? "contract size" : "price")}, so its value could not be checked."
            };
        }

        var expected = row.Quantity * row.Price * size;
        return Agrees(row.CashAmount, expected, row.Quantity * size, row.Price) ? holding : holding with
        {
            Problem = $"{holding.Identifier}: {Number(row.Quantity)} contract(s) of {Number(size)} at {Number(row.Price)} come to {Money(expected)}, "
                + $"but the statement values them at {Money(row.CashAmount)}."
        };
    }

    private static StatementHolding ReadBond(StatementCanonicalRecord row, StatementHolding holding)
    {
        var terms = row.Instrument;
        if (terms?.Cusip is { } cusip)
            holding = holding with { Identifier = cusip, IdentifierType = "Cusip", Name = holding.Name ?? row.Symbol.Trim() };
        else if (terms?.Isin is { } isin)
            holding = holding with { Identifier = isin, IdentifierType = "Isin", Name = holding.Name ?? row.Symbol.Trim() };
        // A stated zero is an answer for a bond, unlike for a share.
        holding = holding with { AccruedInterest = terms?.AccruedInterest };
        if (row.Quantity == 0m)
            return holding;

        var name = holding.Name ?? holding.Identifier;
        var accrued = holding.AccruedInterest;
        if (accrued is { } interest && Math.Sign(interest) * Math.Sign(row.Quantity) < 0)
            return holding with { Problem = $"The face amount and accrued interest of {name} contradict each other." };
        if (accrued is null && holding.AssetClass == SecurityAssetClassNames.Bond)
            holding = holding with { Caution = $"{name}: the statement gives no accrued interest, so none is counted." };
        if (row.Price == 0m)
            return holding with
            {
                Caution = $"{name}: the statement gives no price, so its value could not be checked.",
                AccruedBasisUnknown = accrued is not (null or 0m)
            };

        var units = row.Quantity * (terms?.PrincipalFactor ?? 1m) / 100m;
        var clean = units * row.Price;
        if (Agrees(row.CashAmount, clean, units, row.Price))
            return holding;
        if (accrued is { } included && Agrees(row.CashAmount, clean + included, units, row.Price))
            return holding with { Value = row.CashAmount - included };
        return holding with
        {
            Problem = $"{name}: {Number(row.Quantity)} of face at {Number(row.Price)}% of par comes to {Money(clean)}, "
                + $"but the statement values it at {Money(row.CashAmount)}.",
            AccruedBasisUnknown = accrued is not (null or 0m)
        };
    }

    // The price is rounded to its last digit, and the value to a cent.
    private static bool Agrees(decimal stated, decimal expected, decimal units, decimal price)
        => Math.Abs(stated - expected) <= 0.01m + Math.Abs(units) * 0.5m * new decimal(1, 0, 0, false, price.Scale);

    /// <summary>The compact 21-character-or-shorter option symbol, or null when the text is not one.</summary>
    private static string? OccSymbol(string symbol)
        => OccPattern().Match(symbol.Trim()) is { Success: true } match
            ? string.Concat(match.Groups[1].ValueSpan, match.Groups[2].ValueSpan).ToUpperInvariant() : null;

    [GeneratedRegex(@"^([A-Z]{1,5}[0-9]?)\s*([0-9]{6}[CP][0-9]{8})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OccPattern();

    private static string Number(decimal value) => value.ToString("#,##0.############", CultureInfo.InvariantCulture);

    private static string Money(decimal value) => value.ToString("#,##0.00", CultureInfo.InvariantCulture);
}
