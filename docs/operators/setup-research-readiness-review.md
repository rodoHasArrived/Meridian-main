---
title: Setup Assistant research readiness review
status: active
reviewed: 2026-12-23
audience: operators and maintainers
---

# Setup Assistant research readiness review

Reviewed main at `6142f9867d`. For operator steps see [Setup Assistant](setup-assistant.md). Earlier
reviews: [continuity](setup-continuity-review.md) and [upgrade coverage](setup-upgrade-review.md).
Those cover the installation architecture; this one covers what changed and what remains.

## Findings

Each was reproduced on an isolated host with an empty data directory, no database and the default
synthetic source.

| Finding | Evidence |
| --- | --- |
| Research was reported **Ready** with nothing to replay. | `historical-research` required `data-root` and `market-data-source`. `StrategyBuilderBacktestService` reads bars stored under the data directory and never reads `DataSource`. |
| Every backtest was refused without a Security Master database, which setup called optional. | `StorageFeatureRegistration` always registers `SecurityValidationGateService`. `BacktestPreflightService` runs it before each backtest and fails on an unresolved ticker. Without the database, no ticker resolves. |
| The database-free goal therefore promised something no host can do. | `minimal-offline` selected `historical-research` and described "backtesting on bundled synthetic data". No bars are bundled. |
| The default configuration has no offline price source. | `ProviderFactory.CreateSyntheticBackfillProvider` needs `Backfill:Providers:Synthetic:Enabled`; selecting `DataSource: Synthetic` does not enable it. |
| Following the database step on a new database stopped the host. | `SecurityMasterTermsCapabilityVerifier` refuses startup until an operator activates the terms capability floor. The step said only "restart; the host applies its bundled migrations". |
| Bars from deployment-scheduled backfills break a backtest. | `JsonlBackfillBarWriter` stores bare `HistoricalBar` records; `JsonlReplayer` accepts market events only and fails with "Malformed JSONL record". It validates each record before filtering by symbol, so in the default by-date layout one such file breaks every instrument. Fixed after this review: scheduled backfills store market events, and replay reads the earlier files in place. |
| A saved market data source was judged as if it were running. | `SetupAssistantService` read `DataSource` from the saved file. `ConfigStore.GetChangeStatus` already knew the change was pending. |
| An added capability could not be removed. | The progress endpoint accepts a shorter list; the panel only ever added to it. |

## Decision

Extend the planner with two prerequisites whose evidence comes from what a backtest itself uses: the
stored bar files the replay engine reads, and the host's own validation gate. The alternatives were
rejected:

| Alternative | Why not |
| --- | --- |
| Relax the validation gate for research | It is a governance control. Whether ungoverned research should pass it is a product decision, not a setup one. |
| Have setup load sample bars itself | It would add a second way to write market data, and could mix generated prices into a store of real ones. The link opens the existing preview-and-submit form instead. |
| Create instrument records from stored tickers | A ticker does not identify an instrument. |
| Declare research ready once a database is configured | Configuration does not show that the gate accepts any instrument. |

The inspection runs when an operator changes page, so it is bounded: at most 20,000 directory
entries, the first record of at most 25 files, and five gate lookups under the readiness timeout. Reaching
a limit, a failure or a timeout yields **Unverified**, never "none stored" and never ready.

## Remaining opportunities

| Rank | Smallest useful improvement | Owner | Accept / reject |
| --- | --- | --- | --- |
| 1 | Decide whether research over instruments outside Security Master may run, labelled ungoverned. `StrategyBuilderBacktestRequest.RequireSecurityMaster` defaults to false, but the preflight gate refuses the run anyway. | Product owner, backtesting | One documented rule / two rules that disagree |
| 2 | Done: scheduled-backfill bars are stored as market events, and files already stored are read in place. | Storage | A backtest runs over them / existing files are rewritten without a receipt |
| 3 | Give a new, empty Security Master database a reviewed first-activation path. | Security Master rollout owner | A new installation starts without hand-written SQL / an existing fleet's gate is bypassed |
| 4 | Let an operator enable the Synthetic historical source from Settings. | Backfill provider settings | Works without a file edit / enabled by default beside real sources |
| 5 | Verify that the configured brokerage gateway routes to simulation before calling paper trading ready. | Execution registration | Live routing removes the claim / setup changes routing |
| 6 | Show the Setup Assistant plan in the desktop workstation from the same endpoint. | WPF Settings | Interactive Windows check / a second plan |
| 7 | Show per-feed entitlement when a provider reports it. | Provider readiness | A denied feed stays restricted / inferred from login |
| 8 | Show the age and scope of the last verified restore drill. | Recovery scripts | Stale or wrong scope is refused / a file's presence counts |
| 9 | Detect a market data source edited directly in the configuration file. | Host startup | The startup value is retained without secrets / polling the file |

No onboarding time, completion rate or satisfaction figure is claimed.
