using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Storage.Archival;

namespace Meridian.Ui.Services.Services.PanelWorkspaces;

/// <param name="Content">The exact text that was saved, including text a newer version wrote.</param>
public sealed record SavedPanelWorkspace(string Id, string Name, string Content);

/// <param name="BaseContent">The saved text the edits started from; null when it was never saved.</param>
public sealed record PanelWorkspaceDraft(string Id, string Content, string? BaseContent);

public enum PanelWorkspaceSaveOutcome
{
    Saved,

    /// <summary>The saved copy is not the one this edit started from. Nothing was written.</summary>
    ChangedElsewhere,
    LimitReached,
    TooLarge,
    StorageUnavailable
}

public enum PanelWorkspaceSyncMode
{
    Synced,
    Offline,

    /// <summary>The reachable host, or the signed-in operator, is not the one these workspaces belong to.</summary>
    HostChanged,
    Unavailable
}

/// <param name="Notices">What happened to workspaces that changed in two places.</param>
public sealed record PanelWorkspaceSyncStatus(PanelWorkspaceSyncMode Mode, IReadOnlyList<string> Notices);

/// <summary>
/// Saved panel workspaces and unsaved drafts on this computer, exchanged with the host under the
/// personal workspace rules of ADR-037: local first, revision-checked, bound to one installation and
/// operator, and never overwriting. A workspace that changed in two places is kept as two.
/// </summary>
public sealed class PanelWorkspaceStore
{
    public const int MaxSaved = 40;
    private const int MaxDrafts = 8;
    private const int MaxNotices = 20;
    private const int SupportedProtocolVersion = 1;
    private const string CopySuffix = " (conflict copy)";

    private readonly string _path;
    private readonly IPanelWorkspaceHost _host;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private StoreState? _state;

    public PanelWorkspaceStore(IPanelWorkspaceHost host, string? path = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meridian", "panel-workspaces.json");
    }

    public static string NewWorkspaceId() => $"workspace-{Guid.NewGuid():D}";

    public Task<IReadOnlyList<SavedPanelWorkspace>> ListAsync(CancellationToken ct = default)
        => ReadAsync<IReadOnlyList<SavedPanelWorkspace>>(static state =>
            [.. state.Entries.Where(static entry => entry.Content is not null).Select(static entry => new SavedPanelWorkspace(entry.Id, entry.Name, entry.Content!))], ct);

    public Task<IReadOnlyList<PanelWorkspaceDraft>> ListDraftsAsync(CancellationToken ct = default)
        => ReadAsync<IReadOnlyList<PanelWorkspaceDraft>>(static state => [.. state.Drafts], ct);

    /// <summary>
    /// Saves a workspace. Refuses when the saved copy is not the one this edit started from, so a
    /// change synced in from another device is never replaced without the user deciding to.
    /// </summary>
    public Task<PanelWorkspaceSaveOutcome> SaveAsync(
        PanelWorkspaceDocument document, string? baseContent, bool replace = false, CancellationToken ct = default)
    {
        var content = PanelWorkspaceCodec.Encode(document);
        if (content.Length > PanelWorkspaceCodec.MaxContentLength)
            return Task.FromResult(PanelWorkspaceSaveOutcome.TooLarge);
        return UpdateAsync(state =>
        {
            var existing = state.Entries.FirstOrDefault(entry => entry.Id == document.WorkspaceId);
            if (!replace && existing?.Content != baseContent)
                return PanelWorkspaceSaveOutcome.ChangedElsewhere;
            if (existing?.Content is null && state.Entries.Count(static entry => entry.Content is not null) >= MaxSaved)
                return PanelWorkspaceSaveOutcome.LimitReached;
            if (existing is null)
                state.Entries.Insert(0, existing = new StoredEntry { Id = document.WorkspaceId });
            existing.Name = document.Name;
            existing.Content = content;
            state.Drafts.RemoveAll(draft => draft.Id == document.WorkspaceId);
            return PanelWorkspaceSaveOutcome.Saved;
        }, static () => PanelWorkspaceSaveOutcome.StorageUnavailable, ct);
    }

    public Task DeleteAsync(string id, CancellationToken ct = default) => UpdateAsync(state =>
    {
        state.Drafts.RemoveAll(draft => draft.Id == id);
        if (state.Entries.FirstOrDefault(entry => entry.Id == id) is { } entry)
        {
            // The host has to be told about a workspace it holds, or may hold.
            entry.Content = null;
            if (entry is { Revision: 0, Attempt: null })
                state.Entries.Remove(entry);
        }
        return true;
    }, static () => false, ct);

    /// <summary>Keeps unsaved edits. False when this computer refused to store them.</summary>
    public Task<bool> WriteDraftAsync(PanelWorkspaceDraft draft, CancellationToken ct = default) => UpdateAsync(state =>
    {
        state.Drafts.RemoveAll(entry => entry.Id == draft.Id);
        state.Drafts.Insert(0, draft);
        if (state.Drafts.Count > MaxDrafts)
            state.Drafts.RemoveRange(MaxDrafts, state.Drafts.Count - MaxDrafts);
        return true;
    }, static () => false, ct);

    public Task DiscardDraftAsync(string id, CancellationToken ct = default)
        => UpdateAsync(state => state.Drafts.RemoveAll(draft => draft.Id == id) >= 0, static () => false, ct);

    public Task DismissNoticesAsync(CancellationToken ct = default) => UpdateAsync(state =>
    {
        state.Notices.Clear();
        return true;
    }, static () => false, ct);

    // --- Host exchange -----------------------------------------------------------------------

    /// <param name="useThisHost">
    /// Binds the workspaces to the host and operator that answer, when they differ from before. Only
    /// pass true after the user chose it.
    /// </param>
    public async Task<PanelWorkspaceSyncStatus> SyncAsync(bool useThisHost = false, CancellationToken ct = default)
    {
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var mode = await ExchangeAsync(useThisHost, ct).ConfigureAwait(false);
            return new(mode, await ReadAsync<IReadOnlyList<string>>(static state => [.. state.Notices], ct).ConfigureAwait(false));
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<PanelWorkspaceSyncMode> ExchangeAsync(bool useThisHost, CancellationToken ct)
    {
        var identity = await _host.GetIdentityAsync(ct).ConfigureAwait(false);
        if (!identity.Success || identity.Data is not { } host)
            return identity.StatusCode is 401 or 403 or 404 or 501 ? PanelWorkspaceSyncMode.Unavailable : PanelWorkspaceSyncMode.Offline;
        if (host.WorkspaceSyncProtocolVersion != SupportedProtocolVersion || host.OperatorWorkspaceFingerprint is not { } operatorKey)
            return PanelWorkspaceSyncMode.Unavailable;

        var bound = await UpdateAsync(state =>
        {
            // A reclassified host is treated as a different one until the user confirms it.
            var sameEnvironment = state.Environment is null || state.Environment == host.EnvironmentClassification;
            if (state.InstallationId == host.InstallationId && state.OperatorKey == operatorKey && sameEnvironment)
            {
                state.Environment = host.EnvironmentClassification;
                return true;
            }
            if (state.InstallationId is not null && !useThisHost)
                return false;
            state.InstallationId = host.InstallationId;
            state.OperatorKey = operatorKey;
            state.Environment = host.EnvironmentClassification;
            // Another host's revisions mean nothing here. Local deletions belonged to the old host.
            state.Entries.RemoveAll(static entry => entry.Content is null);
            foreach (var entry in state.Entries)
                entry.Forget();
            return true;
        }, static () => false, ct).ConfigureAwait(false);
        if (!bound)
            return PanelWorkspaceSyncMode.HostChanged;

        var listing = await _host.ListAsync(ct).ConfigureAwait(false);
        if (listing.StatusCode is 401 or 403 or 501)
            return PanelWorkspaceSyncMode.Unavailable;
        if (!listing.Success || listing.Data is not { } snapshot || snapshot.InstallationId != host.InstallationId)
            return PanelWorkspaceSyncMode.Offline;
        // Someone else signed in after the identity was read. Their workspaces are not this user's.
        if (snapshot.OperatorWorkspaceFingerprint is { } listed && listed != operatorKey)
            return PanelWorkspaceSyncMode.HostChanged;
        await UpdateAsync(state =>
        {
            foreach (var item in snapshot.Items.Where(static item => item.Kind == PersonalWorkspaceItemKinds.PanelWorkspace))
                ApplyPulled(state, item);
            return true;
        }, static () => false, ct).ConfigureAwait(false);

        var ids = await ReadAsync(static state => state.Entries.Where(static entry => entry.HasUnsentChange).Select(static entry => entry.Id).ToList(), ct).ConfigureAwait(false);
        foreach (var id in ids)
        {
            // At most one interrupted change plus one newer edit per pass; anything later waits for the next.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var mode = await PushAsync(id, host.InstallationId, operatorKey, ct).ConfigureAwait(false);
                if (mode is not null)
                    return mode.Value;
            }
        }

        return PanelWorkspaceSyncMode.Synced;
    }

    /// <summary>Sends one item's pending change. Null to carry on with the next.</summary>
    private async Task<PanelWorkspaceSyncMode?> PushAsync(string id, string installationId, string operatorKey, CancellationToken ct)
    {
        // The attempt is stored before it is sent, so a retry after a crash resends the same change.
        var change = await UpdateAsync(state =>
        {
            if (state.Entries.FirstOrDefault(entry => entry.Id == id) is not { HasUnsentChange: true } entry)
                return null;
            return entry.Attempt ??= new StoredAttempt(Guid.NewGuid().ToString("D"), entry.Revision, entry.Name, entry.Content);
        }, static () => null, ct).ConfigureAwait(false);
        if (change is null)
            return null;

        var response = await _host.PutAsync(id, new(
            change.ChangeId,
            PersonalWorkspaceItemKinds.PanelWorkspace,
            change.BaseRevision,
            Deleted: change.Content is null,
            change.Content is null ? null : change.Name,
            change.Content,
            DeviceId: null,
            installationId,
            operatorKey), ct).ConfigureAwait(false);

        if (response is { Success: true, Data: { } result })
        {
            if (result.Outcome is PersonalWorkspaceChangeOutcomes.WrongInstallation or PersonalWorkspaceChangeOutcomes.WrongOperator)
                return PanelWorkspaceSyncMode.HostChanged;
            await UpdateAsync(state =>
            {
                if (state.Entries.FirstOrDefault(entry => entry.Id == id) is { } entry)
                    ApplyResult(state, entry, change, result);
                return true;
            }, static () => false, ct).ConfigureAwait(false);
            return null;
        }

        if (response.StatusCode is 401 or 403 or 501)
            return PanelWorkspaceSyncMode.Unavailable;
        if (response.StatusCode != 400)
            return PanelWorkspaceSyncMode.Offline;
        await UpdateAsync(state =>
        {
            if (state.Entries.FirstOrDefault(entry => entry.Id == id) is { } entry)
            {
                entry.Attempt = null;
                entry.Refused = change.Content;
                AddNotice(state, $"The host did not accept {change.Name}. It is still saved on this computer.");
                if (change.Content is null)
                    state.Entries.Remove(entry);
            }
            return true;
        }, static () => false, ct).ConfigureAwait(false);
        return null;
    }

    private static void ApplyPulled(StoreState state, PersonalWorkspaceItemDto item)
    {
        var entry = state.Entries.FirstOrDefault(candidate => candidate.Id == item.ItemId);
        if (entry is null)
        {
            if (item is { Deleted: false, Name: not null, Content: not null })
            {
                entry = new StoredEntry { Id = item.ItemId, Name = item.Name, Content = item.Content };
                entry.Accept(item);
                state.Entries.Add(entry);
            }
            return;
        }

        if (item.Revision == entry.Revision)
            return;
        // A change that landed without its acknowledgment shows up here as the host's own version.
        var landed = entry.Attempt is { } attempt && Same(item, attempt.Name, attempt.Content);
        Reconcile(state, entry, item, landed ? entry.Attempt!.Name : entry.SyncedName, landed ? entry.Attempt!.Content : entry.SyncedContent);
    }

    private static void ApplyResult(StoreState state, StoredEntry entry, StoredAttempt attempt, PersonalWorkspaceChangeResultDto result)
    {
        if (result.Item is not { } item)
        {
            // The host no longer knows the item, so the next pass creates it again.
            entry.Forget();
            if (entry.Content is null)
                state.Entries.Remove(entry);
            return;
        }

        var accepted = result.Outcome != PersonalWorkspaceChangeOutcomes.Conflict;
        Reconcile(state, entry, item, accepted ? attempt.Name : entry.SyncedName, accepted ? attempt.Content : entry.SyncedContent);
    }

    /// <summary>
    /// Settles the host's version against the local one. <paramref name="baseName"/> and
    /// <paramref name="baseContent"/> are the version both sides last had in common.
    /// </summary>
    private static void Reconcile(StoreState state, StoredEntry entry, PersonalWorkspaceItemDto item, string? baseName, string? baseContent)
    {
        var unchangedHere = entry.Content == baseContent && (entry.Content is null || entry.Name == baseName);
        if (Same(item, entry.Name, entry.Content) || unchangedHere)
        {
            Take(state, entry, item);
            return;
        }

        if (Same(item, baseName, baseContent))
        {
            // The host has our earlier change; the newer local edit is still to be sent.
            entry.Accept(item);
            return;
        }

        if (entry.Content is null)
        {
            AddNotice(state, $"{item.Name} changed on another device after you deleted it here, so it was kept.");
        }
        else
        {
            var name = entry.Name.Length > PanelWorkspaceCodec.MaxNameLength - CopySuffix.Length
                ? entry.Name[..(PanelWorkspaceCodec.MaxNameLength - CopySuffix.Length)].TrimEnd()
                : entry.Name;
            state.Entries.Insert(state.Entries.IndexOf(entry), new StoredEntry { Id = NewWorkspaceId(), Name = name + CopySuffix, Content = entry.Content });
            AddNotice(state, item.Deleted
                ? $"{entry.Name} was deleted on another device. Your version is kept as a conflict copy."
                : $"{entry.Name} also changed on another device. Your version is kept as a conflict copy.");
        }
        Take(state, entry, item);
    }

    private static void Take(StoreState state, StoredEntry entry, PersonalWorkspaceItemDto item)
    {
        if (item.Deleted || item.Name is null || item.Content is null)
        {
            state.Entries.Remove(entry);
            return;
        }

        entry.Name = item.Name;
        entry.Content = item.Content;
        entry.Accept(item);
    }

    private static bool Same(PersonalWorkspaceItemDto item, string? name, string? content)
        => item.Deleted ? content is null : content is not null && item.Content == content && item.Name == name;

    private static void AddNotice(StoreState state, string notice)
    {
        state.Notices.Insert(0, notice);
        if (state.Notices.Count > MaxNotices)
            state.Notices.RemoveRange(MaxNotices, state.Notices.Count - MaxNotices);
    }

    // --- File -----------------------------------------------------------------------------------

    private async Task<T> ReadAsync<T>(Func<StoreState, T> read, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return read(await LoadAsync(ct).ConfigureAwait(false));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> UpdateAsync<T>(Func<StoreState, T> update, Func<T> whenNotStored, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(ct).ConfigureAwait(false);
            var before = JsonSerializer.Serialize(state, PanelWorkspaceStoreJsonContext.Default.StoreState);
            var result = update(state);
            var after = JsonSerializer.Serialize(state, PanelWorkspaceStoreJsonContext.Default.StoreState);
            if (after == before)
                return result;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                await AtomicFileWriter.WriteAsync(_path, after, ct).ConfigureAwait(false);
                return result;
            }
            catch (Exception ex)
            {
                // What could not be stored must not look saved, or be sent to the host.
                _state = JsonSerializer.Deserialize(before, PanelWorkspaceStoreJsonContext.Default.StoreState);
                if (ex is not (IOException or UnauthorizedAccessException))
                    throw;
                LoggingService.Instance.LogError("Panel workspaces could not be stored on this computer.", ex);
                return whenNotStored();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StoreState> LoadAsync(CancellationToken ct)
    {
        if (_state is not null)
            return _state;
        if (!File.Exists(_path))
            return _state = new StoreState();
        var json = await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false);
        try
        {
            return _state = JsonSerializer.Deserialize(json, PanelWorkspaceStoreJsonContext.Default.StoreState) ?? new StoreState();
        }
        catch (JsonException ex)
        {
            // Kept beside the new file rather than overwritten, so nothing readable in it is lost.
            var kept = $"{_path}.unreadable-{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Copy(_path, kept, overwrite: true);
            LoggingService.Instance.LogError("The saved panel workspaces file could not be read. A copy was kept beside it.", ex);
            _state = new StoreState();
            AddNotice(_state, "Workspaces saved on this computer could not be read. A copy of the file was kept.");
            return _state;
        }
    }
}

internal sealed class StoreState
{
    public string? InstallationId { get; set; }
    public string? OperatorKey { get; set; }
    public string? Environment { get; set; }
    public List<StoredEntry> Entries { get; set; } = [];
    public List<PanelWorkspaceDraft> Drafts { get; set; } = [];
    public List<string> Notices { get; set; } = [];
}

/// <summary>A change that was sent, or is about to be. A retry resends it unchanged.</summary>
internal sealed record StoredAttempt(string ChangeId, long BaseRevision, string Name, string? Content);

internal sealed class StoredEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>Null once deleted here and still to be reported to the host.</summary>
    public string? Content { get; set; }

    /// <summary>Host revision last seen; zero when the host does not have it.</summary>
    public long Revision { get; set; }
    public string? SyncedName { get; set; }
    public string? SyncedContent { get; set; }
    public StoredAttempt? Attempt { get; set; }

    /// <summary>Content the host refused as invalid. It is not sent again until it changes.</summary>
    public string? Refused { get; set; }

    [JsonIgnore]
    public bool HasUnsentChange => Attempt is not null
        || (Content is null ? Revision > 0 : (Content != SyncedContent || Name != SyncedName) && Content != Refused);

    public void Accept(PersonalWorkspaceItemDto item)
    {
        Revision = item.Revision;
        SyncedName = item.Name;
        SyncedContent = item.Content;
        Attempt = null;
        Refused = null;
    }

    public void Forget()
    {
        Revision = 0;
        SyncedName = null;
        SyncedContent = null;
        Attempt = null;
        Refused = null;
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StoreState))]
internal sealed partial class PanelWorkspaceStoreJsonContext : JsonSerializerContext;
