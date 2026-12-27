using Meridian.Contracts.Workstation.PanelWorkspaces;

namespace Meridian.Ui.Services.Services.PanelWorkspaces;

/// <summary>A saved workspace that needs a decision before any of its panels load.</summary>
/// <param name="OtherAccounts">Saved accounts that are not the one selected in the workstation.</param>
public sealed record PanelWorkspaceReview(
    PanelWorkspaceDocument Document,
    string? BaseContent,
    IReadOnlyList<PanelWorkspaceIssue> Issues,
    IReadOnlyList<string> OtherAccounts);

public sealed record PanelWorkspaceRefusal(string Name, string Message);

/// <summary>
/// The workspace a desktop page has open: its document, saved copy, draft, and the identities found
/// to be gone. Mirrors the browser's <c>use-panel-workspace.ts</c>. Methods are called, and
/// <see cref="Changed"/> is raised, on the caller's own context.
/// </summary>
public sealed class PanelWorkspaceSession(PanelWorkspaceStore store)
{
    private readonly PanelWorkspaceStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly HashSet<string> _stale = [];
    private Task _draftWrites = Task.CompletedTask;
    private string? _baseContent;
    private string? _cleanContent;

    public event EventHandler? Changed;

    public IReadOnlyList<SavedPanelWorkspace> Saved { get; private set; } = [];

    public IReadOnlyList<PanelWorkspaceDraft> Drafts { get; private set; } = [];

    public PanelWorkspaceDocument? Document { get; private set; }

    public PanelWorkspaceReview? Review { get; private set; }

    public PanelWorkspaceRefusal? Refusal { get; private set; }

    public PanelWorkspaceSyncStatus? SyncStatus { get; private set; }

    /// <summary>True when this computer refused to store the draft, so unsaved work would not survive a restart.</summary>
    public bool DraftAtRisk { get; private set; }

    public IReadOnlySet<string> StaleIdentities => _stale;

    public bool IsDirty => Document is not null && PanelWorkspaceCodec.Encode(Document) != _cleanContent;

    public bool IsNeverSaved => Document is { } document && Saved.All(entry => entry.Id != document.WorkspaceId);

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await ReadListsAsync(ct);
        RaiseChanged();
    }

    public async Task SyncAsync(bool useThisHost = false, CancellationToken ct = default)
    {
        SyncStatus = await _store.SyncAsync(useThisHost, ct);
        await RefreshAsync(ct);
    }

    public async Task DismissNoticesAsync(CancellationToken ct = default)
    {
        await _store.DismissNoticesAsync(ct);
        if (SyncStatus is { } status)
            SyncStatus = status with { Notices = [] };
        RaiseChanged();
    }

    /// <summary>
    /// Opens a saved workspace or its draft. Anything that would change what the user sees, or that
    /// names another account, is put to them first.
    /// </summary>
    public async Task OpenAsync(string id, string? shellAccountId, CancellationToken ct = default)
    {
        await _draftWrites;
        await ReadListsAsync(ct);
        Clear();
        var entry = Saved.FirstOrDefault(candidate => candidate.Id == id);
        var draft = Drafts.FirstOrDefault(candidate => candidate.Id == id);
        if (draft is not null && draft.Content == entry?.Content)
            draft = null;
        if (entry is null && draft is null)
        {
            Refuse("Workspace", "This workspace is not saved on this computer. It may have been deleted, or it has not synced yet.");
            return;
        }

        var decoded = draft is null ? Decode(id, entry!.Content, entry.Name) : Decode(id, draft.Content);
        if (decoded.Document is not { } document)
        {
            Refuse(entry?.Name ?? "Workspace", decoded.Issues.Count > 0 ? decoded.Issues[0].Message : "This workspace could not be opened.");
            return;
        }

        // The saved text a draft came from, so saving still notices a newer copy from another device.
        var baseContent = draft is null ? entry!.Content : draft.BaseContent;
        var otherAccounts = string.IsNullOrEmpty(shellAccountId)
            ? []
            : ScopesOf(document).Select(static scope => scope.Find(PanelContextDimensions.Account))
                .Where(account => account?.Id is { } saved && !saved.Equals(shellAccountId, StringComparison.OrdinalIgnoreCase))
                .Select(static account => account!.Label ?? account.Id!).Distinct().ToArray();
        if (decoded.Issues.Count > 0 || otherAccounts.Length > 0)
            Review = new(document, baseContent, decoded.Issues, otherAccounts);
        else
            Enter(document, baseContent);
        RaiseChanged();
    }

    /// <param name="withoutAccount">Opens with no account anywhere, so panels that need one ask for it.</param>
    public void AcceptReview(bool withoutAccount)
    {
        if (Review is not { } review)
            return;
        var document = review.Document;
        if (withoutAccount)
        {
            const string account = PanelContextDimensions.Account;
            document = PanelWorkspaceEditor.SetContext(document, PanelContextTarget.Workspace, account, null);
            foreach (var group in document.Groups)
                document = PanelWorkspaceEditor.SetContext(document, PanelContextTarget.Group(group.Id), account, null);
            foreach (var panel in document.Panels)
                document = PanelWorkspaceEditor.SetContext(document, PanelContextTarget.Panel(panel.Id), account, null);
        }

        Enter(document, review.BaseContent);
        KeepDraft();
        RaiseChanged();
    }

    public void Create(string? templateId)
    {
        var template = PanelWorkspaceCatalog.Current.FindTemplate(templateId);
        Enter(PanelWorkspaceEditor.Create(PanelWorkspaceStore.NewWorkspaceId(), template?.Name ?? "New workspace", template), null);
        KeepDraft();
        RaiseChanged();
    }

    public void Close()
    {
        Clear();
        RaiseChanged();
    }

    /// <summary>Applies a change and keeps it as a draft, so a crash loses nothing that was not saved.</summary>
    public void Edit(Func<PanelWorkspaceDocument, PanelWorkspaceDocument> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Document is not { } current || change(current) is not { } next || ReferenceEquals(next, current))
            return;
        Document = next;
        KeepDraft();
        RaiseChanged();
    }

    public void ReportStale(string key)
    {
        if (_stale.Add(key))
            RaiseChanged();
    }

    public async Task<PanelWorkspaceSaveOutcome> SaveAsync(bool replace = false, CancellationToken ct = default)
        => Document is { } document ? await SaveAsync(document, document, _baseContent, replace, ct) : PanelWorkspaceSaveOutcome.StorageUnavailable;

    /// <summary>Saves the edits as a new workspace and puts the original back to its saved state.</summary>
    public async Task<PanelWorkspaceSaveOutcome> SaveCopyAsync(string name, CancellationToken ct = default)
    {
        if (Document is not { } original)
            return PanelWorkspaceSaveOutcome.StorageUnavailable;
        var outcome = await SaveAsync(original, original with { WorkspaceId = PanelWorkspaceStore.NewWorkspaceId(), Name = name }, null, false, ct);
        if (outcome == PanelWorkspaceSaveOutcome.Saved)
        {
            await _store.DiscardDraftAsync(original.WorkspaceId, ct);
            await RefreshAsync(ct);
        }

        return outcome;
    }

    /// <summary>Drops unsaved edits. A workspace that was never saved closes. Another account is confirmed, as on opening.</summary>
    public async Task RevertAsync(string? shellAccountId, CancellationToken ct = default)
    {
        if (Document is not { } document)
            return;
        await _draftWrites;
        await _store.DiscardDraftAsync(document.WorkspaceId, ct);
        await ReadListsAsync(ct);
        if (Saved.Any(entry => entry.Id == document.WorkspaceId))
            await OpenAsync(document.WorkspaceId, shellAccountId, ct);
        else
            Close();
    }

    public async Task RemoveAsync(string id, CancellationToken ct = default)
    {
        await _draftWrites;
        await _store.DeleteAsync(id, ct);
        if (Document?.WorkspaceId == id)
            Clear();
        await RefreshAsync(ct);
    }

    /// <summary>Completes once every edit so far has been written to disk.</summary>
    public Task FlushAsync() => _draftWrites;

    /// <param name="editing">The open document when the user asked to save. It differs from <paramref name="document"/> for a copy.</param>
    private async Task<PanelWorkspaceSaveOutcome> SaveAsync(PanelWorkspaceDocument editing, PanelWorkspaceDocument document, string? baseContent, bool replace, CancellationToken ct)
    {
        await _draftWrites;
        var outcome = await _store.SaveAsync(document, baseContent, replace, ct);
        if (outcome != PanelWorkspaceSaveOutcome.Saved)
            return outcome;
        if (Document is not { } open || open.WorkspaceId != editing.WorkspaceId)
        {
            // The user moved on while the file was written. What is open now is a different workspace.
            await RefreshAsync(ct);
            return outcome;
        }

        var content = PanelWorkspaceCodec.Encode(document);
        _baseContent = content;
        _cleanContent = content;
        // An edit made since the user asked to save stays open, and stays unsaved.
        Document = ReferenceEquals(open, editing) ? document : open with { WorkspaceId = document.WorkspaceId, Name = document.Name };
        KeepDraft();
        await _draftWrites;
        await RefreshAsync(ct);
        return outcome;
    }

    private void Enter(PanelWorkspaceDocument document, string? baseContent)
    {
        Clear();
        Document = document;
        _baseContent = baseContent;
        var savedName = Saved.FirstOrDefault(entry => entry.Id == document.WorkspaceId)?.Name;
        // Null when the saved copy needed repair, so the repair itself counts as an unsaved change.
        _cleanContent = baseContent is not null && Decode(document.WorkspaceId, baseContent, savedName) is { Document: { } clean, Status: not PanelWorkspaceDecodeStatus.Recovered }
            ? PanelWorkspaceCodec.Encode(clean)
            : null;
    }

    private void Clear()
    {
        Document = null;
        Review = null;
        Refusal = null;
        _baseContent = null;
        _cleanContent = null;
        _stale.Clear();
    }

    private void Refuse(string name, string message)
    {
        Refusal = new(name, message);
        RaiseChanged();
    }

    /// <summary>The list decides which workspace this is and what it is called; a conflict copy keeps its original text.</summary>
    private static DecodedPanelWorkspace Decode(string id, string content, string? name = null)
    {
        var decoded = PanelWorkspaceCodec.Decode(content);
        return decoded.Document is { } document
            ? decoded with { Document = document with { WorkspaceId = id, Name = name ?? document.Name } }
            : decoded;
    }

    private static IEnumerable<PanelContextScope> ScopesOf(PanelWorkspaceDocument document)
        => [document.Context, .. document.Groups.Select(static group => group.Context), .. document.Panels.Select(static panel => panel.Overrides)];

    private void KeepDraft()
    {
        if (Document is not { } document)
            return;
        var draft = IsDirty ? new PanelWorkspaceDraft(document.WorkspaceId, PanelWorkspaceCodec.Encode(document), _baseContent) : null;
        _draftWrites = WriteAfterAsync(_draftWrites, document.WorkspaceId, draft);
    }

    private async Task WriteAfterAsync(Task previous, string id, PanelWorkspaceDraft? draft)
    {
        await previous;
        var kept = true;
        if (draft is null)
            await _store.DiscardDraftAsync(id);
        else
            kept = await _store.WriteDraftAsync(draft);
        if (DraftAtRisk == !kept)
            return;
        DraftAtRisk = !kept;
        RaiseChanged();
    }

    private async Task ReadListsAsync(CancellationToken ct)
    {
        Saved = await _store.ListAsync(ct);
        Drafts = await _store.ListDraftsAsync(ct);
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
