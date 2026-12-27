using Meridian.Contracts.Api;
using Meridian.Ui.Services;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Wpf.Services;

/// <summary>What a desk safety command actually did.</summary>
/// <param name="Succeeded">Whether the receipt confirms the requested outcome.</param>
/// <param name="Message">Operator-facing verdict. Missing confirmation leaves the outcome unknown.</param>
public readonly record struct SafetyCommandOutcome(bool Succeeded, string Message)
{
    public ExecutionSafetyReceipt? Receipt { get; init; }

    public static SafetyCommandOutcome FromReceipt(ExecutionSafetyReceipt receipt) =>
        new(receipt.Succeeded, receipt.Message) { Receipt = receipt };

    public static SafetyCommandOutcome Failed(string commandLabel) =>
        FromReceipt(ExecutionSafetyReceipt.Unconfirmed(commandLabel));
}

/// <summary>
/// The desk safety commands the WPF Trading command bar issues, routed to the same shared
/// execution service the browser workstation calls.
/// </summary>
/// <remarks>
/// This client exists because the WPF lane had no execution-control access at all. Its Pause,
/// Stop, Flatten, Cancel All, and Acknowledge Risk commands each resolved to a pane-layout change
/// and a confirmation message, so an operator could press Cancel All during an incident, read
/// "Cancel-all review opened", and believe the book was being cancelled while nothing had been
/// asked of any broker.
/// </remarks>
public interface IExecutionSafetyControlClient
{
    /// <summary>A receipt from the previous service must leave the active desk.</summary>
    event EventHandler<ServiceUrlChangedEventArgs>? ServiceUrlChanged;

    /// <summary>Cancels the open book through the shared kill-switch sweep.</summary>
    Task<SafetyCommandOutcome> CancelAllOrdersAsync(CancellationToken ct = default);

    /// <summary>
    /// Opens the execution circuit breaker, which halts new submissions and issues the
    /// cancel-all sweep server-side.
    /// </summary>
    Task<SafetyCommandOutcome> HaltTradingAsync(string reason, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class ExecutionSafetyControlClient : IExecutionSafetyControlClient
{
    private readonly ApiClientService _apiClient;

    public ExecutionSafetyControlClient(ApiClientService apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
    }

    /// <inheritdoc />
    public event EventHandler<ServiceUrlChangedEventArgs>? ServiceUrlChanged
    {
        add => _apiClient.ServiceUrlChanged += value;
        remove => _apiClient.ServiceUrlChanged -= value;
    }

    /// <inheritdoc />
    public async Task<SafetyCommandOutcome> CancelAllOrdersAsync(CancellationToken ct = default)
    {
        var endpoint = _apiClient.Configuration;
        var response = await _apiClient
            .PostAtEndpointOnceAsync<TradingActionResult>(endpoint, UiApiRoutes.ExecutionOrdersCancelAll, body: null, ct)
            .ConfigureAwait(false);

        return _apiClient.Configuration == endpoint
            ? SafetyCommandOutcome.FromReceipt(ExecutionSafetyReceipt.FromCancelAll(response))
            : SafetyCommandOutcome.Failed("Cancel All");
    }

    /// <inheritdoc />
    public async Task<SafetyCommandOutcome> HaltTradingAsync(string reason, CancellationToken ct = default)
    {
        var endpoint = _apiClient.Configuration;
        var response = await _apiClient
            .PostAtEndpointOnceAsync<ExecutionSafetyReceipt.StopResponse>(
                endpoint, UiApiRoutes.ExecutionControlsCircuitBreaker,
                new UpdateExecutionCircuitBreakerRequest(IsOpen: true, Reason: reason),
                ct)
            .ConfigureAwait(false);

        return _apiClient.Configuration == endpoint
            ? SafetyCommandOutcome.FromReceipt(ExecutionSafetyReceipt.FromStop(response))
            : SafetyCommandOutcome.Failed("Stop");
    }
}
