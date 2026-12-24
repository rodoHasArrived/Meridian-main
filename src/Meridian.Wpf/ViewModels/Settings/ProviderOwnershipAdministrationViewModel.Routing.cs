using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;

namespace Meridian.Wpf.ViewModels.Settings;

/// <summary>
/// Whether anything is routed to the selected connection, and the bindings setup may add. The server
/// decides what is offered; order capabilities never are.
/// </summary>
public sealed partial class ProviderOwnershipAdministrationViewModel
{
    private readonly Dictionary<string, ProviderConnectionCapabilityReportDto> _routing = new(StringComparer.OrdinalIgnoreCase);

    public IAsyncRelayCommand RouteCommand { get; }

    private ProviderConnectionCapabilityReportDto? SelectedRouting
        => SelectedConnection is { } connection ? _routing.GetValueOrDefault(connection.ConnectionId) : null;

    private string[] OfferedCapabilities
        => SelectedRouting?.Capabilities.Where(static row => row.CanBind).Select(static row => row.Capability).ToArray() ?? [];

    public string RoutingText => SelectedConnection is null
        ? string.Empty
        : SelectedRouting?.Routing is { } routing
            ? $"{RoutingTitle(routing.State)}. {routing.Summary}"
            : "Whether this connection is routed could not be read. Load owned connections again.";

    public bool HasRoutingOffer => OfferedCapabilities.Length > 0;

    public string RoutingOfferText => HasRoutingOffer
        ? "Can be routed to this connection: " + string.Join("; ",
            SelectedRouting!.Capabilities.Where(static row => row.CanBind).Select(static row => $"{row.Capability} ({row.BindNote})"))
        : string.Empty;

    private static string RoutingTitle(string state) => state switch
    {
        "Routed" => "Routed",
        "BackupOnly" => "Backup only",
        "Blocked" => "Bound, but not routed",
        "NotRouted" => "Saved, not routed",
        "NothingToRoute" => "Nothing to route",
        "Disabled" => "Disabled, not routed",
        _ => state
    };

    /// <summary>A failed read leaves the connections usable; their routing then says it could not be read.</summary>
    private async Task<IReadOnlyList<ProviderConnectionCapabilityReportDto>> ReadRoutingAsync(CancellationToken ct)
    {
        try
        {
            var response = await _client.GetConnectionCapabilitiesAsync(ct).ConfigureAwait(true);
            // A manifest connection may share an identifier; it is another connection and is never routed.
            return response is { Success: true, Data: { } reports } ? reports.Where(static report => report.Source is null).ToArray() : [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private void SetRouting(IEnumerable<ProviderConnectionCapabilityReportDto> reports)
    {
        _routing.Clear();
        foreach (var report in reports)
            _routing[report.ConnectionId] = report;
        RaiseRoutingChanged();
    }

    private async Task RouteAsync()
    {
        if (SelectedConnection is not { } connection || OfferedCapabilities is not { Length: > 0 } capabilities)
            return;
        var generation = Begin("Adding routing…");
        try
        {
            var response = await _client.BindCapabilitiesAsync(connection.ConnectionId,
                new BindProviderConnectionCapabilitiesRequest(capabilities), _operation!.Token).ConfigureAwait(true);
            if (generation != _generation)
                return;
            if (!response.Success || response.Data is null)
            { StatusText = Refused("The routing was not confirmed; load owned connections before trying again", response); return; }
            if (!string.Equals(response.Data.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The answer names another connection.");
            _routing[connection.ConnectionId] = response.Data;
            RaiseRoutingChanged();
            StatusText = $"Routed {string.Join(", ", capabilities)} to {connection.ConnectionId}.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (generation == _generation) StatusText = $"The routing was not confirmed; load owned connections before trying again: {ex.Message}"; }
        finally { End(generation); }
    }

    private void RaiseRoutingChanged()
    {
        RaisePropertyChanged(nameof(RoutingText));
        RaisePropertyChanged(nameof(HasRoutingOffer));
        RaisePropertyChanged(nameof(RoutingOfferText));
        RouteCommand.NotifyCanExecuteChanged();
    }
}
