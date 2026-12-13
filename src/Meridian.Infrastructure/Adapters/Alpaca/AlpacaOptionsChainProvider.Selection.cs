using System.Globalization;
using Meridian.Contracts.Domain.Enums;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public sealed partial class AlpacaOptionsChainProvider
{
    internal static IReadOnlyList<decimal> SelectStrikesAroundTheMoney(
        IReadOnlyList<decimal> ascendingStrikes, decimal underlyingPrice, int strikeRange)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(strikeRange);
        if (ascendingStrikes.Count == 0)
            return ascendingStrikes;

        var atTheMoney = 0;
        for (var index = 1; index < ascendingStrikes.Count; index++)
        {
            // Strictly closer only: of two equidistant strikes the lower one is at the money.
            if (Math.Abs(ascendingStrikes[index] - underlyingPrice) < Math.Abs(ascendingStrikes[atTheMoney] - underlyingPrice))
                atTheMoney = index;
        }

        // Bounding the reach by the listing keeps an oversized range from overflowing the index.
        var reach = Math.Min(strikeRange, ascendingStrikes.Count);
        var first = Math.Max(0, atTheMoney - reach);
        var last = Math.Min(ascendingStrikes.Count - 1, atTheMoney + reach);
        var kept = new decimal[last - first + 1];
        for (var index = first; index <= last; index++)
            kept[index - first] = ascendingStrikes[index];
        return kept;
    }

    internal static bool TryParseOccRightAndStrike(string ticker, out OptionRight right, out decimal strike)
    {
        right = default;
        strike = 0m;
        if (string.IsNullOrWhiteSpace(ticker) || ticker.Length < 16)
            return false;

        // The six characters before the right are the yyMMdd expiration.
        foreach (var digit in ticker.AsSpan(ticker.Length - 15, 6))
        {
            if (!char.IsAsciiDigit(digit))
                return false;
        }

        switch (ticker[^9])
        {
            case 'C':
                right = OptionRight.Call;
                break;
            case 'P':
                right = OptionRight.Put;
                break;
            default:
                return false;
        }

        if (!long.TryParse(ticker.AsSpan(ticker.Length - 8), NumberStyles.None, CultureInfo.InvariantCulture, out var strikeMillis))
            return false;

        strike = strikeMillis / 1000m;
        return strike > 0m;
    }

}
