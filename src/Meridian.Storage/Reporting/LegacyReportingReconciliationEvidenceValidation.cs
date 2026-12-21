using System.Collections.Immutable;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Reporting;

namespace Meridian.Storage.Reporting;

/// <summary>
/// The single owner of integrity verification for the v1 (legacy) retained reconciliation receipt.
/// </summary>
/// <remarks>
/// The PostgreSQL store and the file-backed store both read legacy receipts only to prove that
/// recovery is required. They must agree on whether a retained receipt is intact, so the canonical
/// v1 hash and its field rules live here instead of in each store. The hash input (property names,
/// order, date and timestamp formats, ordinal evidence ordering) reproduces bytes that were written
/// by the v1 format and must not change.
/// </remarks>
public static class LegacyReportingReconciliationEvidenceValidation
{
    /// <summary>
    /// Throws <see cref="ArgumentException"/> unless <paramref name="receipt"/> is a complete v1
    /// receipt whose reconciliation checkpoint identity and hash reproduce from its own fields.
    /// </summary>
    public static void Validate(LegacyReportingReconciliationEvidenceReceipt receipt)
    {
        RequireLegacyText(receipt.TenantId, nameof(receipt.TenantId));
        RequireLegacyText(receipt.OrganizationId, nameof(receipt.OrganizationId));
        RequireLegacyText(receipt.CompanyId, nameof(receipt.CompanyId));
        RequireLegacyText(receipt.FundId, nameof(receipt.FundId));
        RequireLegacyText(receipt.LedgerBookId, nameof(receipt.LedgerBookId));
        RequireLegacyText(receipt.AccountingPeriodId, nameof(receipt.AccountingPeriodId));
        RequireLegacyText(receipt.AccountingBasis, nameof(receipt.AccountingBasis));
        RequireLegacyText(receipt.SourceCheckpointId, nameof(receipt.SourceCheckpointId));
        RequireLegacyText(receipt.ReconciliationCheckpointId, nameof(receipt.ReconciliationCheckpointId));
        RequireLegacyText(receipt.CompletionCheckpointId, nameof(receipt.CompletionCheckpointId));
        RequireLegacyHash(receipt.SourceCheckpointHash, nameof(receipt.SourceCheckpointHash));
        RequireLegacyHash(receipt.ReconciliationCheckpointHash, nameof(receipt.ReconciliationCheckpointHash));
        RequireLegacyHash(receipt.CompletionCheckpointHash, nameof(receipt.CompletionCheckpointHash));
        if (receipt.EvidenceIds.IsDefaultOrEmpty)
        {
            throw new ArgumentException(
                "A legacy retained reconciliation receipt requires a UTC timestamp, distinct source/reconciliation identities, and unique exact evidence.",
                nameof(receipt));
        }

        var evidenceWithoutReceipt = receipt.EvidenceIds
            .Where(item => !string.Equals(
                item,
                $"reconciliation-checkpoint:{receipt.ReconciliationCheckpointId}:{receipt.ReconciliationCheckpointHash}",
                StringComparison.Ordinal))
            .OrderBy(static item => item, StringComparer.Ordinal)
            .ToImmutableArray();
        var expectedHash = ComputeLegacyReceiptHash(
            receipt.TenantId,
            receipt.OrganizationId,
            receipt.CompanyId,
            receipt.FundId,
            receipt.LedgerBookId,
            receipt.AccountingPeriodId,
            receipt.AccountingBasis,
            receipt.AsOfDate,
            receipt.SourceCheckpointId,
            receipt.SourceCheckpointHash,
            receipt.CompletionCheckpointId!,
            receipt.CompletionCheckpointHash!,
            receipt.ReconciledAtUtc,
            receipt.HasOpenBreaks,
            evidenceWithoutReceipt);
        if (receipt.AsOfDate == default
            || receipt.ReconciledAtUtc == default
            || receipt.ReconciledAtUtc.Offset != TimeSpan.Zero
            || receipt.EvidenceIds.Any(string.IsNullOrWhiteSpace)
            || receipt.EvidenceIds.Distinct(StringComparer.Ordinal).Count() != receipt.EvidenceIds.Length
            || string.Equals(receipt.SourceCheckpointId, receipt.ReconciliationCheckpointId, StringComparison.Ordinal)
            || !string.Equals(
                receipt.ReconciliationCheckpointId,
                $"report-reconciliation-{expectedHash[..32]}",
                StringComparison.Ordinal)
            || !string.Equals(receipt.ReconciliationCheckpointHash, expectedHash, StringComparison.Ordinal)
            || !receipt.EvidenceIds.Contains(
                $"reconciliation-completion:{receipt.CompletionCheckpointId}:{receipt.CompletionCheckpointHash}",
                StringComparer.Ordinal)
            || !receipt.EvidenceIds.Contains(
                $"reconciliation-checkpoint:{receipt.ReconciliationCheckpointId}:{receipt.ReconciliationCheckpointHash}",
                StringComparer.Ordinal))
        {
            throw new ArgumentException(
                "A legacy retained reconciliation receipt requires a UTC timestamp, distinct source/reconciliation identities, and unique exact evidence.",
                nameof(receipt));
        }
    }

    private static string ComputeLegacyReceiptHash(
        string tenantId,
        string organizationId,
        string? companyId,
        string fundId,
        string ledgerBookId,
        string accountingPeriodId,
        string accountingBasis,
        DateOnly asOfDate,
        string sourceCheckpointId,
        string sourceCheckpointHash,
        string completionCheckpointId,
        string completionCheckpointHash,
        DateTimeOffset reconciledAtUtc,
        bool hasOpenBreaks,
        ImmutableArray<string> evidenceIds)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("tenantId", tenantId);
            writer.WriteString("organizationId", organizationId);
            writer.WriteString("companyId", companyId);
            writer.WriteString("fundId", fundId);
            writer.WriteString("ledgerBookId", ledgerBookId);
            writer.WriteString("accountingPeriodId", accountingPeriodId);
            writer.WriteString("accountingBasis", accountingBasis);
            writer.WriteString("asOfDate", asOfDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteString("sourceCheckpointId", sourceCheckpointId);
            writer.WriteString("sourceCheckpointHash", sourceCheckpointHash);
            writer.WriteString("completionCheckpointId", completionCheckpointId);
            writer.WriteString("completionCheckpointHash", completionCheckpointHash);
            writer.WriteString("reconciledAtUtc", reconciledAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteBoolean("hasOpenBreaks", hasOpenBreaks);
            writer.WriteStartArray("evidenceIds");
            foreach (var evidence in evidenceIds.OrderBy(static item => item, StringComparer.Ordinal))
            {
                writer.WriteStringValue(evidence);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Sha256Digest.Compute(stream.ToArray());
    }

    private static void RequireLegacyText(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || !string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("Legacy retained reconciliation identifiers must be present and trimmed.", parameterName);
        }
    }

    private static void RequireLegacyHash(string? value, string parameterName)
    {
        if (!ReportingReconciliationEvidenceValidation.IsLowercaseSha256(value))
        {
            throw new ArgumentException("Legacy retained reconciliation hashes must be lowercase SHA-256 values.", parameterName);
        }
    }
}
