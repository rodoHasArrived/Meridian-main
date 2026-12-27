# Investment discovery review, second batch (2026-12-08)

Reviewed baseline: `origin/main` at `83fe2883`, plus the open discovery batch in
[#4058](https://github.com/rodoHasArrived/Meridian-main/pull/4058) (`8b824d4f`). This batch builds on
#4058, which was not yet merged. The first review is
[Investment discovery review (2026-12-07)](investment-discovery-review-2026-12-07.md).
Behaviour and contracts are in [Strategy builder discovery](../../engineering/strategy-builder-discovery.md).

Question: after #4058, what stops a researcher from relying on a discovery shortlist, and what can
Meridian check with information it already holds?

## What changed in the evidence since 2026-12-07

| Information | Where | Bearing on discovery |
| --- | --- | --- |
| Several stored sources per instrument | `HistoricalBar.Source`, `StrategyBuilderDiscoveryDataQuality.Sources` | #4058 refuses to choose a source, so a multi-source candidate has no data until the user names one. Nothing yet shows whether that choice changes the shortlist. |
| Current holdings, account-scoped | `IAggregatePortfolioService`, `WorkstationEndpoints.FilterToAuthorizedAccountsAsync`, `ContributionGross` | Holdings are keyed by ticker; the exposure view values them at cost basis. #4058 only lets the user type excluded symbols and issuers. |
| Security identity as of a date | `StrategyBuilderDiscoveryService.ResolveAsync` | Can resolve both a candidate (as of the screen date) and a holding (as of today) to Security Master ids. |
| Issuer names | `StrategyBuilderInstrumentCard.Issuer` (Security Master `issuerName`) | Lets candidates and holdings be grouped by recorded issuer. Entity-master issuer ids (`IssuerConcentrationService`) need an entity master the discovery host may not compose. |
| Bonds, loans, reference rates | `BondScreeningService`, `DirectLendingPortfolioSummary`, reference-rate fixings (#4012), financing costs | Unchanged: contractual screening stays in the bond workflow; no point-in-time funding terms for a financing-adjusted equity screen. |
| Fundamentals | none | Still not held. Not offered. |

## Opportunity portfolio

| # | Opportunity | User and question | Evidence | Smallest useful step | Effort | Verdict |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | Cross-provider shortlist stability | Researcher: would another provider's bars change my shortlist? | Multi-source bars; #4058 refuses to choose | Screen once per source, show who differs and why | S | **Selected** |
| 2 | Holdings joined by Security Master id | PM: is this candidate already held, under any ticker? | Account-scoped aggregate positions; as-of resolution | Resolve both sides, match by id | M | **Selected** |
| 3 | Issuer concentration on candidates | PM: does this add to an issuer I already carry? | Security Master issuer names; cost-basis gross | Sum holdings by issuer, optional limit flag | S | **Selected** (part of 2) |
| 4 | Results overlaid on the screen table | Researcher: see both checks next to each candidate | #4058 table | Two optional columns | S | **Selected** |
| 5 | Scheduled saved-screen reruns raising an inbox item | Researcher: tell me when membership changes | Saved-screen runs record outcomes | Scheduler job + inbox | M | Next batch |
| 6 | WPF discovery parity | Desktop operator | Shared routes and DTOs | Desktop view model over the same routes | M | Next batch (`W8-WPF-PARITY-001`); needs Windows validation |
| 7 | Holdings as of the screen date | PM back-testing a mandate | Position snapshots by strategy run (`IPositionSnapshotStore`) | Read the snapshot at or before the date | M | Later: snapshots are per run, not a fund book |
| 8 | Holdings as a screen restriction | PM: keep held names off the shortlist | Item 2 | Feed context into `Restrictions` | S | Later: keep the screen independent of trade permissions |
| 9 | Stability recorded on a frozen population | Researcher: prove the population was cross-checked | Population content hash | Store the stability result beside it | S | Later |
| 10 | Research-readiness of a population | Researcher: is each member's history adequate? | Data-quality rows | Coverage and staleness summary per member | S | Later |
| 11 | Population into pair statistics | Pairs researcher | `PairStatisticsAsync` | Pass members as the pair universe | S | Later: universe scan hand-off covers most of it |
| 12 | Bond candidates compared on yield and duration | Credit researcher | Bond screen, analytics | Bonds-only comparison | M | Later: must not share an axis with equity growth |
| 13 | Financing-adjusted carry screen | Carry researcher | Reference rates; current-only preferred terms | — | M | Rejected for now: no point-in-time terms |
| 14 | Provider consensus value | Researcher | Item 1 | Average sources | S | Rejected: silently blends providers; item 1 shows both instead |
| 15 | Pick the "best" provider automatically | Researcher | — | — | — | Rejected: the selection bias #4058 forbids |
| 16 | Fundamental screens | Equity researcher | No data | — | — | Rejected: not held |
| 17 | Free-form screen expressions | Power user | Expression engine | — | — | Rejected: typed criteria suffice |

### Ranked priorities

1. **Source stability (1).** *Simpler alternative:* rerun the screen by hand with each `barSource`.
   Rejected as the only path: the user must know which sources exist, and has to line up rows and
   values by eye. The check also refuses to call a candidate stable when one source stores it.
2. **Holdings by security (2, 3).** *Simpler alternative:* type held symbols into the exclusion
   list (#4058). Kept, but it matches tickers, so a reassigned ticker is wrongly excluded or a
   holding under another ticker is missed, and it shows no exposure.
3. **Overlay (4).** *Alternative:* separate tables only. Kept both: the overlay puts the facts next
   to the ranking, the tables give the detail.
4. Scheduled reruns (5) and WPF parity (6): next batch.

## Acceptance scenarios and where they are tested

| Scenario | Test |
| --- | --- |
| A changed provider observation explains a change in membership, with values from each source | `SourceStability_ShowsWhichCandidatesDependOnTheProvider_WithTheValuesFromEach` |
| No provider is chosen; one-source candidates are not called stable | same test |
| A check with nothing to compare is refused, not padded | `SourceStability_RefusesWhenThereIsOnlyOneSourceToRead` |
| Cancellation yields no result at all | `SourceStability_WhenCancelled_ReturnsNoResultAtAll` |
| Two securities sharing a ticker stay distinct against holdings | `PortfolioContext_JoinsHoldingsBySecurity_FlagsTheIssuerLimit_AndActsOnNothing` (TWIN) |
| A candidate breaching an issuer limit is flagged without any action | same test (RISE) |
| Holdings outside the caller's authority are not read | same test (OTHER) |
| Holdings need trade-read permission | `PortfolioContext_RequiresTradeReadPermission` |
| Browser: check sources, relate holdings, overlay, 403 message, axe | `strategy-builder-discovery.test.tsx` ("shortlist checks") |

The #4058 scenarios (expected candidates, missing metrics, as-of reads, price basis, restart,
reproducible populations, end-to-end freeze and backtest) are unchanged and still pass.

## Recommended next batch

Scheduled saved-screen reruns that raise an inbox item on membership change (5), WPF discovery
parity including these two checks (6), and recording the stability result with a frozen
population (9).
