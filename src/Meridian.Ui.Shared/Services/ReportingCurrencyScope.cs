using System.Globalization;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Separates money-bearing rows a reporting-currency total may add from rows it must leave out.
/// </summary>
/// <remarks>
/// Adding EUR 50 to USD 100 has no meaning without an exchange-rate observation, and none is in
/// scope for these read models. The totals therefore cover the reporting currency only, and the
/// amounts left out are named in their own currency so a partial total never reads as a whole one.
/// This is the rule <see cref="TreasuryCashBasis"/> already applies to cash.
/// </remarks>
internal static class ReportingCurrencyScope
{
    /// <summary>
    /// Splits <paramref name="rows"/> by declared currency. A row that declares none is reported
    /// separately in <see cref="ReportingCurrencySplit{T}.Undeclared"/>; the caller decides whether
    /// its retained contract allows it into the total.
    /// </summary>
    public static ReportingCurrencySplit<T> Split<T>(
        IEnumerable<T> rows,
        string? reportingCurrency,
        Func<T, string?> currencyOf)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(currencyOf);

        var reporting = TreasuryCashBasis.NormalizeCurrency(reportingCurrency);
        var included = new List<T>();
        var undeclared = new List<T>();
        var other = new SortedDictionary<string, List<T>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var currency = TreasuryCashBasis.NormalizeCurrency(currencyOf(row));
            if (currency == TreasuryCashBasis.UnspecifiedCurrency)
            {
                undeclared.Add(row);
            }
            else if (currency == reporting)
            {
                included.Add(row);
            }
            else if (other.TryGetValue(currency, out var group))
            {
                group.Add(row);
            }
            else
            {
                other[currency] = [row];
            }
        }

        return new ReportingCurrencySplit<T>(reporting, included, undeclared, other);
    }

    /// <summary>Joins the notes that apply, or returns <see langword="null"/> when none does.</summary>
    public static string? JoinNotes(params string?[] notes)
    {
        var present = notes.Where(static note => !string.IsNullOrWhiteSpace(note)).ToArray();
        return present.Length == 0 ? null : string.Join(" ", present);
    }
}

/// <summary>Rows separated by <see cref="ReportingCurrencyScope.Split{T}"/>.</summary>
internal sealed record ReportingCurrencySplit<T>(
    string ReportingCurrency,
    IReadOnlyList<T> Included,
    IReadOnlyList<T> Undeclared,
    IReadOnlyDictionary<string, List<T>> OtherCurrencies)
{
    /// <summary>
    /// Included rows plus rows that declare no currency. Strategy runs recorded before the ledger
    /// currency was retained declare none, and keep counting in the reporting currency.
    /// </summary>
    public IReadOnlyList<T> IncludedOrUndeclared => Undeclared.Count == 0 ? Included : [.. Included, .. Undeclared];

    /// <summary>
    /// Names what the total leaves out, in its own currency, or returns <see langword="null"/> when
    /// every row shares the reporting currency.
    /// </summary>
    public string? DescribeExcluded(string measure, Func<T, decimal> amountOf)
    {
        if (OtherCurrencies.Count == 0)
        {
            return null;
        }

        var amounts = OtherCurrencies.Select(group =>
            $"{group.Value.Sum(amountOf).ToString("#,##0.00##########", CultureInfo.InvariantCulture)} {group.Key} from {group.Value.Count} source(s)");
        return $"{measure} in other currencies ({string.Join("; ", amounts)}) is not converted and is left out of the {ReportingCurrency} totals.";
    }
}
