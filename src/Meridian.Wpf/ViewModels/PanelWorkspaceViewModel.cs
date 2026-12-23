using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

public sealed record PanelTemplateCard(string? Id, string Name, string Description, string Panels);

/// <summary>A saved workspace, or one that was never saved, in the list the page opens on.</summary>
public sealed class PanelWorkspaceListItem(string id, string name, string state) : BindableBase
{
    private bool _confirmingDelete;

    public string Id { get; } = id;

    public string Name { get; } = name;

    public string State { get; } = state;

    public bool ConfirmingDelete { get => _confirmingDelete; set => SetProperty(ref _confirmingDelete, value); }
}

/// <summary>
/// Desktop panel workspaces over the shared registry, document and context rules. The view model
/// holds no layout-control types: the dock host shows <see cref="VisibleArrangement"/> and reports back
/// through <see cref="ApplyArrangement"/>.
/// </summary>
public sealed partial class PanelWorkspaceViewModel : BindableBase, IPanelWorkspaceOwner, ICommandContextProvider, IDisposable
{
    /// <summary>Everything a view reads from the session. An open task is left out, so a sync cannot disturb it.</summary>
    private static readonly string[] SessionProperties =
    [
        nameof(Document), nameof(VisibleArrangement), nameof(IsOpen), nameof(IsReview), nameof(IsHome), nameof(IsEmpty), nameof(Workspaces),
        nameof(HasNoWorkspaces), nameof(RefusalText), nameof(SyncText), nameof(CanUseThisHost), nameof(CanRetrySync), nameof(SyncNotices),
        nameof(ReviewTitle), nameof(ReviewHasOtherAccounts), nameof(ReviewAccountText), nameof(ReviewIssuesText), nameof(ReviewOpenLabel),
        nameof(WorkspaceName), nameof(IsDirty), nameof(HasTemplate), nameof(RevertLabel), nameof(DraftRiskText), nameof(WorkspaceContextText),
        nameof(IsInspectorOpen), nameof(InspectorTitle), nameof(InspectorText)
    ];

    private readonly PanelWorkspaceSession _session;
    private readonly PanelContentLoader _loader;
    private readonly Func<string?> _shellAccountId;
    private readonly Func<string, object?, bool> _navigate;
    private readonly CommandPaletteService _palette;
    private readonly Dictionary<string, PanelWorkspacePanelViewModel> _panels = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private PanelWorkspaceDocument? _undo;
    private string _announcement = string.Empty;
    private string _notice = string.Empty;
    private bool _changedElsewhere;
    private bool _isSyncing;
    private string? _focusedPanelId;

    public PanelWorkspaceViewModel(
        PanelWorkspaceStore store,
        PanelContentLoader loader,
        Func<string?> shellAccountId,
        Func<string, object?, bool> navigate,
        CommandPaletteService palette)
    {
        _session = new PanelWorkspaceSession(store);
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _shellAccountId = shellAccountId ?? throw new ArgumentNullException(nameof(shellAccountId));
        _navigate = navigate ?? throw new ArgumentNullException(nameof(navigate));
        _palette = palette ?? throw new ArgumentNullException(nameof(palette));
        _session.Changed += OnSessionChanged;
        InitializeCommands();
    }

    /// <summary>Raised when the panels on screen, or their order, may have changed.</summary>
    public event EventHandler? ArrangementChanged;

    public DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    public PanelWorkspaceDocument? Document => _session.Document;

    /// <summary>What the dock host should show: every panel, docked or in its own window, or only the maximized one.</summary>
    public PanelArrangement VisibleArrangement => Document switch
    {
        { MaximizedPanelId: { } maximized } => new(new PanelTabsNode("maximized", [maximized], maximized), []),
        { } document => PanelWorkspaceEditor.ArrangementOf(document),
        _ => new(null, [])
    };

    public IReadOnlyDictionary<string, PanelWorkspacePanelViewModel> Panels => _panels;

    // --- Which part of the page shows ---------------------------------------------------

    public bool IsOpen => Document is not null;

    public bool IsReview => _session.Review is not null;

    public bool IsHome => !IsOpen && !IsReview;

    public bool IsEmpty => Document is { Panels.Count: 0 };

    // --- Start page -----------------------------------------------------------------------

    public IReadOnlyList<PanelTemplateCard> Templates { get; } =
    [
        .. PanelWorkspaceCatalog.Current.Templates.Select(static template => new PanelTemplateCard(
            template.Id,
            template.Name,
            template.Description,
            string.Join(", ", template.Panels.EnumerateArray().Select(static panel => PanelWorkspaceCatalog.Current.FindPanel(panel.GetProperty("type").GetString())?.Title)))),
        new(null, "Empty workspace", "Add the panels you need one at a time.", string.Empty)
    ];

    public IReadOnlyList<PanelWorkspaceListItem> Workspaces { get; private set; } = [];

    public bool HasNoWorkspaces => Workspaces.Count == 0;

    public string RefusalText => _session.Refusal is { } refusal ? $"{refusal.Name} was not opened. {refusal.Message}" : string.Empty;

    public string SyncText => _isSyncing
        ? "Syncing."
        : _session.SyncStatus?.Mode switch
        {
            null => "Saved on this computer.",
            PanelWorkspaceSyncMode.Synced => "Saved on this computer and on the host.",
            PanelWorkspaceSyncMode.Offline => "Saved on this computer. The host could not be reached, so changes will be sent later.",
            PanelWorkspaceSyncMode.HostChanged => "Saved on this computer. The host or signed-in user has changed, so nothing is being sent.",
            _ => "Saved on this computer. This host does not keep workspaces."
        };

    public bool CanUseThisHost => _session.SyncStatus?.Mode == PanelWorkspaceSyncMode.HostChanged;

    public bool CanRetrySync => _session.SyncStatus?.Mode == PanelWorkspaceSyncMode.Offline;

    public string SyncNotices => string.Join(Environment.NewLine, _session.SyncStatus?.Notices ?? []);

    // --- Check before opening --------------------------------------------------------------

    public string ReviewTitle => _session.Review is { } review ? $"Check {review.Document.Name} before opening" : string.Empty;

    public bool ReviewHasOtherAccounts => _session.Review?.OtherAccounts.Count > 0;

    public string ReviewAccountText => ReviewHasOtherAccounts
        ? $"This workspace was saved with {string.Join(", ", _session.Review!.OtherAccounts)}. The workstation has another account selected. Opening it does not change the workstation's account."
        : string.Empty;

    public string ReviewIssuesText => _session.Review is { Issues.Count: > 0 } review
        ? string.Join(Environment.NewLine,
        [
            "Part of the saved workspace changed while it was being read:",
            .. review.Issues.GroupBy(static issue => issue.Message).Select(static group => group.Count() > 1 ? $"• {group.Key} ({group.Count()} times)" : $"• {group.Key}"),
            "The saved copy stays as it is until you save."
        ])
        : string.Empty;

    public string ReviewOpenLabel => ReviewHasOtherAccounts ? "Open with the saved account" : "Open";

    // --- Open workspace -------------------------------------------------------------------

    public string WorkspaceName => Document?.Name ?? string.Empty;

    public bool IsDirty => _session.IsDirty;

    public bool HasTemplate => PanelWorkspaceCatalog.Current.FindTemplate(Document?.TemplateId) is not null;

    public string RevertLabel => _session.IsNeverSaved ? "Discard this workspace" : "Revert to saved";

    public string DraftRiskText => _session.DraftAtRisk ? "Unsaved changes are not being kept: this computer refused to store them. Save before you leave this page." : string.Empty;

    public string WorkspaceContextText => Document is not { } document
        ? string.Empty
        : string.Join("   ", document.Context.Values.Select(static entry => $"{LabelOf(entry.Key)}: {PanelContextResolver.FormatValue(entry.Value)}")
            .Concat(document.Context.Unresolved.Select(static dimension => $"{LabelOf(dimension)}: choose again")).DefaultIfEmpty("none"));

    /// <summary>Read out by screen readers after each change.</summary>
    public string Announcement { get => _announcement; private set => SetProperty(ref _announcement, value); }

    public string Notice { get => _notice; private set => SetProperty(ref _notice, value); }

    public bool CanUndoReset => _undo is not null;

    public bool ChangedElsewhere { get => _changedElsewhere; private set => SetProperty(ref _changedElsewhere, value); }

    public string? FocusedPanelId
    {
        get => _focusedPanelId;
        private set
        {
            if (!SetProperty(ref _focusedPanelId, value))
                return;
            RaiseInspector();
        }
    }

    public ICommand StartCommand { get; private set; } = null!;

    public ICommand OpenCommand { get; private set; } = null!;

    public ICommand AskDeleteCommand { get; private set; } = null!;

    public ICommand KeepCommand { get; private set; } = null!;

    public ICommand DeleteCommand { get; private set; } = null!;

    public ICommand SyncCommand { get; private set; } = null!;

    public ICommand UseThisHostCommand { get; private set; } = null!;

    public ICommand DismissNoticesCommand { get; private set; } = null!;

    public ICommand AcceptReviewCommand { get; private set; } = null!;

    public ICommand AcceptWithoutAccountCommand { get; private set; } = null!;

    public ICommand GoHomeCommand { get; private set; } = null!;

    public ICommand SaveCommand { get; private set; } = null!;

    public ICommand ReplaceCommand { get; private set; } = null!;

    public ICommand SaveCopyCommand { get; private set; } = null!;

    public ICommand RenameCommand { get; private set; } = null!;

    public ICommand RevertCommand { get; private set; } = null!;

    public ICommand ResetCommand { get; private set; } = null!;

    public ICommand UndoResetCommand { get; private set; } = null!;

    public ICommand DismissNoticeCommand { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _session.RefreshAsync(_lifetime.Token);
        await SyncAsync(false);
    }

    public Task OpenAsync(string id)
    {
        ForgetPanels();
        return _session.OpenAsync(id, _shellAccountId(), _lifetime.Token);
    }

    public void Start(string? templateId)
    {
        ForgetPanels();
        _session.Create(templateId);
        FocusPanel(Document?.Panels.FirstOrDefault()?.Id);
    }

    public async Task SaveAsync(bool replace = false)
    {
        if (_session.IsNeverSaved && !replace)
        {
            BeginName(PanelNamePurpose.FirstSave);
            return;
        }

        Report(await _session.SaveAsync(replace, _lifetime.Token));
    }

    public async Task SyncAsync(bool useThisHost)
    {
        if (_isSyncing)
            return;
        _isSyncing = true;
        RaisePropertyChanged(nameof(SyncText));
        try
        {
            await _session.SyncAsync(useThisHost, _lifetime.Token);
        }
        finally
        {
            _isSyncing = false;
            RaisePropertyChanged(nameof(SyncText));
        }
    }

    public void ResetLayout()
    {
        if (!HasTemplate || Document is not { } before)
            return;
        ForgetPanels();
        Change(PanelWorkspaceEditor.ResetToTemplate, "Layout reset to its template");
        SetUndo(before);
        Notice = "Layout reset to the template. The context you chose is kept.";
        FocusPanel(Document?.Panels.FirstOrDefault()?.Id);
    }

    /// <summary>Completes once every edit so far has been written to disk, also after disposal.</summary>
    internal Task FlushAsync() => _session.FlushAsync();

    public void Dispose()
    {
        _session.Changed -= OnSessionChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
        ForgetPanels();
        CancelOptions();
    }

    // --- Command palette --------------------------------------------------------------------

    public string ContextKey => "PanelWorkspace";

    public IReadOnlyList<CommandEntry> GetContextualCommands()
    {
        if (Document is not { } document)
            return [];
        var entries = new List<CommandEntry>
        {
            Entry("Add a panel to this workspace", document.Name, () => BeginAddPanel()),
            Entry("Save this workspace", document.Name, () => Run(() => SaveAsync())),
            Entry("Set context for this workspace", "Instrument, account, dates and more", () => EditContext(PanelContextDimensions.Instrument, null))
        };
        if (HasTemplate)
            entries.Add(Entry("Reset layout to its template", document.Name, ResetLayout));
        if (FocusedPanelId is { } focused)
        {
            entries.Add(Entry($"{(document.MaximizedPanelId == focused ? "Restore" : "Maximize")} {TitleOf(focused)}", document.Name, () => ToggleMaximized(focused), "Alt+Shift+M"));
            entries.Add(Entry($"Close {TitleOf(focused)}", document.Name, () => ClosePanel(focused)));
        }

        entries.AddRange(document.Panels.Select(panel => Entry($"Go to {TitleOf(panel.Id)} panel", document.Name, () => GoTo(panel.Id))));
        entries.AddRange(PanelWorkspaceCatalog.Current.Search(null, PanelWorkspaceCatalog.DesktopHost)
            .Select(panel => Entry($"Add {panel.Title} panel", panel.Description, () => AddPanel(panel.Id, document.Groups.FirstOrDefault()?.Id))));
        return entries;

        static CommandEntry Entry(string title, string description, Action run, string? shortcut = null)
            => new(title, description, "Workspace", new RelayCommand(run), shortcut);
    }

    public void OnActivated()
    {
        _palette.RegisterContextualProvider(ContextKey, GetContextualCommands);
        _palette.SetActiveContext(ContextKey);
    }

    public void OnDeactivated()
    {
        _palette.ClearActiveContext();
        _palette.UnregisterContextualProvider(ContextKey);
    }

    // --- Internals ----------------------------------------------------------------------------

    private void InitializeCommands()
    {
        StartCommand = new RelayCommand<PanelTemplateCard>(card => Start(card?.Id));
        OpenCommand = new RelayCommand<PanelWorkspaceListItem>(item => Run(() => OpenAsync(item!.Id)));
        AskDeleteCommand = new RelayCommand<PanelWorkspaceListItem>(static item => item!.ConfirmingDelete = true);
        KeepCommand = new RelayCommand<PanelWorkspaceListItem>(static item => item!.ConfirmingDelete = false);
        DeleteCommand = new RelayCommand<PanelWorkspaceListItem>(item => Run(async () =>
        {
            await _session.RemoveAsync(item!.Id, _lifetime.Token);
            await SyncAsync(false);
        }));
        SyncCommand = new RelayCommand(() => Run(() => SyncAsync(false)));
        UseThisHostCommand = new RelayCommand(() => Run(() => SyncAsync(true)));
        DismissNoticesCommand = new RelayCommand(() => Run(() => _session.DismissNoticesAsync(_lifetime.Token)));
        AcceptReviewCommand = new RelayCommand(() => AcceptReview(false));
        AcceptWithoutAccountCommand = new RelayCommand(() => AcceptReview(true));
        GoHomeCommand = new RelayCommand(GoHome);
        SaveCommand = new RelayCommand(() => Run(() => SaveAsync()));
        ReplaceCommand = new RelayCommand(() => Run(() => SaveAsync(replace: true)));
        SaveCopyCommand = new RelayCommand(() => BeginName(PanelNamePurpose.Copy));
        RenameCommand = new RelayCommand(() => BeginName(PanelNamePurpose.Rename));
        RevertCommand = new RelayCommand(() => Run(async () =>
        {
            ForgetPanels();
            await _session.RevertAsync(_shellAccountId(), _lifetime.Token);
        }));
        ResetCommand = new RelayCommand(ResetLayout);
        UndoResetCommand = new RelayCommand(() =>
        {
            if (_undo is not { } undo)
                return;
            ForgetPanels();
            Change(_ => undo, "Reset undone");
            Notice = string.Empty;
        });
        DismissNoticeCommand = new RelayCommand(() => Notice = string.Empty);
        InitializeTaskCommands();
    }

    private void AcceptReview(bool withoutAccount)
    {
        _session.AcceptReview(withoutAccount);
        FocusPanel(Document?.Panels.FirstOrDefault()?.Id);
    }

    private void GoHome()
    {
        ForgetPanels();
        _session.Close();
    }

    private void Report(PanelWorkspaceSaveOutcome outcome)
    {
        ChangedElsewhere = outcome == PanelWorkspaceSaveOutcome.ChangedElsewhere;
        SetUndo(null);
        Notice = outcome switch
        {
            PanelWorkspaceSaveOutcome.LimitReached => $"You have {PanelWorkspaceStore.MaxSaved} saved workspaces, the most this computer can hold. Delete one, then save again.",
            PanelWorkspaceSaveOutcome.TooLarge => "This workspace is too large to save. Close some panels, then save again.",
            PanelWorkspaceSaveOutcome.StorageUnavailable => "This computer refused to store the workspace, so it was not saved.",
            _ => string.Empty
        };
        if (outcome != PanelWorkspaceSaveOutcome.Saved)
            return;
        Announcement = $"{WorkspaceName} saved";
        Run(() => SyncAsync(false));
    }

    /// <summary>Runs work a button started. A failure is logged and shown, never lost.</summary>
    private async void Run(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // The page was closed while this was running.
        }
        catch (Exception ex)
        {
            global::Meridian.Wpf.Services.LoggingService.Instance.LogError("A workspace action failed.", ex);
            Notice = "That did not finish. Nothing was lost; try again.";
        }
    }

    private void SetUndo(PanelWorkspaceDocument? undo)
    {
        _undo = undo;
        RaisePropertyChanged(nameof(CanUndoReset));
    }

    private void ForgetPanels()
    {
        foreach (var panel in _panels.Values)
            panel.Dispose();
        _panels.Clear();
        FocusedPanelId = null;
        ChangedElsewhere = false;
        Notice = string.Empty;
        SetUndo(null);
        CloseTask(restoreFocus: false);
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        var saved = _session.Saved;
        var drafts = _session.Drafts;
        Workspaces =
        [
            .. drafts.Where(draft => saved.All(entry => entry.Id != draft.Id)).Select(static draft => new PanelWorkspaceListItem(draft.Id, "Unsaved workspace", "Not saved")),
            .. saved.Select(entry => new PanelWorkspaceListItem(entry.Id, entry.Name, drafts.Any(draft => draft.Id == entry.Id) ? "Unsaved changes" : string.Empty))
        ];
        ApplyDocument();
        foreach (var name in SessionProperties)
            RaisePropertyChanged(name);
        ArrangementChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyDocument()
    {
        if (Document is not { } document)
            return;
        foreach (var gone in _panels.Keys.Except(document.Panels.Select(static panel => panel.Id)).ToArray())
        {
            _panels[gone].Dispose();
            _panels.Remove(gone);
        }

        var visible = VisibleIds().ToHashSet(StringComparer.Ordinal);
        foreach (var panel in document.Panels)
        {
            if (!_panels.TryGetValue(panel.Id, out var view))
                _panels[panel.Id] = view = new PanelWorkspacePanelViewModel(panel, _loader, this);
            view.Apply(
                TitleOf(panel.Id),
                document.Groups.FirstOrDefault(group => group.Id == panel.GroupId),
                PanelContextResolver.Resolve(document, panel, Today, _session.StaleIdentities),
                visible.Contains(panel.Id),
                document.MaximizedPanelId == panel.Id);
        }

        if (FocusedPanelId is { } focused && !_panels.ContainsKey(focused))
            FocusedPanelId = null;
    }

    private static string LabelOf(string dimension) => PanelWorkspaceCatalog.Current.Dimension(dimension).Label;
}
