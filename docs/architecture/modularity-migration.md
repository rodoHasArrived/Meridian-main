# Migration results and remaining compatibility owners

**Owners** Application composition, Workstation Shell, Accounting and Ledger · **Reviewed** 2026-12-27

Use the [module map](module-map.md) to find the current owner. The
[original traces](modularity-baseline.md) record the starting behavior.
The comparison uses the Phase 0 branch at `b8350aaf01` and the implementation
through `9fa78a3c8db2`, with the retirement changes in this revision. The
comparison counts the cost of the next extension. It excludes the one-time
cost of moving existing code.

## Repeat the five exercises

Use the same boundary for each exercise. Restrict a synthetic addition to the
test host. Count distinct existing production files that must be edited to
make the change, then count added production files, registration sites and
test files separately. A registration inside a test is one site in that test.
The before counts inspect the minimum change to the baseline source. The after
counts use the current fixture and registration paths. These are source-level
counts. They do not estimate time or changes required for a production rollout.

| Exercise | Existing production files, before → after | New production files | Explicit registration sites | Test files | Generated outputs |
| --- | --- | --- | --- | --- | --- |
| Change the shared validate-evidence label in all four workflows | 1 → 1 | 0 → 0 | 0 → 0 | 1 → 1 | 0 → 0 |
| Add a review-only revision to a test registry | 1 → 0 | 0 → 0 | 0 → 1 | 1 → 1 | 0 → 0 |
| Add a bank variance whose ID has no category prefix | 2 → 0 | 0 → 0 | 0 → 1 | 1 → 2 | 0 → 0 |
| Change the decision for a disputed winning value in preview and bulk | 1 → 1 | 0 → 0 | 0 → 0 | 1 → 1 | 0 → 0 |
| Admit a synthetic calculated treatment for a test instrument | 1 → 0 | 0 → 0 | 0 → 1 | 1 → 1 | 0 → 0 |

- **Workflow.** `BuiltInWorkflowDefinitionProvider` had four definitions of
  `EvidenceValidate`. It now has one in `EvidenceActions` and four memberships.
  `CoreExtensibilityContractsTests` reverses provider order. The library and
  catalog must agree. Conflicting definitions used to select different winners.
  They now fail before either consumer can use them.
- **Strategy.** The earlier factory and list entry lived in
  `StrategyEngineRegistry`. `StrategyEngineValidationServiceTests` now supplies
  a test provider alongside the existing versions. The unavailable covered-call
  revision still blocks a run. An actual [scaffold](../development/modularity-extensions.md)
  is a separate measurement. It adds a provider file, a registration file, one
  test file and one guide. All four are newly generated and reviewed. It edits
  no existing file. Adding a host opt-in is an explicit deployment decision.
- **Bank.** The old `ReconciliationProjectionService` produced checks while
  `ReconciliationRunService` maintained a bank ID set and inferred scope.
  `SyntheticBankCheck` and its registration in `ReconciliationRunServiceTests`
  carry scope and classification. A sweep difference of −40 counts as one bank
  break. Missing bank coverage remains visible. An empty input and a void-only
  input remain different.
- **Conflict.** One helper in the old workstation reader became one
  `SecurityMasterConflictAssessmentPolicy` in Application. The benefit is
  shared authority and conditional writes. The endpoint fixture still resolves
  two conflicts, skips the disputed value and leaves it open. Stale or foreign
  evidence cannot turn into a bulk write.
- **Instrument.** The earlier cash-flow service called its calculated core
  directly for current and retained-context calculations. Count one common
  dispatch edit. `SecurityMasterCashFlowValidTimeTests` registers its own
  instrument module. No edit to storage registration is needed. Only the
  declared treatment projects. `BondProjectionServiceTests` still checks the
  canonical class before reading a row and verifies principal and coupon at the
  fixed date. Registering a treatment confers no accounting authority.

### Rehearsal from a clean checkout

At `9fa78a3c8db2` the [strategy guide](../development/modularity-extensions.md)
produced exactly the four previewed files. A second invocation refused to
overwrite them. All four generated tests passed. They cover a missing required
input, duplicate ID and revision, exact replay, an unknown revision and a
request for paper mode. Removing the four files returned the checkout to its
original state.

For the five exercises, temporarily change the shared label to
`Inspect Fixture Evidence` and change the disputed nonblank pair in
`BuildRecommendation` from `PreserveWinner` to `ManualReview`. Adjust only
the corresponding two tests. Check the label in all four memberships and
both catalogs. Read the trust snapshot before submitting the bulk request.
The preview and the skip reason for the unchanged case must both say
`Conflict requires manual review.` The other two cases still resolve in order.
Run the strategy, sweep and instrument fixtures above alongside these cases.
All seven cases passed, including the three shared-action theory rows.
The temporary label and rule were discarded after the exercise.

The five F2 traces run twice per build using the [baseline commands](modularity-baseline.md#f2--regression-fixtures).
The workflow fixture now enumerates all three shared evidence actions. Supplement
it with collision tests, the strategy provider fixtures, the synthetic bank check,
conditional conflict tests and the synthetic instrument tests. Keep those
negative cases when changing an extension point.

## Where reuse pays off

Count actual consumers or implementations for the selected change. A test
fixture demonstrates the cost of adding one more, without increasing the
number of production integrations.

| Component | Demonstrated use | Boundary to keep |
| --- | --- | --- |
| Validated workflow registry | Two consumers, the workflow library and the extensibility catalog. Four workflows share the evidence actions. | One action definition can have several memberships. The registry cannot grant access. |
| Definition providers and reconciliation checks | Three built-in strategy providers and four mandatory check contributors in the workstation. | An additional test definition or check needs its own inputs. Neither can waive a prerequisite. |
| Workspace and reporting | Two clients, browser and Windows. Two report paths share format metadata and PDF page assembly. | Keep client interaction local. The certified declaration and the five compatibility download formats have separate authorities. |
| Statement ingestion | Six production parsers use the registry. CSV and OFX use mapped rows. | Format recognition and structural parsing stay with each connector. Only approved inputs can commit. |
| Bond opening balance | Two consumers, the quoted valuation and the comparison report. The projection context also reads the same dated factor evidence. | A legacy schedule with a different balance cannot establish a tie. Keep the contractual payment engine and accounting writes separate. |
| Scoped decisions | Pricing evaluates freshness and the PostgreSQL store verifies receipts. The matcher evaluates variance and the workflow verifies replay. | These two rules need different inputs. No shared rule interpreter or new approval path is warranted. |
| Retained history | Two run stores share the repository contract. Only the file store promises a restart. | Command and bulk receipts use the queue transaction. The readers need retained state, with no separate event delivery requirement. |

## Retire only disconnected code

The old nested `ReconciliationBreakBulkActionRequest` and
`WorkstationEndpoints.ApplyLegacyBulkBreakAction` were internal. Searching tracked
sources for both names found only their definitions and six direct helper tests.
No mapped route, desktop or browser caller, serializer or retained type depended
on either. The old queue `/bulk` URL was already unavailable.

The [route wiring report](../status/ui-route-wiring-report.md) follows all four
supported paths to the [browser API client](../../src/Meridian.Ui/dashboard/src/lib/api/statement-connectors.api.ts).
The scanner separates the feature registries from their callers, including
the nine modules split out of `workstation-endpoints.ts`. A declaration,
an example in a test or a longer name sharing a prefix cannot establish a
caller. The report lists unresolved mappings and helpers. Inspect those and
the host route tests before removing a route. A client reference alone cannot
establish that an operator can complete the workflow.

Use `UiApiRoutes.ReconciliationBreakBulkDryRun` and then
`UiApiRoutes.ReconciliationBreakBulkExecute`. Supply the reviewed preview ID,
preserve the reviewed input and retry with the original idempotency key. Read
the result from `UiApiRoutes.ReconciliationBreakBulkResult`. Each mutated case
retains an audit actor from the session. Assigning the case and beginning an
investigation are distinct. A comment retains its author and body. Terminal
transitions require dedicated evidence and authority.

`WorkstationEndpointsTests.BulkCaseworkMigration` exercises assignment, investigation,
comment, resolution, denied preview and execution, unknown commands and invalid
terminal transitions. `WorkstationEndpointsTests.BulkCasework` covers the
retired URL, changed versions, the preview requirement and per-case audit.
The [casework storage checks](modularity-persistence.md) reopen durable receipts
and verify lost acknowledgements and rollback. If a client still posts to the
retired URL, upgrade that client. Reintroducing an unreviewed write path would
bypass these controls.

## Compatibility inventory

| Owner | Keep and verify | Conditions for retirement or rollback |
| --- | --- | --- |
| [Registration](modularity-registration.md) | Built-in strategy revisions, legacy workflow IDs and aliases. Catalog and validation perform distinct operations. | Retire a revision only after identifying replay users. Restore producer and readers together. |
| [Domain](modularity-domain.md) | Run summaries without explicit scopes, compatibility query entry points, bond reference fallbacks and pinned schedule versions. | Keep readers until historical retention and every writer allow retirement. Drain refresh work before reversing composition. |
| [Workspace](modularity-workspace.md) and [clients](modularity-presentation.md) | Existing paths, permission metadata, nullable fields and both UI bindings. The route comparison covered 121 signatures. | Keep denied, unavailable and stale selection cases. Roll back child bindings together. Neither client may override a server blocker. |
| [Reporting](modularity-reporting.md) | Certified declarations, compatibility downloads, known legacy PDF digests and original delivery receipts. | Keep older package bytes. Drain leases. Never mint a new provider key to force a retry. |
| [Ingestion](modularity-ingestion.md) | CSV fallback, explicit IDs, original mapping fingerprints and sidecars predating that field. | Stop imports before changing writers. Never replace an existing sidecar with today's mapping. |
| [Economic evidence](modularity-economics.md) | Receipts without policy detail, earlier statement match artifacts and original input versions. | Retain compatible readers and versioned policies. Pause writes before a downgrade that could omit evidence. |
| [Persistence](modularity-persistence.md) | Original observed times, file snapshots and the separate transactional queue. | Isolate host roots. Preserve scope, revisions and receipts. Verify restart and replay after restoration. |

The file run store isolates tenants by host partition. The refresh queue
is best effort. Relay idempotency remains a provider requirement. No automated
test in this migration proves live provider access, physical crash durability or
production approval.

## Dependencies and file limits

The Phase 0 graph has 49 source projects and 212 direct edges in both Debug
and Release. No production project file or reference changed. The configuration
and cycle checks in `ModuleMapDependencyDirectionTests` and `ProjectReferenceGraphTests`
remain active. `BusinessAdapterBoundaryTests` now permits three exact imports,
down from four. D4 removed the direct Polygon refresh import. The
[exception list](modularity-baseline.md#f3--architecture-checks) retains the
Edgar ingest orchestrator, Polygon admission mapping and the fallback for the
trading parameters backfill. That fallback still implements the adapter's
`ITradingParametersBackfillService` and returns its report and result types.

**Two files left the baseline through decomposition.** The delivery service
now delegates output generation to a format writer and a document builder.
The accounting configuration view model delegates chart editing to a tested
child view model. The two additional caps removed for the fund reader and
accounting screen were already below 2,000 lines at Phase 0. The schedule
service also crossed below 2,000 lines. Its cap stays until the ordinary rule
provides the same 50-line margin. Five limits fell, including that one. No limit increased.

| Measurement | Phase 0 | After migration |
| --- | ---: | ---: |
| Entries in the file-size baseline | 46 | 42 |
| Files over 2,000 lines | 37 | 34 |
| Actual lines on the original 46 paths | 118,148 | 115,650 |
| Actual lines on the 10 touched paths | 26,942 | 24,444 |
| Actual lines on paths still listed at each revision | 118,148 | 109,998 |

These ten paths shrank by 9.3% in physical lines. Counts include changes
integrated through `eb3176e2beff`, including one additional line in
`workstation-endpoints.ts` from paper replay. They exclude unused cap space. The last row also drops files that left the baseline. It is
34.6% below the 168,123 lines at registration in
[W10-DEBT-001](../roadmap/data/roadmap-items.yml). That comparison includes
work before Phase 0 and does not establish a quarterly result. The product
registry remains with its owner.

| Tracked file | Baseline lines | Current lines | Old cap | Current cap |
| --- | ---: | ---: | ---: | ---: |
| `WorkstationEndpoints.cs` | 2,532 | 2,413 | 4,478 | 2,463 |
| `FundOperationsWorkspaceReadService.cs` | 454 | 466 | 4,696 | Retired |
| `ReportPackDeliveryService.cs` | 3,236 | 1,309 | 3,361 | Retired |
| `ReportPackRunReadService.cs` | 3,234 | 3,234 | 3,329 | 3,284 |
| `ReportingScheduleService.cs` | 2,215 | 1,985 | 3,372 | 2,035 |
| `workstation-endpoints.ts` | 2,053 | 2,056 | 2,093 | 2,093 |
| `accounting-screen.governance.view-model.ts` | 4,768 | 4,661 | 4,772 | 4,711 |
| `accounting-screen.tsx` | 1,933 | 1,938 | 2,108 | Retired |
| `accounting-screen.view-model.ts` | 4,442 | 4,443 | 7,201 | 4,493 |
| `AccountingConfigureViewModel.cs` | 2,075 | 1,939 | 2,097 | Retired |

The schedule service delegates evaluation, package preparation and attempts.
Those responsibilities have independent behavior tests. A partial-class split
alone receives no retirement credit.

Read the [packaging decision](modularity-extension-decision.md) before proposing
an external SDK or source generator.
