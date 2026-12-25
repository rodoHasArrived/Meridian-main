---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-CONTRACTS-WORKFLOWS
path: src/Meridian.Contracts.Workflows
status: active
owner_lane: Contract Compatibility
last_reviewed: 2026-12-24
---

# src/Meridian.Contracts.Workflows

## Purpose

Compiles the contracts that only accounting, reporting, application and UI projects use:
workstation payloads, API routes, ledger and intercompany workflow DTOs, fund-structure
JSON contexts and Security Master workbench contracts.

A public change to `Meridian.Contracts` recompiles every project in the solution. These files changed
in about half of the contract commits between 2026-12-14 and 2026-12-24, and a quarter of those commits changed
nothing else in `Meridian.Contracts`. Compiled here, a change to one of them leaves Domain, Core,
Storage, Ledger, ProviderSdk, Infrastructure and the F# libraries alone.

## Layer responsibility

References `Meridian.Contracts` and nothing else. `Meridian.Contracts` never references this project,
and neither do the lower-level projects named above, directly or through another project.
`ModuleMapDependencyDirectionTests` holds that rule.

## Key folders and files

- `../Meridian.Contracts/WorkflowContractSources.props` lists the files. Both projects import it, so
  each file has exactly one owner. The sources keep their paths under `src/Meridian.Contracts/` and
  their namespaces.

## Important workflows

- **Adding a contract.** A new file in `src/Meridian.Contracts/` belongs to `Meridian.Contracts`. Add
  it to the list when it uses a type from the list.
- **Using a listed type lower down.** When `Meridian.Contracts` or a lower-level project needs a listed
  type, remove that file from the list, with any file it depends on.
- Both mistakes show up as a compiler error that a type cannot be found.
- **Deploying.** Rebuild the host and in-process plugins together. The types moved to a new assembly,
  and `Meridian.Contracts` cannot forward to an assembly that references it.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-CONTRACTS-WORKFLOWS -->
| Roadmap item | Title |
| --- | --- |
| `W5-ACCT-001` | Accounting records and operational evidence |
| `W4-RPT-001` | Governed report pack readiness |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-CONTRACTS-WORKFLOWS -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Change rules

Reference only `Meridian.Contracts`. Do not add an `InternalsVisibleTo` between the two assemblies: a
file that needs the other side's internals belongs on that side. Do not list a file that reads an
embedded resource from its own assembly, such as `PanelWorkspaceCatalog.cs`.

## Related docs

- `docs/architecture/module-map.md`
- `docs/architecture/review-boundary-extractions.md`

## Validation

```bash
dotnet build src/Meridian.Contracts.Workflows/Meridian.Contracts.Workflows.csproj /p:EnableWindowsTargeting=true
python build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ModuleMapDependencyDirectionTests"
```
