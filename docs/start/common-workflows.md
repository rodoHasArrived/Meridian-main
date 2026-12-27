# Common Workflows

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-23

Task-oriented entry points for the things people most often want to do with Meridian. Each
workflow gives a starting point, prerequisites and links to the owning procedure. Run the source
examples from the repository root. For installed launch, preflight and recovery, use
[Operator Documentation](../operators/README.md).

Browser paths such as `/strategy/designer` below are relative to the workstation. In the host
address bar use `/workstation/strategy/designer`. API paths start at the host root.

Use the [CLI Reference](../reference/cli-reference.md) for options, handler boundaries and
known gaps in the host help.

> **Data in these examples is synthetic or public.** Never paste real account numbers,
> credentials or statements into issues, PRs or documentation.

## Workflow map

```mermaid
flowchart LR
    subgraph Data
        P[Connect a provider] --> H[Retrieve historical prices]
        H --> Q[Check data quality]
        Q --> X[Compare providers]
    end
    subgraph Research
        H --> F[Find candidates]
        F --> B[Run a backtest]
        H --> B
        B --> S[Promote to paper]
    end
    subgraph Trading
        A[Sync a broker account] --> E[Review execution evidence]
        A --> W[See possible losses]
    end
    subgraph Operations
        I[Import a statement] --> R[Reconcile and work breaks]
        R --> L[Review the ledger]
        M[Check marks] --> L
        L --> G[Produce a governed report]
    end
```

The diagram illustrates common navigation paths. Strategy promotion, journal posting and
report release each require their own evidence and approvals.

## 1. Try the seeded demo

**Prerequisites** are the [.NET SDK](../../global.json), Node.js 24, npm and Python 3.11 or newer.

```bash
npm --prefix src/Meridian.Ui/dashboard ci --include=optional
npm --prefix src/Meridian.Ui/dashboard run build
dotnet run --project src/Meridian/Meridian.csproj -- --seed-demo
```

The seeded demo needs no database, credentials or provider keys and lives in its own data root.
Reopen it with `--demo`; remove it with `--reset-demo`.

**Owner:** [Start Here: one-command demo](README.md#see-it-working-one-command-demo).

## 2. Connect and check a market-data provider

**Prerequisites:** an account with the provider; credentials stored as described in
[Provider credentials](../operators/provider-credentials.md), never in `appsettings.json`.

```bash
dotnet run --project src/Meridian/Meridian.csproj -- --validate-config
dotnet run --project src/Meridian/Meridian.csproj -- --validate-credentials
dotnet run --project src/Meridian/Meridian.csproj -- --test-connectivity
dotnet run --project src/Meridian/Meridian.csproj -- --detect-providers
```

`--validate-config` checks the configuration without starting the collector. `--validate-credentials` and
`--test-connectivity` contact the configured providers. `--detect-providers` shows which providers
are available and configured. `--provider-capabilities` lists what each provider family supports
without contacting a vendor.

**Not covered:** a passing connectivity test is not a `live-verified` result for any particular
use. What each provider declares is in the
[Provider Capability Matrix](../reference/provider-capability-matrix.md); what has been validated
is in the [Provider Validation Matrix](../reference/provider-validation-matrix.md).

**Owners:** [Provider credentials](../operators/provider-credentials.md),
[Alpaca onboarding](../operators/provider-onboarding-alpaca.md),
[Interactive Brokers onboarding](../operators/provider-onboarding-interactive-brokers.md),
[Setup Assistant](../operators/setup-assistant.md).

## 3. Retrieve historical prices

Request daily bars from Stooq. This example requires outbound access to a public provider and
writes to the configured data root. Use a dedicated development data root when evaluating it.

```bash
dotnet run --project src/Meridian/Meridian.csproj -- \
  --backfill --backfill-provider stooq --backfill-symbols AAPL,MSFT \
  --backfill-from 2024-01-01 --backfill-to 2024-12-31
```

When the provider flag is omitted, the request takes `Backfill.Provider` from configuration
(the sample selects `composite`). Review [routing and fallback](../operators/provider-backfill-operations.md)
for the sources that can serve your request. Inspect stored data with `--symbol-status AAPL` or
`--query summary`.

Stooq returns daily CSV data. The adapter records an **unknown adjustment basis**. Do not
assume raw prices or independently apply dividends and splits. Check expected sessions and
the [provider limits](../reference/provider-capability-matrix.md#stooq-daily-history) before using the series.

### Preview a synthetic file without a provider

After the [Debug build](README.md#net-setup), run this Bash example from the repository root.
It creates a temporary CSV and plans an import against a fresh data root. Keep the preview flag
in place. Omitting it can write bars.

```bash
sample=$(mktemp -d)
cat > "$sample/bars.csv" <<'CSV'
Date,Open,High,Low,Close,Volume,PriceBasis
2025-01-02,100,103,99,102,1200,raw
2025-01-03,102,104,101,103,1500,raw
CSV
dotnet run --no-build --project src/Meridian/Meridian.csproj -- \
  --import-bars-csv "$sample/bars.csv" --import-bars-symbol SAMPLE \
  --import-bars-data-root "$sample/store" --import-bars-preview
```

Expect **Raw**, two incoming and two new sessions, no revisions, a source SHA-256 and a plan
hash. No bars are appended. The two rows exercise the parser only. They establish neither
market coverage nor a usable research window. Before applying a real plan, check the
[CSV field defaults and revision rules](../reference/cli-reference.md#daily-bar-import-decisions).

**Owners:** [Provider backfill operations](../operators/provider-backfill-operations.md),
[data uniformity](../reference/data-uniformity.md).

## 4. Run a backtest

Backtests run from the workstation **Strategy** area (`/strategy/builder` and
`/strategy/designer`) and through the HTTP API. There is no CLI option. The seeded demo includes a
completed paper strategy run to inspect.

| Path | Route | What it keeps |
| --- | --- | --- |
| Strategy Builder | `POST /api/workstation/strategy/builder/run-backtest` | Nothing. It returns results with no run ID. Record the result as research evidence to keep it. |
| Strategy Designer | `POST /api/workstation/strategy/designer/run-backtest` | A strategy run with a `runId`, the strategy version hash and a data snapshot hash. |

For a retained result, [investigate the run](../operators/strategy-run-evidence.md) before
comparing Portfolio with posted books. Check for missing fills and an initial loss even when
the first chart point is the first observation.

Both need `ManageStrategies`. The Designer path accepts one symbol from the daily equity bars
dataset, a completed historical window of at most 366 days, and one run at a time. List retained
runs with `GET /api/workstation/runs/history` and compare them with
`GET /api/strategies/runs/compare?ids=<a>,<b>`.

In the browser, the Designer lists the backtests retained for the open saved draft under
**Templates and backtest proof › Retained runs for this design** (read from
`GET /api/strategies/{retainedStrategyId}/runs?type=backtest`, which needs `ViewStrategies` or
`ManageStrategies`). Each row shows status, total return, net P&L, fills, the strategy version hash,
a **Simulated** mark for simulated data, and a warning when the run belongs to another execution
account, and links to its run evidence. Select two to four rows and choose **Compare** to open them
in **Strategy › Promotions** (`/strategy/promotions?compare=<runA>,<runB>`), which compares them
with the same scoped compare read even when they are older than the recent runs that view lists.
The open draft is kept in the URL as
`/strategy/designer?draft=<documentId>`, so a reload or a shared link reopens the saved draft.
Reopening never starts a backtest. The server supplies the scoped run identifier in the saved draft summary.

Before a run, the engine checks its inputs. What preflight rejects and what each stage reports
is in [Backtest preflight and stage telemetry](../reference/backtest-preflight-and-stage-telemetry.md).

**Reproducibility.** To rerun against exactly the same data, seal a research working set with
`POST /api/storage/working-sets` (needs `ManageStorage`) and pass its ID as `workingSetId` on a
Builder run. The engine refuses the run if a requested symbol or date is outside the set or a
sealed file has changed. A recorded Builder result can be rerun with its **Reproduce** action,
which reports `Reproduced`, `Diverged` (an input such as bars, dividends, corporate actions,
Security Master records or the engine changed) or `CouldNotRun`. In the browser, seal and verify
working sets in **Data › Storage › Research working sets**, then choose one under **Data basis** on
the Strategy Builder backtest card. The result names the data basis it read. See
[Backtests on a Frozen Dataset](../operators/research-working-sets.md).

**Desktop app:** **Strategy › Studio › Backtest** runs the engine in process rather than through
the HTTP API, and **Strategy › Studio › Strategy runs** lists and compares two runs at a time. The
desktop cannot reproduce a recorded result or choose a working set. Strategy Builder definitions
open from the Backtest page's **Composed strategies** dialog.

**Not covered:** a backtest result is research evidence. It does not authorize paper or live
trading; promotion has its own evidence and approval gates. Broader strategy formulation is
in progress on the roadmap (`W13-STRAT-001`).

**Owners:** [Strategy engine foundation](../architecture/strategy-engine-foundation.md),
[strategy builder integration](../architecture/strategy-builder-integration.md).

### Inspect a loss across runs

In **Strategy → Promotions** (`/strategy/promotions`), select two to four retained runs,
choose **Compare**, then **Inspect comparison**. Read comparison limits and observed date
counts first. Select a peak, trough or recovery date to see every peer at that point.
Use arrow keys and Enter on either plot. The slider includes dates between plotted points.
An earlier source date means the last value was carried forward.

The shared window starts each equity index at 100. This differs from the [native run peak](../operators/strategy-run-evidence.md#check-the-first-loss), which can include opening capital before the first observation. A fall from 200 to 100 is a −50% drawdown.
The reported full-run drawdown below is an amount in the run's own units. Currency is unspecified.
Cash movements can affect the index. Review **Run sources and calculation basis** before
drawing conclusions. Missing observations can hide losses or recoveries.

**Back to selection** retains the selection on this page. If a curve is unavailable, read
the reason, check access or retention, and compare again. Changing the set clears results.
Reloading does not save the comparison or trigger an approval. Use **Diff** for exactly
two runs when checking assumptions. The separate **Chart** action compares positions within
each run's own span, which may cover different dates.

## 5. Validate a statement and reconcile

For local validation, use the connector-backed path with the repository's synthetic
[camt.053 fixture](../../tests/Meridian.Tests/TestData/Golden/statement-connectors/camt053-sample.xml).

```bash
dotnet run --project src/Meridian/Meridian.csproj -- \
  --statement-validate --statement-broker samplebroker --statement-date 2026-05-31 \
  --statement-source-path tests/Meridian.Tests/TestData/Golden/statement-connectors/camt053-sample.xml
```

Check `valid=True` and the expected row count. For a multi-statement camt.053 input, retain the
displayed statement choice and check its period and account before using it.

For governed casework, use an authenticated operator and the
[Statement Reconciliation Report procedure](../operators/statement-reconciliation-report-operations.md).
It resolves the active account binding, primary book and exact open period before retaining the
statement. Use its returned workflow ID and reconciliation handoff to follow any breaks.
A reconciliation disposition and a correcting journal have separate authorities. See the
[ledger architecture](../architecture/ledger-architecture.md) for posting and period controls.
Casework changes need `AdminMaintenance`, `ManageDirectLending` or `ModifySecurityMaster`. A
casework call can return HTTP `200` without changing the case, so read `transitionStatus` in the
response; the [reconciliation API authorization reference](../reference/reconciliation-api-authorization.md)
lists each route's permissions and refusal codes.

The standalone `--statement-reconcile` command prints match and unresolved counts for its
file-based matching path. This command supplies no mapping profile, so the generic
`local` source returns zero matched rows.
Treat queue publication as a separate outcome and verify it through the governed procedure.

## 6. Review the ledger and produce a report

Open **Accounting → Ledger** for journals and trial balance, and **Reporting** for governed
report packs with line provenance and PDF or XLSX export.

An MCP client can read through the local host using the server's read-only ledger,
reconciliation and Security Master tools. Start the intended host first and configure the
[MCP host URL and operator session](../../src/Meridian.Mcp/README.md#accounting-reads).

```bash
dotnet run --project src/Meridian.Mcp/Meridian.Mcp.csproj -- --profile analyst
```

**Not covered:** the `analyst` profile offers only read-only product tools, which cannot post journals.
Without it the server also offers the repository tools developers use, including one that can edit
files (`apply_repo_edit`).

To investigate a booked change, compare compatible posted periods in the browser and select
**Explain change**. Check the scope and cutoff, then open the contributing journal and its proof.
A zero residual establishes arithmetic agreement within that comparison. Check unclassified entries
and missing or unreviewed source evidence before drawing an economic conclusion. See
[Posted Balance Explanations](../operators/posted-balance-explanations.md) and
[Governed Reporting Operations](../operators/governed-reporting-operations.md).

## 7. Investigate a failure

| Symptom | First action | Then read |
| --- | --- | --- |
| Host will not start or configuration rejected | `--validate-config`, then `--selftest` | [Operator runbook](../operators/operator-runbook.md) |
| Provider calls failing | `--test-connectivity` | [Failover and recovery](../operators/failover-and-recovery.md) |
| Suspected WAL corruption after a crash | Stop the affected writer and preserve the coordinated recovery set | [Failover and recovery](../operators/failover-and-recovery.md#ingest-wal-replay-semantics) |
| Stored files from an older version | `--check-schemas` | [Storage design](../architecture/storage-design.md) |
| An alert fired | — | The alert's `runbook_url`, which always resolves into the [operator runbook](../operators/operator-runbook.md) |

WAL repair can rewrite sealed segments and retains the rewritten originals in quarantine.
Follow the [storage write-error procedure](../operators/operator-runbook.md#storage-write-errors)
and preview first with `--wal-repair --dry-run`, which scans without rewriting
([dry-run precedence](../reference/cli-reference.md#dry-run-precedence)).

## 8. Sync a broker or bank account

Connect the provider in **Settings → Providers** (Plaid: **Data → Providers**), link the broker
account to a fund account, then run the sync:

- `POST /api/fund-accounts/{accountId}/brokerage-sync/link`
- `POST /api/fund-accounts/{accountId}/brokerage-sync/run`
- `GET /api/fund-accounts/{accountId}/brokerage-sync/status`

A run reports its outcome in the `health` field, not the HTTP status. Health turns `Stale` when
the last success is more than 30 minutes old.

**Not covered:** sync is read-only. It does not post journals, place orders or move money, and a
cached snapshot is never trading authority. Compare broker state with the books through the
sync's ledger reconciliation.

**Owner:** [Brokerage and Bank Account Sync](../operators/brokerage-account-sync.md).

## 9. Review execution evidence

Open **Trading → Orders** for the blotter and the execution journey of an order. Use
`GET /api/execution/journal/orders/{orderId}` for its event history and
`GET /api/execution/audit/search` (filter by `orderId` or `correlationId`) for the audit trail.

**Financial semantics:** a paper fill updates the trading book. It reaches a ledger only on hosts
that enable `Execution:TradeFillLedgerPosting:Enabled`, which is off by default. Paper fills never
fill partially, and slippage is charged as a cost without moving the fill price.

**Owner:** [Execution Evidence Review](../operators/execution-evidence-review.md), which also
covers the kill switch and cancel-all incidents.

## 10. Check marks before valuation

Daily valuation admits a mark only if it is positive, has an observation date that is not in
the future, is no more than three days old and has at least medium confidence. These are the
defaults of `ValuationFreshnessPolicy` (version `mark-freshness-v1`). A fund's pricing policy
sets its own maximum age, an additional quality policy can only tighten it, and confidence below
medium is never accepted. Any other mark is `ReviewRequired`.
One rejected mark blocks the whole daily mark-to-market batch, so no draft journal is created.
A holding the daily mark cannot value, such as a bond, an option, a future or a swap, blocks it too.
Value it by its own method and add it to the schedule's `exclusions` with a rationale and an evidence
reference; the rest of the book is then marked. The batch is labelled partial on its drafts, status and
evidence, and the daily-valuation step of the close stays under review until each excluded holding has a
[confirmed value](#confirm-a-holding-valued-elsewhere). A holding with a missing or stale mark cannot be excluded.
Preview a batch with `POST /api/ledger/journal-automation/daily-mark-to-market-preview`.

Each mark moves a holding from its carrying value in the ledger to its market value. Trade fills post
without an entity, so the carrying value also counts journal lines that name no entity, unless another
entity posts to the same account.

When a holding has been sold, the next scheduled run drafts a journal that takes its remaining mark
back out. It does this only when the ledger carries no cost for the holding. If a sale has not reached
the ledger yet, or the security is no longer active, the mark stays in place and the run summary says
why under `Review:`. A sold holding without an acceptable price is listed as a blocker but does not
stop the holdings you still own from being marked. The same applies to a sold holding that the schedule
still lists under `exclusions`: release it by its own method, or remove the exclusion so that the next run
takes the mark out.

**Financial semantics:** a missing mark is a gap, not a zero, and position views show no mark
rather than presenting cost as a price. `GET /api/portfolio/exposure` values strategy-run
contributions at cost basis, not at marks. Ledger NAV uses the last posted mark on or before each
date. Strategy-run positions are always `ReviewRequired` because a snapshot time is not mark
evidence. The full fail-closed mark design (`W10-MARK-001`) is still in progress.

**Desktop app:** each position shows its mark assessment in **Portfolio › Accounts › Account
portfolio** and **Aggregate portfolio**, and in **Portfolio › Fund › Fund portfolio**, which also
holds the NAV trend. The desktop has no daily mark-to-market preview; use the route above.

**Owners:** [Fail-closed marks blueprint](../engineering/blueprints/w10-mark-001-fail-closed-marks.md)
(design, not delivery) and [mark acceptance walkthrough](../testing/w10-mark-seam-operator-acceptance.md).

### Confirm a holding valued elsewhere

Send `holdingConfirmations` with the batch approval, or later to the same route,
`POST /api/ledger/journal-automation/daily-mark-to-market-batch-lifecycle`. Each entry gives the security, the
account as the run reports it, the valuation date of the run, the total market value, its currency and an
evidence reference. The server records who confirmed it and when, on the run and in the accounting audit trail.
The person who excluded a holding cannot confirm its value.

The confirmation supports the close and posts nothing. If the holding's carrying value must change, post that
through its own method. Every new run needs new confirmations. There is no browser or desktop form for this yet.

## 11. Find out why two data providers disagree

Open the instrument's record and choose **Source agreement**
(`/records/instrument/{securityId}?tab=sources`), or use **Compare across providers** on a gap in
**Data → Review data diagnostics → Data quality**. Pick the UTC day, the ticker, and trades or
quotes. Then choose **Inspect** on a difference to see each provider's exact value and event time.

This needs two or more providers streaming the same ticker into this host. Read the outcome first:

| Outcome | What it means |
| --- | --- |
| No observations, or one source | Nothing was compared, so agreement is unknown |
| Several sources, never close enough in time | Nothing was compared |
| No retained alerts | Comparisons were made and no difference above tolerance is still held. Older ones may have been dropped |
| Disagreement recorded | At least one difference exceeded the tolerance |

**Financial semantics:** Meridian does not say which provider is right. Streams are matched by
ticker text, so currency, price basis and unit are not verified, and two events at the same time may
be different trades. Agreement does not make a price fit for valuation; see
[Check marks before valuation](#10-check-marks-before-valuation).

**Not covered:** each exact comparison is held in memory for up to seven days and is lost when the
host restarts. Export what you need to keep. **Saved differences** are kept for 30 days, but hold only
the count and largest difference for about each minute. To see whether a strategy acted on a disputed
price, open the order in the trade journal and read its strategy decision. To ask whether a *backtest* or a *shortlist* depends on the
provider, use the source checks in the Strategy Builder instead.

**Owner:** [Operator runbook, data-quality gap procedure](../operators/operator-runbook.md).

## 12. Find investments to research

Open **Strategy → Strategy Builder → Discovery** in the browser. It screens stored daily bars and
retained company filings. It contacts no provider, so load prices first
([step 3](#3-retrieve-historical-prices)). Reported figures need
[EDGAR data](../reference/edgar-reference-data.md) frozen as a research dataset.

1. Choose a universe and a screen date, then add criteria such as return, volatility, revenue growth
   or net margin.
2. Rank the shortlist. Each row shows how every term contributed.
3. Compare two to eight candidates.
4. Save the screen to rerun it, or turn on daily monitoring. A change in the shortlist appears in the
   operator inbox.
5. Freeze the shortlist as a population and backtest it. The population never changes afterwards.

You need `ViewStrategies` to screen and compare, and `ManageStrategies` to save, freeze or backtest.

**Financial semantics:** a missing value makes a criterion **unknown**, never zero. Filings count from
the day after they were filed. Stored bars carry no record of when they became known, so a past
screen date reads prices as stored now, including later corrections. A ranking is an ordering, not a
recommendation, and backtesting a shortlist over the period that chose it flatters the result.

**Not covered:** the desktop app has no discovery panel. Bonds are screened separately, in
[Bond workflows](../operators/bond-workflows.md).

**Owner:** [Strategy builder discovery](../engineering/strategy-builder-discovery.md).

## 13. See what your holdings could lose

Open **Portfolio** and find **What could these holdings lose?** All three studies read current
holdings and need permission to view trades. The first two replay stored daily prices; the third
reprices from current quotes.

| Question | Study | Where |
| --- | --- | --- |
| What if the worst days in stored history happened now? | [Worst single days](../operators/holdings-loss-study.md) | Browser and desktop |
| What if a past stretch, such as early 2020, happened again? | [A past period](../operators/holdings-period-replay.md) | Browser and desktop |
| What if prices, volatility or rates moved by an amount I choose? | [Moves I choose](../operators/holdings-scenario.md) | Browser and desktop |
| Which of these trades or hedges holds up best, and what cash does each take? | [Trades side by side](../operators/holdings-choices.md) | Browser |
| Would the same fall cost me more than last month, and why? | [Keep a scenario](../operators/holdings-scenario.md#keep-a-result-and-see-what-changed) or [a replay](../operators/holdings-period-replay.md#keep-a-replay-and-see-what-changed) | Browser and desktop |

Each study can include draft trades, so you can see whether a hedge helps before you place it.
To see how close you are to a limit, open **Trading → Risk → Room left before each limit**
([guide](../operators/risk-limit-board.md)).

**Financial semantics:** every figure is hypothetical. A holding that cannot be priced or replayed is left
out and listed, so the total can understate the loss. Check the holdings left out before you use a figure.

**Not covered:** no study saves a result, places an order or feeds a risk limit. The pre-trade
rules enforce limits; the board only displays them.

## Where to go next

- [Validation and evidence map](../testing/validation-evidence-map.md): what each check proves.
- [Operators](../operators/README.md): installation, preflight, runbooks.
- [Engineering](../engineering/README.md): build, test and contribution workflow.
