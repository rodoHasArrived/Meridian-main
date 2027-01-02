# Provider Backfill Operations

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-10-05

This is the canonical operator lane for historical data backfill operations and recovery in Meridian.

## Scope

- backfill job submission and monitoring,
- provider priority and fallback behavior,
- gap remediation and quality checks,
- dry-run and evidence capture posture.

## Prerequisites

- Complete [local setup](../start/README.md#first-local-setup) and select the intended
  [persistence profile](../reference/environment-variables.md#database-persistence).
- Run the Windows workstation examples in PowerShell 7 from the repository root. The one-line `dotnet` commands also
  work in Bash. An installed release uses its supervisor-managed host and workstation controls;
  these source-checkout commands do not replace the installed host.
- Configure the requested historical provider, credentials, permitted symbols/date range, and
  data root. Provider calls can consume quota; review the preview/cost estimate first.
- For API checks, provision an operator account with `ViewHistoricalData` or the applicable
  provider/storage permission. Submitting a backfill requires `TriggerBackfill`.
- Choose one writer for the data root. Run a standalone CLI backfill after stopping a source host
  that uses that root, or submit the job through the running workstation. Do not launch both.

## Backfill operator workflow

Use this sequence for controlled backfill execution:

1. Configure provider credentials and priorities for all intended providers.
2. Run preview or cost estimate before execution and capture the preview evidence.
3. Run scoped backfill jobs (single symbol or small batches first).
4. Monitor status/progress APIs until completion or bounded retries.
5. Run quality check and gap report before archival or downstream promotion.

### Workstation quota and receipts

In **Data → Backfills → Trigger backfill**, enter the provider, symbols, and date range, then
select **Preview**. Blank daily dates use a one-year lookback ending today when no end date is
entered. The preview shows the effective range that a queued or scheduled job will use.

The quota panel reports the historical adapter's known limit and window, the expected requests
and duration, and the observed remaining budget when available. It also displays daily limits
and distinguishes provider credits from HTTP requests. Local observations
can miss usage from other clients sharing the same account. Pagination, retries, and provider
latency can change usage and timing. The duration excludes time spent waiting in the job queue
or waiting for a scheduled start. Providers without usable quota diagnostics show **Limit unavailable**.
When resuming from retained coverage, the estimate counts requests for each uncovered date range.
Coverage can change before a queued job starts.

For an over-budget plan, narrow the dates or symbols and preview again, schedule the job, choose
an administrator-approved equivalent and preview it, or **Queue with throttling**. Enter the
earliest eligible start in UTC. Queued and scheduled jobs both follow the provider budget.
The workstation keeps an execution receipt with the submission estimate, observed providers,
throttling events, and request and duration variance where measured. Expand the job under
**Workstation backfill receipts**. Live waits appear as **Throttled**.
In the Data operations workspace (also reachable through the existing backfills link),
expand **Retained batch receipts** and choose **Inspect sessions** for the instrument and
provider in question. The inspector keeps the batch interval, serving provider, calendar,
revision and content hash beside its dates. **Missing** lists expected dates absent from this
batch. **Additional** lists observations outside the retained schedule. **Observed** lists all
received dates. Equal counts can still contain different dates. When the expected schedule is
unavailable, use the observed dates alone. A missing date in one batch can be present in another
batch or provider. Check archive coverage before deciding whether to submit a new backfill.

Opening historical evidence reads the exact revision referenced by that execution. If storage
cannot verify it, the summary remains available. Files above the interactive verification
limit require inspection on the host. Reading a receipt consumes no provider quota.

The workstation queue is retained on the single host that owns the data root. Pending jobs survive
a restart. Jobs interrupted during execution are marked failed. Open the job under **Workstation
backfill receipts** and choose **Show missing dates** to compare it with stored coverage. If dates are
missing, **Submit only these dates** queues them once, with the normal quota checks. It does not
download stored dates again. If coverage cannot be read, nothing is offered. Provider request counts cover observed adapter attempts.
Receipts show unavailable counts when an adapter cannot expose its individual requests.

The preview also shows free space on the data volume and warns below 2 GB, the same level the host's
readiness check uses. It never blocks a job. Meridian keeps one free-space reading a day when someone
previews; after three days of shrinking space it adds an estimate of when the volume fills. It does
not estimate the size of the download.

### Provider administrator budgets

Open **Data → Providers → Operational backfill budget** and select a historical provider.
Saving requires both **Manage Providers** and **Modify Config**. This policy limits shared
host backfill work. It leaves your vendor account entitlement unchanged.

1. Set the reserved percentage, optional concurrency cap and daily enforcement. **Reset to
   defaults** stages 0% headroom, no additional cap and enforcement off.
2. Check the example symbols and dates. **Preview allowance** compares the active and draft
   allowances against the same queue commitments without submitting a job.
3. Select **Save budget**. Check **Active for new jobs** before submitting another backfill.
   If the host cannot apply the saved change, the previous policy stays active. Review the
   configuration change status and reload budgets after resolving the issue.
4. Preview or queue a new job in **Data → Backfill** to verify the provider allowance.
   Running jobs retain their original policy. Queued estimates record the policy at admission.

The host stores these values under `Backfill.OperationalBudgets` in `appsettings.json`, keyed
by runtime historical provider ID. Editing the budget preserves any existing equivalent-provider approvals.

```json
{
  "Backfill": {
    "OperationalBudgets": {
      "provider-id": {
        "ReserveHeadroomPercent": 20,
        "MaxConcurrentRequests": 2,
        "ApprovedEquivalentProviders": ["alternative-provider-id"],
        "EnforceDailyAllowance": false
      }
    }
  }
}
```

`ReserveHeadroomPercent` accepts 0–99. The host rounds the backfill allowance down to whole
units with a minimum of one historical request per window. Headroom applies to both the short
window and the daily limit when reported by the adapter.
`MaxConcurrentRequests` is an optional positive cap on the provider's parallel backfill work.
Approve equivalent providers only after checking instrument coverage, entitlements, intervals,
and price adjustment conventions. The host checks approval and runtime compatibility again when
the job is dispatched. In-progress runs keep the policy loaded when they started.

#### Daily allowance committed to queued jobs

The preview and every workstation submission count the daily allowance already committed to
outstanding jobs (pending or running) for the same provider and workspace in the same UTC day.
The committed amount is the request or credit estimate each job kept at submission. It is a
planning figure, not usage confirmed by the provider. The quota panel shows **Committed to queued
jobs**, **Outstanding jobs** and **Daily remaining after queued jobs**. The remaining allowance is:

```text
daily backfill allowance − today's host-observed usage (only when the plan runs today)
                         − estimates of outstanding jobs in the same UTC day
```

- Running jobs count at their full estimate because their progress is not metered here. This can
  understate the remaining allowance. It cannot overstate it.
- A job with no comparable estimate (none kept, or kept in another unit) makes the commitment a
  lower bound. The panel shows "At least".
- Completed, failed and cancelled jobs release their commitment.
- Jobs from other workspaces, scheduled runs, other installations and other clients of the same
  provider account are not counted. The provider can still refuse requests that a local plan
  admits.

By default the figure is advisory: a plan over the allowance is queued and the shared rate
limiter paces it. Set `EnforceDailyAllowance` to `true` for a provider to refuse such submissions
with HTTP 409. Admission is serialized, so if two concurrent submissions together exceed the
allowance, only one is admitted. When enforcement is on, a submission is also refused if any
outstanding job for that provider has no comparable estimate. Enforcement applies only when the
adapter reports a daily limit. Synthetic example: the daily allowance is 1,000 requests and a
queued job has committed 700. A 500-request plan is refused because only 300 remain. A
300-request plan is admitted.

### Modeled acquisition cost

In Data → Backfills, preview a request. With **Manage providers** permission, open
**Manage pricing terms** and choose **Add period** or **Edit period**. Terms apply
to the provider across the host. Effective dates are inclusive in UTC. End the earlier
period before the next starts. Enter the usage reading and its UTC timestamp.
Choose **Preview estimate** to compare both schedules using the same request count.
Today uses the current instant and other dates use the end of the selected UTC day.

Choose **Save revision** and preview the backfill again. After a conflicting edit,
**Reload periods** keeps the draft for comparison. Review the updated terms and
preview again. All amounts are estimates and no invoice is generated.

Operators can declare each provider account's commercial terms in `Backfill.PricingPlans`, keyed by
runtime historical provider ID. The backfill preview, the estimate retained at submission, and the
completion receipt then show a modeled cost for the planned and observed requests. Meridian never
buys, changes, or enforces a subscription from these values, and planning dispatches no requests.

```json
{
  "Backfill": {
    "PricingPlans": {
      "provider-id": [
        {
          "PlanName": "Example monthly tier",
          "Currency": "USD",
          "BillingPeriod": "monthly",
          "UsageUnit": "requests",
          "FixedFeePerPeriod": 100.00,
          "IncludedUnitsPerPeriod": 10000,
          "OverageUnitPrice": 0.01,
          "OverageAllowed": true,
          "UnitsUsedThisPeriod": 8000,
          "UsageAsOf": "2026-12-06T17:00:00Z",
          "Verification": "user-configured",
          "SourceUrl": "contract or pricing page reference",
          "EffectiveFrom": "2026-07-01"
        }
      ]
    }
  }
}
```

The values above are a synthetic example, not any vendor's price list.

- Methodology: proposed units = requests × `UnitsPerHistoricalRequest` (credits per call; a
  `requests` plan is always 1). Only units beyond the remaining included allowance are priced. The
  fixed fee appears in the period total and is never part of the incremental charge. With the
  example, 5,000 requests leave 3,000 beyond the 2,000 remaining: $30 incremental, $130 period total.
- Unknown is not zero. A null allowance, usage, overage price, or fee widens the result into a
  range, counts unpriced units, and marks the estimate incomplete.
- `OverageAllowed: false` declares a hard plan cap: excess units are flagged as expected to be
  refused, not billed.
- `UnitsUsedThisPeriod` is ignored without `UsageAsOf`, or when it was read in an earlier billing
  period (UTC calendar month, UTC day, or UTC year). For a `daily` plan in the adapter's unit, the
  host's own daily count is used when no current entry exists and the adapter resets at UTC midnight;
  other clients sharing the account are not included.
- Every dispatched request is assumed billable, including retries and failures. Receipts reprice the
  observed request count with the terms retained at submission, and only when every observed request
  came from the priced provider. Later plan edits never recalculate a retained estimate.
- Add a new array entry with `EffectiveFrom`/`EffectiveTo` when terms change. Overlapping entries
  disable the modeled cost until corrected.
- `Verification` records how the terms are known: `verified`, `user-configured`,
  `vendor-documented` (public terms not confirmed for this account), `estimated`, or `unverified`.
  It is shown beside every modeled amount. Modeled cost is an estimate, not an invoice or a
  statement of contractual rights.

## Key endpoints

- `GET /api/backfill/providers`
- `GET /api/backfill/providers/effective-order`
- `GET /api/backfill/schedules`
- `POST /api/backfill/schedules`
- `PUT /api/backfill/schedules/{id}/preferred-providers`
- `GET /api/backfill/schedules/{id}/history`
- `GET /api/backfill/status`
- `GET /api/backfill/progress`
- `POST /api/backfill/run/preview`
- `POST /api/backfill/cost-estimate`
- `POST /api/backfill/run`
- `GET /api/backfill/executions`
- `GET /api/backfill/executions/{executionId}/receipts/{revisionId}`
- `GET /api/backfill/statistics`

Use [preflight authentication](preflight-checklist.md#authenticated-evidence-collection) for API
reads. Workstation submissions use the signed-in operator session and its mutation protections.
`/api/backfill/progress` describes the host's coordinator activity. `/api/backfill/status` reads
the last retained immediate or CLI result from the configured data root and returns `404` when
none exists. `/api/backfill/executions` includes queued and scheduled workstation receipts for
the authenticated tenant.

## Inspect and reproduce a result

Open **Data → Backfill queue** and select a completed result. Expand **Provider provenance** to see
which providers supplied data, whether fallback occurred, the requested scope, and the effective
validation profile. Use **Load older backfill results** to page through retained runs. Research run
details and completed Quant Lab and Covered Call results use the same receipt panel.

**Export JSON sidecar** downloads the versioned receipt. **Export report** downloads its plain-text
form. A scoped connection has an opaque receipt ID. The receipt records the feed and entitlement
labels reported by the runtime and marks unavailable provenance explicitly.

**Clone this run** restores the saved request and checks the provider route before presenting a run
confirmation. Confirm again if provider availability changes during review. A missing or changed
historical route, an unretained checkpoint, or an unversioned research dataset leaves reproduction
unavailable and the original receipt inspectable.

## Provider configuration posture

Use explicit provider priority and fallback policy matching current run intent:

- Configure provider enablement and `Priority` in backfill settings.
- Enable fallback only where temporary provider failures are acceptable.
- Validate credentials for key-backed providers before production backfill.

In **Data → Providers**, open **Edit provider priorities and limits**. The effective order shows
the providers built for new jobs. The save receipt tells you which routing changes apply to the
next job and which pacing or tier changes require a restart. Running jobs retain their routing
snapshot through retries. A failed runtime apply leaves the previous routing order available.

In **Data → Backfills → Manage schedules**, set **Preferred providers** in the order they should
be tried. An empty list uses the global order. Choices are restricted to available providers that
can serve daily bars. When fallback is enabled, the job may use other eligible providers after
trying its preferences. When fallback is disabled, an unavailable first choice produces a failed
job with a reason. The schedule history shows the retained bars and provider attempts for each
execution. Automatic execution requires `Backfill.Jobs.Scheduling.Enabled` in the host configuration.

Keep provider lookup details in Reference lane files:
- [provider-capability-matrix.md](../reference/provider-capability-matrix.md)
- [provider-validation-matrix.md](../reference/provider-validation-matrix.md)

## Data quality rules

Open **Data → Providers**, select a provider, and open **Data quality rules**. The panel shows
effective and default values, the saved profile source, and the recorded before/after audit.
Workstation backfills and gap repair read daily staleness tolerance at job start, including jobs
waiting in the workstation queue. Daily provider fallback uses the saved threshold for each candidate.
Deployment-scheduled backfills and live ingestion use their startup profiles.

Operators with `ManageProviders` and `ModifyConfig` can edit the profile or remove its override
with **Reset to deployment default**. A relaxation requires a reason and confirmation of the
affected future jobs. The panel shows saved streaming values alongside effective ones while a
host restart is pending. Saving and auditing a change use the same configuration write.

### Interpreting daily quantities

Use `TradedQuantity` for measured volume, including fractions and measured zeros.
A missing measurement is `Unavailable`. FRED economic observations have
`NotApplicable` volume. Both return a null trade quantity. A price-only
comparison can proceed with volume checks turned off. When volume is required,
a missing measurement blocks reconciliation. A discrepancy with a null ratio
can also indicate a difference too large or too small for decimal display.
Check the reported quantities and discrepancy kind.

### Yahoo Finance four-hour bars

Yahoo supplies hourly observations. Meridian groups them from each reported
regular session opening, including separate periods on split-session days.
Hourly requests reserve two days of the 730-day limit for UTC boundary
coverage and filter by exchange date. A missing expected hour, invalid OHLC
or conflicting duplicate rejects the read. Inspect the timestamp in the error
and retry the affected session.

Check `IsPartial` before using a bar as a full four-hour observation. A
shortened closing bucket can have a known quantity for the shorter interval.
A still-open bucket or one without a verified session anchor has no certified
total. Use `TradedQuantity` for decimal volume. A null result means the
quantity is unknown, even when the legacy volume field contains zero. Yahoo
chart quotes supply neither VWAP nor trade count. Respect `VwapUnavailable`
and `TradeCountUnavailable` when reading the stored payload.

## Multi-symbol ordering and resume semantics

Current `HistoricalBackfillService` behavior is deterministic only within the configured execution
mode:

- `MaxConcurrentSymbols` caps concurrent symbol processing. If unset, the service uses the
  configured backfill job concurrency.
- When `SymbolPriorities` is supplied, lower numeric priority values process first. Priority keys are
  matched case-insensitively.
- When no symbol priorities are supplied and concurrency is `1`, input symbol order is preserved.
- Cost preview and execution trim symbols, drop blanks, and de-duplicate symbols case-insensitively
  while preserving the first-seen order and spelling, so repeated symbols do not create duplicate
  provider calls or validation rows.
- When concurrency is greater than `1`, completion order is not a stable ordering contract. Use
  per-symbol validation signals and checkpoints rather than task completion order as evidence.
- `ResumeFromCheckpoint=true` skips only dates recorded as durably written by the same provider and
  feed (`_status/backfill-symbol-coverage.json`, written after the pipeline flush succeeds). It
  fetches every uncovered part of the requested range: dates before the recorded coverage, gaps
  inside it, and dates after it. A symbol is skipped only when the whole requested range is
  covered; a warning signal is emitted when that coverage has no bar-count evidence.
- Coverage is recorded per symbol, granularity, provider and feed (for Alpaca, the feed and price
  adjustment). Changing the provider or feed fetches the range again. Coverage ends at the newest
  bar written, so later sessions are still requested.
- Intraday resume requires coverage of every expected interval in a closed regular session.
  The batch receipt retains observed dates and interval coverage separately. A missing interval
  keeps its session eligible for repair. Without known session hours or a feed that declares its
  interval alignment, Meridian retains the bars with unknown interval coverage. Older date-based
  intraday receipts remain readable and their checkpoints cannot satisfy interval-based resume.
  The same serving provider must supply all intervals in one retained acquisition. A set of partial
  acquisitions keeps the date eligible for another run.
- Date-only checkpoints (`_status/backfill-symbol-checkpoints.json`) are still written for status
  surfaces, but they are never used to skip or advance. After upgrading, the first resume of a
  range that only has such a checkpoint fetches the range again once.
- Fresh runs without the resume flag clear matching-granularity checkpoints and coverage before
  writing new evidence; they do not clear another granularity's.
- Automatic gap-analyzer remediation batches same-provider, same-window scan gaps into one
  deterministic request with symbols normalized to uppercase and sorted lexically before execution
  history is retained. Data-quality and quality-alert triggers remain single-symbol remediation
  signals.

### Open daily observations

A daily response can include a session still in progress. Check `PartialSessions` on its batch
receipt and the `open-daily-window` acquisition gap. A queued job can also report `OpenSessions`
on the symbol. Meridian keeps the observation and its receipt. It excludes that day from completed
coverage and excludes the partial bar from effective price history. A clock advancing or a job
finishing cannot close it. Acquire the session again after the applicable boundary.

| Source | Earliest request eligible for a closed daily window |
| --- | --- |
| IBKR SMART/USD stock history | The following midnight in New York |
| Yahoo Finance | The next exchange date using the reported zone or offset, or midnight at UTC−12 when neither is available |
| Alpha Vantage | The next date in the reported time zone, or midnight at UTC−12 if the zone is unknown |
| Alpaca SIP with no explicit end | 12:15 a.m. the following day in New York |
| Other Alpaca equity requests, including SIP with an explicit end | The following midnight in New York, including daylight saving changes |
| Polygon / Massive through December 6, 2026 | The following midnight in New York |
| Polygon / Massive from December 7, 2026 | 8 p.m. Eastern on the trading date, at the end of its 23-hour window |

An open-ended SIP history request lets Alpaca apply its own cutoff. The response can end
15 minutes before the request. Meridian allows for that delay even if the account might qualify
for more recent data. A successful bounded request keeps its explicit end. Accounting closes
always use bounded windows.

Allow another 15 minutes for a Polygon response marked `DELAYED`. The first request time governs
the acquisition, even when a later page arrives after the boundary. These checks establish that
the observed window has elapsed. The provider may still publish corrections.

**Plan for an extra download on upgrade.** Resume uses `closed-daily-v2:` for Alpaca SIP
and `closed-daily-v1:` for other affected providers. A composite or policy route binds its
key to each provider's version. An unambiguous policy pinned to a different provider
retains its earlier key. Changing a provider's permissions today cannot establish which feed was used
on a past run. Earlier SIP checkpoints cannot prove which cutoff applied.
The first resume on a route containing SIP, IBKR, Yahoo Finance or Alpha Vantage may fetch dates again, including bounded requests,
and use additional quota. Earlier receipts and sealed working sets remain available.

Policy labels used to join names with commas and fields with semicolons. A single
name containing a comma could look like two providers. Where a label has more than
one possible meaning, Meridian now records each field and pin separately. Expect a
fresh download for these policies, including multiple pins or a market with pins.
An older stock checkpoint can indicate that adjusted prices need a refresh. It
cannot establish that the requested source supplied those prices.

If a gap overlaps an older checkpoint and the route can return adjusted prices, Meridian
refreshes the entire requested window together. This includes policy routes where both raw
and adjusted feeds are eligible. A pending adjustment on an excluded source does not force a
retry. For a raw-only route, resume fetches just the gaps. The quota estimate and
interruption recovery use the same windows.

If another eligible provider supplies adjusted daily prices without a session boundary,
Meridian checks that replay selects those values before advancing the route's coverage.
This does not certify a closed Alpaca or Polygon session.

When an adjusted update overlaps prior prices and ends on an open session, repeat the entire
affected range on one feed after the day closes. A request for just the missing day can leave
the earlier scale unresolved. A worker that has finished only one part of a multiday refresh
also lacks evidence to switch the series.

For a changed adjusted series, include every weekday through the provider's receipt date.
For example, a Tuesday-only request received Wednesday cannot replace a prior price.
A Monday-through-Friday request received Saturday can qualify if it covers the affected
history and all required sessions. Include weekday holidays in the request. The exchange
calendar can explain a missing bar on a requested date. It cannot prove what an omitted
date would have returned. A volume change alone also requires a verified refresh.

## Downloading stored sessions again

A download never replaces a stored bar. When a source reports a session again:

- **The same values** as its last report: a scheduled backfill skips the bar, and any other identical copy
  counts once when it is read.
- **Other values:** the bar is kept as a new version with the time it was received.

Daily backtests, Designer replays, Strategy Builder discovery, QuantScript prices and CSV import previews use
one version of each session per source:

| Price basis | Version used | Why |
| --- | --- | --- |
| Raw (as traded) | The latest | A vendor's correction takes effect |
| Adjusted, or basis undeclared | The original until a whole download replaces it | Restating only part of a history after a split can mix two price scales and create an artificial jump |

A backtest names symbols with versions set aside in its data coverage warnings. To use restated
adjusted prices, refresh the full daily range from one provider and feed. Include every weekday
through the provider's date at receipt, even when the market closes for a holiday. Disable
`SkipExistingData` and `FillGapsOnly` for a queued refresh. A partial, stale or mixed refresh
can retain useful bars without establishing that an omitted session should be removed.

Use the recorded `DataReceivedThroughUtc` cutoff when repeating a backtest. A raw correction
received later can change a run without that cutoff. Older bars without a receipt cannot establish
when the data was available. For a reproducible adjusted series, seal a working set that includes
the download evidence. Keep earlier seals intact. Storage and Parquet can still contain every version.

### Replaying a revised historical bar

Use ordinary `JsonlReplayer` reads to inspect every retained observation. A backfill checkpoint
records acquisition coverage. Even a closed window can change later. For example, a fresh pull
can reduce the share count and VWAP without changing any of the four prices. A missing minute
can also appear on a later pull. Run an explicit refresh to check for revisions.

For one effective observation per source, feed, price basis and window, open the data root with
`EffectiveObservations = true`. Set `KnownBy` to the UTC receipt cutoff for a historical question.
The reader orders named intraday windows at their end. A repeated revision keeps its original
receipt. An undated adjusted bar can disqualify a partial repricing but cannot supply a price at
a cutoff. Conflicting securities, incompatible copies of one revision or different winning values
at the same receipt time require inspection of the raw evidence. Without an explicit cutoff,
an unsealed replay evaluates dated adjusted bars and their download receipts as of the same
instant at the start of replay.

For a sealed range, await `JsonlReplayer.ForEffectiveWorkingSetAsync` with the root, working-set
ID, symbols, inclusive dates and optional cutoff. This verifies the requested scope, pins the
partitions and uses the download evidence stored at sealing. The seal time also limits dated
observations, including the separate receipts of option chain members. A standalone file or
a list of partition hashes cannot establish which adjusted series was complete. Inspect those
files in raw mode or use the verified working set.

### Comparing stored stock minutes with a fresh historical read

For a read-only provider check, application code can call
`HistoricalBackfillService.ReconcileAlpacaMinutesAsync` or `ReconcilePolygonMinutesAsync`.
Use a closed interval of aligned minutes within one provider trading date. The end is exclusive.
Each call consumes historical quota. It retains a local receipt in
`_status/streaming-reconciliation` and leaves checkpoints, stored prices and sealed datasets
unchanged. To check a receipt, pass its digest to `StreamingMinuteReconciliation.ReadAsync`.
Use a ticker shared by the provider and the stored symbol. The comparison rejects native
ticker mismatches and conflicting security IDs. Resolving an alias requires separate dated
ownership evidence.

- For an IEX stream, configure Alpaca history on IEX. For consolidated SIP use SIP history.
  Set `delayedSip: true` only for a delayed SIP capture. That comparison requires SIP history and
  a range ending at least 15 minutes ago. It cannot prove live SIP entitlement.
- For Polygon / Massive, select the delayed or live stock stream explicitly. A delayed historical
  response cannot establish final agreement with a live publication.
- Both comparisons use raw prices. Inspect the feed, price basis, trading date, revision IDs and
  page evidence before treating a discrepancy as a gap. Request history again if any publication
  arrived after the historical request started. A read made too early cannot verify that update.
- The receipt records request times, response digests and a separate digest of admitted rows.
  Alpaca queries the exact interval. Polygon requests the full trading date. A missing row digest
  prevents a new verified comparison. A changed bar fails validation before a receipt is written.
  Previously retained receipts remain readable under their original digests.
- `Revised` means history matches a newer streaming version. `HistoricalMatchesEarlierRevision`
  needs review. The retained publications remain available in either case.
- When both Alpaca sources omit a minute, the result is `CoverageUnknown`. An empty response
  alone cannot establish whether any eligible trades occurred. No automatic repair is issued.

## Execution commands

Choose one execution command for the approved scope. These examples use the configured provider;
add `--backfill-provider <provider-id>` to select a specific registered provider explicitly.
They are real backfill requests, not previews.

```powershell
# Begin with a bounded single-symbol window
dotnet run --project src/Meridian/Meridian.csproj -- --backfill --backfill-symbols AAPL --backfill-from 2025-06-02 --backfill-to 2025-06-06

# Catch up an explicitly chosen later interval
dotnet run --project src/Meridian/Meridian.csproj -- --backfill --backfill-symbols AAPL --backfill-from 2025-06-09 --backfill-to 2025-06-13

# Scoped date range
dotnet run --project src/Meridian/Meridian.csproj -- --backfill --backfill-symbols AAPL,MSFT --backfill-from 2025-06-01 --backfill-to 2025-12-31

# Configuration/resource validation without provider connectivity checks or collection
dotnet run --project src/Meridian/Meridian.csproj -- --dry-run --offline
```

`--dry-run --offline` validates local configuration/resources; it does not produce a backfill
fetch plan or prove provider access. Use the workstation preview/cost-estimate operation for the
exact symbols and dates, and `--help backfill` for supported CLI options.

## Inspect an acquisition

In **Data**, open **Review declarative connectors and source resolution**. Enter the
symbol, dates, price basis, currency and intended use. Choose **Acquisition evidence**
and resolve sources. Resolution checks eligibility without contacting a provider.
**Backfill from** contacts only the selected source and saves admitted daily bars.

Expand **Provider provenance** in the result or retained receipt. Each attempt shows
its scope, permitted use, admission decision, response counts, issues and receipt
retention. Private source names appear as stable aliases. A partial response can have
full calendar coverage, for example when a duplicate row was refused. A complete
response can lack an expected trading session. Missing dates alone do not explain why.

- **Partial** means refused rows or an unresolved instrument window. Inspect the issue
  dates, correct the mapping or narrow the dates and resolve again.
- **Empty** means no rows were returned. **Unattested** means the adapter gives no
  completeness guarantee. Select **Require complete and retained** for sealed evidence.
- **Failed** means the request or response failed. Check provider access and retry.
  If retention failed, restore receipt storage before retrying a retained-evidence request.
- An eligible alternative requires a fresh acquisition. The workflow never patches
  one source's observations with another's.

## Expected result

- The chosen CLI backfill exits with code `0` and writes its last-run result to
  `{DataRoot}/_status/backfill.json`. A nonzero exit is a failed run.
- The result's provider, symbols, dates, and timestamps match the approved request. Inspect
  `Success`, `BarsWritten`, `SkippedSymbols`, `SymbolValidationSignals`, and `Error`; successful
  process completion alone does not establish complete or correct historical coverage.
- The **Served by** table counts rows in unique retained batch revisions by symbol and provider.
  It can include bars already present in storage. Inspect **Provider attempts** for rate limits,
  stale data, empty responses, or other reasons the run tried an alternate provider.
- A provider attempt with reason `completed-partial`, or a validation signal that starts
  `Provider acquisition was explicitly partial`, means the serving source refused some rows or could
  not request some sessions. The admitted bars were written and only observed sessions without
  refused rows count as covered, so a resumed run reacquires the rest; the symbol is not a `Pass`. A source policy with `use` backtest, valuation or
  redistribution (or `completeness: complete`) refuses such acquisitions and tries the next eligible
  source instead. See [purpose-specific completeness](../development/declarative-connectors.md#purpose-specific-completeness).
- Retain the result before a later run replaces the last-run file, then complete the quality
  checks below and the [mandatory evidence](#mandatory-evidence) packet.

## Quality and gap checks

After a standalone CLI run has exited, start the workstation host against the same config/data root
in **terminal 1** using [preflight](preflight-checklist.md#mandatory-command-set). In **terminal 2**,
complete [authenticated evidence collection](preflight-checklist.md#authenticated-evidence-collection)
to define `$meridianBaseUrl` and `$operatorSession`, then inspect the completed run and a date in
the requested window:

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/backfill/status" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/quality/gaps/AAPL?date=2025-06-02" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/quality/reports/daily?date=2025-06-02" -WebSession $operatorSession
```

These are supported HTTP routes; there are no `--gap-report` or `--quality-report` CLI commands.
The quality endpoints report the host's available monitoring evidence. Empty results do not prove
that every historical bar was observed or that the requested interval is complete. Compare their
coverage with the run's per-symbol validation signals and retained output.

Before accepting outputs, also complete:

- bounded cross-source daily backfill reconciliation when an alternate provider is part of the
  acceptance evidence; batch reconciliation normalizes symbols to uppercase, de-duplicates them,
  preserves first-seen request order, filters comparison bars to the requested symbol, and reports
  clean/drift/symbol-mismatch/missing-evidence/error posture per symbol
- review execution history/lineage before promoting archive/parquet transitions.

## Failure and recovery

| Symptom | Next action |
| --- | --- |
| Local configuration validation fails | Fix the reported setting and rerun `--dry-run --offline` before provider calls. |
| Startup rejects the persistence profile, or an API returns `401/403` | Use the [preflight failure table](preflight-checklist.md#failure-and-recovery); preserve the intended data root and operator scope. |
| Provider rejects credentials, entitlement, symbols, or dates | Correct the specific input, retain the failed result, and retry a bounded window. Use [Provider Credential Operations](provider-credentials.md) for credential repair. |
| Rate limiting or provider outage | Respect retry delays and the configured fallback policy; keep original provider evidence when using an alternate source. |
| API reports an active-job conflict | Inspect `/api/backfill/progress` and let the admitted job finish or follow its cancellation procedure before resubmitting. |
| Status returns `404`, or returned dates/provider differ from this run | Verify the host and CLI used the same data root and that a completed result was written. Do not accept another run's status as proof. |
| Missing bars or failed per-symbol validation | Retain the result, investigate the affected symbols/window, then use the gap-remediation workflow below. Preserve checkpoints and failed evidence for the repair review. |

## Gap-remediation SLA posture

The current automation provides guardrails plus retained SLA classification metadata and a
queryable SLA status snapshot for gap remediation, but it is not a complete cross-provider SLA
engine. Treat these as the active operator semantics until a provider-governance workflow enforces
timers and escalation end to end:

- Detect: a gap report, data-quality gap, or quality alert must identify symbol, provider when known,
  date range, granularity, severity, and affected downstream workflow.
- Triage: critical gaps that block paper promotion, reconciliation, accounting, or governed reporting
  require same-business-day owner assignment and a retained runbook entry. Auto-remediation history
  now records `sla-tier`, `sla-due-utc`, `sla-requires-owner`, `downstream-workflow`, and
  `sla-reason` warnings for each system-triggered remediation execution so operators can distinguish
  standard repairs from critical workflow blockers. `AutoGapRemediationService.EvaluateRemediationSla`
  projects those retained fields into current `Overdue`, `DueSoon`, `Failed`, `Open`, or `Completed`
  status items with owner-assignment counts.
- Attempt: auto-remediation may run when the gap exceeds the configured minimum duration/size and is
  not under symbol/provider cooldown. Duplicate triggers are suppressed by idempotency; transient
  provider failures may retry with the same remediation key. Same-provider, same-window scan gaps
  share a batched remediation key so operators can audit one execution against the affected symbol
  set.
- Fallback: cross-provider repair must use the configured provider priority/fallback order and must
  preserve the original source/provider evidence for audit comparison.
- Prove: a gap is not closed until the rerun has execution history, per-symbol validation signals,
  bounded cross-source reconciliation evidence when fallback data is used, no wrong-symbol fallback
  rows or zero-evidence provider windows in the accepted evidence set, a retained closure decision
  with ordered review symbols, and a follow-up gap/quality check showing the affected interval is
  acceptable for the downstream workflow.
- Escalate: if provider fallback cannot close the interval or the SLA snapshot marks the remediation
  overdue, attach the failed execution evidence and route the exception to provider readiness,
  reconciliation, or reporting owners according to the blocked workflow.

## Backfill controls for operators

### Provider mode semantics

- Run with the minimal required provider set for validation.
- If a single provider becomes unavailable, use the configured fallback order explicitly.
- Review error and rotation signals before escalating.

### Recovery and throttling controls

- Honor rate-limit pressure by widening intervals rather than forcing retries.
- Use incremental backfill windows when a full range is high risk.
- Escalate unresolved critical breaks only with evidence attached.
- Check **Data → Providers → Provider recovery → Paused connections** when one vendor stops
  returning data. After five consecutive failed calls (HTTP 5xx or 408 responses, or network failures)
  Meridian refuses calls on that connection for 30 seconds:
  - **Paused**: calls are refused until the time shown.
  - **Waiting to retry**: the pause has ended, but nothing has called the connection since.
  - **Testing**: a test call decides whether calls resume.
  - **Resumed**: calls are allowed again.

  The list covers HTTP connections since the host started and clears on restart. An empty list does
  not show that providers are healthy. Rate-limit responses (HTTP 429) do not cause a pause, and
  streaming connections are not listed.

### Cost-estimate and execution partition planning

- `POST /api/backfill/cost-estimate` returns per-provider `PartitionStrategy` and
  `AdaptivePartitions` entries for estimator-planned provider windows.
- Bounded long intraday or multi-year daily runs execute through the same adaptive windows so
  provider calls stay aligned with the previewed plan.
- Review adaptive partitions before long runs. They are planning and execution-shape evidence for
  quota, wall-clock, and batching expectations, not completion proof.
- Retain execution history, checkpoint evidence, and follow-up quality/gap checks as the proof that
  each affected interval was accepted for downstream workflows.

## Mandatory evidence

Backfill operations entering support/handover should include:

- preview output reference,
- run request/command capture,
- status/progress endpoint observations,
- quality/gap output for one representative symbol or batch,
- operator action log (start, stop, retry, completion).

## Related operator runbooks

- [Distributed Tracing](./distributed-tracing.md) for connected queue, worker, provider-fetch, and storage spans
- [Operator Preflight Checklist](./preflight-checklist.md)
- [Reconciliation Operations](./reconciliation-operations.md)
- [Failover and Recovery](./failover-and-recovery.md)

## Source and archive

- Legacy source archived at [archive/docs/providers/backfill-guide.md](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/backfill-guide.md)
