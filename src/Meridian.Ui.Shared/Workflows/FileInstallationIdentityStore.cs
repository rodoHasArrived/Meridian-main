using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Store;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Workflows;

/// <summary>Which Meridian installation this host is.</summary>
public interface IInstallationIdentityProvider
{
    Task<HostIdentityDto> GetAsync(CancellationToken ct = default);
}

/// <summary>
/// Mints one random installation identity per data root and keeps it in
/// <c>{dataRoot}/installation/identity.json</c>. The identity is bound to the data root's full path:
/// a data root copied or restored to a <em>different</em> path is a different installation, so it is
/// re-identified and the identity it was copied from is recorded. A restore at the same path keeps the
/// identity (that is the same installation recovering). A copy therefore never answers with the
/// original's identity, and a client bound to the original will not push workspace state to it.
///
/// <para>The environment classification is configuration the administrator declares
/// (<c>Meridian:Installation:Environment</c> or <c>MERIDIAN_INSTALLATION_ENVIRONMENT</c>); it is never
/// copied with the data root and never inferred. An undeclared or unrecognised value reports
/// <see cref="InstallationEnvironmentVocabulary.Unclassified"/>.</para>
///
/// <para>A corrupt identity file fails closed rather than silently minting a new identity, because a
/// silent re-mint would detach every bound client without explanation.</para>
/// </summary>
public sealed partial class FileInstallationIdentityStore
    : JsonFileSnapshotStore<InstallationIdentitySnapshot>, IInstallationIdentityProvider
{
    private const int SnapshotVersion = 1;

    /// <summary>The personal-workspace exchange protocol this host implements.</summary>
    public const int WorkspaceSyncProtocolVersion = 1;

    private readonly string _boundDataRoot;
    private readonly string _environment;
    private readonly bool _environmentDeclared;
    private readonly ILogger<FileInstallationIdentityStore> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly string _applicationVersion;
    private InstallationIdentitySnapshot? _cached;

    public FileInstallationIdentityStore(
        string dataRoot,
        string? declaredEnvironment,
        ILogger<FileInstallationIdentityStore> logger,
        TimeProvider? timeProvider = null)
        : base(ResolveSnapshotPath(dataRoot), InstallationIdentityJsonContext.Default.InstallationIdentitySnapshot)
    {
        _boundDataRoot = NormalizeDataRoot(dataRoot);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        (_environment, _environmentDeclared) = ClassifyEnvironment(declaredEnvironment, _logger);
        _applicationVersion = ResolveApplicationVersion();
    }

    public async Task<HostIdentityDto> GetAsync(CancellationToken ct = default)
    {
        var identity = Volatile.Read(ref _cached) ?? await EnsureIdentityAsync(ct).ConfigureAwait(false);
        return new HostIdentityDto(
            identity.InstallationId!,
            _environment,
            _environmentDeclared,
            identity.ClonedFromInstallationId,
            identity.CreatedAt!.Value,
            _applicationVersion,
            WorkspaceSyncProtocolVersion,
            _timeProvider.GetUtcNow());
    }

    private async Task<InstallationIdentitySnapshot> EnsureIdentityAsync(CancellationToken ct)
    {
        var identity = await UpdateSnapshotAsync<(InstallationIdentitySnapshot Identity, bool Changed)>(
                (current, _) =>
                {
                    if (!string.IsNullOrWhiteSpace(current.InstallationId)
                        && current.CreatedAt is not null
                        && string.Equals(current.BoundDataRoot, _boundDataRoot, DataRootComparison))
                    {
                        return Task.FromResult((current, (current, false)));
                    }

                    var clonedFrom = string.IsNullOrWhiteSpace(current.InstallationId) ? null : current.InstallationId;
                    if (clonedFrom is not null)
                    {
                        _logger.LogWarning(
                            "Installation identity {InstallationId} was bound to another data root; this copy is re-identified and records it as its origin",
                            clonedFrom);
                    }

                    var minted = new InstallationIdentitySnapshot(
                        SnapshotVersion,
                        MintInstallationId(),
                        _timeProvider.GetUtcNow(),
                        _boundDataRoot,
                        clonedFrom);
                    return Task.FromResult((minted, (minted, true)));
                },
                beforeWrite: null,
                afterWrite: null,
                shouldWrite: result => result.Changed,
                ct)
            .ConfigureAwait(false);

        Volatile.Write(ref _cached, identity.Identity);
        return identity.Identity;
    }

    private static StringComparison DataRootComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string MintInstallationId()
        => "inst-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    internal static (string Environment, bool Declared) ClassifyEnvironment(string? declared, ILogger logger)
    {
        var trimmed = declared?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (InstallationEnvironmentVocabulary.Unclassified, false);
        }

        if (InstallationEnvironmentVocabulary.Declarable.Contains(trimmed, StringComparer.Ordinal))
        {
            return (trimmed, true);
        }

        logger.LogWarning(
            "Installation environment {Environment} is not recognised; the installation reports itself as unclassified",
            trimmed);
        return (InstallationEnvironmentVocabulary.Unclassified, false);
    }

    private static string ResolveApplicationVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(FileInstallationIdentityStore).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
    }

    private static string NormalizeDataRoot(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
    }

    protected override InstallationIdentitySnapshot CreateEmptySnapshot()
        => new(SnapshotVersion, null, null, null, null);

    protected override InstallationIdentitySnapshot HandleCorruptSnapshot(JsonException exception)
    {
        _logger.LogError(exception, "Installation identity file is not valid JSON: {Path}", SnapshotPath);
        throw new InvalidOperationException($"Installation identity file is invalid: {SnapshotPath}", exception);
    }

    protected override InstallationIdentitySnapshot OnSnapshotLoaded(InstallationIdentitySnapshot snapshot)
    {
        if (snapshot.Version != SnapshotVersion)
        {
            throw new InvalidOperationException(
                $"Installation identity version {snapshot.Version} is not supported. Expected version {SnapshotVersion}: {SnapshotPath}");
        }

        return snapshot;
    }

    private static string ResolveSnapshotPath(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "installation");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "identity.json");
    }
}

/// <summary>Persisted installation identity. <c>BoundDataRoot</c> stays on the host and is never returned to clients.</summary>
public sealed record InstallationIdentitySnapshot(
    int Version,
    string? InstallationId,
    DateTimeOffset? CreatedAt,
    string? BoundDataRoot,
    string? ClonedFromInstallationId);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(InstallationIdentitySnapshot))]
internal sealed partial class InstallationIdentityJsonContext : JsonSerializerContext;
