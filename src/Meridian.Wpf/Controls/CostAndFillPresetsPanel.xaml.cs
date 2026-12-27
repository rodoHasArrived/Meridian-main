using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Controls;

/// <summary>Owns only view lifetime and the API seam; editing state lives in the view model.</summary>
public partial class CostAndFillPresetsPanel : UserControl
{
    private readonly CostAndFillPresetsViewModel _model = new(
        ct => WpfRemoteWorkstationClient.Instance
            .GetWithResponseAsync<CostAndFillPresetCatalogDto>(UiApiRoutes.StrategyCostAndFillPresets, ct),
        (request, ct) => WpfRemoteWorkstationClient.Instance
            .PostWithResponseAsync<CostAndFillPresetDto>(UiApiRoutes.StrategyCostAndFillPresets, request, ct),
        (presetId, request, ct) => WpfRemoteWorkstationClient.Instance.PutWithResponseAsync<CostAndFillPresetDto>(
            UiApiRoutes.StrategyCostAndFillPresetById.Replace("{presetId}", Uri.EscapeDataString(presetId), StringComparison.Ordinal),
            request, ct),
        (request, ct) => WpfRemoteWorkstationClient.Instance
            .PutWithResponseAsync<CostAndFillPresetDto>(UiApiRoutes.StrategyCostAndFillPresetDefault, request, ct));
    private CancellationTokenSource? _lifetime;

    public CostAndFillPresetsPanel()
    {
        InitializeComponent();
        PanelRoot.DataContext = _model;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_lifetime is not null)
            return;
        _lifetime = new CancellationTokenSource();
        await _model.RefreshAsync(_lifetime.Token);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _model.CancelPending();
    }
}
