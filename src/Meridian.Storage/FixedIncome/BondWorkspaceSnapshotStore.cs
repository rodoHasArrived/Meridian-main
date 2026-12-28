using System.Diagnostics;
using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.Storage.FixedIncome;

/// <summary>Immutable server-generated planning/comparison evidence, partitioned by exact owner scope.</summary>
public sealed class BondWorkspaceSnapshotStore(string dataRoot)
{
    private readonly string _root = Path.Combine(Path.GetFullPath(dataRoot), "bonds", "workspace");

    public async Task RetainAsync<T>(AccountCashForecastScopeDto scope, string kind, string id, T value,
        CancellationToken ct = default)
    {
        var path = SnapshotPath(scope, kind, id);
        var payload = JsonSerializer.Serialize(value);
        var envelope = new Envelope(1, scope, kind, id, Sha256Digest.ComputeUtf8(payload), payload);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var started = Stopwatch.StartNew();
        FileStream lease;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            { lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); break; }
            catch (IOException) when (started.Elapsed < TimeSpan.FromSeconds(5)) { await Task.Delay(30, ct).ConfigureAwait(false); }
        }
        await using (lease.ConfigureAwait(false))
        {
            if (File.Exists(path))
            {
                var retained = await ReadEnvelopeAsync(path, scope, kind, id, ct).ConfigureAwait(false);
                if (!Sha256Digest.FixedEquals(retained.ContentHash, envelope.ContentHash))
                    throw new InvalidOperationException("This retained workflow identity already names different content.");
                return;
            }
            await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(envelope), ct).ConfigureAwait(false);
        }
    }

    public async Task<T?> ReadAsync<T>(AccountCashForecastScopeDto scope, string kind, string id, CancellationToken ct = default)
    {
        var path = SnapshotPath(scope, kind, id);
        if (!File.Exists(path))
            return default;
        var envelope = await ReadEnvelopeAsync(path, scope, kind, id, ct).ConfigureAwait(false);
        try
        { return JsonSerializer.Deserialize<T>(envelope.Payload) ?? throw new InvalidDataException("Retained workflow payload is empty."); }
        catch (JsonException ex) { throw new InvalidDataException("Retained workflow payload is corrupt.", ex); }
    }

    /// <summary>
    /// Every retained snapshot of <paramref name="kind"/> for the exact owner scope, with its identity.
    /// Each envelope is verified against its owner, kind and content hash before it is returned.
    /// </summary>
    public async Task<IReadOnlyList<(string Id, T Value)>> ListAsync<T>(AccountCashForecastScopeDto scope, string kind,
        CancellationToken ct = default)
        => await ListProjectedAsync<T, T>(scope, kind, static value => value, ct).ConfigureAwait(false);

    /// <summary>Verify one envelope at a time and retain only the selected summary for the list.</summary>
    public async Task<IReadOnlyList<(string Id, TResult Value)>> ListProjectedAsync<T, TResult>(
        AccountCashForecastScopeDto scope, string kind, Func<T, TResult> project, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(scope);
        if (new[] { scope.TenantId, scope.CompanyId, scope.AccountId, scope.BookId, scope.BaseCurrency, kind }.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Exact workflow owner scope and kind are required.");
        var directory = Path.Combine(_root, Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(scope)));
        if (!Directory.Exists(directory))
            return [];
        var rows = new List<(string Id, TResult Value)>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            Envelope? envelope;
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                envelope = await JsonSerializer.DeserializeAsync<Envelope>(file, cancellationToken: ct).ConfigureAwait(false);
            }
            catch (JsonException ex) { throw new InvalidDataException("Retained workflow history is corrupt.", ex); }
            if (envelope is null)
                throw new InvalidDataException("Retained workflow history is empty.");
            if (envelope.Kind != kind)
                continue;
            // Bind the enumerated file to its canonical identity. Reopening by the claimed id
            // would let a copied envelope silently duplicate a different valid history entry.
            if (string.IsNullOrWhiteSpace(envelope.Id) || path != SnapshotPath(scope, kind, envelope.Id))
                throw new InvalidDataException("Retained workflow path does not match its identity.");
            Verify(envelope, scope, kind, envelope.Id);
            T value;
            try
            { value = JsonSerializer.Deserialize<T>(envelope.Payload) ?? throw new InvalidDataException("Retained workflow payload is empty."); }
            catch (JsonException ex) { throw new InvalidDataException("Retained workflow payload is corrupt.", ex); }
            rows.Add((envelope.Id, project(value)));
            ct.ThrowIfCancellationRequested();
        }
        return rows;
    }

    private string SnapshotPath(AccountCashForecastScopeDto scope, string kind, string id)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (new[] { scope.TenantId, scope.CompanyId, scope.AccountId, scope.BookId, scope.BaseCurrency, kind, id }
            .Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Exact workflow owner scope and identity are required.");
        return Path.Combine(_root, Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(scope)),
            Sha256Digest.ComputeUtf8(kind + "\n" + id) + ".json");
    }

    private static async Task<Envelope> ReadEnvelopeAsync(string path, AccountCashForecastScopeDto scope,
        string kind, string id, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var envelope = await JsonSerializer.DeserializeAsync<Envelope>(file, cancellationToken: ct).ConfigureAwait(false);
            return Verify(envelope, scope, kind, id);
        }
        catch (JsonException ex) { throw new InvalidDataException("Retained workflow history is corrupt.", ex); }
    }

    private static Envelope Verify(Envelope? envelope, AccountCashForecastScopeDto scope, string kind, string id)
    {
        if (envelope is null || envelope.SchemaVersion != 1 || envelope.Scope != scope || envelope.Kind != kind
            || envelope.Id != id || envelope.Payload is null || string.IsNullOrWhiteSpace(envelope.ContentHash)
            || !Sha256Digest.FixedEquals(envelope.ContentHash, Sha256Digest.ComputeUtf8(envelope.Payload)))
            throw new InvalidDataException("Retained workflow owner or content identity is invalid.");
        return envelope;
    }

    private sealed record Envelope(int SchemaVersion, AccountCashForecastScopeDto Scope, string Kind,
        string Id, string ContentHash, string Payload);
}
