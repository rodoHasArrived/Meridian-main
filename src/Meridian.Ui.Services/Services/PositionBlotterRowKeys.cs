using System.Globalization;
using Meridian.Contracts.Api;

namespace Meridian.Ui.Services;

/// <summary>
/// Builds the key that identifies one position-blotter row from one poll to the next.
/// </summary>
/// <remarks>
/// <see cref="ExecutionPositionDetailResponse.PositionKey"/> cannot do this for a brokerage book: it
/// is a token for one observation, and changes whenever the broker is read again. The row key uses
/// what the position is instead. Direction is part of it, so a position that flips from long to
/// short is a new row and does not inherit the operator's selection.
/// </remarks>
public static class PositionBlotterRowKeys
{
    private const char Separator = '\u001F';

    /// <summary>
    /// Returns one key per position, in the same order. Every key is unique. Positions that nothing
    /// but the observation token tells apart use that token, so they are replaced after a new
    /// broker read rather than matched to the wrong row.
    /// </summary>
    public static IReadOnlyList<string> Build(IReadOnlyList<ExecutionPositionDetailResponse> positions)
    {
        ArgumentNullException.ThrowIfNull(positions);

        var keys = new string[positions.Count];
        var counts = new Dictionary<string, int>(positions.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = Describe(positions[i]);
            counts[keys[i]] = counts.GetValueOrDefault(keys[i]) + 1;
        }

        var used = new HashSet<string>(keys.Length, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < keys.Length; i++)
        {
            var key = counts[keys[i]] == 1 ? keys[i] : $"{keys[i]}{Separator}{positions[i].PositionKey}";
            var candidate = key;
            for (var repeat = 2; !used.Add(candidate); repeat++)
            {
                candidate = string.Create(CultureInfo.InvariantCulture, $"{key}{Separator}{repeat}");
            }

            keys[i] = candidate;
        }

        return keys;
    }

    private static string Describe(ExecutionPositionDetailResponse position) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{AccountOf(position.PositionKey)}{Separator}{position.AssetClass}{Separator}{position.Symbol}{Separator}{position.TradeId}{Separator}{position.Expiration:yyyy-MM-dd}{Separator}{position.Strike:G29}{Separator}{position.Right}{Separator}{Math.Sign(position.Quantity)}");

    // A brokerage key is "<fund account id>/<observation token>". A paper key is the symbol, which
    // may hold a slash of its own.
    private static string AccountOf(string? positionKey)
    {
        var slash = positionKey?.IndexOf('/') ?? -1;
        return slash > 0 && Guid.TryParseExact(positionKey.AsSpan(0, slash), "N", out _)
            ? positionKey![..slash]
            : string.Empty;
    }
}
