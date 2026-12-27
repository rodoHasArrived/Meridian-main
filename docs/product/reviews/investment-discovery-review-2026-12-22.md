# Investment discovery review: growth, margins and earnings yield (2026-12-22)

Reviewed baseline: `origin/main` at `d762cf7e969cba628bbc57b4d12ae2ede56e20ee`. This review extends
the [2026-12-16](investment-discovery-review-2026-12-16.md) and
[2026-12-17](investment-discovery-review-2026-12-17.md) reviews; their evidence tables are not
repeated. Behaviour is specified in
[Strategy builder discovery](../../engineering/strategy-builder-discovery.md#growth-ratios-and-earnings-yield).

The opportunities are engineering judgments, not evidence of customer demand. Of the open PRs
inspected for overlap, none changes the discovery service, routes or panel; #4466 and #4544 change
other Strategy Builder files.

Question: a researcher can screen on one reported amount. Can they ask whether a business is
growing, profitable for its size, and what its earnings cost, without unlike numbers being combined?

## What the baseline can and cannot support

| Pass | Finding |
| --- | --- |
| A Universe | Symbols with stored bars, resolved in the Security Master as of the date. Not a historical investable universe. |
| B Fundamentals | One reported EDGAR fact per term. No growth, ratio or valuation, although `EdgarFundamentalSelection` can select any exact period. |
| C Quantitative | Eight price and liquidity metrics with full-window and price-basis rules. Sufficient. |
| D Fixed income | Separate contractual screen (`BondScreeningService`). No common axis with equities. |
| E Rules | Typed, bounded criteria; saved screens. Sufficient. |
| F Comparison | Prices only: candidates chosen on fundamentals could not be compared on them. |
| G Ranking | Percentile contributions; missing values unranked. Accepts new metrics unchanged. |
| H Monitoring | Daily rerun, explained changes, inbox review. Accepts new metrics unchanged. |
| I Portfolio | Separate current-holdings context. Informational. |
| J Evidence | Filing evidence and source stability. |
| K Handoff | Frozen populations, readiness, population backtest. |
| L New | Joining reported facts with prices and corporate actions had no owner. |

## Opportunity portfolio

| # | User and question | Smallest useful step; owner | Data and limits | Effort | Verdict |
| --- | --- | --- | --- | --- | --- |
| 1 | Growth researcher: did revenue grow? | Year-earlier selection and growth; EDGAR selection and discovery service | Restated prior years; negative bases | S | **Selected** |
| 2 | Quality researcher: what margin or return on equity? | Ratio of two named facts; discovery service | Same period and unit; filers tag revenue differently | S | **Selected** |
| 3 | Value researcher: what do earnings cost? | Guarded earnings yield; discovery service | Share class, currency, splits, receipts | M | **Selected** |
| 4 | Any researcher: how do the finalists differ on what selected them? | Fundamentals in the comparison; discovery service | Fiscal periods differ | S | **Selected** |
| 5 | Desktop researcher: same journey in WPF? | Panel over the shared routes | Needs Windows validation | M | Next |
| 6 | Value researcher: book to price? | Equity over shares outstanding times price | Share count date and class | M | Next, after 3 |
| 7 | Data steward: which candidates lack a frozen dataset? | Count missing-value reasons per screen; discovery service | Not market-wide coverage | S | Next |
| 8 | PM: exclude issuers already over a limit while screening? | Join current holdings as a restriction; portfolio context | Holdings are current only; trade permission | M | Later |
| 9 | Sector researcher: compare within an industry? | SIC filter; EDGAR filer record | SIC is current, not dated | S | Later: needs an as-of rule |
| 10 | Researcher: trailing twelve months? | Sum of four quarters | Fourth quarters are rarely reported | M | Later |
| 11 | Credit analyst: which bond issuers cover their interest? | Reported ratio through a bond's issuer link; bond screen | Issuer link coverage for bonds is unmeasured | M | Later, promising |
| 12 | Rates researcher: yield after financing? | Dated financing terms beside bond yield | No historical financing terms | L | Deferred |
| 13 | AI-assisted research: run a screen from MCP? | Read-only tool | Authorization scope | M | Later |
| 14 | Researcher: "revenue" across tags? | Concept aliases | Silent substitution | M | Rejected |
| 15 | Multi-asset PM: one ranking of bonds and equities? | None | Yields are not alike | M | Rejected |
| 16 | Researcher: write screens as code? | None | Arbitrary execution | L | Rejected |

## Ranked priorities and the simpler alternative

1. **Earnings yield (3).** *Simpler:* divide the latest EPS by the close. Rejected: wrong after a
   split, for a second share class and for depositary receipts, with nothing to show it.
2. **Growth (1).** *Simpler:* compare the two latest facts. Rejected: a gap year or a changed
   fiscal year would pass as one year's growth.
3. **Ratios (2).** *Simpler:* a fixed "net margin" metric. Rejected: it would have to pick a revenue
   concept for the filer.
4. **Fundamental comparison (4).** *Simpler:* read values from the screen table. Rejected: it cannot
   show that fiscal periods differ.
5. **WPF parity (5).** *Simpler:* leave it browser-only. Rejected, but it needs a Windows host.
6. **Coverage summary (7).** *Simpler:* read each row's reason. Adequate for short screens.

## Delivered

Items 1 to 4 across the service, routes, saved screens, monitoring, populations and browser panel.
Requests without a denominator serialise as before, so existing criteria hashes hold.

## Acceptance scenarios

Tests are in `StrategyBuilderDiscoveryReportedFactEndpointsTests` (its `.Calculated.cs` part unless
marked) with synthetic filings and hand-worked values.

| Scenario | Test |
| --- | --- |
| 1 Several criteria, expected candidates | `Screen_OnGrowthMarginReturnOnEquityAndEarningsYield_...` |
| 2 Missing metric stays unavailable | same; `Ratio_WithAZeroMissingOrNewerDenominator_IsUnavailable` |
| 3 Shared ticker | `Screen_TellsTwoSecuritiesSharingATickerApart_...` (existing) |
| 4 Nothing filed later is read | `CalculatedFundamentals_AsOfThe10KFilingDay_DoNotReadThatFiling` |
| 5 Price basis not substituted | `EarningsYield_OnAdjustedPrices_IsRefusedByScreenAndComparison` |
| 6, 7, 8 Restart, explained change, reproducible population | `Journey_ScreenCompareFreezeRestateAndBacktest_...` |
| 9 Portfolio restriction | `StrategyBuilderDiscoveryEndpointsTests` (existing) |
| 10 Cancellation | `Screen_WhenCancelled_ReturnsNoPartialResult` (existing) |

The journey test runs screen, comparison, saved run, freeze, restart, restatement and population
backtest through the HTTP routes. Synthetic filings do not show how many real issuers pass the
guards; that is unmeasured.

## Recommended next batch

WPF discovery parity (5) on a Windows host, with the coverage summary (7) so a researcher can see
how many candidates the guards leave out.
