# Strategy builder discovery

Discovery turns the daily bars Meridian already stores, and what the Security Master records about
each instrument, into research candidates. A researcher screens a universe on typed criteria as of
a date, ranks the shortlist with every term's contribution shown, compares candidates side by side,
keeps a screen to rerun, and freezes a shortlist as a research population that the Strategy
Builder's universe scan can backtest. It is research only: nothing here places, stages or authorises
an order, and a ranking is an analytical ordering, not an investment recommendation.

- Service: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryService.cs`
- Price calculations: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryMetrics.cs`
- Fundamental calculations: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryService.Fundamentals.cs`
- Saved screens and populations: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryStore.cs`
- Source stability: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoverySourceStability.cs`
- Portfolio context: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryPortfolioContext.cs`
- Daily monitoring: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryMonitorService.cs`, run hourly by
  `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryMonitorHostedService.cs` (registered by the workstation host)
- Inbox items: `AddDiscoveryMonitorWorkItemsAsync` in `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.OperatorInbox.cs`
- Routes: `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.StrategyBuilderDiscovery.cs`
- Browser panel: `src/Meridian.Ui/dashboard/src/screens/strategy-builder-discovery.tsx` (Strategy → Strategy Builder → Discovery)
- Tests: `tests/Meridian.Tests/Ui/StrategyBuilderDiscoveryEndpointsTests.cs`,
  `tests/Meridian.Tests/Ui/StrategyBuilderDiscoveryInsightEndpointsTests.cs`,
  `tests/Meridian.Tests/Ui/StrategyBuilderDiscoveryMonitorEndpointsTests.cs`,
  `tests/Meridian.Backtesting.Tests/StrategyBuilder/StrategyBuilderDiscoveryMetricsTests.cs`,
  `src/Meridian.Ui/dashboard/src/screens/strategy-builder-discovery.test.tsx`

## Metrics

Price metrics are **calculated** by Meridian from stored daily bars. `ReportedFact` reads a value
the issuer **reported** to EDGAR (see [Reported facts](#reported-facts)); `ReportedGrowth`,
`ReportedRatio` and `EarningsYield` are calculated from such values (see
[Growth, ratios and earnings yield](#growth-ratios-and-earnings-yield)). The earnings yield is the
only valuation ratio. Bonds are screened on their contractual terms in the bond workflow
(`BondScreeningService`), not here.

| Metric | Meaning | Unit | Bars needed | Price basis |
| --- | --- | --- | --- | --- |
| `TotalReturn` | Last close over the close `window` bars earlier, less one | fraction | window + 1 | as asked |
| `AnnualizedVolatility` | Sample deviation of daily simple returns × √252 | fraction | window + 1 (window ≥ 2) | as asked |
| `MaxDrawdown` | Worst fall from a running peak within the window | fraction ≤ 0 | window + 1 | as asked |
| `DistanceFromHigh` | Last close against the window's highest close | fraction ≤ 0 | window | as asked |
| `MedianDollarVolume` | Median of close × volume | instrument currency | window | any declared |
| `TradedDayShare` | Share of the window's bars with volume | fraction | window | any declared |
| `LastClose` | Latest close | instrument currency | 1 | as traded only |
| `TrailingDividendYield` | Confirmed Security Master distributions with an ex-date in the year to the screen date, over the latest as-traded close | fraction | 1 | as traded only |
| `ReportedFact` | The issuer's reported XBRL value named by the term's `fact` (concept, unit, period shape), from the latest such period filed before the screen date | the reported unit | 0 | not price-based |
| `ReportedGrowth` | That value over the one for the period a year earlier, less one | fraction | 0 | not price-based |
| `ReportedRatio` | One reported value over another (`fact.denominator`) for the same period, or over a period-end balance | fraction | 0 | not price-based |
| `EarningsYield` | Annual reported earnings per share over the latest close | fraction | 1 | as traded only |

Rules that keep unlike things from being compared:

- **No shorter windows.** A metric needs its full window; fewer bars make it unavailable with the
  count stored. A window whose bars span far more calendar days than a gap-free history would is
  also unavailable, because a bar count would hide the gap.
- **No substituted price basis.** A screen reads `AsTraded` (bars declared `Raw`) or `Adjusted`
  (bars declared `FullyAdjusted`). Bars of another or an undeclared basis leave the price metrics
  unavailable. Price levels (`LastClose`, `TrailingDividendYield`, `EarningsYield`) are refused on adjusted bars:
  their levels were set by corporate actions after the screen date.
- **No currency conversion.** Currency-denominated thresholds name a currency. A candidate in
  another or an unknown currency has no value for that criterion.
- **No chosen provider.** When an instrument's bars come from more than one source, the screen
  does not pick one: the candidate has no data until the user names a `barSource`. Sessions a
  source stored more than once are read at their latest record and counted as revised.
- **Stale prices are unknown.** A latest bar more than `staleAfterDays` before the screen date
  leaves every metric unavailable.
- **Missing is never zero.** An unavailable metric makes its criterion `Unknown`. The
  `missingData` policy decides what that does: `Exclude` keeps the candidate off the shortlist as
  `Incomplete`; `KeepAsUnverified` shortlists it, marked so. Either way a candidate missing a
  ranked value is listed as unranked, with which value is missing, rather than scored as zero.
  A distribution history with no entry in the year is unknown, not a zero yield.

## Reported facts

A `ReportedFact` criterion or ranking term carries a `fact`: `{ concept, unit, period, taxonomy,
maxPeriodAgeDays }`, for example `{ "concept": "NetIncomeLoss", "unit": "USD", "period": "Annual" }`.
`period` is `Annual` (a 350–380 day duration, which covers 52/53-week years), `Quarterly` (80–100
days) or `Instant` (a balance at one date). `taxonomy` is `us-gaap` (default), `ifrs-full` or
`dei`. The threshold is in the reported unit; nothing is converted.

How a value is reached (`StrategyBuilderReportedFactSource`, then
`EdgarFundamentalSelection.SelectLatest`):

1. The candidate's Security Master id (never its ticker) → its issuer in the entity master **as
   of the screen date** (ADR-033) → the issuer's CIK.
2. The CIK's retained facts → their content-addressed research dataset. Facts never frozen as a
   research dataset (historical filing coverage not verified) are not read.
3. Among facts of exactly that taxonomy, concept and unit with the requested period shape and a
   filing date **before** the screen date, the latest period end is chosen. The filing day itself
   is excluded, because exact public release time is not asserted.
4. That exact period is selected under `EdgarFundamentalSelection.Select`'s rules: incomplete
   filing evidence, conflicting values on the latest filing date, or a non-numeric value make the
   value unavailable. An earlier period is **never** substituted for a later one whose evidence
   is incomplete.
5. A period that ended more than `maxPeriodAgeDays` before the screen date (456 for annual, 200
   otherwise, when omitted) is stale and unavailable.

A store that cannot be read for one candidate (an unreadable issuer link or EDGAR file, or a
research dataset that fails its identity check) leaves that candidate's reported-fact terms
unavailable with a `Could not read ...` reason; the rest of the screen is still returned.

Each value carries `reported` evidence (CIK, dataset id, form, accession, filing date, period)
and a `basis` sentence; each criterion result carries the same sentence as `evidence`. When a
saved screen's rerun moves a candidate because of a new filing (for example a 10-K/A restating
income), the membership change names the filing now read and the one read before. A frozen
population keeps the value and filing that selected it.

Limits stated with every result that uses a reported fact: facts belong to the issuer (by CIK),
not a share class, so two classes of one issuer show the same facts and per-share facts may
describe another class; and values are as reported, in the reported unit.

## Growth, ratios and earnings yield

All three start from the reported fact above, so its issuer link, filing-date admission, staleness
and refusal rules apply first. Each value carries `inputs` (every amount used, its unit, date and
filing) and a `basis` sentence with the arithmetic; a saved screen's membership change quotes both.
An input that cannot be matched leaves the metric unavailable with the reason.

**`ReportedGrowth`** compares with the period of the same shape that ended 350 to 380 days earlier
(`EdgarFundamentalSelection.SelectYearEarlier`).

- The year-earlier value is the one most recently filed before the screen date, so a prior year
  restated in a later filing is read as restated. The basis then gives the value first filed.
- A zero or negative base has no growth. A missing year is not skipped.
- Per-share and share-count amounts must come from one filing, because a split between two filings
  would put them on different share bases. Other amounts may come from two filings; the basis says so.

**`ReportedRatio`** divides `fact` by `fact.denominator`, for example a net margin
(`NetIncomeLoss` over `Revenues`) or a return on period-end equity (`NetIncomeLoss` over the
`Instant` balance `StockholdersEquity`).

- Both must be in the same unit. The denominator covers the numerator's exact period, or is the
  balance on its last day. A balance over a flow is refused, and quarterly flows are not annualised.
- A zero, negative or unreported denominator leaves the ratio unavailable. So does a denominator
  already reported for a later period than the numerator: the older ratio is not shown as the latest.

**`EarningsYield`** is negative for a loss. It needs price and earnings to describe the same share:

| Guard | Otherwise |
| --- | --- |
| Annual us-gaap EPS concept, read from a 10-K form | A foreign issuer's listing may be a depositary receipt for another number of shares |
| Recorded as common equity in the Security Master | Issuer EPS is not a preferred share's |
| Every other ticker on the issuer's EDGAR record is identified, and none is common stock | Reported EPS does not say which class it describes |
| EPS currency is the trading currency | Nothing is converted |
| No corporate action, announced or confirmed, between the fiscal year end and the screen date, other than cash distributions, renames and consents | A split or similar would put EPS and price on different share bases |
| Latest close no older than `staleAfterDays` | The price is stale |

Two gaps remain, and are stated with the result: a split missing from the Security Master is not
detected, and the EDGAR ingest records every listed equity as `Common`, so an issuer whose only
listed ticker is a preferred share would be read as common. The ticker list is the one current when
the filer record was retrieved, so an issuer that has since delisted has no confirmed class.

## Comparing candidates

`compare` aligns two to eight candidates on common price dates. With `fundamentals` (at most 12
`{ metric, fact }` terms) each series also carries those metrics, read exactly as a screen reads
them, and a warning names any metric whose latest fiscal periods end on different dates. They do not
depend on common price dates. The browser panel sends the fundamental terms of the screen's criteria
and ranking.

## Point in time

- No bar dated after the screen date is read.
- Identity, currency, asset class and issuer are resolved in the Security Master as of the screen
  date, so a reassigned ticker resolves to the security that carried it then. A candidate's
  identity key is its Security Master id, or `ticker:SYMBOL` when none resolves.
- Distributions count from their ex-date.
- Reported facts count from the day after their filing date; the issuer link is read as of the
  screen date.
- Limitation stated with every result: stored bars carry no record of when they became known, so
  a screen as of a past date reads them as stored now, including later revisions.

## Ranking

Each ranking term scores a shortlisted candidate by its percentile among the ranked candidates
(0 worst, 1 best, ties sharing half), times the term's share of the total weight. The score is the
sum; each row lists every term's value, percentile, weight and points.

## Restrictions

Permitted currencies and asset classes, excluded issuers and excluded symbols (for example ones
already held) are checked against Security Master terms. A candidate that breaks one, or whose
term is unknown where a permitted list is given, is flagged and kept off the shortlist. Its
standing against the criteria is unchanged, and nothing is traded or changed in any portfolio.

## Saved screens

A saved screen keeps its criteria without a date; each run chooses its own. Every run records the
shortlist and each candidate's criterion outcomes, and the next run explains every candidate that
joined or left: the criterion whose outcome changed with its values before and after, a restriction
that now applies, or a symbol that now names a different security. A previously shortlisted
candidate that cannot be read this time is reported as unresolved and keeps its previous standing.
A cancelled run throws before anything is recorded.

## Monitoring a saved screen

A saved screen can be monitored daily (`POST …/saved-screens/{screenId}/monitor` with
`{"enabled": true}`). The monitor records the caller's tenant and company with the screen, and the
server's hosted service looks for due screens every hour:

- **When and as of what.** A monitored screen is rerun once per UTC day, as of the **previous** UTC
  day, because today's daily bar is not final. It is not due when a complete run as of that date
  (or later) already exists, or when the monitor already tried it today. A screen that fails is
  tried again the next day, not every hour.
- **What is recorded.** Every run, manual or scheduled, is added to the screen's `history`
  (newest first, at most 30): the date, who started it, how many were shortlisted, whether every
  candidate could be read, and which candidates joined, left or could not be read, with the same
  explanations as a manual rerun. A run that produces no result (for example, nothing to screen)
  is recorded with its error and leaves the last shortlist unchanged. A cancelled pass records
  nothing for the screen it was running.
- **Review.** A run awaits review when a candidate joined or left, a previously shortlisted
  candidate could not be read, or the run failed or was incomplete. A first run has nothing to
  compare with and needs none. The operator inbox shows one `DiscoveryMembershipChange` item per
  screen awaiting review to callers with strategy view permission in the same tenant and company;
  it opens Strategy → Strategy Builder → Discovery → Saved screens. Marking reviewed
  (`POST …/saved-screens/{screenId}/review` with the newest run the reviewer saw) clears it; a run
  recorded after that one stays unreviewed.
- **No action is taken.** The monitor screens and records. It never places, stages or authorises
  an order, never changes a portfolio and never changes a frozen population.

A screen is scoped by the tenant and company stored on its monitor; a file whose stored scope does
not match the folder it sits in is not run, so a scheduled run can only be recorded where the
screen was saved.

## Research populations

Freezing re-screens the posted request on the server and stores the shortlist with the effective
request (symbols resolved and sorted, date fixed), its criteria hash, each member's metrics and a
content hash. A population never changes. Freezing is refused when any candidate could not be read
or nothing is shortlisted.

Backtesting a population runs the Strategy Builder universe scan over its members with the posted
definition and backtest settings. A member whose symbol names a different security at the end of
the backtest window than the one selected is left out and reported, never swapped. The response
names the population's content hash.

### Research readiness

`StrategyBuilderPopulationReadiness.CheckAsync` judges, member by member, whether the stored
history supports a research window before anything is backtested. It reads the same stored bars the
screen reads (`StrategyBuilderDiscoveryService.LoadAsync`), up to the window's end, and returns
`Ready`, `Limited` or `NotReady` with coded findings:

| Code | Effect | Meaning |
| --- | --- | --- |
| `IdentityChanged`, `IdentityUnconfirmed` | blocks | The symbol does not name the frozen security on the window's first or last day. |
| `IdentityByTickerOnly` | limits | The member was frozen without a Security Master id. |
| `PriceBasisMismatch` | blocks | The stored bars are not of the asked-for basis. As-traded is the default because backtests replay raw bars; adjusted bars are never counted towards it. |
| `SourceNotChosen`, `SourceMissing` | blocks | Several sources store the member and none was named, or the named one stores nothing. |
| `NoBars`, `NoBarsInWindow`, `Unreadable` | blocks | Nothing usable is stored. `Unreadable` also makes the result incomplete. |
| `StartsLate`, `EndsEarly` | blocks | The first or last bar in the window is more than `EdgeToleranceDays` (7) from its edge. |
| `InsufficientWarmup` | blocks | Fewer than `WarmupBars` bars precede the window. |
| `LongGap` | limits | Consecutive bars are more than `MaxGapDays` (10) calendar days apart. |
| `LowSessionCoverage` | limits | The member has bars on less than `MinSessionCoverage` (95%) of the reference sessions. |
| `RevisedSessions` | note | Sessions were stored more than once; the latest record is read. |

Reference sessions are the dates in the window on which any member has a usable bar; coverage is
not judged when fewer than two members have one. This is a proxy, not an exchange calendar, and the
result says so. A window that starts on or before the population's selection date is flagged as
re-testing the period that chose the members. A window ending after today is refused. Cancellation
throws; no partial result is returned.

`StrategyBuilderPopulationScanRequest.ExcludeNotReady` runs the same check on as-traded bars over
the backtest window (and the backtest's one bar source, when named) before the scan. Not-ready
members are left out with their blocking findings; limited members still run and are named in a
scan warning. The gate refuses to run when any member's bars could not be read, and refuses more
than one bar source. The ordinary scan is unchanged when the flag is not set.

The browser discovery panel offers **Check readiness for the backtest window** on each population,
using the Strategy Builder's backtest settings and an optional warm-up count, and then **Backtest
the N members that are not blocked**. Changing the window, source or warm-up invalidates the report.
Warm-up measures available history only. Replay starts with cold indicators on the first day of the
requested window. Readiness checks the basis of every in-window revision that replay consumes.

### Freezing with a source cross-check

With `crossCheckSources: true` (and optionally two to four `sources`), freezing also runs the
source check below on the same screen and date and keeps each member's standing across sources
with the population (`sourceCheck`). The check is part of the content hash, so it cannot be
replaced later without the hash changing. Populations frozen without a check hash exactly as
before. Freezing with a check is refused, and nothing is stored, when there is only one source to
compare or some candidate could not be read under some source. A member the check did not screen
is recorded as `NotCovered`, never as stable. No source is chosen: a source-dependent member stays
in the population, marked so.

## Does the shortlist depend on the provider?

`source-stability` runs one screen once per source that stores the candidates' bars (two to four;
every stored source when none are listed) and reports each candidate's standing under each. The
screen's own `barSource` is set aside. The universe and date are fixed by a first run with no source
chosen, so every source is screened over the same candidates on the same date. When more than four
sources have stored bars, choose two to four in the workstation and compare the selection.

| Stability | Meaning |
| --- | --- |
| `ShortlistedUnderEverySource` | Two or more sources store it, and it is shortlisted under all of them |
| `ShortlistedUnderNoSource` | Two or more sources store it, and it is shortlisted under none |
| `DependsOnSource` | Shortlisted under some sources and not others |
| `OneSourceOnly` | Only one compared source stores it: not cross-checked, so never called stable |
| `NotCovered` | No compared source stores it up to the screen date |

Each row lists every criterion whose outcome or value differs between the sources that store the
candidate, with each source's value, and any difference in rank. A value difference that leaves
the outcome unchanged is still shown, marked as such. Meridian never chooses a source: a
source-dependent candidate is shown with both readings. A cancelled check throws; a check where
some candidate could not be read under some source is marked incomplete.

## Relating candidates to current holdings

`portfolio-context` relates screened candidates to the current positions the caller is authorized
to see. It needs trade-read permission on top of strategy view, and reads holdings through the
same account-scoped filter as the portfolio exposure view (`/api/portfolio/exposure`).

- **Matched by security, not ticker.** Candidates resolve as of the screen date, holdings as of
  today, and a holding counts toward a candidate only when both resolve to the same Security
  Master security. A held ticker that now names a different security is reported in the notes and
  not counted. Where either side has no Security Master identity, a ticker match is shown as
  `TickerOnly`.
- **Exposure** uses each authorized contribution’s quantity, cost basis and contract multiplier.
  Monetary totals, shares and issuer-limit comparisons require the same recorded cost-basis currency
  on every nonzero amount. Mixed or missing denominations leave these figures unavailable. Existing
  position contributions without that evidence still support position matching and quantity checks.
  The security’s trading currency does not establish the account’s cost-basis currency.
- **Issuer exposure** sums holdings with the same issuer name recorded in the Security Master,
  the candidate included. When any holding has no recorded issuer the share is left unavailable,
  not understated.
- **Flags** are optional: an issuer limit (share of gross) and "already held". An unknown issuer
  under a limit is flagged as unconfirmed, like an unknown currency under a permitted-currency
  restriction. Flags are informational: nothing is ordered, staged, reserved or changed.
- Holdings are current, not as of the screen date; every result says so.

## Routes and permissions

| Route | Method | Permission |
| --- | --- | --- |
| `/api/workstation/strategy/builder/discovery/screen` | POST | view or manage strategies (non-mutating) |
| `/api/workstation/strategy/builder/discovery/compare` | POST | view or manage strategies (non-mutating) |
| `/api/workstation/strategy/builder/discovery/source-stability` | POST | view or manage strategies (non-mutating) |
| `/api/workstation/strategy/builder/discovery/portfolio-context` | POST | view or manage strategies, and view trades (non-mutating, account-scoped) |
| `/api/workstation/strategy/builder/discovery/saved-screens` | GET / POST | view or manage / manage |
| `/api/workstation/strategy/builder/discovery/saved-screens/{screenId}` | DELETE | manage |
| `/api/workstation/strategy/builder/discovery/saved-screens/{screenId}/run?asOf=` | POST | manage |
| `/api/workstation/strategy/builder/discovery/saved-screens/{screenId}/monitor` | POST | manage |
| `/api/workstation/strategy/builder/discovery/saved-screens/{screenId}/review` | POST | manage |
| `/api/workstation/strategy/builder/discovery/populations` | GET / POST | view or manage / manage |
| `/api/workstation/strategy/builder/discovery/populations/{populationId}` | GET | view or manage |
| `/api/workstation/strategy/builder/discovery/populations/{populationId}/readiness` | POST | view or manage (non-mutating) |
| `/api/workstation/strategy/builder/discovery/populations/{populationId}/scan` | POST | manage |

Saved screens and populations are stored as JSON under
`{dataRoot}/strategies/builder/discovery/{screens|populations}/{tenant-company}/`, written with
`AtomicFileWriter`, and are scoped to the caller's tenant and company.

## Not yet covered

- An earnings yield for issuers with several common share classes, depositary receipts, or a split
  since the fiscal year end, and other valuation multiples such as book to price: they need
  class-level facts and share counts on a known share basis.
- Reported facts from IFRS filers' foreign-currency units compared with USD thresholds: no
  conversion is made.

- WPF parity for the discovery panel (`W8-WPF-PARITY-001`). The WPF inbox lists discovery items
  and routes them to the Strategy workspace, but has no discovery panel yet.
- Monitoring schedules other than daily, and notifications outside the operator inbox.
- Holdings as of a past screen date: portfolio context reads current positions only.
- Holdings joined into the screen itself as a restriction: the context is a separate read today.
- Fixed-income and fund candidates in one cross-asset comparison: bonds stay in the bond
  workflow's contractual screen.

## Receipt-bound economic research integration (Batch N)

Frozen populations can be backtested with a composed definition containing an immutable economic
series binding. The server verifies the population content hash and scope and uses the same
receipt admission and universe qualification services as direct strategy scans. Incomplete economic
coverage does not produce a qualifying rank. An economic-qualified scan must begin strictly after
the retained screen date. An ordinary retrospective scan is labeled as such; the retained screen's
limitations travel with its result. Copying symbols into an ordinary universe is not a retained
population replay. Historical stored market bars still do not establish original knowledge-time
availability, and a complete research scan grants no trading authority.
