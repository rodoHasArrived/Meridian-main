using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Meridian.Wpf.Contracts;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Views;

/// <summary>
/// Backtesting page — three-panel layout with configuration, equity curve, and results tabs.
/// </summary>
public partial class BacktestPage : Page
{
    private readonly BacktestViewModel _viewModel;
    private readonly NotifyCollectionChangedEventHandler _equityCurvePointsChangedHandler;

    private readonly IRemoteWorkstationClient? _economicClient;

    public BacktestPage(BacktestViewModel viewModel, IRemoteWorkstationClient? economicClient = null)
    {
        _viewModel = viewModel;
        _economicClient = economicClient;
        _equityCurvePointsChangedHandler = (_, _) => RenderEquityCurve();
        InitializeComponent();
        DataContext = _viewModel;
        EconomicResearchButton.IsEnabled = ComposedResearchButton.IsEnabled = _economicClient is not null;
    }

    private void OpenEconomicResearch(object sender, RoutedEventArgs e)
    {
        if (_economicClient is null)
            return;
        var dialog = new FredEconomicResearchDialog(_economicClient) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
    }

    private void OpenComposedResearch(object sender, RoutedEventArgs e)
    {
        if (_economicClient is null)
            return;
        new ComposedStrategyResearchDialog(_economicClient) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _viewModel.EquityCurvePoints.CollectionChanged -= _equityCurvePointsChangedHandler;
            _viewModel.EquityCurvePoints.CollectionChanged += _equityCurvePointsChangedHandler;
            await _viewModel.ActivateAsync();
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
            global::Meridian.Wpf.Services.LoggingService.Instance.LogError("Backtest page failed to load.", ex);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel.EquityCurvePoints.CollectionChanged -= _equityCurvePointsChangedHandler;
        _viewModel.Deactivate();
    }

    /// <summary>
    /// Re-renders the equity curve Polyline from the current EquityCurvePoints collection.
    /// Called on the UI thread whenever a new progress event is dispatched.
    /// </summary>
    private void RenderEquityCurve()
    {
        var points = _viewModel.EquityCurvePoints;
        if (points.Count < 2)
            return;

        var w = EquityCanvas.ActualWidth;
        var h = EquityCanvas.ActualHeight;
        if (w <= 0 || h <= 0)
            return;

        var minVal = points.Min(p => p.Value);
        var maxVal = points.Max(p => p.Value);
        var range = maxVal - minVal;
        if (range < 1.0)
            range = 1.0;

        var ptCount = points.Count;
        var collection = new PointCollection(ptCount);
        for (var i = 0; i < ptCount; i++)
        {
            var x = (double)i / (ptCount - 1) * w;
            var y = h - (points[i].Value - minVal) / range * (h - 8) - 4;
            collection.Add(new Point(x, y));
        }
        EquityPolyline.Points = collection;
    }
}
