using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;

namespace Meridian.Wpf.ViewModels.Settings;

/// <summary>
/// Whether anything is routed to the selected connection, and the bindings setup may add or remove. The server
/// decides what is offered; order capabilities never are.
/// </summary>
public sealed partial class ProviderOwnershipAdministrationViewModel
{
    private readonly Dictionary<string, ProviderConnectionCapabilityReportDto> _routing = new(StringComparer.OrdinalIgnoreCase);

    private ProviderBindingChoice? _selectedBinding;

    public IAsyncRelayCommand RouteCommand { get; }

    public IAsyncRelayCommand RemoveBindingCommand { get; }

    /// <summary>The bindings retained for the selected connection.</summary>
    public IReadOnlyList<ProviderBindingChoice> Bindings { get; private set; } = [];

    public bool HasBindings => Bindings.Count > 0;

    public ProviderBindingChoice? SelectedBinding
    {
        get => _selectedBinding;
        set
        {
            if (Equals(_selectedBinding, value))
                return;
            _selectedBinding = value;
            RaisePropertyChanged(nameof(SelectedBinding));
            RaisePropertyChanged(nameof(BindingRemovalText));
            RemoveBindingCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>What removing the selected binding would do, shown before it is removed.</summary>
    public string BindingRemovalText => SelectedBinding is { } binding
        ? binding.CanRemove ? $"If you remove it: {binding.RemoveNote}" : binding.RemoveNote
        : "Select a binding to see what removing it would do.";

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
        "Bound" => "Bound",
        "BackupOnly" => "Backup only",
        "Blocked" => "Bound, but unusable",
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

    /// <summary>What may be bound depends on which accounts sync, so it is read again after they are saved.</summary>
    private async Task RefreshRoutingAsync(CancellationToken ct)
    {
        var generation = _generation;
        var reports = await ReadRoutingAsync(ct).ConfigureAwait(true);
        if (generation == _generation)
            SetRouting(reports);
    }

    private void SetRouting(IEnumerable<ProviderConnectionCapabilityReportDto> reports)
    {
        _routing.Clear();
        foreach (var report in reports)
            _routing[report.ConnectionId] = report;
        RaiseRoutingChanged();
    }

    private Task RouteAsync()
        => SelectedConnection is { } connection && OfferedCapabilities is { Length: > 0 } capabilities
            ? ChangeRoutingAsync(connection, "Adding routing…",
                $"Bound {string.Join(", ", capabilities)} to {connection.ConnectionId}.",
                ct => _client.BindCapabilitiesAsync(connection.ConnectionId, new BindProviderConnectionCapabilitiesRequest(capabilities), ct))
            : Task.CompletedTask;

    private Task RemoveBindingAsync()
        => SelectedConnection is { } connection && SelectedBinding is { CanRemove: true } binding
            ? ChangeRoutingAsync(connection, "Removing the binding…",
                $"Removed the {binding.Capability} binding from {connection.ConnectionId}.",
                ct => _client.UnbindCapabilityAsync(connection.ConnectionId, binding.BindingId, ct))
            : Task.CompletedTask;

    private async Task ChangeRoutingAsync(ProviderConnectionDto connection, string progress, string done,
        Func<CancellationToken, Task<ApiResponse<ProviderConnectionCapabilityReportDto>>> send)
    {
        var generation = Begin(progress);
        try
        {
            var response = await send(_operation!.Token).ConfigureAwait(true);
            if (generation != _generation)
                return;
            if (!response.Success || response.Data is null)
            { StatusText = Refused("The routing was not confirmed; load owned connections before trying again", response); return; }
            if (!string.Equals(response.Data.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The answer names another connection.");
            _routing[connection.ConnectionId] = response.Data;
            RaiseRoutingChanged();
            StatusText = done;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (generation == _generation) StatusText = $"The routing was not confirmed; load owned connections before trying again: {ex.Message}"; }
        finally { End(generation); }
    }

    private void RaiseRoutingChanged()
    {
        Bindings = SelectedRouting?.Bindings.Select(static binding => new ProviderBindingChoice(
            binding.BindingId,
            binding.Capability,
            $"{binding.Capability}{(binding.Enabled ? string.Empty : " (turned off)")}, priority {binding.Priority}, "
                + (binding.Limit is null ? "no limit" : $"limited to {binding.Limit}")
                + (string.IsNullOrWhiteSpace(binding.Notes) ? string.Empty : $". {binding.Notes}"),
            binding.CanRemove,
            binding.RemoveNote)).ToArray() ?? [];
        SelectedBinding = null;
        RaisePropertyChanged(nameof(Bindings));
        RaisePropertyChanged(nameof(HasBindings));
        RaisePropertyChanged(nameof(RoutingText));
        RaisePropertyChanged(nameof(HasRoutingOffer));
        RaisePropertyChanged(nameof(RoutingOfferText));
        RouteCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>One retained binding as listed for the selected connection.</summary>
public sealed record ProviderBindingChoice(string BindingId, string Capability, string Label, bool CanRemove, string RemoveNote);
