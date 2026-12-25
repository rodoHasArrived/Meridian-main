---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-RISK
path: src/Meridian.Risk
status: active
owner_lane: Execution and Fund Accounts
last_reviewed: 2026-12-07
---

# src/Meridian.Risk

Each portfolio rule takes one account snapshot and values the order once. The C# adapter
fetches each leg's executable price on that leg's side. F# `OrderValuation` applies broker
sizing, percentage-of-par and contract multipliers. A missing price that leaves any leg
unmeasurable blocks a configured limit, including on amendment. Gross exposure and
concentration use the reservation delta when available. Multi-leg amounts always add to
gross because a package has no single direction. The per-order ceiling uses the full amount.

F# `BracketRules` orders checks so an inverted pair needs no quote and a crossed stop
takes precedence over its limit. The C# rule obtains the requested observations and emits
the existing rejection codes. The parent and its exit legs use the same price bands.

The drawdown guardrail has one implementation: `Meridian.Execution.PreTradeRisk.DrawdownGuardrailRule` (moved from `Meridian.Ui.Shared.Services` with the pre-trade risk composition), which reports under the rule name `DrawdownCircuitBreaker`. The unused loss-since-inception `Meridian.Risk.Rules.DrawdownCircuitBreaker` class was removed on 2026-12-15.

The enforced guardrail measures drawdown from a persisted equity high-water mark, not loss since
inception. The peak is held as peak cumulative P&L (floored at zero, so deposits and withdrawals do
not move it) in `<snapshot-name>.drawdown-hwm.json` beside the risk-rule snapshot (`risk-rules.drawdown-hwm.json` by default), and an unreadable file fails
startup closed. It is cleared only by an audited operator reset:
`PUT /api/risk/rules/DrawdownCircuitBreaker/config` with `resetDrawdownHighWaterMark: true` and a
`reason`. The peak advances when an order is evaluated or the risk dashboard is read; a background
evaluation timer is a planned follow-up.
A portfolio that marks itself `INonCumulativePnlPortfolioState` (the live brokerage projection,
whose realised P&L is always zero) is measured on equity instead: P&L is equity minus a persisted
equity anchor, so closing a winning position is not mistaken for a drawdown.
A breach still admits an order confirmed to reduce the current position without crossing zero, counting
reductions already working. An admitted reduction does not trip the circuit breaker; the next order that
adds risk is refused and trips it. Once the breaker is open, flattening needs an order-control override.
Reductions with bracket or other child orders are not admitted. Repricing a working close is not recognized
as a reduction, because the order counts against itself: it is refused and trips the breaker. Cancel it and
submit a new close instead.

`Rules/DailyLossLimitRule.cs` enforces an account daily loss limit before routing, bound from the
`Risk:DailyLossLimit:MaxDailyLoss` host setting (unset by default, which approves; a non-positive
value fails composition). Once the loss since the trading-day anchor reaches the limit, orders that
open or increase exposure are refused with `DAILY_LOSS_LIMIT_REACHED`, and orders the operator
controls confirm only reduce a position are admitted with `DAILY_LOSS_REDUCTION_ADMITTED`. It is an
Error rule, not Critical: the limit lifts at the day boundary, and a breaker trip would outlive it.
With the limit set, a day that cannot be measured refuses opening orders as unmeasurable
(`DAILY_LOSS_UNMEASURABLE`). The workstation measures it with
`Meridian.Ui.Shared.Services.PortfolioDailyPnlSource`: the trading day is the US/Eastern date the
daily-loss alert uses, and the day's P&L is the change in equity since the anchor, so commissions,
fees and financing charged to cash count. The paper book is re-marked at the live reference prices
before it is valued (its stored prices move only on its own fills); the broker projection
(`INonCumulativePnlPortfolioState`) is read at the equity the broker reports. The anchor is taken at
the first measurement that day; `DailyPnlAnchorSampler` measures once a minute while a limit is set,
so a host running across midnight anchors at the start of the day. It is persisted in
`<snapshot-name>.daily-pnl-anchor.json` beside the risk-rule snapshot with the book's identity: a
restart keeps the day's loss for the same book, and a fresh in-memory paper book is re-anchored
rather than measured against the book it replaced. An unset limit is listed under
`controls.inactiveControls` (not required for live). With a limit set (or an unenforceable one),
`RiskRuleRuntimeService` also reports a `DailyLossLimit` rule status measured through the same
`IDailyPnlSource` (Healthy, Observe at 80%, Constrained at the limit or while the day cannot be
measured) and a read-only `MaxDailyLoss` config; an unset limit gets no status, so a host that never
set one keeps its readiness. Per-run loss limits are not enforced here: orders carry no run identity
at this seam.

`RequiredLiveLimitsRule` refuses live orders while the order-notional or gross-exposure limit is unset,
except confirmed reductions. Paper orders are unaffected. Trading readiness lists every limit that is
unset and checks nothing under `controls.inactiveControls`.

`PositionLimitRule` optionally measures the limit against the filled position plus same-side working orders (via an `IOrderManager` accessor), excluding the order being amended. A pending amendment counts as its larger-quantity outcome (`IOrderManager.GetUnitReservingOrders`).

A zero or negative limit means "no limit configured" in every rule, `PositionLimitRule` included,
matching the operator control service, which stores such limits as unset. `GrossExposureRule`
rejections carry `Code = GROSS_EXPOSURE_EXCEEDED`, the projected gross exposure as
`ObservedValue`, and the ceiling as `LimitValue`.

`BrokeragePortfolioStateRule` requires a current, complete and reconciled account snapshot before
live admission, independently of configurable exposure ceilings. Scoped exposure uses broker
holdings, cash, buying power and currency, with remaining working orders reserved in the same
account. Local paper projections keep their existing aggregation behavior.

Risk admission depends on `Meridian.Execution.Sdk` contracts, including explicit circuit-breaker,
approval-queue and audit authorities. Concrete Execution services stay at the host composition
boundary. Rebuild all host/plugin consumers after the constructor contract extraction described in
[boundary extractions](../../docs/architecture/review-boundary-extractions.md).

## Purpose

Risk contains pre-trade validation rules and order-safety checks used before execution workflows proceed.

## Layer responsibility

This layer owns risk decision logic and reusable rules. It should stay independent of UI presentation and broker-specific adapter details.

## Key folders and files

- `Rules/` - individual risk rules: position limit, drawdown circuit breaker, the daily loss
  limit, order-rate throttle, the order-entry fat-finger gate, the price collar, the bracket child-limb price
  gate, the portfolio-aware gross-exposure, symbol-concentration, and order-notional gates, and
  `AccountEntitlementRule` (priority -90), which refuses short, option and margin-dependent orders
  the synchronized brokerage account is not entitled to. An unreported or stale permission is
  unknown: it refuses on a live account and only warns on a paper account.
- `Rules/StrategyRunBudgetRule.cs` - holds each strategy run to its own share of the account. See
  [Strategy run budgets](#strategy-run-budgets).
- `Scenarios/` - margin stress scenarios (`MarginStressScenarioService`, `LinearAccountStressModel`,
  `MarginStressProposalModel`, `MarginStressRunStore`).
- `KillSwitchSweepTripHandler.cs` - the production circuit-breaker trip handler: sweeps open orders
  through the order manager's kill-switch cancel-all and audits the sweep's actual outcome.
- `PortfolioExposure.cs` - `IPortfolioExposureProvider` and the exposure snapshot the
  portfolio-aware rules consume (fed from `IAggregatePortfolioService` by the host).
- Risk interfaces and shared validation primitives.

## Order-entry fat-finger gate

`Rules/FatFingerRule.cs` catches mistyped orders before any portfolio rule sees them
(`Priority = -10`, severity `Error`), so an inflated order is attributed to the slip rather than
to whichever exposure ceiling its size happened to breach. Both thresholds are operator-tuned
through the runtime service and null-disables the limb; an entirely unconfigured rule approves
without measuring.

- **Quantity ceiling** - the largest unit count any single leg actually routes, which for a package
  is `Quantity x RatioQuantity` rather than the top-level count. Skipped for broker-notional
  orders, whose `Quantity` field carries dollars, and fixed-income orders, whose field carries face
  value after the active gateway has resolved that sizing semantic; both are gated on economic size
  by `OrderNotionalRule` instead.
- **Price-deviation band** - directional, not symmetric. Only the aggressive side is measured
  (a buy paying above the reference, a sell hitting below it), because a symmetric band would
  reject the entire resting book.
- **Wrong-side stop trigger** - the mirror of the band above. A correctly placed buy stop sits
  *above* the market and a sell stop *below* it, so a buy stop typed beneath the market is already
  crossed and a stop-market order that triggers on acceptance routes with no price protection at
  all. Trigger deviation is measured on the wrong side only, so a protective stop placed correctly
  never breaches however far away it sits.

The two price limbs read *different* references, because a limit and a trigger answer different
questions:

- **A limit** is measured against `IPortfolioExposureProvider.TryGetTouchPrice` — the raw crossing
  side of the book, not the conservative `TryGetExecutablePrice` valuation mark the sizing rules
  use. Sizing must never *under*-measure the exposure an order creates, so its mark takes the larger
  of mid and touch; a price control must compare against what the order can actually trade at.
  Measuring a sell against that mark would make an ordinary marketable sell at the bid look priced
  through the market by half the spread.
- **A trigger** is measured against `TryGetTriggerReferencePrice`, which reads **the matcher's own
  observation** rather than rebuilding one: the production provider captures
  `PaperMarketObservation` from the live feed and resolves through
  `PaperMarketObservation.ResolveStopTriggerPrice`, the single definition of the precedence
  (`LastTradePrice ?? BarClose ?? crossing side`) that `PaperOrderMatchingPolicy` itself uses. That
  is deliberately one shared method and not two matching implementations, because every attempt to
  reconstruct it diverged somewhere: consulting the quote first falsely rejects a resting stop when
  the print trails the quote and falsely approves an already-triggered one when it leads; dropping
  the bar-close leg reproduces the false approval on a bar-driven session; and applying this
  provider's staleness filter drops a six-minute-old print the matcher will still fire from. Note
  that last one — the age filter that protects every *valuation* accessor here is precisely wrong
  for this one, because the question is not "what is this worth" but "will the engine fire this",
  and where the guard and the engine disagree the engine is the authority. That reasoning holds
  only while the paper matcher **is** the engine, so the unfiltered observation is used only in a
  paper composition. Against a live broker nobody here decides the fill and the feed cache retains
  prints indefinitely, so the same precedence runs over current observations instead — a stale $50
  print must lose to a fresh $100 ask, or a buy stop at $60 reads as resting while the broker sees
  it already crossed. The posture defaults to live, because that is where guessing wrong routes an
  unbounded order.

- **A stop-limit's limit** is measured against *its own trigger*, which is what it is priced off.

These limbs gate both submission and every amendment that supplies a limit or stop price. The OMS
re-enters the validator regardless of numeric direction, because lowering a sell limit or buy stop
can be more dangerous even while measured notional falls. The rule itself reads only the top-level
`LimitPrice` and `StopPrice`; the take-profit/stop-loss legs an Alpaca bracket, OCO, or OTO order
routes from metadata are price-checked by `Rules/BracketChildLimbRule.cs` (Priority -8), which runs
the same shared limbs and fat-finger band over each child leg as the exit order it becomes — the
opposite side of the entry — and additionally refuses a take-profit/stop-loss pair that cannot
bracket the market. That rule is deliberately price-sanity only: the limbs reserve no notional or
gross-exposure capacity at the parent's check, because they need none there. A bracket or OTO exit
is the mirror side of the parent and executes no more than the parent filled, so every position
reachable through the parent and an exit lies between the book the order found and the book the
parent's own check projected, and the gross-exposure and concentration rules already bounded the
larger of the two. An exit can re-open what a covering parent closed, but never past the book the
order found. Once acknowledged, the OMS registers the exits as working orders and the exposure
snapshot reserves them (both siblings, no OCO netting) for every later order.
`BracketChildLegExposureTests` pins these facts. The bound assumes fill-bounded exits; full-size
exits left working against a partially filled, cancelled covering parent are not modelled.

Both thresholds are read as a single `FatFingerThresholds` value rather than two accessors, so an
evaluation cannot straddle a two-field configuration update and observe a pair that never existed.

Market, trailing-stop, and multi-leg orders contribute no price at all; `FatFingerRule`'s type
remarks carry the reason for each exclusion. Auction limits carry a routed price but currently have
no auction-indicative or prior-close reference seam, so they fail closed as unmeasurable while the
band is configured instead of being compared with the continuous BBO or routed unchecked. With the
band configured, a measurable order whose symbol has no reference price is refused as
`FAT_FINGER_UNMEASURABLE` rather than approved — a band an unpriceable order sails past is not a
band — and that refusal is deliberately unmeasurable rather than a breach, so a pricing gap does not
trip the circuit breaker.

## Important workflows

`CompositeRiskValidator.PreviewResolvedOrderAsync` observes the gateway-resolved order through
non-reserving rule evaluation. It consumes no approval releases, enqueues no escalations, and
neither trips the circuit breaker nor retries a pending trip. Refusals and warnings remain visible;
an actual submission still enters the ordinary validation, reservation and approval path.

Use this module for pre-trade checks, limits, safety gates, and execution-control evidence.
`CompositeRiskValidator.PreviewResolvedOrderAsync` evaluates risk after gateway sizing without
taking reservations, consuming approval tokens, parking escalations or tripping execution controls;
a pending critical halt still rejects the preview. It can report required approval without creating
a queue entry. Submission reruns admission and risk validation with the reservation and control
behavior described below. See [execution workflows](../../docs/engineering/execution-workflows.md).

Composite risk validation runs rules by priority and uses synchronous fast paths when a rule
exposes one. During submission admission, rule severity maps to an outcome in `CompositeRiskValidator`:

- `Info`/`Warning` - the breach becomes a warning flag on the result; evaluation continues.
- `Error` - the order is rejected.
- `Escalate` (or a rule returning `RiskValidationResult.Escalated`) - the order parks in the
  execution-side governed-approval queue (`RiskEscalationQueueService`); an operator approval
  arms a one-shot, fingerprint-matched release token that lets exactly that order back through
  the escalation while every other rule still enforces.
- `Critical` - the order is rejected and the execution circuit breaker
  (`ExecutionOperatorControlService`) trips, halting routing until an operator closes it. When an
  `ICircuitBreakerTripHandler` is composed (the workstation registers `KillSwitchSweepTripHandler`),
  the trip is followed by the same kill-switch cancel-all sweep of the open book the operator
  breaker endpoint performs, with the sweep outcome audited as `controls/CircuitBreakerCancelAll`;
  the sweep runs strictly after the trip and can never delay, block, or revert it. The sweep runs
  under kill-switch authority naming what tripped the breaker, which the OMS records on every
  cancellation it makes.

Portfolio-aware rules read a `PortfolioExposureSnapshot` per evaluation, so thresholds tuned
through the UI runtime service apply immediately and enforcement always sees the same
aggregated cross-run exposure the Portfolio workspace reports. Thresholds are operator-tuned
(null means unconfigured and the rule approves); capped buy limits resolve from their limit,
while uncapped orders require a current symbol reference price. A configured rule rejects an
order it cannot price rather than guessing or approving it unmeasured.

Every rule is evaluated before any decision is taken, so an order breaching several limits reports
all of them rather than the first one encountered. The outcome is still chosen by the first blocking
rule in priority order — the severity map above is unchanged — but the full set is carried on
`RiskValidationResult.Violations`, each attributed to the rule that raised it with that rule's own
declared severity and a stable code. Evaluation is side-effect free by contract, which is what makes
evaluating past a block safe.

During admission, rules that consume finite capacity (the order-rate window) implement
`IReservingRiskRule` and reserve atomically during evaluation. The validator releases those
reservations on every non-approved decision and on any exception, and otherwise transfers them to the caller on
`RiskValidationResult.Reservations`; the OMS commits only once the order has actually routed. A rule
that throws or exceeds the per-rule timeout yields a fail-closed `RISK_RULE_EVALUATION_FAILED`
refusal that is deliberately *unmeasurable* rather than a breach — the rule established nothing, so
a flaky rule refuses its own orders without tripping the circuit breaker and halting the desk.

`CompositeRiskValidator.PreviewResolvedOrderAsync` implements `IRiskPreviewValidator` through
observation-only rule evaluation. It checks current capacity without reserving it, consumes no
approval tokens, parks no escalations and never trips controls or retries a pending halt. A pending
halt still refuses the preview; an escalation reports `RequiresApproval` with no `EscalationId`.
Submission performs admission again and can reserve capacity, park approvals or trip controls.
See [execution workflows](../../docs/engineering/execution-workflows.md) for the shared preview path.

The per-rule timeout bounds *asynchronous* evaluation only. It does not bound `TryEvaluate`, nor any
synchronous work a rule performs before returning its `Task`: both run on the calling thread, and a
synchronous call cannot be abandoned, so bounding them would leak the blocked thread while still
hanging the submission. The contract is therefore that rules do not block — they either use the
synchronous fast path because they need no I/O, or they return promptly and wait inside the task,
where the timeout applies.

Risk decisions are log evidence, so the gate renders caller-supplied text through
`LogSanitizer.Sanitize` before logging it. Both the symbol and a rule's reason can carry it — the
F# position-limit rule embeds the symbol in its reason — and an unconstrained value containing a
line break would otherwise render as a second log line that reads like a risk decision.

**Position limit and bracket legs.** When `PositionLimitRule` sums same-side working orders,
broker-side exit legs of one parent (`OrderState.ParentOrderId`) are one-cancels-other, so each
parent contributes only its largest leg. A long protected by a take-profit and a stop-loss is not
read as an oversized short.

### Strategy run budgets

Several strategy runs can trade one account. A run approved with a `StrategyRunBudget` may use only its
own share. `StrategyRunBudgetRule` measures the run's own fills and orders, not the account:

| Limit | What counts | Refusal code |
| --- | --- | --- |
| Largest position value | Open positions at the current price, plus working orders that could add to them | `SLEEVE_BUDGET_EXHAUSTED` |
| Loss limit | Realised plus unrealised loss, commissions included | `SLEEVE_LOSS_LIMIT_REACHED` |
| Total traded (optional) | Every fill since the run started, plus working orders | `SLEEVE_BUDGET_EXHAUSTED` |

- An order that only reduces the run's own position is admitted whatever the limits, prices or other symbols say.
  The other rules still apply. There are two exceptions. The run's position must be known, which it is not when it
  traded before its fills were recorded; close such a position with an order of your own. And orders already
  working must not close it first: a replacement exit is held to the limits until the old one is confirmed cancelled.
- If the run's usage cannot be measured, new risk is refused with `SLEEVE_STATE_UNAVAILABLE`. Examples are a
  held symbol without a current price, or a run that traded before its fills were recorded.
- Fills the run has not booked yet count, including those executed while the host was down.
- A refusal affects that order only. It does not trip the circuit breaker, stop the run or close positions.
- The loss limit is checked on each order. If prices recover, the run may add risk again.
- Broker fees reported apart from a fill's commission, and financing charges, are not in the loss figure.
- A run that stopped, or could not start, stays under its budget for any order it left behind, until the host restarts.
- Amounts are added in the account's currency. An order that states another one is refused, but prices carry no
  currency, so an order that states none is not caught.
- A run without a budget, and an order that no run placed, are held only to the account-wide limits.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-RISK -->
| Roadmap item | Title |
| --- | --- |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W7-LIVE-001` | Live-readiness governance |
| `W9-SAFETY-007` | Kill-switch cancel-all and fat-finger, notional, and collar rules |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-RISK -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Execution.Tests/Meridian.Execution.Tests.csproj --filter "FullyQualifiedName~Meridian.Tests.Execution.ExecutionWorkflowTests" --logger "console;verbosity=normal"
```

## Change rules

Risk changes must be deterministic, explainable, and covered by scenario tests before affecting execution behavior.

## Related docs

- [Wave 2 Cockpit Reliability Evidence Runbook](../../docs/testing/wave2-cockpit-reliability-evidence-runbook.md)
- [Wave 2 cockpit reliability evidence runbook](../../docs/testing/wave2-cockpit-reliability-evidence-runbook.md)
- `docs/source/generated/source-roadmap-traceability.md`

## Hypothetical account stress (`Scenarios/`)

`LinearAccountStressModel` evaluates operator-defined scenarios against retained brokerage
account snapshots: linear price shocks (uniform or per symbol), a simplified maintenance model
(Reg T 25%/130%, portfolio margin 12%, cash 0%, or scenario overrides), financing on the reported
margin loan at assumed simple rates over a horizon, and two closed-form reverse-stress figures
(the uniform move and the financing rate at which modeled headroom reaches zero). Stressed equity
is reported equity plus revalued position changes, so cash and the loan stay as reported. Options,
other-currency and unvalued positions are listed but not revalued, and an unvalued position makes
modeled headroom unavailable rather than zero. Totals are formed only within one currency.

`MarginStressScenarioService` reads baselines through `IMarginStressBaselineSource` (the host
adapts the Margin Control Center read), and `MarginStressRunStore` retains runs write-once under
`risk/margin-stress-runs/`. Each baseline carries a SHA-256 fingerprint of the inputs the model
reads, so verification can recompute a retained run and report evidence drift. Nothing here
creates orders, transfers, borrowing, journal entries or certifications; the model id and version
are retained with every run, and a model change must raise `ModelVersion`.

An optional `SourceRunId` selects the complete, authorized baseline set of a retained run instead
of current observations. `MarginStressScenarioService.RetainedBaselines.cs` validates saved
identity, owners, fingerprints and reproducible results before revision; it never repairs a
historical input from a current source. A revision receives a new ID and source lineage. Current
model compatibility is required, while older results remain readable. `CompareAsync` in the
comparison partial pairs explicit scenarios only on identical owner/account populations,
baseline evidence, currency and model; incompatible runs return explanations without deltas.
Account deltas are candidate minus reference, unavailable metrics stay null, and native currencies
remain separate. The store publishes complete JSON with a create-only final move to prevent
concurrent replacement. See [methodology, operator workflow and validation](../../docs/engineering/plans/retained-margin-scenario-exploration.md).

Model v3 adds two hypothetical decision aids. `LinearAccountStressModel.SolveCure` reports, per
scenario, the cash deposit and the pro-rata reduction of revalued longs at which headroom (after
horizon financing when known) is exactly zero, solved piecewise on whether the loan is fully
repaid. `MarginStressProposalModel` applies deposits, withdrawals, reductions and additions to a
copy of one baseline and evaluates it under the run's scenarios beside the current result. Trades
are at reported value with no costs; proceeds repay the loan first and any borrowing a proposal
needs is an assumption. Verification of v1/v2 runs ignores the cure fields they never produced.

