# External financial connectivity review: what changed at the broker between syncs

**Status:** Strategic review and implementation record
**Owner:** core-team
**Reviewed:** 2026-12-22
**Baseline:** `7edaf39c` on `origin/main`. Findings describe that revision and come from source inspection and synthetic tests. No institution, live account, entitlement or vendor service was contacted, and nothing here is live certification.

This review continues the [21 December review](financial-connectivity-review-2026-12-21-broker-financing-capacity.md). Its item 11 (entitlement and balance history) is implemented in part and its item 10 (freshness on the entitlement report) in full in the accompanying pull request. Its item 25 (a host test with a synced account) is met for the new route.

Evidence labels: **verified** means read in source at this baseline during this review; **carried** means taken from an earlier review and not rechecked; **hypothesis** means a product idea with no defect behind it.

## What the source showed

| Area | State at the baseline |
|---|---|
| Account report history | **verified:** `BrokeragePortfolioSyncService` keeps one typed account report per fund account in `projections/<id>/current.json` and overwrites it on each sync. The raw snapshot of every sync is retained under `raw/` and nothing reads it back. No read says that a permission, a restriction or the margin condition differs from the sync before. |
| Disappearing values | **verified:** `BrokerReportedAccountState.From` keeps an omitted flag or figure as null, and every screen shows it as "Not reported". A block flag that was `true` and is omitted on the next sync therefore reads the same as one that was never reported. |
| Failed syncs | **verified:** `CarryForwardLastGoodState` keeps the last account report, with its own time, when the broker does not answer. A comparison between syncs has to tell that carried report from a new one. |
| Entitlement freshness | **verified:** `ProviderConnectionEntitlementReportBuilder` printed each report's time in the reason text and applied no limit. "Reported not blocked" from a report days old looked the same as one from a minute ago. |
| Freshness rule | **verified:** the limit and the five-minute future allowance were written inside `BrokerFinancingCapacity`. A second read would have needed a second copy. |
| Activity history | **verified:** `activity-history/<id>.json` is one file per fund account, and a relinked account starts over in the same file, replacing what the earlier link retained. |
| Borrowing read | **verified:** `BrokerFinancingCapacity` and its route and panel are on main as the 21 December review describes. |
| Other items in the 21 December table | **carried:** items 6 to 9 and 12 to 24 were not rechecked beyond confirming no merged change names them. |

Open pull requests were listed before work started. None touches the account sync, the entitlement report builder or the Margin Control Center broker panels. Several add lines to the same route-constant and table-registry files (#4484, #4466 among them); all are named under overlaps in the pull request.

## Institutions, connections, accounts and capabilities

Unchanged from the 21 December review, with one addition: an **entitlement** now has a past. What the institution reported is kept per link as a sequence of conditions, so a permission can be seen to narrow, widen or stop being reported. Authorization is untouched: nothing reads the history to allow or refuse anything.

## Scenarios used

| Scenario | Expected | Evidence |
|---|---|---|
| A broker blocks trading between two syncs | More restrictive, flagged, with both values | `ATradingBlockThatAppears_IsNarrowed_AndNeedsAttention` |
| A blocked account's next report omits the flag | No longer reported and flagged; never "not blocked" | `AFlagTheBrokerStopsReporting_IsStoppedReporting_AndNeverReadAsNotBlocked` |
| An account loses short selling or an options level | More restrictive; a raised level is less restrictive | `ShortSellingWithdrawn_AndAnOptionsLevelCut_AreNarrowed_AndARaisedLevelIsWidened` |
| A restriction is added, removed or respelled | Added is flagged; the same restriction in another case is no change | `ARestrictionAdded_IsNarrowed_ARestrictionGoneIsWidened_AndCaseOrOrderIsNotAChange` |
| Equity 100,000 against maintenance 95,000 falls to 93,800 | Headroom 5,000 becomes -1,200: below maintenance. At exactly the requirement it is not below | `CrossingTheMaintenanceRequirement_IsFound_InBothDirections_FromTheReportedFigures`, `HeadroomOfExactlyZero_IsNotBelowTheRequirement` |
| A loan appears, grows and is repaid | Started and ended are found; a larger loan is a balance, not a change | `Borrowing_IsFoundWhenItStartsAndEnds_AndAChangedAmountIsNotAChange` |
| A broker's figures can no longer show a loan | No longer reported and flagged; never repaid | `ALoanTheFiguresCanNoLongerShow_IsStoppedReporting_AndNeverRepaid` |
| A figure stops being reported while another is reported as zero | One finding; the zero is a reported figure | `AFigureTheBrokerStopsReporting_IsFound_AndIsNotAZero` |
| A report arrives with no currency | The currency is gone; no loan or shortfall is read from undenominated amounts | `AReportWithNoCurrency_ShowsTheCurrencyGone_AndNoLoanOrMaintenanceFinding` |
| The broker does not answer between two good syncs | No change is recorded for the failure; the later change is found | `ASyncThatRetainedNoAccountReport_SaysNothing_AndAddsNothingToTheHistory`, `ThreeSyncs_WithAFailedOneBetween_RetainTwoConditions_AndTheChangeSurvivesARestart` |
| The same report is delivered twice, or an older one after a newer | Nothing is added | `Append_IgnoresAReplayedOrEarlierReport_AndOneDatedAheadOfItsOwnSync` |
| The history file is damaged | Reported unreadable, counted, and not overwritten by the next sync | `AHistoryFileThatCannotBeRead_IsReportedUnreadable_AndIsNotOverwrittenByTheNextSync` |
| Two accounts change; the caller may see one | The route returns that account's change and no trace of the other | `BrokerAccountChangesRoute_ReturnsChangesForVisibleAccountsOnly` |
| A block disappears in a read the broker did not certify complete | No longer reported and flagged; the next certified read says "not blocked" | `ABlockThatDisappearsInAnUncertifiedRead_IsNotTakenAsLifted_UntilACertifiedReadSaysSo`, `AnUncertifiedRead_StillShowsANewBlock_AndDoesNotUnsayWhatACertifiedReadSaid` |
| Equity 40,000 against maintenance 46,500, with no earlier headroom figure | Below maintenance by 6,500, flagged | `AShortfallIsSaid_EvenWhenTheEarlierReportGaveNoHeadroomFigure`, `HeadroomOnTwoDifferentBases_IsNeverReadAsARecovery` |
| A loan first seen at 5,000 grows to 50,000 and is repaid | The row says 50,000 was owed | `BuildLog_GivesTheAmountAtTheLastReportBeforeTheChange_NotAtTheFirst` |
| A caller without trade viewing or a company scope | Forbidden | `BrokerAccountChangesRoute_ShouldRequireTradeViewing`, `…ShouldRequireTenantAndCompanyScope` |
| "Reported not blocked" rests on a 49-minute-old report | Verdict kept, marked stale, account named | `AReportOlderThanTheSyncLimit_KeepsItsVerdict_AndIsMarkedStale` |
| One of two accounts is stale; one report is dated ahead; one sync failed | Only the stale account is named; a future date is not current; no report has nothing to age | `OneStaleAccountAmongTwo_AgesTheVerdict_AndNamesOnlyThatAccount`, `AReportDatedInTheFuture_IsNotCurrent_AndAFailedSyncIsNotReported` |

## Extension cost for four integrations

| Integration | Unavoidable | Reusable today | What this change alters |
|---|---|---|---|
| Market-data-only API | Request and response mapping, rate limits, symbols | Attribute discovery, registry, backfill routing, declarative connector for daily bars | Nothing. |
| Multi-capability brokerage | Gateway, account sync, activity and entitlement mapping | Execution SDK, adapter catalog, capability and entitlement reports, borrowing read | An adapter that fills the account snapshot gets a change history and stale marking with no further code. One that fills a flag on some syncs and omits it on others will show "no longer reported" each time, which is the adapter's inconsistency made visible. |
| Read-only bank | Client, transaction and balance mapping | Bank lines, cash reconciliation, Plaid path | Nothing. A bank link has no account report of this shape. |
| Financing, custody or file-delivered source | Field mapping, identifiers | Statement connectors, mapping profiles | Nothing. A facility's limit or covenant status would want the same "what changed" read, and needs the typed liability observation first (item 6). |

## Opportunities considered

Items 1 to 5 of the 21 December table are on main. Numbers below continue that table so the two can be read together.

| # | Opportunity | Beneficiary · owner | Evidence | Smallest useful step · main cost |
|---|---|---|---|---|
| 11a | Retain each distinct account condition per link and show what changed between syncs | Risk, security, operations · brokerage sync | verified: one report kept, overwritten | A bounded history, a pure comparison, a route and a panel. **Implemented.** |
| 11b | Raise an inbox item when a permission narrows or an account falls below maintenance | Operator · operator inbox | verified: no producer | Needs a tenant-scoped producer and a decision on who acknowledges. Deferred. |
| 10 | Freshness on the entitlement report | Operator · provider routing | verified | The sync's limit applied per account. **Implemented.** |
| 28 | One freshness rule for retained broker reports | Maintainer · provider routing | verified: written once, inline | `BrokerObservationFreshness`, used by both reads. **Implemented.** |
| 29 | Keep a replaced link's history instead of overwriting it | Auditor · brokerage sync | verified for activity history | Done for the new condition history (one file per link). The activity history still overwrites. |
| 30 | Read the retained raw snapshots back to start the history before this change | Operator · brokerage sync | verified: raw files exist | Raw files hold whole portfolios; reading them on request is slow. A one-off backfill command is the bounded form. |
| 31 | Compare a permission change with orders placed in the window | Risk · execution | hypothesis | Joins the change window to the execution journal. Needs item 14's "not reported" rule first. |
| 32 | Show the change history on the desktop Margin Control page | Desktop operator · WPF | verified: the route is shared | Needs a Windows run, as item 8 does. |
| 33 | Mark the adapter, not the broker, as the source of a filled-in flag | Developer · execution SDK | verified: only "read complete" says so | A per-field provenance on the snapshot. Touches every gateway. |
| 6 | Typed liability observations: credit lines, facilities, repurchase agreements | Treasury, risk · financial domains | carried | Still the largest gap. Needs a domain decision on ownership. |
| 7 | Charged financing against a benchmark rate | Treasurer · financing | carried | Needs average balances. |
| 8 | Borrowing read on the desktop | Desktop operator · WPF | carried | Needs a Windows run. |
| 9 | Treasury summary's scalar margin balance stops falling back to zero | Treasury · reporting | verified: `?? 0m` remains in `TreasuryMarginBasis` | A contract change read by browser and desktop together. |
| 12 | Cash ladder opens from broker settled cash | Treasury · cash ladder | carried | Basis and double-count rules first. |
| 13 | Counterparty cash and borrowing by institution | Treasury, risk · shared read model | carried | Needs an authoritative institution link. |
| 14 | Order admission keeps "not reported" apart from "not blocked" | Risk · execution | carried | Level 3. |
| 15, 16 | Custom REST sources send their credential; page-number paging | Data engineer · provider integrations | carried | Secret handling; manifest identity. |
| 17, 18 | Declarative rate or valuation series; file import for bond marks | Researcher, operations | carried | A second family with its own semantics. |
| 19 | Conformance kit for brokerage account sync | Developer · tests | carried | Would now also check that an adapter fills each flag consistently. |
| 20, 21 | Mapping profiles for CAMT and BAI2; expected-statement calendar | Operations, close operator | carried | #4382 covers source coverage for close. |
| 22, 24 | Orphaned collateral contracts; competing provider-name normalizers | Maintainer | carried | Each needs its own branch check. |
| 23 | Plaid balance carries the institution's timestamp and credit limit | Treasury · Plaid | carried | |
| 34 | Refuse or downgrade "Reported not blocked" when its evidence is stale | Risk | hypothesis | **Rejected:** the institution did say it. Changing the verdict would make a late sync read as a block. The verdict is kept and its age is stated. |
| 35 | Record every sync's balances as history | Treasurer | hypothesis | **Rejected here:** balance history belongs to the balance snapshots the sync already records. This history is for conditions. |

## Ranking

| Rank | Horizon | Items | Why here |
|---|---|---|---|
| 1 | Now | 11a | Nothing told an operator that a broker had narrowed an account. The only way to know was to remember the last screen. |
| 2 | Now | 10, 28 | The same report was stale on one read and undated on the other. |
| 3 | Next | 11b | The history is only seen when someone opens the page. |
| 4 | Next | 9, 8, 32 | Parity and the same honesty rule on neighbouring reads. |
| 5 | Next | 6, then 7 and 13 | Borrowing that is not broker margin still has no home. |
| 6 | Next | 19, 33 | A change history is only as good as the adapters' consistency. |
| 7 | Later | 12, 15 to 18, 20 to 24, 30, 31 | Each needs a policy, a security decision or another change first. |
| – | Leave unchanged | 14 (its own Level 3 lane), 34, 35; order admission; the entitlement verdicts; the ledger | Sound as they are, or unsafe to widen here. |

## What was implemented

### Condition history

`BrokerAccountStateChanges.Append` takes the history for a link and one more account report. It returns nothing to write when the report carries no account evidence, repeats or predates a report already compared, or is dated more than five minutes ahead of its own sync. When nothing tracked differs it moves the last entry's `LastConfirmedAt` forward. When something differs it adds an entry, and drops the oldest beyond 200 with a flag that says so.

`BrokeragePortfolioSyncService` calls it after a sync that read a portfolio, and writes `account-condition-history/<fund account>/<link>.json` through the same atomic writer as the projection. Each entry also keeps the latest report that confirmed it, so a row can give the amounts in force just before the change. A file that cannot be read is left alone. A failure to read or write the history is logged and never fails the sync.

### What changed

`BrokerAccountStateChanges.Compare` is a pure function over two reports. It reports blocks, short selling, options levels and restrictions as more or less restrictive; status, margin type and currency as changed; seven figures as now or no longer reported; a loan as started, ended or no longer shown; and the maintenance requirement as crossed in either direction, using `BrokerFinancingCapacity.MaintenanceHeadroom`, the same figure the borrowing read shows. Each finding carries both values, a sentence, and whether it is flagged for reading.

`GET /api/portfolio/broker-account-changes` returns the transitions newest first, with the window each lies in, and for every visible account how far back it has been compared. It uses the permission, scope, fund-account access rule and active-link rule of the broker-reported accounts read. The browser shows it on Margin Control Center as **What changed at your brokers between syncs**.

### Entitlement freshness

`BrokerObservationFreshness.Classify` is the one rule: no report time is not reported; older than the limit, or more than five minutes ahead, is stale. `BrokerFinancingCapacity` now calls it. `ProviderConnectionEntitlementReportBuilder.Build` takes the sync's limit and sets `Freshness` on each account, `StaleEvidence` on the order-execution capability, a sentence naming the stale accounts in the reason, and `StaleAfterMinutes` and a note on the report. The verdict does not change. The Settings capability table shows **Stale: last said, not current** under it.

### Review

A separate agent reviewed the draft and found no blocker and ten points. Fixed with tests: a block or restriction that disappeared in a read the broker did not certify complete was listed as lifted (it is now "no longer reported" and flagged until a certified read says otherwise); the panel said "no change" for an account whose history could not be read; the "before" amount in a row was that of the first report of the earlier condition and not the last; a shortfall with no earlier headroom figure produced no finding; a loan figure that went from zero to unknown was not flagged; headroom on two different bases could read as a recovery; the panel claimed a complete list when the response had been cut to the newest 250; and a future-dated report was described as "past" the limit. Tests were added for a stale blocked verdict keeping its conflict and for the rendered column order. Recorded as limits below: a report with the same time as one already compared, and the remaining untested branches. That review is not human review.

## Limits

- Everything is `synthetic-verified`. No broker was contacted. Whether a broker reports each flag on every read is the adapter's mapping and is not certified here.
- History starts at the first sync after this change and again when a link is replaced. Earlier raw snapshots are not read back (item 30).
- A change is seen only between two syncs. One that reverted in between is not recorded, and the moment of a change is known only to the window between two reports.
- An adapter that fills a flag the broker omitted makes the fill look like the broker's statement. A permissive value in a read that was not certified complete is not relied on; a filled value in a read the adapter certifies complete cannot be told apart (item 33).
- A restriction that disappears in an uncertified read and stays absent in the next certified one is never listed as lifted; the "no longer reported" row is the last word on it.
- A report with the same broker time as one already compared is dropped even when its content differs. A source that stamps reports with a date and no time would lose a same-day revision. The gateways that feed this sync stamp the read time.
- A report dated more than five minutes after its sync started is not recorded.
- Not covered by a test: a replaced link starting a new history, the path used for a link with no identifier, and a history file that names another link.
- A loan that changes size is not a change, and neither is headroom that stays on one side of zero. Read those on the borrowing panel.
- "Below maintenance" uses the same headroom figure as the borrowing read, with the same caveat: for Interactive Brokers it is equity with loan value less maintenance.
- A status, margin type or currency change is flagged without judging its direction.
- The flag raises no inbox item and no notification (item 11b). It is seen when the page is opened.
- The history holds each condition's first report in full, including its balances at that time. It is retained evidence under the sync root with the same protection as the projections.
- 200 conditions are kept per link. A link that flaps would reach the limit; the account then says older history was dropped.
- A replaced link's history stays on disk and is shown nowhere.
- There is no desktop view (item 32).
- The entitlement verdicts, `Conflict`, order admission, `AccountEntitlementRule` and the risk rules are unchanged, and none reads the history.
- Behaviour change: `ProviderConnectionEntitlementReportBuilder.Build` requires the staleness limit. The response gains optional fields and an extra sentence in `entitlementReason` when evidence is stale; a client that compares that text exactly will see the difference.

## Expansion shortlist

Unchanged from the [10 December review](financial-connectivity-review-2026-12-10-plaid-balance-evidence.md). A broker or custodian whose account read carries permission flags gains the change history by filling the snapshot. A lender or credit-line source still needs item 6 first.
