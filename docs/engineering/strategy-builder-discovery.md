# Strategy builder discovery

Discovery turns the daily bars Meridian already stores, and what the Security Master records about
each instrument, into research candidates. A researcher screens a universe on typed criteria as of
a date, ranks the shortlist with every term's contribution shown, compares candidates side by side,
keeps a screen to rerun, and freezes a shortlist as a research population that the Strategy
Builder's universe scan can backtest. It is research only: nothing here places, stages or authorises
an order, and a ranking is an analytical ordering, not an investment recommendation.

- Service: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryService.cs`
- Calculations: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryMetrics.cs`
- Saved screens and populations: `src/Meridian.Backtesting/StrategyBuilder/StrategyBuilderDiscoveryStore.cs`
- Routes: `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.StrategyBuilderDiscovery.cs`
- Browser panel: `src/Meridian.Ui/dashboard/src/screens/strategy-builder-discovery.tsx` (Strategy → Strategy Builder → Discovery)
- Tests: `tests/Meridian.Tests/Ui/StrategyBuilderDiscoveryEndpointsTests.cs`,
  `tests/Meridian.Backtesting.Tests/StrategyBuilder/StrategyBuilderDiscoveryMetricsTests.cs`,
  `src/Meridian.Ui/dashboard/src/screens/strategy-builder-discovery.test.tsx`

## Metrics

Every metric except the dividend yield is **calculated** by Meridian from stored daily bars. None
is a reported fundamental: Meridian holds no earnings, valuation multiples or similar data to
screen equities on, so the screen does not offer them. Bonds are screened on their contractual
terms in the bond workflow (`BondScreeningService`), not here.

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

Rules that keep unlike things from being compared:

- **No shorter windows.** A metric needs its full window; fewer bars make it unavailable with the
  count stored. A window whose bars span far more calendar days than a gap-free history would is
  also unavailable, because a bar count would hide the gap.
- **No substituted price basis.** A screen reads `AsTraded` (bars declared `Raw`) or `Adjusted`
  (bars declared `FullyAdjusted`). Bars of another or an undeclared basis leave the price metrics
  unavailable. Price levels (`LastClose`, `TrailingDividendYield`) are refused on adjusted bars:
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

## Point in time

- No bar dated after the screen date is read.
- Identity, currency, asset class and issuer are resolved in the Security Master as of the screen
  date, so a reassigned ticker resolves to the security that carried it then. A candidate's
  identity key is its Security Master id, or `ticker:SYMBOL` when none resolves.
- Distributions count from their ex-date.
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

## Research populations

Freezing re-screens the posted request on the server and stores the shortlist with the effective
request (symbols resolved and sorted, date fixed), its criteria hash, each member's metrics and a
content hash. A population never changes. Freezing is refused when any candidate could not be read
or nothing is shortlisted.

Backtesting a population runs the Strategy Builder universe scan over its members with the posted
definition and backtest settings. A member whose symbol names a different security at the end of
the backtest window than the one selected is left out and reported, never swapped. The response
names the population's content hash.

## Routes and permissions

| Route | Method | Permission |
| --- | --- | --- |
| `/api/workstation/strategy/builder/discovery/screen` | POST | view or manage strategies (non-mutating) |
| `/api/workstation/strategy/builder/discovery/compare` | POST | view or manage strategies (non-mutating) |
| `/api/workstation/strategy/builder/discovery/saved-screens` | GET / POST | view or manage / manage |
| `/api/workstation/strategy/builder/discovery/saved-screens/{screenId}` | DELETE | manage |
| `/api/workstation/strategy/builder/discovery/saved-screens/{screenId}/run?asOf=` | POST | manage |
| `/api/workstation/strategy/builder/discovery/populations` | GET / POST | view or manage / manage |
| `/api/workstation/strategy/builder/discovery/populations/{populationId}` | GET | view or manage |
| `/api/workstation/strategy/builder/discovery/populations/{populationId}/scan` | POST | manage |

Saved screens and populations are stored as JSON under
`{dataRoot}/strategies/builder/discovery/{screens|populations}/{tenant-company}/`, written with
`AtomicFileWriter`, and are scoped to the caller's tenant and company.

## Not yet covered

- WPF parity for the discovery panel (`W8-WPF-PARITY-001`).
- Portfolio-aware screening against live holdings and exposure: restrictions are typed in today.
- Scheduled reruns of saved screens; reruns are on demand.
- Fixed-income and fund candidates in one cross-asset comparison: bonds stay in the bond
  workflow's contractual screen.
