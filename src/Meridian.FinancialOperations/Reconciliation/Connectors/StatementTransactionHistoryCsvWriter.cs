using System.Globalization;
using System.Text;
using Meridian.Storage.Export;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>
/// Writes <see cref="StatementTransactionHistory"/> as the portable
/// <c>meridian.statement-transaction-history/v1</c> CSV: one row per retained revision of each
/// source transaction, so superseded values travel with the current ones.
/// </summary>
/// <remarks>
/// Leading <c>#</c> lines carry the schema, scope and the fields this format does not carry.
/// Decimals keep the scale they were retained with, a missing fee is an empty cell rather than 0,
/// and text that a spreadsheet would read as a formula is prefixed with an apostrophe.
/// </remarks>
public static class StatementTransactionHistoryCsvWriter
{
    public static readonly IReadOnlyList<string> Columns =
    [
        "account", "externalTransactionId", "historyStatus", "revision", "isCurrent", "deliveries",
        "firstEvidencePath", "firstRetainedAtUtc", "lastEvidencePath", "lastRetainedAtUtc",
        "kind", "symbol", "quantity", "price", "cashAmount", "feesCommission", "currency",
        "activityType", "tradeDate", "settlementDate", "activityCategory", "activitySubtype",
        "relatedTransactionId", "orderId", "securityId", "description"
    ];

    /// <summary>Retained fields this format does not carry; listed in the file header.</summary>
    public static readonly IReadOnlyList<string> OmittedFields =
    [
        "providerActivityCode", "receiptAllocations", "obligationKey", "projectedCashFlowId"
    ];

    public static string Write(StatementTransactionHistory history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var builder = new StringBuilder();
        builder.Append("# schema=").Append(StatementTransactionHistory.SchemaId).Append('\n');
        builder.Append("# fundAccountId=").Append(Cell(history.FundAccountId))
            .Append(" externalAccountId=").Append(Cell(history.ExternalAccountId)).Append('\n');
        builder.Append("# deliveries=").Append(history.Deliveries.ToString(CultureInfo.InvariantCulture))
            .Append(" transactions=").Append(history.Transactions.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" unidentifiedRowsNotExported=").Append(history.UnidentifiedRows.ToString(CultureInfo.InvariantCulture))
            .Append('\n');
        builder.Append("# omitted=").Append(string.Join(';', OmittedFields))
            .Append(";positionAndBalanceSnapshots;rowsWithoutSourceTransactionId\n");
        builder.Append(string.Join(',', Columns)).Append('\n');

        foreach (var entry in history.Transactions)
        {
            foreach (var revision in entry.Revisions)
            {
                var record = revision.Record;
                string?[] values =
                [
                    entry.Account,
                    entry.ExternalTransactionId,
                    entry.Status.ToString(),
                    revision.Revision.ToString(CultureInfo.InvariantCulture),
                    revision.IsCurrent ? "true" : "false",
                    revision.Deliveries.ToString(CultureInfo.InvariantCulture),
                    revision.FirstEvidencePath,
                    revision.FirstRetainedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    revision.LastEvidencePath,
                    revision.LastRetainedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    record.Kind.ToString(),
                    record.Symbol,
                    StatementTransactionLineage.Format(record.Quantity),
                    StatementTransactionLineage.Format(record.Price),
                    StatementTransactionLineage.Format(record.CashAmount),
                    record.FeesCommission is { } fees ? StatementTransactionLineage.Format(fees) : null,
                    record.Currency,
                    record.ActivityType,
                    record.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    record.SettlementDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    record.ActivityCategory,
                    record.ActivitySubtype,
                    record.RelatedTransactionId,
                    record.OrderId,
                    record.SecurityId?.ToString("D"),
                    record.Description
                ];
                builder.Append(string.Join(',', values.Select(Cell))).Append('\n');
            }
        }

        return builder.ToString();
    }

    private static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        var guarded = SpreadsheetFormulaGuard.Neutralize(value);
        return guarded.IndexOfAny([',', '"', '\n', '\r']) >= 0
            ? "\"" + guarded.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : guarded;
    }
}
