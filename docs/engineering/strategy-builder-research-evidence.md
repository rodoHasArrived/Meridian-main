# Strategy builder: thesis, retained research and the readiness review

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-20

The original review covered `85e7388ee`. The source comparison update builds on `8bd80e52`.
The evidence uses synthetic stored
daily bars imported by tests, no brokerage account and no live provider. This page covers what
the Strategy Builder keeps from research, how the readiness review reads it, and where the
strategy lifecycle stands after this change. The contracts and storage are described in the
[Backtesting README](../../src/Meridian.Backtesting/README.md#strategy-builder).

## What changed for the researcher

Before this change the Strategy Builder kept one thing: the latest saved definition, overwritten
in place. A backtest, sweep, walk-forward study or cost study was an in-memory answer to one
request. Nothing recorded why the strategy existed, what had been run on which revision, or
whether the revision now saved had been researched at all.

| Step | Before | Now |
| --- | --- | --- |
| Write the idea down | Outside the application | A thesis on the saved definition: rationale, expected edge and the result that would disprove it. Earlier versions are kept. |
| Keep a result | Copy figures out of the screen | **Record** runs the study on the saved revision on the server and keeps the result with its window, capital, costs and a snapshot of the definition. |
| Know which revision a result belongs to | Not recorded | Every record carries the revision hash it was run on. Recording is refused when the saved definition has moved on. |
| Edit the definition after research | Earlier results silently looked current | Evidence for a revision that trades differently stops counting, and the review lists what changed. A change of name, description or version label alone keeps it. |
| Check a result still holds | Re-run by hand and compare | **Run again** re-runs a retained backtest on its own snapshot and records whether equity, fills and every stated figure were the same. |
| Decide whether research is done | Judgement from memory | The readiness review lists each expected piece of evidence as satisfied, missing, stale or needing review. |
| Delete or replace the definition | History gone | Retained records stay readable, including the definition as it was evaluated. |

## Using it

In the browser, open **Strategy → Strategy Builder**, save the definition, and use the
**Retained research** panel below the studies. Recording uses the backtest settings and study
inputs already entered on the screen. Unsaved edits disable recording, because evidence belongs
to the saved revision. **Record source comparison** uses the price tolerance entered on the
**Data sources** tab and compares every stored source; it is disabled while that tolerance is
not a usable number.

Over HTTP, with `ManageStrategies` to write and `ViewStrategies` or `ManageStrategies` to read,
in the caller's tenant and company:

| Route | Purpose |
| --- | --- |
| `GET /api/workstation/strategy/builder/definitions/{definitionId}/research[?maxEvidenceAgeDays=N]` | Thesis, thesis history, evidence list and the readiness review. 404 when the scope has neither the definition nor any research under that identifier. |
| `PUT …/research/thesis` | Record a thesis. 400 without a rationale, expected edge and falsification criterion; 404 when the definition is not saved. |
| `POST …/research/evidence` | Run and keep a `Backtest`, `WalkForward`, `CostSensitivity`, `Sweep` or `SourceAgreement`. 409 with `currentRevision` when `expectedRevision` is not the saved revision; 400 when the body carries a definition or the study produces no result. A `SourceAgreement` request may carry `priceToleranceBasisPoints` (default 10) and `sources` (default: every stored source); 400 when a named source is not stored or the tolerance is outside 0 to 10000. |
| `GET …/research/evidence/{evidenceId}` | One record with the definition it was run on. |
| `POST …/research/evidence/{evidenceId}/reproduce` | Re-run a retained backtest and record the comparison. |
| `GET …/research/evidence/{evidenceId}/strategy-run` | Whether a recorded backtest is in strategy history or can be added, with its dataset, window, costs, variants tried, source agreement and re-run state. |
| `POST …/research/evidence/{evidenceId}/strategy-run` | Run it again and, when the result matches, add it to strategy history. 409 with the reason when it cannot be added. |

## Adding a backtest to strategy history

A recorded backtest can be added to strategy history from its row in **Retained evidence**
(**Strategy history**, then **Add to strategy history**). It is then read and compared beside every
other run.

- The backtest is run again first. Adding is refused when the result differs, when it cannot be
  checked, or when the saved definition now trades differently or is gone.
- Every figure the record states is compared exactly with the re-run, and adding is refused, naming
  each one that differs. The record's file is also checked against the digest kept when it was
  recorded, on hosts that have that index. **Run again** makes the same checks.
- If the record changes after its run was added, the run stays as it is and the page says the record
  has changed instead of showing its facts.
- The run's figures come from the re-run, not from the stored file. They are the ones a record
  keeps: net result, return, final equity, Sharpe ratio, drawdown percentage, commissions, trades and
  the number of fills. The record holds no fills, equity curve,
  drawdown amount, drawdown recovery time, losing-trade count, short rebates, positions or ledger. The
  run says so or leaves them blank, and shows none of them as zero.
- The link opens the run even when newer runs have pushed it out of the recent list.
- Adding the same record twice, even at the same moment, gives the same run. A long backtest does not
  hold up anyone else's.
- The run is research only. Promotion always refuses it, a deployment cannot be drafted from it, and
  no engine can load its definition for paper or live trading.
- Its data stays protected from retention as a retained backtest, and as Builder research as before.

## Counted variants

A sweep's selection evidence discounts the best run's Sharpe ratio for the number of runs it was
chosen from. That number used to be the sweep's own combinations plus whatever the researcher
typed in. Meridian now keeps the count for a saved definition.

**What is counted.** Each distinct variant that was backtested, or run as a sweep combination,
against a saved definition and produced a result, whether run from the study buttons or recorded as
evidence. A variant is the definition's rules and
parameter values together with the window, capital, costs and data selection it was run with. The
name, description and version label do not matter, and neither does the order parameters are
written in. Running a variant again adds nothing. Settings that differ only in form (a cost of
`5` against `5.0`, cash events listed in another order) count as different variants, which errs
toward counting too many. A run that failed is not counted, in the count or
in the selection evidence.

**What a sweep does with it.** A sweep run against a saved definition adds the variants on record
that are not among its own combinations to the runs the request declares. The selection evidence
reports the total as `priorTrials` and the counted part as `countedPriorTrials`. Recording a sweep
that was just run on screen recognizes its own combinations and does not count them twice.

**What is not counted.** Runs of an unsaved definition, walk-forward training runs, cost and
source comparisons, variants of another saved definition, and anything tried outside Meridian. Declare
those in `priorTrials`. **Save as** starts a new count: the link between a definition and its copy is
not recorded, so neither count includes the other's variants. Edits to
the definition are counted as further variants of the same idea, and the count is kept when the
definition is deleted, so an identifier used again starts from the earlier count. Both choices err
toward counting too many.

**When the count cannot be read.** The count is unknown. The sweep still runs and its figures
allow only for its own runs and the declared ones. The response carries a warning, the selection
evidence is marked `earlierCountUnreadable`, the browser shows the result as a warning, and a sweep
recorded in that state reads as needing review in the readiness review whatever its figures. The
unreadable file is left as it is.

Counting and running are separate steps, so two sweeps running at the same moment do not allow
for each other, and two hosts writing one data root keep the last writer's file.

The count is a tally of what was tried. It holds hashes, times, instruments and dates, no results, and grants no
authority to trade. The uncounted study routes (`…/builder/sweep`, `…/builder/run-backtest`) are
unchanged and still write nothing.

| Route | Purpose |
| --- | --- |
| `GET …/definitions/{definitionId}/research/trials` | Distinct variants counted, whether the record is readable, and what is and is not counted. 404 when the definition is not saved. |
| `POST …/definitions/{definitionId}/research/trials/backtest` | The ordinary backtest, counted when it produces a result. Same body and response as `…/builder/run-backtest`. |
| `POST …/definitions/{definitionId}/research/trials/sweep` | The ordinary sweep, with counted earlier variants in its selection evidence. Same body and response as `…/builder/sweep`, plus `experimentId` when the sweep was kept (see [Kept sweeps](#kept-sweeps)). |

The two write routes need `ManageStrategies`; the read needs `ViewStrategies` or
`ManageStrategies`. All three answer only in the caller's tenant and company. In the browser the
Strategy Builder uses the counted routes whenever the definition on screen is saved, shows the
count beside the sweep's earlier-runs input, and shows counted and declared runs apart in the
selection evidence. If the saved definition was deleted elsewhere, the browser runs the research
uncounted instead of refusing it.

Code: `StrategyBuilderTrialLedger`, `StrategyBuilderTrialService`,
`StrategyBuilderResearchService.AssessSelection`; stored under
`strategies/builder-trials/{scope}/{definitionId}.json`; tests:
`tests/Meridian.Backtesting.Tests/StrategyBuilderTrialLedgerTests.cs`,
`tests/Meridian.Tests/Ui/StrategyBuilderTrialEndpointsTests.cs`.

### Kept sweeps

A counted sweep that runs is also kept, cell by cell, so it can be reopened and set beside another
sweep of the same definition without running it again. One JSON file per sweep is written once,
atomically, under `strategies/builder-sweeps/{scope}/{definitionId}/`, and never edited. It holds
the definition's revision and economic fingerprint, the window and costs (no definition), the
dataset identity (the sealed working set every scored run verified, or `unpinned`), the stored
sources the runs read, the grid's axes, every combination's parameters and figures as the sweep
returned them, the neighbour-stability, deflated Sharpe and split-half overfitting assessments, the
trial-ledger figures it ran under, and the sweep's warnings. Each file is an envelope,
`{"schemaVersion":1,"contentHash":"…","experiment":{…}}`, whose hash is the SHA-256 of the
`experiment` bytes exactly as written; reading checks those bytes before deserializing them. A file
whose bytes no longer match, whose schema version is unknown, or that is not such an envelope is
counted as unreadable and not shown. Because the hash covers the stored bytes, not a
re-serialization, a kept sweep stays readable when the contracts it nests later gain or drop a
property: members the reading build does not know are skipped. A checked-in version 1 file
(`tests/fixtures/strategy-builder/sweep-experiments/v1/`) must keep reading; a change that breaks
it needs a new schema version with a reader for the old one. An unpinned sweep records the explicit
`unpinned` marker as its dataset identity, where other research records leave the identity null.

Keeping is additive: a sweep that cannot be kept (a write failure, or the 500-sweep limit per
definition) still returns its full result, with a warning saying it was not kept, and the failure
is logged. The uncounted `…/builder/sweep` route keeps nothing.

| Route | Purpose |
| --- | --- |
| `GET …/definitions/{definitionId}/research/sweeps` | Each kept sweep's headline, newest first, and how many files could not be read. 404 when the scope has neither the definition nor any kept sweep. |
| `GET …/definitions/{definitionId}/research/sweeps/{experimentId}` | One kept sweep with every cell. 404 when there is none by that identifier in the caller's tenant and company. |

Both need `ViewStrategies` or `ManageStrategies`. In the browser the sweep tab lists the kept sweeps
of the saved definition; Open shows one with its heatmap, neighbour stability and deflated Sharpe,
and Compare sets two side by side.

Code: `StrategyBuilderSweepExperimentStore`, `StrategyBuilderSweepExperiment`; tests:
`tests/Meridian.Backtesting.Tests/StrategyBuilderSweepExperimentTests.cs`,
`tests/Meridian.Tests/Ui/StrategyBuilderTrialEndpointsTests.cs`.

**Earlier use of a window.** The record also notes the instruments and dates each variant used. After
a counted backtest or sweep the browser says how many other saved definitions, and how many of their
variants, share an instrument and at least one day with it. Variants counted before dates were noted,
and counts that cannot be read, are reported as not known. This is a notice: it blocks nothing and the
deflated Sharpe calculation does not change.

**In a promotion review.** A run that names a Builder definition shows that definition's count in the
variants disclosure, and says it leaves out variants tried under another saved definition. The Sharpe
adjustment itself still uses recorded runs only. Every other run keeps the wording that variants tried in Strategy Builder are not counted.

## Reading walk-forward evidence

In **Strategy → Strategy Builder**, set the training and test lengths, parameter choices
and objective. Use **Run walk-forward study** to explore. Save the definition and choose
**Record walk-forward** under **Retained research** to have the server run the study on
that revision. This is a new run. Use **Inspect windows** to read the recorded choices
later, including after a revision. The definition supplies unchanged parameters. Each
row lists only the values selected from the grid.

1. Check coverage first. Each window trains on earlier data and tests on the next period.
   Test periods cannot overlap. A step longer than the test period leaves gaps. The last
   test can be shorter. Each period starts with fresh capital and no positions. The rules
   first see `warmupDays` calendar days of earlier history (default: the training length),
   which are not traded or scored. With `0`, each period starts with no indicator history,
   so a short test can miss trades. An API caller can set `embargoDays` on the study or
   record request to leave that many calendar days unused between each training period and
   its test period, so the test does not start in the same market conditions training ended
   in. Warm-up still replays those days, and training days before them. To keep training
   prices out of the indicators as well, set `warmupDays` no longer than `embargoDays`. The
   saved record keeps the embargo, and a record with no embargo reads as zero. The Strategy
   Builder screen does not offer the field yet.
2. Inspect the training choices. Selection uses the highest finite training objective on
   observed trading days, keeping the first tie. Failed runs, missing scores and empty
   periods can shrink the choice set. The chart and means use only pairs with both scores
   and observed test days. Scores in unlike regimes or periods of different length can
   differ for reasons other than overfitting.
3. Read the assessment separately from the selection objective. With rules, the amount
   is net P&L minus the same simulation with rules off. Without rules it is net P&L.
   Both are in simulated account units after modeled costs. A missing baseline can
   leave a measurable net gain while the rule contribution remains unknown. A measured
   zero counts. An empty test, failed test, missing selection or missing required baseline
   leaves the assessment incomplete. Inspect available subtotals, then investigate the gap
   and record a fresh study. With no observed tests the server refuses retention.
4. For complete studies, add the amounts without compounding. With at least two tests,
   subtract each amount from this sum in turn. The strongest test is the earliest maximum.
   A gain of 1,250 followed by a loss of 625 leaves 625 overall and −625 without the
   strongest period. A positive result that becomes zero or negative merits investigation.
   This diagnostic keeps all other choices fixed. It does not retrain later windows, test
   significance, correct for earlier experiments or change the positive-result threshold.
   A satisfied line conveys neither future profitability nor permission to trade.

See the [selection review](strategy-selection-review.md) and [investment decision review](walk-forward-investment-review.md) for adjacent execution and portfolio risks.

A measured period can contain instrument gaps. Check warnings, source comparisons and
the session calendar. A sealed working set verifies its stored partitions and records a
dataset identity. A missing weekday can be a holiday. Sealed grid runs read sequentially
to respect replay leases. Unsealed bars can change even during a study. Imported dividends
are frozen within the study. An identity for sealed bars does not freeze Security Master
terms or establish point-in-time universe membership.

The optional `diagnostics` property on the study response and saved walk-forward record
uses zero-based indexes. `windowsScored` still counts observed tests. `measuredWindows`
counts those with the required amount. The two objective means now use the same population.
Available net and contribution subtotals exclude tests without observations. Only
`diagnostics.total` requires complete measurement. The existing 1,000-run limit allows at
most 500 test rows. The file holds neither the training simulations nor a second fill log.

Older records remain readable. For rules, earlier totals cannot establish baseline coverage
and need a new study for a favorable finding. For a hold-only strategy the earlier observed
count can still establish net coverage. The store excludes structurally inconsistent
receipts as unreadable. These checks do not authenticate file contents. Back up the research
directory before downgrading. Earlier strict JSON readers can reject the new field.
No database migration, new route or execution permission is needed.

### Running a walk-forward study in the background

A long study does not need the page left open. On the **Walk-forward** tab choose **Run in
background** beside **Run walk-forward study**. Leave the page, and return to **Background
walk-forward studies** above the study tabs. **Open result** shows the same result view, and the
address (`?studyRun=<id>`) opens the same study after a reload or from a shared link, for anyone in
the company who may view strategies.

| State | What it means |
| --- | --- |
| Queued | Waiting to start. The row names an earlier study only when it is your own company's. |
| Running | Window and backtest counts, or "Progress is not known yet". There is no percentage or finish time. The backtest total is an upper bound. |
| Cancelling | Cancel was requested and the study has not stopped yet. |
| Completed | The result is stored. |
| Failed | The study was refused, no window produced a test result, the result was over 8 MB, or an error stopped it. |
| Cancelled | Who asked and when. No result is kept. |
| Interrupted | The host stopped while it was running. No result is kept, and no finish time is shown because it is not known. It is not restarted; **Start again** submits the same study as a new run. |

- The study keeps running while the host is running. Waiting studies start after a restart; a
  running one becomes Interrupted.
- Stored bars and imported dividends are read from when the study starts, not when it was submitted.
  Bars replaced while it runs can affect its later windows. Use a sealed working set to pin them.
- One study runs at a time for all companies on the host. A company can have 5 waiting or running.
  The latest 50 finished studies are kept.
- A background result is not recorded evidence. It does not protect its market data from retention,
  is not counted as a variant, and gives no authority to trade. **Record walk-forward** runs the
  study again, inside the page request.
- Only walk-forward studies run in the background.

**Routes** (`/api/workstation/strategy/builder/study-runs`). `GET` lists, `POST` starts with
`{ submissionId, request }`, `GET /{runId}` reads one with its request, `GET /{runId}/result` returns
the stored study response, and `POST /{runId}/cancel` cancels. Sending the same `submissionId` and
request again returns the study already stored; a different request under it is a 409. Reading needs
`ViewStrategies` or `ManageStrategies`; starting and cancelling need `ManageStrategies`. Another
tenant's or company's study is a 404. A host that does not hold the worker lock can read, and answers
503 to start and cancel.

**How it runs.** `StrategyBuilderStudyRunService` is a hosted service over
`StrategyBuilderStudyRunStore`. It has no web request, so it reads retained economic data through
`StrategyBuilderBacktestService.UseScope` with the tenant and company saved from the authenticated
submission. The scope cannot be nested, is cleared after each study, and is refused when the host is
itself signed in to another company; on such a host that company's studies stay queued. `Running` is
stored before the first backtest, and `Completed` only after the result bytes, whose SHA-256 is
checked when the result is opened.

`BacktestStudioRunOrchestrator` was not used. No host registers it, it keeps its handles in memory,
it has no start-up recovery, and it would put every study into strategy run history.

**Still to test.** No real study duration has been measured, and the review that asked for this gives
no value test. Proposed test: a researcher starts a real study, leaves, and finds the result unaided.
Measure how long real studies take first, and do not extend this to sweeps if they normally finish
while the page is still open.

### Carrying walk-forward figures to the live promotion gate

The paper-to-live promotion policy refuses a paper run that carries no walk-forward
evidence. In **Trading → Promotion gate**, evaluate the paper run. When the target is live,
the **Walk-forward evidence** section shows whether evidence is recorded and, if so, the
out-of-sample Sharpe, out-of-sample max drawdown, degradation ratio, window count, retained
report and recording time that the policy judged. To record or replace it, copy those
figures from the retained walk-forward report and name the report. Drawdown is entered in
percent and sent as a fraction. The gate re-evaluates after the server accepts the figures.

`POST /api/promotion/runs/{runId}/walk-forward-evidence` requires `ManageStrategies`, the
run's tenant and company scope, finite metrics, a non-negative drawdown, at least one window
and a non-blank `sourceReference`; a blank reference returns `400`. Figures that fail the
thresholds are still recorded so the policy can explain the refusal. The evaluation response
carries `requiresWalkForwardEvidence` and `walkForwardEvidence`. The figures are operator
transcriptions: the server does not recompute them from the named report, and recording
replaces earlier evidence on the run.

### Test one training choice as a fixed candidate

Open **Parameter stability** in the walk-forward results or inspect a retained study.
The table groups identical varied values, even if keys arrived in different orders.
Expand a choice to see the test dates and signed amounts on the assessment basis.
A flat test contributes to the flat count. A missing baseline contributes to
unmeasured when the strategy uses rules. The section requires window observations
and at least one varied choice.

The switching count compares adjacent scheduled windows with selections on both
sides. A failed test still has a training choice. A failed selection breaks the
sequence. Changing two parameters together counts once overall and once for each
parameter. Review failed training runs and ties before interpreting this frequency.
It measures changes in choices, without estimating statistical significance.

For a current complete study, choose **Copy to editor** beside a different set.
The browser checks the planned periods, objective, grid, test observations and
reported dataset scope. Changes to study inputs disable copying until you restore
the inputs or repeat the study. This check cannot detect changes to unsealed data.
Earlier evidence stays read-only. Investigate inconsistent or incomplete receipts
and repeat the study before using this shortcut.

Only the varied values change. Review the unsaved definition, wait for validation,
and choose **Run research backtest** separately. Each row describes only the periods
when training picked that choice. Looking at these outcomes before selecting a
fixed candidate introduces selection bias. Reserve unseen periods for evaluation.
Save and record fresh evidence for the changed revision. No approval transfers.

## How the review reads evidence

The review is computed on each read from the retained records. It stores nothing.

| Line | Mandatory | Satisfied when | Otherwise |
| --- | --- | --- | --- |
| Definition | Yes | The saved definition validates without errors | Missing |
| Thesis | Yes | A thesis is recorded for the definition | Missing |
| Backtest | Yes | A backtest of the saved revision is retained, within the age limit, and its latest re-run did not diverge | Missing, or stale when too old or diverged |
| Out of sample | Yes | A walk-forward study of the saved revision is retained and the rules added to the baseline out of sample (the net result, for a definition without trade rules) | Missing or stale, or review when any test lacks the required amount, baseline coverage is unverified or the combined result is zero or negative |
| Cost sensitivity | Yes | A cost study is retained and the break-even slippage is above the slippage the backtest assumed, or the result stays positive across levels that reach that assumed slippage | Missing, stale, or review when the break-even is at or below the assumed slippage or the rules add nothing at the cheapest level |
| Rule contribution | No | The latest backtest's rules added to the rules-off baseline after costs | Review; not applicable without trade rules |
| Variants tried | No | A sweep is retained, the saved parameters are the ones it selected, and the trials-adjusted probability is at least 0.95. The detail also reports the sweep's split-half overfitting share when it was measured; that figure does not change the status | Missing or review; not applicable without parameters |
| Data findings | No | The latest backtest's data-quality report listed no findings; the run's other warnings stay with the record | Review |
| Assumptions | No | The latest backtest charged slippage or commission, capped orders by a share of volume, and credited no cash events supplied with the request | Review, naming each assumption |
| Data sources | No | A source comparison of the saved revision is retained, within the age limit; at least two sources ran and none was left out or failed; every stored source was compared; the new equity and fill comparison has no finding when available, every pair made the same trade decisions (`Identical` or `SameTradesDifferentResult`), on at least one day both hold and at least one trade, and neither the net result nor what the rules added changes sign or is unknown | Missing; stale when an agreeing comparison is too old; review when fewer than two sources ran, a stored source was not compared, a source lacked an instrument or its run failed, a pair made different trades, a sign differs or the rules' sign is unknown, or the pair shares no day or made no trade. A comparison that needs review still needs it when it is old |
| Reproduction | No | The last completed re-run of the latest backtest gave the same result | Missing, review when no re-run has completed, stale when the last completed one diverged. An attempt that could not run never clears a divergence. |

Outcome: `EvidenceIncomplete` when a mandatory line is missing or stale; `FindingsToReview`
when everything mandatory is retained and current and at least one line needs a person's
judgement; `EvidenceComplete` otherwise. The findings are listed line by line with their
figures. They are not combined into a score.

**What the data-sources line shows.** The line reads the latest retained source comparison:
the saved revision run once per stored bar source, each on that source's bars alone. Its detail
names each pair with the trades only one source made, the disputed days of the days both hold
at the tolerance used, days only one of them holds, and the difference in net result. A
comparison that ran on one source is kept and reads as needing review: with one source the
dependence of the result on its data cannot be assessed, which is neither agreement nor a
difference of zero. A satisfied line still says that only daily closes are compared and that
agreement between sources does not show either is correct; both can carry the same error. Up
to four pairs are described, those with a finding first; the rest are counted.

The record keeps the list of every stored source beside the ones compared. A request that names
a subset is kept, and the line then names the stored sources left out and asks for review, so a
comparison cannot be made quiet by leaving out the source that disagrees.

### Investigating identical exits with different risk

In **Strategy Builder → Studies → Data sources**, set the same cash, dates, costs, corporate
action treatment and rules. Leave **Choose a subset** unchecked to request every source. To
restrict a study, enter two to six distinct source labels, one per line. **Compare sources**
discovers names from the unrestricted replay. If more than six are found or a name is missing,
select names from the returned list and try again. The list describes the last request and can
change as stored history changes. UNKNOWN groups unrecorded provenance. It cannot establish
an independent provider. A selected run never borrows missing bars from another source.

**Show pairs** limits the visible evidence without changing the study. Compare days for each
instrument and distinguish no overlap from zero disputed closes. The existing daily threshold
uses the absolute difference divided by the absolute midpoint, times 10,000. Only values
strictly over tolerance count. The engine reports zero when the midpoint is zero, so do not
use that observation as proof of agreement for signed prices. Open a pair to inspect equity and
simulated fills. To keep a finding, save the definition and choose **Record source comparison**
in **Retained research**. Recording runs a fresh study on that revision. Choose **Inspect sources**
on its evidence row to reopen the recorded values, dates, applicability and dataset scope.
Review the tolerance, omitted sources and each run status. An older file without an inventory
cannot establish which sources were omitted. Retained pair counts sum instrument-days across
the instruments, so two instruments on the same date can contribute two observations.
This last action reads the existing record without launching another run. The
[decision review](../product/reviews/strategy-source-risk-2026-12-12.md) traces the study
through portfolio planning, order controls and accounting boundaries.

**First differences** shows separate observations for the earliest close beyond tolerance,
the first date with a close on only one side, a rule entry present in one run and the first
different exit for a shared entry. Check the instrument, source and trading date on each row.
A missing price stays absent. Both closes retain the engine's decimal precision even when
the displayed gap rounds to zero basis points. Compare those dates with the first different
simulated fill and the first equity difference. The dates can occur in any order. This
sequence cannot identify the cause of a trade. In a retained comparison, absent examples
can mean that an older recording lacks the detail. Recording again creates new evidence.

Suppose both runs buy 625 shares at 100 with starting cash of 100,000 and no fees. At closes of
99 and 80 the portfolios are worth 99,375 and 87,500. The signed gap is −11,875. Selling at 99
on both sources realizes the same loss of 625. Simulated maximum drawdown still differs,
0.625% versus 12.5% if neither path has a deeper fall. Examine both bars and check for
differences in coverage, basis, event timing or volume before relying on either result.

**How to read the comparison**

- The existing `agreement` value tests entry rule and date, exit date and reason, and an absolute
  terminal P&L difference below 0.01. Even `Identical` can coexist with different simulated fills
  or equity. Read `impact` alongside it. An absent impact means the comparison was never measured.
- The paired observations use the dates of the strategy journal. Each side needs a close for
  every instrument and a unique equity snapshot. Calendar-only snapshots, including weekends
  without prints, cannot add observations. One-sided dates are counted separately. Incomplete
  instruments or ambiguous snapshots are excluded and counted once per date. There is no
  interpolation. Days absent on both sides cannot be inferred. Inspect coverage separately.
- First and widest refer to nonzero differences at full decimal precision. The earliest date
  wins absolute ties. Last shared can precede either terminal date. The engine supplies each
  maximum drawdown as a fraction over the full run including starting capital. The close-price
  tolerance in basis points only controls the disputed-close counts.
- All monetary differences are second source less first, in simulated account units. There is
  no FX conversion or cross-account aggregation. The before-commission difference equals the
  net difference plus the change in commissions already charged. Other frictions remain embedded.
  This arithmetic cannot prove which observation caused a change.
- A fill match requires identical date, symbol, quantity, price and commission with the same
  multiplicity. Sequence within a day is ignored. Missing lists or a count beyond the 5,000
  listed fills leave the number of differing dates unknown. Repeated bars in either restricted
  run can affect execution and which close wins. Their results remain descriptive and flagged.
- The advisory line asks for review for incomplete coverage, different observed equity, drawdown,
  simulated fills or commissions. An exact difference is a reason to inspect, not a materiality
  threshold. A human determines materiality. Existing required checks, operator permissions,
  order admission, risk limits, ledger and promotion authority are unchanged.

**Storage and rollback**

`POST /api/workstation/strategy/builder/provider-sensitivity` and retained `SourceAgreement`
share the bounded pair result. At most six sources produce fifteen pairs. Each pair keeps counts,
up to three equity observations, four optional close and rule examples and summary measurements. No extra full series or fill store is
created. A sealed working set supplies `datasetIdentity` from the verified manifest. Successful
runs must agree on that identity. Within one sealed provider study, each source finishes
before the next begins. This avoids checking a partition while another run in the same
study holds its exclusive replay lease. Six sources may therefore take longer. Every run
still verifies the full requested partition scope, including files for omitted providers.
Concurrent independent requests can still encounter a busy partition. Inspect the run status
and retry only after checking the dataset. Unsealed data can change between reads. Identity alone cannot
guarantee identical providers, economically compatible inputs, or point-in-time availability of
all external terms. Recording preserves the study assumptions and definition snapshot.

Earlier files stay readable with their original advisory behavior. They can lack path details
or individual close and rule observations. Older binaries reject unknown JSON fields and can count new files as
unreadable. Upgrade readers together. Before rollback, preserve the research directory and use
a compatible reader for the new records. Never strip evidence fields or rewrite historical files.
No database migration is required.

**Which evidence counts.** A record counts toward the saved revision when it was run on that
revision, or on one with the same economic fingerprint: the revision hash computed with the
name, description and version label blanked. Those three fields do not reach the engine
(`ComposedStrategy` reads the name only as a label). Any other difference supersedes the
record. The review reports how many records were superseded and the differences between the
most recent superseded revision and the saved one.

**What a diverged re-run shows.** The same definition and the same assumptions gave a different
daily equity or different fills. Something the run reads has changed: stored bars, imported
dividends, corporate actions, Security Master records, or the engine. The comparison does not
identify which, and says so.

**What the review is not.** It does not approve, promote or authorize anything. The Strategy
Builder has no path to paper or live execution; promotion remains the governed Strategy
Designer and promotion-service path. A complete review is a statement about retained research
for one revision, not about future returns.

## Which disputed days mattered

The source comparison counts disputed days. This study says which of them changed the simulated
result. In Studies, Data sources, a pair with disputed closes has a section **Which days
mattered?**. Choose the source to start from and press **Test each disputed day**.

`POST /api/workstation/strategy/builder/provider-sensitivity/days` takes the backtest, `baseSource`,
`otherSource` and `priceToleranceBasisPoints`. It runs the base source, the other source, the base
source with every disputed day read from the other source, and the base source once per disputed
day. That is at most 33 backtests, each with its rules-off baseline when the definition has rules.
Nothing is recorded, and the runs are not counted as trials.

- A day is disputed when any instrument's two closes differ by more than the tolerance, measured
  as in the source comparison. On a replaced day, every instrument both sources priced is read from
  the other source. An instrument only the base source priced keeps its bar. Days only one source
  has are counted and never tested.
- The parts always add up when every run succeeds: *each day on its own* + *days acting together* +
  *everything outside the disputed days* = the other source's net P&L less the base source's.
  *Outside* holds differences within the tolerance, opens, highs, lows and volumes on other days,
  one-sided days, and warm-up bars. Warm-up days are never tested, and a run with a warm-up says so.
- `No material change` means the same trades and net P&L within 0.01. The exact effect is still shown.
- On adjusted prices, dividend factors use the close before each ex-date, as in any adjusted run.
  Replacing the day before an ex-date therefore also changes every earlier price, and that counts in
  the day's effect. The study warns about this. Different factors from undisputed days fall in
  *Outside*. The closes shown are each source's adjusted closes.
- A failed day has no effect figure, not zero. *Days acting together* is then named *Not separated,
  includes failed days*. If the run with every day replaced fails, the parts that need it are unknown.
- More than 30 disputed days are refused before any day is run, because testing some would hide the
  others. The refusal gives a tolerance that leaves 30 or fewer.
- Also refused: a source with no bars for an instrument, a source with two bars for one day, the
  same source twice, and a sealed working set that does not verify the same dataset in every run that finishes, or
  whose stored data has changed when a run fails. Any other failed run on a sealed set is a failed day.

The result depends on the source you start from. It shows which prices to check first. It does not
show which source is right. If the sources adjust prices differently, replacing one day adds a false
jump. The study warns when more than half of the shared days are disputed, but it cannot detect a
single such day.

**Value test (2026-12-25).** The study is an experiment. It should go if days matter mostly in
combination, or if the 30-day limit refuses most real studies. The recorded synthetic study is a
year of random-walk prices from two sources that differ by up to 3 bp every day and by 50 to 300 bp
on 12 days, traded by the stock mean-reversion example at its default costs:

| Part | Net P&L |
| --- | ---: |
| ALPHA | 1,137.90 |
| BETA | -199.05 |
| BETA less ALPHA | -1,336.96 |
| 2021-07-23 replaced alone | -1,339.21 |
| 2021-04-26 replaced alone | +1,129.89 |
| The other 10 disputed days, each alone | 0.00 |
| Days acting together | -1,129.89 |
| Outside the disputed days | +2.25 |

It passed: two of twelve days are named, and the first one accounts for almost the whole
difference. It also shows the limit. The second day's effect disappears once the other days are
replaced too, so the days acting together are nearly as large as the largest single day.

The same fixture with 20 random seeds, this one included: in 17 studies at least one day changed the
trades or the result, and in the other 3 the whole difference was below 21. In 3 of the 20, the days
acting together were larger than every single day. Synthetic prices do not show how often real
sources pass the 30-day limit. Repeat the test on real disputed studies before relying on it.

Code: `StrategyBuilderResearchService.DecisiveDaysAsync`, `BarSourceSubstitution`; tests:
`tests/Meridian.Backtesting.Tests/StrategyBuilderDecisiveDaysTests.cs`.

## Probability of backtest overfitting

A sweep also reports `overfitting`, the probability of backtest overfitting by combinatorially
symmetric cross-validation (Bailey, Borwein, López de Prado and Zhu, "The Probability of Backtest
Overfitting", *Journal of Computational Finance*, 2017). It complements the deflated Sharpe
ratio: the deflated figure assumes independent runs, while this check uses the runs' own
weekday returns (on the same basis as their Sharpe ratios, over the rules-off baseline when
there is one).

- The returns are cut into the largest even number of consecutive blocks, at most 16, that
  leaves every block at least 10 returns; the earliest returns that do not divide evenly are
  left out. Fewer than 40 returns are not assessed.
- Every choice of half the blocks is one split. On the chosen half, the run with the highest
  Sharpe ratio (earliest on a tie) is picked; on the other half it is ranked among all runs,
  tied ranks averaged. The reported probability is the share of splits in which that rank is
  at or below the median (logit of the relative rank at or below zero).
- Also reported: the share of splits in which the picked run's Sharpe ratio on the other half
  was negative, the median logit, and the picked run's average annualized Sharpe ratio on both
  halves.
- Runs that failed are not trials. Runs whose returns are missing or cover other days or another
  basis are left out and counted in `runsLeftOut`. A missing figure is never reported as zero.
- The sweep warns at 0.5 or above. The figure is retained with a recorded sweep. It describes
  this sample, is not a forecast, and grants no authority to trade.

Code: `SelectionBiasStatistics.ProbabilityOfBacktestOverfitting`,
`StrategyBuilderResearchService.AssessOverfitting`; tests:
`tests/Meridian.Backtesting.Tests/StrategyBuilderOverfittingTests.cs`.

## Placebo (random-timing) comparison

The **Placebo** tab (`POST /api/workstation/strategy/builder/placebo`) asks whether a run's
entry dates did better than chance: would entering the same instruments on random dates, for
the same holding lengths, have returned as much per trade? It is a research diagnostic. It
records nothing, is not retained, does not feed the readiness review and grants no authority
to trade.

Method:

- The backtest runs once. Only closed trades are compared. Each keeps its instruments, sides,
  leg weights and holding length.
- The sessions are the days on which every traded instrument has a close. A trade's return over
  a window is the sum over its legs of weight × sign × (close at the end / close at the start
  − 1), with bought legs positive and sold legs negative. A leg's weight is its entry notional
  over the larger of the trade's bought and sold notional, the base the run divides a trade's
  result by. A rule decides on one close and the run fills on the next session, so the window
  runs from the close of the session after the entry decision to the close of the session after
  the exit decision. The move between a decision and that first close could not have been
  captured and is left out; a trade whose exit decision falls on the last session is excluded.
- The actual figure is the mean of that return over the trades at their real dates. One draw
  moves every trade to a start session chosen uniformly from those that leave room for its
  holding length and takes the same mean. The request sets the number of draws (100 to 5,000,
  default 1,000) and the seed; the same seed and run give the same figures.
- Both sides are priced at closes and before costs so that they are comparable. The run's own
  mean return per trade, at its fills and after slippage and commission, is shown for reference
  and is not part of the comparison.
- Timing contribution is the actual mean less the mean of the draws. Whatever the instruments
  earned by drifting is in both, so the difference is what is left after drift.
- The p-value is one-sided: (draws at or above the actual + 1) / (draws + 1). It is never zero;
  with 1,000 draws it cannot be lower than 1 in 1,001. Draws equal to the actual within
  rounding (1e-12, relative to the larger of one and the actual's size) count as ties on both
  sides.
- Reading: "beats random timing" when the p-value is at most 0.05; "worse than random timing"
  when the same figure for the lower tail is at most 0.05; otherwise the entry dates cannot be
  told apart from random ones. A tie with every draw reads as the last.
- The 5th and 95th percentiles and the median are taken by nearest rank from the sorted draws;
  nothing is interpolated. The histogram has 20 equal-width bins from the lowest to the highest
  draw, or one bin when the draws do not vary.

Limits:

- It needs at least 10 closed trades that can be priced and at least 30 sessions. With fewer
  the study is refused with the count; no figure is reported.
- A closed trade is left out, counted and named in a warning, never treated as a zero return,
  when its entry or exit falls on a day without a close for every traded instrument, when it
  exited on the day of entry, or when its entry filled nothing.
- Capital limits, overlapping positions and costs are ignored. Trades are treated as
  independent although they may overlap or cluster in time, which makes the spread of the draws
  look narrower than it is.
- A low p-value is evidence about the timing of these past trades in this sample. It is not a
  forecast, and it is not corrected for the number of rule variants tried: read the sweep's
  selection evidence and overfitting probability for that.

Code: `PlaceboStatistics`, `StrategyBuilderResearchService.PlaceboAsync`; tests:
`tests/Meridian.Backtesting.Tests/StrategyBuilderPlaceboStudyTests.cs`.

## Limits

- Evidence is kept only when a researcher records it. Studies run from the existing buttons
  still keep no result, except that a sweep of a saved definition is kept for reopening (see
  [Kept sweeps](#kept-sweeps)); a kept sweep is not evidence for the readiness review. Backtests
  and sweeps of a saved definition are counted (see
  [Counted variants](#counted-variants)), so the number of variants tried no longer depends on
  `priorTrials` alone; runs of an unsaved definition, walk-forward training runs and work outside
  Meridian are still known only when declared.
- Only backtests can be re-run for comparison. Walk-forward, cost, sweep and source-comparison
  records are kept as run.
- A retained source comparison holds counts and signs: per source the status, net result, total
  return, trade counts and rule contribution, and per pair the agreement, trade counts,
  differences, sign flags and the shared, disputed and one-sided days summed over the
  instruments. The lists of one-sided trades and the per-instrument rows, including the date of
  the widest difference, are not kept; run the study from the **Data sources** tab to see them.
- The source comparison sets daily closes against each other. Sources that differ only in a
  day's open, high, low or volume show as a different result or different trades with no
  disputed day. The review does not say which source is right.
- Which sources a comparison covers depends on what was stored when it was recorded. Bars from
  a new source stored later do not make the record stale before the age limit; record the
  comparison again.
- The outcome fingerprint covers daily equity beside the baseline, what the rules contributed,
  the headline figures and the fills listed in the response (the first 5,000). It detects a changed result, not an unchanged result reached from changed inputs.
- The store serializes writes within one process. Two hosts writing the same data root at once
  are not coordinated.
- A definition deleted and later recreated under the same identifier shows the earlier records
  as superseded.
- At most 500 evidence records, 200 thesis versions and 1,000 re-runs are kept per definition;
  further recording is refused before any research runs.
- The window, costs and cash events of a recorded study come from the researcher. The review
  names zero costs, uncapped participation and request-supplied income, and cannot judge
  whether a window was chosen to flatter the result.
- The thesis belongs to the definition identifier, not to one revision.
- The WPF workstation does not show the panel yet; see the
  [WPF alignment plan](plans/wpf-web-ui-alignment-plan.md).

## Lifecycle position

Stage maturity at the reviewed baseline, with the change this page describes marked **new**.
"Builder" is the generic data-described strategy lane; "Designer" is the governed cell-document
lane that reaches paper execution.

| Stage | Standing | Evidence |
| --- | --- | --- |
| 1. Investment assessment | Builder: **new**, thesis with history. Designer: none. | `StrategyBuilderEvidenceService.SaveThesisAsync` |
| 2. Strategy formation | Implemented in both lanes; three authoring routes are partway to one artifact identity. | `StrategyDefinition`, `StrategyArtifact` |
| 3. Research preparation | Partial. Replay coverage and per-run data-quality report. Builder: **new**, a comparison of the stored sources can be retained for a revision and is read by the review. It is run on request, not as a check before every run. | `BacktestPreflightService`, `ComposedDataQualityReport`, `StrategyBuilderResearchService.ProviderSensitivityAsync` |
| 4. Historical simulation | Implemented. | `BacktestEngine`, `StrategyBuilderBacktestService` |
| 5. Robustness | Implemented for the builder: sweep with selection evidence, walk-forward, cost sensitivity. | `StrategyBuilderResearchService` |
| Research retention (between 5 and 7) | Builder: **new**, revision-bound records and re-runs. Designer: run library. | `StrategyBuilderEvidenceStore`, `StrategyRunStore` |
| 6. Portfolio feasibility | Backend only: order admission and readiness checks. No shared capital budget across strategies. | `OrderAdmissionPolicy` |
| 7. Qualification | Builder: **new**, readiness review (advisory). Designer: promotion checklist. | `StrategyBuilderEvidenceService.Review`, `PromotionApprovalChecklist` |
| 8. Execution preparation | Designer only, bounded. No reusable deployment draft. Builder: none. | `StrategyLiveAuthorizationService` |
| 9. Governance and approval | Implemented for Designer runs. | `PromotionService` |
| 10 to 13. Deployment, signals, order intent, execution | Implemented for the Designer paper lane within a bounded envelope. | `StrategyLifecycleManager`, `LiveTradingEngine` |
| 14 to 15. Monitoring and performance | Implemented per run; evidence-gap work is open in PR #3938. | `StrategyRunReviewPacketService` |
| 16. Adaptation | Builder: **new**, revision change list and superseded evidence. Designer: artifact diff. | `StrategyDefinitionChanges`, `StrategyArtifactDiff` |
| 17. Suspension or retirement | Run-level controls exist. Builder: retained research survives deletion (**new**). | `StrategyLifecycleEndpoints` |

The largest remaining break is between stage 7 and stage 8 for the builder: a definition with
complete evidence has no governed way to become a paper deployment. That is deliberate in this
change. Bridging it needs the builder definition to join the shared artifact identity and the
promotion service to accept builder evidence, which is a governance decision.

## Scenarios exercised

Each is a test in `tests/Meridian.Tests/Ui/StrategyBuilderEvidenceEndpointsTests.cs`,
`tests/Meridian.Backtesting.Tests/StrategyBuilderEvidenceReviewTests.cs` or
`tests/Meridian.Backtesting.Tests/StrategyBuilderSourceEvidenceTests.cs`.

| Scenario | Expected behaviour |
| --- | --- |
| A saved definition with no research | Review is incomplete; thesis, backtest, walk-forward and cost study are each reported missing. |
| A thesis is rewritten | Both versions are kept in order. A thesis without a falsification criterion is refused. |
| Evidence is recorded | The retained summary equals the server's own run of the saved revision; assumptions are kept as run. |
| The caller sends its own definition, a stale revision, or a window with no bars | Refused; nothing is written. |
| The definition is relabelled after research | Evidence still counts and the review says the label changed. |
| A parameter is changed after research | All three records are superseded, the mandatory lines return to missing, and the change is listed as `entry_z changed from … to …`. |
| The definition is revised, then deleted | The record still returns the definition as evaluated, hashing to its original revision. |
| A vendor corrects five closes from 25.00 to 26.00 | The re-run reports 0.00 then and 3,600.00 now on 3,600 shares; the backtest line turns stale. |
| Evidence is 91 days old | Stale at the default 90 days; satisfied when the reviewer accepts 365. |
| A sweep chose different parameters than the saved revision | The variants line needs review and counts declared earlier trials. |
| Rules lose to the baseline, lose out of sample, or break even inside the assumed slippage | Outcome is findings to review, with the line that raised it. |
| A walk-forward study, cost study, sweep or source comparison over a window with no trading days | Refused; nothing is kept. |
| Two sources hold the same closes; 625 shares bought at 100.00 and sold at 99.00 on each | The comparison is kept as identical, with 0 of 30 shared days disputed; the data-sources line is satisfied and carries the caveats. |
| Each source prints a dip to 80.00 the other does not; one run loses 625.00 and the other gains 2,500.00 | Kept as different trades, 2 of 30 days disputed, net result 3,125.00 apart with opposite signs; the line needs review. |
| One stored source | The comparison is kept with one source and no pair; the line needs review and says the comparison could not be made. |
| A source comparison names a source that is not stored, or a negative tolerance | Refused; nothing is kept. |
| A source lacked an instrument, or its run failed, while two others agreed | The line needs review and names the source. |
| An agreeing source comparison is 91 days old, or was run on a revision whose parameter then changed | Stale; superseded and the line returns to missing. Neither changes the outcome, because the line is advisory. |
| A source comparison with a result of opposite sign is 91 days old | Still needs review, and says it is also old. The outcome stays findings to review. |
| Two of three stored sources are named and agree | Kept; the line needs review and names the third as stored and not compared. |
| Two sources agree but share no day, or neither made a trade | Needs review: nothing was tested. |
| A record written before source comparisons existed | Still read; no record is counted unreadable. |
| A cost study whose levels stop below the slippage the backtest charged | The cost line needs review. |
| A re-run diverges, then a later attempt cannot run | The backtest stays stale. |
| A definition with no trade rules | Cost and walk-forward lines are read on the net result; the review does not fail on the missing baseline. |
| A backtest with zero costs, uncapped volume and supplied dividends | The assumptions line needs review and names each one. |
| A stored record's definition snapshot is edited on disk | The record is counted unreadable and is not read. |
| A view-only operator, or another tenant | Reads but cannot record; another tenant sees nothing. |

## Opportunities considered

Ranked for this batch and after it. Research and review items are advisory; anything that
touches execution authority needs its own governance review.

| Rank | Opportunity | Standing |
| --- | --- | --- |
| 1 | Retain builder research per revision, with a thesis and a readiness review | **This change.** |
| 2 | Revision change impact: which evidence a change invalidates | **This change** for the builder. Designer artifacts and deployment assumptions remain open (PR #3938 names it next). |
| 3 | Reproducible re-runs that detect corrected input data | **This change** for backtests. |
| 4 | Builder definition joins the shared `StrategyArtifact` identity and the promotion checklist reads builder evidence | Next. Governance decision: what the promotion service may accept from this lane. |
| 5 | Data-trust check before a run: provider disagreement and gaps as a per-run fingerprint | Partly done: a source comparison can be retained for a revision and the review reads it. The per-run fingerprint is next; it would let a re-run say whether bars changed, instead of only that something did. |
| 6 | Automatic trial ledger: count every study run on a definition, not only recorded sweeps | **Done** for single backtests and sweeps of a saved definition (see [Counted variants](#counted-variants)). Walk-forward training runs are not counted. |
| 7 | Deployment draft: saved, immutable combination of revision, account, capital and risk limits, validated without dispatch | Later. Needs item 4. |
| 8 | Expected-versus-realized comparison of a paper run against the retained evidence for its revision | Later. Needs items 4 and 7. |
| 9 | Shared capital budget preview across strategies | Later. Needs reservation ownership, settlement and currency decisions. |
| 10 | Scheduled re-runs of retained evidence with a notice on divergence | Experiment. Read-only, uses the re-run added here. |
| — | A universal lifecycle status or engine | Leave unchanged. Research standing, approval, runtime health and reconciliation are separate facts owned by separate services. |
