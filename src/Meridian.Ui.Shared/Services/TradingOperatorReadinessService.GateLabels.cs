using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Titles for gates that are not passing. A failing gate is titled by what is wrong now, never by the
/// condition it is meant to meet; gate ids do not change with the title.
/// </summary>
public sealed partial class TradingOperatorReadinessService
{
    private static string BrokerageSyncGateLabel(WorkstationBrokerageSyncHealth health) => health switch
    {
        WorkstationBrokerageSyncHealth.Healthy => "Brokerage sync",
        WorkstationBrokerageSyncHealth.Unlinked => "Brokerage account not linked",
        WorkstationBrokerageSyncHealth.Stale => "Brokerage sync out of date",
        WorkstationBrokerageSyncHealth.Degraded => "Brokerage sync degraded",
        WorkstationBrokerageSyncHealth.Failed => "Brokerage sync failed",
        _ => "Brokerage sync needs review"
    };

    /// <summary>Unread or unhealthy broker evidence is not a mismatch, so it is not called one.</summary>
    private static string ExecutionReconciliationLabel(TradingExecutionReconciliationReadinessDto reconciliation) =>
        reconciliation.Status is TradingAcceptanceGateStatusDto.Ready
            ? "Broker execution reconciliation"
            : !reconciliation.BrokerHealthy
                ? "Broker orders could not be checked"
                : "Broker orders do not match Meridian";

    private static string TrustGateLabel(TradingTrustGateReadinessDto trustGate, TradingAcceptanceGateStatusDto status) =>
        status is TradingAcceptanceGateStatusDto.Ready
            ? "DK1 trust gate"
            : string.Equals(trustGate.Status, "packet-unavailable", StringComparison.OrdinalIgnoreCase)
                ? "Provider trust evidence unavailable"
                : status is TradingAcceptanceGateStatusDto.Blocked
                    ? "Provider trust check blocked"
                    : "Provider trust sign-off pending";

    private static string ReportPackGateLabel(TradingAcceptanceGateStatusDto status) => status switch
    {
        TradingAcceptanceGateStatusDto.Ready => "Report pack lineage",
        TradingAcceptanceGateStatusDto.Blocked => "Report pack blocked",
        _ => "Report pack evidence needs review"
    };
}
