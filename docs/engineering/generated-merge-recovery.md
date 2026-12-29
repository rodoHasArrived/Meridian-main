# Repair generated output and merge conflicts

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-10-20

Use this procedure when merging current `origin/main` into a feature branch changes generated
outputs or leaves conflicts in reviewed documentation. The host still serves the canonical
`src/Meridian.Ui/wwwroot/workstation/` directory; its built contents are ignored and regenerated
from dashboard source locally and in CI.

## Output ownership and one regeneration command

The `delivery` section in `build/scripts/maintained-generation-outputs.json` names each CI-produced
file and tree. The declared outputs include the WPF trackers, operational status reports, source
and roadmap `MANIFEST.json` files, `database/manifest/contracts.json`, browser TypeScript contract
mirrors, and the workstation asset tree. Update their inputs or generators; leave the outputs
untracked. CI generates them for the checked-out revision and exports available machine outputs
under `artifacts/docs/generated/`. Its `outputs.json` records that revision and each file's digest.

Reviewed generated references, diagrams, roadmap/source documentation and generated README blocks
remain committed behind freshness checks. The coverage report's protected handwritten suffix also
remains review-owned. The accepted baseline under `docs/source/generated/source-hashes/` (one file per
registered module plus a `_manifest.json` header) stays committed: it records a source/README
alignment review. Actual current hashes are separate CI
evidence at `artifacts/docs/source-hashes.json`; producing them never accepts a new review baseline.

Install the documented generation dependencies, then refresh with the same command after edits or
a merge:

```powershell
npm ci --no-fund --no-audit
npm --prefix src/Meridian.Ui/dashboard ci --include=optional
python -m pip install --requirement build/scripts/docs/requirements.txt
python build/python/cli/buildctl.py regen --fix
```

Use `--docs-only` when the browser build is outside the task. `regen --fix` keeps the refreshed
outputs without staging or committing them. `regen` without `--fix` also checks that reviewed
generated material matches the commit and exports machine outputs. Both refuse an unresolved Git
merge. Review and commit changes to retained references; ignored machine outputs need no commit.

Install the tracked hooks once with `bash scripts/dev/install-git-hooks.sh`. The `post-merge` hook
runs `regen --fix` after a completed local merge and refreshes ignored outputs along with any
affected reviewed generated documents. It never stages or commits. If generation fails, the merge
has already completed; inspect the report, fix the inputs or dependencies, and rerun the command.
GitHub's merge service does not execute this local hook: hosted checks regenerate through the same
catalog for each PR, main revision and merge group.

## Prepare a repair without changing your branch

Fetch the base and run the complete repair command from the repository root:

```powershell
git fetch origin main
python build/scripts/repair-generated.py --base-ref origin/main --head-ref HEAD --install-dependencies
```

The command pins both refs once, creates a disposable detached worktree, merges the pinned base,
resolves supported generated conflicts, reconciles reviewed module hashes, installs dependencies,
and runs maintained generation until stable. Your branch, index and local edits remain unchanged;
uncommitted edits are not inputs. It creates no commits and pushes nothing. Use reviewed tooling
locally: isolation prevents accidental edits to your checkout but is not a sandbox for generators.

`--repo` selects another checkout, `--output-dir` overrides `artifacts/generated-repair`, and
`--max-passes 1..10` changes the default three-pass convergence limit. Omit
`--install-dependencies` only when dependencies are already available to the disposable checkout;
`node_modules` in your original worktree are not copied there.

| Evidence | Meaning |
| --- | --- |
| `report.json` | Pinned head/base/merge-base, outcome, conflicts, module review decisions, changed paths and patch/tree digests. |
| `repair.patch` | On success, a binary-capable diff from the pinned head to the final repaired tree, including legitimate source changes merged from the base. |
| `generated.patch` | On success, a diagnostic delta from the deterministic merged tree to the regenerated result. The hosted writer independently reconstructs and validates this scope from `repair.patch`. |
| `dependencies.log`, `generation.log`, `generation-report.json`, `logs/` | Dependency and generator evidence when those stages ran. |

Exit 0 means a candidate is ready for review, not that required CI passed. Exit 1 means source or
hash review, dependency installation, or generation needs attention. Exit 2 means a precondition
or tool failure. Inspect `report.json` for the specific reason; refusal does not produce a
successful repair patch.

Review `repair.patch` against its recorded head. A patch represents file contents, not Git merge
parents: applying the full patch alone does not record that the branch merged its base. Use the
hosted writer for an eligible PR, or complete the explicit merge below and regenerate. Do not apply
stale evidence after either revision changes. Fork contributors use this same local procedure.

## Hosted PR repair

Commit authored inputs and reviewed generated documents. Hosted repair can refresh retained
generated references on eligible PRs; ignored machine outputs are delivered as CI artifacts and
do not become bot commits. The shared catalog in
`build/scripts/run-maintained-generation.py` also owns the source-derived contract manifest and
its dependent documentation. It uses the retained physical database catalog; it does not inspect
or certify a new database schema. SQL changes still require the schema-control snapshot/review path.
Required freshness checks run against the resulting commit and remain merge requirements.

`Generated Repair` accepts read-only requests on PR open, synchronize and reopen, including
conflicted PRs. With the repository App variable configured, an eligible same-repository request
is handed to the publisher for a default-branch generation dispatch. The publisher accepts a
candidate for writing only from that dispatch, after checking its server-bound execution revision
and trusted workflow bytes independently of the requested PR head/base. Target-event candidates
remain artifact-only; forks and requests without the App variable still generate those artifacts.
A separate `Generated Repair Publisher` validates the candidate with trusted base tooling and can
push a repair to an eligible same-repository branch. The push uses a repository-scoped GitHub App so fresh required
checks run on the resulting revision. See [activation and configuration](ci-cd-optimization.md#generated-repair-and-maintenance-activation).

Hosted dependencies and generators execute inside a restricted Docker container containing a
disposable clone and raw output directory. Host runner credentials, caches, actions and the Docker
socket are excluded. Trusted host tooling exports only bounded regular files after the container
exits. The local repair command above does not provide this container boundary.

PR merges into `main`, main pushes, the daily 05:23 UTC scan and manual publisher dispatch
discover every stale same-repository open PR, including drafts and conflicted PRs. Each scan reads
the latest base, follows API pagination and queues all eligible head/base pairs, pacing dispatches
one second apart. Unmerged PR closures do not request a refresh. Overlapping refresh scans are
serialized and pending scans can coalesce; publication remains independent per source run.
Active or successful trusted generation requests suppress duplicate pairs; failed or cancelled
requests can be retried by a later scan. API failures are reported explicitly.

Forks and missing App configuration retain artifact-only behavior. Source/handwritten conflicts,
module review decisions, and generator/dependency/policy changes use contributor review. A failed
run's report explains the next step; a patch is available only when generation produced a valid
candidate. A moving head or base invalidates the candidate and allows at most two automatic
requeues. A repair commit suppresses its own synchronize loop only while it already includes the
current base; a new base can trigger another repair. No repair job approves or merges the PR,
bypasses freshness checks, or changes protected `main`.

Reviewed module hashes are evidence that a README was reviewed against its module. Repair can
reuse an existing parent attestation when it matches the merged module; it cannot create a new
review by hashing changed source. A combined source/README change that matches neither parent
therefore still needs an explicit review. Likewise, `update-claude-md.py` rewrites handwritten
guide sections and is not an unattended catalog producer. Change the maintained inputs or bounded
generators instead of running a blanket guide refresh on every branch.

## Complete an explicit merge, then regenerate

Start with a clean worktree and index. Commit or separately preserve any unfinished work before
starting; the recovery command replaces conflicted generated files in both the index and worktree.
Run it before manually editing those generated conflicts.

```powershell
git status --short
git fetch origin main
git merge --no-commit --no-ff origin/main
python build/scripts/resolve-generated-merge-conflicts.py
python build/scripts/resolve-generated-merge-conflicts.py --apply
git diff --name-only --diff-filter=U
```

The command previews by default and accepts only a merge whose single incoming parent matches
`origin/main`. It uses that pinned commit, including its deletions, to seed the known generated
conflicts. `--main-ref` supports a differently named main ref. It does not support rebases.
Exit status 1 means conflicts still need review; 2 means a precondition or Git operation failed.
Exit status 0 is not proof of a fresh build or a completed merge.

On an older branch where the script has not landed yet, invoke a reviewed copy from another
checkout and pass `--repo <feature-checkout>`. Avoid running a conflicted copy of the script.

The `conflict_recovery` section of `build/scripts/maintained-generation-outputs.json` declares
named outputs, conflict strategies, and required owning generators independently of write
authorization. The resolver loads its trusted tooling's policy, not the candidate checkout's
policy. Every undeclared, mixed-content, or advisory-only output remains unresolved for review.
In particular:

- `src/*/README.md` contains hand-written prose as well as generated blocks. Preserve and merge
  the prose, then let the source renderer replace its generated blocks.
- `docs/HELP.md`, documentation automation guidance, diagram sources, roadmap registries, and
  unknown files under generated/status directories require review.
- `docs/source/generated/source-hashes/` is a reviewed source/documentation baseline stored one
  file per module, so branches that review different modules merge without conflict. Each file is
  `merge=binary`, so concurrent reviews of the same module still conflict. When no source/prose
  conflict remains, the resolver can combine independent module entries and
  reuse parent entries that match the merged module. A module that matches neither reviewed parent
  requires the [source documentation workflow](../source/README.md); never create new review hashes
  merely to clear a merge.
- Retained physical database manifests and diagram images need their owning schema/diagram
  generation lanes. The C# contract manifest is a declared CI output.
- `docs/reference/api-reference.md` and the three `*-api-authorization.md` references hold a generated
  block between handwritten sections (strategy `generated-blocks`). The resolver takes the incoming
  block and merges the handwritten text with Git's three-way merge. If the text itself conflicts, or
  a marker is missing, the file stays unresolved. Regeneration then adds this branch's own routes.
- The handwritten suffix in `docs/status/coverage-report.md`, beginning at
  `<!-- auto-sync:coverage -->`, is merged with Git's three-way text merge. Conflicting prose or
  malformed markers remain unresolved; the generated prefix can be seeded only after that
  protected merge succeeds. The publisher reconstructs its baseline through this same rule.

Resolve all remaining source and test conflicts before running generators. Keep new assertions
from main when integrating older fixtures; a branch's old setup is not authority to remove later
regression coverage. Confirm `git diff --name-only --diff-filter=U` is empty.

```powershell
npm --prefix src/Meridian.Ui/dashboard ci --include=optional
npm ci --no-fund --no-audit
python -m pip install --requirement build/scripts/docs/requirements.txt
python build/python/cli/buildctl.py regen --fix
git diff --check
git status --short
```

The runner's explicit maintained command catalog generates browser contract mirrors before building
the workstation, then adapter readiness, roadmap/source docs, Mermaid, WPF, UML, workflow overview,
and workflow manifest outputs. Canonical `verify-docs`, Documentation Automation, manual roadmap
validation, and repair share this catalog. Dependency installation and CI comparison steps remain
separate. Use `python build/scripts/run-maintained-generation.py --dry-run` to inspect the required
and advisory commands without changing files.
`regen --fix --docs-only` runs the documentation prerequisites and documentation steps without
browser contract/build work; Documentation Automation uses it to converge its own outputs.
Use the default full mode for a browser/source merge repair.

The complete sequence repeats until file contents stop changing, with a default limit of three
passes (`--max-passes 1..10`). This accounts for later generators changing inputs to earlier
reports. A required step failure, protected-file change, or failure to converge exits nonzero.
The second invocation should converge in one pass with empty `changed_outputs`. JSON reports and
per-step logs live under ignored `artifacts/maintained-generation/`; reports list added, modified,
and deleted outputs, failed commands, and each pass's changes. UML rendering remains advisory,
as in the workflow: its failures are reported and it runs once per invocation. Docker and Bash
are needed for that optional step.

The output policy in `build/scripts/maintained-generation-outputs.json` authorizes exact generated
files and the workstation output tree. Registered source READMEs and the two workflow-reference
docs permit only their named generated blocks; malformed markers fail before generation.
Handwritten content and reviewed baselines are compared with the invocation-start bytes, including
any existing local edits. Unauthorized changes are restored and reported. Run this command with
exclusive access to the checkout: concurrent edits cannot be distinguished from generator writes.
This is a local guard for reviewed generators, not a sandbox for untrusted code or an automatic
commit/push service. Declared ignored machine outputs are included in convergence and write
protection; dependency caches and unrelated operational artifacts are outside the comparison.

The Vite build empties `src/Meridian.Ui/wwwroot/workstation/` before emitting the new bundle, so
removed hashes appear as deleted outputs. The runner does not refresh the reviewed source hash
baseline, rewrite unmarked prose, enable the operational pilot-readiness report, or create issues.
If a new generator emits an unlisted path, review its ownership and update the output policy.

The isolated repair command checks reviewed module hashes again after generation. Version 1
fingerprints cover the full README; version 2 fingerprints cover handwritten content with
independent generated-block freshness checks. Use the explicit migration procedure in
[the source documentation workflow](../source/README.md) for older accepted baselines.
For an explicit merge, use
`merge-reviewed-doc-hashes.py --ancestor <merge-base-sha> --head <pre-merge-head-sha>
--base <incoming-base-sha>` to inspect the same three-way decisions; add `--apply` only after a
successful result to stage the reconciled manifest. It never invents a new reviewed entry. A novel
combined module or conflicting manifest metadata requires review. Refresh lockfiles with their
package manager after resolving dependency inputs; they are outside generic generated recovery.

Review and stage the changed retained generated references, then inspect `git diff --cached`.
Do not force-add ignored machine outputs or removed hashed assets. Run the applicable validation
lanes and `bash scripts/ci.sh`, commit the merge,
and push the feature branch. The hosted `quality-gate` and documentation drift checks must pass
on the final head. Source README/hash changes still need their existing review and validation.
The full diagram sequence is documented in [the documentation workflow](../../.github/workflows/documentation.yml).

## Merge queues and custom merge drivers

Both Meridian CI and Documentation Automation regenerate outputs for merge groups and check the
freshness of retained reviewed material. A machine-output delta is published as an artifact;
it does not require a source commit. If retained documentation is stale in the combined tree,
keep the check failing, refresh affected PR branches and rebuild the group. Repeated conflicts may warrant
an administrator's review of one-PR groups. Per-PR repair does not eliminate this limitation.

The retained generated snapshots declared in `.gitattributes` use Git's built-in `binary` merge
driver. Concurrent edits remain conflicts for explicit recovery and regeneration instead of
silently accepting one parent's output. Reviewed source hashes remain subject to parent-evidence
reconciliation. This attribute needs no custom driver configuration; it does not establish
freshness on its own. Unknown files and handwritten prose retain their existing review rules.

The explicit command makes local conflict resolution repeatable and leaves generation and the
reviewed-document freshness checks mandatory. See the
[automation design constraints](docs-regeneration-automation-design.md) for the trust boundary and
the remaining contributor cases.
