using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Integrations;

/// <summary>
/// File-backed, append-only evidence for declarative connectors under
/// <c>&lt;dataRoot&gt;/_providers/declarative/</c>:
/// <list type="bullet">
/// <item><description><c>revisions/&lt;digest&gt;.json</c> — one immutable file per instance revision, written atomically.</description></item>
/// <item><description><c>receipts/&lt;instanceId&gt;/&lt;yyyy-MM&gt;.jsonl</c> — acquisition receipts, appended and flushed before the call returns.</description></item>
/// </list>
/// Nothing here deletes evidence; disabling or removing an instance leaves it readable. Every entry
/// is verified against its content digest on write and on read.
/// </summary>
public sealed partial class FileDeclarativeConnectorEvidenceStore : IDeclarativeConnectorEvidenceStore
{
    private const int MaxLimit = 1000;
    private readonly string _revisionsDirectory;
    private readonly string _receiptsDirectory;
    private readonly SemaphoreSlim _revisionGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _appendGates = new(StringComparer.Ordinal);

    /// <param name="dataRoot">Storage root; evidence lives under <c>_providers/declarative</c>.</param>
    public FileDeclarativeConnectorEvidenceStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var root = Path.Combine(Path.GetFullPath(dataRoot), "_providers", "declarative");
        _revisionsDirectory = Path.Combine(root, "revisions");
        _receiptsDirectory = Path.Combine(root, "receipts");
    }

    /// <inheritdoc />
    public async Task RetainRevisionAsync(DeclarativeConnectorRevisionRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        RequireInstanceId(record.InstanceId);
        if (!DeclarativeConnectorEvidence.IsIntact(record))
            throw new ArgumentException("The revision record does not match its definition and instance digests.", nameof(record));

        var path = RevisionPath(record.InstanceRevision);
        await _revisionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(path))
            {
                var existing = await ReadRevisionAsync(path, ct).ConfigureAwait(false);
                if (existing is null || existing with { FirstRetainedUtc = record.FirstRetainedUtc } != record)
                    throw new InvalidOperationException($"Retained revision {record.InstanceRevision} differs from the record offered; retained evidence is immutable.");
                return;
            }

            Directory.CreateDirectory(_revisionsDirectory);
            var json = JsonSerializer.Serialize(record, DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeConnectorRevisionRecord);
            await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
        }
        finally
        {
            _revisionGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task AppendReceiptAsync(DeclarativeAcquisitionReceipt receipt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        RequireInstanceId(receipt.InstanceId);
        if (!DeclarativeConnectorEvidence.IsIntact(receipt))
            throw new ArgumentException("The receipt does not match its content digest.", nameof(receipt));

        var month = receipt.ReceivedAtUtc.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var path = Path.Combine(_receiptsDirectory, receipt.InstanceId, month + ".jsonl");
        var line = JsonSerializer.Serialize(receipt, DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeAcquisitionReceipt);
        var gate = _appendGates.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await JsonlAppendWriter.AppendLinesAsync(path, [line], ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeclarativeConnectorRevisionRecord>> GetRevisionsAsync(string? instanceId = null, CancellationToken ct = default)
    {
        if (instanceId is not null)
            RequireInstanceId(instanceId);
        if (!Directory.Exists(_revisionsDirectory))
            return [];

        var records = new List<DeclarativeConnectorRevisionRecord>();
        foreach (var path in Directory.EnumerateFiles(_revisionsDirectory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var record = await ReadRevisionAsync(path, ct).ConfigureAwait(false);
            if (record is null || !DeclarativeConnectorEvidence.IsIntact(record) ||
                !string.Equals(RevisionPath(record.InstanceRevision), path, StringComparison.Ordinal))
                continue;
            if (instanceId is null || string.Equals(record.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
                records.Add(record);
        }

        return records.OrderBy(static r => r.FirstRetainedUtc).ThenBy(static r => r.InstanceRevision, StringComparer.Ordinal).ToArray();
    }

    /// <inheritdoc />
    public async Task<DeclarativeAcquisitionReceiptPage> GetReceiptsAsync(
        string instanceId, string? symbol = null, int limit = 100, CancellationToken ct = default)
    {
        RequireInstanceId(instanceId);
        limit = Math.Clamp(limit, 1, MaxLimit);
        var directory = Path.Combine(_receiptsDirectory, instanceId);
        if (!Directory.Exists(directory))
            return new([], 0);

        var newestFirst = new List<DeclarativeAcquisitionReceipt>();
        var unverifiable = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.jsonl").OrderByDescending(static p => p, StringComparer.Ordinal))
        {
            var lines = await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false);
            for (var i = lines.Length - 1; i >= 0 && newestFirst.Count < limit; i--)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                    continue;
                DeclarativeAcquisitionReceipt? receipt;
                try
                {
                    receipt = JsonSerializer.Deserialize(lines[i], DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeAcquisitionReceipt);
                }
                catch (JsonException)
                {
                    receipt = null;
                }

                if (receipt is null || !DeclarativeConnectorEvidence.IsIntact(receipt) ||
                    !string.Equals(receipt.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
                {
                    unverifiable++;
                    continue;
                }

                if (symbol is null || string.Equals(receipt.RequestedSymbol, symbol, StringComparison.OrdinalIgnoreCase))
                    newestFirst.Add(receipt);
            }

            if (newestFirst.Count >= limit)
                break;
        }

        newestFirst.Reverse();
        return new(newestFirst, unverifiable);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetInstanceIdsAsync(CancellationToken ct = default)
    {
        var ids = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(_receiptsDirectory))
        {
            foreach (var directory in Directory.EnumerateDirectories(_receiptsDirectory))
            {
                var name = Path.GetFileName(directory);
                if (InstanceIdPattern().IsMatch(name))
                    ids.Add(name);
            }
        }

        if (Directory.Exists(_revisionsDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(_revisionsDirectory, "*.json"))
            {
                try
                {
                    var record = JsonSerializer.Deserialize(File.ReadAllText(path), DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeConnectorRevisionRecord);
                    if (record is not null && InstanceIdPattern().IsMatch(record.InstanceId))
                        ids.Add(record.InstanceId);
                }
                catch (Exception ex) when (ex is JsonException or IOException)
                {
                    // Unreadable revision files are reported by GetRevisionsAsync's integrity filter.
                }
            }
        }

        return Task.FromResult<IReadOnlyList<string>>(ids.ToArray());
    }

    private static async Task<DeclarativeConnectorRevisionRecord?> ReadRevisionAsync(string path, CancellationToken ct)
    {
        try
        {
            return JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false),
                DeclarativeConnectorEvidenceJsonContext.Default.DeclarativeConnectorRevisionRecord);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string RevisionPath(string revision)
    {
        var digest = revision is not null && revision.StartsWith("sha256:", StringComparison.Ordinal) ? revision["sha256:".Length..] : revision;
        if (!Meridian.Contracts.Integrity.Sha256Digest.IsCanonical(digest))
            throw new ArgumentException("An instance revision must be a sha256: digest.", nameof(revision));
        return Path.Combine(_revisionsDirectory, digest + ".json");
    }

    private static void RequireInstanceId(string? instanceId)
    {
        // Same identifier rule the connector validator enforces; also keeps paths inside the store.
        if (instanceId is null || !InstanceIdPattern().IsMatch(instanceId))
            throw new ArgumentException($"'{instanceId}' is not a valid provider-instance ID.", nameof(instanceId));
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex InstanceIdPattern();
}
