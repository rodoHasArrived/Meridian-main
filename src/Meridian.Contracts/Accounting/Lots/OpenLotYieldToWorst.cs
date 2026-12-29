using System.Text.Json;
using Meridian.Contracts.SecurityMaster;

using Meridian.Contracts.FixedIncome;

namespace Meridian.Contracts.Accounting.Lots;

/// <summary>Nominal annual yield, compounded at the contractual coupon frequency.</summary>
public sealed record OpenLotRedemptionYieldDto(string Kind, DateOnly Date, decimal PricePercentOfPar, decimal AnnualYield);

/// <summary>Holder-controlled puts are valued but cannot force an adverse issuer redemption.</summary>
public sealed record OpenLotYieldToWorstDto(OpenLotRedemptionYieldDto Selected,
    IReadOnlyList<OpenLotRedemptionYieldDto> Alternatives);

/// <summary>
/// Deterministic acquisition-price yield comparison for fixed European and Bermudan whole redemptions
/// on the regular coupon grid. A Bermudan window contributes every regular-grid exercise date as its own
/// retained alternative. Make-whole prices, notice windows and partial exercise require additional inputs.
/// </summary>
public static class OpenLotYieldToWorst
{
    public static OpenLotYieldToWorstDto Select(OpenLotDto lot, SecurityProjectionRecord security)
        => Select(lot, security, legacyPercent: false);

    internal static OpenLotYieldToWorstDto Select(OpenLotDto lot, SecurityProjectionRecord security, bool legacyPercent)
    {
        try
        { return SelectCore(lot, security, legacyPercent); }
        catch (ArithmeticException exception)
        { throw new ArgumentException("Redemption yields exceed supported decimal calculation bounds.", nameof(lot), exception); }
    }

    internal static decimal CouponPercent(SecurityDetailDto detail, decimal coupon)
    {
        var declared = SecurityVersionedTerms.ReadDeclaredScheduleConventions(detail.AssetClass, detail.AssetSpecificTerms);
        if (declared.Status == SecurityDeclaredConventionsStatus.Unreadable)
            throw new ArgumentException("The coupon unit is not readable by this host.");
        var block = declared.Block;
        var unit = RateUnitNormalizer.ParseCouponRateUnit(block.CouponRateUnit);
        if (declared.Status == SecurityDeclaredConventionsStatus.Declared)
        {
            // A unit does not authorize a stub, payment lag or other change to the regular grid.
            if (unit is null || block.AccrualAdjusted == true || block.CouponCashBasis is not (null or "Level")
                || !(block with { CouponRateUnit = null, AccrualAdjusted = null, CouponCashBasis = null }).IsEmpty)
                throw new ArgumentException("Redemption yields support only regular level coupons with an explicit unit.");
        }
        var field = SecurityRateFieldUnits.CouponFieldKey(detail.AssetClass);
        var rate = RateUnitNormalizer.Normalize(detail.AssetClass, field, coupon, unit);
        if (!rate.TryGetFraction(out var fraction))
            throw new ArgumentException(RateUnitNormalizer.DescribeRefusal(rate, detail.AssetClass, field));
        return fraction * 100m;
    }

    private static OpenLotYieldToWorstDto SelectCore(OpenLotDto lot, SecurityProjectionRecord security, bool legacyPercent)
    {
        OpenLotValidation.Validate(lot);
        if (lot.SecurityId != security.SecurityId || lot.Acquisition.FaceValueTerms is not { } terms)
            throw new ArgumentException("Redemption yields require matching Security Master identity and retained face terms.");
        var detail = security.ToDetail();
        if (!legacyPercent && SecurityBondCalculationSupport.UnsupportedStructure(detail) is { } unsupported)
            throw new ArgumentException(unsupported.Reason);
        OpenLotAmortization.ValidateBulletReference(detail, automaticRedemption: true, remainingFace: true, unitAwareRedemption: !legacyPercent);
        var reference = StructuredCashFlowTermsResolver.Resolve(detail);
        if (reference.MaturityDate is not { } maturity || reference.CouponRate is not { } coupon || coupon < 0m)
            throw new ArgumentException("Redemption yields require explicit maturity and fixed coupon terms.");
        if (!legacyPercent)
            coupon = CouponPercent(detail, coupon);
        var frequency = OpenLotAmortization.Frequency(reference.PaymentFrequency, "Redemption yields require an explicit regular coupon frequency.");
        var candidates = new List<OpenLotRedemptionYieldDto> { Price("Maturity", maturity, 100m) };
        foreach (var kind in new[] { "Call", "Put" })
        {
            var name = kind == "Call" ? SecurityVersionedTerms.CallScheduleKey : SecurityVersionedTerms.PutScheduleKey;
            JsonElement? owned = null;
            foreach (var source in StructuredCashFlowTermsResolver.EnumerateTermSources(detail))
            {
                if (source.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Redemption yields require complete object-shaped reference terms.");
                foreach (var property in source.EnumerateObject())
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind != JsonValueKind.Null)
                    {
                        if (owned is not null)
                            throw new ArgumentException("Redemption schedules require one unambiguous owning term source.");
                        owned = property.Value;
                    }
            }
            if (owned is not { } schedule)
                continue;
            if (schedule.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("Redemption schedules must be arrays; malformed authority cannot be omitted.");
            // Rows are processed in chronological order so a window's implied end is the next start, whatever
            // the authored order; duplicate starts and overlapping windows are ambiguous authority.
            var parsed = new List<(JsonElement Row, DateOnly Date)>();
            foreach (var row in schedule.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Redemption schedule entries must be complete objects.");
                var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (row.EnumerateObject().Any(property => !members.Add(property.Name)))
                    throw new ArgumentException("Redemption schedule entries cannot contain ambiguous duplicate members.");
                if (!DateOnly.TryParseExact(SecurityTermReader.ReadString(row, kind.ToLowerInvariant() + "Date"), "yyyy-MM-dd",
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var start))
                    throw new ArgumentException("Automatic yield comparison requires explicit fixed-price European or Bermudan whole redemption dates within the lot's life.");
                parsed.Add((row, start));
            }
            var rows = parsed.OrderBy(item => item.Date).ToArray();
            if (rows.Select(item => item.Date).Distinct().Count() != rows.Length)
                throw new ArgumentException("Redemption schedule rows must have distinct start dates.");
            for (var index = 0; index < rows.Length; index++)
            {
                var (row, date) = rows[index];
                var prefix = kind.ToLowerInvariant();
                var dateText = SecurityTermReader.ReadString(row, prefix + "Date");
                var style = SecurityTermReader.ReadString(row, "exerciseStyle");
                var bermudan = style == "Bermudan";
                var endText = SecurityTermReader.ReadString(row, prefix + "EndDate");
                if ((!bermudan && date <= lot.AcquiredDate) || date > maturity
                    || style is not ("European" or "Bermudan")
                    || SecurityTermReader.ReadString(row, "priceBasis") != "PercentOfPar"
                    || SecurityTermReader.ReadDecimal(row, prefix + "Price") is not { } price || price <= 0m
                    || (!bermudan && endText is { } end && end != dateText)
                    || (kind == "Call" && (SecurityTermReader.ReadString(row, "priceType") != "Fixed"
                        || SecurityTermReader.ReadString(row, "partialRedemption") is not (null or "WholeOnly"))))
                    throw new ArgumentException("Automatic yield comparison requires explicit fixed-price European or Bermudan whole redemption dates within the lot's life.");
                // Make-whole spreads and notice windows are not interpreted as fixed point redemptions,
                // even when a stray fixed price is also present. A cadence is meaningful only for a
                // Bermudan window and must itself be a supported regular frequency.
                foreach (var member in new[] { "makeWholeSpreadBps", "minimumNoticeDays", "maximumNoticeDays" })
                    if (SecurityTermReader.TryGetProperty(row, member, out var value) && value.ValueKind != JsonValueKind.Null)
                        throw new ArgumentException("Redemption notice and make-whole calculations require a separate supported schedule treatment.");
                string? cadenceText = null;
                if (SecurityTermReader.TryGetProperty(row, "exerciseFrequency", out var cadence) && cadence.ValueKind != JsonValueKind.Null)
                {
                    if (!bermudan)
                        throw new ArgumentException("An exercise cadence applies to Bermudan windows only.");
                    if (cadence.ValueKind != JsonValueKind.String || !SecurityTermConventions.TryParsePaymentFrequency(cadence.GetString(), out _))
                        throw new ArgumentException("A Bermudan exercise cadence must be a supported regular frequency.");
                    cadenceText = cadence.GetString();
                }
                if (!bermudan)
                {
                    candidates.Add(Price(kind, date, price));
                    continue;
                }
                // A Bermudan window runs to its declared end, else to the day before the next row, else to
                // maturity; every regular-grid exercise date in the window is a retained alternative at the
                // same fixed price, so the selection names the actual worst date rather than the window. A
                // window that began before acquisition keeps the exercise dates still ahead of the lot.
                DateOnly windowEnd;
                if (endText is not null)
                {
                    if (!DateOnly.TryParseExact(endText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out windowEnd) || windowEnd < date)
                        throw new ArgumentException("A Bermudan redemption window needs an end date on or after its start date.");
                }
                else if (index + 1 < rows.Length)
                    windowEnd = rows[index + 1].Date.AddDays(-1);
                else
                    windowEnd = maturity;
                if (windowEnd > maturity)
                    throw new ArgumentException("A Bermudan redemption window cannot extend past maturity.");
                if (index + 1 < rows.Length && windowEnd >= rows[index + 1].Date)
                    throw new ArgumentException("Redemption schedule windows cannot overlap the next row; conflicting prices are ambiguous authority.");
                if (windowEnd <= lot.AcquiredDate)
                    throw new ArgumentException("Automatic yield comparison requires explicit fixed-price European or Bermudan whole redemption dates within the lot's life.");
                if (!BondExerciseEconomics.TryExerciseDates(row, date, windowEnd, style, reference.PaymentFrequency, out var dates, out var refusal, cadenceText))
                    throw new ArgumentException(refusal);
                foreach (var exercise in dates.Where(exercise => exercise > lot.AcquiredDate && exercise <= maturity))
                    candidates.Add(Price(kind, exercise, price));
            }
        }
        var ordered = candidates.OrderBy(candidate => candidate.Date).ThenBy(candidate => candidate.Kind, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.PricePercentOfPar).ToArray();
        if (ordered.Distinct().Count() != ordered.Length)
            throw new ArgumentException("Duplicate redemption alternatives are ambiguous.");
        var selected = ordered.Where(candidate => candidate.Kind != "Put").OrderBy(candidate => candidate.AnnualYield)
            .ThenBy(candidate => candidate.Date).ThenBy(candidate => candidate.Kind, StringComparer.Ordinal).First();
        return new(selected, ordered);

        OpenLotRedemptionYieldDto Price(string kind, DateOnly date, decimal price)
        {
            // Re-denominate principal to the redemption amount; scale coupon inversely so the
            // actual cash coupon and acquisition price stay identical. Par basis is a quote unit,
            // whereas schedule prices are always percentages of par.
            var ratio = price / 100m;
            var face = new FaceValueLot(lot.LotId, lot.SecurityId, lot.AcquiredDate,
                lot.OriginalQuantity * ratio, lot.Acquisition.TransactionCostBasis * terms.ParBasis
                    / lot.OriginalQuantity / ratio, terms.BookedFactor, terms.ParBasis);
            return new(kind, date, price, face.RegularScheduleAnnualYield(date, coupon / ratio, frequency));
        }
    }
}
