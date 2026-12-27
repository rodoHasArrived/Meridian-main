---
title: Repository-wide documentation review
status: active
owner: core-team
reviewed: 2026-12-21
audience: maintainers and contributors
---

# Repository-Wide Documentation Review — 2026-12-21

**Baseline:** origin/main commit `d9348c87` (merge of #4511).

This review follows the [2026-12-17 review](documentation-review-2026-12-17.md). It targets drift
introduced by the changes merged since then, most of them on 2026-12-21: a new F# pricing
project and a seven-PR bank statement pipeline (PR-11 to PR-17, #4508–#4539). Earlier dated
reviews remain the record of their own baselines.

## Assessment

The audience lanes, roadmap registry and generated references remain coherent. Generated views
(source module index, repository navigation, schema catalog and API references) had already picked
up the new work. The drift was in **hand-maintained** maps and guides that no check ties to source:

- `src/Meridian.FSharp.Pricing` had no row in the [module map](../architecture/module-map.md) or
  [project structure](../architecture/project-structure.md), so it had no documented layer owner or
  dependency rule. The [F# integration guide](../integrations/fsharp-integration.md), last updated
  2026-01-30, described only `Meridian.FSharp` and none of the other four F# projects.
- The [statement reconciliation guide](../operators/statement-reconciliation-report-operations.md)
  received a section from each of the seven bank statement PRs. Each section is accurate, but the
  guide gave no overview of the order of steps, and its introduction still described only broker
  and custodian intake.
- The root README's reconciliation row did not mention the bank statement workflow, and its F#
  design-choice row omitted pricing.

## Priority Portfolio

| Priority | Finding | Impact | Action |
| --- | --- | --- | --- |
| 1 | Bank statement steps could be read as doing more than they do. Publication, classification and the suggested journal each stop short of posting or resolving | Financial and operational misinterpretation | Added a lifecycle overview with a flow diagram and a "does not establish" column to the statement guide. Linked it from the README and the operator index |
| 2 | A source project had no layer owner in the module map | Architecture drift; dependency guards cite the map | Added a pricing-kernel row and a project-structure row; added a deterministic coverage check (below) |
| 3 | The F# guide covered one of five F# projects | Onboarding and extension friction | Added an F# project family table and a Mermaid reference graph, derived from the project files, with pricing unit conventions |
| 4 | README capability rows lagged source | Discoverability | Updated the reconciliation and F# rows and the snapshot date |

## Drift Prevention

`build/scripts/docs/check-module-map-coverage.py` fails when a directory under `src/` that holds a
`.csproj` or `.fsproj` is not named by the module map's layer table, exactly or by a trailing `*`
pattern, or when a table entry names a missing path. `tests/scripts/test_check_module_map_coverage.py`
reproduces the `FSharp.Pricing` omission and runs the check against the repository. The repository
script-test runner (`build/scripts/ci/run-script-tests.py`) picks up the test, so no CI workflow
changed. The check proves that each project is named. It does not prove that the layer rule is correct.

## Authoritative Evidence Used

- Project files: `src/Meridian.FSharp*/*.fsproj` and every `*.csproj` / `*.fsproj` that references
  an F# project.
- `src/Meridian.FSharp.Pricing/README.md` for the pricing unit conventions.
- `src/Meridian.Contracts/Api/UiApiRoutes.cs` (`WorkstationBankStatement*` routes).
- `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.DataUploads.cs` and
  `WorkstationEndpoints.StatementPublications.cs` for permissions, tenant and company scope, and
  the PostgreSQL `501` behavior.
- `src/Meridian.Application/Integrations/StatementPublicationCoordinator.cs` and
  `src/Meridian.Contracts/Integrations/StatementPublicationContracts.cs` for the five publication
  statuses and the staged → published / retryable transitions.
- `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationBreakAdjustment.cs`. It shows
  that the suggested bank journal is a read on open break detail and requires journal and casework
  access.

## Documents Updated

- `README.md`: reconciliation and F# rows, snapshot date.
- `docs/operators/statement-reconciliation-report-operations.md`: bank statement lifecycle overview.
- `docs/operators/README.md`: route to the lifecycle overview.
- `docs/architecture/module-map.md`, `docs/architecture/project-structure.md`: `FSharp.Pricing` rows.
- `docs/integrations/fsharp-integration.md`: F# project family.
- `docs/README.md`, `docs/documentation-inventory.md`: point to this review.

## Remaining High-Priority Work

1. The statement reconciliation guide is now close to 640 lines and mixes broker intake, bank
   statements and compatibility ingress. Consider splitting the bank statement sections into their
   own guide after the open reconciliation PRs land.
2. The F# integration guide's examples still cover only the market-data slice; add short,
   source-checked examples for the ledger and trading kernels.
3. Items 1–5 of the [2026-12-17 review](documentation-review-2026-12-17.md#remaining-high-priority-work)
   remain open.

## Independent Review Items

- The lifecycle table's "does not establish" column interprets accounting controls: posting,
  case resolution and close. It needs Level 2 review by the financial-operations owner.
- The coverage check is a new documentation guard. It changes no CI workflow, but it fails the
  script-test lane when a project is added without a module map row.
