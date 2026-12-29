---
title: Setup Assistant
status: active
owner: core-team
reviewed: 2026-12-28
audience: operators
---

# Setup Assistant

The Setup Assistant is the first panel on **Settings**. It answers three questions for the
installation you are looking at:

1. Which capabilities do I need for what I want to do?
2. Which of them work right now, and which do not — and why?
3. What is the next thing to configure, and where is it configured?

It stays useful after first-run onboarding: open it whenever you add a capability, after an
upgrade, or when something that used to work stops working. The same plan is available
[from the command line](#from-the-command-line) before the host starts, and to an assistant
through the read-only [`get_setup_readiness`](#from-an-assistant-mcp) MCP tool.

## Goals (profiles)

Pick the goal closest to how you use Meridian. A goal only selects which capabilities you see
in your plan; it never installs, enables, or grants anything.

| Goal | Capabilities |
| --- | --- |
| Minimal or offline | Local workstation, market data collection (synthetic data). No database needed. Backtesting is not included because it needs the Security Master database |
| Market data workstation | Local workstation, market data collection, Security Master |
| Quantitative research | Local workstation, research and backtesting, market data, paper trading |
| Portfolio management | Local workstation, portfolio records, market data |
| Investment accounting / Fund operations | Local workstation, Security Master, portfolio records, investment accounting, governed reporting |
| Trading and execution | Research, market data, paper trading, and live trading (always shown as governed separately) |
| Custom | Local workstation plus the capabilities you add |

If you completed first-run onboarding, the starter workspace you chose there is used as your
goal until you pick another one. Use **Add a capability later** to add one capability without
changing anything you already set up. **Remove from my setup** drops a capability you added; it
changes only your plan, never the host. A capability that belongs to your goal has no such button:
choose another goal instead.

### Compare goals before saving

In Settings, choose a different goal to preview it. The current plan remains below
the preview. Check which capabilities would stay, join or leave the checklist.
The preview lists each newly required check once, including checks the host already
verified. A previously optional check can become required. The host orders actionable
steps after saving, so the number of new requirements can differ from the step count.

**Cancel preview** leaves the plan untouched. **Save goal** updates personal progress
for the signed-in operator. It preserves added capabilities and deferred steps. It
does not configure services, move data or grant access. Reopening Settings, rechecking
or saving another change replaces an unsaved preview. If a save fails, reload Settings
to confirm what the host retained before trying again.

In **Your capabilities**, expand **Inspect prerequisites** to see required and optional
checks, who controls them, deferrals and available configuration links. For example,
switch from Minimal or offline to Quantitative research to see whether the host has
Security Master, price history and instrument evidence. Use the host's Backfills
link for missing daily bars. Generated prices are synthetic. The goal does not load bars.

**Recheck readiness** compares capability and prerequisite statuses with the previous
plan on screen. It includes optional checks. An unchanged status cannot establish
that configuration values, permissions or financial records are unchanged. The comparison
lasts only until the next action or reload. If the selection changed elsewhere, review
the returned plan before comparing again. A failed recheck withdraws the old results.

## What the statuses mean

| Capability status | Meaning |
| --- | --- |
| Ready | Every required prerequisite is verified by the host. |
| Configured, not verified | Configured, but configuration alone cannot prove it works (for example, a provider connection that has not been tested). |
| Degraded | Works, but the host reports a degraded dependency. |
| Not configured | None of the required prerequisites are configured. |
| Setup incomplete | Some required prerequisites are configured and some are not. |
| Configuration rejected | Configured, but the host rejected it (for example, a database whose migrations did not complete). |
| Dependency unavailable | Configured, but missing or unreachable now (for example, the data directory). |
| Unverified | A check could not run, timed out, or is still running. Never treated as ready. |
| Governed separately | Needs authorization that setup cannot grant. Live trading is always in this state. |

A missing configuration file is **Not configured**, not a failure: Meridian runs on built-in
defaults until you save settings once. An existing file the host cannot load is **Dependency
unavailable**.

A database **connection** and its **schema** are separate prerequisites. A configured
connection string is configuration; only the host's startup migration receipt proves the
database was reachable and the schema migrated.

Without a database connection, each store behaves differently. The prerequisite says which applies:

| Missing connection | What the host does |
| --- | --- |
| Ledger | Has no ledger store. Ledger books and journal posting are unavailable. |
| Security Master | Has no Security Master store. Instruments cannot be created or amended, and lookups return no records. |
| Fund accounts, fund structure | Keeps them in local files under the data directory (`governance/`). This is for development only: a host starts this way only with `MERIDIAN_USE_INMEMORY_GOVERNANCE=true`, which is refused in Production. |
| Direct lending, banking, money market, asset operations | Holds loans, payments and bank transactions, money-market fund records, and instrument positions in memory. **They are lost when the host restarts.** This is for development only. |

Direct lending uses the Security Master connection when it has none of its own.

## What a backtest needs

**Historical research and backtesting** is ready only when all of these are verified:

1. **Local data directory** and **Security Master database connection**.
2. **Stored price history.** A backtest replays daily bars already stored under the data directory.
   Choosing a market data source does not load any. The step links to **Backfills**:
   - When a source of real prices is active, the form opens empty and you choose the source.
   - When only the Synthetic source is active, the form opens with it and `SPY` filled in. Its
     prices are generated for demonstration. Preview and submit the form to store them.
   - To work offline, [turn on generated prices](#generated-prices-for-offline-work). You can also
     import a CSV on the host with `--import-bars-csv`.
3. **Instruments accepted by Security Master.** The host checks every instrument of a backtest with
   its Security Master validation gate and refuses the run when one fails. The assistant asks the
   same gate about the first five instruments that have stored bars, and names the ones it refuses.
   Create or correct their records in **Security Master**; setup never creates them.

Ready means a backtest can start. It does not mean the stored bars cover the instruments and dates
of a particular strategy: the run checks that. If any sampled bar was generated, the capability is
labelled **Synthetic data**. Every storage naming convention is recognised. Recorded ticks alone show
**Configured, not verified**.

Daily bars stored by a *deployment-scheduled* backfill count, including files stored by earlier
versions. Weekly, monthly and intraday files do not: a backtest replays daily bars and leaves them
out. A backtest reads only an instrument's own folder when the data directory has one, so the step
names instruments whose daily bars are stored only elsewhere.

### A new Security Master database needs activation

Both `--setup-readiness` and `--feature-capabilities` report Security Master as **Unverified**
when a connection is configured. These offline commands cannot check the database.
The running host reports **Ready** only after it confirms the schema migration and
verifies the active terms capability floor. Operations that write terms still check
compatibility separately on each command.

The host applies its migrations at startup, then stops with *"declared-term writes require an
installed and activated minimum capability floor"* when a new Security Master database has no
activated floor. `MERIDIAN_DATABASE_URL` configures Security Master too. Before you restart on a new
database, follow [Security Master Terms Contract Rollout](security-master-terms-contract-rollout.md).
Setup never activates it.

## Generated prices for offline work

The built-in Synthetic source generates daily bars without an account or an internet connection.
It is off by default. In the Setup Assistant, expand **Generated prices for offline work**:

1. Read what it does and tick **I understand these are not real prices**.
2. Choose **Turn on generated prices**. The running host uses the change for its next load; no
   restart or file edit is needed. The badge shows what the host actually offers. **Restart needed**
   means the setting is saved but the host has not taken it.
3. Load bars from **Backfills** with the Synthetic source. Turning the source on loads nothing.

When real sources are also active they are tried first. A scheduled or multi-source load can still
store generated bars when they return none, so choose a single source to prevent that. Generated
bars keep their synthetic label, and **Turn off generated prices** does not delete them.

This saves `Backfill:Providers:Synthetic:Enabled` in the host configuration file and keeps the
seed, priority and every other setting. When `MDC_SYNTHETIC_MODE` or an overlay configuration file
turns the source on, it stays on: the assistant says so and offers no switch. Saving needs the `ManageProviders` and `ModifyConfig`
permissions.

## What paper trading needs

**Paper trading** is ready only when a market data source is available and the host's own order gate
accepts simulated orders. The assistant asks the gate that order submission asks, and shows its
reason when it refuses.

| Host configuration | Shown as |
| --- | --- |
| Gateway `paper`, paper orders switched on. **New installations start this way.** | Verified |
| Gateway `paper`, paper orders not switched on, as in configuration files created before 2026-12-24 | Not configured |
| Gateway `paper` with live execution on: every order is refused | Rejected by host |
| A broker gateway with live execution off: the paper gateway runs, and every order is refused | Rejected by host |
| A broker gateway with live execution on: orders go to that broker account | Not configured, whatever the connection test says |

New installations accept paper orders. Meridian writes the setting when it creates the configuration
file. The installers, `--quickstart`, `--preset`, the setup wizards, the sample configuration,
`--generate-config` templates and the demo workspace include it. Live execution stays off.

**Copying the sample file by hand turns paper orders on**, whatever an earlier file said. If you replace
a lost configuration file that way, set the value to `false` first when it should refuse them.

An installation counts as new only when nothing suggests an earlier one. Meridian and the installers
look in the new file's folder, the working folder, the `config` folder of each, and their parent
folders. Any of these there keeps paper orders refused:

- a configuration file, or a retained, backed-up or damaged copy of one
- a record of a completed save, or that a host started with a configuration file
- an environment-specific file, such as `appsettings.Production.json`, that states whether paper orders
  are accepted

They stay refused until you switch them on. A host running without a configuration file refuses them
too; after its first save creates the file, restart it.

Rerunning setup or generating a template over an existing file keeps that file's `Execution` and
`PaperTrading` sections, including any live execution switch.

**Upgrading does not change an existing configuration file.** To accept paper orders there, merge this
into the file and restart. To refuse them on a new installation, set the value to `false`. It does
not enable live trading:

```json
{
  "Execution": {
    "Brokerage": {
      "Gateway": "paper",
      "LiveExecutionEnabled": false,
      "BrokerFlows": { "paper": { "PaperOrderFlowEnabled": true } }
    }
  }
}
```

Setup shows this step but does not write it, because order routing is an execution control. A paper
ticket also needs a fund account, and every order still passes the host's risk checks.

Before 2026-12-24 the assistant showed paper trading as **Ready** whenever the gateway was named
`paper`. If you rechecked readiness then, it can now say that paper trading is no longer ready. The
host has not changed; the earlier answer was wrong.

## On the page you are using

You do not have to open Settings to find out why a page is empty or refuses an action. When a
capability the page needs is blocked or degraded, the browser and desktop workstations show a
notice above the page. It names the capability, what the host does without it, and the steps
that remain. In the browser, **Hide** removes it for this visit; it returns if the capability's
state changes.

| Page | Capability it needs |
| --- | --- |
| `/trading` and its pages | Paper trading |
| `/data` and its pages | Market data collection |
| `/strategy` and its pages | Historical research and backtesting |
| `/portfolio` (home page only) | Portfolio records |
| `/portfolio/loan-book`, `/portfolio/obligations` | Loan servicing |
| `/accounting` and its pages, except Security Master and margin control | Investment accounting |
| `/accounting/approvals` | Investment accounting and payment approvals |
| `/accounting/factor-paydown` | Investment accounting and asset operations |
| `/accounting/security-master` and `/records/instrument` pages | Security Master |
| `/reporting` and its pages | Governed reporting |

Money-market fund records have a setup check, but no workstation page shows them yet, so check
them in the Setup Assistant or with `--setup-capabilities money-market-funds`.

No notice does not mean the page is ready. Other pages, such as NAV and margin control, are not
assessed. An unverified capability or a failed
readiness read shows no notice either, because neither is evidence of a problem. Deferring a step
does not hide the notice.

## Provider and brokerage connections

When the configured market-data source or brokerage gateway is a real provider, the assistant
reads the same evidence as **Provider Connections** (`/api/providers/readiness`):

| Provider evidence | Prerequisite shown as |
| --- | --- |
| No stored credentials, or only some of them | Not configured |
| Credentials rejected, or the last connection test failed | Rejected by host |
| Connected but degraded (failover active, high degradation score) | Degraded |
| Verified by a connection test **and** currently connected | Verified |
| Credentials stored but never tested, a stale test, or no evidence | Configured, not verified |

After you save a different market data source, the prerequisite shows **Configured, not verified**
until the host restarts. The running host may still use the source it started with, so evidence
about the saved one is not evidence of what is running. Saving the original source again clears it.
This covers changes saved through the running host; it does not detect edits made directly in the
configuration file.

A verified connection never establishes entitlement to every feed, exchange, or instrument the
provider offers, and a verified brokerage connection never grants trading authority or widens
account scope. Live trading stays **Governed separately** whatever the connection shows.

## Where things are configured

Every step names the setting behind it and who owns it:

- **Host environment** — environment variables such as `MERIDIAN_DATABASE_URL`. Set them on
  the machine running the Meridian host and restart it. The browser cannot change them.
  See [Environment Variables](../reference/environment-variables.md).
- **Host configuration** — `appsettings.json` keys such as `DataRoot` and `DataSource`.
  Changing `DataRoot` does not move data already stored under the old directory.
- **Governed** — live trading. Enabling `Execution:Brokerage:LiveExecutionEnabled` is a host
  change outside setup, and every strategy still needs promotion and approval. See the
  [live trading engine safety posture](../engineering/live-trading-engine.md#safety-posture-paper-first)
  and the [manual override routes](../reference/provider-capability-matrix.md#live-execution-manual-override-routes).

## Changing the data directory

Expand **Change the data directory** to move Meridian's local data directory (`DataRoot`) to a
new location. It shows the directory saved in configuration and the directory the running host
actually uses; the two differ after a saved change until the host restarts.

1. Enter a path relative to the configuration file's directory and choose **Preview change**.
   The preview changes nothing: it does not create the directory, move data, or write settings.
2. Read the consequences. The preview lists, by severity:

   | Finding | Severity | Meaning |
   | --- | --- | --- |
   | Not an accepted path | Blocks change | Absolute paths and `..` segments are refused, the same rule as the storage settings. Set an absolute location in `appsettings.json` instead. |
   | A file, an unlistable directory, or no existing parent | Blocks change | Meridian could not use or inspect the location. |
   | Less than 2 GiB free | Blocks change | The host reports its data directory as degraded below 2 GiB. |
   | Directory does not exist yet | Acknowledge | Setup does not create it. Create it before restarting: the host reports a missing data directory as failing. |
   | Directory already has contents | Acknowledge | After the restart Meridian uses what is there, including another installation's workspaces or setup progress. |
   | Current directory holds data | Acknowledge | Nothing is moved. Collected data, workspaces, first-run choices, and Setup Assistant progress stay in the old directory and are not visible until you copy them. |
   | Free space could not be measured, or directories overlap | Acknowledge | The preview cannot confirm the location is safe. |
   | Restart, databases | Note | The change takes effect at the next host restart. Database records are not in the data directory and are not affected. |

3. To save, tick the acknowledgement (when asked) and choose **Save data directory**. The host
   re-evaluates the preview under the configuration lock and refuses the save when the location
   is no longer acceptable, the acknowledgement is missing, or the saved setting changed since
   your preview. A refused save leaves the configuration file exactly as it was. If the save cannot
   be confirmed (for example the connection dropped), the page reloads the saved setting from
   the host instead of reporting either outcome.
4. Restart the Meridian host. Until then, the data directory prerequisite shows
   **Configured, not verified** with the old and new directories, and your setup progress and
   first-run choices stay where they are. After the restart, recheck readiness.

Saving needs the `ModifyConfig` permission. It writes only `DataRoot` in the host configuration
file; every other setting is kept.

## Deferring, resuming, and rechecking

- **Defer for now** moves a step to the end of your plan. The capabilities that need it stay
  unavailable; deferring never marks anything ready.
- Your goal, added capabilities, and deferrals are saved per operator in
  `<DataRoot>/workspaces/<user>/setup-assistant.json`. The file holds ids and timestamps only —
  no connection strings, credentials, or authority.
- Readiness is recomputed on every visit, so resumed setup always reflects the host as it is now.
- If the data directory exists but Meridian cannot list it, the data directory prerequisite is
  shown as **Rejected by host** rather than treating the installation as fresh.
- **Recheck readiness** also records which capabilities were verified ready. If one of them later
  stops being ready, it is flagged as no longer ready with the date it was last verified, so you
  can tell a regression from something that was never set up.

## Upgrade and recovery readiness

In **Settings → Setup Assistant**, choose **Assess upgrade readiness**. This opens read-only
database connections on the host. It compares migration ledgers with the scripts **installed
now**. Repeat the assessment on a rehearsal host with the candidate build before deployment.
The result does not certify that a future release will work.

1. Review blockers first. **Show all checks** also lists passed and inapplicable checks.
   The assessment time and version identify the snapshot. An unreadable response clears it.
2. Confirm the running and saved data directories. If they differ, identify retained data in
   both locations and reconcile the change before restart. Saving a path moves no files.
   Missing or inaccessible locations and less than 2 GiB free block this assessment.
   Unknown capacity or an unconfirmed running location needs attention.
3. Review each configured store, including stores outside your current goal. The host can
   inspect Security Master, Ledger, Fund accounts, Fund structure, Reporting, Direct lending,
   Asset operations, Banking, Money market and Scoped access. A new domain without an
   inspector stays visible for manual review. An empty inventory differs from an unreadable one.
4. Resolve **Not established** technical checks before relying on the summary. Check the host
   environment, database role and Diagnostics. Keep credentials out of support reports.
   Authentication, read permission and a compatible ledger are separate requirements.
   **Assess again** opens fresh connections through the host's configured stores.
5. For pending scripts, establish a recovery point before an authorized host restart.
   Startup owns migrations. If scripts are unknown to this build or their recorded content
   conflicts with startup policy, stop and identify the compatible release. Preserve the ledger.
6. Match each listed database, the effective directory and configuration to the same
   recovery point. Follow [Failover and recovery](failover-and-recovery.md) to check receipts,
   key custody and an isolated restore drill. A path change or application rollback does
   not roll back financial data.

**Do not upgrade yet** indicates a blocker, including a failing host PostgreSQL check.
**Attention before upgrading** includes pending checks, technical unknowns and configuration
differences. **No blockers · recovery unconfirmed** is reserved for applicable technical checks
that passed. The assistant never authenticates recovery receipts or runs backups, restores,
migrations or upgrades. It cannot attest to financial completeness or backfill results.
A storage save invalidates the assessment. Reopen Settings and reassess after restart.

See the [coverage and design review](setup-upgrade-review.md) for the implementation boundaries.

## From the command line

`Meridian --setup-readiness` prints the same plan for the installation whose configuration it
reads (`--config <path>`, then `MDC_CONFIG_PATH`, then the default path), without starting the
host. Use it on a headless server, in an installer or deployment script, or before the first
start.

```bash
Meridian --setup-readiness --setup-profile strategy-research
Meridian --setup-readiness --setup-profile minimal-offline --setup-capabilities investment-accounting
Meridian --setup-readiness --setup-profile accounting-reconciliation --json
```

| Option | Effect |
| --- | --- |
| `--setup-profile <id>` | Evaluate one goal (ids in the table above, for example `market-data`, `fund-operations`). Without it, only the local workstation is selected and every goal is listed. |
| `--setup-capabilities <id,id>` | Add capabilities to the goal, for example `security-master,portfolio-records`. |
| `--setup-page <path>` | Add the capabilities one page needs, for example `/accounting/close`. A page with no declared requirement is refused with exit `2`, because exit `0` would read as ready. |
| `--json` | Print one JSON document: `outcome`, `blockedCapabilityIds`, `notVerifiedCapabilityIds`, `governedCapabilityIds`, and the full `plan` (the same shape as `GET /api/workstation/setup-assistant`). |

What it can and cannot tell you:

- It reads the configuration file, the data directory (existence and free space, by the same rule
  the host's `data-root` check uses), which database connections are configured, the market-data
  source and what the order gate would answer for the `Execution:Brokerage` section. The plan says `evaluatedBy: offline-cli`.
- It looks for stored price history under the configured data directory, but cannot ask Security
  Master about the instruments, so research is never reported ready offline.
- It does not start the host, connect to a database or a provider, or check the workstation bundle.
  Those prerequisites are **Unverified** — never ready — until the running host checks them. A
  database schema in particular is confirmed only when the host migrates it at startup.
- It evaluates the goal you pass, not an operator's saved plan, so personal deferrals do not apply.
- It is read-only: it runs before the host's startup preparation, so it writes no configuration,
  setup progress, or logs under the data directory.

| Exit code | Outcome | Meaning |
| --- | --- | --- |
| `0` | `ready` or `not-verified` | Nothing selected is blocked by configuration. `not-verified` lists what only the running host can confirm. |
| `3` | `setup-blocked` | A selected capability is not configured, incomplete, rejected, or missing a dependency or data (for example, the data directory does not exist, or no price history is stored for backtesting). |
| `2` | — | Unknown goal or capability id; the valid ids are printed. |

Live trading never affects the exit code: it is always **Governed separately**, and setup cannot
establish it.

## From an assistant (MCP)

The Meridian MCP server's `get_setup_readiness` tool reads `GET /api/workstation/setup-assistant`
with the configured operator session, so an assistant sees exactly the host-evaluated plan that
operator sees in Settings. It changes nothing. A refused or unavailable read is reported as such,
never as readiness.

`get_page_readiness` answers the same question for one page, such as `/reporting/run`, by reading
`GET /api/workstation/setup-assistant/page-readiness?page=`. An empty `capabilities` list means the
page was not assessed.

The Setup Assistant answers whether a capability is configured and reachable. Whether a
workstation feature is *switched on* is a separate question, answered by the feature switches in
Settings (`GET /api/workstation/settings/feature-capabilities`, MCP `get_feature_capabilities`,
CLI `--feature-capabilities`). Each switch reports:

- `enforcedBy`: the surfaces that honour it, and an `enforcementGap` when switching it off would
  not change every surface;
- `desktopPageTags`: the desktop pages it hides when off. The desktop workstation leaves them out of
  navigation, the command palette and recent pages. Opening a disabled page by link keeps the
  current page and displays a notification. Back skips disabled pages and stays on the current
  page if no earlier page is available. Forward stops at a disabled destination. A docked pane
  explains why the page is unavailable.
- `setupCapabilityId` / `setupCapabilityLabel`: the capability above that decides whether the
  feature can actually work. A switch that is on does not configure anything.

| Switch | Desktop workstation | Browser workstation |
|---|---|---|
| Trading hours | Hides Trading hours | Not read |
| Security master | Hides Security master and Symbol mapping | Hides the Security Master review queues on Accounting |
| Retention assurance | Hides Archive health, Storage optimization and Retention assurance | Not read |
| Workflow library | Hides Workflow library | Hides workflows in the command palette |
| Inline provider management | Not read | Hides inline provider setup and routing controls |
| Reporting review workbench, Reporting delivery readiness | Not read | Not read |

The two reporting switches have no separate page on either surface yet; their review and delivery
work is part of the Reporting workspace, so turning them off records the preference but hides
nothing. Workspace and Settings switches are permanent. Regression tests compare these
declarations with the browser and desktop source so they cannot silently drift.

## What the Setup Assistant never does

- It does not create, migrate, or reset databases. Migrations run only through the host's
  startup path.
- It does not write host configuration, environment variables, or credentials, with two
  exceptions. **Save data directory** writes `DataRoot` after a preview, an acknowledgement, and a
  host re-check; it never moves data and takes effect only after a restart. **Turn on generated
  prices** writes `Backfill:Providers:Synthetic:Enabled` after an acknowledgement.
- It does not change order routing or switch on paper or live orders.
- It does not connect to providers or brokers. Provider tests run from Provider Connections,
  and a successful login does not establish entitlement to every feed.
- It does not grant or verify trading authority.

## API

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/workstation/setup-assistant` | Evaluate readiness for the signed-in operator (read-only). |
| POST | `/api/workstation/setup-assistant/recheck` | Evaluate and record verified capabilities for drift detection. |
| PUT | `/api/workstation/setup-assistant/progress` | Update goal, added capabilities, or deferrals. Unknown ids are rejected with 400. |
| GET | `/api/workstation/setup-assistant/upgrade-readiness` | Read-only upgrade and recovery assessment. Opens read-only database connections; never migrates. |
| POST | `/api/workstation/setup-assistant/data-root/preview` | Read-only preview of a new `DataRoot` (needs `ModifyConfig`). Creates nothing and writes nothing. |
| PUT | `/api/workstation/setup-assistant/data-root` | Save a new `DataRoot` after the host re-checks the preview (needs `ModifyConfig`). Returns 422 with the refreshed preview when refused. |
| GET | `/api/workstation/setup-assistant/generated-prices` | The saved generated-price switch and what the running host offers (read-only). |
| PUT | `/api/workstation/setup-assistant/generated-prices` | Turn generated prices on or off (needs `ManageProviders` and `ModifyConfig`). Returns 422 with the current state when refused. |

In **Add a capability later**, expand **Inspect prerequisites** to review the host’s
required and optional checks before adding anything to your personal plan. Follow the
configuration link when the host supplies one. If a recheck fails, the panel withdraws
the previous readiness results. **Retry readiness** reads the plan from the host again
without resubmitting a progress change.
