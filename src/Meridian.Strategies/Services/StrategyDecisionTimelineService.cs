using System.Globalization;
using Meridian.Contracts.RuleEvaluation;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Interfaces;

namespace Meridian.Strategies.Services;

/// <summary>
/// Composes one run's decision-to-fill timeline from records other read models already retain:
/// the run's decision trace, the execution audit trail for each decision's order, the run's fill
/// rows and its journal. It keeps no state of its own and infers nothing: a stage no retained
/// record establishes is returned as an explicit "not retained" step, never omitted.
/// </summary>
public sealed class StrategyDecisionTimelineService(
    StrategyRunReadService runs,
    IStrategyDecisionTraceStore traces)
{
    /// <summary>Decisions returned when the caller does not ask for a page size.</summary>
    public const int DefaultLimit = 50;

    /// <summary>The largest page. Each decision with an order costs one audit read.</summary>
    public const int MaximumLimit = 200;

    private const string CoverageNote =
        "Retained evidence only. A step marked not retained means no retained record establishes it, not that it did not happen. " +
        "The execution audit retains risk warnings and rejections, and the verdict on each order it submitted; an order routed " +
        "before submissions carried their verdict can have a clean risk pass with no record. " +
        "Decisions are those the strategy recorded when its decision changed, not every evaluation.";

    /// <summary>Audit action of the OMS submission record, which carries the pre-trade verdict it routed on.</summary>
    private const string OrderSubmittedAction = "OrderSubmitted";

    /// <summary>Submission metadata key holding the pre-trade verdict (see the OMS order audit metadata).</summary>
    private const string RiskDecisionMetadataKey = "risk.decision";

    /// <summary>Submission metadata key holding how many risk rules reported an evaluation.</summary>
    private const string RiskRulesEvaluatedMetadataKey = "risk.rules.evaluated";

    /// <summary>Rule names listed in a derived risk-pass step before the rest are counted.</summary>
    private const int MaxListedRiskRules = 8;

    /// <summary>
    /// Reads one page of the run's timeline, or null when the run is not visible in
    /// <paramref name="scope"/>.
    /// </summary>
    /// <param name="signalId">Restricts the timeline to one decision.</param>
    /// <param name="readOrderAudit">
    /// Reads the retained audit records of one client order id, already authorized for the caller.
    /// Null when the caller cannot read the execution audit; risk and broker steps then report the
    /// source as unavailable rather than as not retained.
    /// </param>
    /// <param name="clientOrderId">
    /// Restricts the timeline to the decision(s) whose order the OMS knows by this client order id,
    /// so an order seen in the execution audit opens its own signal. Matched exactly.
    /// </param>
    public async Task<StrategyDecisionTimelineDto?> GetAsync(
        string runId,
        StrategyRunReadScope scope,
        Guid? signalId,
        int? offset,
        int? limit,
        Func<string, CancellationToken, Task<AuditTrailExplorerResultDto>>? readOrderAudit,
        CancellationToken ct = default,
        string? clientOrderId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(scope);
        var mode = await runs.GetRunModeAsync(runId, scope, ct).ConfigureAwait(false);
        if (mode is null)
            return null;

        var load = await traces.LoadAsync(runId, ct).ConfigureAwait(false);
        IEnumerable<StoredStrategyDecisionTrace> filtered = load.Decisions;
        if (signalId is { } signal)
            filtered = filtered.Where(line => line.Decision!.SignalId == signal);
        if (!string.IsNullOrWhiteSpace(clientOrderId))
        {
            var orderFilter = clientOrderId.Trim();
            filtered = filtered.Where(line => string.Equals(line.ClientOrderId, orderFilter, StringComparison.Ordinal));
        }

        IReadOnlyList<StoredStrategyDecisionTrace> selected = signalId is null && string.IsNullOrWhiteSpace(clientOrderId)
            ? load.Decisions
            : filtered.ToArray();
        var pageSize = Math.Clamp(limit ?? DefaultLimit, 1, MaximumLimit);
        var start = Math.Clamp(offset ?? 0, 0, selected.Count);
        var page = selected.Skip(start).Take(pageSize).ToArray();

        // Fill rows, not the fill summary: a paper or live run's result is summary-only, which the
        // fill summary withholds, but each retained row is still that run's record of one fill.
        IReadOnlyList<RunFillEntry> fills = [];
        if (page.Any(static line => line.Decision!.OrderId is not null))
            fills = await runs.GetRetainedFillRowsAsync(runId, scope, ct).ConfigureAwait(false) ?? [];

        // Read even without fill rows: an active run retains its fill rows only when it ends, but
        // the journal it posts as it goes (and a governed posted ledger) already names each fill.
        var ledger = page.Any(static line => line.Decision!.OrderId is not null)
            ? await runs.GetLedgerSnapshotAsync(runId, scope, ct: ct).ConfigureAwait(false)
            : null;
        var fillPostings = ledger is null
            ? []
            : ledger.Journal.Where(static entry => entry.Metadata?.FillId is not null).ToArray();
        var postingsByFill = fillPostings
            .GroupBy(static entry => entry.Metadata!.FillId!.Value)
            .ToDictionary(static group => group.Key, static group => group.ToArray());

        var items = new List<StrategyDecisionTimelineItemDto>(page.Length);
        foreach (var line in page)
        {
            ct.ThrowIfCancellationRequested();
            items.Add(await BuildItemAsync(line, mode.Value, fills, fillPostings, postingsByFill, readOrderAudit, ct)
                .ConfigureAwait(false));
        }

        return new StrategyDecisionTimelineDto(
            RunId: runId,
            Mode: mode.Value,
            TraceRetained: load.RetainedLines > 0,
            TotalDecisions: selected.Count,
            Offset: start,
            Limit: pageSize,
            Decisions: items,
            Truncated: load.IsTruncated,
            TruncationNote: load.Truncation?.Note,
            UnreadableLines: load.UnreadableLines,
            CoverageNote: CoverageNote);
    }

    private static async Task<StrategyDecisionTimelineItemDto> BuildItemAsync(
        StoredStrategyDecisionTrace line,
        StrategyRunMode mode,
        IReadOnlyList<RunFillEntry> fills,
        IReadOnlyList<JournalEntry> fillPostings,
        IReadOnlyDictionary<Guid, JournalEntry[]> postingsByFill,
        Func<string, CancellationToken, Task<AuditTrailExplorerResultDto>>? readOrderAudit,
        CancellationToken ct)
    {
        var record = line.Decision!;
        var decision = record.Decision;
        var steps = new List<StrategyDecisionTimelineStepDto>
        {
            new(StrategyDecisionTimelineStages.Signal, StrategyDecisionTimelineStepStatuses.Retained,
                decision.Trace.EvaluatedAt,
                $"{decision.Score} {record.Input.SubjectId}",
                Detail: record.IntendedQuantity is { } quantity
                    ? string.Create(CultureInfo.InvariantCulture, $"Asked for {quantity} at {Format(record.ReferencePrice)}; {decision.Reasons.Count} condition(s) recorded.")
                    : $"Could not be sized when taken; {decision.Reasons.Count} condition(s) recorded.",
                Source: "StrategyDecisionTrace",
                References: References(("signalId", record.SignalId.ToString("D")), ("correlationId", decision.Trace.CorrelationId),
                    ("kernelVersion", decision.Trace.KernelVersion)))
        };

        if (record.OrderId is not { } orderId)
        {
            var blockers = decision.Reasons.Where(static reason => reason.Weight <= 0.0 || reason.Severity != DecisionSeverity.Info)
                .Select(static reason => reason.HumanExplanation).ToArray();
            steps.Add(new(StrategyDecisionTimelineStages.Intent, StrategyDecisionTimelineStepStatuses.NotApplicable, null,
                "No order placed",
                Detail: blockers.Length > 0
                    ? string.Join(" ", blockers)
                    : "The decision did not place an order (for example an exit with no position to close).",
                Source: "StrategyDecisionTrace"));
            return ToItem(line, steps);
        }

        var backtest = mode == StrategyRunMode.Backtest;
        steps.Add(new(StrategyDecisionTimelineStages.Intent, StrategyDecisionTimelineStepStatuses.Retained, decision.Trace.EvaluatedAt,
            line.IntentId is not null ? "Governed order intent submitted" : backtest ? "Simulated order placed" : "Order submitted",
            Detail: backtest
                ? "A backtest order never leaves the simulator, so it has no client order id, intent, risk verdict or broker report."
                : line.ClientOrderId is null ? "The host did not record the client order id it used for this order." : null,
            Source: "StrategyDecisionTrace",
            References: References(("orderId", orderId.ToString("D")), ("clientOrderId", line.ClientOrderId),
                ("intentId", line.IntentId?.ToString("D")))));

        if (backtest)
        {
            steps.Add(new(StrategyDecisionTimelineStages.Risk, StrategyDecisionTimelineStepStatuses.NotApplicable, null,
                "No pre-trade risk check", Detail: "Backtest orders are not routed through the OMS risk rails.", Source: "Backtest"));
            steps.Add(new(StrategyDecisionTimelineStages.Broker, StrategyDecisionTimelineStepStatuses.NotApplicable, null,
                "No broker", Detail: "The simulator filled the order.", Source: "Backtest"));
        }
        else
        {
            steps.AddRange(await BuildAuditStepsAsync(line.ClientOrderId, readOrderAudit, ct).ConfigureAwait(false));
        }

        var orderFills = fills.Where(fill => fill.OrderId == orderId).OrderBy(static fill => fill.FilledAt).ToArray();
        if (orderFills.Length == 0)
        {
            // No fill row yet (an active run) or none retained: a posting that names this order
            // and a fill id is still retained evidence of that fill.
            var postedFills = fillPostings
                .Where(entry => entry.Metadata!.OrderId is { } postedOrder && (postedOrder == orderId || postedOrder == line.IntentId))
                .GroupBy(static entry => entry.Metadata!.FillId!.Value)
                .Select(static group => (FillId: group.Key, First: group.OrderBy(static entry => entry.Timestamp).First()))
                .OrderBy(static fill => fill.First.Timestamp)
                .ToArray();
            if (postedFills.Length == 0)
            {
                steps.Add(new(StrategyDecisionTimelineStages.Fill, StrategyDecisionTimelineStepStatuses.NotRetained, null,
                    "No fill retained",
                    Detail: fills.Count > 0
                        ? "The run retains no fill for this order. It may not have filled, or it filled outside this activation."
                        : "The run retains no fill rows yet, and its journal names no fill for this order. An active run retains its fill rows when it ends, and research-run retention can drop them.",
                    Source: "RunFills",
                    References: References(("orderId", orderId.ToString("D")))));
                steps.Add(new(StrategyDecisionTimelineStages.Posting, StrategyDecisionTimelineStepStatuses.NotRetained, null,
                    "No posting retained",
                    Detail: "Without a retained fill there is no fill id to join a posting to.",
                    Source: "RunLedger",
                    References: References(("orderId", orderId.ToString("D")))));
                return ToItem(line, steps);
            }

            foreach (var (fillId, first) in postedFills)
            {
                steps.Add(new(StrategyDecisionTimelineStages.Fill, StrategyDecisionTimelineStepStatuses.Retained, first.Timestamp,
                    $"Fill posted for {first.Metadata!.Symbol ?? record.Input.SubjectId}",
                    Detail: "Established by the run's journal; the run has not retained its fill row (an active run retains fill rows when it ends).",
                    Source: "RunLedger",
                    References: References(("fillId", fillId.ToString("D")), ("orderId", orderId.ToString("D")))));
                AddPostingSteps(steps, fillId, postingsByFill);
            }

            return ToItem(line, steps);
        }

        foreach (var fill in orderFills)
        {
            steps.Add(new(StrategyDecisionTimelineStages.Fill, StrategyDecisionTimelineStepStatuses.Retained, fill.FilledAt,
                string.Create(CultureInfo.InvariantCulture, $"Filled {fill.FilledQuantity} {fill.Symbol} at {fill.FillPrice}"),
                Detail: string.Create(CultureInfo.InvariantCulture, $"Commission {fill.Commission}."),
                Source: "RunFills",
                References: References(("fillId", fill.FillId.ToString("D")), ("orderId", fill.OrderId.ToString("D")),
                    ("accountId", fill.AccountId))));
            AddPostingSteps(steps, fill.FillId, postingsByFill);
        }

        return ToItem(line, steps);
    }

    /// <summary>
    /// The postings retained for one fill, each with its idempotency key: the run journal's
    /// <c>strategy-run:{runId}:{fillId}:fill</c>, or the governed
    /// <c>execution:{scope}:{fillId}:{activityType}</c> when the run's ledger is the posted one.
    /// </summary>
    private static void AddPostingSteps(
        List<StrategyDecisionTimelineStepDto> steps,
        Guid fillId,
        IReadOnlyDictionary<Guid, JournalEntry[]> postingsByFill)
    {
        if (!postingsByFill.TryGetValue(fillId, out var postings) || postings.Length == 0)
        {
            steps.Add(new(StrategyDecisionTimelineStages.Posting, StrategyDecisionTimelineStepStatuses.NotRetained, null,
                "No posting retained for this fill",
                Detail: "The run's journal retains no entry for this fill id.",
                Source: "RunLedger",
                References: References(("fillId", fillId.ToString("D")))));
            return;
        }

        foreach (var posting in postings.OrderBy(static entry => entry.Timestamp))
        {
            var key = posting.Metadata?.IdempotencyKey;
            steps.Add(new(StrategyDecisionTimelineStages.Posting, StrategyDecisionTimelineStepStatuses.Retained, posting.Timestamp,
                $"Posted {posting.Metadata?.ActivityType ?? "journal entry"}",
                Detail: key is null
                    ? "Research journal entry; it carries no governed posting idempotency key."
                    : posting.Description,
                Source: "RunLedger",
                References: References(("fillId", fillId.ToString("D")), ("journalEntryId", posting.JournalEntryId.ToString("D")),
                    ("idempotencyKey", key), ("ledgerBook", posting.Metadata?.LedgerBook))));
        }
    }

    private static async Task<IReadOnlyList<StrategyDecisionTimelineStepDto>> BuildAuditStepsAsync(
        string? clientOrderId,
        Func<string, CancellationToken, Task<AuditTrailExplorerResultDto>>? readOrderAudit,
        CancellationToken ct)
    {
        if (clientOrderId is null)
        {
            return
            [
                new(StrategyDecisionTimelineStages.Risk, StrategyDecisionTimelineStepStatuses.NotRetained, null,
                    "Risk verdict not retained", Detail: "Without a client order id the order cannot be joined to the execution audit.",
                    Source: "ExecutionAuditTrail"),
                new(StrategyDecisionTimelineStages.Broker, StrategyDecisionTimelineStepStatuses.NotRetained, null,
                    "Broker records not retained", Detail: "Without a client order id the order cannot be joined to the execution audit.",
                    Source: "ExecutionAuditTrail")
            ];
        }

        if (readOrderAudit is null)
        {
            return
            [
                new(StrategyDecisionTimelineStages.Risk, StrategyDecisionTimelineStepStatuses.Unavailable, null,
                    "Execution audit not readable", Detail: "This read cannot open the execution audit trail.",
                    Source: "ExecutionAuditTrail", References: References(("clientOrderId", clientOrderId))),
                new(StrategyDecisionTimelineStages.Broker, StrategyDecisionTimelineStepStatuses.Unavailable, null,
                    "Execution audit not readable", Detail: "This read cannot open the execution audit trail.",
                    Source: "ExecutionAuditTrail", References: References(("clientOrderId", clientOrderId)))
            ];
        }

        var audit = await readOrderAudit(clientOrderId, ct).ConfigureAwait(false);
        var entries = audit.Entries.OrderBy(static entry => entry.OccurredAt).ToArray();
        var broker = entries.Where(entry => !IsRisk(entry)).ToArray();
        // The OMS submission record carries the verdict it routed on, including a clean pass, so
        // it is a risk step as well as a broker one. Nothing new is written for it.
        var risk = entries
            .Select(static entry => IsRisk(entry) ? FromAudit(StrategyDecisionTimelineStages.Risk, entry) : FromSubmittedVerdict(entry))
            .OfType<StrategyDecisionTimelineStepDto>()
            .ToArray();
        var steps = new List<StrategyDecisionTimelineStepDto>();
        var ambiguous = string.Equals(audit.OrderIdentityStatus, "Ambiguous", StringComparison.Ordinal);

        if (risk.Length == 0)
        {
            steps.Add(new(StrategyDecisionTimelineStages.Risk, StrategyDecisionTimelineStepStatuses.NotRetained, null,
                "No risk verdict retained",
                Detail: ambiguous
                    ? "The order identity is ambiguous across audit sources, so no audit record is attributed to it."
                    : "The execution audit retains warnings, rejections and the verdict on each submitted order; this order has none of them retained. " +
                      "An order submitted before submissions carried their verdict can have had a clean pass with no record.",
                Source: "ExecutionAuditTrail", References: References(("clientOrderId", clientOrderId))));
        }
        else
        {
            steps.AddRange(risk);
        }

        if (broker.Length == 0)
        {
            steps.Add(new(StrategyDecisionTimelineStages.Broker, StrategyDecisionTimelineStepStatuses.NotRetained, null,
                "No broker record retained",
                Detail: ambiguous
                    ? "The order identity is ambiguous across audit sources, so no audit record is attributed to it."
                    : "No submission, acknowledgement or execution report is retained for this client order id.",
                Source: "ExecutionAuditTrail", References: References(("clientOrderId", clientOrderId))));
        }
        else
        {
            steps.AddRange(broker.Select(entry => FromAudit(StrategyDecisionTimelineStages.Broker, entry)));
        }

        return steps;
    }

    private static bool IsRisk(AuditTrailTimelineEntryDto entry) =>
        entry.Category.Contains("Risk", StringComparison.OrdinalIgnoreCase)
        || entry.Action.Contains("Risk", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The pre-trade verdict an OMS submission record carries, as a risk step: the verdict the
    /// order routed on and the rules that reported an evaluation. Null for any other record, and
    /// for a submission written before submissions carried a verdict.
    /// </summary>
    private static StrategyDecisionTimelineStepDto? FromSubmittedVerdict(AuditTrailTimelineEntryDto entry)
    {
        if (!string.Equals(entry.Action, OrderSubmittedAction, StringComparison.Ordinal)
            || AuditMetadata(entry, RiskDecisionMetadataKey) is not { Length: > 0 } verdict)
        {
            return null;
        }

        var rulesEvaluated = AuditMetadata(entry, RiskRulesEvaluatedMetadataKey);
        string title;
        string detail;
        if (string.Equals(verdict, "NotEvaluated", StringComparison.Ordinal))
        {
            title = "Pre-trade risk not evaluated";
            detail = "The order manager that routed this order had no risk validator configured, so no rule was checked.";
        }
        else
        {
            title = verdict switch
            {
                "Approved" => "Pre-trade risk passed",
                "ApprovedWithWarnings" => "Pre-trade risk passed with warnings",
                _ => $"Pre-trade risk verdict: {verdict}"
            };
            detail = RiskRulesDetail(entry, rulesEvaluated);
        }

        return new(StrategyDecisionTimelineStages.Risk, StrategyDecisionTimelineStepStatuses.Retained, entry.OccurredAt,
            title,
            Detail: detail,
            Source: entry.ActionLedgerSource ?? "ExecutionAuditTrail",
            References: References(("auditId", entry.AuditId), ("clientOrderId", entry.OrderId), ("riskDecision", verdict),
                ("riskRulesEvaluated", rulesEvaluated), ("correlationId", entry.CorrelationId)));
    }

    /// <summary>The rules a submission's verdict reports, bounded, in the order the OMS recorded them.</summary>
    private static string RiskRulesDetail(AuditTrailTimelineEntryDto entry, string? rulesEvaluated)
    {
        const string Recorded = "Recorded on the order's submission, which routed on this verdict.";
        if (!int.TryParse(rulesEvaluated, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0)
            return $"{Recorded} The risk validator reported no individual rule evaluations.";

        var listed = new List<string>(Math.Min(count, MaxListedRiskRules));
        for (var index = 0; index < count && listed.Count < MaxListedRiskRules; index++)
        {
            var prefix = string.Create(CultureInfo.InvariantCulture, $"risk.rule.{index}");
            if (AuditMetadata(entry, prefix + ".name") is not { Length: > 0 } name)
                continue;
            listed.Add(AuditMetadata(entry, prefix + ".outcome") is { Length: > 0 } outcome ? $"{name} ({outcome})" : name);
        }

        var more = count - listed.Count;
        var rules = listed.Count == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{count} rule(s) evaluated.")
            : string.Create(CultureInfo.InvariantCulture, $"{count} rule(s) evaluated: {string.Join(", ", listed)}")
                + (more > 0 ? string.Create(CultureInfo.InvariantCulture, $", and {more} more.") : ".");
        return $"{Recorded} {rules}";
    }

    private static StrategyDecisionTimelineStepDto FromAudit(string stage, AuditTrailTimelineEntryDto entry) =>
        new(stage, StrategyDecisionTimelineStepStatuses.Retained, entry.OccurredAt,
            $"{entry.Action}: {entry.Outcome}",
            Detail: string.Join(" ", new[] { entry.Reason, entry.Message }.Where(static text => !string.IsNullOrWhiteSpace(text))) is { Length: > 0 } text
                ? text
                : null,
            Source: entry.ActionLedgerSource ?? "ExecutionAuditTrail",
            References: References(("auditId", entry.AuditId), ("clientOrderId", entry.OrderId), ("correlationId", entry.CorrelationId),
                ("executionId", AuditMetadata(entry, "executionId")), ("fillId", AuditMetadata(entry, "fillId")),
                ("brokerOrderId", AuditMetadata(entry, "brokerOrderId")), ("evidenceRoute", entry.EvidenceRoute)));

    /// <summary>A fill or broker identity the audit record carries in its metadata, if any.</summary>
    private static string? AuditMetadata(AuditTrailTimelineEntryDto entry, string key)
    {
        if (entry.Metadata is not { Count: > 0 } metadata)
            return null;
        if (metadata.TryGetValue(key, out var value))
            return value;
        foreach (var pair in metadata)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        return null;
    }

    private static StrategyDecisionTimelineItemDto ToItem(StoredStrategyDecisionTrace line, List<StrategyDecisionTimelineStepDto> steps)
    {
        var record = line.Decision!;
        return new StrategyDecisionTimelineItemDto(
            SignalId: record.SignalId,
            SubjectId: record.Input.SubjectId,
            Outcome: record.Decision.Score.ToString(),
            DecidedAt: record.Decision.Trace.EvaluatedAt,
            IntendedQuantity: record.IntendedQuantity,
            ReferencePrice: record.ReferencePrice,
            OrderId: record.OrderId,
            ClientOrderId: line.ClientOrderId,
            IntentId: line.IntentId,
            Conditions: record.Decision.Reasons.Select(static reason => new StrategyDecisionConditionDto(
                reason.RuleId, reason.ReasonCode, reason.HumanExplanation, reason.Severity.ToString(),
                reason.EvidenceRefs ?? [])).ToArray(),
            Steps: steps);
    }

    private static IReadOnlyDictionary<string, string> References(params (string Key, string? Value)[] pairs) =>
        pairs.Where(static pair => !string.IsNullOrWhiteSpace(pair.Value))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value!, StringComparer.Ordinal);

    private static string Format(decimal? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? "no price";
}
