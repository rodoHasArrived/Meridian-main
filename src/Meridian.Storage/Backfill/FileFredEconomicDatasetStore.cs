using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;

namespace Meridian.Storage.Backfill;

/// <summary>Tenant/company-scoped, content-addressed research evidence; no mutable request-to-latest alias.
/// Uses create-only publication and the canonical digest primitive. Original pages and metadata travel
/// with each receipt, independently of the legacy OHLC store.
/// Concurrency posture: immutable content-addressed create-only publication across processes;
/// an existing address is verified, never replaced. No mutable index or read-modify-write.</summary>
public sealed class FileFredEconomicDatasetStore(string dataRoot)
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetFullPath(dataRoot), "research", "fred-datasets");

    public async Task<RetainedFredEconomicDataset> RetainAsync(string tenantId, string companyId, string actor,
        FredEconomicDataset dataset, FredEconomicConnectorBinding connector, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentNullException.ThrowIfNull(connector);
        var receipt = new FredEconomicDatasetReceipt(2, tenantId, companyId, actor, connector.RuntimeRevision,
            FredEconomicDataset.NormalizationPolicy, FredEconomicInformationAdmission.PolicyId, dataset, connector);
        if (!receipt.HasBoundConnector)
            throw new ArgumentException("An immutable canonical connector binding is required.", nameof(connector));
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
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            try
            { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { /* Concurrent publication: verify winner below. */ }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return await ReadAsync(tenantId, companyId, hash, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Published FRED receipt is unavailable.");
    }

    public async Task<RetainedFredEconomicDataset?> ReadAsync(string tenantId, string companyId,
        string receiptSha256, CancellationToken ct = default)
    {
        var path = ReceiptPath(tenantId, companyId, receiptSha256);
        if (!File.Exists(path))
            return null;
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
        if (receipt.SchemaVersion is not (1 or 2) || (receipt.SchemaVersion == 2 && !receipt.HasBoundConnector)
            || receipt.TenantId != tenantId || receipt.CompanyId != companyId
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
            foreach (var page in slice.Pages)
                ValidateEvidence(page);
        }
    }

    private static void ValidateEvidence(FredEconomicEvidence evidence)
    {
        if (evidence is null || !Sha256Digest.IsCanonical(evidence.Sha256) || evidence.RawJson is null
            || !Sha256Digest.FixedEquals(Sha256Digest.ComputeUtf8(evidence.RawJson), evidence.Sha256))
            throw new InvalidDataException("Retained FRED source evidence failed its content hash.");
    }
}
