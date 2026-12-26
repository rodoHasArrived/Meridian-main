using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Shared identity for imported activity and downstream economic recognition. A fallback
/// id made by a provider adapter is only a row locator. It cannot prove a repeat.
/// </summary>
public static class FinancialEventIdentity
{
    public static string? ProviderKey(string tenantId, string companyId, Guid accountId,
        string institution, StatementCanonicalRecord record)
    {
        var id = record.ExternalTransactionId?.Trim();
        if (!StatementTransactionLineage.IsActivity(record.Kind) || string.IsNullOrWhiteSpace(id) ||
            id.StartsWith("alpaca:", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("ib-flex:", StringComparison.OrdinalIgnoreCase))
            return null;
        return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema = "financial-provider-id-v1",
            tenantId = tenantId.Trim().ToLowerInvariant(),
            companyId = companyId.Trim().ToLowerInvariant(),
            accountId,
            Institution = institution.Trim().ToUpperInvariant(),
            Account = record.Account.Trim().ToUpperInvariant(),
            Id = id
        }));
    }

    public static string Revision(StatementCanonicalRecord record)
    {
        // The existing lineage comparison owns the economic fields. Equal decimals
        // (e.g. 12.5 vs 12.50) have different JSON encodings unless normalized here.
        var view = StatementTransactionLineage.EconomicView.From(record);
        static string Amount(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);
        return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema = "financial-economics-v1",
            view.Kind,
            view.Symbol,
            Quantity = Amount(view.Quantity),
            Price = Amount(view.Price),
            Cash = Amount(view.CashAmount),
            Fees = view.FeesCommission.HasValue ? Amount(view.FeesCommission.Value) : null,
            view.ActivityType,
            view.TradeDate,
            view.SettlementDate,
            view.Currency,
            view.ActivityCategory,
            view.ActivitySubtype,
            view.RelatedTransactionId,
            view.OrderId,
            view.SecurityId
        }));
    }
}
