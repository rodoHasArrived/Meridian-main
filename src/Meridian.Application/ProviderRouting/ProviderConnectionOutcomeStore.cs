using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.DataIntegration.Credentials;
using Meridian.Storage.Archival;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// What a connection was last asked to do, in order of how much of the connection it exercises. A test
/// proves the login, discovery proves the account list, and a sync proves the account data.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProviderConnectionCheck>))]
public enum ProviderConnectionCheck
{
    Test = 0,
    Discovery = 1,
    Sync = 2
}

/// <summary>
/// The last result of one check with one connection's own login. The failure kind is a short stable
/// classification and never provider text, which can echo account numbers.
/// </summary>
public sealed record ProviderConnectionOutcome(
    ProviderConnectionCheck Check,
    bool Succeeded,
    DateTimeOffset ObservedAt,
    string? FailureKind = null)
{
    /// <summary>
    /// The vault's random id for the saved credentials this check signed in with, never a secret. Null
    /// when the caller could not tell, as for the host's shared adapter.
    /// </summary>
    public string? CredentialGeneration { get; init; }
}

/// <summary>
/// Keeps the last discovery and sync outcome of each connection, so health can be reported for exactly
/// that connection after a restart. It is keyed by the full ownership scope: an outcome recorded before
/// a connection id moved to another tenant, account or environment is never read for its new owner.
/// Test outcomes are not kept here, because the credential vault already retains them.
/// </summary>
public sealed class ProviderConnectionOutcomeStore
{
    private readonly UI.ConfigStore _config;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProviderConnectionOutcomeStore(UI.ConfigStore config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// Replaces the retained outcome of the same check, unless the retained one is newer. Throws when the
    /// file exists but cannot be read, because writing then would drop every other connection's outcomes.
    /// </summary>
    public async Task RecordAsync(ProviderCredentialScope scope, ProviderConnectionOutcome outcome, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(outcome);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = GetPath();
            var entries = (await LoadAsync(path, ct).ConfigureAwait(false)).ToList();
            var index = entries.FindIndex(entry => entry.Matches(scope) && entry.Outcome.Check == outcome.Check);
            var next = new ProviderConnectionOutcomeEntry(
                scope.TenantId, scope.ConnectionId, scope.ExternalAccountId, scope.Environment, outcome);
            if (index < 0)
                entries.Add(next);
            else if (entries[index].Outcome.ObservedAt <= outcome.ObservedAt)
                entries[index] = next;
            else
                return;

            await AtomicFileWriter.WriteAsync(path,
                JsonSerializer.Serialize(entries.ToArray(), ProviderConnectionOutcomeJsonContext.Default.ProviderConnectionOutcomeEntryArray),
                ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The retained outcomes of exactly this scope. An unreadable file is no evidence, so it returns none.</summary>
    public async Task<IReadOnlyList<ProviderConnectionOutcome>> GetAsync(ProviderCredentialScope scope, CancellationToken ct = default)
        => (await GetByAccountAsync(scope, ct).ConfigureAwait(false))
            .Where(entry => entry.ExternalAccountId == scope.ExternalAccountId).Select(static entry => entry.Outcome).ToArray();

    /// <summary>
    /// The retained outcomes of every account this connection has read, for the same tenant and environment.
    /// The caller decides which of those accounts the connection still covers.
    /// </summary>
    public async Task<IReadOnlyList<(string ExternalAccountId, ProviderConnectionOutcome Outcome)>> GetByAccountAsync(
        ProviderCredentialScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return (await LoadAsync(GetPath(), ct).ConfigureAwait(false))
                .Where(entry => entry.MatchesConnection(scope))
                .Select(static entry => (entry.ExternalAccountId, entry.Outcome)).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        finally
        {
            _gate.Release();
        }
    }

    private string GetPath() => Path.Combine(_config.GetDataRoot(), "_status", "connection-outcomes.json");

    private static async Task<IReadOnlyList<ProviderConnectionOutcomeEntry>> LoadAsync(string path, CancellationToken ct)
    {
        try
        {
            var entries = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false),
                ProviderConnectionOutcomeJsonContext.Default.ProviderConnectionOutcomeEntryArray);
            return entries?.Where(static entry => entry?.Outcome is not null).ToArray() ?? [];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException)
        {
            // Its content is already lost. Each sync or discovery writes a fresh outcome, so it repairs itself.
            return [];
        }
    }
}

internal sealed record ProviderConnectionOutcomeEntry(
    string TenantId,
    string ConnectionId,
    string ExternalAccountId,
    string Environment,
    ProviderConnectionOutcome Outcome)
{
    public bool Matches(ProviderCredentialScope scope)
        => MatchesConnection(scope) && ExternalAccountId == scope.ExternalAccountId;

    public bool MatchesConnection(ProviderCredentialScope scope)
        => TenantId == scope.TenantId && ConnectionId == scope.ConnectionId && Environment == scope.Environment;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(ProviderConnectionOutcomeEntry[]))]
internal sealed partial class ProviderConnectionOutcomeJsonContext : JsonSerializerContext;
