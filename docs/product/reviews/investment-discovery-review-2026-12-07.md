# Investment discovery review (2026-12-07)

Reviewed baseline: `origin/main` at `9bf99bfbb4401b36131a8e195987dc3b3b24617d`.
Question: how far can Meridian help a researcher discover, screen, compare and organise candidate
investments before strategy development, using only information it actually holds?

The batch this review selected is documented in
[Strategy builder discovery](../../engineering/strategy-builder-discovery.md).

## What Meridian actually holds

| Information | Where | Coverage and meaning | Screenable? |
| --- | --- | --- | --- |
| Daily bars (OHLCV) with declared price basis and source | `HistoricalBar` (`PriceBasis`, `Source`, `SequenceNumber`) stored as JSONL under the data root; read by `JsonlReplayer` | Whatever was backfilled or imported. Basis may be `Unknown` for legacy data. No knowledge time per bar. | Yes: returns, risk, liquidity, levels |
| Security Master identity and classification | `ISecurityMasterQueryService.GetByIdentifierAsync(..., asOfUtc)`, via `StrategyBuilderReferenceService` | Ticker resolution as of a date; asset class, currency, issuer, exchange | Identity, restrictions |
| Confirmed corporate actions and distributions | `StrategyBuilderInstrumentCard.Distributions` | Dated by ex-date | Trailing dividend yield |
| Preferred / convertible terms, trading parameters, rating | `StrategyBuilderReferenceService` | Current terms only: no history | Not in a point-in-time screen |
| Bond contractual terms, ratings | `BondScreeningService`, `BondScreeningDtos` | Retained reference terms with knowledge-time caveats | Already screened in the bond workflow |
| Option chains | `OptionScreeningService` | Live chain snapshots | Already screened in the covered-call workflow |
| Reported fundamentals (earnings, multiples) | — | Not held | No: not offered |
| Strategy scans | `StrategyBuilderScanService` (universe, signal, pair statistics), `StrategyBuilderSavedScanStore` | Definition-driven backtests over stored bars | Downstream research consumer |

Before this batch there was no way to filter stored instruments on their own characteristics:
every scan required a strategy definition and ran a backtest per candidate, and saved scans
tracked signals, not eligibility.

## Opportunity portfolio

| # | Opportunity | User and question | Evidence today | Smallest useful step | Effort | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | Typed metric screen over stored bars | Researcher: which stored instruments meet my return, risk and liquidity bounds as of a date? | Bars, basis, source on every `HistoricalBar` | Typed criteria, point-in-time reads | M | **Selected** |
| 2 | Explicit missing-data policy | Researcher: what happens to a candidate I cannot evaluate? | None | `Exclude` / `KeepAsUnverified` | S | **Selected** (part of 1) |
| 3 | Explained, user-weighted ranking | Researcher: why is this candidate first? | None | Percentile × weight contributions | S | **Selected** |
| 4 | Saved screens with explained membership change | Researcher: what newly qualifies, and why did something drop out? | Saved-scan store pattern | Persist outcomes; diff by identity | M | **Selected** |
| 5 | Frozen research populations | Researcher: keep the exact candidates and criteria my research used | None | Immutable, hashed shortlist | S | **Selected** |
| 6 | Population → universe-scan hand-off with identity check | Researcher: backtest my shortlist without a reassigned ticker sneaking in | Universe scan exists | Scan route keyed by population | S | **Selected** |
| 7 | Side-by-side comparison on common dates | Researcher: how do these candidates compare over the same dates? | None | Rebased growth, common-date metrics | S | **Selected** |
| 8 | Portfolio restrictions flagged on candidates | PM: which candidates would my mandate exclude? | Security Master currency, asset class, issuer | Typed restrictions, informational | S | **Selected** (typed, not live holdings) |
| 9 | Live-holdings-aware discovery | PM: does this add to an issuer I already hold? | Portfolio read models exist, not joined to Security Master ids here | Join holdings by security id | M | Next batch |
| 10 | Scheduled saved-screen reruns with notifications | Researcher: tell me when membership changes | Scheduling infrastructure exists | Schedule + inbox item | M | Next batch |
| 11 | Cross-provider candidate stability | Researcher: does the shortlist depend on which provider I read? | Provider sensitivity study, multi-source bars | Screen once per source, report members that differ | S | Next batch |
| 12 | WPF discovery parity | Desktop operator | Shared contracts in place | Desktop view model over the same routes | M | Next batch (`W8-WPF-PARITY-001`) |
| 13 | Fixed-income candidates in the comparison | Credit researcher | Bond screen and analytics exist | Compare yield-to-maturity and duration across bonds only | M | Later; must not share an axis with equity returns |
| 14 | Financing-adjusted screen (yield less funding cost) | Carry researcher | Reference rates exist, preferred dividend rates are current-only | Needs point-in-time terms | M | Rejected for now: terms have no history |
| 15 | Fundamental screens (P/E, margins) | Equity researcher | No data | — | — | Rejected: data not held |
| 16 | Relative-value pair discovery | Pairs researcher | `PairStatisticsAsync` exists | Feed a population into pair statistics | S | Later: simpler alternative already exists |
| 17 | Research-readiness assessment of a population | Researcher | Evidence readiness review exists per definition | Coverage and staleness score per member | S | Later |
| 18 | Free-form screening expressions | Power user | Strategy expression engine | — | — | Rejected: typed criteria cover the need without arbitrary evaluation |
| 19 | Watchlist intelligence on `Watchlist` collections | Operator | `WatchlistService` (subscription-oriented) | Screen a watchlist's symbols | S | Later: universe can be pasted today |

### Ranked priorities

1. Typed point-in-time screen with explicit missing-data, basis, source and currency rules (1, 2).
   *Simpler alternative considered:* a signal scan with a one-series definition. Rejected: it
   runs a backtest per candidate, hides basis and source choices, and has no criteria outcomes.
2. Saved screens explaining membership change (4). *Alternative:* re-run and eyeball. Rejected:
   the change and its cause are exactly what a researcher needs to see.
3. Frozen populations feeding the universe scan, with identity checks (5, 6). *Alternative:*
   copy symbols into the scan. Kept as a convenience, but it cannot prove what was selected or
   catch a reassigned ticker.
4. Explained ranking (3). *Alternative:* sort by one column. Kept implicitly (one term), with
   transparent weights for more.
5. Comparison on common dates (7). *Alternative:* separate backtests. Rejected: different histories
   would be compared over different windows.
6. Restrictions (8), typed until holdings can be joined by security id (9).

## Acceptance scenarios and where they are tested

| Scenario | Test |
| --- | --- |
| Several criteria → independently expected candidates | `Screen_ShortlistsTheIndependentlyExpectedCandidates_AndExplainsTheRanking` |
| Missing metric stays unavailable under an explicit policy | `Screen_LeavesAMissingMetricUnavailable_AndAppliesTheStatedPolicy` |
| Two securities sharing a ticker stay distinct | `SavedScreen_TellsTwoSecuritiesThatShareATickerApart`, journey step 4 |
| Historical screen reads nothing after its date | `Screen_AsOfAPastDate_ReadsNothingAfterIt` |
| Raw prices never stand in for adjusted | `Screen_NeverSubstitutesAnotherPriceBasis` |
| Saved screen survives a restart | `SavedScreen_SurvivesARestart_AndExplainsWhyARevisedObservationChangedTheShortlist` |
| Revised provider observation explains a membership change | same test |
| Population stays reproducible after later data changes | `Journey_ScreenCompareFreezeAndBacktestAPopulation_StaysReproducible` |
| Restricted candidate flagged without any action | `Screen_FlagsACandidateThatBreaksARestriction_WithoutActingOnIt` |
| Cancellation cannot yield a complete-looking result | `Screen_WhenCancelled_ReturnsNoResultAtAll`; freezing refuses incomplete results |
| Conflicting providers are not chosen between | `Screen_DoesNotChooseBetweenConflictingSources_UntilTheUserDoes` |
| End to end: screen → compare → freeze → backtest | `Journey_ScreenCompareFreezeAndBacktestAPopulation_StaysReproducible` |

## Recommended next batch

Live-holdings-aware restrictions joined by Security Master id (9), cross-provider shortlist
stability (11), scheduled reruns that raise an inbox item on membership change (10), and WPF
parity for the discovery panel (12).
