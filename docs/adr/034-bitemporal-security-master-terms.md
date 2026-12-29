# ADR-034: Bitemporal Security Master Terms

**Status:** Proposed
**Date:** 2026-11-25
**Owner:** core-team
**Reviewed:** 2026-12-23
**Deciders:** repository owner (chose full valid-time terms on 2026-11-25; acceptance of this ADR and of its 2026-12-23 amendment pending)
**Supersedes:** —
**Superseded by:** —

## Context

The Security Master records terms on one time axis: recording time. A term amendment keeps the record's
original `EffectiveFrom` (`SecurityMasterCommands.fs`, amend). The request's effective date only expires
identifiers and becomes `Provenance.AsOf`. A back-dated coupon correction therefore silently became the
coupon for the whole life of the security. Only "the full definition as recorded at T" could be
reconstructed, never "the coupon that applied on date D".

The 2026-11-24 architecture review (item E1, PR #3662 Phase 7) offered two scopes: record the intended
effective date (7a), or full valid-time terms. The repository owner chose full valid-time terms.

Three facts bound the design:

1. Economic events are full-state assertions of the security's economic definition (ADR-027), and the
   event log is append-only (migration 059).
2. Every event already carries its recording time (`event_timestamp`).
3. The projection row and every current consumer read "latest recorded" terms.

## Decision

1. **Valid-from is recorded on every economic event.**
   - Create, amend and deactivate write the request's intended effective instant into the event
     metadata under `validFrom` (`SecurityMasterEventPayloads.ValidFromMetadataKey`). For deactivation
     this is `EffectiveTo`.
   - Events written before this ADR carry no key, and read their state's own `EffectiveFrom`.
2. **Semantics.**
   - An event asserts its full economic state from its valid-from until the next later valid-from.
   - "Terms valid at V, as known at T" is the event recorded by T with the latest valid-from not
     after V.
   - When two events have equal valid-from, the later recording wins. A back-dated correction recorded
     later therefore governs the dates it covers, and history is never rewritten.
3. **The read path** is `SecurityMasterValidTimeQuery.GetAsync(securityId, validAt, knownAt)`, served at
   `GET /api/security-master/{securityId}/terms-as-of?validAt=&knownAt=`.
4. **Consumers migrate one by one.**
   - The projection row stays "latest recorded" so that existing readers keep their behaviour.
   - A consumer that needs period-correct economics reads through the valid-time query for the
     period it computes.
   - Cash-flow generation, accrual and restatement routing are the first candidates. Each migration is
     its own change, with its own receipts and tests.

## Implementation Links

| Component | Location | Purpose |
|-----------|----------|---------|
| Metadata key | `src/Meridian.Contracts/SecurityMaster/SecurityEvents.cs` | `ValidFromMetadataKey` |
| Writers | `src/Meridian.Application/SecurityMaster/SecurityMasterMapping.cs`, `src/Meridian.Application/SecurityMaster/SecurityMasterService.cs`, `src/Meridian.Application/SecurityMaster/SecurityMasterService.Creation.cs`, `src/Meridian.Application/SecurityMaster/SecurityMasterService.Deactivation.cs` | Stamp `validFrom` on create, amend and deactivate |
| Read path | `src/Meridian.Application/SecurityMaster/SecurityMasterValidTimeQuery.cs`, `src/Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.Merge.cs` | Bitemporal read and route |
| Correction window | `src/Meridian.Application/SecurityMaster/SecurityCorrectionWindow.cs`, `src/Meridian.Application/SecurityMaster/SecurityMasterWorkbenchCommandService.CorrectionWindow.cs` | End date of a proposed correction, and its acknowledgement |
| Amendment tests | `tests/Meridian.Tests/SecurityMaster/ValidTime/IdentityEventValidTimeTests.cs`, `tests/Meridian.Tests/SecurityMaster/ValidTime/CorrectionWindowGovernanceTests.cs` | Identity-only and status events; bounded corrections |
| Tests | `tests/Meridian.Tests/SecurityMaster/SecurityMasterValidTimePostgresTests.cs` | A back-dated correction applies from its valid-from and is invisible before it was recorded |
| Shared rule | `src/Meridian.Contracts/SecurityMaster/SecurityTermsValidTime.cs` | `ISecurityTermsValidTimeReader`, the valid-time assignment rule and economic equality, shared by every reader |
| Cash-flow consumer | `src/Meridian.Application/SecurityMaster/SecurityMasterCashFlowService.ValidTime.cs` | Period-correct calculated schedules |
| Accrual consumer | `src/Meridian.Strategies/Services/SecurityMasterAccountingEventSourceAdapter.cs`, `src/Meridian.Strategies/Services/SecurityMasterAccountingEventService.cs` | Accrual reads the terms valid at period end |
| Restatement consumer | `src/Meridian.Application/SecurityMaster/IPeriodAwareRestatementResolver.cs`, `src/Meridian.Ui.Shared/Services/ReportPackRestatementCandidateResolver.cs` | Restatement routing over the window a term change governs |
| Change history | `src/Meridian.Ui.Shared/Services/SecurityMasterWorkbenchQueryService.History.cs`, `src/Meridian.Wpf/Models/SecurityMasterChangeHistoryRow.cs`, `src/Meridian.Ui/dashboard/src/screens/accounting-screen.security-master-detail-panels.tsx` | Valid time in both workstations' change history |
| Replay consumer | `src/Meridian.Contracts/SecurityMaster/SecurityAppliedTerms.cs`, `src/Meridian.Application/SecurityMaster/SecurityMasterQueryService.AppliedTerms.cs`, `src/Meridian.Backtesting/Engine/BacktestEngine.ReplayTerms.cs` | Backtests of dates before a security was recorded |
| Bond page consumer | `src/Meridian.Instruments/FixedIncome/BondProjectionService.Paging.cs`, `src/Meridian.Instruments/FixedIncome/BondScreeningService.cs` | Past-dated bond pages and screens |
| Universe read | `src/Meridian.Application/SecurityMaster/SecurityMasterQueryService.Universe.cs`, `src/Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.Universe.cs` | Securities that existed on one date, as known on another |
| Named clocks (experiment) | `src/Meridian.Contracts/SecurityMaster/SecurityClocks.cs` | `AppliedOn` and `KnownOn` |
| Replay, bond page and universe tests | `tests/Meridian.Tests/SecurityMaster/SecurityTermsAppliedThenPostgresTests.cs`, `tests/Meridian.Backtesting.Tests/ReplayTermsRecordedLaterTests.cs` | Both sides of the load date |
| Consumer tests | `tests/Meridian.Tests/SecurityMaster/ValidTime/`, `tests/Meridian.Tests/SecurityMaster/SecurityMasterCashFlowValidTimeTests.cs`, `tests/Meridian.Tests/Strategies/SecurityMasterAccountingValidTimeTests.cs`, `src/Meridian.Ui/dashboard/src/screens/security-master-change-history.test.tsx`, `tests/Meridian.Wpf.Tests/Models/SecurityMasterChangeHistoryRowTests.cs` | Each migrated consumer |

**Implemented on 2026-11-25:** the valid-from stamp, the read path and its route.

**Consumers migrated on 2026-11-25** (each opts in only when the host composes the PostgreSQL event
store, which registers `ISecurityTermsValidTimeReader`; other hosts keep "latest recorded" reads):

1. **Cash-flow generation.** `SecurityMasterCashFlowService.GetProjectionAsOfAsync` composes a calculated
   schedule from the security's valid-time periods.
   - Each row uses the terms effective on its declared accrual start or retained interest measurement start.
     If neither is available, use the unadjusted start, falling back to the payment date. A change in the middle of a period applies from the next period.
   - Rows before the first valid-from use the first period's terms.
   - Consecutive periods with equal economics merge, so an identifier-only amendment changes nothing.
   - A composed projection lists its `TermsPeriods`. A single economic period returns exactly the
     previous projection.
   - An unprojectable period retains its dated refusal reason. Composition requires unique leg IDs and
     matching directions, rate kinds and rate sources across periods. An incompatible leg returns
     `ValidTimeCompositionUnsupported`. Both refusals clear the aggregate, leg and factor schedules.
   - The receipt-capturing context path (`CaptureProjectionAsync` / `ReplayProjectionAsync`) is unchanged,
     because a receipt pins the terms it was computed from.
2. **Accrual.** `SecurityMasterAccountingEventSourceAdapter` reads the terms valid at the end of the
   reconciliation period.
   - When the projection still matches the governing economics, only its identifiers and display
     name supplement the historical definition. Classification and factor provenance stay with the
     governing stream version.
   - If different economics took effect inside the period, `SecurityMasterAccountingEventService` raises
     `SM_TERMS_CHANGED_IN_PERIOD` (Medium). The single-terms accrual does not split the period.
   - The accounting request and reconciliation detail expose `TermsCoverage` per security for
     `[PeriodStart, PeriodEnd)` in UTC. `History` distinguishes complete coverage, partial history,
     no applicable definition and a missing reader. `Unknown` covers absent or inconsistent evidence.
     `UsedCompatibilityFallback` records whether the latest definition supplied missing terms.
     `SourceVersion` identifies the governing stream version or the fallback version, and stays null
     when no definition was found. All reads use the existing ADR-034 timeline and projection.
   - Set `StrictHistoricalPreview` on the reconciliation request before close to withhold expected
     events, accruals and journal previews for unsupported securities. A high-severity
     `SM_HISTORICAL_TERMS_UNSUPPORTED` issue explains each refusal. The default compatibility
     calculation retains the period-end approximation and projection fallback.
   - For the December 14 historical coverage proposal, count distinct affected securities per run
     with `UnsupportedHistoricalPreviewCount` in either mode. Use the latest preview per period
     when tracking unresolved cases before close. A run without coverage rows supplies no proof of
     completeness. Retire missing-reader and fallback handling only after deployment validation
     guarantees continuous history for every held security and supported period. In-period changes
     still require split accruals.
3. **Restatement routing.** `PeriodAwareRestatementResolver` bounds a published term change by the next
   later valid-from.
   - The decision carries `GovernedFrom` and `GovernedUntil`, and the persisted change-outbox decision
     records both.
   - Report-pack candidates whose period lies entirely on or after `GovernedUntil` are dropped. This fails
     open on period labels it cannot parse.
   - Period-lock routing still keys on the effective date.
   - The window is applied only when an economic event asserts the change at exactly its effective instant.
     Corporate actions and overlay-only edits stay open-ended.
4. **Change history.** The workbench change history carries `ValidFromUtc`, `ValidToUtc` and
   `SupersededByStreamVersion`. The browser Security Master change-history panel and the WPF History grid
   show Valid from and Valid to: an end date, "open", or "superseded by vN".

## Amendment 2026-12-23: only term changes occupy the axis

Decision 2 treated every event as an assertion of its full state. Two defects followed. A CUSIP added
after a back-dated correction ended that correction on the CUSIP's date, because the later event repeated
the terms it was recorded with. A late identifier event dated before a repricing carried the newer coupon
back to its own date. Decision 2 now reads:

- **Term change.** The first event, an event whose terms differ from the event recorded before it, and an
  event that changes nothing at all (a deliberate restatement from another date) assert terms as before.
  An event that changes both identifiers and terms is a term change.
- **Status change.** An event that changes only the status, such as a deactivation, starts a period on its
  date. That period carries the terms already governing the date, not the terms it was recorded with.
- **Identity-only change.** An event that changes only identifiers or display data asserts no terms. It
  has no period, bounds nothing and never wins a date. Its identifiers are still read at the date asked for.

The rule is derived when the stream is read (`SecurityTermsValidTime.Place`). Nothing is migrated, no
event is rewritten and no posted entry changes. A period computed under the old reading can compute
differently now, so the accounting owner reviews the changed periods.

**A correction's end date is seen before it is approved.** A genuine later term change still bounds an
earlier correction.

- `GET /api/security-master/{securityId}/workbench/revisions/{revisionId}/correction-window` returns how
  long a proposed field edit would govern, and which version ends it.
- Approval and publication of a bounded correction must repeat that end date in `acknowledgedGovernsUntil`.
  Otherwise they are refused with 409 `correction-window-unacknowledged`. The acknowledged date is retained
  in the approval rationale as `[security-master-window:<UTC instant>]`. If the end moves after approval,
  publication is refused until the publisher acknowledges the new date.
- The publication merge calls a value "already canonical" only when the terms on the effective date hold
  it. Comparing with today's terms made it impossible to carry a corrected value past its end date.
- Both workstations show the window. The browser review inbox offers to stage the same value again from
  the end date, as a new draft with its own review.

**Known limit.** A field edit is written as the latest full document plus the edited field. Where another
term also changed after the effective date, its latest value applies from the effective date too. The
window names those terms in `otherTermsRestated`; it does not correct them.

**Consumers migrated on 2026-12-24:**

1. **Backtests.** The engine still resolves each symbol among terms recorded by the run's last day. When
   nothing was recorded by then and the ticker had exactly one owner, it uses the terms valid on that day as
   known now. Corporate actions, tick sizes, session schedules, preflight and the Strategy Builder follow the
   same rule (`SecurityReplayTerms`).
   - The run records which symbols used later-recorded terms, and discloses it.
   - Imports and feeds date a security and its identifiers from the load, so usually no recorded term or
     ticker window reaches the replay. The run then uses the earliest recorded definition (`EarliestRecorded`),
     and assumes the only security ever recorded with the ticker to be its owner, unless a rename brought the
     ticker or it was given up before. Both are disclosed.
   - A symbol is replayed as plain shares only when no security recorded with the ticker is anything but a
     share or fund. Otherwise the run is refused.
   - `BacktestRequest.RequireTermsRecordedByEnd` refuses instead. It is off by default.
   - A benchmark the run does not trade follows the same rule, but it never ends the run. Its metrics are
     `Unavailable` when a traded symbol would be refused, and also when its owner could only be assumed.
   - A correction recorded after the run's last day is not used when the security had already been recorded by
     then. Only the case with no recorded terms changed.
2. **Past-dated bond pages and screens.** Each bond on the page shows the terms valid on the date, as known
   now. Candidates still come from current terms, so a bond that matched only under earlier terms is missing,
   and the limitation says so.

**Named clocks (experiment).** The reads added with these consumers take `AppliedOn` (when terms applied) and
`KnownOn` (when they had been recorded), so one cannot be passed for the other. No existing caller was
converted. Decide whether to continue after these reads have been used.

**Still proposed:** reporting consumers, and splitting one accrual period across two sets of terms.

## Rationale

- Full-state events already exist, so valid time needs one metadata field and a read rule. It does not
  need a new event family or a second store.
- Keeping the projection on "latest recorded" makes adoption incremental: no consumer changes
  behaviour until it opts in.

## Alternatives Considered

### Alternative 1: Record the intended effective date only (Phase 7a)

**Pros:**
- Smallest change.

**Cons:**
- No read path, so the correction still cannot be applied to the period it covers.

**Why rejected:** the owner chose full valid time.

### Alternative 2: Per-field valid-time intervals

**Pros:**
- Precise per field. A back-dated coupon fix does not carry the rest of the state with it.

**Cons:**
- Requires a field-level event model alongside the full-state model ADR-027 consolidated on.
- Every consumer would need to recompose state.

**Why rejected:** contradicts ADR-027's single full-state model. The full-state rule is documented in
the Decision section, including how a later valid-from bounds an earlier correction.

## Consequences

### Positive

- Back-dated corrections are period-correct for any reader that asks.
- "As known at" reads support audit and reproducibility.

### Negative

- A full-state correction applies only until the next later term change. A correction that must also
  change later periods needs a later-dated amendment too.
- Valid-time reads replay the stream. That is cheap for single securities, and the cost is
  documented for bulk use.

### Neutral

- Existing events read their own `EffectiveFrom` as valid-from.

## Compliance

### Runtime Verification

- `SecurityMasterValidTimePostgresTests` covers the valid-from boundary and the as-known-at boundary.
- Verify the paths in the Implementation Links table:

```bash
dotnet run --project build/dotnet/DocGenerator/DocGenerator.csproj -- verify-adrs --adr-dir docs/adr --src-dir src
```

## References

- [ADR-027: Single Economic Model Consolidation](027-single-economic-model-consolidation.md)
- Security Master architecture review 2026-11-24, item E1

---

*Last Updated: 2026-12-23 (identity-only events and correction windows)*
