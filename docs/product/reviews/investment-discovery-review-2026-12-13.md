# Investment discovery review: research readiness (2026-12-13)

Reviewed baseline: `origin/main` at `518d72c6`. Earlier reviews:
[2026-12-07](investment-discovery-review-2026-12-07.md),
[2026-12-08](investment-discovery-review-2026-12-08.md) and, for bonds,
[2026-12-10](bond-opportunity-origination-2026-12-10.md). Open overlap:
[#4175](https://github.com/rodoHasArrived/Meridian-main/pull/4175) (daily monitoring of saved
screens, inbox review, source cross-check at freeze), which touches the same discovery files.
Behaviour and contracts are in [Strategy builder discovery](../../engineering/strategy-builder-discovery.md).

Question: a researcher can screen, compare, freeze and backtest a shortlist. When they move from a
frozen population into a backtest, can they tell which members' stored history actually supports
the window they chose, and keep the others out of the comparison?

## What Meridian holds, and what it does not

| Information | Where | Financial meaning and limits |
| --- | --- | --- |
| Daily bars with declared price basis and source | `HistoricalBar` JSONL under `{dataRoot}/{symbol}/HistoricalBar`; read by `StrategyBuilderDiscoveryService.LoadAsync` | As-traded or adjusted closes and volume per source. No record of when a bar became known. |
| Calculated screen metrics | `StrategyBuilderDiscoveryMetrics` | Return, volatility, drawdown, distance from high, median dollar volume, traded-day share, last close. All calculated, none reported. |
| Confirmed distributions | Security Master, via `StrategyBuilderReferenceService` | Trailing dividend yield from ex-dates. |
| Canonical identity and classification as of a date | Security Master (`ResolveAsync`) | Ticker reassignment is visible; the population freezes the Security Master id. |
| Bond contractual terms and analytics | `BondScreeningService`, `BondAnalyticsService` | Contractual screen and YTM/duration from a retained clean price. Kept in the bond workflow. |
| Financial fundamentals | none | Not held, so not offered. |
| Backtest replay basis | `BacktestEngine` | Corporate-action accounting requires `PriceBasis.Raw` bars; mixed bases throw. |

The frozen population records the screen, its date and each member's metrics. The population
scan (`ScanStrategyBuilderPopulation`) checks only that each member's symbol still names the frozen
security on the window's last day. Nothing checked whether a member had as-traded bars across the
window, enough history before it for indicators, or a stored history that stops early. A member
whose history ends partway through was backtested over the shorter period and ranked beside the
others as if comparable.

## Opportunity portfolio

| # | Opportunity | User and question | Evidence | Smallest useful step | Effort | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | Per-member research readiness for a window | Researcher: which members can I backtest over this window? | `LoadAsync`, population members, `ResolveAsync` | Coded findings per member against From/To and warm-up | S | **Selected** |
| 2 | Readiness-gated population backtest | Researcher: backtest only members whose history supports the window | Population scan, exclusions list | Opt-in flag that leaves not-ready members out with reasons | S | **Selected** |
| 3 | Browser readiness panel and gated backtest | Researcher in the workstation | Discovery populations section | Check button, member table, backtest-not-blocked button | S | **Selected** |
| 4 | Out-of-sample warning on readiness | Researcher: am I re-testing the selection period? | Population `Screen.AsOf` | Warning when the window starts on or before it | XS | **Selected** (part of 1) |
| 5 | WPF discovery parity | Desktop operator | Shared routes | View model over the same routes | M | Next: needs Windows validation |
| 6 | Exchange-calendar coverage | Researcher | `TradingCalendar` lives in `Meridian.Platform`, not referenced by Backtesting | Inject a session calendar seam | M | Later: the member-union proxy is stated as a limitation |
| 7 | Corporate-action awareness in readiness | Researcher using as-traded bars | Security Master corporate actions | Flag splits inside the window | S | Later: backtests already apply Security Master actions |
| 8 | Readiness kept with the population | Researcher proving a run was checked | Content hash | Bind a check to the hash | S | Later: readiness depends on the window, which a population does not fix |
| 9 | Bond quote and terms readiness | Fixed-income researcher | `BondScreeningService`, calculation blockers | Explicit price/terms preflight | M | Next (bond lane, 2026-12-10 review O04) |
| 10 | Two-source bond rating conflict explanation | Fixed-income researcher | Retained rating sources | Show both where both qualify | M | Next (bond lane, O05) |
| 11 | Financing-adjusted carry screen | Carry researcher | Reference rates; current-only funding terms | — | M | Rejected: no point-in-time funding terms |
| 12 | Cross-asset bond and equity ranking | Multi-asset PM | Two separate workflows | — | M | Rejected: no financially compatible common axis |
| 13 | Fill gaps or extend short histories | Researcher | — | Interpolate or splice another source | S | Rejected: invents prices; the check reports the gap instead |
| 14 | Auto-pick the source with the most coverage | Researcher | Source survey | — | S | Rejected: chooses a provider for the user; one source must be named |
| 15 | Read adjusted bars when as-traded are missing | Researcher | Both bases stored | — | S | Rejected: a raw-price requirement is never met with adjusted prices |
| 16 | MCP read tools for discovery | AI-assisted research | `Meridian.Mcp` has no discovery tools | Read-only screen and readiness tools | M | Later: browser workflow first |
| 17 | Fundamental screens | Equity researcher | No data | — | — | Rejected: not held |

### Ranked priorities

1. **Readiness check (1, 4).** *Simpler alternative:* read the data-quality block on each screen
   row. Rejected: that block is as of the selection date, not over the later backtest window, and
   does not consider warm-up or identity at the window's start.
2. **Gated backtest (2).** *Simpler alternative:* the researcher reads the readiness table and
   removes members by hand in a universe scan. Rejected as the only path: the universe scan loses
   the population's content hash, and hand edits are not recorded with the result. The gate leaves
   members out in the same `Excluded` list the identity check already uses.
3. **Browser panel (3).** *Simpler alternative:* API only. Rejected: the discovery workflow is a
   browser workflow and the hand-off has to be discoverable there.
4. WPF parity (5) and the bond readiness lane (9, 10): next batches.

## Acceptance scenarios and where they are tested

Tests in `tests/Meridian.Tests/Ui/StrategyBuilderPopulationReadinessEndpointsTests.cs` write
synthetic weekday bars; every expected count and date is derived from the written sessions.

| Scenario | Test |
| --- | --- |
| Full, gapped, early-ending and ticker-reassigned members get independently expected verdicts and reasons | `Readiness_JudgesEachMemberAgainstTheWindow_WithTheReasonsBehindIt` |
| Two securities sharing a ticker stay distinguishable: the reassigned one is not ready, not swapped | same test (`XYZ`, `IdentityChanged`) |
| Warm-up shortfall is reported with the stored count | same test (41 bars stored, 50 required) |
| A window overlapping the selection date is flagged | same test |
| Adjusted bars are never counted towards an as-traded requirement | `Readiness_NeverReadsAdjustedBarsInPlaceOfTheAsTradedBarsABacktestReplays` |
| No source is chosen for the researcher; a missing named source is reported | `Readiness_DoesNotPickBetweenSources_UntilTheResearcherNamesOne` |
| Backwards and future windows are refused; viewers may check; other tenants get 404 | `Readiness_RefusesWindowsItCannotJudge_AndStaysInTheTenant_ButIsAReadForViewers` |
| Cancellation returns no result | `Readiness_WhenCancelled_ReturnsNoResultAtAll` |
| End to end: freeze, check, backtest only members not blocked; population unchanged | `Journey_FreezeCheckAndBacktestOnlyReadyMembers_LeavesTheOthersOutWithReasons` |
| When no member is ready nothing runs and the reasons are returned | `GatedBacktest_WhenNoMemberIsReady_RunsNothing_AndSaysWhy` |
| Browser: request sent with window, warm-up and source; verdicts and reasons shown; gated backtest; axe | `strategy-builder-population-readiness.test.tsx` |
| Browser: an incomplete check cannot start a backtest | same file |

The earlier scenarios (expected candidates, missing metrics, point-in-time reads, saved screens
after restart, changed provider observations, reproducible populations, portfolio restrictions)
are unchanged and still covered by the 2026-12-07 and 2026-12-08 tests.

## Recommended next batch

WPF discovery parity over the shared routes, including readiness; then the bond lane's quote and
terms readiness (O04 in the 2026-12-10 review), reusing the same `Ready`/`Limited`/`NotReady`
vocabulary where the financial meaning matches.
