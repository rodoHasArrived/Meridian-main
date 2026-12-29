using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Controls;

/// <summary>Owns only view lifetime and refresh wiring; the projection lives in the view model.</summary>
public partial class EffectiveConfigurationPanel : UserControl
{
    private readonly EffectiveConfigurationViewModel _model = new(
        ct => WpfRemoteWorkstationClient.Instance
            .GetWithResponseAsync<EffectiveConfigurationResponseDto>(UiApiRoutes.ConfigEffective, ct),
        async ct =>
        {
            var response = await WpfRemoteWorkstationClient.Instance
                .GetWithResponseAsync<ConfigurationChangeStatus>("/api/config/changes", ct).ConfigureAwait(false);
            return response.Success ? response.Data : null;
        });
    private CancellationTokenSource? _lifetime;

    public EffectiveConfigurationPanel()
    {
        InitializeComponent();
        PanelRoot.DataContext = _model;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_lifetime is not null)
            return;
        _lifetime = new CancellationTokenSource();
        ConfigService.Instance.ConfigurationSaved += OnConfigurationSaved;
        await RefreshAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ConfigService.Instance.ConfigurationSaved -= OnConfigurationSaved;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _model.CancelPending();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OnConfigurationSaved(object? sender, EventArgs e)
    {
        if (_lifetime is null)
            return;
        _ = Dispatcher.InvokeAsync(async () => await RefreshAsync());
    }

    private Task RefreshAsync() => _lifetime is null
        ? Task.CompletedTask
        : _model.RefreshAsync(_lifetime.Token);
}
