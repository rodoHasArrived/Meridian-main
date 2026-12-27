using System.ComponentModel;
using Meridian.Contracts.Api;
using Meridian.Ui.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Polling, and the in-place update of the displayed rows. A poll changes only what differs from
/// the last snapshot, so selection, expanded groups, focus and scroll position all survive it.
/// </summary>
public sealed partial class PositionBlotterViewModel
{
    // Admits one snapshot read at a time, so an older response can never replace a newer one.
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly HashSet<string> _collapsedGroupNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _isChangingManyRows;

    // Set while the page is loaded. Leaving the page cancels it, and coming back creates a new one.
    private CancellationTokenSource? _activation;
    private bool _isPageVisible = true;

    /// <summary>
    /// The list the page shows: each group header, followed by the group's rows while it is
    /// expanded. One flat list lets the page create visuals only for the rows on screen.
    /// </summary>
    public ObservableCollection<object> DisplayRows { get; } = [];

    /// <summary>Whether the periodic refresh is running.</summary>
    internal bool IsAutoRefreshRunning => _refreshTimer.IsEnabled;

    private bool _hasStaleRows;
    /// <summary>
    /// Whether the last read failed and the rows are those of an earlier one. Close and upsize are
    /// disabled until a read succeeds.
    /// </summary>
    public bool HasStaleRows
    {
        get => _hasStaleRows;
        private set => SetProperty(ref _hasStaleRows, value);
    }

    private string _staleRowsText = string.Empty;
    public string StaleRowsText
    {
        get => _staleRowsText;
        private set => SetProperty(ref _staleRowsText, value);
    }

    /// <summary>
    /// Reads the positions and starts the periodic refresh. The page calls it every time it loads:
    /// a docked page unloads when its tab is left and loads again when the operator returns.
    /// </summary>
    public async Task ActivateAsync(CancellationToken ct = default)
    {
        if (_isDisposed || _activation is not null)
        {
            return;
        }

        _activation = new CancellationTokenSource();
        using var firstRead = CancellationTokenSource.CreateLinkedTokenSource(ct, _activation.Token);
        UpdateAutoRefresh();
        await RefreshAsync(firstRead.Token);
    }

    /// <summary>
    /// Stops the periodic refresh and cancels its read. The rows and the selection stay for the next
    /// <see cref="ActivateAsync"/>, and a close or upsize batch that has started still finishes.
    /// </summary>
    public void Deactivate()
    {
        if (_activation is not { } activation)
        {
            return;
        }

        _activation = null;
        UpdateAutoRefresh();
        activation.Cancel();
        activation.Dispose();
    }

    /// <summary>
    /// Pauses the periodic refresh while the page is hidden. Showing it again refreshes at once, so
    /// the operator does not read rows from before the pause.
    /// </summary>
    internal void SetPageVisible(bool isVisible)
    {
        if (_isPageVisible == isVisible)
        {
            return;
        }

        _isPageVisible = isVisible;
        UpdateAutoRefresh();
        if (_refreshTimer.IsEnabled)
        {
            OnRefreshTimerTick(this, EventArgs.Empty);
        }
    }

    private void UpdateAutoRefresh()
    {
        if (_activation is not null && _isPageVisible)
        {
            _refreshTimer.Start();
        }
        else
        {
            _refreshTimer.Stop();
        }
    }

    private async void OnRefreshTimerTick(object? sender, EventArgs e)
    {
        try
        {
            await TryAutoRefreshAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was left while the read was in flight.
        }
        catch (Exception ex)
        {
            Services.LoggingService.Instance.LogError("Position blotter refresh failed", ex);
        }
    }

    /// <summary>
    /// Runs one periodic refresh. When a refresh is already in flight the tick is dropped: it
    /// neither waits for that read nor cancels it.
    /// </summary>
    /// <returns><see langword="false"/> when the tick was dropped.</returns>
    internal async Task<bool> TryAutoRefreshAsync()
    {
        if (_activation is not { } activation || !_isPageVisible)
        {
            return false;
        }

        var ct = activation.Token;
        if (!_refreshGate.Wait(0, CancellationToken.None))
        {
            return false;
        }

        try
        {
            await LoadSnapshotAsync(ct);
            return true;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    // A requested refresh always reads again, after any read in flight. The caller may have just
    // placed an order that the earlier read could not include.
    private async Task RefreshAsync(CancellationToken ct = default)
    {
        await _refreshGate.WaitAsync(ct);
        try
        {
            await LoadSnapshotAsync(ct);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task LoadSnapshotAsync(CancellationToken ct)
    {
        StatusText = "Loading positions…";

        var response = await _apiClient.GetWithResponseAsync<ExecutionBlotterSnapshotResponse>(
            UiApiRoutes.ExecutionBlotterPositions,
            ct);
        ct.ThrowIfCancellationRequested();

        if (response.Success && response.Data is not null)
        {
            _lastSnapshotStatus = response.Data.StatusMessage;
            _lastSnapshotSource = response.Data.Source;
            HasStaleRows = false;
            StaleRowsText = string.Empty;
            MergeEntries(MapToEntries(response.Data.Positions));
        }
        else
        {
            _lastSnapshotStatus = response.IsConnectionError
                ? "Unable to reach the execution service."
                : string.IsNullOrWhiteSpace(response.ErrorMessage)
                    ? "Unable to load positions."
                    : response.ErrorMessage;

            // One failed poll must not cost the operator their selection and place in the list. A
            // refused read is different: this operator may no longer see the positions.
            if (_allEntries.Count > 0 && response.StatusCode is not (401 or 403))
            {
                HasStaleRows = true;
                StaleRowsText = $"These positions were last read at {TradeTimeText} and may have changed. "
                    + $"{_lastSnapshotStatus} Upsize and terminate are disabled until the next successful read.";
                ApplyFilters();
                return;
            }

            _lastSnapshotSource = "execution service";
            HasStaleRows = false;
            StaleRowsText = string.Empty;
            MergeEntries([]);
        }

        ApplyFilters();
        TradeTimeText = DateTime.Now.ToString("HH:mm:ss");
    }

    private static List<BlotterEntry> MapToEntries(IReadOnlyList<ExecutionPositionDetailResponse> positions)
    {
        var rowKeys = PositionBlotterRowKeys.Build(positions);
        return positions.Select((position, index) => MapToEntry(position, rowKeys[index])).ToList();
    }

    private void MergeEntries(IReadOnlyCollection<BlotterEntry> snapshot)
    {
        var merge = KeyedCollectionSync.Merge(
            _allEntries,
            snapshot,
            entry => entry.RowKey,
            (current, next) => current.UpdateFrom(next),
            StringComparer.OrdinalIgnoreCase);

        foreach (var entry in merge.Removed)
        {
            entry.PropertyChanged -= OnEntryPropertyChanged;
        }

        foreach (var entry in merge.Added)
        {
            entry.PropertyChanged += OnEntryPropertyChanged;
        }

        _allEntries.Clear();
        _allEntries.AddRange(merge.Items);
    }

    private void SyncGroups(IReadOnlyCollection<BlotterEntry> filtered)
    {
        // The selection is what the page shows as selected. A row the filter hides must not come back
        // later still ticked, because an action would then include it.
        var displayed = new HashSet<BlotterEntry>(filtered, ReferenceEqualityComparer.Instance);
        SetSelection(_allEntries.Where(entry => !displayed.Contains(entry)), isSelected: false);

        var current = Groups.ToDictionary(group => group.Name, StringComparer.OrdinalIgnoreCase);
        var desired = new List<BlotterGroup>();
        foreach (var rows in filtered
                     .GroupBy(entry => entry.Group, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(rows => rows.Key))
        {
            if (current.Remove(rows.Key, out var group))
            {
                group.Name = rows.Key;
            }
            else
            {
                group = new BlotterGroup
                {
                    Name = rows.Key,
                    IsExpanded = !_collapsedGroupNames.Contains(rows.Key)
                };
                group.PropertyChanged += OnGroupPropertyChanged;
            }

            KeyedCollectionSync.SyncTo(group.Entries, rows.OrderByDescending(entry => entry.Expiry).ToList());
            group.RefreshTotalsFromEntries();
            group.RefreshSelectionFromEntries();
            desired.Add(group);
        }

        foreach (var removed in current.Values)
        {
            removed.PropertyChanged -= OnGroupPropertyChanged;
        }

        KeyedCollectionSync.SyncTo(Groups, desired);
        SyncDisplayRows();
    }

    private void SyncDisplayRows()
    {
        var desired = new List<object>();
        foreach (var group in Groups)
        {
            desired.Add(group);
            if (group.IsExpanded)
            {
                desired.AddRange(group.Entries);
            }
        }

        KeyedCollectionSync.SyncTo(DisplayRows, desired);
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(BlotterGroup.IsExpanded) || sender is not BlotterGroup group)
        {
            return;
        }

        if (group.IsExpanded)
        {
            _collapsedGroupNames.Remove(group.Name);
        }
        else
        {
            _collapsedGroupNames.Add(group.Name);
        }

        SyncDisplayRows();
    }

    // Rows keep their selection across a refresh, so an action has to clear it. Otherwise a second
    // click would send the same action again.
    private void ClearSelection()
    {
        SetSelection(_allEntries, isSelected: false);
        AnnounceSelection();
    }

    // Changes many rows without recalculating the summary for each one. The caller announces the
    // result once.
    private void SetSelection(IEnumerable<BlotterEntry> entries, bool isSelected)
    {
        _isChangingManyRows = true;
        try
        {
            foreach (var entry in entries)
            {
                entry.IsSelected = isSelected;
            }
        }
        finally
        {
            _isChangingManyRows = false;
        }
    }

    private void AnnounceSelection()
    {
        foreach (var group in Groups)
        {
            group.RefreshSelectionFromEntries();
        }

        UpdateSelectionSummary();
        NotifyCommandsChanged();
    }
}
