using Meridian.Contracts.Workstation;
using Meridian.Execution.Services;

namespace Meridian.Ui.Shared.Services;

public sealed partial class TradingOperatorReadinessService
{
    private static TradingAcceptanceGateDto BuildAuditControlGate(
        TradingControlReadinessDto controls,
        IReadOnlyList<ExecutionAuditEntry> auditEntries,
        bool hostAuditNeedsReview)
    {
        if (controls.CircuitBreakerOpen)
        {
            return new TradingAcceptanceGateDto(
                GateId: "audit-controls",
                Label: "Execution circuit breaker open",
                Status: TradingAcceptanceGateStatusDto.Blocked,
                Detail: controls.CircuitBreakerReason ?? "Execution is blocked by an open circuit breaker.");
        }

        if (auditEntries.Count == 0)
        {
            return new TradingAcceptanceGateDto(
                GateId: "audit-controls",
                Label: "No execution audit evidence",
                Status: TradingAcceptanceGateStatusDto.ReviewRequired,
                Detail: "Execution actions need visible audit and control evidence before daily operation.");
        }

        if (controls.UnexplainedEvidenceCount > 0)
        {
            var firstUnexplained = controls.RecentEvidence.FirstOrDefault(static evidence => !evidence.IsExplained);
            return new TradingAcceptanceGateDto(
                GateId: "audit-controls",
                Label: "Risk evidence incomplete",
                Status: TradingAcceptanceGateStatusDto.ReviewRequired,
                Detail: $"{controls.UnexplainedEvidenceCount} risk/control audit entr{(controls.UnexplainedEvidenceCount == 1 ? "y is" : "ies are")} missing actor, scope, or rationale.",
                RunId: firstUnexplained?.RunId,
                AuditReference: firstUnexplained?.AuditId);
        }

        if (hostAuditNeedsReview)
        {
            return new TradingAcceptanceGateDto(
                GateId: "audit-controls",
                Label: "Host risk controls need review",
                Status: TradingAcceptanceGateStatusDto.ReviewRequired,
                Detail: "Host execution controls require review.");
        }

        if (controls.ManualOverrideCount > 0)
        {
            return new TradingAcceptanceGateDto(
                GateId: "audit-controls",
                Label: "Manual overrides need review",
                Status: TradingAcceptanceGateStatusDto.ReviewRequired,
                Detail: $"{controls.ManualOverrideCount} manual override(s) require operator review; {auditEntries.Count} audit entr{(auditEntries.Count == 1 ? "y is" : "ies are")} visible.");
        }

        return new TradingAcceptanceGateDto(
            GateId: "audit-controls",
            Label: "Risk state explainable",
            Status: TradingAcceptanceGateStatusDto.Ready,
            Detail: $"{auditEntries.Count} execution audit entr{(auditEntries.Count == 1 ? "y is" : "ies are")} visible and no blocking controls are active.");
    }
}
