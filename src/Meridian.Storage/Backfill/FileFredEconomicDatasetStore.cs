using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Backfill;

/// <summary>Tenant/company-scoped, content-addressed research evidence; no mutable request-to-latest alias.
/// Reuses the storage atomic writer and canonical digest primitive. Original pages and metadata travel
/// with each receipt, independently of the legacy OHLC store.</summary>
public sealed class FileFredEconomicDatasetStore(string dataRoot)
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetFullPath(dataRoot), "research", "fred-datasets");

    public async Task<RetainedFredEconomicDataset> RetainAsync(string tenantId, string companyId, string actor,
        FredEconomicDataset dataset, string? connectorRevision = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var receipt = new FredEconomicDatasetReceipt(1, tenantId, companyId, actor, connectorRevision,
            FredEconomicDataset.NormalizationPolicy, FredEconomicInformationAdmission.PolicyId, dataset);
        Validate(receipt, tenantId, companyId);
        var json = JsonSerializer.Serialize(receipt, FredEconomicReceiptJsonContext.Default.FredEconomicDatasetReceipt);
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
            throw new InvalidDataException("FRED receipt exceeds its retained evidence size bound.");
        var hash = Sha256Digest.ComputeUtf8(json);
        var path = ReceiptPath(tenantId, companyId, hash);
        // Existing addresses are never repaired or silently overwritten: an invalid file fails closed.
        if (File.Exists(path))
            return await ReadAsync(tenantId, companyId, hash, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("Existing FRED receipt disappeared.");
        ct.ThrowIfCancellationRequested();
        await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
        return await ReadAsync(tenantId, companyId, hash, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Published FRED receipt is unavailable.");
    }

    public async Task<RetainedFredEconomicDataset?> ReadAsync(string tenantId, string companyId,
        string receiptSha256, CancellationToken ct = default)
    {
        var path = ReceiptPath(tenantId, companyId, receiptSha256);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > MaxBytes)
            throw new InvalidDataException("Retained FRED receipt exceeds its size bound.");
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (bytes.Length > MaxBytes || !Sha256Digest.FixedEquals(Sha256Digest.Compute(bytes), receiptSha256))
            throw new InvalidDataException("Retained FRED receipt content does not match its address.");
        try
        {
            var receipt = JsonSerializer.Deserialize(bytes, FredEconomicReceiptJsonContext.Default.FredEconomicDatasetReceipt)
                ?? throw new InvalidDataException("Retained FRED receipt is empty.");
            Validate(receipt, tenantId, companyId);
            return new(receiptSha256, receipt);
        }
        catch (JsonException ex) { throw new InvalidDataException("Retained FRED receipt is malformed.", ex); }
    }

    private string ReceiptPath(string tenantId, string companyId, string digest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        if (tenantId != tenantId.Trim() || companyId != companyId.Trim() || !Sha256Digest.IsCanonical(digest))
            throw new ArgumentException("Canonical scope and receipt SHA-256 are required.");
        var scope = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new[] { tenantId, companyId }));
        return Path.Combine(_root, scope, digest + ".json");
    }

    private static void Validate(FredEconomicDatasetReceipt receipt, string tenantId, string companyId)
    {
        if (receipt.SchemaVersion != 1 || receipt.TenantId != tenantId || receipt.CompanyId != companyId
            || string.IsNullOrWhiteSpace(receipt.AcquiredBy)
            || receipt.NormalizationPolicy != FredEconomicDataset.NormalizationPolicy
            || receipt.AdmissionPolicy != FredEconomicInformationAdmission.PolicyId
            || receipt.Dataset is null || receipt.Dataset.Slices is not { Count: > 0 })
            throw new InvalidDataException("FRED receipt scope, version, policy or dataset is invalid.");
        foreach (var slice in receipt.Dataset.Slices)
        {
            if (slice.VintageStart > slice.VintageEnd || slice.Pages is not { Count: > 0 })
                throw new InvalidDataException("FRED receipt lacks a complete source window.");
            ValidateEvidence(slice.Metadata);
            foreach (var page in slice.Pages) ValidateEvidence(page);
        }
    }

    private static void ValidateEvidence(FredEconomicEvidence evidence)
    {
        if (evidence is null || !Sha256Digest.IsCanonical(evidence.Sha256) || evidence.RawJson is null
            || !Sha256Digest.FixedEquals(Sha256Digest.ComputeUtf8(evidence.RawJson), evidence.Sha256))
            throw new InvalidDataException("Retained FRED source evidence failed its content hash.");
    }
}
