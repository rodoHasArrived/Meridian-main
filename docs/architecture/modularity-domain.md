# Reconciliation, Security Master and bond modules

**Status** Active
**Owner** Core Team
**Reviewed** 2026-12-26

Phase 2 builds on [registration](modularity-registration.md) at `19f20b6447`.
Use the [original traces and fixtures](modularity-baseline.md) when changing these decisions.

## D1 and D2 · Reconciliation

`AddStrategyReconciliationChecks` registers four mandatory contributors for the browser
and desktop hosts. `ReconciliationProjectionService` orders them by order and ID, rejects
missing or duplicate contributors and checks ownership of emitted IDs before the F# kernel
runs. A contributor receives the normalized run inputs. It cannot retain a run or close a case.

| Contributor | Order | Scope and retained behavior |
|---|---:|---|
| Amounts | 100 | Cash and historical-cost equity retain their population gates. |
| Positions | 200 | Long, short, ledger-only and missing-summary checks retain their IDs. Position evidence still distinguishes financial accounts. |
| Internal cash | 300 | Bank net and coverage use the bank entity. Voided cash never contributes to net. |
| External statement | 400 | Source names are normalized, sorted and length-prefixed. The legacy comparison uses the cash category and contributes zero to the bank count. |

To add a check, register a singleton `IReconciliationCheckContributor` and return a
`ReconciliationCheck` with an explicit `ReconciliationCheckMetadata`. The
[synthetic sweep](../../tests/Meridian.Tests/Strategies/SyntheticBankCheck.cs) contributes
one bank break with a variance of −40 at the default tolerance. At 50% tolerance its match
carries the same logical identity. Another entity produces another identity.

A new summary carries the optional flag `hasExplicitCheckScopes`. Each projected row
keeps the entity (including a deliberate null) assigned by its contributor. Older summaries
omit the flag. They use the original ID mapping even if a legacy source label says “bank”
on a portfolio row. The scan comparison replays six seeded histories with mixed labels,
ties and repeated IDs. Existing unscoped portfolio checks keep their identity.
Only a missing entity in a legacy record can match an unambiguous entity by compatibility.
New portfolio checks have an explicit scope. Before enabling new contributors, update
all writers sharing a snapshot. An older writer drops the flag on a rewrite. To roll back,
stop writers and keep the scope-aware reader and writer for already converted records. The bank entity and statement source
set remain independent of value, timestamp and tolerance. An empty or entirely voided cash
population cannot supply a zero balance for a match. Only an actual comparable match can
clear a prior observation. Cancellation before retention leaves no completed run. Removing
an optional contributor leaves its prior observations open until comparable evidence returns.

## D3 · Conflict decisions

Both preview and execution use `SecurityMasterConflictAssessmentPolicy`. A trust read
uses stored conflicts and retained run results. It never initiates reconciliation or claims
a fund. Once tenancy is configured, a missing caller, unavailable registry, unknown owner
or scope mismatch withholds fund evidence. A verified fund with no runs is distinct from
a run with missing summaries. Only verified low or zero impact can qualify.

Bulk resolution requires modification permission and derives the actor from the authenticated
request. For each distinct nonempty ID, `SecurityMasterBulkConflictCommand` reads the open
record, live terms, trading parameters and impact again. It can dismiss equivalent values or
accept a challenger when the live winning field is verified blank. Governed field conflicts
remain with the workbench. The stores compare the assessed record during the atomic update
or under PostgreSQL's row lock. A changed row stays open. Batch results retain the original
order and per-item skips. There is no batch-wide transaction across external readers.

The three-conflict fixture still closes two records and skips one. The compatibility query
method forwards to the same command. A writer that lacks conditional resolution cannot
close a conflict through the bulk path.

## D4 · Corporate actions

Committed creation and identifier amendments select the active, unambiguous ticker at the
effective time. `CorporateActionRefreshQueue` owns a single consumer and up to 128 waiting
requests. Register one `ICorporateActionRefreshAdapter` before the host defaults to replace
the Polygon adapter. The adapter receives only security ID, ticker and cancellation.
An unavailable queue or provider produces a warning. Neither rolls back the canonical write.

Set `MERIDIAN_SECURITY_MASTER_CORPORATE_ACTION_REFRESH=false` to disable request-driven
refresh. Scheduled process-wide backfill has a separate switch and lifetime. On asynchronous
disposal the queue allows five seconds for completion. Shutdown reports pending work and
requests cancellation. A provider must honor the token. This queue is best effort, so a
process crash can lose pending requests. Operators can run the existing backfill to recover.

## D5 · Instruments

`BondInstrumentRegistration` owns the reference store, admitted reference reader, exercise
evidence, policy, independent verification and calculated schedule registration. Admission
still reads the canonical asset class before the bond row. The host selects the version
effective for each accrual period before composing a schedule. A provider or client schedule
retains its own source authority.

Register a compiled `IInstrumentProjectionModule` by asset class. Declare only the calculated
source kinds the module can handle. A missing treatment, absent terms or changed security,
date, scenario or source evidence blocks the result. Capturing a receipt requires a supported
versioned model. Historical replay still uses its pinned kernel. A synthetic calculator can
be tested without registering a new production asset class. It grants no admission or
accounting authority. Journal construction stays with existing accounting mappers and the
ledger writer. `InstrumentProjectionBoundaryTests` checks compiled module dependencies.

The four annual coupons on the fixture for a principal of 1,000,000 fall on 1 January in
2027 through 2030. A 5.123456785% rate gives 51,234.5679 per period with the existing
four-place rounding. Principal is paid once at maturity. The separate amended-rate case
replays the two earlier coupons at 5% and the later pair at 6%.

## Verification and rollback

Run the `ModularityBaseline` category, `ReconciliationProjectionServiceTests`,
`ReconciliationRunServiceTests`, `FileReconciliationBreakQueueLineageTests`,
`WorkstationEndpointsTests`, `SecurityMasterInstrumentPassportTests`,
`SecurityMasterServiceSnapshotTests`, `SecurityMasterCashFlowValidTimeTests` and the
architecture tests. Use `buildctl gated-tests` to select PostgreSQL fixtures, including
`PostgresSecurityMasterConflictServiceTests`, against a disposable instance.

There is no schema migration, second writer or automatic backfill. Disable the refresh queue
or remove an optional registration to isolate a failing adapter. Revert the affected
registration and implementation together to roll back a pilot. Keep the current permission,
ownership and conditional-write checks in any rollback of the bulk route. Retained receipts,
run history and canonical amendments stay with their current stores.
