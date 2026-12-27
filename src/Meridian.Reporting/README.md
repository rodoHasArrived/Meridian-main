---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-DESIGN-REPORTING
path: src/Meridian.Reporting
status: active
owner_lane: Workstation Shell and UX
last_reviewed: 2026-11-12
---

# src/Meridian.Reporting

The certified path declares its exact files through `ReportingArtifactDeclaration`. Rendering and compatibility downloads share physical format metadata. The [reporting guide](../../docs/architecture/modularity-reporting.md) lists the formats and release checks for each path.

New reconciliation receipt creation rejects reserved W14 preparer-assertion references in ordinary
approval fields. Historical receipt validation preserves the retained classification and bytes;
opaque reference text does not authenticate an independent reviewer.

## Purpose

Physical bounded-context module project for certified reporting runs, governed exports, template
catalogs, deterministic artifact declarations, immutable lifecycle/restatement contracts, secure
distribution contracts, Security Master-enriched report generation, NAV attribution, no-code
report-writer grid rendering, and reporting ownership conformance.

The Financial Statement Control Pack ties rows to the retained book population, including
realized and unrealized P&L and instrument detail. Final packs bind the selected hard-close
snapshot. An annual run can bind a fiscal close receipt using `fiscalYearCloseReceiptId`.
Use `comparisonPeriodId` on a final period run to include an earlier hard close from the same
book. Certification requires that the comparative journal population match the current opening
history. The pack retains the comparative snapshot and identifies its period in both exports.
Automatic paper fills are selected and placed by trade date (`JournalAccountingDate`), as in the close snapshot,
so a fill at 2027-01-01T00:30Z with trade date 2026-12-31 is December activity and part of January's opening.
Dataset rows and `gl-detail.csv` still show when it occurred. A population with such a fill retains
`PlacesFillsByTradeDate`; one retained without it replays by timestamp, exactly as it was certified.
When a run declares `bookFxSettlementSetId`, all required retained journal legs must verify
before certification. The XLSX and Parquet artifacts carry the same statement rows and controls.

Authoritative source checkpoints optionally retain a content-addressed complete ledger population.
New ledger captures use that population for period datasets and complete-history calculations,
including retained generated trial-balance amount bindings. Rendering and amount proof replay the
frozen journal/tax-relief inputs rather than rereading current journals. Historical-only postings
change the source checkpoint even when period activity rows are unchanged. Legacy runs without the
retained population cannot expose verified generated amount proof and require fresh certification.
`ReportingRetainedLedgerPopulationValidation` verifies the same payload, scoped journals, counts,
certified dataset, and source digest at every retained-manifest and artifact-production boundary.
Canonical parameter serialization repeats certification's ordinal external-dimension key ordering
on read-back, so PostgreSQL JSONB property ordering cannot change retained parameter bindings.
The existing normalized parameter bytes and hashes remain unchanged.
Retained validation also accepts the exact previous raw-dictionary serialization of the same
parameter DTO. It preserves the original frozen JSON and validates its original parameter and
snapshot hashes; changed keys, values, flags, casing or other fields do not match.

## Layer responsibility

This module belongs to the Design Module layer. Keep changes within that ownership boundary and update the registry if the boundary changes.

## Key folders and files

- `src/Meridian.Reporting` - registered source module root.
- `DefaultReportingTemplateCatalog.cs` - canonical investor statement, SEC filing, shadow NAV,
  performance, holdings, capital account, board packet, audit package, and certified-dataset
  template metadata.
- `ReportingTemplateRegistryService.cs` - versioned template drafting, formula validation,
  submission, independent approval/rejection, supersession, scoped lookup, and template rendering.
  `IReportingTemplateGovernanceStore.cs` is its storage port; the existing workstation file
  adapter retains the same snapshots. `ReportingAccessPolicyEvaluator.cs` owns policy
  normalization, validation, and caller/immutable-manifest access evaluation.
- `ReportingStarterKitCatalog.cs` - starter reporting-desk kit records that map operator
  archetypes to enabled template ids, hub layout ids, default periods, and draft schedule seeds.
- `ReportingContracts.cs` - reporting run, schedule, lineage, template, approval, manifest, and
  audit contracts.
- `ReportingIncomeComparisonEngine.cs` and `ReportingIncomeComparisonContracts.cs` - explained
  comparisons of explicitly selected retained report runs using `ReportSnapshotDiffEngine`, exact
  journal support, population scope changes, retained methodology definitions, and visible residuals.
- `ReportingGovernanceContracts.cs` - tenant-bound `Draft -> Validated -> InReview -> Approved ->
  Released` aggregates, maker-checker rules, governed restatement, and append-only audit contracts.
- `ReportingArtifactContracts.cs` and `ReportingArtifactDeclaration.cs` - immutable package,
  content-addressed artifact, access-audit, and deterministic output-declaration contracts.
- `ReportingReconciliationEvidenceContracts.cs` - exact close/reconciliation receipts, including
  item-level value, quantity, and cost-basis measures, unresolved blocked outputs, dispositions,
  approval lineage, and per-break evidence hashes.
- `ReportingDistributionContracts.cs` - opaque scoped grants, durable delivery jobs, leases,
  retries, provider receipts, and release authorization contracts.
- `ReportingOperationalStoreContracts.cs` - Reporting-owned schedule and legacy
  compatibility-store boundaries implemented by UI Shared or Storage adapters.
- `ReportingOrchestrationService.cs` - deterministic certified single-run execution, lineage
  rendering, approval transitions, retry/failure state, and run-store persistence handoff. Its
  retained batch due-schedule member is obsolete and fails closed.
- `ReportWriterGridEngine.cs` - governed no-code grid renderer for detail, pivot, Top-N,
  contribution, saved-filter, and formula-backed report-writer tables over explicit lower-level
  input rows.
- `ReportGenerationService.cs` - trial-balance report-pack generation with Security Master
  enrichment, lookup-quality classification, and asset-class section grouping.
  Human-readable logs replace line and control delimiters with spaces while preserving the original
  fund identifier in requests and reports.
- `NavAttributionService.cs` - fund/entity/sleeve/vehicle NAV attribution over ledger snapshots
  with optional Security Master classification.

## Important workflows

Template governance can run directly from this module through
`ReportingTemplateRegistryService` and `ReportingAccessQueryContext`, without referencing UI
Shared. Existing workstation registry and access-policy types delegate to the same implementation
and preserve their public signatures, DTOs, registrations, and tenant/company checks. The legacy
template store interface remains unchanged behind an adapter, including explicitly implemented
store methods. File storage and the template lifecycle retain their existing behavior; approving
a template does not approve or release a report run.

Investment-income comparisons use two explicit retained run IDs and a retained grid/metric.
`ReportingIncomeComparisonEngine` freezes both manifests and reuses `ReportSnapshotDiffEngine`.
Period, population, accounting basis, source/presentation currency, and book compatibility are
independent from arithmetic agreement. Missing scope or incompatible parameters cannot produce
`Reconciled`, including when movement and residual are both zero.

Additive Sum metrics use exact retained journal and line identities. Population contributions
require a retained row to be excluded by the opposite run's explicit scope; a newly observed
instrument alone is not evidence of a population change. Each line is explained at most once.
Changed retained metric/filter definitions can explain their measured effect on byte-identical
continuing lines, with both definitions, template versions, and before/after impacts retained.
This is mechanical attribution, not methodology approval. A template-version label alone, altered
journal bytes, or a joint new-journal/methodology effect remains unexplained. Optional quantified
`IncomeMethodologyEvidence` is accepted only when its exclusive unchanged lines and amounts verify.

The engine re-renders each supported metric cell from retained input rows. Offsetting unsupported
journal or rendered-cell changes remain explicit `Unexplained` contributions even at net zero;
these contributions are excluded from explained movement. Top-N, formula, and cross-tab measures
without a supported additive mapping remain unexplained. UI Shared persists the complete envelope
through the existing tenant-scoped content-addressed artifact store and serves retained support.
Comparison monetary values cross the browser API as canonical decimal strings, preserving every
retained digit without binary floating-point conversion. Generated JSON metadata covers manifest
cloning, methodology definitions, retained envelopes, and endpoint responses; earlier numeric
comparison artifacts remain readable without rewriting their content addresses.

Use this README to understand the module before editing source files. Update the registry when
validation, roadmap links, diagrams, or ownership changes. Reporting owns the immutable run,
artifact, governance, restatement, and distribution contracts plus deterministic orchestration.
UI Shared adapts authenticated workstation requests and server-owned accounting sources; Storage
implements PostgreSQL persistence. Browser and WPF remain thin consumers of shared DTOs and
server-returned action availability.
Canonical governance comparisons treat default and empty immutable permission/principal arrays as
the same empty authority set, matching persisted round trips while retaining ordered value
comparison for populated authority evidence.
The host reporting-schedule adapter is the only due-work discovery and lease authority. It resolves
the exact access scope, readiness, certification, and delivery handoff before calling
`IReportingOrchestrationService.ExecuteAsync` with one certified job contract.
Artifact declarations are not completion evidence by themselves. UI Shared renders the declared
PDF, XLSX, CSV, evidence, and deterministic preview bytes, verifies non-empty content and SHA-256
identity, and retains them in one immutable package. Final report readiness fails closed when exact
reconciliation evidence identifies an unresolved break; blocker evidence names the break, measures,
impacted outputs, and retained evidence hash.

Production reporting is also fail-closed at the workspace boundary. The independent
`GET /api/workstation/reporting` capability is ready only when PostgreSQL governance, artifact,
immutable close/reconciliation evidence, run, schedule, access-grant, delivery, and receipt stores
are active and their required tables, immutable-control triggers, operational lease columns,
checksummed migration-ledger key, and immediate predicate-compatible unique/idempotency keys pass
the schema probe. This includes migration 013's statement document and revision tables, its four
document/revision guard and append triggers, and the exact
`reporting-statement-reconciliation-authority:v1` compatibility marker; composition must also
resolve `PostgresStatementReconciliationReportAuthorityStore`. The exact PostgreSQL
accounting-period release-consistency gate, exact-scope
recipient destinations, the canonical client-document renderer, the configured durable
ledger-presentation source, atomic grant-use/download-receipt accounting, the current process's
successful managed Reporting migration receipt, and successful ledger, fund-account, and
fund-structure migration receipts are also required. Startup must integrity-reload the canonical
reconciliation queue used by statement
casework, Operations Continuity, hard close, and Final certification; both the reporting schedule
worker and secure delivery worker must have valid options and be running. File-backed run, schedule,
custom-template, and starter-kit stores remain local/development compatibility and do not satisfy
the capability. Legacy file workflow and delivery-history repositories are not registered by the
default host and remain available only to explicitly constructed compatibility callers. Production
composition requires a
Reporting or documented ledger PostgreSQL connection and does not silently substitute those file
stores. With a database configured, checksummed Reporting migrations and the casework integrity
probe finish before the HTTP host and hosted workers start; an unreachable database, migration
failure, or corrupt casework snapshot stops startup. Other incomplete authority leaves production
reporting `Required/NotReady` and its reads/mutations service-unavailable. Local/development may
start on file compatibility stores with a degraded reporting lifecycle, but those stores still do
not make authoritative Reporting routes ready.

Capital-account `Pdf`, `Xlsx`, and `ClientPackage` outputs all use the exact checkpoint-bound
`LedgerFinancialReportPack`. UI Shared passes that pack intact through the existing
`LedgerClientReportExportService` to the registered
`Meridian.Documents.FinancialReportDocumentRenderer` and receives the canonical PDF/XLSX pair from
one in-memory package build. A standalone `Pdf` or `Xlsx` declaration retains only the matching
canonical document; `ClientPackage` declares and retains exactly one `<runId>.pdf` and one
`<runId>.xlsx`. The producer applies the Reporting declarations, byte lengths, and SHA-256 hashes;
it does not rebuild partners-capital tables through a parallel renderer. Release and distribution
treat the `ClientPackage` primary pair atomically: neither a missing, duplicated, PDF-only, nor
XLSX-only subset is releasable or deliverable.

`ReportingGovernanceService.ReleaseAsync` optionally consults `IBookOfRecordGuard` before any release
state check. A run whose `BookId` is a ledger book in shadow-mode onboarding (W11-SHADOW-001), or
a withdrawn shadow trial, is refused with a `ReportingGovernanceException`, which the endpoint maps
to 409. A host without the guard registered is unaffected.

The Statement Reconciliation Report endpoint is an intake adapter owned by UI Shared. It resolves
durable account/fund/book/open-period scope, retains statement and Evidence Vault evidence, starts
or reuses the exact Operations Continuity workflow, and publishes statement obligations into the
existing governed reconciliation queue. Its retained JSON/CSV artifacts are not a Reporting run,
governed artifact package, approval, release, or delivery receipt. Only a separately started,
readiness-approved run enters this module's certification and governance lifecycle, followed by the
shared client-document renderer and secure distribution after independent release.

The `capital-call-notice` template consumes only the exact investor's posted issuance journal.
Its generation operation uses one caller-supplied UUID, bound by the server to the authenticated
actor and exact tenant/company/entity/fund/book/currency/call/investor/selected-commitment scope. Replaying that
operation recovers the original certified manifest and retained package, including after restart
or a lost response, before querying current accounting inputs. A deliberate regeneration requires
a new UUID. PostgreSQL run-store create claims fence competing hosts; file-backed compatibility
stores cannot run this operation. Each notice addresses one complete posted commitment installment;
an investor with multiple commitments in one call receives separate notices. An omitted legacy
selector is accepted for new generation only when the investor has one call installment, and a
retained omitted-selector operation keeps its original request hash for recovery.
UI Shared resolves the frozen call plan, approved commitment revision, and atomic posting receipt;
the authoritative source then filters by investor, capital account, call ID, commitment ID, and issuance kind and
checks journal identity and balanced call amount. Notice certification retains the call plan hash,
installment, dates, commitment revision and posted journal bindings. A deployment-owned
`PrivateCapital:NoticeRecipients` mapping explicitly connects tenant/company/fund/investor to a
Reporting user principal; investor IDs are never assumed to be user identities. Missing or
ambiguous bindings block generation. The same binding must declare `ReviewGroupPrincipalId`, an
internal Reporting group whose members can independently review and release the notice without
making the investor its approver. Each immutable notice audience is restricted to that one
recipient, the configured review group, and its operator owner, while the existing destination directory independently checks
delivery addresses. The existing Documents renderer produces the notice's PDF/XLSX pair. Generation
retains an actual reconciliation of the frozen installment to the posted journal, then returns a
governed Draft. This receipt makes no accounting-close claim and is independent of unrelated
mutable close casework. Its source branch verifies exact notice, investor, commitment and posted
source bindings. The named
operational-notice template can proceed through normal independent review, approval and release
while its accounting period is open; release rechecks its exact posted source, reconciliation,
recipient binding and immutable bytes under the existing period consistency fence. Other report
templates continue to require Final-certified parameters and committed-close evidence. Revocation
and delivery receipts remain authoritative. A call plan, posted issuance, generated notice,
released notice and delivered notice are distinct states.

## Run review evidence

`ReportingRunReviewEngine` reuses `ReportSnapshotDiffEngine` to compare retained report lines,
normalized parameters, and certified ledger fields against the latest earlier approved or released
revision of the same series, scope, period/as-of, book, basis, and currency. Missing retained grids,
source rows, ambiguous identities, and absent baselines remain explicit unavailable states. Numeric
cells retain decimal strings; percentage variance uses the absolute prior value and remains absent
when the prior is zero or missing.

UI Shared exposes `GET /api/fund-structure/reporting/runs/{runId}/review`. Browser approval sends
its `reviewEvidenceId` with the existing optimistic version. The server recomputes the basis,
rejects drift, retains and verifies the content-addressed envelope, and records its identity in the
approval decision/audit note. `GET .../{runId}/review/{reviewId}` replays retained evidence under
both runs' current access controls, independently of current source-manifest availability. The
optional request member preserves legacy client compatibility; browser approval requires the
review evidence. Existing clients that omit it retain the established approval contract.

Materiality policy is server-owned through `IReportingReviewMaterialityPolicyProvider`. The
registered configuration adapter reads the admin-controlled `MERIDIAN_REPORTING_REVIEW_POLICIES`
JSON array from the existing host configuration (or process environment for legacy composition).
Hosts can replace that DI interface with a durable policy registry. No policy or tolerance is
seeded. Each policy requires an id/version, exact tenant/organization/company/fund/book/period
scope, template id/version, currency, and explicit monetary grid/column identities. Each metric
can provide `absoluteVariance` and/or `relativeVariancePercent` as decimal strings; null means
that dimension is not assessed. Relative tolerance uses the absolute prior amount and requires
a nonzero numeric prior. Threshold equality stays within tolerance (`>` marks a breach), using
exact decimal coefficients for relative comparison without division rounding. Unknown or missing
inputs, uncovered monetary measures, incomplete line comparisons and unconfigured policies keep
the total material-change count null. Known breaches remain visible even when assessment is partial.

A configured policy has this shape; administrators supply their approved thresholds rather than
copying an application default:

```json
[{
  "policyId": "<admin-issued-policy-id>", "version": "<immutable-version>",
  "scope": {
    "tenantId": "<tenant>", "organizationId": "<organization>", "companyId": "<company>",
    "fundId": "<fund>", "bookId": "<book-guid>", "periodId": "<period-guid>"
  },
  "templateId": "<template>", "templateVersion": "<template-version>", "currency": "<ISO-code>",
  "metrics": [{ "gridId": "<grid>", "column": "<monetary-measure>",
    "absoluteVariance": null, "relativeVariancePercent": null }]
}]
```

Publish a new policy version when changing its approved thresholds. Review evidence retains the
full policy, including exact thresholds and version, in its content hash. At command admission, approval recomputes that
basis, rejects changed policy evidence, and names the admitted policy/version in the retained
decision receipt. A configuration reload after admission applies to subsequent commands; deployments
requiring atomic policy changes at commit should replace the provider with a transactional authority.
Browser defaults are never promoted to authoritative thresholds. Passport bindings for individual
arbitrary report-writer cells and general nonledger source revision attribution remain separate
capabilities. Run/snapshot evidence is exposed without inventing cell-level proof or causal explanations.

## Diagrams

`DIA-ASSURANCE-LOOP`

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-DESIGN-REPORTING -->
| Roadmap item | Title |
| --- | --- |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W4-RPT-001` | Governed report pack readiness |
| `W5-ACCT-001` | Accounting records and operational evidence |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-DESIGN-REPORTING -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.Reporting/Meridian.Reporting.csproj /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ReportingTemplateRegistryServiceTests|FullyQualifiedName~ReportPackWorkflowServiceTests|FullyQualifiedName~ReportingTenantIsolationTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ReportingOrchestrationServiceTests|FullyQualifiedName~ReportingGovernance|FullyQualifiedName~ReportingArtifact|FullyQualifiedName~ReportingSecureDistribution|FullyQualifiedName~ReportingRunCertification|FullyQualifiedName~ReportingTenantIsolation" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

### API and contract notes

`IReportingOrchestrationService`, `IReportingTemplateCatalog`, `IReportingSectionRenderer`,
`IReportingRunStore`, `IReportingScheduleStore`, `IReportingGovernanceRepository`, `IReportingArtifactStore`,
`IReportingArtifactCatalog`, `IReportingAccessGrantStore`, `IReportingDeliveryStore`,
`ReportGenerationService`, and `NavAttributionService` publish the Reporting module seams consumed
by UI Shared, Storage, browser, and WPF. A successful orchestration manifest remains a certified
Draft until the canonical governance aggregate validates, submits, approves, verifies exact retained
bytes, and releases it. Released state is terminal; approved restatement creates a newly certified
revision without changing its predecessor. Due schedules must enter through the host schedule
adapter; the obsolete batch method on `IReportingOrchestrationService` fails closed rather than
constructing an uncertified job contract. `ReportGenerationService` retains the canonical ledger dimension
envelope from dimensioned fund-ledger lines on generated trial-balance rows so downstream
report-pack evidence artifacts do not reconstruct accounting scope from account names or route
context. `ReportWriterGridEngine` renders governed template grid definitions without script
execution: row dimensions, column-field cross-tabs for pivot grids, aggregate
metrics, Top-N limits, contribution percentages, and bounded arithmetic formulas are evaluated
against the lower-level engine's input rows with structured warnings for missing or non-numeric
inputs. Governed HTTP callers do not supply those rows; the server resolves their certified source.
Metric bindings are checked against dataset field names before filtering. An absent metric field
produces a failed check in preview and a terminal audited failure in generation. Numeric aggregates
with no observations and empty pivot intersections render as blanks. Chart points for blanks carry
null values, while measured zeros retain their numeric value.
The canonical envelope now preserves optional `PositionId` alongside `InstrumentId`, keeping
same-security book positions distinct in generated reporting evidence without treating a projected
position or balance as an accounting fact. The immutable journal remains authoritative.
`ReportingDistributionContracts.cs` keeps durable delivery jobs, retry state, provider/audited
receipts, and opaque access grants bound to separate governed run and content-derived package
identities. A release authorization names exact artifact hashes and sizes; shared distribution
adapters must re-verify those immutable bytes before queueing and immediately before dispatch.
Contribution grids generate `contributionPercent` and `contributionAbsPercent` after aggregation,
using absolute metric exposure as the denominator so offsetting winners and laggards still produce a
signed and absolute percentage-of-P&L breakdown. Report-writer formulas can reference those generated
contribution fields without requiring authors to add duplicate metrics.
Saved grid filters are applied before aggregation, cross-tab expansion, Top-N, contribution, and
formula rendering. Rendered grids also include input/output
row counts, filtered-input counts, source-field lists, metric source mappings, formula dependency
lineage, filter lineage, data-dictionary fields, and validation checks so report-writer previews
and downstream exports can retain a source-backed audit trace without relying on UI-local proof
synthesis. Formula lineage includes brace references, bare identifier references, and `total(...)`
references, while the evaluator supports nested `abs(...)`, `min(...)`, `max(...)`,
`median(...)`, `stdev(...)` (sample standard deviation over at least two listed values),
`safeDivide(numerator, denominator[, fallback])`, `percent(numerator, denominator[, fallback])`,
`basisPoints(numerator, denominator[, fallback])`, `round(value[, decimals])`, and
`if(condition, whenTrue, whenFalse)` expressions for guarded P&L, exposure, contribution, return,
and basis-point calculations. Comparisons (`=`, `<>`, `<`, `<=`, `>`, `>=`) yield 1 or 0 and are
numeric only. Pivot columns are ordered alphabetically by label with blank labels last, and grids
with no metric to rank by order rows by their dimension values. `if` evaluates just the selected branch, so `if({mv} = 0, 0, {pnl} / {mv})` cannot
raise a division-by-zero warning. The same function list is mirrored by hand in
`ReportingTemplateRegistryService.IsFormulaFunctionIdentifier` and the dashboard's
`isReportWriterFormulaFunction`; update all three together. Custom formula grids
therefore retain the same source evidence that was used for evaluation, and formula data-dictionary
rows retain those source-field pointers while still marking the column as generated.
Bare references that contain hyphens follow one rule, shared through `ReportWriterFormulaReferences`:
the whole identifier is the field when a field of that name exists (`net-pnl`); otherwise the longest
known hyphen-delimited prefix is the field and the rest is read as subtraction (`pnl-fees`). Braced
references such as `{net-pnl}` are never split.
Generated Reporting run manifests also retain the report-writer grid
artifact metadata generated from approved template definitions, including grid title, kind,
artifact URI, dimension count, metric count, and formula count, while shared UI projections derive
validation summary counts from retained rendered-grid lineage and warnings so delivery packages and shared UI
read models do not need to parse artifact strings to explain no-code grid evidence. Authenticated
governed run and schedule endpoints reject caller-supplied dataset rows and resolve an approved
`DatasetSourceId` on the server. Lower-level render/orchestration contracts retain `DatasetRows` for
non-governed and compatibility callers only; they are not an authoritative certification input.
The certified manifest retains the server-resolved rendered grid columns, rows, warnings, and
lineage so generated run delivery artifacts can carry source-backed pivot, Top-N, contribution, and
formula output instead of only grid descriptors. Repeated generated runs
for the same job/as-of pair now retain a stable run series id, versioned run attempt ordinal, prior
run id, retry reason, and report-writer grid diffs generated by `ReportSnapshotDiffEngine`, so
downstream review surfaces can compare latest generated, latest approved, and prior line-level
output without inferring attempt history from a bare run id. Scheduled run contracts
can also carry a selected branding theme id and normalized `ReportBrandingThemeDto`; the resulting
manifest keeps that theme with generated report-writer packages so recurring PDF/XLSX/CSV
distribution can prove the firm styling used for the run. Run contracts and manifests can also
carry the resolved `ReportAccessPolicyDto`, allowing downstream delivery evidence to preserve
private, restricted group/company, or company-wide report entitlements for generic Reporting runs
instead of widening generated-run packages to a default audience. Reporting template families now cover
investor, SEC, shadow NAV, performance, holdings, capital-account, board, audit, certified-dataset,
and custom report packs; shared UI services layer schedule persistence, delivery history, template
grid render calls, and rendered HTML/PDF artifacts on top of those module contracts without moving
orchestration ownership out of Reporting. Starter reporting-desk kits remain catalog data in this
module: each kit references existing template ids, a default Reporting hub layout id, a default
period, and schedule seeds that UI Shared provisions through the normal schedule service as editable
drafts.

### Migration and archive notes

Reporting template metadata, run contracts, deterministic section rendering, orchestration,
approval transition, audit-entry, and run-store seams moved out of the legacy Application reporting
folder into this module. UI Shared and UI Services consume these module services but do not own the
reporting behavior. Report-pack generation and NAV attribution also moved from
`Meridian.Application.Services` into this module and now depend on the contracts-owned Security
Master query seam. Reporting operational-store interfaces also live here; PostgreSQL run and
schedule implementations remain Storage-owned, while file implementations are compatibility
adapters rather than production authority.
`IStatementReconciliationReportAuthorityStore` is the backend-neutral authority contract for the
existing statement-reconciliation workflow. Its full tenant/company/workflow scope is mandatory;
immutable input/evidence/history documents and mutable checkpoint/current-artifact mappings all
resolve to content-addressed Reporting identities. Storage owns the PostgreSQL implementation and
UI Shared owns the non-production file adapter and existing-workflow composition. A deployment is
not production ready from this contract or migration 013 alone: the probed tables, revision
controls, exact compatibility marker, and concrete PostgreSQL implementation must all be present.

## Change rules

Preserve the module boundary declared in `docs/source/data/source-modules.yml` and update the nearest docs when behavior or workflow semantics change.

## Related docs

- `docs/source/README.md`
- `docs/source/generated/source-module-index.md`
- `docs/architecture/module-map.md`
- `docs/reference/accounting-report-packs.md`
- `docs/operators/governed-reporting-operations.md`
- `docs/operators/statement-reconciliation-report-operations.md`

New certified source receipts use `meridian.reporting.snapshot.v2`. Their economic-definition digest
covers the classification, common terms, economic modules and provenance, and excludes the redundant
`LegacyAssetClass` and `LegacyAssetSpecificTerms` copies. Changing a legacy mirror alone cannot
change a new receipt; changing authoritative economics still changes its hash. Retained v1 receipts
remain immutable historical evidence and are not rewritten.
