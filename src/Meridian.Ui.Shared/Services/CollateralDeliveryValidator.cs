using Meridian.Contracts.SecurityMaster;

namespace Meridian.Ui.Shared.Services;

internal static class CollateralDeliveryValidator
{
    /// <summary>
    /// Rejects a delivery whose rows cannot be retained safely. A non-consuming buffer keeps whatever
    /// it accepts, so one malformed row is not one bad response — it poisons every later read for that
    /// tenant until eviction.
    /// <para>
    /// Blank identity fields: <c>BuildSnapshots</c> groups by counterparty and hands the group key to
    /// <c>ResolvePolicy</c>, whose dictionary lookup throws on null, so a single null-counterparty row
    /// turns the tenant's exposure endpoint into a persistent 500.
    /// </para>
    /// <para>
    /// Future-dated observations: the buffer resolves restatements by newest-<c>AsOf</c>-wins, so a
    /// far-future timestamp makes that exposure permanently authoritative and freezes its coverage and
    /// breach state against every legitimate update that follows.
    /// </para>
    /// </summary>
    internal static bool TryValidate(IReadOnlyList<CollateralInputRow> rows, out string rejection)
    {
        var horizon = DateTimeOffset.UtcNow.Add(MaxCollateralClockSkew);
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row is null)
            {
                rejection = $"Row {index} is null.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(row.Counterparty) ||
                string.IsNullOrWhiteSpace(row.ProductType) ||
                string.IsNullOrWhiteSpace(row.CollateralType))
            {
                rejection = $"Row {index} is missing counterparty, product type, or collateral type.";
                return false;
            }

            // Length, not just presence. The row cap bounds how many rows are retained, not how many
            // bytes: a producer sending megabyte identity strings can leave 20,000 of them held per
            // tenant, and each one is then re-walked on every read to be trimmed, lowercased, hashed
            // into the exposure key, grouped and projected. Bounding the field is what makes the row
            // cap a memory bound rather than only a row count.
            if (ExceedsIdentityLength(row.Counterparty) ||
                ExceedsIdentityLength(row.ProductType) ||
                ExceedsIdentityLength(row.CollateralType) ||
                ExceedsIdentityLength(row.ChunkId))
            {
                rejection = $"Row {index} carries an identity field longer than {MaxCollateralIdentityLength} characters.";
                return false;
            }

            // Currency is optional, but a stated one becomes part of the exposure's identity and
            // its reported unit, so it has to be a currency code and not free text.
            if (row.Currency is not null && !IsCollateralCurrencyCode(row.Currency))
            {
                rejection = $"Row {index} carries a currency that is not a three-letter code.";
                return false;
            }

            if (row.AsOf == default)
            {
                rejection = $"Row {index} needs a dated collateral observation.";
                return false;
            }
            if (row.AsOf > horizon)
            {
                rejection = $"Row {index} is dated beyond the permitted {MaxCollateralClockSkew.TotalMinutes:F0}-minute clock skew.";
                return false;
            }

            if (Exceeds(row.PositionNotional) ||
                Exceeds(row.MarkToMarket) ||
                Exceeds(row.CollateralBalance) ||
                Exceeds(row.InitialMargin) ||
                Exceeds(row.VariationMargin))
            {
                rejection = $"Row {index} carries a financial value beyond the permitted magnitude of {MaxCollateralValueMagnitude:E0}.";
                return false;
            }
        }

        rejection = string.Empty;
        return true;

        static bool Exceeds(decimal value) => Math.Abs(value) > MaxCollateralValueMagnitude;
    }

    /// <summary>
    /// The longest an identity field on a collateral row may be. Counterparty names, product types,
    /// collateral types and producer chunk ids are all short by nature; the bound exists so the
    /// buffer's row cap bounds retained bytes as well as retained rows.
    /// </summary>
    private const int MaxCollateralIdentityLength = 256;

    private static bool IsCollateralCurrencyCode(string value)
    {
        // The raw value is bounded before it is trimmed: the buffer retains the row as delivered,
        // so padding around a valid code would otherwise be held and re-scanned on every read.
        if (value.Length > MaxCollateralCurrencyLength)
            return false;

        var trimmed = value.Trim();
        return trimmed.Length == 3 && trimmed.All(static character => char.IsAsciiLetter(character)) &&
            ProviderCurrencyCodes.TryNormalizeMajorUnit(trimmed, out _, out _);
    }

    /// <summary>A three-letter code with room for incidental padding, and no more.</summary>
    private const int MaxCollateralCurrencyLength = 8;

    private static bool ExceedsIdentityLength(string? value) => value is not null && value.Length > MaxCollateralIdentityLength;

    // Wide enough for ordinary producer clock drift, narrow enough that a misconfigured clock cannot
    // pin an exposure indefinitely.
    private static readonly TimeSpan MaxCollateralClockSkew = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The largest magnitude any single financial field on a collateral row may carry.
    /// <para>
    /// Chosen so <c>BuildSnapshots</c> cannot overflow rather than to express a business limit -- a
    /// sextillion is far above any real exposure, so a row past it is a producer defect, and the
    /// non-consuming buffer would keep it. Its widest aggregate is the coverage comparison
    /// <c>required * 999</c>, where <c>required</c> sums two magnitudes per row across the buffer's
    /// 20,000-row cap: 2 x 20,000 x 1e21 x 999 is about 4e28, inside <see cref="decimal.MaxValue"/>
    /// (about 7.9e28). Every other sum in that method is strictly smaller.
    /// </para>
    /// </summary>
    private const decimal MaxCollateralValueMagnitude = 1_000_000_000_000_000_000_000m;
}
