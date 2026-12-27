using Meridian.Core.Config;
using Meridian.Execution.Sdk;

namespace Meridian.Application.Setup;

/// <summary>What the host's order gate does with a simulated order.</summary>
public enum SetupPaperOrderState
{
    /// <summary>Orders are simulated and the gate accepts them.</summary>
    Admitted,
    /// <summary>The paper gateway is active, but paper orders are not switched on for it.</summary>
    PaperOrdersDisabled,
    /// <summary>The active gateway simulates orders while live execution is switched on; the gate refuses both kinds.</summary>
    LiveSwitchOn,
    /// <summary>A broker is configured but the paper gateway runs in its place; the gate refuses orders.</summary>
    GatewayMismatch,
    /// <summary>Orders go to a broker connection, so nothing is simulated.</summary>
    RoutedToBroker
}

/// <summary>
/// The gate's answer about simulated orders. <paramref name="Refusal"/> is the gate's own reason
/// when it refuses them.
/// </summary>
public sealed record SetupPaperOrderEvidence(SetupPaperOrderState State, string? Refusal = null);

/// <summary>
/// Brokerage posture bound from the host's <c>Execution:Brokerage</c> section.
/// <paramref name="PaperOrders"/> is <see langword="null"/> when the gate could not be asked.
/// </summary>
public sealed record SetupBrokerageEvidence(
    string Gateway,
    bool LiveExecutionEnabled,
    SetupPaperOrderEvidence? PaperOrders = null)
{
    public const string GatewayKey = "Execution:Brokerage:Gateway";
    public const string LiveExecutionKey = "Execution:Brokerage:LiveExecutionEnabled";
    public const string PaperOrdersKey = NewInstallationDefaults.PaperOrdersKey;

    private const string PaperGateway = "paper";

    /// <summary>Asks the gate about the gateway the running host composed, as order submission does.</summary>
    public static SetupBrokerageEvidence FromGateway(BrokerageConfiguration configuration, IExecutionGateway? gateway)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return gateway is null
            ? new(GatewayName(configuration), configuration.LiveExecutionEnabled)
            : Evaluate(configuration, gateway.GatewayId, gateway is IExecutionGatewayModeProvider provider
                ? provider.ExecutionMode
                : BrokerageOrderPlacementGate.ResolveExecutionMode(configuration, gateway.GatewayId));
    }

    /// <summary>
    /// Asks the gate about the gateway a host started from this configuration would compose:
    /// the paper gateway unless live execution is on and a broker is named.
    /// </summary>
    public static SetupBrokerageEvidence FromConfiguration(BrokerageConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var mode = BrokerageOrderPlacementGate.ResolveExecutionMode(configuration);
        return !configuration.LiveExecutionEnabled || mode == ExecutionMode.Paper
            ? Evaluate(configuration, PaperGateway, ExecutionMode.Paper)
            : Evaluate(configuration, GatewayName(configuration), mode);
    }

    private static SetupBrokerageEvidence Evaluate(BrokerageConfiguration configuration, string activeGateway, ExecutionMode mode)
    {
        var name = GatewayName(configuration);
        if (mode == ExecutionMode.Live)
            return new(name, configuration.LiveExecutionEnabled, new(SetupPaperOrderState.RoutedToBroker));

        var decision = BrokerageOrderPlacementGate.Evaluate(configuration, activeGateway, mode);
        var state = decision.IsAllowed ? SetupPaperOrderState.Admitted
            : configuration.LiveExecutionEnabled ? SetupPaperOrderState.LiveSwitchOn
            : !name.Equals(activeGateway.Trim(), StringComparison.OrdinalIgnoreCase) ? SetupPaperOrderState.GatewayMismatch
            : SetupPaperOrderState.PaperOrdersDisabled;
        return new(name, configuration.LiveExecutionEnabled, new(state, decision.RejectReason));
    }

    private static string GatewayName(BrokerageConfiguration configuration) =>
        string.IsNullOrWhiteSpace(configuration.Gateway) ? PaperGateway : configuration.Gateway.Trim();
}
