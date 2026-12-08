# External financial connectivity review: public reference-rate publishers

**Status:** Strategic review and prioritization input
**Owner:** core-team
**Reviewed:** 2026-12-07
**Baseline:** `54e84ed174b4e9ad48dde1613708cc500b16423c`, origin/main. Findings describe that revision and come from source inspection and synthetic tests. The New York Fed and ECB response formats were checked against one public sample request each on 2026-12-07; no account, credential or financial institution was used, and nothing here is live certification.

This review follows the [7 December capability review](financial-connectivity-review-2026-12-07.md), whose pull request (#3968) was still open at this baseline and touches provider routing, brokerage sync and treasury margin. That work was left alone. Every earlier review in this series listed reference FX and SOFR sources as a prerequisite (5 December shortlist; 6 December items 6 and 24; 7 December item 24) and none implemented one. This batch does.

Evidence labels: **verified** means read in source at this baseline; **carried** means taken from an earlier review and spot-checked; **hypothesis** means a product idea with no defect behind it.

## What the source showed

### Rates have consumers but only one keyed source

| Consumer | What it needs | Where it came from at the baseline |
|---|---|---|
| Scheduled floating-rate resets (`DirectLendingServicingScheduleSupport.ResolveScheduledFixingAsync`) | The index fixing for each reset's observation date; fails closed with 422 when missing | **verified:** only `POST /api/loans/index-fixings`, typed by hand. No browser screen called it. |
| Security Master rate curves and observed bond fixings (`SecurityMasterEndpoints.Rates`, `.ObservedFixings`) | Any `ISecurityRateObservationProvider` | **verified:** FRED only, which needs an API key and is opt-in for history. |
| Consolidation FX rate sets (`LedgerEndpoints.ConsolidationFx`, browser `FxRateSetEditor`) | An approved quote with source evidence | **verified:** every quote, its rate and its evidence typed by hand. |
| Reconciliation FX (`FileReconciliationFxRateProvider`) | `reconciliation/fx-rates.json` maintained by the operator | **verified:** file only. |
| Treasury per-currency cash (`TreasuryCashBasis`) | A dated rate before any converted total | **carried:** deliberately unconverted until a rate source and decision exist. |

So the platform had four rate consumers, three of them governed, and no credential-free path from an authoritative publisher to any of them. The publishers themselves are the obvious source: the New York Fed administers SOFR, EFFR, OBFR, BGCR and TGCR, and the ECB sets the euro reference rates. Both have documented, keyless HTTP APIs.

### Institutions, connections and capabilities for this kind of provider

A rate publisher is an institution with exactly one capability (dated fixings), no account, no entitlement and no mutation. It does not fit `ProviderConnectionConfig` (which needs a connection type and a credential reference) and should not: a connection record with nothing to configure would add a lifecycle to maintain for no operator decision. The existing seam that fits is `ISecurityRateObservationProvider`, already consumed by name. Exchange fixings had no seam at all; `IReconciliationFxRateProvider` and `IFxRateProvider` are lookups over a held table, not sources.

## Extension cost for four integrations, revisited

| Integration | Before | After this batch |
|---|---|---|
| Rate publisher (no credential) | Implement `ISecurityRateObservationProvider`, register it, no screen consumer for loans | Same seam; it appears in the source list, the loan fixing comparison and Security Master with no further work |
| FX publisher | No seam | Implement `IReferenceFxFixingSource` (one method, base currency, fixings as published); the pair resolver and FX rate-set fill work unchanged |
| Multi-capability brokerage / bank | Unchanged | Unchanged |
| File-delivered rates | Reconciliation JSON table only | Unchanged; see opportunity 9 |

## Opportunities considered

| # | Opportunity | Beneficiary · owner | Evidence | Smallest useful step · main cost |
|---|---|---|---|---|
| 1 | New York Fed reference rates as a keyless rate source | Lender ops, treasury, Security Master · Infrastructure adapter | verified | Adapter on the existing seam. Cost: one JSON shape per rate family. **Implemented.** |
| 2 | ECB euro reference rates as an FX fixing source | Accounting, treasury · Infrastructure adapter + Contracts seam | verified: no FX source | New seam plus adapter. **Implemented.** |
| 3 | Pair rate for a date from one date's fixings, with evidence; never a neighbouring date | Accounting · Application | hypothesis | Pure resolver. **Implemented.** |
| 4 | Compare recorded loan index fixings with the publisher | Lender ops, controller · direct lending | verified: hand entry only | Read-only review. **Implemented.** |
| 5 | Record selected published fixings, never overwriting a differing one without being told | Lender ops · direct lending | verified | Through the existing record command. **Implemented** with browser screen. |
| 6 | Fill an FX rate-set quote from the ECB fixing of its date | Accountant · ledger consolidation | verified | One button per quote; approval unchanged. **Implemented.** |
| 7 | Source list showing what each publisher offers | Operator · reference rates | hypothesis | One read route. **Implemented.** |
| 8 | Dated, converted treasury total using an approved rate set | Treasury · shared read model | carried | Needs the rule for which approved set applies to treasury. Next. |
| 9 | Write ECB fixings into `reconciliation/fx-rates.json` on approval | Reconciliation · FinancialOperations | verified | Needs an approval step for a reconciliation table, which today has none. Next. |
| 10 | Archive raw publisher responses as evidence | Auditor · storage | verified: only a digest is kept | File store keyed by digest; retention policy decision. Next. |
| 11 | Daily SOFR-in-arrears / compounded-average accrual from published fixings | Lender ops · direct lending | hypothesis | Loans today reset to a single fixing; compounding is a terms change. Later. |
| 12 | Alert when a scheduled reset is due and its fixing is still unrecorded | Lender ops · direct lending | verified: reset fails at run time | Read the schedule preview against the fixing store. Next. |
| 13 | Bank of England SONIA and ESTR from the ECB as further rate sources | Lender ops · adapters | hypothesis | Same seam; publisher-specific formats. Later. |
| 14 | Compare FRED's republished SOFR with the New York Fed's | Data quality · reference rates | hypothesis | Same review over two providers. Experiment. |
| 15 | Freshness indicator: how old is the newest recorded fixing per index | Lender ops | hypothesis | Read-only. Experiment. |
| 16 | Desktop (WPF) parity for the fixing comparison | Desktop operator · WPF | verified: endpoint is shared | Needs a Windows run. Later. |
| 17 | Put fixing sources behind `ProviderConnectionConfig` with an enable switch | Operator, security · provider routing | hypothesis | Adds configuration with nothing to configure. **Rejected for now**; revisit if an offline host needs to hide them. |
| 18 | Use ECB fixings as the treasury `IFxRateProvider` for execution | Execution · MultiCurrency | hypothesis | A reference fixing is not an execution rate. **Rejected.** |
| 19 | Items carried from 7 December (multi-account connections, paging, broker entitlements) | — | carried | Left to the open #3968 line of work. |

## Ranking

| Horizon | Items | Why |
|---|---|---|
| Now | 1, 4, 5 | A missing fixing stops a scheduled reset; the publisher is authoritative and free. Together they turn hand entry into a reviewed comparison. |
| Now | 2, 3, 6 | The same idea for FX. The governed rate set stays the only accounting authority; the publisher only fills it with evidence. |
| Now | 7 | Small, and lets the screens pick a source without hard-coding one. |
| Next | 12, 8, 9, 10 | Each needs one decision from the owner (alert surface, treasury rate rule, reconciliation approval, retention). |
| Later | 11, 13, 16 | Terms change, more publishers, desktop parity. |
| Experiment | 14, 15 | Product hypotheses. |
| Leave unchanged | Fixing store, reset engine, FX rate-set approval, reconciliation rate table | They already fail closed and keep revisions. The gap was the source, not the consumer. |

## What was implemented

**Sources.** `NewYorkFedReferenceRateProvider` (`nyfed`) implements `ISecurityRateObservationProvider` for SOFR, BGCR, TGCR, EFFR, OBFR and the SOFR averages. `EcbReferenceFxSource` (`ecb`) implements the new `IReferenceFxFixingSource`. Both are registered by `AddReferenceRateSources` with named HTTP clients and the shared resilience policy, and contacted only on request.

**Pair resolver.** `ReferenceFxPairResolver` returns the publisher's fixing unchanged, its reciprocal, or the ratio of two fixings of the same date; derived rates are rounded to 10 places with banker's rounding and say so. With no complete set of fixings on the date it returns no rate and names the last earlier complete date.

**Loan index fixings.** `PublishedIndexFixingReview.BuildAsync` sets each date's published and recorded fixing side by side. `RecordAsync` reads the publisher and the store once, decides every date, and writes through `IDirectLendingService.RecordIndexFixingAsync`. The browser loan book has a section to compare and record.

**FX rate sets.** Each quote in the browser FX rate-set editor can be filled from the ECB fixing of its own date. The approval step is unchanged.

**Routes.** `GET /api/reference-rates/sources`, `GET /api/reference-rates/fx/fixings`, `GET /api/reference-rates/fx/resolve`, `GET /api/loans/index-fixings/published`, `POST /api/loans/index-fixings/published/record`.

Rules the tests hold:

- A date the publisher did not fix is never filled, in either flow.
- A recorded fixing that differs from the publisher is replaced only when its date is named for supersession, and then as a new revision.
- The value written is re-read from the publisher at recording time; the request carries dates only.
- Recording the same publisher values twice writes nothing.
- Only an observed fixing in a rate unit can be recorded; a Treasury constant-maturity yield is refused.
- Two different published values for one date are ambiguous and not recorded.
- A publisher that cannot be read is a 409 and nothing is recorded; it is never an empty review.
- A response row of the wrong series, a duplicate date, a non-numeric value, an ECB rate not against the euro, or an unrequested currency rejects the whole response. ECB rows with a non-normal status are excluded and counted.
- Unknown is never zero: a missing value is absent, an unrecorded fixing is null and shown as "Nothing recorded".
- A recorded fixing is used by the scheduled reset (4.30% SOFR plus 250 bp gives 6.80%).

## Scenarios used

| Scenario | Expected | Evidence |
|---|---|---|
| Reset due, SOFR not recorded | Reset refused; publisher shows "Not recorded"; recording it lets the reset run at 6.80% | `PublishedIndexFixingEndpointsTests.Record_ReReadsThePublisher_AndAScheduledResetUsesTheRecordedFixing` |
| Hand-typed 4.35% where the publisher says 4.30% | Differs by 5 bp; left alone unless named; then revision 2 | `Record_WritesOnlyUnrecordedDates_AndLeavesADifferingFixingUnlessNamed` |
| Fixing recorded for a publisher holiday | "Recorded, not published"; untouched | `Review_SetsRecordedFixingsBesideThePublisher_WithoutWritingAnything` |
| Viewer without manage permission records | 403; publisher not contacted; nothing written | `Record_RequiresManagePermission_AndWritesNothingWhenRefused` |
| Publisher offline | 409 in review and record; nothing written | `APublisherThatCannotBeRead_IsAConflict_NotAnEmptyReview` |
| GBP→USD on Monday 30 November 2026 | 1.0894 / 0.8349 = 1.3048269254 | `ReferenceFxPairResolverTests`, `ReferenceRateEndpointsTests` |
| GBP→USD on Sunday 29 November | No rate; last fixing 27 November named, not used | `ReferenceFxPairResolverTests`, browser FX test |
| Only one leg fixed on the date | No rate | `ReferenceFxPairResolverTests` |
| ECB row with status `M` or `E` | Excluded and counted | `PublicReferenceRateSourceTests` |

## Limits

- The New York Fed and ECB formats were checked against one live sample each during this review; the adapters are exercised in tests against synthetic responses only.
- Neither source is behind a connection record or an enable switch. On a host without internet access the requests fail visibly; nothing else changes.
- Raw responses are not archived. FX evidence carries the response digest; loan fixings carry the published text and retrieval time in their source reference.
- The ECB fixing has no publication instant in the data; the fixing date is used. The New York Fed publishes the next business day; a same-day request returns nothing for that day.
- `RecordAsync` reads the store once and then writes date by date. Two operators recording the same date at the same moment can both write a revision of the same value; the effective value is the same.
- The browser series picker lists the series a source declares (the New York Fed's). A FRED series can be compared in the browser only under the loan index's own name; the API accepts any series.
- No WPF view was added.
- The browser FX fill uses the ECB only; there is no source choice in the editor.
