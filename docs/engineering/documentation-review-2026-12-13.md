# Documentation review on 2026-12-13

**Status:** archived
**Owner:** core-team
**Reviewed:** 2026-12-13

This dated review describes main at `518d72c6673d34082ba6f8403da960270f5d0eb8`. Use the
[Documentation Inventory](../documentation-inventory.md) for current folder ownership and the
[previous review](documentation-review-2026-12-10.md) for earlier findings and decisions.

The baseline had 721 Markdown files under `docs/`. The previous review had already tightened the
root README, routes, CLI reference and readiness language. This review started from its open
priorities, chose the ones not covered by open pull requests, and checked each against source.

## Summary of the baseline

The entry points (root README, `docs/README.md`, audience indexes) were accurate and routed
readers to registry-owned truth. The weaknesses were further down:

- Four operator tasks had no single procedure. Operators had to assemble account sync, execution
  evidence, backtest reproducibility and mark checks from source READMEs, blueprints and route
  tables. These are areas where money and trading evidence are involved.
- One reference page was wrong. The backtest preflight reference named a namespace that does not
  exist and listed three of the six default checks.
- The route-citation check proved only that a cited path was mapped somewhere. It did not catch a
  wrong HTTP method, and most API examples in operator guides name a method.

## Investigation passes

| Pass | Finding | Decision |
| --- | --- | --- |
| A · Introduction | The root README matched source: dependency versions in `package.json` and `global.json`, the adapter count, and the readiness posture. | Added task links for the two new guides only. |
| B · Capabilities | Brokerage sync, the execution audit trail, fill posting and mark admission are implemented. Nothing documented them as operator tasks. | Wrote two operator guides and three workflow entries. |
| C · Architecture | Fill-to-ledger posting is opt-in (`Execution:TradeFillLedgerPosting:Enabled`, default `false`). Paper-session journal batches are separate from the governed ledger. | Stated both in the execution guide. Left the architecture pages unchanged. |
| E · Providers | Sync coverage differs by provider. Interactive Brokers needs the vendor SDK build and returns no cash activity. Robinhood is read-only. Plaid has its own sync. | Published a sync coverage table that links to the validation matrix and makes no certification claims. |
| F · Financial integrity | Mark admission defaults: price above zero, observed date not in the future, at most 3 days old, at least medium confidence. One rejected mark blocks the whole batch. Exposure is shown at cost basis. A missing mark is shown as a gap. | Documented these with their limits. The fail-closed mark design (`W10-MARK-001`) is still in progress. |
| G · API | At the baseline, canonical docs had 1,119 method-qualified route citations. All of them matched source. | Added the method check so these stay consistent (see Pass O). |
| I · Testing | Reproduction outcomes and working-set refusals have tests in `tests/Meridian.Backtesting.Tests/ResearchWorkingSetReplayTests.cs` and the strategy-builder evidence endpoint tests. | Cited the behavior. Did not claim the engine is deterministic beyond what those tests show. |
| J · Workflows | Brokerage sync reports failures in its response body, not as HTTP errors. The browser cannot link accounts, run a sync, or choose a working set. | Documented the API path and named the UI gaps. |
| K · Organization | No operator page covered paper sessions, audit search or fill posting end to end. | Added both guides to the operator start paths and procedure index. |
| M · Readiness | `W10-MARK-001` and `W13-OMS-001` are in progress. | Kept those labels. The new guides do not authorize live trading or money movement. |
| O · Automation | `check-doc-route-citations.py` did not check HTTP methods. | Added a method check with a baseline and unit tests. |
| P · Publication | All examples use placeholders. | Added no account numbers or credentials. |

Passes D, H, L and N found nothing beyond the previous review's open priorities, listed below.

## Source evidence

- Brokerage sync: `BrokeragePortfolioSyncOptions.Default` (`StaleAfter` 30 minutes, default
  provider `alpaca`), `BrokeragePortfolioSyncService.RunSyncAsync`, `FundAccountEndpoints`,
  `BrokerageConnectionEndpoints`, `PlaidEndpoints`, `HostedBrokerageGatewayServiceCollectionExtensions`
  and `IBBrokerageGateway` (unsupported client without the SDK, no cash transactions).
- Execution: `ExecutionEndpoints` and its partials (submit status mapping, audit search, cancel
  incidents, circuit breaker), the composite risk validator registration in
  `WorkstationServiceCollectionExtensions`, `PaperTradingGateway` (`SupportsPartialFills: false`),
  `PaperOrderMatchingPolicy`, `KillSwitchSweepResult` and `DisabledTradeFillAccountingHandoffStatusSource`.
- Backtests: `BacktestPreflightService` (namespace `Meridian.Backtesting`, six checks),
  `BacktestEngine` (separate working-set check), `DesignerBacktestService` (daily equity dataset,
  366-day window, one run at a time) and the `StrategyBuilderEvidenceService` reproduction outcomes.
- Marks: `ValuationFreshnessPolicy.Assess`, `DailyMarkToMarketService` (the whole batch is blocked
  when any mark is rejected, policy resolution) and `PortfolioReadService` (strategy-run positions
  are `ReviewRequired`).

## Open pull requests checked

The review checked open pull requests for overlapping files. Specialist files were left with
these pull requests:

- #4183 and #4180: repository consolidation. They change the engineering, operations and status
  indexes.
- #4175: investment discovery.
- #4174 and #4173: declarative connectors.
- #4108: provider certification.

This review does not edit the engineering index, `docs/operations/`, `docs/status/` or the
declarative connector guide.

## Priorities for subsequent reviews

| Order | Open work | Impact, scope and verification |
| --- | --- | --- |
| 1 | Carried over: tie high-consequence API examples to permissions, request and response types, and refusal outcomes. The new method check covers the method only. | Medium to large. Exercise authorized and refused requests with synthetic inputs. Needs Level 2 review. |
| 2 | Carried over: reconcile the runtime CLI help with dispatch. Every gap listed in the [CLI reference](../reference/cli-reference.md#known-help-text-gaps) is still present in source. | Fixing it needs a source change and tests, so it was out of scope for a documentation batch. |
| 3 | Reconcile the `W10-MARK-001` blueprint with the code. It names `MarkFreshnessPolicy`, `MarkFreshnessPreviewService` and `PostgresMarkOverrideStore`, none of which exist; the policy class is `ValuationFreshnessPolicy`. | The blueprint describes design, not delivery. Mark the shipped names when the roadmap item next changes. Medium. |
| 4 | Document WPF entry points for brokerage sync and execution evidence. | Not verified in this review. Medium. |
| 5 | Carried over: account setup for Plaid investment holdings, portfolio cash and collateral, and backtest workflows in the browser once it can choose a working set. | Each workflow needs a seeded walkthrough. Medium. |
| 6 | Carried over: recovery drills, browser screenshot provenance, and the accounting and storage precision reviews from the previous review. | As described there. |
