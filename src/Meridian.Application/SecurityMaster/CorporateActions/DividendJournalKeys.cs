namespace Meridian.Application.SecurityMaster.CorporateActions;

/// <summary>
/// The idempotency keys automated dividend journals retain: a prefix, the corporate action id and the
/// financial account. The key is the only place such a journal records which action it came from.
/// </summary>
public static class DividendJournalKeys
{
    public const string Accrual = "corp-act-dividend|";
    public const string WithholdingAccrual = Meridian.Ledger.AutomatedJournalEvent.DividendWithholdingAccrualKeyPrefix;
    public const string Paid = "corp-act-dividend-paid|";
    public const string WithholdingSettled = "corp-act-dividend-wht-settled|";

    private static readonly string[] Prefixes = [Accrual, WithholdingAccrual, Paid, WithholdingSettled];

    /// <summary>Reads the corporate action id from a retained key; false for any other key.</summary>
    public static bool TryReadCorporateActionId(string? idempotencyKey, out Guid corporateActionId)
    {
        corporateActionId = Guid.Empty;
        var key = idempotencyKey?.Trim();
        var prefix = key is null
            ? null
            : Prefixes.FirstOrDefault(candidate => key.StartsWith(candidate, StringComparison.OrdinalIgnoreCase));
        return prefix is not null
            && Guid.TryParseExact(key![prefix.Length..].Split('|', 2)[0], "N", out corporateActionId);
    }
}
