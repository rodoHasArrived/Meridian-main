# Contract Compatibility Matrix

**Status:** canonical  
**Owner:** core-team  
**Reviewed:** 2026-12-16

Scope: workstation contracts and shared service/ledger interfaces consumed by workstation APIs.

This matrix defines compatibility commitments for:

- `src/Meridian.Contracts/Api/UiApiRoutes.cs`
- `src/Meridian.Contracts/Workstation/`
- `src/Meridian.Strategies/Services/`
- `src/Meridian.Ledger/`
- workstation endpoint payloads in `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs`

## Versioning Baseline

| Surface | Current contract baseline | Version signal | Owner |
| --- | ---: | --- | --- |
| `Meridian.Contracts.Api.UiApiRoutes` route constants | `v1` | route string + parameter-name compatibility | API + UI shared maintainers |
| `Meridian.Contracts.Workstation` DTOs | `v1` | additive DTO evolution + release notes | Application + UI shared maintainers |
| `Meridian.Strategies.Services` service contracts | `v1` | interface/member compatibility + migration notes | Strategies maintainers |
| `Meridian.Ledger` domain contracts | `v1` | public type/member compatibility + migration notes | Ledger maintainers |
| `WorkstationEndpoints` response/request payload contracts | `v1` | route + request/response shape compatibility | UI shared maintainers |

## Compatibility Rules

### Backward compatibility (required by default)

1. **Do not remove or rename public DTO/service/ledger members** in a minor release.
2. **Do not remove positional record constructor parameters** from scoped DTOs without a deprecation period, even when the generated property remains source-compatible for some callers.
3. **Do not remove enum members** from scoped DTOs or shared contracts without a deprecation period and migration notes.
4. **Do not remove workstation routes or change route parameter names** without a deprecation period.
5. **Additive-only payload changes** (new nullable/optional fields) are allowed in `v1`.
6. **Enum additions** are allowed only when callers can safely ignore unknown values.
7. **Service interface additions** must be additive and must not break existing implementations in the same release wave.

### Forward compatibility (required for clients lagging one release)

1. Clients should tolerate unknown JSON fields and preserve defaults for missing optional fields.
2. New request fields must be optional for at least one full deprecation window.
3. Endpoint handlers must continue accepting prior payload shapes during the deprecation window.


## Continuity DTO/API Route Change Policy (Run/Portfolio/Ledger/Cash-Flow/Reconciliation)

The following continuity contract families are shared between workstation clients and service boundaries:

- Run continuity DTOs (execution session/replay and run status payloads).
- Portfolio continuity DTOs (position, exposure, account summary, and snapshot payloads).
- Ledger continuity DTOs (entries, balances, posting snapshots, and ledger health summaries).
- Cash-flow continuity DTOs (cash ladder/event projections and run cash-flow projections).
- Reconciliation continuity DTOs and API routes (break queues, operator inbox/review routes, and sign-off projections).

Policy requirements:

1. **Additive changes are preferred.** New optional/nullable members are allowed when old clients can ignore them safely.
2. **Non-additive changes require migration notes.** Any DTO member removal, rename, type narrowing, enum member removal, route removal, or route parameter rename is treated as potential breaking continuity impact.
3. **Migration notes must be explicit.** For each non-additive change, add a dated entry in **Migration Notes** documenting:
   - impacted continuity DTOs/routes,
   - compatibility shim/deprecation window (or waiver reference),
   - downstream consumer action required (desktop, web, automation, or external integrations).
4. **PR evidence is mandatory.** PRs with non-additive continuity changes must include a contract-review packet artifact link plus a PR-body migration-note snippet summarizing consumer impact and rollout guidance.

## Deprecation and Migration Policy

| Change type | Minimum deprecation window | Required mitigation |
| --- | --- | --- |
| DTO/contract field rename or removal | 2 minor releases (or 60 days, whichever is longer) | Keep old field as alias/compat shim; document migration notes |
| Service interface signature change | 2 minor releases | Introduce parallel method or adapter; mark old path obsolete |
| Ledger public API removal/rename | 2 minor releases | Keep compatibility wrapper/extension and migration examples |
| Workstation endpoint route or payload break | 2 minor releases | Keep legacy route/payload handling and explicit migration steps |

**Emergency break policy:** same-release hard breaks are only allowed for security/compliance incidents and must include a release-manager waiver plus same-day migration notes.

## Required Test Gates for Contract Changes

Any pull request touching scoped surfaces must pass:

1. **Standard PR gates:** the build, test and format lanes behind `Meridian CI / quality-gate` (`.github/workflows/meridian-ci.yml`).
2. **Contract review packet:** `scripts/generate_contract_review_packet.py` for the same base/head range. The packet summarizes tracked surfaces, change category, migration-note status, and reviewer checklist items for the weekly interop cadence.
3. **Contract compatibility gate:** `scripts/check_contract_compatibility_gate.py` for the same base/head range. **No workflow in `.github/workflows/` runs this gate or the review-packet script today** (checked 2026-12-16), so run both locally and attach the output to the PR; the scripts take `--base`, `--head`, `--pr-body-file`, `--output` and `--markdown-output`. The gate flags public type/member/route removals, shared `UiApiRoutes` constant removals or value changes, scoped record constructor parameter and enum-member removals, and **new v1 required DTO fields** (non-nullable additions without null/default compatibility).
4. **Contract regression tests (required when contract code changes):**
   - targeted workstation contract serialization/deserialization tests,
   - strategy service interface compatibility tests,
   - ledger read/write snapshot compatibility tests,
   - workstation endpoint request/response shape tests.
5. **Cross-surface impact verification (required when shared DTOs/endpoints change):**
   - If consumer behavior changes, include backend contract tests plus at least one affected browser or WPF consumer test.
   - If no browser/WPF code change is needed, include an explicit no-impact note that names the checked consumers and why behavior remains unchanged.
6. **Migration-note gate (required for breaking changes):** matrix doc update + PR migration note declaration.

## Workstation Dashboard Compatibility Protocol (Readiness + Operator Inbox + Routing Metadata)

The browser workstation dashboard consumes shared workstation DTO/enum payloads from:

- `src/Meridian.Contracts/Workstation/TradingOperatorReadinessDtos.cs`
- `src/Meridian.Contracts/Workstation/WorkflowSummaryDtos.cs`
- `src/Meridian.Contracts/Workstation/WorkflowLibraryDtos.cs`
- `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs`

### Changes that require coordinated backend + UI updates

1. Any additive or breaking change to:
   - `TradingOperatorReadinessDto`,
   - `TradingAcceptanceGateDto`,
   - `OperatorWorkItemDto`,
   - `OperatorInboxDto`,
   - routing metadata fields (`targetRoute`, `targetPageTag`, `workspace`, `scope`), or
   - enum-like string fields consumed by dashboard decision logic (`overallStatus`, gate status, work-item kind/tone).
2. Any endpoint payload projection change for:
   - `GET /api/workstation/trading/readiness`
   - `GET /api/workstation/operator/inbox`
   - workflow/routing metadata responses used by the dashboard shell.

### Required test slice before merge

Run the narrowest contract-focused checks:

- `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~MapWorkstationEndpoints_TradingReadiness|FullyQualifiedName~MapWorkstationEndpoints_OperatorInbox|FullyQualifiedName~WorkstationContractSnapshotTests|FullyQualifiedName~WorkstationEndpointContractCompatibilityTests"`
- `npm --prefix src/Meridian.Ui/dashboard run test -- operator-readiness-console.view-model.test.ts trading-screen.view-model.test.ts`

### Approval rule

- If `WorkstationContractSnapshotTests` fingerprint changes, reviewers must treat it as explicit contract drift and require:
  - a paired dashboard update (or explicit no-op rationale),
  - updated/additional compatibility tests for the changed assumption, and
  - PR note confirming contract drift was reviewed by both backend and dashboard owners.

## Weekly Interop Review Cadence

Run the contract review packet before the weekly shared-interop review and attach the JSON/Markdown
output to the review notes or PR artifact bundle:

```bash
python3 scripts/generate_contract_review_packet.py --base origin/main --head HEAD --output artifacts/contract-review/<yyyy-mm-dd>/contract-review-packet.json --markdown-output artifacts/contract-review/<yyyy-mm-dd>/contract-review-packet.md
```

The packet is ready for cadence review when it has no blocking findings. For potential breaking
changes, that requires a matrix migration-note entry and PR-body migration notes; pass
`--pr-body-file <path>` when evaluating a pull request so the packet can verify those notes. A ready
packet is still a review input, not owner approval; record the owner decision and any follow-up in
the weekly interop notes and, when readiness status changes, in `kernel-readiness-dashboard.md`.
For v1 contract deltas, include the compatibility-gate output in the packet attachment and explicitly
confirm these assertions in the interop note: **(a)** no route removal/rename, **(b)** no required-field
regression for existing DTOs, and **(c)** additive-only enum/field evolution.
Pull request checks do not currently upload a `contract-review-packet` artifact or run a
contract-compatibility job; the workflow this page used to name (`pr-checks.yml`) no longer exists.
Until a workflow runs the gate again, paste the Markdown packet into the PR body so reviewers can
inspect tracked surfaces and blocking findings.

## Weekly Interop Owner Decisions

| Review date | Packet evidence | Gate result | Owner decision | Follow-up |
| --- | --- | --- | --- | --- |
| 2026-04-27 | `artifacts/contract-review/2026-04-27/contract-review-packet.json` and `artifacts/contract-review/2026-04-27/contract-review-packet.md` | Baseline packet for `origin/main...HEAD` had 0 tracked surface changes, no blocking findings, and `readyForCadenceReview=true`. | Shared Platform Interop owner approved and locked the weekly Wednesday shared-interop review cadence. Every cadence review must attach the generated JSON/Markdown packet, run the same-range compatibility gate, and record the owner decision before Wave 3/Wave 4 shared-contract work can claim readiness. | Run the next packet before the 2026-05-06 shared-interop review, and add migration notes plus PR-body evidence for any potential breaking contract change. |
| 2026-04-29 | `artifacts/contract-review/2026-04-29/contract-review-packet.json` and `artifacts/contract-review/2026-04-29/contract-review-packet.md` | Refresh packet for `HEAD~1...HEAD` captured the `StrategyRunContinuityStatus` DTO delta and confirmed no blocking removals (`readyForCadenceReview=true`). | Shared Platform Interop owner requires merge/release to stay blocked on the compatibility gate plus packet review while this continuity contract evolves. | Keep cadence by attaching this packet to the next interop review and rerun packet + compatibility checks for each follow-up DTO delta. |

## Migration Notes

Use this section for every potential contract-breaking change. Entries must be append-only.

- 2026-04-21: Established initial compatibility matrix and CI policy gate for workstation contracts/services/ledger/endpoints. No runtime break introduced in this change.
- 2026-04-25: Wired the contract compatibility gate into `.github/workflows/pr-checks.yml` so pull requests and releases both enforce the matrix. No runtime contract break introduced. *(Superseded: as of 2026-12-16 that workflow no longer exists and no workflow runs the gate.)*
- 2026-04-26: Expanded the compatibility gate to detect scoped record constructor parameter and enum-member removals, with focused Python regression coverage. No runtime contract break introduced.
- 2026-04-26: Added `UiApiRoutes.cs` route constants to the compatibility scope and gate heuristics so shared route removals or string changes require migration notes. No runtime contract break introduced.
- 2026-04-26: Added additive trading-readiness control evidence fields (`TradingControlEvidenceDto`, `TradingControlReadinessDto.RecentEvidence`, explainability counts, and warnings) plus `OperatorWorkItemKindDto.ExecutionControl`. Older clients can ignore the new payload fields; enum-aware clients should treat the new work-item kind as an execution-risk blocker.
- 2026-04-26: Added additive operator-inbox route `GET /api/workstation/operator/inbox`, `OperatorInboxDto`, and optional navigation fields on `OperatorWorkItemDto` so desktop/web consumers can open shared readiness and reconciliation work items from one queue. Older clients can continue reading readiness `WorkItems` without consuming the new route or optional fields.
- 2026-04-27: Added `scripts/generate_contract_review_packet.py` as the repeatable weekly shared-interop review artifact for tracked contract changes. No runtime contract break introduced.
- 2026-04-29: Updated `StrategyRunContinuityStatus` with additive `HasFills` coverage and tightened continuity warning-code expectations for run-centered readiness consumers. Older clients that do not read `HasFills` should continue defaulting to `false`/missing-field handling and can ignore unknown warning codes; consumers that branch on continuity warnings should treat new codes as additive and map unknown values to their existing generic warning UX.
- 2026-04-29: Merge/release cadence now explicitly depends on passing both `scripts/check_contract_compatibility_gate.py --base <base> --head <head>` and the same-range `scripts/generate_contract_review_packet.py` review packet before owner sign-off.
- 2026-05-19: Extended execution shared DTOs in `Meridian.Execution.Sdk` with additive option-contract identity, multi-leg echo fields, and normalized execution diagnostics (`ExecutionReport.OptionContract`, `ExecutionReport.Legs`, `ExecutionReport.Diagnostics`, plus optional `OptionContract` on `OrderRequest`/`OrderLeg`). This is additive-only for JSON/object consumers; existing callers can ignore the new nullable fields while readiness/inbox surfaces may begin consuming `Diagnostics.Category`, `Severity`, and `RecommendedAction` for operational triage.
- 2026-05-19: Added Interactive Brokers canonical payload mapping and provider enum translation coverage for account, position, order, execution, and instrument-facing payload fields consumed by shared API/read-model surfaces. The translation table now centrally maps provider `order status`, `order type`, `time-in-force`, `side`, and `asset-type` values; unknown provider enum values are handled via deterministic fallback defaults (accepted/market/day/buy/equity) to prevent shared-contract breakage while preserving the original provider value in `ib.unknown.*` metadata when mutable metadata is available. Compatibility assumption: existing consumers must continue treating unknown/extra metadata keys as additive and should not hard-fail when new provider values appear.
- 2026-05-19: Added TradeStation payload mapping modules for canonical brokerage account/position/order/fill DTOs plus deterministic enum translation (unknown status -> `PendingNew`, unsupported side/type -> explicit failure). Added strict readiness projection validation for required shared fields (`OverallStatus`, `SnapshotVersion`, `AcceptanceGates`, and `EvidenceCompleteness`) so incomplete trading-readiness payloads fail fast instead of projecting partial operator posture. Changes are additive; no route removal, DTO member removal, or enum-member removal was introduced.
- 2026-05-19: Extended compatibility-gate coverage with regression tests so v1 compatibility workflows now fail when DTO deltas introduce new required fields; the shared interop packet must now explicitly attest no route removals/renames, no required-field regressions, and additive-only field/enum changes.
- 2026-05-19: Documented v2 deprecation-window policy hook: any planned v2-only required-field or route-shape break must be pre-registered in this matrix with a dated migration note and at least a two-minor-release (or 60-day) coexistence window unless a release-manager emergency waiver is recorded.
- 2026-05-27: Added `WorkstationEndpointContractCompatibilityTests` in `tests/Meridian.Tests/Ui/` to snapshot critical readiness/inbox/replay/report-pack DTO fingerprints, enforce enum member/value stability for backward compatibility, and assert additive-only top-level payload evolution for workstation readiness, operator inbox, and replay verification payloads. CI now fails contract lanes when these critical payloads drift without explicit snapshot/versioning updates and migration handling notes.

- 2026-05-27: Expanded evidence packet/workstation completeness contracts with additive diagnostics fields (`EvidenceCompletenessDto.BlockingIssueCount`, `WarningIssueCount`, `OrphanEvidenceIds`, plus matching `EvidenceCompletenessSummaryDto` counters) and retained-artifact canonical subject linkage (`EvidenceArtifactRefDto.CanonicalSubjectKind`/`CanonicalSubjectId`). Changes are additive-only; older clients may ignore new nullable fields but should treat new critical validation issues as blocking readiness/promotion gates.
- 2026-05-28: Added additive statement reconciliation workstation DTOs for source/run evidence, normalized positions/cash/transactions, match summaries, breaks, validation issues, and operator cases. The payloads are contract-only and transport-safe; existing clients can ignore the new DTO family until route surfaces begin returning it.
- 2026-07-03: Added contract-owned `InstrumentTypeDescriptorCatalog` metadata plus optional `InstrumentPassportDto.ClassificationProfile` carried by `InstrumentPassportClassificationProfileDto` for provider routing, validation, lifecycle, ledger, and risk hints. The existing `InstrumentType` enum values and positional `InstrumentPassportDto` constructor remain unchanged; older clients can ignore the optional profile while browser/WPF consumers adopt the additive fields.
- 2026-07-18: Added the additive Margin Control Center DTO and route family plus optional statement-preview activity, account-margin, tax-lot, borrow, and retained-evidence fields. Existing statement import members and routes are unchanged; older browser/WPF clients may ignore the new payload members and routes. New positional DTO parameters carry safe defaults so missing fields remain forward-compatible, while the updated browser consumes the shared route family directly.
- 2026-07-26: Renamed the canonical statement workflow and routes from “statement-to-report” to “statement reconciliation report” until the complete statement-to-delivery authority is available. The existing `/api/workstation/reconciliation/statement-to-report` start, status, resume, and artifact routes remain mapped as compatibility aliases over the same canonical workflow; `StatementToReportWorkflowService`, DTOs, and enum remain obsolete source/wire adapters with no second renderer or workflow. New clients should adopt `/api/workstation/reconciliation/statement-reconciliation-report` and the `StatementReconciliationReport*` contracts. Newly added DTO parameters are default-backed for additive v1 deserialization, while server-side scope, evidence, artifact-hash, close, approval, and release validation remains fail-closed. Keep the legacy aliases for at least the normal two-minor-release or 60-day deprecation window before any removal review.
- 2026-07-26: Added `durableReconciliationEvidence` to `ReportingDeploymentCapabilityDto` and the browser `ReportingDeploymentCapability` contract. The additive, default-backed field makes the mandatory PostgreSQL reconciliation-evidence authority independently visible instead of requiring clients to parse a component id; older payloads deserialize it as `false`, preserving fail-closed behavior.
- 2026-07-26: Corrected `GET /api/workstation/reporting` to be an independent, fail-closed Reporting capability. A successful response is now the direct `WorkstationReportingPayload`, including `deploymentCapability`, rather than a `WorkstationAccountingPayload` wrapper or fabricated fallback; unavailable deployment authority or read state returns `503 Service Unavailable`. `GET /api/workstation/accounting` remains a `WorkstationAccountingPayload` and may continue embedding its Reporting summary. This is an intentional response-shape correction at the Reporting route: the in-repo browser client accepts both the direct payload and the legacy accounting envelope during the normal two-minor-release or 60-day migration window, while external consumers must adopt the direct shape and handle `503` as a deployment blocker.
- 2026-07-26: Added `canonicalDeliveries` to `WorkstationReportingPayload`, with durable job identity, immutable release binding, and append-only provider/portal receipt projections from the tenant-scoped PostgreSQL reporting authorities. `deliveryAttempts` remains an optional compatibility-only field for legacy file-backed report packs and is empty in production composition; older clients may ignore `canonicalDeliveries`, while authority-aware clients should use it. `GET /api/fund-structure/reporting/runs` now returns the same canonical run/delivery history under a bound tenant/company scope. Legacy report-pack history/detail reads remain available only when their legacy repository is explicitly registered and otherwise return `410 Gone` with canonical-route guidance.
- 2026-07-26: Added exact statement-to-close scope evidence without replacing established v1 constructors: `StatementReconciliationAccountingScopeDto` is default-backed in statement workflow payloads, and `ReconciliationCaseworkCloseScopeDto` is init-only on the existing casework command. Older clients may omit both; the server resolves and verifies the authoritative fund, ledger-book, accounting-period, and as-of scope and fails closed when it cannot do so.
- 2026-07-26: Hardened statement replay without changing route or DTO shapes. Start probes the scoped canonical, scoped legacy, pre-scope canonical, and pre-scope legacy workflow identities, reuses exactly one verified retained snapshot, and atomically binds missing server-resolved accounting scope; ambiguity or identity/scope conflict fails closed. Queue replay validates an already retained destination-scoped break and no longer creates an unscoped compatibility case after a queue-commit/workflow-checkpoint interruption. Legacy IDs and storage locations remain compatibility inputs, while returned status, resume, and artifact routes remain canonical.
- 2026-07-26: Kept `POST /api/workstation/reconciliation/statement-imports/commit` and statement-fetch schedule routes as compatibility adapters over the canonical Statement Reconciliation Report workflow. `StatementImportCommitResultDto` adds nullable workflow ID/status route, Operations workflow ID, and exact accounting-scope fields; existing clients may ignore them, while authority-aware clients must require them before treating ingestion as retained casework. `StatementFetchScheduleDto` adds default-backed period and accounting-scope fields, and the upsert DTO adds nullable period inputs for wire compatibility. Saving or running a schedule now requires server-verified tenant/company ownership, an exact period, and resolved fund/book/accounting-period scope. Retained legacy unscoped schedules intentionally fail closed before remote fetch or raw ingestion until re-saved with authoritative scope.
- 2026-07-27: Kept Reporting routes, DTOs, and `Pdf`/`Xlsx`/`ClientPackage` format values unchanged while removing the parallel partners-capital projection renderer. New capital-account PDF and XLSX artifacts are selected from the exact checkpoint-bound pair produced by the existing `LedgerClientReportExportService`/`FinancialReportDocumentRenderer` seam; `ClientPackage` still retains both documents atomically. Already released immutable artifact bytes remain readable and are never rerendered in place. An unreleased legacy capital-account run that lacks the signed ledger-presentation binding must be regenerated as a new governed run, reviewed, and approved rather than mutating its retained identity. Reporting capability consumers may also see additive `release-consistency`, `reconciliation-casework`, `scheduling-worker`, and `delivery-worker` component ids and should continue treating unknown not-ready components as blockers.
- 2026-08-03: Added server-resolved `CoveredCallRunScope` overloads to `ICoveredCallBacktestService` and tenant/company ownership to covered-call persistence and routes. The prior unscoped interface overloads remain source-visible and obsolete but deliberately throw `NotSupportedException`; silently routing them to a global run store would recreate a cross-tenant disclosure. Browser consumers keep the HTTP route shapes and use authenticated workstation context. Run/list/status/result reads accept `ViewStrategies` or `ManageStrategies`; start/cancel require `ManageStrategies`. Start now applies item/value/aggregate evidence budgets and requires a strict production-shaped `evidence://evidence-vault/{vaultId}` whose manifest resolves in the authenticated scope before queue admission. Retained runs from the former global `covered-call-overwrite` namespace are not automatically exposed or rebound because their ownership cannot be proven; operators must rerun the backtest under the intended authenticated company. There is no WPF covered-call consumer. These are security fail-closed behavior breaks and require release-manager acknowledgement under the emergency-break policy before release.
- 2026-08-03: Backtest Studio and Strategy Designer declarations now fail closed unless they include a nonblank strategy identity, at least one operator acceptance requirement, and at least one categorized retained URI reference. `BacktestStudioRunOrchestrator.StartAsync` throws `ArgumentException` before invoking an engine when a direct caller omits that declaration set. Existing Strategy Designer JSON remains parseable because the new lists are default-backed, but the workstation route now returns `400` when they are absent; it also requires exactly one captured canonical result, while the current production compiler captures none, so that entrypoint is intentionally unavailable rather than reporting false success. The established positional constructors and `Deconstruct` methods remain source-compatible. `StrategyRunEntry.Start` retains its established overload slots; evidence-aware creation uses `StartWithEvidence`, and durable replay accepts verified legacy, v2, or evidence-bound v3 input hashes without allowing immutable inputs to change during canonicalization. These are intentional fail-closed runtime behavior breaks and require release-manager acknowledgement under the emergency-break policy before release.
- 2026-08-03: `StrategyRunDetail` adds a default-empty read-only `AcceptanceChecklist`, and `StrategyRunPromotionSummary` adds nullable `PromotedAt`; older JSON consumers may ignore both. A checklist item becomes Ready only from a durable approved promotion with operator/time/audit authority, its canonical checklist id, keyed evidence exactly matching the retained source run, and an exact same-scope Paper child with matching parent and strategy identity. Existing promotion route shapes are unchanged, but Backtest-to-Paper approvals that omit the four canonical checklist ids or keyed source evidence now return `400`, and the Strategy browser action uses `/api/promotion/approve` rather than generic paper-session creation. Strategy review packets now require tenant+company scope plus `ViewStrategies` or `ManageStrategies`; Trading resolves scoped run lineage. These are intentional fail-closed behavior breaks and require release-manager acknowledgement.
- 2026-08-03: Added tenant/company scope to Evidence Vault identities, manifests, documents, query DTOs, and the scoped `IEvidenceArtifactStore` read/review overloads. Legacy unscoped interface and concrete `FileEvidenceArtifactStore` method slots remain source-visible, obsolete, and fail closed. All new manifest/intake writes require complete scope at the storage boundary. Existing JSON shapes remain parseable, but Evidence Vault search, list, manifest, packet/graph, and review operations return no record or reject the operation when authoritative scope is absent or mismatched. HTTP reads require `ViewReporting`; validation/export/intake require `ManageReporting`; document review requires `ApproveReporting`, and actor/scope fields are server-owned. Previously retained identities without provable tenant/company ownership are intentionally invisible; do not infer or bulk-backfill ownership. Re-ingest or re-export the original evidence under the authenticated tenant/company, then relink the resulting vault identity. External HTTP intake no longer accepts server-local file paths or caller-supplied initial extraction/reviewer authority; upload bytes (or use the trusted internal statement-import adapter) and perform review through the authenticated review route. Browser consumers were updated; WPF has no direct Evidence Vault intake consumer. This is a security fail-closed behavior break and requires release-manager acknowledgement under the emergency-break policy before release.
- 2026-08-03: Statement-to-Evidence-Vault projection now treats retained artifact bytes as the replay authority and can reconstruct the canonical statement projection after the original local source disappears. Route and DTO shapes remain unchanged. A legacy statement record without readable retained bytes cannot be promoted by path fallback and must be re-imported so a new scoped vault identity and durable byte authority are retained.
- 2026-08-29: Corporate-action source decisions are now gated on the authoritative scope fan-out authority instead of a hard-disabled constant. Route and DTO shapes are unchanged. `POST /api/security-master/corporate-actions/source-proposals/{proposalId}/reject` now requires workstation tenant/company scope like its accept counterpart, and both decision routes answer `503` with the standing fan-out reason where no authority is composed — the same status and detail the routes returned before, so existing clients see no change in that posture. Where the authority is composed, a decision is applied only when the affected set is exactly one scope owned by the caller; a fan-out that reaches another tenant or none of the caller's scopes answers `403` (`corporate_action_scope_mismatch`) and one spanning several scopes answers `422` (`corporate_action_downstream_authority_required`). Narrow acceptance scope fields (fund, account, portfolio, custody, ledger book, period, basis, currency, jurisdiction) remain caller-forbidden and are now server-resolved from the assignment authority and stamped on the acceptance command, so retained cases carry exact scope that callers never asserted. `IFundAccountStore` adds `QueryAccountsAcrossTenantsAsync`, a default-throwing member that only the fan-out authority calls; existing implementations remain source-compatible and fail closed rather than returning a caller-scoped list that would read as a complete cross-tenant answer.
- 2026-10-27: Refused Security Master creates and term amendments now answer `400` instead of `500`, with the refusal reason as the Problem Details `detail` where the `500` carried only "An unexpected error occurred.". The change covers `POST /api/security-master`, `POST /api/security-master/amend`, `PUT /api/security-master/{securityId}/terms/{blockKey}`, `PATCH /api/security-master/{securityId}/preferred-equity-terms`, `PATCH /api/security-master/{securityId}/convertible-equity-terms` and the legacy `PATCH /api/security-master/equities/{securityId}/preferred-terms` alias. A refusal is a write the node declines for the terms it was asked to write or for the state of the stored record (for example `security_inactive`, an invalid stored identifier set, or what re-serializing it would do): terms readable but not writable under ADR-024, a missing or malformed term, an undeclared vocabulary value, an F# domain validation error, a profile failing catalog validation, or a round-trip guard naming the repair. It is raised as `SecurityMasterWriteRefusedException` and translated by a per-route filter. Routes, DTOs and `UiApiRoutes` are unchanged; the five routes that did not declare a `400` now do. Everything that is not a refusal keeps the response it had: a stored row the node cannot decode, a store failure, a duplicate create, and on `/amend` an unknown security or a stale amend (F# `version_conflict`), all of which still answer `500` on the create and amend routes. `/amend` compares the expected version only in the F# validator, so a stale amend whose patch the request mapping or a round-trip guard refuses now answers `400` with that refusal, and one that only the catalog validation or the resolved class's domain invariants would refuse still answers `500`; the term-block, preferred, convertible and legacy routes keep their `404` and `409`; deactivate, workbench, import and corporate-action responses are unchanged. Consumer impact (no action required): the browser's `createSecurityMasterEntry` caller in `settings-screen.tsx` now shows the reason as its headline through `describeApiError` in `api-errors.ts`, and `amendSecurityMasterEntry` has no caller; WPF's `SecurityAssetProfileWorkflowClient.CreateSecurityAsync` reports `HTTP 400` with the raw response body, and the shared Polly retry policy and circuit breaker on the desktop API client no longer retry the refused create or count it as a failure; `SecurityMasterEditViewModel` calls the service in process and is unaffected. External clients that retried `5xx` responses now stop at the first attempt, which is correct for a refusal that a retry cannot change.

- 2026-11-20: Removed the obsolete tenant-unscoped overloads that the 2026-08-03 entries kept source-visible: the four unscoped `IEvidenceArtifactStore` / `FileEvidenceArtifactStore` slots (`TryOpenManifestAsync(subjectKind, subjectId, fileName, ct)`, `TryOpenManifestByVaultIdAsync(vaultId, ct)`, `TryGetVaultIdentityAsync(vaultId, ct)`, `ReviewDocumentAsync(vaultId, documentId, request, ct)`) and the five unscoped `ICoveredCallBacktestService` overloads (`StartAsync`, `GetStatusAsync`, `GetResultAsync`, `ListRunsAsync(limit, ct)`, `CancelAsync`). The 60-day window had passed, no in-repo production caller remained, and every removed member already failed closed, so runtime behavior is unchanged. HTTP routes and DTOs are unchanged. Source callers must move to the scoped overloads that take `tenantId`/`scope` or `CoveredCallRunScope`; a recompile surfaces any remaining use as a missing-overload error. Separately, these fail-closed compatibility members had no dated entry here and are recorded as deprecated from today, so removal review is due no earlier than 2027-01-19: `FundAccountCloseReadinessService.GetAsync(Guid, CancellationToken)`, `LedgerAmountProvenanceService.GetAsync(Guid, string, CancellationToken)`, `ReportingRunCertificationService.Certify(...)` and `IReportingOrchestrationService.ExecuteDueSchedulesAsync(...)`. Because this is a public-member removal (Compatibility Rule 1), the release owner decides which release carries it.

- 2026-12-04: Deprecated `IAggregatePortfolioService.GetCrossStrategyExposure()` and `GetNetPositionForSymbol(string)` and their concrete implementations. Both methods retain their existing unscoped behavior and signatures for the two-minor-release service deprecation window. Use the account-authorized `GET /api/portfolio/exposure` and `GET /api/portfolio/symbols/{symbol}/exposure` routes for new workstation reads. The routes and response contracts are unchanged, so browser and WPF consumers need no changes.

- 2026-12-04: Brokerage position keys now bind to the retained account observation. Browser and WPF already round-trip the key returned by the blotter. Clients holding an older key must refresh the blotter before submitting a keyed action. Symbol-only brokerage close now needs `fundAccountId`. A stale or absent observation blocks sizing while paper routes retain their existing behavior. `AwaitingApproval` is appended to the order-status enum and existing numeric values are unchanged. New Covered Call approvals require retained option-inclusive economics. Previous decisions and historical results remain readable, and clients that post a new decision against an older result without that coverage must rerun the backtest first.

- 2026-12-14: Removed two duplicate source-level surfaces; no HTTP route, DTO, serialized contract or persisted value changes. (1) `Meridian.Ledger.CurrencyCodeCatalog`, a static wrapper whose six members forwarded to `Meridian.Core.ReferenceData.CurrencyCodeCatalog` unchanged; source callers add `using Meridian.Core.ReferenceData;` and keep the same member names. (2) The OMS/EMS handler copies: `Meridian.Ui.Services.Services.Integrations.OmsIntegrationApiHandler`, its `AddOmsIntegrationApiHandlers` extension, and `Meridian.Ui.Shared.Services.OmsIntegrationService` with its internal `InMemoryOmsIntegrationApiHandler` were line-for-line duplicates. The single implementation is now `Meridian.Ui.Shared.Services.OmsIntegrationApiHandler`, registered by `AddWorkstationSharedServices`; the `/api/oms/*` routes and `IOmsIntegrationApiHandler` are unchanged. Separately, Security Master's `Iso4217Currencies.Codes` now matches SIX List One as the Core catalog records it: `XAD` is recognised and the withdrawn `ANG` and `BGN` now raise the existing `SM_CURRENCY_NOT_ISO4217` warning. That rule is a warning and blocks nothing.

- 2026-12-15: Removed three unused source-level governance-gate copies; no HTTP route, DTO, serialized contract, persisted value or enforced decision changes. (1) `BacktestToLivePromoter.MeetsPromotionThresholds` and `EvaluatePromotionThresholds`, and F# `PromotionInterop.EvaluateBacktestPromotion`: use `PromotionService.EvaluateAsync`, or build a `PromotionPolicyInput` and call `PromotionInterop.EvaluatePromotionPolicy`. `BacktestToLivePromoter.CreatePromotionRecord` is unchanged. (2) `Meridian.Risk.Rules.DrawdownCircuitBreaker`, F# `RiskRules.drawdownCircuitBreaker` and `RiskInterop.EvaluateDrawdownCircuitBreaker`: the enforced guardrail is `Meridian.Ui.Shared.Services.DrawdownGuardrailRule`, and the `DrawdownCircuitBreaker` rule name and `/api/risk/rules/DrawdownCircuitBreaker/*` routes are unchanged. `RiskContext` loses `InitialCapital` and `MaxDrawdownPercent`, and `RiskInterop.CreateContext` loses the two matching parameters. (3) A private, never-called phase-gate copy in `ExecutionEndpoints`; `BrokerageOrderPlacementGate` is unchanged.

- 2026-12-19: Removed unwired execution position, cash and FX models and one multiplier-blind valuation; no HTTP route, DTO, serialized contract, persisted value or booked amount changes. Nothing in `src` constructed, registered or serialized any of them. (1) `IPosition.NotionalValue`, `ExecutionPosition.NotionalValue` and `Meridian.Backtesting.Sdk.Position.NotionalValue` returned `Quantity * lastPrice`, ignoring `ContractMultiplier` and percent-of-par quotation. Value a position with `LotQuantity.ValueAtPrice` (as `OpenLot.NotionalValue` does), or read the multiplier-aware market value from the portfolio (`IAccountPortfolio`, `ExecutionAccountDetailSnapshot`). (2) `Meridian.Execution.Derivatives` (`IDerivativePosition`, `OptionPosition`, `FuturePosition`, `DerivativeKind`) and `Meridian.Execution.Sdk.Derivatives` (`OptionDetails`, `FutureDetails`, `OptionGreeks`): options and futures are held as `ExecutionPosition` with `ContractMultiplier`, and futures variation margin is settled by `PaperTradingPortfolio.ApplyVariationMarginSettlement`. Market-data greeks (`GreeksSnapshot`) are unchanged. (3) `Meridian.Execution.MultiCurrency` (`IFxRateProvider`, `InMemoryFxRateProvider`, `FxRate`, `MultiCurrencyCashBalance`): no execution path converted currency through it. Reconciliation and posting FX stay on `IReconciliationFxRateProvider`. (4) The internal `OrderManagementSystem.CreateDeterministicFillId` compatibility entrypoint: call `PaperSessionFillRecord.ComputeCanonicalFillId`, which it forwarded to.

## Pull Request Author Checklist

When your PR touches any scoped surface above:

- [ ] I confirmed whether the change is additive vs. breaking.
- [ ] I updated this matrix when compatibility behavior/policy changed.
- [ ] If breaking, I added a dated item under **Migration Notes** and concrete migration instructions in the PR body.
- [ ] I validated required tests for contract changes.
- [ ] I answered: “Is this behavior shared?” If yes, the behavior lives in shared contracts/read models/services, not duplicated in both web and WPF clients.
- [ ] For shared DTO/endpoint changes, I included paired cross-surface tests or an explicit no-impact evidence note.
- 2026-11-25: Removed the remaining `[Obsolete]` compatibility surface. Breaking for retained callers: the pre-rename `/api/workstation/reconciliation/statement-to-report` start, status, resume and artifact routes with `UiApiRoutes.ReconciliationStatementToReport*`, `StatementToReportWorkflowDto`, `StatementToReportArtifactDto`, `StatementToReportWorkflowStatusDto` and the `StatementToReportWorkflowService` adapter (use the `statement-reconciliation-report` routes and `StatementReconciliationReport*` contracts; workflows retained with pre-rename links must be re-read through the canonical routes); the Application-namespace `ISecurityResolver`, `ILivePositionCorporateActionAdjuster` and `PositionCorporateActionAdjustment` aliases with their adapters, type forwarders and constructor overloads (use the `Meridian.Contracts.SecurityMaster` contracts); `Meridian.Ui.Shared.Services.IReportingScheduleStore` and the `ReportingScheduleService` overloads that took it (use `Meridian.Reporting.IReportingScheduleStore`); the fail-closed stubs `IReportingOrchestrationService.ExecuteDueSchedulesAsync`, `ReportingRunCertificationService.Certify`, unscoped `FundAccountCloseReadinessService.GetAsync(Guid)` and unscoped `LedgerAmountProvenanceService.GetAsync(Guid, string)`; the `Meridian.Contracts.Services.ITradingCalendarProvider` alias; and the enum aliases `WorkspaceCategory.Research` / `DataOperations` / `Governance` and `UseCase.Research` (numeric values are unchanged; persisted state that stores the old member names as strings must use `Strategy`, `Data` or `Accounting`).
- 2026-11-25: Retired the `portfolio-cash-ladder-v1` engine (`LegacyPortfolioCashLadderEngine`). The cash-ladder query's `engineVersion` parameter and DTO shape are unchanged; an explicit `portfolio-cash-ladder-v1` request now returns a blocked ladder with no contributions instead of replayed v1 figures. Default (`portfolio-cash-ladder-v2`) output is unchanged and remains pinned by the golden fixture, whose v1 cases were removed.
- 2026-11-25: Removed import and emptiness APIs left without a production caller by the legacy-import removal: `ILegacyProviderCredentialImporter`, `ImportLegacyAsync` on `FileProviderCredentialStore` and `LegacyProviderRuntimeCredentialStore`, `IOAuthTokenVault.ImportOAuthTokensAsync`, and `IsEmptyAsync` on `IFundStructureStore` / `IFundAccountStore` and their PostgreSQL stores. No runtime behaviour change; the vault's `LegacyImported*` fields stay because current delete and ownership-migration paths still write them. The money-market and banking stores keep their own `IsEmptyAsync`.
- 2026-12-14: Added additive operator-worklist routes under `/api/workstation/operator/worklists` (`UiApiRoutes.WorkstationOperatorWorklists`, `WorkstationOperatorWorklistById`, `WorkstationOperatorWorklistItems`, `WorkstationOperatorWorklistPreview`) and new `OperatorWorklist*Dto` records. `OperatorInboxDto` and `OperatorWorkItemDto` are unchanged. No runtime contract break introduced.
