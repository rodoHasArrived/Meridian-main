using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Workstation.PanelWorkspaces;
using Meridian.Ui.Services.Services.PanelWorkspaces;
using Meridian.Wpf.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>One context entry as a panel shows it: its value and, in words, where it came from.</summary>
public sealed record PanelContextChip(string Dimension, string Label, string Value, string State, string Description, bool NeedsAttention);

/// <summary>One table row. Cells are an array so the shared grid can bind to them by position.</summary>
public sealed record PanelRowView(string[] Cells, PanelSelection? Selection);

/// <summary>What a panel asks of the workspace that holds it.</summary>
public interface IPanelWorkspaceOwner
{
    DateOnly Today { get; }

    void OnPanelFocused(string panelId);

    void EditContext(string dimension, string? panelId);

    void Publish(string panelId, PanelSelection selection);

    void ReportStale(string key);

    void ToggleMaximized(string panelId);

    IReadOnlyList<PanelMenuEntry?> BuildMenu(string panelId);
}

/// <summary>A menu line. A null entry in a menu list is a separator.</summary>
/// <param name="Run">Null when the line cannot be used now.</param>
/// <param name="Detail">Why it cannot be used, or what it keeps.</param>
public sealed record PanelMenuEntry(string Label, Action? Run, string? Detail = null);

/// <summary>
/// One panel on the desktop: its context and content. Content is dropped the moment its context
/// changes, so figures for one scope are never shown under another.
/// </summary>
public sealed class PanelWorkspacePanelViewModel : BindableBase, IDisposable
{
    private readonly PanelContentLoader _loader;
    private readonly IPanelWorkspaceOwner _owner;
    private CancellationTokenSource? _load;
    private ResolvedPanelContext? _context;
    private bool _isVisible;
    private bool _isCurrent;
    private string _title = string.Empty;
    private string _linkText = string.Empty;
    private string _query = string.Empty;
    private string _message = string.Empty;
    private bool _canRetry;
    private bool _isLoading;
    private bool _isMaximized;
    private bool _isLinked;
    private PanelContent? _content;
    private PanelRowView? _selectedRow;
    private IReadOnlyList<PanelContextChip> _chips = [];

    public PanelWorkspacePanelViewModel(PanelInstance panel, PanelContentLoader loader, IPanelWorkspaceOwner owner)
    {
        Id = panel.Id;
        Type = panel.Type;
        _loader = loader;
        _owner = owner;
        RefreshCommand = new RelayCommand(Refresh);
        ToggleMaximizedCommand = new RelayCommand(() => owner.ToggleMaximized(Id));
        EditContextCommand = new RelayCommand<PanelContextChip>(chip =>
        {
            if (chip is not null)
                owner.EditContext(chip.Dimension, Id);
        });
        PublishCommand = new RelayCommand(Publish, () => CanPublish);
    }

    /// <summary>Raised when keyboard focus should move to this panel.</summary>
    public event EventHandler? FocusRequested;

    public string Id { get; }

    public string Type { get; }

    public ICommand RefreshCommand { get; }

    public ICommand ToggleMaximizedCommand { get; }

    public ICommand EditContextCommand { get; }

    public IRelayCommand PublishCommand { get; }

    /// <summary>Set until a view has taken the focus, because a moved panel gets a new view.</summary>
    public bool IsFocusPending { get; private set; }

    public string Title { get => _title; private set => SetProperty(ref _title, value); }

    public string LinkText { get => _linkText; private set => SetProperty(ref _linkText, value); }

    public bool IsMaximized { get => _isMaximized; private set { if (SetProperty(ref _isMaximized, value)) RaisePropertyChanged(nameof(MaximizeLabel)); } }

    public string MaximizeLabel => IsMaximized ? "Restore" : "Maximize";

    public IReadOnlyList<PanelContextChip> Chips { get => _chips; private set => SetProperty(ref _chips, value); }

    public bool Searches => PanelContentLoader.Searches(Type);

    public string Query
    {
        get => _query;
        set
        {
            if (!SetProperty(ref _query, value ?? string.Empty))
                return;
            Drop();
            LoadIfNeeded(TimeSpan.FromMilliseconds(250));
        }
    }

    /// <summary>What stands in place of content: loading, a refusal, or the context still needed.</summary>
    public string Message { get => _message; private set => SetProperty(ref _message, value); }

    public bool CanRetry { get => _canRetry; private set => SetProperty(ref _canRetry, value); }

    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }

    public PanelContent? Content
    {
        get => _content;
        private set
        {
            if (!SetProperty(ref _content, value))
                return;
            SelectedRow = null;
            Table = value?.Table is { } table ? BuildTable(table) : null;
            ChartPoints = BuildPoints(value?.Series);
            ChartSummary = Summarize(value?.Series);
            RaisePropertyChanged(nameof(Table));
            RaisePropertyChanged(nameof(ChartPoints));
            RaisePropertyChanged(nameof(ChartSummary));
            RaisePropertyChanged(nameof(LinkHint));
        }
    }

    public WorkstationTableModel? Table { get; private set; }

    public PointCollection? ChartPoints { get; private set; }

    public string ChartSummary { get; private set; } = string.Empty;

    public PanelRowView? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value))
                return;
            RaisePropertyChanged(nameof(CanPublish));
            PublishCommand.NotifyCanExecuteChanged();
        }
    }

    public bool CanPublish => _isLinked && SelectedRow?.Selection is not null;

    public string LinkHint => Content?.Table?.Rows.Any(static row => row.Selection is not null) != true
        ? string.Empty
        : _isLinked
            ? "Click a row, or press Enter on it, to show it in linked panels."
            : "Link this panel to a group to show a chosen row in other panels.";

    public IReadOnlyList<PanelMenuEntry?> BuildMenu() => _owner.BuildMenu(Id);

    public void OnFocused() => _owner.OnPanelFocused(Id);

    public void RequestFocus()
    {
        IsFocusPending = true;
        FocusRequested?.Invoke(this, EventArgs.Empty);
    }

    public void OnFocusTaken() => IsFocusPending = false;

    public void Publish()
    {
        if (CanPublish)
            _owner.Publish(Id, SelectedRow!.Selection!);
    }

    /// <summary>Takes the panel's place in the workspace. Only a panel on screen loads.</summary>
    public void Apply(string title, PanelGroup? group, ResolvedPanelContext context, bool visible, bool maximized)
    {
        Title = title;
        LinkText = group?.Name ?? "Independent";
        IsMaximized = maximized;
        if (_isLinked != group is not null)
        {
            _isLinked = group is not null;
            RaisePropertyChanged(nameof(LinkHint));
            RaisePropertyChanged(nameof(CanPublish));
            PublishCommand.NotifyCanExecuteChanged();
        }

        // A panel that publishes a dimension is where the group's value came from, so "not applied" would mislead.
        var publishes = PanelWorkspaceCatalog.Current.FindPanel(Type)?.EmitsSelections ?? [];
        var chips = context.Dimensions.Where(entry => entry.State != PanelContextState.NotSet
            && !(entry is { State: PanelContextState.Unsupported, Source: PanelContextSource.Group } && publishes.Contains(entry.Dimension))).Select(entry => new PanelContextChip(
            entry.Dimension,
            PanelWorkspaceCatalog.Current.Dimension(entry.Dimension).Label,
            PanelContextResolver.FormatValue(entry.Value ?? entry.Withheld),
            PanelContextResolver.StateLabel(entry, group),
            PanelContextResolver.Describe(entry, group),
            entry.State == PanelContextState.Unresolved
                || (entry.State == PanelContextState.Unsupported && PanelWorkspaceCatalog.Current.Dimension(entry.Dimension).FinancialScope))).ToArray();
        if (!chips.SequenceEqual(Chips))
            Chips = chips;

        if (!context.HasSameValues(_context))
            Drop();
        _context = context;
        _isVisible = visible;
        if (!context.CanLoad)
        {
            Drop();
            Message = PanelWorkspaceCatalog.Current.FindPanel(Type) is null
                ? $"This panel is not available here. \"{Type}\" is not in this version of Meridian. Its place and settings are kept if you save."
                : string.Join(Environment.NewLine, context.Dimensions.Where(static entry => entry.State == PanelContextState.Unresolved).Select(entry => PanelContextResolver.Describe(entry, group)));
            return;
        }

        LoadIfNeeded(TimeSpan.Zero);
    }

    public void Refresh()
    {
        Drop();
        LoadIfNeeded(TimeSpan.Zero);
    }

    public void Dispose()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
    }

    /// <summary>The panel's own label for its state, for screen readers.</summary>
    public override string ToString() => $"{Title} panel";

    private void Drop()
    {
        Dispose();
        _isCurrent = false;
        IsLoading = false;
        CanRetry = false;
        Message = string.Empty;
        Content = null;
    }

    private void LoadIfNeeded(TimeSpan delay)
    {
        if (_isCurrent || !_isVisible || _context is not { CanLoad: true } context)
            return;
        _isCurrent = true;
        _load = new CancellationTokenSource();
        _ = LoadAsync(context, Query, delay, _load.Token);
    }

    private async Task LoadAsync(ResolvedPanelContext context, string query, TimeSpan delay, CancellationToken ct)
    {
        IsLoading = true;
        Message = $"Loading {Title}.";
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, ct);
            var result = await _loader.LoadAsync(Type, context.Values, query, _owner.Today, ct);
            if (ct.IsCancellationRequested)
                return;
            IsLoading = false;
            Message = result.Content is null ? result.Message ?? "This panel could not be loaded." : string.Empty;
            CanRetry = result.Content is null && result.StaleKey is null;
            Content = result.Content;
            if (result.StaleKey is { } key)
                _owner.ReportStale(key);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Newer context or a newer search replaced this load.
        }
        catch (Exception ex)
        {
            LoggingService.Instance.LogError("A workspace panel failed to load.", ex, ("panelType", Type));
            if (ct.IsCancellationRequested)
                return;
            IsLoading = false;
            Message = "This panel could not be loaded.";
            CanRetry = true;
        }
    }

    private static WorkstationTableModel<PanelRowView> BuildTable(PanelTable table) => new(
        [.. table.Rows.Select(static row => new PanelRowView([.. row.Cells], row.Selection))],
        [.. table.Columns.Select(static (column, index) => new WorkstationTableColumnModel(column.Label, $"Cells[{index}]", column.Numeric ? 110 : 160))],
        table.Label,
        "Nothing to show",
        table.Empty);

    /// <summary>Days across, value up. The view stretches the line to the space it has.</summary>
    internal static PointCollection? BuildPoints(PanelSeries? series)
    {
        if (series is null || series.Points.Count == 0)
            return null;
        var first = series.Points[0].Date.DayNumber;
        var points = new PointCollection(series.Points.Select(point => new Point(point.Date.DayNumber - first, -point.Value)));
        points.Freeze();
        return points;
    }

    internal static string Summarize(PanelSeries? series)
        => series is null || series.Points.Count == 0
            ? string.Empty
            : $"{series.Label}, {series.Points[0].Date:yyyy-MM-dd} to {series.Points[^1].Date:yyyy-MM-dd}: low {series.Points.Min(static point => point.Value):N2}, high {series.Points.Max(static point => point.Value):N2}, last {series.Points[^1].Value:N2}.";
}
