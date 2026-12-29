using System.Text.Json;
using Meridian.Application.UI;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;

namespace Meridian.Application.Setup;

/// <summary>
/// Previews and, on explicit request, saves a new <c>DataRoot</c> for the Setup Assistant.
/// </summary>
/// <remarks>
/// <para>A preview is read-only: it lists the proposed directory and the top level of the saved
/// one, measures free space, and never creates a directory, moves data, or writes configuration.</para>
/// <para>A save goes through <see cref="ConfigStore"/>'s locked read-modify-write, so it is the same
/// authoritative document every other settings writer edits. The preview is re-evaluated inside
/// that lock, the save is refused if the saved value changed since the operator's preview, and
/// consequences flagged for attention must be acknowledged. Saving never moves existing data, and
/// the running host keeps its current directory until it restarts.</para>
/// </remarks>
public sealed class SetupDataRootService
{
    /// <summary>Free space below which the host reports its data root as degraded (UiServer).</summary>
    public const long CriticalFreeBytes = SetupUpgradeReadinessAssessor.CriticalFreeBytes;

    internal const int MaxListedEntries = 12;
    internal const string ConfigurationKey = "DataRoot";

    private readonly ConfigStore _configStore;
    private readonly Func<string?> _effectiveDataRoot;
    private readonly Func<string?, string?> _sanitize;
    private readonly Func<string, long?> _freeBytes;
    private readonly TimeProvider _time;

    /// <param name="configStore">The host configuration store.</param>
    /// <param name="effectiveDataRoot">The directory the running host's storage was composed with, or <see langword="null"/> when unknown.</param>
    /// <param name="sanitizeDataRoot">
    /// The same rule the host's storage settings writer applies: returns the accepted value, or
    /// <see langword="null"/> when the value is not allowed.
    /// </param>
    public SetupDataRootService(
        ConfigStore configStore,
        Func<string?> effectiveDataRoot,
        Func<string?, string?> sanitizeDataRoot)
        : this(configStore, effectiveDataRoot, sanitizeDataRoot, AvailableFreeBytes, TimeProvider.System)
    {
    }

    internal SetupDataRootService(
        ConfigStore configStore,
        Func<string?> effectiveDataRoot,
        Func<string?, string?> sanitizeDataRoot,
        Func<string, long?> freeBytes,
        TimeProvider time)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _effectiveDataRoot = effectiveDataRoot ?? throw new ArgumentNullException(nameof(effectiveDataRoot));
        _sanitize = sanitizeDataRoot ?? throw new ArgumentNullException(nameof(sanitizeDataRoot));
        _freeBytes = freeBytes ?? throw new ArgumentNullException(nameof(freeBytes));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Evaluates a proposed <c>DataRoot</c> without changing anything.</summary>
    public SetupDataRootPreviewDto Preview(string? proposed)
    {
        AppConfig config;
        try
        {
            config = _configStore.Load();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException)
        {
            return Unreadable(proposed, ex);
        }

        return Evaluate(config, proposed);
    }

    /// <summary>
    /// Saves a new <c>DataRoot</c> when the re-evaluated preview allows it. Nothing is written
    /// when the preview rejects the value, reports no change, needs an acknowledgement that was
    /// not given, or the saved value no longer matches <see cref="ApplySetupDataRootRequestDto.ExpectedCurrentValue"/>.
    /// </summary>
    public async Task<SetupDataRootApplyResultDto> ApplyAsync(ApplySetupDataRootRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var (result, status) = await _configStore.UpdateWithChangeStatusAsync(current =>
            {
                var preview = Evaluate(current, request.ProposedDataRoot);
                var currentValue = current.DataRoot ?? string.Empty;
                if (!string.Equals(currentValue, request.ExpectedCurrentValue ?? string.Empty, StringComparison.Ordinal))
                {
                    return (current, Refused(preview,
                        $"The saved data directory changed to '{currentValue}' since this preview. Review the new preview before saving."));
                }

                switch (preview.Status)
                {
                    case SetupDataRootPreviewStatus.Rejected:
                        return (current, Refused(preview, preview.Summary));
                    case SetupDataRootPreviewStatus.NoChange:
                        return (current, Refused(preview, preview.Summary));
                    case SetupDataRootPreviewStatus.NeedsAcknowledgement when !request.AcknowledgeConsequences:
                        return (current, Refused(preview, "Acknowledge the listed consequences before saving this data directory."));
                }

                var accepted = _sanitize(request.ProposedDataRoot!.Trim())!;
                var saved = new SetupDataRootApplyResultDto(
                    true,
                    $"Saved DataRoot '{accepted}'. The host keeps using {preview.EffectiveDirectory ?? preview.CurrentDirectory} until it restarts; no data was moved.",
                    preview,
                    null);
                return (current with { DataRoot = accepted }, saved);
            }, ct).ConfigureAwait(false);

            return result.Applied ? result with { ChangeStatus = status } : result;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException or TimeoutException)
        {
            // The configuration document could not be read or written; the previous document is
            // left as it was (ConfigStore never replaces an unreadable file with defaults).
            return Refused(Unreadable(request.ProposedDataRoot, ex),
                $"The configuration could not be updated ({ex.GetType().Name}); the previous configuration is unchanged.");
        }
    }

    private static SetupDataRootApplyResultDto Refused(SetupDataRootPreviewDto preview, string message) =>
        new(false, message, preview, null);

    internal SetupDataRootPreviewDto Evaluate(AppConfig config, string? proposed)
    {
        var now = _time.GetUtcNow();
        var currentValue = config.DataRoot ?? string.Empty;
        var currentDirectory = FullPath(_configStore.GetDataRoot(config));
        var effectiveDirectory = TryFullPath(SafeEffective());
        var proposedValue = proposed?.Trim() ?? string.Empty;
        var requiresRestart = ConfigurationChangeTracker.Classify(ConfigurationKey) == ConfigurationChangeImpact.RestartHost;
        var affected = SetupAssistantPlanner.CapabilitiesRequiring("data-root");
        var findings = new List<SetupDataRootFindingDto>();

        if (proposedValue.Length == 0)
        {
            findings.Add(Finding("proposed-value", SetupDataRootFindingSeverity.Blocking, "Enter a directory for Meridian data."));
            return Result(SetupDataRootPreviewStatus.Rejected, null, "No directory was entered.");
        }

        var accepted = _sanitize(proposedValue);
        if (accepted is null)
        {
            findings.Add(Finding("proposed-value", SetupDataRootFindingSeverity.Blocking,
                "Setup accepts a path relative to the configuration directory without '..' segments, the same rule as the storage settings. "
                + "An absolute location must be set in the host configuration file by an administrator."));
            return Result(SetupDataRootPreviewStatus.Rejected, null, $"'{proposedValue}' is not an accepted data directory.");
        }

        string proposedDirectory;
        try
        {
            proposedDirectory = FullPath(MeridianPathDefaults.ResolveDataRoot(_configStore.ConfigPath, accepted));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            findings.Add(Finding("proposed-value", SetupDataRootFindingSeverity.Blocking, $"The path cannot be resolved on this host ({ex.GetType().Name})."));
            return Result(SetupDataRootPreviewStatus.Rejected, null, $"'{proposedValue}' is not a usable path on this host.");
        }

        var pendingRestart = effectiveDirectory is not null && !SamePath(effectiveDirectory, currentDirectory);
        if (pendingRestart)
        {
            findings.Add(Finding("pending-restart", SetupDataRootFindingSeverity.Attention,
                $"A previous change is saved but not in effect: the host still uses {effectiveDirectory} until it restarts.", []));
        }

        if (SamePath(proposedDirectory, currentDirectory))
        {
            return Result(SetupDataRootPreviewStatus.NoChange, proposedDirectory,
                pendingRestart
                    ? $"{proposedDirectory} is already the saved data directory; restart the host to start using it."
                    : $"{proposedDirectory} is already the data directory.");
        }

        InspectProposed(proposedDirectory, findings);
        InspectOverlap(proposedDirectory, currentDirectory, findings);
        InspectExistingData(effectiveDirectory ?? currentDirectory, findings);

        findings.Add(Finding("restart", SetupDataRootFindingSeverity.Info, requiresRestart
            ? "Saving changes the configuration file only. The running host keeps its current directory until it restarts."
            : "The change applies without a restart."));
        findings.Add(Finding("databases-unaffected", SetupDataRootFindingSeverity.Info,
            "Records kept in configured databases (ledger, fund accounts, fund structure, Security Master) are not stored in the data directory and are not affected."));

        var status = findings.Any(item => item.Severity == SetupDataRootFindingSeverity.Blocking)
            ? SetupDataRootPreviewStatus.Rejected
            : findings.Any(item => item.Severity == SetupDataRootFindingSeverity.Attention)
                ? SetupDataRootPreviewStatus.NeedsAcknowledgement
                : SetupDataRootPreviewStatus.CanApply;

        var summary = status switch
        {
            SetupDataRootPreviewStatus.Rejected => $"{proposedDirectory} cannot be used as the data directory.",
            SetupDataRootPreviewStatus.NeedsAcknowledgement => $"{proposedDirectory} can be saved after you acknowledge the consequences below.",
            _ => $"{proposedDirectory} can be saved; it takes effect when the host restarts."
        };
        return Result(status, proposedDirectory, summary);

        SetupDataRootPreviewDto Result(SetupDataRootPreviewStatus status, string? resolved, string summary) =>
            new(now, currentValue, currentDirectory, effectiveDirectory, proposedValue, resolved, status, summary,
                findings.ToArray(), affected, requiresRestart);
    }

    private void InspectProposed(string directory, List<SetupDataRootFindingDto> findings)
    {
        if (File.Exists(directory))
        {
            findings.Add(Finding("proposed-location", SetupDataRootFindingSeverity.Blocking, $"{directory} is a file, not a directory."));
            return;
        }

        if (FileAncestor(directory) is { } file)
        {
            findings.Add(Finding("proposed-location", SetupDataRootFindingSeverity.Blocking,
                $"{file} is a file, so {directory} cannot be created beneath it."));
            return;
        }

        string measured;
        if (Directory.Exists(directory))
        {
            measured = directory;
            var listing = ListTopLevel(directory);
            if (listing is null)
            {
                findings.Add(Finding("proposed-location", SetupDataRootFindingSeverity.Blocking,
                    $"{directory} exists but Meridian cannot list it, so it cannot tell whether it is empty or already holds data."));
                return;
            }

            if (listing.Count == 0)
            {
                findings.Add(Finding("proposed-location", SetupDataRootFindingSeverity.Info, $"{directory} exists and is empty."));
            }
            else
            {
                findings.Add(Finding("proposed-contents", SetupDataRootFindingSeverity.Attention,
                    $"{directory} already contains {Describe(listing)}. After the restart Meridian reads and writes there as it finds it, "
                    + "including any setup progress, workspaces, or records another installation left. Nothing in it is replaced by setup.",
                    listing.Take(MaxListedEntries).ToArray()));
            }
        }
        else
        {
            var ancestor = NearestExistingAncestor(directory);
            if (ancestor is null)
            {
                findings.Add(Finding("proposed-location", SetupDataRootFindingSeverity.Blocking,
                    $"No accessible parent directory was found for {directory}. Check for a file in the proposed path."));
                return;
            }

            measured = ancestor;
            findings.Add(Finding("proposed-location", SetupDataRootFindingSeverity.Attention,
                $"{directory} does not exist. Setup does not create it. Create it before restarting: the host reports a missing data directory as failing and stops accepting work until it exists."));
        }

        var free = SafeFreeBytes(measured);
        if (free is null)
        {
            findings.Add(Finding("free-space", SetupDataRootFindingSeverity.Attention,
                $"Free space on the drive holding {measured} could not be measured."));
        }
        else if (free.Value < CriticalFreeBytes)
        {
            findings.Add(Finding("free-space", SetupDataRootFindingSeverity.Blocking,
                $"Only {Gib(free.Value)} is free on the drive holding {measured}; the host reports its data directory as degraded below 2 GiB."));
        }
        else
        {
            findings.Add(Finding("free-space", SetupDataRootFindingSeverity.Info, $"{Gib(free.Value)} is free on the drive holding {measured}."));
        }
    }

    private static void InspectOverlap(string proposed, string current, List<SetupDataRootFindingDto> findings)
    {
        if (IsInside(proposed, current))
        {
            findings.Add(Finding("overlap", SetupDataRootFindingSeverity.Attention,
                $"{proposed} is inside the current data directory {current}. Its contents would then also appear inside the old directory if you copy or archive it."));
        }
        else if (IsInside(current, proposed))
        {
            findings.Add(Finding("overlap", SetupDataRootFindingSeverity.Attention,
                $"The current data directory {current} is inside {proposed}. The old data would sit in a subdirectory of the new one, where Meridian does not look for it."));
        }
    }

    private static void InspectExistingData(string current, List<SetupDataRootFindingDto> findings)
    {
        if (!Directory.Exists(current))
            return;

        var listing = ListTopLevel(current);
        if (listing is null)
        {
            findings.Add(Finding("existing-data", SetupDataRootFindingSeverity.Attention,
                $"Meridian cannot list the current data directory {current}, so it cannot tell what would stay behind there."));
            return;
        }

        if (listing.Count == 0)
            return;

        findings.Add(Finding("existing-data", SetupDataRootFindingSeverity.Attention,
            $"{current} holds {Describe(listing)}. Changing the data directory does not move them. After the restart they are not visible to Meridian, "
            + "including collected market data, workspaces, first-run choices, and Setup Assistant progress, until you copy them to the new directory yourself.",
            listing.Take(MaxListedEntries).ToArray()));
    }

    private static IReadOnlyList<string>? ListTopLevel(string directory)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(directory)
                .Select(Path.GetFileName)
                .OfType<string>()
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Describe(IReadOnlyList<string> listing) =>
        listing.Count == 1 ? "1 item" : $"{listing.Count} items";

    /// <summary>The first ancestor of <paramref name="directory"/> that is a file, if any.</summary>
    private static string? FileAncestor(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        while (!string.IsNullOrEmpty(parent))
        {
            if (File.Exists(parent))
                return parent;
            if (Directory.Exists(parent))
                return null;
            parent = Path.GetDirectoryName(parent);
        }

        return null;
    }

    private static string? NearestExistingAncestor(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        while (!string.IsNullOrEmpty(parent))
        {
            if (File.Exists(parent))
                return null;
            if (Directory.Exists(parent))
                return parent;
            parent = Path.GetDirectoryName(parent);
        }

        return null;
    }

    private long? SafeFreeBytes(string path)
    {
        try
        {
            return _freeBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private string? SafeEffective()
    {
        try
        {
            return _effectiveDataRoot();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private SetupDataRootPreviewDto Unreadable(string? proposed, Exception ex) =>
        new(_time.GetUtcNow(), string.Empty, string.Empty, TryFullPath(SafeEffective()), proposed?.Trim() ?? string.Empty, null,
            SetupDataRootPreviewStatus.Rejected,
            "The host configuration could not be read, so the data directory cannot be changed from setup.",
            [Finding("configuration", SetupDataRootFindingSeverity.Blocking,
                $"Reading {_configStore.ConfigPath} failed ({ex.GetType().Name}). Repair the file first; setup never replaces it with defaults.")],
            SetupAssistantPlanner.CapabilitiesRequiring("data-root"),
            RequiresHostRestart: true);

    private static SetupDataRootFindingDto Finding(string id, SetupDataRootFindingSeverity severity, string detail, IReadOnlyList<string>? items = null) =>
        new(id, severity, detail, items ?? []);

    internal static bool SamePath(string left, string right) =>
        string.Equals(Trim(left), Trim(right), PathComparison);

    private static bool IsInside(string candidate, string container)
    {
        var parent = Trim(container) + Path.DirectorySeparatorChar;
        return Trim(candidate).StartsWith(parent, PathComparison);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Trim(string path) => Path.TrimEndingDirectorySeparator(path);

    private static string FullPath(string path) => Path.GetFullPath(path);

    private static string? TryFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string Gib(long bytes) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (1024d * 1024d * 1024d):0.0} GiB");

    /// <summary>Same measurement as the host's data-root readiness check.</summary>
    private static long? AvailableFreeBytes(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var target = OperatingSystem.IsWindows() ? Path.GetPathRoot(fullPath) : fullPath;
        if (string.IsNullOrEmpty(target))
            return null;
        var drive = new DriveInfo(target);
        return drive.IsReady ? drive.AvailableFreeSpace : null;
    }
}
