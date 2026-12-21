using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Meridian.Ui.Services.DataQuality;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Hosts symbol-quality monitoring and issue drilldowns.
/// </summary>
public partial class DataQualityPage : Page
{
    private readonly DataQualityViewModel _viewModel;
    private readonly NavigationService _navigationService;
    private InteractionMode _interactionMode = InteractionMode.None;
    private DataQualityViewModel.RepairPlan? _pendingRepair;
    private Button? _repairOrigin;
    private CancellationTokenSource? _comparisonCts;

    public DataQualityPage(DataQualityViewModel viewModel, NavigationService navigationService)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _navigationService = navigationService ?? throw new ArgumentNullException(nameof(navigationService));
        DataContext = _viewModel;
        InitializeComponent();

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        SizeChanged += (_, _) => RenderTrendChart(_viewModel.TrendPoints);
        _viewModel.TrendChartChanged += (_, _) => RenderTrendChart(_viewModel.TrendPoints);
        _viewModel.DrilldownChanged += (_, _) => ApplyDrilldownHeatmap();
        _viewModel.EvidenceInvalidated += (_, _) => CloseInteractionPanel(restoreFocus: false);
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.StartAsync();
            CommandBar.CommandGroup = BuildCommandGroup();
            RenderTrendChart(_viewModel.TrendPoints);
            ApplyDrilldownHeatmap();
        }
        catch (System.OperationCanceledException)
        {
            // Navigation cancelled the in-flight load before it completed; benign during teardown.
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Page load cancelled during navigation.",
                ("page", GetType().Name));
        }
        catch (System.Exception ex)
        {
            global::Meridian.Wpf.Services.LoggingService.Instance.LogError("Data Quality page failed to load.", ex);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _comparisonCts?.Cancel();
        _viewModel.Stop();
    }

    private void TimeWindow_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (TimeWindowCombo.SelectedItem is ComboBoxItem item && item.Tag is string window)
        {
            _viewModel.SetTimeRange(window);
        }
    }

    private void RepairGap_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string gapId && !string.IsNullOrWhiteSpace(gapId))
        {
            ShowRepairPlan(button, _viewModel.ReviewGapRepairs(gapId));
        }
    }

    private void RepairAllGaps_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button)
            ShowRepairPlan(button, _viewModel.ReviewGapRepairs());
    }

    private void StopGapRepairs_Click(object sender, RoutedEventArgs e) => _viewModel.StopGapRepairs();

    private async void CompareSelectedProvider_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => CompareSelectedProvider_ClickCoreAsync(sender, e), nameof(CompareSelectedProvider_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task CompareSelectedProvider_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSymbolQuality is not { Symbol.Length: > 0 } selected)
        {
            return;
        }

        _comparisonCts?.Cancel();
        using var request = new CancellationTokenSource();
        _comparisonCts = request;
        try
        {
            var comparison = await _viewModel.GetProviderComparisonAsync(selected.Symbol, request.Token);
            if (!request.IsCancellationRequested
                && string.Equals(selected.Symbol, _viewModel.SelectedSymbolQuality?.Symbol, StringComparison.OrdinalIgnoreCase))
            {
                ShowProviderComparisonInspector(comparison);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // A new interaction or navigation superseded this inspection.
        }
        finally
        {
            if (ReferenceEquals(request, _comparisonCts))
                _comparisonCts = null;
        }
    }

    private void SymbolFilter_TextChanged(object sender, TextChangedEventArgs e)
        => _viewModel.ApplySymbolFilter(SymbolFilterBox.Text?.Trim() ?? string.Empty);

    private void ClearSymbolFilter_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(SymbolFilterBox.Text))
        {
            SymbolFilterBox.Text = string.Empty;
        }
        else
        {
            _viewModel.ClearSymbolFilter();
        }
    }

    private void CloseDrilldown_Click(object sender, RoutedEventArgs e)
    {
        SymbolQualityList.SelectedItem = null;
        _viewModel.HideSymbolDrilldown();
    }

    private void SeverityFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        var severity = (SeverityFilterCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "All";
        _viewModel.ApplyAlertFilter(severity);
    }

    private async void AcknowledgeAlert_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => AcknowledgeAlert_ClickCoreAsync(sender, e), nameof(AcknowledgeAlert_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task AcknowledgeAlert_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string alertId)
        {
            await _viewModel.AcknowledgeAlertAsync(alertId);
        }
    }

    private async void AcknowledgeAll_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => AcknowledgeAll_ClickCoreAsync(sender, e), nameof(AcknowledgeAll_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task AcknowledgeAll_ClickCoreAsync(object sender, RoutedEventArgs e)
        => await _viewModel.AcknowledgeAllAlertsAsync();

    private void StopAcknowledgement_Click(object sender, RoutedEventArgs e) => _viewModel.CancelAcknowledgement();

    private void OnCommandBarCommandInvoked(object sender, WorkspaceCommandInvokedEventArgs e)
    {
        switch (e.Command.Id)
        {
            case "RunQualityCheck":
                ShowQualityCheckPanel();
                break;
            case "OpenDataBrowser":
                OpenWorkflow("DataBrowser");
                break;
            case "OpenCollectionSessions":
                OpenWorkflow("CollectionSessions");
                break;
            case "OpenSymbols":
                OpenWorkflow("Symbols");
                break;
        }
    }

    private async void InteractionPrimaryAction_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => InteractionPrimaryAction_ClickCoreAsync(sender, e), nameof(InteractionPrimaryAction_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task InteractionPrimaryAction_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        switch (_interactionMode)
        {
            case InteractionMode.RunQualityCheck:
                var path = InteractionInputBox.Text?.Trim();
                if (string.IsNullOrWhiteSpace(path))
                {
                    InteractionBodyText.Text = "Enter a symbol or path before running the quality check.";
                    return;
                }

                await _viewModel.RunQualityCheckAsync(path);
                CloseInteractionPanel();
                break;
            case InteractionMode.ConfirmRepairs:
                var reviewed = _pendingRepair;
                CloseInteractionPanel();
                await _viewModel.RepairReviewedGapsAsync(reviewed);
                break;
            default:
                CloseInteractionPanel();
                break;
        }
    }

    private void InteractionSecondaryAction_Click(object sender, RoutedEventArgs e) => CloseInteractionPanel();

    private void AnomalyType_Changed(object sender, SelectionChangedEventArgs e)
    {
        var type = (AnomalyTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "All";
        _viewModel.ApplyAnomalyFilter(type);
    }

    private void RenderTrendChart(IReadOnlyList<TrendPoint> points)
    {
        if (points.Count == 0)
        {
            TrendChartLine.Points = new PointCollection();
            TrendChartFill.Points = new PointCollection();
            XAxisLabels.Children.Clear();
            return;
        }

        var width = TrendChart.ActualWidth > 0 ? TrendChart.ActualWidth : 600;
        var height = TrendChart.ActualHeight > 0 ? TrendChart.ActualHeight : 200;
        var maxScore = Math.Max(100, points.Max(p => p.Score));
        var minScore = Math.Min(0, points.Min(p => p.Score));

        var linePoints = new PointCollection();
        var fillPoints = new PointCollection();

        for (var i = 0; i < points.Count; i++)
        {
            var x = i * (width / Math.Max(1, points.Count - 1));
            var normalized = (points[i].Score - minScore) / Math.Max(1, maxScore - minScore);
            var y = height - normalized * height;
            linePoints.Add(new Point(x, y));
            fillPoints.Add(new Point(x, y));
        }

        fillPoints.Add(new Point(width, height));
        fillPoints.Add(new Point(0, height));

        TrendChartLine.Points = linePoints;
        TrendChartFill.Points = fillPoints;

        XAxisLabels.Children.Clear();
        foreach (var label in points.Select(p => p.Label))
        {
            XAxisLabels.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = (Brush)Resources["ConsoleTextMutedBrush"],
                Margin = new Thickness(0, 0, 16, 0)
            });
        }
    }

    private void ApplyDrilldownHeatmap()
    {
        var heatmapCells = new[] { HeatmapCell0, HeatmapCell1, HeatmapCell2, HeatmapCell3, HeatmapCell4, HeatmapCell5, HeatmapCell6 };
        var dayLabels = new[] { HeatmapDay0Label, HeatmapDay1Label, HeatmapDay2Label, HeatmapDay3Label, HeatmapDay4Label, HeatmapDay5Label, HeatmapDay6Label };

        for (var i = 0; i < heatmapCells.Length; i++)
        {
            if (i >= _viewModel.DrilldownHeatmapCells.Count)
            {
                heatmapCells[i].Background = Brushes.Transparent;
                heatmapCells[i].ToolTip = null;
                dayLabels[i].Text = string.Empty;
                continue;
            }

            var cell = _viewModel.DrilldownHeatmapCells[i];
            dayLabels[i].Text = cell.Label;
            heatmapCells[i].Background = cell.Tone switch
            {
                DataQualityVisualTones.Success => new SolidColorBrush(Color.FromArgb(200, 63, 185, 80)),
                DataQualityVisualTones.Info => new SolidColorBrush(Color.FromArgb(200, 78, 201, 176)),
                DataQualityVisualTones.Warning => new SolidColorBrush(Color.FromArgb(200, 227, 179, 65)),
                DataQualityVisualTones.Muted => new SolidColorBrush(Color.FromArgb(120, 139, 148, 158)),
                _ => new SolidColorBrush(Color.FromArgb(200, 244, 67, 54))
            };
            heatmapCells[i].ToolTip = cell.Tooltip;
        }
    }

    private static WorkspaceCommandGroup BuildCommandGroup()
        => new()
        {
            PrimaryCommands =
            [
                new WorkspaceCommandItem { Id = "RunQualityCheck", Label = "Run quality check", Description = "Run a quality check for a symbol or file path.", Glyph = "\uE9D5" }
            ],
            SecondaryCommands =
            [
                new WorkspaceCommandItem { Id = "OpenDataBrowser", Label = "Open data browser", Description = "Open data browser in the current shell workflow when possible.", Glyph = "\uE721" },
                new WorkspaceCommandItem { Id = "OpenCollectionSessions", Label = "Open collection sessions", Description = "Open collection sessions in workspace routing.", Glyph = "\uE91C" },
                new WorkspaceCommandItem { Id = "OpenSymbols", Label = "Open symbols", Description = "Open symbols page in workspace routing.", Glyph = "\uE8D2" }
            ]
        };

    private void ShowQualityCheckPanel()
    {
        CloseInteractionPanel(restoreFocus: false);
        _interactionMode = InteractionMode.RunQualityCheck;
        InteractionTitleText.Text = "Run quality check";
        InteractionBodyText.Text = "Enter a symbol or path to run quality checks without leaving this workspace.";
        InteractionInputBox.Text = "SPY";
        InteractionInputBox.Visibility = Visibility.Visible;
        InteractionItemsList.Visibility = Visibility.Collapsed;
        InteractionPrimaryActionButton.Content = "Run";
        InteractionSecondaryActionButton.Content = "Cancel";
        InteractionSecondaryActionButton.Visibility = Visibility.Visible;
        WorkspaceInteractionPanel.Visibility = Visibility.Visible;
    }

    private void ShowRepairPlan(Button origin, DataQualityViewModel.RepairPlan? plan)
    {
        CloseInteractionPanel(restoreFocus: false);
        if (plan is null)
            return;
        _interactionMode = InteractionMode.ConfirmRepairs;
        _pendingRepair = plan;
        _repairOrigin = origin;
        InteractionTitleText.Text = $"Review gap repairs · {plan.Targets.Count} eligible · {plan.ExcludedCount} excluded";
        InteractionBodyText.Text = "Requests can consume provider quota and write historical data. Only the gaps below will be requested. A changed gap or an unconfirmed result stops the batch.";
        InteractionInputBox.Visibility = Visibility.Collapsed;
        InteractionItemsList.ItemsSource = plan.Targets.Select(target =>
            $"{target.Symbol} · {target.Provider} · {target.From.UtcDateTime:yyyy-MM-dd HH:mm:ss.FFFFFFF} to {target.To.UtcDateTime:yyyy-MM-dd HH:mm:ss.FFFFFFF} UTC\n" +
            $"Gap {target.GapId} · Revision {target.DashboardVersion}").ToArray();
        AutomationProperties.SetName(InteractionItemsList, "Reviewed gaps and dashboard revisions");
        InteractionItemsList.Visibility = Visibility.Visible;
        InteractionPrimaryActionButton.Content = $"Request repairs ({plan.Targets.Count})";
        InteractionSecondaryActionButton.Content = "Cancel";
        InteractionSecondaryActionButton.Visibility = Visibility.Visible;
        WorkspaceInteractionPanel.Visibility = Visibility.Visible;
        WorkspaceInteractionPanel.BringIntoView();
        InteractionSecondaryActionButton.Focus();
    }

    private void ShowProviderComparisonInspector(DataQualityProviderComparisonPresentation comparison)
    {
        _pendingRepair = null;
        _repairOrigin = null;
        AutomationProperties.SetName(InteractionItemsList, "Provider observations and recorded differences");
        _interactionMode = InteractionMode.ShowComparison;
        var lines = comparison.Providers.Select(provider => provider.EvidenceText)
            .Concat(comparison.Disagreements.Select(difference => difference.EvidenceText))
            .ToArray();
        InteractionTitleText.Text = $"Source agreement · {comparison.Symbol} · {comparison.StatusText}";
        InteractionBodyText.Text = string.Join(
            Environment.NewLine,
            new[] { comparison.ScopeText, comparison.ExplanationText, comparison.CoverageText, comparison.ComparedAtText, comparison.MethodText }
                .Where(text => !string.IsNullOrWhiteSpace(text)));
        InteractionItemsList.ItemsSource = lines;
        InteractionInputBox.Visibility = Visibility.Collapsed;
        InteractionItemsList.Visibility = lines.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        InteractionPrimaryActionButton.Content = "Close";
        InteractionSecondaryActionButton.Visibility = Visibility.Collapsed;
        WorkspaceInteractionPanel.Visibility = Visibility.Visible;
        WorkspaceInteractionPanel.BringIntoView();
        InteractionPrimaryActionButton.Focus();
    }

    private void CloseInteractionPanel(bool restoreFocus = true)
    {
        _comparisonCts?.Cancel();
        var returnToComparison = _interactionMode == InteractionMode.ShowComparison;
        _interactionMode = InteractionMode.None;
        _pendingRepair = null;
        var repairOrigin = _repairOrigin;
        _repairOrigin = null;
        InteractionTitleText.Text = string.Empty;
        InteractionBodyText.Text = string.Empty;
        InteractionInputBox.Text = string.Empty;
        InteractionItemsList.ItemsSource = null;
        WorkspaceInteractionPanel.Visibility = Visibility.Collapsed;
        if (restoreFocus && returnToComparison)
            CompareSelectedButton.Focus();
        else if (restoreFocus && repairOrigin?.IsVisible == true)
            repairOrigin.Focus();
    }

    private void OpenWorkflow(string pageTag)
    {
        if (WorkspaceShellChromeState.GetIsHostedInWorkspaceShell(this))
        {
            _navigationService.NavigateTo("DataShell");
            return;
        }

        _navigationService.NavigateTo(pageTag);
    }

    private enum InteractionMode
    {
        None,
        RunQualityCheck,
        ConfirmRepairs,
        ShowComparison
    }
}
