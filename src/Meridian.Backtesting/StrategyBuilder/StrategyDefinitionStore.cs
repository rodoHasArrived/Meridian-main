using System.Text;
using System.Text.Json;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Outcome of a save attempt.</summary>
public enum StrategyDefinitionSaveStatus
{
    /// <summary>The definition was written.</summary>
    Saved,

    /// <summary>The stored definition is not the revision the change was made from.</summary>
    Conflict,

    /// <summary>The identifier is not usable.</summary>
    InvalidId
}

/// <summary>
/// Stores strategy definitions as one JSON file each, partitioned by tenant and company so one
/// organisation's definitions are never listed, read, or overwritten by another's.
/// </summary>
/// <remarks>
/// A definition's revision is the hash of its canonical JSON. Overwriting requires the revision
/// the edit started from, which turns a lost update into a refused save. Files are replaced
/// atomically, so a crash mid-save leaves the previous revision intact.
/// </remarks>
public sealed class StrategyDefinitionStore
{
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _clock;

    /// <param name="dataRoot">Data root under which definitions are kept.</param>
    /// <param name="clock">Clock used to stamp saves; the system clock when omitted.</param>
    public StrategyDefinitionStore(string dataRoot, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _root = Path.Combine(Path.GetFullPath(dataRoot), "strategies", "builder");
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Lists the scope's saved definitions, most recently saved first.</summary>
    public async Task<IReadOnlyList<StrategyBuilderDefinitionSummary>> ListAsync(
        string tenantId, string companyId, CancellationToken ct = default)
    {
        var directory = ScopeDirectory(tenantId, companyId);
        if (!Directory.Exists(directory))
            return [];

        var summaries = new List<StrategyBuilderDefinitionSummary>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (await ReadAsync(file, ct).ConfigureAwait(false) is not { } saved)
                continue;

            var definition = saved.Definition;
            summaries.Add(new StrategyBuilderDefinitionSummary(
                saved.DefinitionId,
                definition.Name,
                definition.Description,
                definition.Version,
                saved.Revision,
                saved.UpdatedAt,
                saved.UpdatedBy,
                [.. definition.Instruments.Select(instrument => instrument.Symbol)],
                definition.Rules.Count + definition.Rebalances.Count + (definition.Selections?.Count ?? 0)));
        }

        return [.. summaries.OrderByDescending(summary => summary.UpdatedAt).ThenBy(summary => summary.DefinitionId, StringComparer.Ordinal)];
    }

    /// <summary>Returns a saved definition, or <c>null</c> when the scope has none with that identifier.</summary>
    public Task<StrategyBuilderSavedDefinition?> GetAsync(
        string tenantId, string companyId, string definitionId, CancellationToken ct = default) =>
        IsValidId(definitionId)
            ? ReadAsync(FilePath(tenantId, companyId, definitionId), ct)
            : Task.FromResult<StrategyBuilderSavedDefinition?>(null);

    /// <summary>
    /// Saves a definition. Creating requires that the identifier is free; overwriting requires
    /// <paramref name="expectedRevision"/> to match the stored revision.
    /// </summary>
    public async Task<(StrategyDefinitionSaveStatus Status, StrategyBuilderSavedDefinition? Saved)> SaveAsync(
        string tenantId,
        string companyId,
        string actor,
        StrategyDefinition definition,
        string? definitionId,
        string? expectedRevision,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var id = string.IsNullOrWhiteSpace(definitionId) ? DeriveId(definition.Name) : definitionId.Trim();
        if (!IsValidId(id))
            return (StrategyDefinitionSaveStatus.InvalidId, null);

        var path = FilePath(tenantId, companyId, id);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = await ReadAsync(path, ct).ConfigureAwait(false);
            if (!string.Equals(existing?.Revision, string.IsNullOrWhiteSpace(expectedRevision) ? null : expectedRevision, StringComparison.Ordinal))
                return (StrategyDefinitionSaveStatus.Conflict, existing);

            var saved = new StrategyBuilderSavedDefinition(
                id, ComputeRevision(definition), _clock.GetUtcNow(), string.IsNullOrWhiteSpace(actor) ? "unknown" : actor, definition);
            var envelope = new StringBuilder()
                .Append("{\n  \"definitionId\": ").Append(JsonSerializer.Serialize(saved.DefinitionId))
                .Append(",\n  \"revision\": ").Append(JsonSerializer.Serialize(saved.Revision))
                .Append(",\n  \"updatedAt\": ").Append(JsonSerializer.Serialize(saved.UpdatedAt))
                .Append(",\n  \"updatedBy\": ").Append(JsonSerializer.Serialize(saved.UpdatedBy))
                .Append(",\n  \"definition\": ").Append(StrategyDefinitionJson.Serialize(definition))
                .Append("\n}\n");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await AtomicFileWriter.WriteAsync(path, envelope.ToString(), ct).ConfigureAwait(false);
            return (StrategyDefinitionSaveStatus.Saved, saved);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Deletes a definition when the stored revision is <paramref name="expectedRevision"/>.
    /// Returns <c>null</c> when there is nothing to delete, otherwise whether it was deleted.
    /// </summary>
    public async Task<bool?> DeleteAsync(
        string tenantId, string companyId, string definitionId, string expectedRevision, CancellationToken ct = default)
    {
        if (!IsValidId(definitionId))
            return null;

        var path = FilePath(tenantId, companyId, definitionId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await ReadAsync(path, ct).ConfigureAwait(false) is not { } existing)
                return null;
            if (!string.Equals(existing.Revision, expectedRevision, StringComparison.Ordinal))
                return false;
            File.Delete(path);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Content hash that identifies a definition's revision.</summary>
    public static string ComputeRevision(StrategyDefinition definition) =>
        Sha256Digest.ComputeUtf8(StrategyDefinitionJson.Serialize(definition));

    /// <summary>
    /// Content hash of everything that decides what the strategy does: the revision with the
    /// name, description and version label left out. Two revisions with the same fingerprint
    /// trade identically, so research on one describes the other.
    /// </summary>
    public static string ComputeEconomicFingerprint(StrategyDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return ComputeRevision(definition with { Name = "", Description = "", Version = "" });
    }

    /// <summary>Lower-case letters, digits and hyphens, 1 to 64 characters, not starting or ending with a hyphen.</summary>
    public static bool IsValidId(string? id) =>
        id is { Length: >= 1 and <= 64 }
        && id[0] != '-' && id[^1] != '-'
        && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    private static string DeriveId(string name)
    {
        var builder = new StringBuilder();
        foreach (var c in (name ?? "").Trim().ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                builder.Append(c);
            else if (builder.Length > 0 && builder[^1] != '-')
                builder.Append('-');
        }

        return builder.ToString().Trim('-') is { Length: > 0 } id ? id[..Math.Min(id.Length, 64)].Trim('-') : "";
    }

    private static async Task<StrategyBuilderSavedDefinition?> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            var root = document.RootElement;
            var definition = StrategyDefinitionJson.Parse(root.GetProperty("definition").GetRawText());
            return new StrategyBuilderSavedDefinition(
                root.GetProperty("definitionId").GetString()!,
                root.GetProperty("revision").GetString()!,
                root.GetProperty("updatedAt").GetDateTimeOffset(),
                root.GetProperty("updatedBy").GetString() ?? "unknown",
                definition);
        }
        catch (Exception ex) when (ex is JsonException or StrategyDefinitionException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // A file this store cannot read is not a definition it can vouch for.
            return null;
        }
    }

    private string FilePath(string tenantId, string companyId, string definitionId) =>
        Path.Combine(ScopeDirectory(tenantId, companyId), $"{definitionId}.json");

    /// <summary>
    /// Scope identifiers come from the authenticated session, but they are still hashed rather
    /// than used as path segments, so no identifier can address another scope's directory.
    /// </summary>
    private string ScopeDirectory(string tenantId, string companyId) =>
        Path.Combine(_root, ScopeKey(tenantId, companyId));

    /// <summary>Directory name that keeps one tenant and company's files apart from every other's.</summary>
    internal static string ScopeKey(string tenantId, string companyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        return Sha256Digest.ComputeUtf8($"{tenantId.Length}:{tenantId}|{companyId.Length}:{companyId}")[..32];
    }
}
