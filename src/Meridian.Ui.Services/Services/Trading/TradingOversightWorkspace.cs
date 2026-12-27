using System.Globalization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services.Trading;

/// <summary>The part of <c>GET /api/workstation/trading</c> the desktop order list reads.</summary>
/// <remarks>Other payload sections are ignored on deserialization; they are not needed to list working orders.</remarks>
public sealed record TradingOrdersView(
    IReadOnlyList<WorkstationTradingOrderRow>? OpenOrders,
    WorkstationManualOrderEntry? ManualOrderEntry = null,
    bool? OrdersAvailable = null,
    Guid? FundAccountId = null);

/// <summary>A registered live strategy and its lifecycle state, as <c>GET /api/strategies/status</c> returns it.</summary>
public sealed record StrategyLifecycleStatus(string StrategyId, string Status);

/// <summary>Read-only trading oversight routes: working orders, strategy status and the pause/stop preview.</summary>
public interface IWorkstationTradingOversightApiClient
{
    Task<ApiResponse<TradingOrdersView>> GetWorkingOrdersAsync(CancellationToken ct = default);

    Task<ApiResponse<List<StrategyLifecycleStatus>>> GetStrategyStatusesAsync(CancellationToken ct = default);

    /// <param name="strategyId">The registered strategy to preview.</param>
    /// <param name="action"><see cref="StrategyInterventionTokens.ActionPause"/> or <see cref="StrategyInterventionTokens.ActionStop"/>.</param>
    /// <param name="ct">Cancels the read.</param>
    Task<ApiResponse<StrategyInterventionPreviewDto>> GetInterventionPreviewAsync(string strategyId, string action, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class WorkstationTradingOversightApiClient(ApiClientService apiClient) : IWorkstationTradingOversightApiClient
{
    public Task<ApiResponse<TradingOrdersView>> GetWorkingOrdersAsync(CancellationToken ct = default)
        => apiClient.GetWithResponseAsync<TradingOrdersView>(UiApiRoutes.WorkstationTrading, ct);

    public Task<ApiResponse<List<StrategyLifecycleStatus>>> GetStrategyStatusesAsync(CancellationToken ct = default)
        => apiClient.GetWithResponseAsync<List<StrategyLifecycleStatus>>("/api/strategies/status", ct);

    public Task<ApiResponse<StrategyInterventionPreviewDto>> GetInterventionPreviewAsync(string strategyId, string action, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        return apiClient.GetWithResponseAsync<StrategyInterventionPreviewDto>(
            $"/api/strategies/{Uri.EscapeDataString(strategyId)}/intervention-preview?action={Uri.EscapeDataString(action)}", ct);
    }
}

/// <summary>One working order with the authority that created it.</summary>
public sealed record WorkingOrderRow(
    string OrderId,
    string Symbol,
    string Side,
    string Type,
    string Quantity,
    string LimitPrice,
    string Status,
    string SubmittedAt,
    string Origin,
    string OriginDescription);

/// <summary>One effect line of the pause/stop preview, as the server states it.</summary>
public sealed record InterventionEffectRow(string AppliesLabel, string Text);

/// <summary>An order the preview lists (working or waiting for risk approval).</summary>
public sealed record InterventionOrderRow(string Symbol, string Side, string Type, string QuantityText, string Status, string Detail);

/// <summary>
/// Desktop trading oversight: the working-order list with each order's origin, and the server's
/// read-only preview of what pausing or stopping a strategy would act on and leave in place.
/// <para>
/// The desktop shows the server's preview as given and never restates it. It does not send pause or
/// stop: those commands stay in the browser trading screen, where the confirmation consumes this
/// same preview. A working-order population the server did not confirm as readable is reported as
/// unavailable, never as an empty book.
/// </para>
/// </summary>
public sealed class TradingOversightWorkspace(IWorkstationTradingOversightApiClient client)
{
    public const string NotAvailable = "Not available";

    private readonly IWorkstationTradingOversightApiClient _client = client ?? throw new ArgumentNullException(nameof(client));

    public IReadOnlyList<WorkingOrderRow> Orders { get; private set; } = [];

    public string OrdersStatus { get; private set; } = "Working orders have not been loaded.";

    public string ManualOrderEntryText { get; private set; } = string.Empty;

    public IReadOnlyList<StrategyLifecycleStatus> Strategies { get; private set; } = [];

    public string StrategiesStatus { get; private set; } = "Strategies have not been loaded.";

    public StrategyInterventionPreviewDto? Preview { get; private set; }

    public string PreviewHeadline { get; private set; } = "Select a strategy and an action to preview.";

    public string PreviewCommandText { get; private set; } = string.Empty;

    public IReadOnlyList<InterventionEffectRow> PreviewEffects { get; private set; } = [];

    public string WorkingOrdersSummary { get; private set; } = string.Empty;

    public IReadOnlyList<InterventionOrderRow> PreviewOrders { get; private set; } = [];

    public string ApprovalQueueSummary { get; private set; } = string.Empty;

    public string PositionsSummary { get; private set; } = string.Empty;

    public string AuthorizationSummary { get; private set; } = string.Empty;

    public IReadOnlyList<string> PreviewWarnings { get; private set; } = [];

    /// <summary>Short label matching the browser's Origin column.</summary>
    public static string OriginLabel(string? origin) => origin switch
    {
        null or "" => NotAvailable,
        "OperatorTicket" => "Ticket",
        "PositionAction" => "Position",
        "EscalationRelease" => "Release",
        "StrategyRun" => "Strategy",
        "Unattributed" => "Untyped",
        _ => origin
    };

    public static string OriginDescription(string? origin) => origin switch
    {
        null or "" => "The server did not report how this order was created.",
        "OperatorTicket" => "A manual order ticket submitted by an authenticated operator.",
        "PositionAction" => "A close or upsize action an operator took on an existing position.",
        "EscalationRelease" => "A risk-escalated order released by an approver.",
        "StrategyRun" => "An order generated by a running strategy.",
        "Unattributed" => "A legacy order that carries no typed authority.",
        _ => $"Origin reported as {origin}."
    };

    public async Task LoadOrdersAsync(CancellationToken ct = default)
    {
        OrdersStatus = "Loading working orders…";
        var response = await _client.GetWorkingOrdersAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!response.Success || response.Data is null)
        {
            Orders = [];
            ManualOrderEntryText = string.Empty;
            OrdersStatus = Failure(response, "working orders");
            return;
        }

        var view = response.Data;
        ManualOrderEntryText = view.ManualOrderEntry switch
        {
            null => string.Empty,
            { Available: true } => "Manual orders are available on the active routing path.",
            { } entry => $"Manual orders are not available: {entry.Reason ?? entry.ReasonCode ?? "no reason given"}."
        };

        if (view.OrdersAvailable != true)
        {
            // Only an explicit true establishes a readable order population; an empty list without it is not an empty book.
            Orders = [];
            OrdersStatus = "The order manager did not supply a readable order population, so working orders are unknown — not zero.";
            return;
        }

        Orders = (view.OpenOrders ?? [])
            .Select(static order => new WorkingOrderRow(
                order.OrderId, order.Symbol, order.Side, order.Type, order.Quantity, order.LimitPrice, order.Status, order.SubmittedAt,
                OriginLabel(order.Origin), OriginDescription(order.Origin)))
            .ToArray();
        OrdersStatus = Orders.Count == 0
            ? "No working orders."
            : $"{Orders.Count} working order(s); {Orders.Count(static order => order.Origin == "Strategy")} from strategies.";
    }

    public async Task LoadStrategiesAsync(CancellationToken ct = default)
    {
        var response = await _client.GetStrategyStatusesAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!response.Success || response.Data is null)
        {
            Strategies = [];
            StrategiesStatus = Failure(response, "strategies");
            return;
        }

        Strategies = response.Data.OrderBy(static strategy => strategy.StrategyId, StringComparer.OrdinalIgnoreCase).ToArray();
        StrategiesStatus = Strategies.Count == 0 ? "No live strategies are registered." : $"{Strategies.Count} registered strateg{(Strategies.Count == 1 ? "y" : "ies")}.";
    }

    /// <summary>Reads the server's preview. Read-only: nothing is paused or stopped.</summary>
    public async Task PreviewAsync(string? strategyId, string action, CancellationToken ct = default)
    {
        ClearPreview();
        if (string.IsNullOrWhiteSpace(strategyId))
        {
            PreviewHeadline = "Select a strategy to preview.";
            return;
        }

        if (action is not (StrategyInterventionTokens.ActionPause or StrategyInterventionTokens.ActionStop))
        {
            PreviewHeadline = "Preview pause or stop.";
            return;
        }

        PreviewHeadline = $"Reading what {action} would do to {strategyId}…";
        var response = await _client.GetInterventionPreviewAsync(strategyId, action, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!response.Success || response.Data is null)
        {
            PreviewHeadline = response.StatusCode switch
            {
                404 => $"{strategyId} is not registered with the strategy lifecycle manager.",
                503 => "The strategy lifecycle manager is not active on this server.",
                _ => Failure(response, "the preview")
            };
            return;
        }

        var preview = response.Data;
        if (!string.Equals(preview.StrategyId, strategyId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(preview.Action, action, StringComparison.OrdinalIgnoreCase))
        {
            PreviewHeadline = "The server returned a preview for a different strategy or action. Preview again.";
            return;
        }

        Preview = preview;
        var verb = action == StrategyInterventionTokens.ActionPause ? "Pause" : "Stop";
        PreviewHeadline = $"{verb} preview for {preview.StrategyId} ({preview.Status}"
            + (preview.RunId is null ? ", no current run" : $", run {preview.RunId} {preview.RunMode}")
            + $"), observed {preview.ObservedAt.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC.";
        PreviewCommandText = preview.CommandAccepted
            ? $"The server would accept {action} now. Send it from the browser trading screen; the desktop does not send it."
            : $"The server would refuse {action}: {preview.CommandRefusal ?? "no reason given"}";
        PreviewEffects = (preview.Effects ?? [])
            .Select(static effect => new InterventionEffectRow(effect.Applies switch
            {
                StrategyInterventionTokens.EffectWill => "Will",
                StrategyInterventionTokens.EffectWillNot => "Will not",
                StrategyInterventionTokens.EffectBlocks => "Blocks",
                _ => effect.Applies
            }, effect.Text))
            .ToArray();
        WorkingOrdersSummary = Section("Working orders", preview.WorkingOrders.State, preview.WorkingOrders.Count, preview.WorkingOrders.Detail);
        ApprovalQueueSummary = Section("Waiting for risk approval", preview.ApprovalQueue.State, preview.ApprovalQueue.Count, preview.ApprovalQueue.Detail);
        PositionsSummary = Section("Positions", preview.Positions.State, preview.Positions.Count, preview.Positions.Detail)
            + (preview.Positions.RowsWithheld ? " Rows withheld." : string.Empty);
        AuthorizationSummary = $"Live authorization: {preview.Authorization.Detail}";
        PreviewOrders = (preview.WorkingOrders.Orders ?? [])
            .Select(static order => new InterventionOrderRow(order.Symbol, order.Side, order.Type,
                $"{Quantity(order.RemainingQuantity)} of {Quantity(order.Quantity)} remaining", order.Status,
                order.LimitPrice is { } limit ? "Limit " + Quantity(limit) : string.Empty))
            .Concat((preview.ApprovalQueue.Orders ?? [])
                .Select(static held => new InterventionOrderRow(held.Symbol, held.Side, held.Type, Quantity(held.Quantity),
                    held.Status, "Waiting for risk approval: " + held.Reason)))
            .ToArray();
        PreviewWarnings = preview.Warnings ?? [];
    }

    private void ClearPreview()
    {
        Preview = null;
        PreviewCommandText = string.Empty;
        PreviewEffects = [];
        WorkingOrdersSummary = string.Empty;
        PreviewOrders = [];
        ApprovalQueueSummary = string.Empty;
        PositionsSummary = string.Empty;
        AuthorizationSummary = string.Empty;
        PreviewWarnings = [];
    }

    /// <summary>A preview section: an observed count, an observed empty set, or the reason it is unknown.</summary>
    private static string Section(string label, string state, int? count, string detail) => state switch
    {
        StrategyInterventionTokens.Observed => $"{label}: {count?.ToString(CultureInfo.InvariantCulture) ?? "count not reported"}. {detail}",
        StrategyInterventionTokens.ObservedEmpty => $"{label}: none. {detail}",
        StrategyInterventionTokens.NotApplicable => $"{label}: not applicable. {detail}",
        _ => $"{label}: unknown. {detail}"
    };

    private static string Quantity(decimal value) => value.ToString("#,##0.##########", CultureInfo.InvariantCulture);

    private static string Failure<T>(ApiResponse<T> response, string subject) where T : class => response.StatusCode switch
    {
        401 or 403 => $"You do not have permission to read {subject}.",
        503 => $"The server cannot provide {subject} right now: {Describe(response.ErrorMessage, 503)}",
        _ => response.IsConnectionError
            ? $"The workstation service is unreachable; {subject} were not loaded."
            : $"Could not load {subject}: {Describe(response.ErrorMessage, response.StatusCode)}"
    };

    private static string Describe(string? message, int status)
        => Margin.MarginControlWorkspace.Describe(message, status);
}
