using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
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
        // Preserve the exact legacy hash when an export does not carry a broker gain.
        if (record.ReportedRealizedGain is { } gain)
            return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Schema = "financial-gain-v1",
                Revision = Revision(record with { ReportedRealizedGain = null }),
                Gain = gain.ToString("G29", CultureInfo.InvariantCulture)
            }));
        var economics = EconomicKey(record);
        if (!StatementTransactionLineage.IsActivity(record.Kind) ||
            record.BankSource is null && record.ProviderActivityCode is null && record.Description is null && record.ReceiptAllocations is null
            && record.ObligationKey is null && record.ProjectedCashFlowId is null && record.JournalPreview is null)
            return economics;
        return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema = "financial-revision-v2",
            economics,
            record.ProviderActivityCode,
            record.Description,
            record.ReceiptAllocations,
            record.ObligationKey,
            record.ProjectedCashFlowId,
            Preview = PreviewFingerprint(record.JournalPreview),
            Bank = BankFingerprint(record)
        }));
    }

    // Row position and file-specific digests can change on redelivery. The bank's actual
    // observations and the full posting proposal must still agree, including sub-cent amounts.
    internal static string? BankFingerprint(StatementCanonicalRecord record)
        => record.BankSource is { } bank ? Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            bank.Reference,
            bank.Counterparty,
            Balance = bank.RunningBalance?.ToString("G29", CultureInfo.InvariantCulture),
            bank.StatementDate
        })) : null;

    internal static string? PreviewFingerprint(ActivityJournalPreview? preview)
    {
        if (preview is null)
            return null;

        static decimal Canonical(decimal value) => decimal.Parse(value.ToString("G29", CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture);
        static ActivityComponent Component(ActivityComponent item) =>
            item.Amount.HasValue ? item with { Amount = Canonical(item.Amount.Value) } : item;

        return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(preview with
        {
            Cash = Component(preview.Cash),
            Components = preview.Components.Select(Component).ToArray(),
            RemainingCashDifference = preview.RemainingCashDifference is { } difference ? Canonical(difference) : null,
            JournalLines = preview.JournalLines.Select(line => line with
            {
                Amount = Canonical(line.Amount),
                Dimensions = line.Dimensions is { } dimensions ? dimensions with
                {
                    ExternalGlDimensions = dimensions.ExternalGlDimensions.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary()
                } : null
            }).ToArray()
        }));
    }

    // Existing reservations and reviews refer to v1 revisions. Preserve that identifier
    // only when both the full new revision and the original v1 evidence reproduce.
    public static bool ReproducesLegacy(AcceptedFinancialTransaction prior, AcceptedFinancialTransaction current) =>
        prior.EconomicId == current.EconomicId && prior.RevisionId == EconomicKey(prior.Record) &&
        current.RevisionId == Revision(current.Record) && current.RevisionId == Revision(prior.Record);

    // Keep the v1 key for weak row identities and for detecting possible duplicates.
    // A different memo or allocation must never make a similar charge invisible.
    internal static string EconomicKey(StatementCanonicalRecord record)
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
