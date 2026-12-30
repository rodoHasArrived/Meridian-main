namespace Meridian.Ledger;

/// <summary>
/// What the journals of an account opening record about themselves. The opening date is the day after
/// the statement date, so activity on the opening date itself is new and may still post.
/// </summary>
public static class LedgerAccountOpeningMetadata
{
    public const string ActivityType = "portfolio-opening";
    public const string RuleId = "account-opening";
    public const string RuleVersion = "1";

    /// <summary>Last day whose activity the opening already includes (yyyy-MM-dd).</summary>
    public const string StatementDateTag = "opening.statementDate";

    public const string LotIdTag = "opening.lotId";
    public const string QuantityTag = "opening.quantity";
    public const string AcquiredDateTag = "opening.acquiredDate";
    public const string HoldingPeriodStartTag = "opening.holdingPeriodStart";
    public const string AttestationTag = "opening.attestation";
    public const string SelfAttested = "SelfAttested";
    public const string SeparateUsers = "SeparateUsers";

    public static string OpeningKey(Guid ledgerBookId, Guid financialAccountId)
        => $"portfolio-opening:{ledgerBookId:D}:{financialAccountId:D}";

    /// <summary>True when one person prepared and posted the opening; it was not independently reviewed.</summary>
    public static bool IsSelfAttested(JournalEntryMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.Tags?.GetValueOrDefault(AttestationTag) == SelfAttested;
    }
}
