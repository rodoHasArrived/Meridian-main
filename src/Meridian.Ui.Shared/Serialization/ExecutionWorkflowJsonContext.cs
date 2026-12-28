using System.Text.Json.Serialization;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Ui.Shared.Services;

namespace Meridian.Ui.Shared.Serialization;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(OrderPreviewResult))]
[JsonSerializable(typeof(OrderSizeSuggestion))]
[JsonSerializable(typeof(Meridian.Contracts.Workstation.OperatorActionReasonDto))]
[JsonSerializable(typeof(Meridian.Contracts.Workstation.BrokerOutcomeNoteDto))]
[JsonSerializable(typeof(Meridian.Contracts.Workstation.BrokerOutcomeNotesDto))]
[JsonSerializable(typeof(OrderState))]
[JsonSerializable(typeof(JournalOrder))]
[JsonSerializable(typeof(IReadOnlyList<JournalOrder>))]
[JsonSerializable(typeof(JournalSummary))]
[JsonSerializable(typeof(JournalExecutionQuality))]
[JsonSerializable(typeof(ExecutionAlertSettings))]
[JsonSerializable(typeof(ExecutionNotification))]
[JsonSerializable(typeof(IReadOnlyList<ExecutionNotification>))]
[JsonSerializable(typeof(StrategyRunParityReport))]
[JsonSerializable(typeof(Meridian.Contracts.Workstation.OrderTimelineDto))]
internal sealed partial class ExecutionWorkflowJsonContext : JsonSerializerContext;
