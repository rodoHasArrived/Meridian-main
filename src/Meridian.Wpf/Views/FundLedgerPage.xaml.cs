using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Provides the desktop page to review journal, account, and accounting readiness in one view.
/// </summary>
public partial class FundLedgerPage : Page
{
    private readonly FundLedgerViewModel _viewModel;

    public FundLedgerPage(FundLedgerViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = _viewModel;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        // OnPageLoaded is an 'async void' handler, so any exception that escapes
        // LoadAsync is posted to the dispatcher. Non-recoverable exception types are
        // not marked Handled by the global dispatcher hook and tear the whole process
        // down, which previously crashed the desktop shell (and the screenshot catalog)
        // when fund data was empty/minimal. Contain load failures here so navigation to
        // the fund operations page degrades to an empty/partial state instead of exiting.
        try
        {
            await _viewModel.LoadAsync();
        }
        catch (OperationCanceledException)
        {
            // Navigation cancelled the in-flight load before it completed; benign during teardown.
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Page load cancelled during navigation.",
                ("page", GetType().Name));
        }
        catch (Exception ex)
        {
            Meridian.Wpf.Services.LoggingService.Instance.LogError(
                "Fund operations page failed to load.", ex);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel.Dispose();
    }

    private async void OnReconciliationRefreshClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => ReconciliationRefreshClickCoreAsync(sender, e), nameof(OnReconciliationRefreshClick)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task ReconciliationRefreshClickCoreAsync(object sender, RoutedEventArgs e)
    {
        await RunReconciliationOperationAsync(ct => _viewModel.RefreshReconciliationWorkbenchAsync(ct));
    }

    private async void OnStartReviewBreakClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => StartReviewBreakClickCoreAsync(sender, e), nameof(OnStartReviewBreakClick)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task StartReviewBreakClickCoreAsync(object sender, RoutedEventArgs e)
    {
        await RunReconciliationOperationAsync(ct => _viewModel.StartReviewSelectedBreakAsync(ct));
    }

    private async void OnResolveBreakClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => ResolveBreakClickCoreAsync(sender, e), nameof(OnResolveBreakClick)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task ResolveBreakClickCoreAsync(object sender, RoutedEventArgs e)
    {
        await RunReconciliationOperationAsync(ct => _viewModel.ResolveSelectedBreakAsync(ct));
    }

    private async void OnMatchSelectedReconciliationItemsClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => MatchSelectedReconciliationItemsClickCoreAsync(sender, e), nameof(OnMatchSelectedReconciliationItemsClick)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task MatchSelectedReconciliationItemsClickCoreAsync(object sender, RoutedEventArgs e)
    {
        await RunReconciliationOperationAsync(ct => _viewModel.MatchSelectedReconciliationItemsAsync(ct));
    }

    private async void OnDismissBreakClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => DismissBreakClickCoreAsync(sender, e), nameof(OnDismissBreakClick)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task DismissBreakClickCoreAsync(object sender, RoutedEventArgs e)
    {
        await RunReconciliationOperationAsync(ct => _viewModel.DismissSelectedBreakAsync(ct));
    }

    private async void OnAssignBreakClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => RunReconciliationOperationAsync(ct => _viewModel.AssignSelectedBreakAsync(ct)), nameof(OnAssignBreakClick)).ConfigureAwait(true);

    private async void OnWaiveBreakClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => RunReconciliationOperationAsync(ct => _viewModel.WaiveSelectedBreakAsync(ct)), nameof(OnWaiveBreakClick)).ConfigureAwait(true);

    private async void OnSupersedeBreakClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => RunReconciliationOperationAsync(ct => _viewModel.SupersedeSelectedBreakAsync(ct)), nameof(OnSupersedeBreakClick)).ConfigureAwait(true);

    private async void OnSignOffBreakClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => RunReconciliationOperationAsync(ct => _viewModel.SignOffSelectedBreakAsync(ct)), nameof(OnSignOffBreakClick)).ConfigureAwait(true);

    private async void OnReopenBreakClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => RunReconciliationOperationAsync(ct => _viewModel.ReopenSelectedBreakAsync(ct)), nameof(OnReopenBreakClick)).ConfigureAwait(true);

    private async void OnLoadBreakAuditClick(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => RunReconciliationOperationAsync(ct => _viewModel.LoadSelectedBreakAuditAsync(ct)), nameof(OnLoadBreakAuditClick)).ConfigureAwait(true);

    private void OnPagePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ReconciliationSearchBox.Focus();
            ReconciliationSearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnReconciliationQueuePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ReconciliationDetailTabs.Focus();
            e.Handled = true;
        }
    }

    private void OnReconciliationQueueMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ReconciliationDetailTabs.Focus();
    }

    private async Task RunReconciliationOperationAsync(Func<CancellationToken, Task> operation)
    {
        var focusedElement = Keyboard.FocusedElement as IInputElement;
        var breakQueueScrollState = CaptureScrollState(BreakQueueGrid);
        var runsScrollState = CaptureScrollState(RunsGrid);

        await operation(CancellationToken.None);

        await Dispatcher.InvokeAsync(() =>
        {
            RestoreScrollState(BreakQueueGrid, breakQueueScrollState);
            RestoreScrollState(RunsGrid, runsScrollState);

            if (focusedElement is UIElement element && element.Focusable && element.IsVisible)
            {
                element.Focus();
                return;
            }

            if (_viewModel.SelectedReconciliationQueueIndex == 0)
            {
                BreakQueueGrid.Focus();
            }
            else
            {
                RunsGrid.Focus();
            }
        }, DispatcherPriority.Background);
    }

    private static ScrollState CaptureScrollState(DependencyObject root)
    {
        var scrollViewer = FindDescendant<ScrollViewer>(root);
        return scrollViewer is null
            ? ScrollState.Empty
            : new ScrollState(scrollViewer.HorizontalOffset, scrollViewer.VerticalOffset);
    }

    private static void RestoreScrollState(DependencyObject root, ScrollState state)
    {
        var scrollViewer = FindDescendant<ScrollViewer>(root);
        if (scrollViewer is null)
        {
            return;
        }

        scrollViewer.ScrollToHorizontalOffset(state.HorizontalOffset);
        scrollViewer.ScrollToVerticalOffset(state.VerticalOffset);
    }

    private static TElement? FindDescendant<TElement>(DependencyObject? root)
        where TElement : DependencyObject
    {
        if (root is null)
        {
            return null;
        }

        if (root is TElement element)
        {
            return element;
        }

        var childCount = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < childCount; index++)
        {
            var match = FindDescendant<TElement>(VisualTreeHelper.GetChild(root, index));
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private readonly record struct ScrollState(double HorizontalOffset, double VerticalOffset)
    {
        public static ScrollState Empty => new(0d, 0d);
    }
}
