using Meridian.Execution.Sdk;

namespace Meridian.FinancialOperations.Reconciliation.CashTransfers;

/// <summary>
/// Says whether a broker's cash transaction type is a movement of cash into or out of the account
/// from elsewhere, as opposed to income, a fee or a trade.
/// <para>
/// Live brokerage sync retains the broker's own type text. A type is recognised only when it is
/// one of the canonical transfer subtypes by name, or a provider activity code documented to mean
/// one. Anything else is not a transfer: an unrecognised type is never guessed at from its sign.
/// </para>
/// </summary>
public static class BrokerCashTransferTypes
{
    // Alpaca account activity codes: cash deposit, cash withdrawal, cash transfer, ACATS cash,
    // and journal entries of cash.
    private static readonly Dictionary<string, BrokerageActivitySubtype> ProviderCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CSD"] = BrokerageActivitySubtype.CashDeposit,
        ["CSW"] = BrokerageActivitySubtype.CashWithdrawal,
        ["TRANS"] = BrokerageActivitySubtype.CashTransfer,
        ["ACATC"] = BrokerageActivitySubtype.AcatsCash,
        ["JNL"] = BrokerageActivitySubtype.CashJournal,
        ["JNLC"] = BrokerageActivitySubtype.CashJournal
    };

    public static bool IsCashTransfer(BrokerageActivitySubtype subtype)
        => subtype is BrokerageActivitySubtype.CashDeposit
            or BrokerageActivitySubtype.CashWithdrawal
            or BrokerageActivitySubtype.CashTransfer
            or BrokerageActivitySubtype.AcatsCash
            or BrokerageActivitySubtype.CashJournal;

    /// <param name="typeLabel">The canonical subtype name when the type is a cash transfer.</param>
    public static bool TryClassify(string? transactionType, out string? typeLabel)
    {
        typeLabel = null;
        if (string.IsNullOrWhiteSpace(transactionType))
            return false;

        var text = transactionType.Trim();
        if (!ProviderCodes.TryGetValue(text, out var subtype) &&
            !(Enum.TryParse(text, ignoreCase: true, out subtype) && Enum.IsDefined(subtype) && !int.TryParse(text, out _)))
        {
            return false;
        }

        if (!IsCashTransfer(subtype))
            return false;

        typeLabel = subtype.ToString();
        return true;
    }
}
