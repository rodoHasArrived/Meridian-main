# Generated output delivery

**Status:** active; CI governance changes require human review before merge
**Owner:** core-team
**Reviewed:** 2026-11-26

Commit authored inputs and the generated documentation that needs review. CI generates mechanical
inventories and compiler output at the tested revision; contributors do not commit those files.
The `delivery` section of `build/scripts/maintained-generation-outputs.json` is the exact path
inventory. Unlisted files remain reviewable; adding a delivery rule requires whole-output write
authority and cannot encompass handwritten blocks or reviewed baselines.

| Output | Delivery and reason |
| --- | --- |
| `docs/status/wpf-screen-development-tracker.{md,json}` | CI artifact; source/evidence projection, including changes from C# alone. |
| Other declared operational status reports, handoff packets, TODO scans and workflow validation reports | CI artifacts; mechanical inventories. Exact files are listed in `delivery.ci_files`, not a directory wildcard. |
| `database/manifest/contracts.json` | CI artifact; source catalog with file fingerprints. Schema-control still compares reviewed database docs, dependencies, physical manifests and policy findings. Structural diffs reconstruct the contract baseline from pinned base source. |
| `docs/{source,roadmap}/generated/MANIFEST.json` | CI artifacts; mechanical registry/output digests. |
| `docs/generated/repository-structure.md` | CI artifact; the full file tree. Every pull request that added or removed a file changed it, so committing it made each merge to `main` conflict with every other open pull request. The doc-health dashboard skips all `delivery` outputs. |
| `docs/reference/source-api/` | CI artifact tree; public C# declaration pages regenerated from `src/`, so any public signature change rewrote them and they conflicted between parallel source PRs. |
| Dashboard `ui-api-routes.generated.ts`, `workspace-catalog.generated.ts` and `panel-workspace-catalog.generated.ts` | Generated on npm installation and before development, build and validation commands; included in CI evidence. |
| `src/Meridian.Ui/wwwroot/workstation/` | Build artifact; the browser lane validates emitted entrypoints/assets, and the hosted `verify-dotnet` job builds and validates its own same-run bundle before project evaluation. Packaging builds from source. The canonical served path is unchanged. |
| Actual source fingerprints | `artifacts/docs/source-hashes.json`; informational evidence, never acceptance of a review baseline. |
| `docs/source/generated/source-hashes/` | Committed reviewed source/README baseline, one file per module; regeneration must never mint review evidence. Module-specific review and freshness checks remain. |
| `docs/status/doc-health-dashboard.{md,json}` | Committed reviewed health-score baseline; keeps the severe-regression comparison available. It reports the score, rating and whole-percent ratios but no absolute counts, file lists or per-file entries: those changed with every added or removed Markdown file and put every open docs pull request into conflict after each merge. Each ratio has its own block so changes to different ratios merge cleanly. Counts stay in the generator's `--summary` output and the `artifacts/docs/doc-health-details.json` CI artifact. Files Git ignores do not count, so the result does not depend on which tools ran on the machine. |
| Roadmap/source narrative, database docs, public references, diagrams and generated blocks in authored docs | Committed for review, with deterministic freshness checks. Generated content does not authorize changes to surrounding prose. |
| `docs/generated/database/contracts/` and its diagrams | Committed for review. A contract's page follows from the first letters of its name, and pages carry no counts. With a fixed number of contracts per page, one new contract moved others across every later page. |
| `docs/status/coverage-report.md` | Committed hybrid document; handwritten suffix remains protected. It reports percentages, grades and undocumented items but no absolute item counts: the counts changed with every added public type and made the file conflict between most open pull requests. Counts stay in the generator's `--summary` output. |
| `database/manifest/dependencies.json`, `docs/generated/database/data-object-catalog.md` and the generated HTTP declaration block in `docs/reference/api-reference.md` | Committed for review, without aggregates. The dependency manifest has no `summary` counts or whole-file `fingerprint`; the data-object catalog lists classifications without object counts; the HTTP reference has no declaration or source-file totals. Every pull request that added a contract or endpoint rewrote those same lines, and they caused most conflicts between open pull requests even though the sorted node, edge and row lists merged cleanly. Counts stay in the schema-control report and the HTTP reference generator's console output. Rows link the source file without a line number: any edit above a route moved it, which rewrote rows for routes nobody had changed. |
| Generated tables in `docs/reference/*-api-authorization.md` | Committed for review, without route totals or source line numbers, for the same reason. |
| `database/manifest/catalog.json`, `migrations.json` and `schemas/*.json`, `docs/generated/database/schema-catalog.md` | Committed for review, without fingerprints that cover a whole schema, database or file, and without totals. Every migration changed them, so any two open migrations conflicted. Object fingerprints and per-file SHA-256 values stay. The drift check compares whole files and does not use the removed values; totals stay in the schema-control report. |

## One local command

```sh
python -m pip install --requirement build/scripts/docs/requirements.txt
npm ci --no-fund --no-audit
npm --prefix src/Meridian.Ui/dashboard ci --include=optional
python build/python/cli/buildctl.py regen --fix
```

Use `--docs-only` to omit browser builds. Without `--fix`, `regen` regenerates and then checks
committed freshness. Review the resulting diff; CI outputs stay ignored. A second unchanged run should
converge in one pass.

You can keep working while `regen` runs, but it cannot finish around your edits. When a file outside
the declared outputs changes, it stops, exits 1, lists the files and leaves all of them as they are.
Run it again when you are done. If you did not make the change, the named generator did; versions from
before the run are saved under `artifacts/maintained-generation/originals/`. An edit to a generated
file itself is overwritten, as always. CI and isolated repair call the generator script without
`--keep-unexpected` and still roll such changes back.

`regen` repeats its steps until a pass changes nothing, so any changed output means a second pass. A
step that declares its `inputs` in `build/scripts/run-maintained-generation.py` is skipped in that
pass when nothing under them changed; declare them only when the set is known to be complete. The
documentation profile runs neighbouring read-only checks at the same time, and the dashboard build
keeps TypeScript's incremental state in `node_modules/.cache/meridian/`, which `npm ci` clears. The
command prints the slowest steps, and `artifacts/maintained-generation/report.json` has the seconds
for each. On a 4-core Linux container (2026-12-24) a two-pass run took about 2 min 15 s warm, down
from about 8 minutes; the first run after `npm ci` adds about 80 s of type checking.

Install local hooks with `bash scripts/dev/install-git-hooks.sh` to run the same fix after merges.
The hook neither stages nor commits. Built-in binary merge attributes force conflicts on retained
reviewed snapshots instead of silently combining generated text. Resolve authored conflicts, use
the [explicit recovery procedure](generated-merge-recovery.md), then regenerate. GitHub does not
run local hooks; its canonical lanes regenerate the actual PR or merge-group revision.

## CI evidence and safeguards

The freshness checker exports current CI outputs under `artifacts/docs/generated/`, preserving
repository-relative paths. `outputs.json` records the checked-out revision and SHA-256 for each
exported file. Docs-only runs export only available outputs; the browser artifact separately
contains the built workstation. Required generators, tests, schema policy checks and convergence
must still succeed. Machine drift alone needs no follow-up commit; reviewed drift produces
`generated-repair.patch` and fails freshness. Force-adding a declared CI output also fails.

The existing Generated Repair Publisher remains a PR-only, isolated, provenance-checked service
for reviewable generated patches. It gains no default-branch write authority. CI-only outputs are
excluded from its publishable changes. Forks retain artifact-only repair. No job approves or
merges this governance change or changes repository rules.

Human governance review is required for the CI changes. Hosted required checks remain authoritative;
local tests establish behavior, not successful hosted activation or release certification.
