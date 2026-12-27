using System.Globalization;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Reconciliation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Narrow, explainable classifications for verified statement rows. A feed can corroborate
/// a movement but cannot supply a category. Never use a counterparty, substring or sign alone.
/// </summary>
internal static class BankMovementClassifier
{
    internal static BankMovementClassification Classify(CanonicalStatementRow row, BankStatementMovement movement, string status)
    {
        var amount = movement.Amount;
        var activity = Normalize(row.ActivityType);
        var description = Normalize(movement.Description);
        var code = Category(activity, amount);
        var label = Category(description, amount);

        BankMovementClassification Decision(string category, string rule, string reason, bool review = true) =>
            new(movement.LineId, movement.Date, movement.ValueDate, amount.ToString(CultureInfo.InvariantCulture),
                category, $"bank-class-{rule}-v1", reason, review);

        if (amount == 0)
            return Decision("Unclassified", "zero", "A zero amount cannot identify a cash movement.");
        if (activity.Length == 0 || activity != Normalize(movement.TransactionType))
            return Decision("Unclassified", "source", "The published transaction type is unavailable or disagrees with the mapped row.");
        if (!string.IsNullOrWhiteSpace(row.RelatedTransactionId) || Reversal(activity) || Reversal(description))
            return Decision("Reversal", "reversal", "Check the original entry before recording a reversal or refund.");
        if (code is not null && label is not null && code != label)
            return Decision("Unclassified", "conflict", "The statement type and description indicate different categories.");

        var category = code ?? label;
        if (category is null)
            return Decision("Unclassified", "unknown", "No supported statement code or exact description identifies this movement.");
        if (category is "Bank fee" or "Interest expense" or "Payment" && amount > 0 ||
            category is "Interest income" or "Dividend" or "Deposit" && amount < 0 ||
            activity is "CREDIT" or "CRDT" && amount < 0 || activity is "DEBIT" or "DBIT" && amount > 0)
            return Decision("Unclassified", "direction", "The signed amount disagrees with the statement category.");
        if (category == "Transfer")
            return Decision(category, "transfer", "Identify the other cash account and check both sides of the transfer.");
        if (category == "Dividend" || row.SecurityId.HasValue || row.ObligationKey is not null ||
            row.ProjectedCashFlowId.HasValue || row.ReceiptAllocations is not null || !string.IsNullOrWhiteSpace(row.Symbol))
            return Decision(category, "instrument", "Check the investment or income obligation before recognizing cash.");
        if (code is null)
            return Decision(category, "description", "An exact statement description suggests this category. Confirm the source type.");
        var hasComponents = row.FeesCommission is not (null or 0) || row.MarketValue is not (null or 0) ||
            row.AccruedInterest is not (null or 0) || row.Quantity != 0 || row.Price != 0;
        if (category is "Deposit" or "Payment" && !hasComponents)
            return Decision(category, "settlement", "Identify the underlying receivable, payable or funding source.");
        if (status != "Confirmed")
            return Decision(category, "uncorroborated", "The statement code agrees with the amount. Independent bank confirmation is missing or disputed.");
        if (hasComponents)
            return Decision(category, "components", "Review the additional amounts or units before recording cash.");

        return Decision(category, category == "Bank fee" ? "fee" : "interest",
            "The statement type and cash direction agree. A booked bank movement corroborates the amount.", review: false);
    }

    private static string? Category(string value, decimal amount) => value switch
    {
        "FEE" or "SRVCHG" or "BANK FEE" or "SERVICE CHARGE" or "MAINTENANCE FEE" or "MONTHLY MAINTENANCE FEE" => "Bank fee",
        "INTEREST" or "INT" => amount > 0 ? "Interest income" : "Interest expense",
        "CREDIT INTEREST" or "INTEREST INCOME" or "INTEREST CREDIT" or "INTEREST EARNED" => "Interest income",
        "DEBIT INTEREST" or "INTEREST EXPENSE" or "INTEREST DEBIT" or "OVERDRAFT INTEREST" => "Interest expense",
        "TRANSFER" or "XFER" or "WIRE TRANSFER" or "INTERNAL TRANSFER" => "Transfer",
        "DIVIDEND" or "DIV" => "Dividend",
        "DEP" or "DEPOSIT" or "DIRECTDEP" or "DIRECT DEPOSIT" => "Deposit",
        "PAYMENT" or "DIRECTDEBIT" or "DIRECT DEBIT" or "CHECK" => "Payment",
        _ => null
    };

    private static bool Reversal(string value)
    {
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i < value.Length && char.IsLetterOrDigit(value[i]))
                continue;
            if (value.AsSpan(start, i - start) is "REVERSE" or "REVERSED" or "REVERSAL" or "REFUND" or "RETURNED" or "CHARGEBACK")
                return true;
            start = i + 1;
        }
        return false;
    }

    private static string Normalize(string? value) =>
        string.Join(' ', (value ?? "").Replace('_', ' ').Replace('-', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
}
