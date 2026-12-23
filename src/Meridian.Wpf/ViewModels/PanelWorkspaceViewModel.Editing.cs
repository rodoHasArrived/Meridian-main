using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services.Services.PanelWorkspaces;

namespace Meridian.Wpf.ViewModels;

public enum PanelWorkspaceTask
{
    None,
    AddPanel,
    Context,
    Name
}

public enum PanelNamePurpose
{
    FirstSave,
    Rename,
    Copy
}

/// <summary>Where a context value will be set.</summary>
public sealed record PanelContextTargetOption(string Label, PanelContextTarget Target);

public sealed record PanelGroupOption(string Label, string? GroupId);

/// <summary>Arranging, linking and the three small tasks: add a panel, choose context, name a workspace.</summary>
public sealed partial class PanelWorkspaceViewModel
{
    private const double ResizeStep = 0.1;
    private PanelWorkspaceTask _task;
    private PanelNamePurpose _namePurpose;
    private string _nameText = string.Empty;
    private string _panelQuery = string.Empty;
    private PanelCapability? _selectedPanelType;
    private PanelGroupOption? _selectedGroup;
    private PanelContextDimensionDefinition? _selectedDimension;
    private PanelContextTargetOption? _selectedTarget;
    private string _optionQuery = string.Empty;
    private PanelContextOption? _selectedOption;
    private string _optionsText = string.Empty;
    private DateTime? _dateFrom;
    private DateTime? _dateTo;
    private CancellationTokenSource? _options;
    private string? _contextPanelId;

    /// <summary>Raised when a task opens, so the view can move the keyboard into it.</summary>
    public event EventHandler? TaskOpened;

    // --- Arranging ----------------------------------------------------------------------------

    /// <summary>Panels on screen, in reading order: the front tab of every group.</summary>
    public IEnumerable<string> VisibleIds() => VisibleArrangement.Tabs.Select(static tabs => tabs.ActivePanelId);

    /// <summary>Takes what the user arranged with the mouse. Ignored while one panel is maximized.</summary>
    public void ApplyArrangement(PanelArrangement arrangement)
    {
        if (Document is { MaximizedPanelId: null })
            _session.Edit(document => PanelWorkspaceEditor.WithArrangement(document, arrangement));
    }

    public void OnPanelFocused(string panelId)
    {
        if (!_panels.ContainsKey(panelId))
            return;
        FocusedPanelId = panelId;
        if (Document is { MaximizedPanelId: null } && VisibleArrangement.FindTabsOf(panelId)?.ActivePanelId != panelId)
            _session.Edit(current => PanelWorkspaceEditor.Activate(current, panelId));
    }

    public void MoveFocus(bool backwards)
    {
        var visible = VisibleIds().ToArray();
        if (visible.Length == 0)
            return;
        var index = Array.IndexOf(visible, FocusedPanelId);
        FocusPanel(visible[index < 0 ? 0 : (index + (backwards ? -1 : 1) + visible.Length) % visible.Length]);
    }

    public void GoTo(string panelId)
    {
        Change(document => PanelWorkspaceEditor.Activate(document.MaximizedPanelId is null ? document : document with { MaximizedPanelId = null }, panelId));
        FocusPanel(panelId);
    }

    public void ToggleMaximized(string panelId)
    {
        var restoring = Document?.MaximizedPanelId == panelId;
        Change(document => PanelWorkspaceEditor.ToggleMaximized(document, panelId), $"{TitleOf(panelId)} {(restoring ? "restored" : "maximized")}");
        FocusPanel(panelId, announce: false);
    }

    /// <summary>Restores the maximized panel. False when none is maximized.</summary>
    public bool Restore()
    {
        if (Document?.MaximizedPanelId is not { } maximized)
            return false;
        ToggleMaximized(maximized);
        return true;
    }

    public void ClosePanel(string panelId)
    {
        if (Document is not { } document || PanelWorkspaceEditor.FindPanel(document, panelId) is null)
            return;
        var title = TitleOf(panelId);
        var sibling = PanelWorkspaceEditor.ArrangementOf(document).FindTabsOf(panelId)?.PanelIds.FirstOrDefault(id => id != panelId);
        Change(current => PanelWorkspaceEditor.RemovePanel(current, panelId), $"{title} closed");
        var next = sibling is null ? null : VisibleArrangement.FindTabsOf(sibling)?.ActivePanelId;
        FocusPanel(next ?? VisibleIds().FirstOrDefault(), announce: false);
    }

    public void AddPanel(string type, string? groupId)
    {
        if (Document is not { } document)
            return;
        var (next, panelId) = PanelWorkspaceEditor.AddPanel(document, type, groupId, FocusedPanelId);
        CloseTask(restoreFocus: false);
        if (panelId is null)
        {
            Notice = $"A workspace holds at most {PanelWorkspaceCodec.MaxPanels} panels.";
            return;
        }

        Change(_ => next, $"{PanelWorkspaceCatalog.Current.FindPanel(type)?.Title} added");
        FocusPanel(panelId, announce: false);
    }

    public void Publish(string panelId, PanelSelection selection)
    {
        if (Document is not { } document)
            return;
        var followers = PanelWorkspaceEditor.FollowersOf(document, panelId).Count;
        Change(
            current => PanelWorkspaceEditor.Publish(current, panelId, selection.Dimension, selection.Value),
            $"{PanelContextResolver.FormatValue(selection.Value)} sent to {followers} linked {(followers == 1 ? "panel" : "panels")}");
    }

    public void ReportStale(string key) => _session.ReportStale(key);

    /// <summary>Everything a mouse can do to a panel, in words, for keyboard and screen reader use.</summary>
    public IReadOnlyList<PanelMenuEntry?> BuildMenu(string panelId)
    {
        if (Document is not { } document || PanelWorkspaceEditor.FindPanel(document, panelId) is not { } panel)
            return [];
        var title = TitleOf(panelId);
        var docked = PanelWorkspaceEditor.ArrangementOf(document).Docked;
        var own = PanelWorkspaceEditor.FindTabsOf(docked, panelId);
        var context = PanelContextResolver.Resolve(document, panel, Today, _session.StaleIdentities);
        List<PanelMenuEntry?> menu = [];
        foreach (var action in PanelWorkspaceCatalog.Current.FindPanel(panel.Type)?.Actions ?? [])
        {
            if (action.Kind == PanelActionDefinition.Refresh)
                menu.Add(new(action.Label, () => _panels[panelId].Refresh()));
            else if (action.DesktopPageTag is { } tag)
                menu.Add(new(action.Label, () => Navigate(tag, context)));
        }

        menu.Add(null);
        menu.AddRange(document.Groups.Where(group => group.Id != panel.GroupId).Select(group => new PanelMenuEntry(
            $"Link to {group.Name}", () => Change(current => PanelWorkspaceEditor.SetGroup(current, panelId, group.Id), $"{title} linked to {group.Name}"))));
        menu.Add(new("Link to a new group", () =>
        {
            if (Document is not { } current)
                return;
            var (next, groupId) = PanelWorkspaceEditor.AddGroup(current);
            if (groupId is null)
                Notice = "This workspace already has the most groups it can hold.";
            else
                Change(_ => PanelWorkspaceEditor.SetGroup(next, panelId, groupId), $"{title} linked to a new group");
        }));
        if (panel.GroupId is not null)
            menu.Add(new("Make independent", () => Change(current => PanelWorkspaceEditor.SetGroup(current, panelId, null), $"{title} is independent"), "Keeps what it shows now."));
        if (panel.Overrides.Values.Count > 0 || panel.Overrides.Unresolved.Count > 0)
        {
            menu.Add(new("Remove this panel's own context", () => Change(
                current => PanelWorkspaceCatalog.Current.DimensionIds.Aggregate(current, (next, dimension) => PanelWorkspaceEditor.SetContext(next, PanelContextTarget.Panel(panelId), dimension, null)),
                $"{title} uses shared context")));
        }

        if (own is null && document.MaximizedPanelId is null && PanelWorkspaceEditor.IsInWindow(document, panelId))
        {
            menu.Add(null);
            menu.Add(new("Dock in the main window", () => Move(current => PanelWorkspaceEditor.Dock(current, panelId), panelId)));
        }

        if (own is not null && document.MaximizedPanelId is null)
        {
            menu.Add(null);
            var alone = own.PanelIds.Count < 2;
            menu.AddRange(new[] { (PanelEdge.Left, "Split left"), (PanelEdge.Right, "Split right"), (PanelEdge.Top, "Split up"), (PanelEdge.Bottom, "Split down") }.Select(entry => new PanelMenuEntry(
                entry.Item2, alone ? null : () => Move(current => PanelWorkspaceEditor.Split(current, panelId, own.Id, entry.Item1), panelId), alone ? "It is the only tab here." : null)));
            menu.AddRange(PanelWorkspaceEditor.ListTabs(docked).Where(tabs => tabs.Id != own.Id).Select(tabs => new PanelMenuEntry(
                $"Move next to {TitleOf(tabs.ActivePanelId)}", () => Move(current => PanelWorkspaceEditor.MoveToTabs(current, panelId, tabs.Id), panelId))));
            if (docked is PanelSplitNode)
            {
                menu.Add(new("Make larger", () => Move(current => PanelWorkspaceEditor.Resize(current, panelId, ResizeStep), panelId)));
                menu.Add(new("Make smaller", () => Move(current => PanelWorkspaceEditor.Resize(current, panelId, -ResizeStep), panelId)));
            }
        }

        menu.Add(null);
        menu.Add(new("Close panel", () => ClosePanel(panelId)));
        return menu;
    }

    // --- Details ----------------------------------------------------------------------------

    public bool IsInspectorOpen
    {
        get => Document?.InspectorCollapsed == false;
        set => _session.Edit(document => document.InspectorCollapsed == !value ? document : document with { InspectorCollapsed = !value });
    }

    public string InspectorTitle => FocusedPanelId is { } id ? TitleOf(id) : "No panel selected";

    public string InspectorText
    {
        get
        {
            if (Document is not { } document || PanelWorkspaceEditor.FindPanel(document, FocusedPanelId) is not { } panel)
                return "Choose a panel to see what it needs and where its context comes from.";
            var group = document.Groups.FirstOrDefault(entry => entry.Id == panel.GroupId);
            var capability = PanelWorkspaceCatalog.Current.FindPanel(panel.Type);
            var followers = PanelWorkspaceEditor.FollowersOf(document, panel.Id).Select(entry => TitleOf(entry.Id)).ToArray();
            return string.Join(Environment.NewLine + Environment.NewLine, new[]
            {
                capability?.Description,
                group is null ? "Independent. It uses its own context and the workspace's." : $"Linked to {group.Name}.",
                followers.Length > 0 ? $"A choice here updates: {string.Join(", ", followers)}." : null,
                "Context" + Environment.NewLine + string.Join(Environment.NewLine, PanelContextResolver.Resolve(document, panel, Today, _session.StaleIdentities).Dimensions.Select(entry => PanelContextResolver.Describe(entry, group))),
                capability?.Limitations.Count > 0 ? "Limits" + Environment.NewLine + string.Join(Environment.NewLine, capability.Limitations) : null,
                "This panel only reads. It cannot place orders, approve or post."
            }.Where(static line => !string.IsNullOrEmpty(line)));
        }
    }

    // --- Tasks --------------------------------------------------------------------------------

    public PanelWorkspaceTask CurrentTask { get => _task; private set => SetProperty(ref _task, value); }

    public bool IsTaskOpen => CurrentTask != PanelWorkspaceTask.None;

    public bool IsAddingPanel => CurrentTask == PanelWorkspaceTask.AddPanel;

    public bool IsChoosingContext => CurrentTask == PanelWorkspaceTask.Context;

    public bool IsNaming => CurrentTask == PanelWorkspaceTask.Name;

    public string TaskTitle => CurrentTask switch
    {
        PanelWorkspaceTask.AddPanel => "Add a panel",
        PanelWorkspaceTask.Context => "Set context",
        PanelWorkspaceTask.Name => _namePurpose switch { PanelNamePurpose.Rename => "Rename workspace", PanelNamePurpose.Copy => "Save a copy", _ => "Save workspace" },
        _ => string.Empty
    };

    public string TaskAction => CurrentTask switch
    {
        PanelWorkspaceTask.AddPanel => "Add panel",
        PanelWorkspaceTask.Context => "Apply",
        _ => _namePurpose == PanelNamePurpose.Rename ? "Rename" : "Save"
    };

    public IRelayCommand CompleteTaskCommand { get; private set; } = null!;

    public ICommand CancelTaskCommand { get; private set; } = null!;

    public ICommand AddPanelCommand { get; private set; } = null!;

    public ICommand SetWorkspaceContextCommand { get; private set; } = null!;

    public ICommand ClearContextCommand { get; private set; } = null!;

    public string NameText { get => _nameText; set { if (SetProperty(ref _nameText, value ?? string.Empty)) CompleteTaskCommand.NotifyCanExecuteChanged(); } }

    public string PanelQuery
    {
        get => _panelQuery;
        set
        {
            if (!SetProperty(ref _panelQuery, value ?? string.Empty))
                return;
            RaisePropertyChanged(nameof(PanelTypes));
            SelectedPanelType = PanelTypes.FirstOrDefault();
        }
    }

    public IReadOnlyList<PanelCapability> PanelTypes => PanelWorkspaceCatalog.Current.Search(PanelQuery, PanelWorkspaceCatalog.DesktopHost);

    public PanelCapability? SelectedPanelType { get => _selectedPanelType; set { if (SetProperty(ref _selectedPanelType, value)) CompleteTaskCommand.NotifyCanExecuteChanged(); } }

    public IReadOnlyList<PanelGroupOption> GroupOptions =>
        [.. (Document?.Groups ?? []).Select(static group => new PanelGroupOption($"Linked to {group.Name}", group.Id)), new("Independent", null)];

    public PanelGroupOption? SelectedGroup { get => _selectedGroup; set => SetProperty(ref _selectedGroup, value); }

    public IReadOnlyList<PanelContextDimensionDefinition> DimensionOptions => PanelWorkspaceCatalog.Current.ContextDimensions;

    public PanelContextDimensionDefinition? SelectedDimension
    {
        get => _selectedDimension;
        set
        {
            if (value is null || !SetProperty(ref _selectedDimension, value))
                return;
            RaisePropertyChanged(nameof(TargetOptions));
            RaisePropertyChanged(nameof(IsRecordDimension));
            RaisePropertyChanged(nameof(IsDateDimension));
            RaisePropertyChanged(nameof(IsRangeDimension));
            SelectedTarget = TargetOptions.FirstOrDefault(option => option.Target == SelectedTarget?.Target) ?? TargetOptions[0];
            DateFrom = null;
            DateTo = null;
            _optionQuery = string.Empty;
            RaisePropertyChanged(nameof(OptionQuery));
            LoadOptions();
        }
    }

    /// <summary>The panel itself is offered only for context it can apply.</summary>
    public IReadOnlyList<PanelContextTargetOption> TargetOptions
    {
        get
        {
            if (Document is not { } document || SelectedDimension is not { } dimension)
                return [new("The whole workspace", PanelContextTarget.Workspace)];
            var panel = PanelWorkspaceEditor.FindPanel(document, _contextPanelId);
            List<PanelContextTargetOption> options = [];
            if (panel?.GroupId is { } own)
                options.Add(new($"Linked panels in {document.Groups.First(group => group.Id == own).Name}", PanelContextTarget.Group(own)));
            if (panel is not null && PanelWorkspaceCatalog.Current.FindPanel(panel.Type)?.Uses(dimension.Id) == true)
                options.Add(new($"Only {TitleOf(panel.Id)}", PanelContextTarget.Panel(panel.Id)));
            options.Insert(panel is null ? 0 : options.Count, new("The whole workspace", PanelContextTarget.Workspace));
            options.AddRange(document.Groups.Where(group => group.Id != panel?.GroupId).Select(static group => new PanelContextTargetOption($"Linked panels in {group.Name}", PanelContextTarget.Group(group.Id))));
            return options;
        }
    }

    public PanelContextTargetOption? SelectedTarget { get => _selectedTarget; set => SetProperty(ref _selectedTarget, value); }

    public bool IsRecordDimension => SelectedDimension is not null && !IsDateDimension && !IsRangeDimension;

    public bool IsDateDimension => SelectedDimension?.Id == PanelContextDimensions.AsOf;

    public bool IsRangeDimension => SelectedDimension?.Id == PanelContextDimensions.DateRange;

    public string OptionQuery { get => _optionQuery; set { if (SetProperty(ref _optionQuery, value ?? string.Empty)) LoadOptions(); } }

    public IReadOnlyList<PanelContextOption> Options { get; private set; } = [];

    public string OptionsText { get => _optionsText; private set => SetProperty(ref _optionsText, value); }

    public PanelContextOption? SelectedOption { get => _selectedOption; set { if (SetProperty(ref _selectedOption, value)) CompleteTaskCommand.NotifyCanExecuteChanged(); } }

    /// <summary>The as-of date, or the first day of a range.</summary>
    public DateTime? DateFrom { get => _dateFrom; set { if (SetProperty(ref _dateFrom, value)) OnDatesChanged(); } }

    public DateTime? DateTo { get => _dateTo; set { if (SetProperty(ref _dateTo, value)) OnDatesChanged(); } }

    public string DateProblem => IsDateDimension && DateFrom is { } asOf && DateOnly.FromDateTime(asOf) > Today
        ? "Choose a day that has already happened."
        : IsRangeDimension && DateFrom > DateTo ? "The first day must be on or before the last." : string.Empty;

    public void EditContext(string dimension, string? panelId)
    {
        if (Document is null)
            return;
        _contextPanelId = panelId;
        _selectedDimension = null;
        _selectedTarget = null;
        SelectedDimension = PanelWorkspaceCatalog.Current.Dimension(dimension);
        OpenTask(PanelWorkspaceTask.Context);
    }

    public void BeginAddPanel()
    {
        if (Document is null)
            return;
        _panelQuery = string.Empty;
        RaisePropertyChanged(nameof(PanelQuery));
        RaisePropertyChanged(nameof(PanelTypes));
        RaisePropertyChanged(nameof(GroupOptions));
        SelectedPanelType = PanelTypes.FirstOrDefault();
        SelectedGroup = GroupOptions[0];
        OpenTask(PanelWorkspaceTask.AddPanel);
    }

    private void InitializeTaskCommands()
    {
        AddPanelCommand = new RelayCommand(BeginAddPanel);
        SetWorkspaceContextCommand = new RelayCommand(() => EditContext(PanelContextDimensions.AsOf, null));
        CancelTaskCommand = new RelayCommand(() => CloseTask());
        CompleteTaskCommand = new RelayCommand(CompleteTask, CanCompleteTask);
        ClearContextCommand = new RelayCommand(() => ApplyContext(null));
    }

    private bool CanCompleteTask() => CurrentTask switch
    {
        PanelWorkspaceTask.AddPanel => SelectedPanelType is not null,
        PanelWorkspaceTask.Name => NameText.Trim() is { Length: > 0 and <= PanelWorkspaceCodec.MaxNameLength },
        PanelWorkspaceTask.Context => ChosenValue() is not null,
        _ => false
    };

    private void CompleteTask()
    {
        switch (CurrentTask)
        {
            case PanelWorkspaceTask.AddPanel:
                AddPanel(SelectedPanelType!.Id, SelectedGroup?.GroupId);
                break;
            case PanelWorkspaceTask.Context:
                ApplyContext(ChosenValue());
                break;
            case PanelWorkspaceTask.Name:
                CompleteName(NameText.Trim());
                break;
        }
    }

    private void CompleteName(string name)
    {
        CloseTask();
        if (_namePurpose == PanelNamePurpose.Copy)
        {
            Run(async () => Report(await _session.SaveCopyAsync(name, _lifetime.Token)));
            return;
        }

        _session.Edit(document => document.Name == name ? document : document with { Name = name });
        if (_namePurpose == PanelNamePurpose.FirstSave)
            Run(async () => Report(await _session.SaveAsync(ct: _lifetime.Token)));
    }

    private PanelContextValue? ChosenValue()
    {
        if (DateProblem.Length > 0)
            return null;
        if (IsDateDimension)
            return DateFrom is { } day ? new() { Date = DateOnly.FromDateTime(day) } : null;
        if (IsRangeDimension)
            return DateFrom is { } from && DateTo is { } to ? new() { From = DateOnly.FromDateTime(from), To = DateOnly.FromDateTime(to) } : null;
        return SelectedOption?.Value;
    }

    private void ApplyContext(PanelContextValue? value)
    {
        if (SelectedDimension is not { } dimension || SelectedTarget is not { } target)
            return;
        CloseTask();
        Change(
            document => PanelWorkspaceEditor.SetContext(document, target.Target, dimension.Id, value),
            value is null ? $"{dimension.Label} cleared" : $"{dimension.Label} set to {PanelContextResolver.FormatValue(value)}");
    }

    private void OnDatesChanged()
    {
        RaisePropertyChanged(nameof(DateProblem));
        CompleteTaskCommand.NotifyCanExecuteChanged();
    }

    private void BeginName(PanelNamePurpose purpose)
    {
        if (Document is not { } document)
            return;
        _namePurpose = purpose;
        var name = purpose == PanelNamePurpose.Copy ? $"{document.Name} copy" : document.Name;
        NameText = name.Length > PanelWorkspaceCodec.MaxNameLength ? name[..PanelWorkspaceCodec.MaxNameLength] : name;
        OpenTask(PanelWorkspaceTask.Name);
    }

    private void OpenTask(PanelWorkspaceTask task)
    {
        CurrentTask = task;
        RaiseTask();
        TaskOpened?.Invoke(this, EventArgs.Empty);
    }

    private void CloseTask(bool restoreFocus = true)
    {
        if (!IsTaskOpen)
            return;
        CancelOptions();
        CurrentTask = PanelWorkspaceTask.None;
        RaiseTask();
        if (restoreFocus)
            FocusPanel(FocusedPanelId, announce: false);
    }

    private void RaiseTask()
    {
        foreach (var name in new[] { nameof(IsTaskOpen), nameof(IsAddingPanel), nameof(IsChoosingContext), nameof(IsNaming), nameof(TaskTitle), nameof(TaskAction) })
            RaisePropertyChanged(name);
        CompleteTaskCommand.NotifyCanExecuteChanged();
    }

    private void CancelOptions()
    {
        _options?.Cancel();
        _options?.Dispose();
        _options = null;
    }

    private void LoadOptions()
    {
        CancelOptions();
        SetOptions([], string.Empty);
        if (!IsRecordDimension)
            return;
        _options = new CancellationTokenSource();
        var token = _options.Token;
        var (dimension, query) = (SelectedDimension!.Id, OptionQuery);
        Run(async () =>
        {
            if (dimension == PanelContextDimensions.Instrument && query.Trim().Length < 2)
            {
                OptionsText = "Type at least two characters of a name, ticker, CUSIP or ISIN.";
                return;
            }

            OptionsText = "Loading choices.";
            if (query.Length > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            var (options, problem) = await _loader.LoadOptionsAsync(dimension, query, token);
            token.ThrowIfCancellationRequested();
            // Only an instrument search is narrowed by the host; other lists are short and narrowed here.
            var shown = dimension == PanelContextDimensions.Instrument ? options : [.. options.Where(option => option.Label.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))];
            SetOptions(shown, problem ?? (shown.Count == 0 ? "Nothing matches." : string.Empty));
        });
    }

    private void SetOptions(IReadOnlyList<PanelContextOption> options, string text)
    {
        Options = options;
        RaisePropertyChanged(nameof(Options));
        SelectedOption = null;
        OptionsText = text;
    }

    // --- Shared by the above ------------------------------------------------------------------

    private void Change(Func<PanelWorkspaceDocument, PanelWorkspaceDocument> change, string? announce = null)
    {
        SetUndo(null);
        _session.Edit(change);
        if (announce is not null)
            Announcement = announce;
    }

    private void Move(Func<PanelWorkspaceDocument, PanelWorkspaceDocument> change, string panelId)
    {
        Change(change, $"{TitleOf(panelId)} moved");
        FocusPanel(panelId, announce: false);
    }

    private void FocusPanel(string? panelId, bool announce = true)
    {
        if (panelId is null || !_panels.TryGetValue(panelId, out var panel))
            return;
        FocusedPanelId = panelId;
        if (announce)
            Announcement = $"{panel.Title} panel";
        panel.RequestFocus();
    }

    private void Navigate(string pageTag, ResolvedPanelContext context)
    {
        // Only the page that searches by symbol is given one. Every other page opens at its own scope.
        var symbol = pageTag == "SecurityMaster" ? context.Values.GetValueOrDefault(PanelContextDimensions.Instrument)?.Symbol : null;
        if (!_navigate(pageTag, symbol))
            Notice = "That page is not available.";
    }

    private void RaiseInspector()
    {
        RaisePropertyChanged(nameof(InspectorTitle));
        RaisePropertyChanged(nameof(InspectorText));
    }

    /// <summary>Panel titles, numbered when a workspace holds several of one type.</summary>
    private string TitleOf(string panelId)
    {
        if (Document is not { } document || PanelWorkspaceEditor.FindPanel(document, panelId) is not { } panel)
            return "Panel";
        var title = BaseTitle(panel);
        var same = document.Panels.Where(entry => BaseTitle(entry) == title).Select(static entry => entry.Id).ToList();
        return same.Count > 1 ? $"{title} {same.IndexOf(panelId) + 1}" : title;

        static string BaseTitle(PanelInstance entry) => entry.Title ?? PanelWorkspaceCatalog.Current.FindPanel(entry.Type)?.Title ?? "Unavailable panel";
    }
}
