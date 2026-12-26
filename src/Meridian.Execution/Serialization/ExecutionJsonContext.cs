using System.Text.Json.Serialization;
using Meridian.Execution.Events;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Margin;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Ledger;

namespace Meridian.Execution.Serialization;

/// <summary>
/// Source-generated JSON serialisation context for paper-session persistence types.
/// Conforms to ADR-014: no-reflection serialisation using <c>System.Text.Json</c> source generators.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(BrokerActivityImportRecord))]
[JsonSerializable(typeof(ReconciliationReport))]
[JsonSerializable(typeof(ReconciliationReportHistory))]
[JsonSerializable(typeof(BrokerActivityImportCheckpoint))]
[JsonSerializable(typeof(PersistedSessionRecord))]
[JsonSerializable(typeof(ExecutionReport))]
[JsonSerializable(typeof(PaperSessionFillRecord))]
[JsonSerializable(typeof(PaperSessionFillAppliedRecord))]
[JsonSerializable(typeof(PaperSessionSettlementRecord))]
[JsonSerializable(typeof(PaperSessionSplitRecord))]
[JsonSerializable(typeof(PaperSessionJournalBatch))]
[JsonSerializable(typeof(PaperSessionJournalReceipt))]
[JsonSerializable(typeof(OrderState))]
[JsonSerializable(typeof(BrokerageOrderRecoverySnapshot))]
[JsonSerializable(typeof(BrokerageOrderRecoveryJournalHeader))]
[JsonSerializable(typeof(BrokerageOrderRecoveryJournalEntry))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Meridian.Ledger.JournalEntryMetadata))]
[JsonSerializable(typeof(PersistedJournalEntryDto))]
[JsonSerializable(typeof(List<PersistedJournalEntryDto>))]
[JsonSerializable(typeof(PersistedLedgerLineDto))]
[JsonSerializable(typeof(List<PersistedLedgerLineDto>))]
[JsonSerializable(typeof(PersistedLedgerAccountDto))]
// Multi-account position snapshot types (Phase 4)
[JsonSerializable(typeof(ExecutionAccountDetailSnapshot))]
[JsonSerializable(typeof(List<ExecutionAccountDetailSnapshot>))]
[JsonSerializable(typeof(MultiAccountPortfolioSnapshot))]
[JsonSerializable(typeof(ExecutionPosition))]
[JsonSerializable(typeof(List<ExecutionPosition>))]
[JsonSerializable(typeof(PaperSessionSummaryDto))]
[JsonSerializable(typeof(PaperSessionDetailDto))]
[JsonSerializable(typeof(ExecutionPortfolioSnapshotDto))]
[JsonSerializable(typeof(PaperSessionReplayVerificationDto))]
[JsonSerializable(typeof(AccountKind))]
[JsonSerializable(typeof(MarginAccountType))]
[JsonSerializable(typeof(ExecutionAuditEntry))]
[JsonSerializable(typeof(List<ExecutionAuditEntry>))]
[JsonSerializable(typeof(CancelAllIncidentUpdate))]
[JsonSerializable(typeof(CancelAllIncident))]
[JsonSerializable(typeof(CancelAllOrderOutcome))]
[JsonSerializable(typeof(TradeExecutedEvent))]
[JsonSerializable(typeof(Meridian.Execution.OrderManagement.IntentNettingDisposition))]
[JsonSerializable(typeof(List<Meridian.Execution.OrderManagement.IntentNettingDisposition>))]
[JsonSerializable(typeof(PaperFinancingCharge))]
[JsonSerializable(typeof(PaperFinancingWalPayload))]
[JsonSerializable(typeof(PaperFinancingPostingSnapshot))]
[JsonSerializable(typeof(PaperFinancingInitializationMarker))]
[JsonSerializable(typeof(TradeFillAccountingEvidence))]
[JsonSerializable(typeof(SecurityTradePosting))]
[JsonSerializable(typeof(TradeFillPendingWalPayload))]
[JsonSerializable(typeof(TradeFillStatusWalPayload))]
[JsonSerializable(typeof(TradeFillPostingSnapshot))]
[JsonSerializable(typeof(TradeFillPostingSnapshotItem))]
[JsonSerializable(typeof(List<TradeFillPostingSnapshotItem>))]
[JsonSerializable(typeof(RetainedTradeFillHandoffFailure))]
[JsonSerializable(typeof(List<RetainedTradeFillHandoffFailure>))]
[JsonSerializable(typeof(TradeFillHandoffFailureSnapshot))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, decimal>))]
[JsonSerializable(typeof(ExecutionCircuitBreakerState))]
[JsonSerializable(typeof(ExecutionManualOverride))]
[JsonSerializable(typeof(List<ExecutionManualOverride>))]
// Operator control and audit trail types
[JsonSerializable(typeof(ExecutionControlSnapshot))]
// Governed-approval queue persistence
[JsonSerializable(typeof(RiskEscalationSnapshot))]
[JsonSerializable(typeof(OrderRequest))]
[JsonSerializable(typeof(OrderSizingExplanation))]
[JsonSerializable(typeof(ExecutionJournalEntry))]
[JsonSerializable(typeof(Meridian.Contracts.DataQuality.ProviderDisagreementEvidence))]
[JsonSerializable(typeof(OrderPreviewResult))]
[JsonSerializable(typeof(ExecutionAlertSettings))]
[JsonSerializable(typeof(ExecutionNotification))]
internal sealed partial class ExecutionJsonContext : JsonSerializerContext
{
}
