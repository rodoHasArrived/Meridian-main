using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Text;

namespace Meridian.Ledger;

/// <summary>Stable identities for reading an originating execution and every one of its charges.</summary>
public static class SecurityTradeIdentity
{
    public const string ChargeTag = "tradeFill.expectedCharges";
    public const string FillSource = "execution.trade-fill";

    /// <summary>Keys that must not be booked again, even if a later file changes the security.</summary>
    public static IEnumerable<string> OrderReferences(JournalEntryMetadata metadata)
    {
        if (metadata.Tags?.GetValueOrDefault("brokerActivityId")?.Trim() is { Length: > 0 } activity)
            yield return activity;
        if (metadata.Tags?.GetValueOrDefault("externalTransactionId")?.Trim() is { Length: > 0 } external)
            yield return external;
        if (metadata.FillId is { } fill)
            yield return fill.ToString("D");
    }

    public static Guid ForFill(string postingScope, Guid fillId, string component)
        => new(Sha256Digest.ComputeBytesUtf8($"{postingScope}|{fillId:D}|{component}")[..16]);

    /// <summary>The broker lot book retains its existing component IDs, including the version and variant bits.</summary>
    public static Guid ForBroker(string postingScope, Guid fillId, string activityType, string purpose)
    {
        var bytes = Sha256Digest.ComputeBytesUtf8($"{postingScope}|{fillId:D}|{activityType}|{purpose}");
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes.AsSpan(0, 16));
    }

    // Record the expected set before committing the principal. A crash before the
    // final fee posts must not let the close treat an incomplete fill as settled.
    public static string ChargeFingerprint(IEnumerable<(Guid Journal, string Kind, decimal Amount)> charges) =>
        Sha256Digest.ComputeUtf8("fill-charges-v1|" + string.Join("|", charges.OrderBy(c => c.Journal)
            .Select(c => $"{c.Journal:D}:{c.Kind}:{c.Amount.ToString("G29", CultureInfo.InvariantCulture)}")));

    /// <summary>Version-one fingerprint shared with the broker fill writer. Existing receipts keep their original encoding.</summary>
    public static string AccountingEvidenceFingerprint(TradeFillAccountingEvidence evidence)
    {
        var canonical = new StringBuilder();
        void Add(string? value)
        {
            value ??= string.Empty;
            canonical.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('|');
        }
        static string FormatDecimal(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);

        void Leg(SecurityTradePosting? posting)
        {
            Add(posting is null ? "absent" : "present");
            if (posting is null)
                return;
            Add(((int)posting.Kind).ToString(CultureInfo.InvariantCulture));
            Add(FormatDecimal(posting.Quantity));
            Add(FormatDecimal(posting.GrossValue));
            Add(posting.CarryingValue is { } carrying ? FormatDecimal(carrying) : "absent");
            Add(FormatDecimal(posting.BorrowedAmount));
            Add(FormatDecimal(posting.LoanRepaid));
        }

        Add("accounting-evidence-v1");
        Leg(evidence.Closing);
        Leg(evidence.Opening);
        Add(FormatDecimal(evidence.Fees));
        Add(FormatDecimal(evidence.SlippageCost));
        Add(FormatDecimal(evidence.ShortCollateralHeld));
        Add(FormatDecimal(evidence.ShortCollateralReleased));
        Add(evidence.SettlesVariationMargin ? "variation-margin" : "notional");
        Add(FormatDecimal(evidence.VariationMarginPnl));
        Add(TextPrimitives.NormalizeOptional(evidence.FinancialAccountId)?.ToUpperInvariant());
        if (evidence.QuantityUnit.HasValue || evidence.LotMultiplier.HasValue)
        {
            Add("native-quantity-v1");
            Add(evidence.QuantityUnit?.ToString());
            Add(evidence.LotMultiplier is { } multiplier ? FormatDecimal(multiplier) : "absent");
        }
        return Convert.ToHexString(Sha256Digest.ComputeBytesUtf8(canonical.ToString()));
    }
}
