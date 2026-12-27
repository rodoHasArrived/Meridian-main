# Investment discovery review, third batch (2026-12-12)

Reviewed baseline: `origin/main` at `3081b491`. The first two batches are merged:
[#4058](https://github.com/rodoHasArrived/Meridian-main/pull/4058) (point-in-time screens, explained
rankings, saved screens, frozen populations) and
[#4083](https://github.com/rodoHasArrived/Meridian-main/pull/4083) (source stability, holdings
context). Earlier reviews: [2026-12-07](investment-discovery-review-2026-12-07.md),
[2026-12-08](investment-discovery-review-2026-12-08.md) and, for bonds,
[2026-12-10](bond-opportunity-origination-2026-12-10.md). Behaviour and contracts are in
[Strategy builder discovery](../../engineering/strategy-builder-discovery.md).

Question: a researcher can now build, check and freeze a shortlist. What stops them relying on
discovery over time rather than once?

## What the evidence shows now

| Information | Where | Bearing on discovery |
| --- | --- | --- |
| Saved screens record a last run and explain joins and leaves | `StrategyBuilderDiscoveryStore.RecordRunAsync` | Only on demand, and only the last run is kept: a change seen once is gone after the next rerun. |
| Server-side schedulers | `ReportingScheduleHostedService`, `ProviderLedgerDailyReconciliationWorker`, `DailyValuationScheduler` | Hosted services with `TimeProvider` are the established pattern. None runs research screens. |
| Operator inbox | `BuildOperatorInboxAsync` in `WorkstationEndpoints.OperatorInbox.cs` | Aggregates items at read time, each gated by its source route's permission. Strategy viewers already receive run-review items there. |
| Source stability | `StrategyBuilderDiscoverySourceStability.CheckAsync` | Shows which candidates depend on the provider, but the result is not kept, so a frozen population cannot show it was cross-checked. |
| Population content hash | `StrategyBuilderDiscoveryStore.CreatePopulationAsync` | Covers the screen and members only. |
| Bonds | `BondScreeningService`, retained bond research (#4121) | Contractual screening and retained bond research live in the bond workflow. Not mixed with equity metrics here. |
| Fundamentals | none | Still not held. Not offered. |

## Opportunity portfolio

| # | Opportunity | User and question | Evidence | Smallest useful step | Effort | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | Daily monitoring of saved screens | Researcher: tell me when my shortlist changes | Saved-screen runs, hosted-service pattern | Hosted pass reruns monitored screens once a day as of the previous day | M | **Selected** |
| 2 | Run history with explanations | Researcher: what changed last week, not just since the last run? | `RecordRunAsync` explanations | Keep the last 30 runs with their joins, leaves and failures | S | **Selected** (part of 1) |
| 3 | Inbox item for unreviewed changes | Researcher, PM: where do I see it without opening the builder? | Operator inbox aggregation | One item per screen awaiting review; mark reviewed | S | **Selected** |
| 4 | Stability kept on a frozen population | Researcher: prove the population was cross-checked | Source stability, content hash | Optional cross-check at freeze, bound into the hash | S | **Selected** |
| 5 | WPF discovery parity | Desktop operator | Shared routes and DTOs | Desktop view model over the same routes | M | Next: needs Windows validation |
| 6 | Research readiness per population member | Researcher: is each member's history adequate for my backtest window? | Data-quality rows | Coverage and staleness per member against a window | S | Next |
| 7 | Monitor alerts outside the inbox (email, chat) | Researcher away from the workstation | Report distribution services | Route inbox items to a channel | M | Later: inbox first, channels need delivery governance |
| 8 | Intraday or weekly schedules | Researcher with a different horizon | Item 1 | Schedule field | S | Later: daily bars make daily the natural rate |
| 9 | Auto-freeze a population on each monitored run | Researcher wanting a time series of populations | Item 1, populations | Freeze on change | S | Rejected: fills the 500-population limit; freezing is a deliberate act |
| 10 | Auto-backtest newly qualifying candidates | Researcher | Population scan | Run scan on change | M | Rejected for now: needs a chosen definition and budget; research stays user-started |
| 11 | Create orders or watchlist entries from a change | Trader | Watchlists, OMS | — | — | Rejected: a shortlist change is research information, not trading authority |
| 12 | Holdings as of the screen date | PM back-testing a mandate | Per-run position snapshots | Read snapshot at or before the date | M | Later: no fund-book snapshot by date |
| 13 | Holdings as a screen restriction | PM | #4083 portfolio context | Feed context into restrictions | S | Later: keep screens independent of trade permissions |
| 14 | Cross-asset comparison of bonds and equities | Multi-asset PM | Bond workflow, equity screen | Shared comparison | M | Rejected: no common, financially compatible axis; each stays in its workflow |
| 15 | Financing-adjusted carry screen | Carry researcher | Reference rates, current-only terms | — | M | Rejected: no point-in-time funding terms |
| 16 | Provider consensus value | Researcher | Source stability | Average sources | S | Rejected: blends providers silently; the stability check shows both instead |
| 17 | Fundamental screens | Equity researcher | No data | — | — | Rejected: not held |
| 18 | Free-form screen expressions | Power user | Typed criteria | — | — | Rejected: typed criteria suffice; no arbitrary code |

### Ranked priorities

1. **Daily monitoring with run history (1, 2).** *Simpler alternative:* rerun by hand each day.
   Rejected as the only path: a researcher has to remember, and the last-run-only record loses a
   change seen once. The monitor runs as of the previous UTC day, so it never reads an unfinished
   daily bar, and tries a failing screen once a day rather than every hour.
2. **Inbox item and review (3).** *Simpler alternative:* a badge in the builder only. Kept both:
   the panel shows the explanations; the inbox brings the researcher to them. The item is gated on
   strategy view permission and tenant and company, like the saved-screen list it summarises.
3. **Cross-check kept with a population (4).** *Simpler alternative:* run the stability check
   before freezing and keep a note. Rejected: a note is not tied to the population's hash and can
   disagree with it. Refusing to freeze when the check is incomplete keeps a recorded check from
   overstating what was checked.
4. WPF parity (5) and member readiness (6): next batch.

## Acceptance scenarios and where they are tested

| Scenario | Test |
| --- | --- |
| A changed provider observation produces an explained change in membership | `MonitoredScreen_RerunsDaily_ExplainsAChangedProviderObservation_AndAwaitsReviewInTheInbox` (FLAT revised to 24 leaves: "met at 0 → not met at -0.04") |
| A saved screen and its monitoring survive a restart | same test: a new store and monitor read the files and run the second pass |
| The monitor screens as of the previous day and runs once a day | same test: two passes on one day, the second not due |
| Inbox shows the change only to the screen's tenant; viewers cannot mark it reviewed | same test |
| Reviewing clears the item; later runs stay unreviewed | same test, and `runsAwaitingReview` in `strategy-builder-discovery.test.tsx` |
| A screen that cannot run is recorded as failed, not as complete, and is not retried the same day | `MonitoredScreen_ThatCannotRun_IsRecordedAsFailed_AttemptedOnceADay_AndAwaitsReview` |
| Cancellation records nothing | `MonitorPass_WhenCancelled_RecordsNothing` |
| A frozen population keeps each member's standing across sources, bound into its hash | `Freeze_WithSourceCrossCheck_KeepsEachMembersStanding_AndBindsItToTheContentHash` |
| A cross-check with nothing to compare refuses the freeze and stores nothing | `Freeze_WithSourceCrossCheck_IsRefusedWhenThereIsNothingToCrossCheck` |
| Browser: review explanations, mark reviewed, monitor, freeze with cross-check, axe | `strategy-builder-discovery.test.tsx` ("monitoring and cross-checked populations") |
| Browser: inbox item opens the builder's saved screens | `app-shell.workflow-routing.test.ts` |

The earlier scenarios (expected candidates, missing metrics, shared tickers, point-in-time reads,
price basis, reproducible populations, portfolio restrictions, provider dependence, end-to-end
freeze and backtest) are unchanged.

## Recommended next batch

WPF discovery parity over the same routes, including monitoring and review (5), and a per-member
research-readiness check of a population against a chosen backtest window (6).
