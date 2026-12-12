# Documentation review on 2026-12-10

**Status:** archived
**Owner:** core-team
**Reviewed:** 2026-12-10

This dated review describes main at `23a5c7cde3b3d4f1c4a7e3b79fd70e0a5e04f6c0`. Use the
[Documentation Inventory](../documentation-inventory.md) for current folder ownership and the
[previous review](documentation-review-2026-12-08.md) for earlier findings and decisions.

The baseline had 1,311 tracked Markdown files, including 679 under `docs/`. It already had
audience indexes, generated registries, accepted architectural decisions, operating procedures and
retained evidence. The main weakness was in handoffs between those layers. Landing pages could
make stronger claims than their operating guides, and a command or green status could imply a
downstream outcome that the implementation did not produce.

## Investigation inventory

The review sampled active entry points across the repository and traced high-impact claims to
their owners. Dated evidence, archived ADRs and generated output were checked for ownership and
routing. Their historical findings retain their original baseline. The inventory measures the
reviewed surface and does not certify every individual page.

| Pass | Audience and owning source | Finding and decision |
| --- | --- | --- |
| A · Introduction | Evaluators and contributors. Root README, design charter and ADR-019. | Tighten readiness and client-composition claims, remove duplicate examples and route readers to current procedures. |
| B · Capabilities | Product and operations. Charter §5.5, module registry and operator guides. | Publish a route to the merged posted-balance investigation. Preserve bounded execution, financing and payment posture. |
| C · Architecture | Developers and reviewers. Project references, host composition, ADRs and storage code. | Route current client, provider, ledger, persistence and recovery boundaries from Architecture. Fix the root claim about WAL durability and client agreement. |
| D · Setup and deployment | Evaluators and operators. Start, preflight, ADR-019/020, lifecycle and recovery contracts. | Put environment choice and matching prerequisites ahead of setup commands. Point to coordinated database/file recovery and supervised installation. |
| E · Providers | Operators and integration developers. Capability catalog, adapter readiness, provider validation matrix and connector contracts. | Remove the compressed provider table from the root page. Give declarative daily-bar instances a route to their definition, revision and receipt contract. Leave active adapter updates with their owners. |
| F · Financial integrity | Controllers and reviewers. Statement dispatch, reconciliation workflow, posted balance engine and ledger store. | Separate CLI counts from queue publication, preserve explicit versus CSV-declared price basis, and distinguish arithmetic residuals from source quality. Keep posting and close approvals explicit. |
| G · API and SDK | API consumers and extension developers. Host handlers, route declarations and Provider SDK. | Correct CLI statement flag grouping and point readers to the connector contract. Retain the existing route map and defer changes to API pages under active PRs. |
| H · Contributor experience | Contributors. Start, Engineering, buildctl and the repository hooks. | Make first-run dependencies explicit and use the existing validation routes and source-hash policy. |
| I · Testing and CI | Maintainers and reviewers. Meridian CI, service-backed integrations and validation evidence map. | Read executed jobs and skips before claiming local, integration or provider verification. Identify AI critique and human review in the evidence. |
| J · Workflows | Operators. Common Workflows, provider backfill, statement report, reporting and recovery. | Make the backfill source explicit, route governed intake separately, add posted-balance investigation, and preserve the recovery set before a WAL intervention. |
| K · Organization | All readers. Ownership contract, documentation inventory, indexes and previous review. | Consolidate duplicate root examples and table entries as links. Publish this dated findings record from the existing documentation home. |
| L · Visuals | Evaluators. Workflow diagram, screenshot catalog, capture manifest and Actions runs. | Remove the diagram's apparent promotion-to-posting handoff. Clarify refreshed versus historical screenshots without rewriting the original capture evidence. |
| M · Readiness | Product owner. Readiness tracker, roadmap registry and decision evidence. | Treat the Windows x64 envelope as declared release scope. Preserve existing release blockers, acceptance states and generated registry outputs. |
| N · Historical records | Maintainers and reviewers. Historical ADR index and pinned archive. | Retain decisions, evidence dates and original files. Refer readers to current guides and identify the earlier screenshot manifest as a historical snapshot. |
| O · Automation | Maintainers. Documentation automation profiles, route and CLI reference checkers, generation and reviewed hashes. | Use existing checks. Consolidation removes duplicate prose that the generators cannot validate. Flag a screenshot provenance check as a follow-up. |
| P · Publication | Maintainers and operators. Sample configuration, credential operations and public-fixture policy. | Keep examples public or synthetic. Use authenticated procedures for tenant-scoped operations and avoid putting secrets in examples or evidence receipts. |

## Source and pull request evidence

- Backfill precedence is in `SharedStartupHelpers.BuildBackfillRequest`, `BackfillRequest.FromConfig`
  and `config/appsettings.sample.json`. The declarative connector contract and evidence work landed
  in [#4050](https://github.com/rodoHasArrived/Meridian-main/pull/4050) and
  [#4057](https://github.com/rodoHasArrived/Meridian-main/pull/4057).
- Follow `CommandServiceRegistration`, `StatementImportCommands`, `StatementCommands`,
  `StatementReconciliationService.CreateExternalStatementCases` and the
  `StatementReconciliationReportWorkflowService` row-case publication path for the two statement
  CLI handlers and the authenticated governed workflow.
- `CliArguments`, `CommandDispatcher`, `DryRunCommand` and the registration order explain why
  `--check-config` is not a registered command and the generic dry-run handler takes precedence
  over later commands. `CsvHistoricalBarImporter` owns CSV and flag price-basis precedence.
- `EventPipeline` documents producer-channel admission and handles WAL and sink flush separately.
  For posted balance results, see `PostedBalanceExplanationEngine`, `PostedPeriodComparisonService`
  and [#4102](https://github.com/rodoHasArrived/Meridian-main/pull/4102).
- The baseline incorporated the [design charter refresh](https://github.com/rodoHasArrived/Meridian-main/pull/4086),
  [earlier docs and route-citation work](https://github.com/rodoHasArrived/Meridian-main/pull/4089),
  [Alpaca historical admission](https://github.com/rodoHasArrived/Meridian-main/pull/4092),
  [Polygon options integrity](https://github.com/rodoHasArrived/Meridian-main/pull/4103),
  [web screenshot refresh](https://github.com/rodoHasArrived/Meridian-main/pull/4100) and
  [design-system guidance](https://github.com/rodoHasArrived/Meridian-main/pull/4109).
- The open PR review found adjacent changes in #4114 (servicer remittances), #4113 (backfill
  session evidence), #4112 and #4111 (treasury/account views), #4110 (desktop backtest composition),
  #4108/#4107/#4106/#4105/#4101 (provider evidence), #4093 (FIX drop copy) and #4087/#4080
  (ledger controls). Their specialist files were left with those PRs.

## Priorities for subsequent reviews

| Order | Open work | Impact, scope and verification |
| --- | --- | --- |
| 1 | Tie high-consequence API examples to methods, permissions, request/response types and refusal outcomes. Start with reconciliation, posting and provider acquisition. | A matching path alone gives weak evidence. Review per workflow after overlapping PRs settle, exercise authorized and refused requests with synthetic inputs, and request Level 2 review. Medium to large. |
| 2 | Reconcile the runtime CLI help and command routing. | The documented flag checker verifies declarations. It cannot prove dispatch. Test competing statement flags, unsupported source kinds and unhandled options with synthetic inputs before updating help. Medium. |
| 3 | Finish scoped reviews of accounting and storage documentation. | Review journal, valuation and tax-lot precision claims against tests and implementation. Refresh only the reviewed module hashes under the existing contract. Assess immutable evidence gaps separately. Large. |
| 4 | Align installed recovery and experimental deployment examples with the declared envelope. | Use disposable stores for backup, restore, startup, upgrade and rollback drills. Review the health probe discrepancy from the previous review with the deployment owner. Medium to large. |
| 5 | Publish browser refresh provenance with the exact promoted image hashes. | A successful capture run and an older checked-in manifest carry different evidence. Check that each promoted asset matches a capture and bind its route, data mode and commit. Medium. |
| 6 | Expand task guides where specialist docs still do most of the work. | Prioritize account setup and sync, backtest reproducibility, portfolio marks, cash and collateral, and execution evidence. Verify with seeded workflows and identify where independent operator evidence is pending. Medium per workflow. |
