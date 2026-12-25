using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Execution.Serialization;

namespace Meridian.Execution.OrderManagement;

/// <summary>
/// Write-ahead record of the netting window. Every held order is retained before its window can
/// close, and the window's routing plan is retained before anything reaches the gateway. A window
/// with held orders and no plan was interrupted: its orders were never sent, and on restart they
/// are recorded as refused rather than replayed.
/// </summary>
internal sealed class IntentNettingJournal(IOperationalCaseHistoryStore history)
{
    internal const string CaseType = "order-intent-netting";
    internal const string WindowedEvent = "IntentWindowed";
    internal const string ResolvedEvent = "WindowResolved";
    internal const string RefusedEvent = "IntentRefused";
    internal const string BypassedEvent = "IntentBypassed";
    private const string Actor = "order-management-system";

    internal static string CaseId(string windowId) => $"{CaseType}:{windowId}";

    internal Task RecordWindowedAsync(string windowId, IntentNettingMember member, DateTimeOffset at) =>
        AppendAsync(windowId, $"windowed:{member.OrderId}", WindowedEvent, at,
            "Held this strategy order in the account netting window before routing.", member.OrderId,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["orderId"] = member.OrderId,
                ["runId"] = member.RunId,
                ["fundAccountId"] = member.FundAccountId.ToString("D"),
                ["symbol"] = member.Request.Symbol,
                ["side"] = member.Request.Side.ToString(),
                ["quantity"] = member.Request.Quantity.ToString(CultureInfo.InvariantCulture)
            });

    internal Task RecordResolvedAsync(string windowId, IReadOnlyList<IntentNettingDisposition> dispositions, DateTimeOffset at) =>
        AppendAsync(windowId, "resolved", ResolvedEvent, at,
            "Retained the window's routing plan before dispatch.", windowId,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["dispositions"] = JsonSerializer.Serialize(dispositions.ToList(),
                    ExecutionJsonContext.Default.ListIntentNettingDisposition)
            });

    internal Task RecordRefusedAsync(IntentNettingDisposition disposition) =>
        AppendSingleAsync(disposition, $"refused:{disposition.OrderId}", RefusedEvent,
            "Refused a held strategy order; it was never sent.");

    internal Task RecordBypassedAsync(IntentNettingDisposition disposition) =>
        AppendSingleAsync(disposition, $"bypassed:{disposition.OrderId}", BypassedEvent,
            "Routed a strategy order without holding it, because the account is under the kill switch.");

    /// <summary>Every retained disposition, in retention order.</summary>
    internal async Task<IReadOnlyList<IntentNettingDisposition>> ReadDispositionsAsync(CancellationToken ct)
    {
        var records = await history.ReadAsync(new OperationalCaseHistoryQuery { CaseType = CaseType }, ct).ConfigureAwait(false);
        var dispositions = new List<IntentNettingDisposition>();
        foreach (var record in records)
        {
            if (record.EventType == ResolvedEvent && record.Data.GetValueOrDefault("dispositions") is { Length: > 0 } list)
                dispositions.AddRange(JsonSerializer.Deserialize(list, ExecutionJsonContext.Default.ListIntentNettingDisposition) ?? []);
            else if (record.EventType is RefusedEvent or BypassedEvent &&
                     record.Data.GetValueOrDefault("disposition") is { Length: > 0 } single &&
                     JsonSerializer.Deserialize(single, ExecutionJsonContext.Default.IntentNettingDisposition) is { } one)
                dispositions.Add(one);
        }

        return dispositions;
    }

    /// <summary>
    /// Orders held in a window that never retained a routing plan or a refusal. They were never
    /// handed to the gateway, because the plan is retained before any dispatch.
    /// </summary>
    internal async Task<IReadOnlyList<IntentNettingDisposition>> ReadInterruptedAsync(CancellationToken ct)
    {
        var records = await history.ReadAsync(new OperationalCaseHistoryQuery { CaseType = CaseType }, ct).ConfigureAwait(false);
        var interrupted = new List<IntentNettingDisposition>();
        foreach (var window in records.GroupBy(record => record.CaseId, StringComparer.Ordinal))
        {
            if (window.Any(record => record.EventType == ResolvedEvent))
                continue;
            var refused = window.Where(record => record.EventType == RefusedEvent)
                .Select(record => record.CorrelationId).ToHashSet(StringComparer.Ordinal);
            foreach (var held in window.Where(record => record.EventType == WindowedEvent))
            {
                var data = held.Data;
                if (refused.Contains(held.CorrelationId) || !Guid.TryParse(data.GetValueOrDefault("fundAccountId"), out var account) ||
                    !Enum.TryParse<Meridian.Execution.Sdk.OrderSide>(data.GetValueOrDefault("side"), out var side) ||
                    !decimal.TryParse(data.GetValueOrDefault("quantity"), NumberStyles.Number, CultureInfo.InvariantCulture, out var quantity))
                    continue;
                interrupted.Add(new IntentNettingDisposition
                {
                    WindowId = window.Key[(CaseType.Length + 1)..],
                    OrderId = data.GetValueOrDefault("orderId") ?? held.CorrelationId,
                    RunId = data.GetValueOrDefault("runId") ?? "",
                    FundAccountId = account,
                    Symbol = data.GetValueOrDefault("symbol") ?? "",
                    Side = side,
                    RequestedQuantity = quantity,
                    Kind = IntentNettingDispositionKinds.Refused,
                    RoutedQuantity = 0m,
                    ReasonCode = IntentNettingReasonCodes.WindowInterrupted,
                    Reason = "The process stopped while this order was held in a netting window. It was never sent and is not replayed.",
                    DecidedAtUtc = DateTimeOffset.UtcNow
                });
            }
        }

        return interrupted;
    }

    private Task AppendSingleAsync(IntentNettingDisposition disposition, string suffix, string eventType, string reason) =>
        AppendAsync(disposition.WindowId, suffix, eventType, disposition.DecidedAtUtc, reason, disposition.OrderId,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["disposition"] = JsonSerializer.Serialize(disposition, ExecutionJsonContext.Default.IntentNettingDisposition)
            });

    private async Task AppendAsync(string windowId, string suffix, string eventType, DateTimeOffset at, string reason,
        string correlationId, Dictionary<string, string> data)
    {
        var caseId = CaseId(windowId);
        var historyEventId = $"{caseId}:{suffix}";
        try
        {
            await history.AppendAsync(new OperationalCaseHistoryAppendRequest
            {
                CaseId = caseId,
                CaseType = CaseType,
                HistoryEventId = historyEventId,
                EventType = eventType,
                OccurredAtUtc = at.ToUniversalTime(),
                ActorId = Actor,
                Reason = reason,
                CorrelationId = correlationId,
                InputHashSha256 = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(data)),
                Data = data
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The event is already retained (a restart refused it first): the first record stands.
            if (!await IsRetainedAsync(caseId, historyEventId).ConfigureAwait(false))
                throw;
        }
    }

    private async Task<bool> IsRetainedAsync(string caseId, string historyEventId)
    {
        var records = await history.ReadAsync(new OperationalCaseHistoryQuery { CaseType = CaseType, CaseId = caseId },
            CancellationToken.None).ConfigureAwait(false);
        return records.Any(record => string.Equals(record.HistoryEventId, historyEventId, StringComparison.Ordinal));
    }
}
