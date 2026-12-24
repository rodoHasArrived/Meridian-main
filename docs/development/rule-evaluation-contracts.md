# Rule Evaluation Contract Layer

**Owner:** Core Team  
**Scope:** Shared decision-envelope schema across C# kernels, with F# migration compatibility  
**Last Reviewed:** 2026-12-02  
**Review Cadence:** When schema, kernel versions, or rule-evaluation boundaries change

## Purpose

Meridian kernels for data quality, provider trust, promotion, export, reconciliation, and provider degradation now share one decision envelope shape:

- `Score`
- `Reasons`
- `Trace`

The shared contracts live in `src/Meridian.Contracts/RuleEvaluation/DecisionContracts.cs`.

## Common Envelope Schema

### `DecisionResult<TScore>`

| Field | Required | Notes |
|---|---|---|
| `Score` | Yes | Kernel-specific score type (`double`, `decimal`, enum-backed, etc.). |
| `Reasons` | Yes | Ordered list of `DecisionReason` entries. Use an empty list when no rule fired. |
| `Trace` | Yes | `DecisionTrace` metadata for rollout safety and diagnostics. |

### `DecisionReason`

| Field | Required | Notes |
|---|---|---|
| `RuleId` | Yes | Stable identifier for the exact rule implementation. |
| `Weight` | Yes | Weighted contribution (penalty or bonus). |
| `ReasonCode` | Yes | Machine-friendly short code for automation. |
| `HumanExplanation` | Yes | Human-readable explanation for logs/UI/operator review. |
| `Severity` | No (recommended) | Defaults to `Info`; set explicitly when rule importance matters. |
| `EvidenceRefs` | No (recommended) | References to evidence IDs, metric labels, timestamps, or source records. |

### `DecisionTrace`

| Field | Required | Notes |
|---|---|---|
| `SchemaVersion` | Yes | Version of the envelope schema (`major.minor.patch` string). |
| `KernelVersion` | Yes | Version identifier for the scoring kernel implementation. |
| `EvaluatedAt` | Yes | UTC timestamp for deterministic audit trails. |
| `CorrelationId` | No | Request/job/run correlation key when available. |
| `Metadata` | No | Additional key/value trace data (provider, run id, capability, etc.). |

## Kernel Output Requirements

All kernels must return `DecisionResult<TScore>` and follow the matrix below.

| Kernel boundary | Required fields | Optional fields |
|---|---|---|
| Data quality | `Score`, `Reasons[*].RuleId`, `Reasons[*].Weight`, `Reasons[*].ReasonCode`, `Reasons[*].HumanExplanation`, `Trace.SchemaVersion`, `Trace.KernelVersion`, `Trace.EvaluatedAt` | `Reasons[*].Severity`, `Reasons[*].EvidenceRefs`, `Trace.CorrelationId`, `Trace.Metadata` |
| Provider trust | Same required set as above | Same optional set as above |
| Promotion | Same required set as above | Same optional set as above |
| Export | Same required set as above | Same optional set as above |
| Reconciliation | Same required set as above | Same optional set as above |
| Provider degradation | Same required set as above | Same optional set as above |
| Strategy Designer decisions | Same required set as above, wrapped in `StrategyDecisionRecord` | Same optional set as above |

## Strategy Decision Records

`src/Meridian.Contracts/RuleEvaluation/StrategyDecisionContracts.cs` wraps the envelope for strategy
decisions as `StrategyDecisionRecord`: a `SignalId`, the `DecisionInput` subject (symbol and
strategy context), a `DecisionResult<StrategyDecisionOutcome>` (`Enter` or `Exit`), the intended
quantity, the reference price, and the order the decision submitted.

`DesignerDocumentStrategy` writes one record each time a symbol's decision changes, never on every
bar, and exposes them through `IStrategyDecisionTraceSource` in `Meridian.Backtesting.Sdk`. Each
record carries one reason per entry gate and risk guard (with the field values it read), the rank
or selection outcome, the sizing calculation, and, when no order followed, the reason the entry was
held back. Indeterminate passes (cold fields, evaluation faults, unattributable holdings) are not
decisions and are not recorded. `Trace.CorrelationId` equals `SignalId`, so later intent, order,
fill, and journal records can link back to the decision. Records are held in memory, capped at
10,000 per run with the oldest dropped first. An identical repeat of the last "held back" reason
(for example a position cap that stays full) does not change the record. A repeat of the same block
(same rule, reason code and severity) with different figures, such as a risk guard re-evaluated at
each new price, keeps its first occurrence and one `{ReasonCode}_REPEATED` summary with the latest
figures; the summary is refreshed at repeat counts 2, 4, 8, ... and to the exact count when the
record is superseded or linked to its order, so n repeats make about log2(n) record versions. After
32 distinct appended blocks a record stops growing behind one `REASONS_CAPPED` reason.

### Retention and the decision-to-fill timeline

Hosts retain the trace of any strategy implementing `IStrategyDecisionTraceSource` through
`IStrategyDecisionTraceStore` (`JsonlStrategyDecisionTraceStore`: one append-only JSONL file per
run under `strategies/decision-traces/`, each append flushed to disk):

- **Paper and live runs** (`LiveStrategyRunSession`) capture after every strategy callback that can
  decide (start, each market event, fill batches, day end and finish), appending only new or changed
  records, so a host that crashes keeps the trace up to its last decision. Each line carries the OMS
  client order id (`mlt-{runId}-{orderId:N}`) and, for a run with its own paper session, the intent
  id (the strategy order id). No trace failure fails the run or skips its teardown: a storage
  failure is logged and retried on the next flush; any other failure (a record that cannot be
  serialized, a trace source that throws) stops the capture for that activation behind a
  `truncated` marker naming the failure.
- **Designer backtests** (`DesignerBacktestService`) retain the trace once, before the run is
  recorded complete; a completed replay whose trace cannot be written fails closed with the replay
  (the run is recorded failed). A cancelled or failed replay retains it best effort. **Backtest
  Studio runs** (`BacktestStudioRunOrchestrator`, when given a trace store) retain the in-process
  strategy's trace best effort before the terminal state. Backtest orders carry no client order or
  intent id.
- Retention is capped twice, across activations: `StrategyDecisionTraceCapture.DefaultMaxLines`
  (20,000 decision lines) and `DefaultMaxBytes` (64 MiB of history; every line restates its whole
  record version, so the line cap alone would not bound the file). Reaching either cap appends one
  `truncated` marker whose note names the cap; nothing later is retained. A line torn by a crash is
  counted as unreadable on read, never repaired. Reason weights that are not finite numbers are
  stored as the JSON strings `NaN` / `Infinity`.

`GET /api/workstation/runs/{runId}/decision-timeline` (`StrategyDecisionTimelineService`) pages a
run's decisions (`offset`, `limit` up to 200, optional `signalId`) and joins each to the execution
audit (risk verdicts and broker records, by client order id, with any `executionId`, `fillId` or
`brokerOrderId` the audit record carries), the run's fill rows (by strategy order id) and its ledger
(by fill id, with the posting idempotency key: the run journal's `strategy-run:{runId}:{fillId}:fill`
or, when the run reads a governed posted ledger, `execution:{scope}:{fillId}:{activityType}`). An
active run has no fill rows until it ends, so a journal entry naming the order and a fill id is used
as the fill's evidence. A stage no retained record establishes is returned as an explicit
`not-retained` step, never omitted (a missing fill also reports its posting as not retained); a
caller who cannot read the execution audit sees those stages as `unavailable`. The browser shows it
in the Strategy run detail as the decision timeline panel, and from the Trading execution action
trace for any selected event that names a run.

## Rollout Notes

1. **Schema safety:** increment `SchemaVersion` when envelope shape changes.
2. **Kernel safety:** increment `KernelVersion` when scoring behavior or rule logic changes.
3. **Compatibility:** C# call sites should consume the envelope now; F# kernels can migrate incrementally while preserving the same output contract.
