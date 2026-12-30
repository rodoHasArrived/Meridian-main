using Meridian.Contracts.Integrity;

namespace Meridian.Ledger;

/// <summary>What the journals of a purchase or sale posted from an accepted statement record about themselves.</summary>
public static class LedgerStatementTradeMetadata
{
    public const string ActivityType = "statement-trade";
    public const string RuleId = "statement-trade";
    public const string RuleVersion = "1";

    public static Guid Identity(Guid book, Guid account, string economicId, string part)
        => new(Sha256Digest.ComputeBytesUtf8($"statement-trade/{book:D}/{account:D}/{economicId}/{part}").AsSpan(0, 16));

    public static string Part(int index, string name) => index == 0 ? name : $"{name}/{index}";

    /// <summary>Identity of the accepted statement activity. A purchase kept as several lots repeats it on each journal.</summary>
    public const string EventTag = "statementTrade.event";

    /// <summary>The exact revision of the activity that was posted.</summary>
    public const string RevisionTag = "statementTrade.revision";

    // Side and price use the names that order fills use, so statement matching reads both alike.
    public const string SideTag = "tradeFill.side";
    public const string PriceTag = "tradeFill.price";
    public const string FeesTag = "statementTrade.fees";

    /// <summary>Quantity of this journal's lot on a purchase, or of the whole sale.</summary>
    public const string QuantityTag = "quantity";

    public const string AttestationTag = "statementTrade.attestation";
    public const string Buy = "Buy";
    public const string Sell = "Sell";
    public const string SelfAttested = "SelfAttested";
    public const string SeparateUsers = "SeparateUsers";

    /// <summary>True when one person imported the statement and posted the trade; it was not independently reviewed.</summary>
    public static bool IsSelfAttested(JournalEntryMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.Tags?.GetValueOrDefault(AttestationTag) == SelfAttested;
    }
}
