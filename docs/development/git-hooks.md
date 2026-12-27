# Git Hooks (Local Quality Gate)

Use the repository-managed pre-commit hook to check whitespace in staged C# and VB source before committing.

## Install

Codex setup (`scripts/ai/setup.sh`) runs the installer without forcing a change to an existing
hook configuration. If installation fails, setup warns and continues unless you used `--strict`.
To install manually, run this from the repository root:

```bash
./scripts/dev/install-git-hooks.sh
```

The installer writes `.githooks` to shared repository-local Git configuration. Linked worktrees
share that setting and each uses the hook files from its own checkout. Run `--check` in a
worktree to see what Git activates there, including any override. `make install-hooks` and
`build/scripts/hooks/install-hooks.sh` use the same installer. Use Bash on Linux or Git Bash
on Windows.

Installation exits 2 before writing when it would shadow an effective global or system
`core.hooksPath`, a different local path such as `.husky`, or an executable hook in the default
hooks directory. This includes executable symlinks and excludes `*.sample` files. The installer
also checks existing linked checkouts for settings selected by conditional includes. Keep your
existing setup and call the tracked hooks from it, or explicitly allow the change with `--force`
(`make install-hooks FORCE=1`). The installer saves a replaced local value so uninstall can
restore it. Uninstall reveals any lower-priority setting again. Worktree and command-scope
overrides and effective paths from local includes must be resolved at their source. To inspect
them locally, run `git config --show-scope --show-origin --get-all core.hooksPath`.

Run `make setup-dev` to check the unit-test prerequisites before installing hooks or creating
local settings. If that first check fails, supply the missing prerequisite and rerun the
command. Run install and uninstall one at a time per clone, from a shell without Git
repository redirection variables. If Git reports a configuration lock, allow the owning
Git operation to finish before retrying.

| Command | Effect |
| --- | --- |
| `./scripts/dev/install-git-hooks.sh --check` (`make hooks-status`) | Read-only status for the current checkout. Exit 0 when Git resolves all tracked hooks there and the files are executable, 1 otherwise |
| `./scripts/dev/install-git-hooks.sh --uninstall` (`make uninstall-hooks`) | Removes Meridian's shared setting and restores a saved previous local value, if present |
| `./scripts/dev/install-git-hooks.sh --force` | Installs even when it replaces a hooks path or shadows custom hooks |

## Check a push before pushing

```bash
python build/python/cli/buildctl.py push-readiness            # or: make push-readiness
python build/python/cli/buildctl.py push-readiness --run-pre-push --json --output artifacts/push-readiness.json
```

`push-readiness` predicts what the pre-push hook and publication rules will say, without pushing
and without changing files, the index, refs, or configuration. It reports, for `HEAD` against
`--base` (default `origin/main`):

| Check | Blocks when |
| --- | --- |
| `branch` | You are on `main`/`master` (detached `HEAD` needs attention) |
| `generated-freshness` | Pushed commits change `src/`, `docs/`, `tests/`, `build/` or `.github/` and the `regen` stamp is missing or from another tree. It also says when `regen` matched your working tree but the results are not all committed |
| `whitespace` | Pushed C#/VB files need `dotnet` and it is not on `PATH`; otherwise it prints the scoped fix command |
| `pre-push-run` | With `--run-pre-push`: the tracked hook itself failed |

`commits`, `worktree` (uncommitted or untracked work that will not be pushed), `hooks` (Git resolves
hooks elsewhere, or a tracked hook is missing or unusable), and `pr-size` (more than 80 hand-authored files; outputs declared in
`build/scripts/maintained-generation-outputs.json` are not counted) only ask for attention. The
pushed range follows the hook: commits after the upstream when one is set, otherwise commits not on
any remote-tracking ref.

With `--open-prs` (fetches from GitHub, read-only) or `--pulls-json <file>` it adds a `pr-overlap`
check from the command below; without either flag it makes no network calls.

It also lists `recommend-validation` checks for the branch. These are focused recommendations, not
complete validation; `Meridian CI / quality-gate` remains authoritative. Exit codes: 0 ready or
attention, 1 blocked, 2 invalid base or output path. Comparing the working tree with the stamp can
write unreferenced Git objects, as `regen` does; nothing else is written except an explicit
`--output` file, which may not be a tracked file.

### Check the merge before CI does (`--merge-preview`)

The hook and local checks see your branch. A pull request run tests its merge with `main`. On
2026-12-23 a file had 2,000 lines on `main` and 2,000 on a branch, and 2,001 once merged: every local
check passed, `main` went red, and the open branches failed with it. When the branch is behind its
base, `push-readiness` says so and points here:

```bash
git fetch origin main
python build/python/cli/buildctl.py push-readiness --merge-preview   # or: make push-readiness MERGE=1
```

It merges `HEAD` with `--base` in memory, exports the result to a temporary directory, and reports:

| Check | Meaning |
| --- | --- |
| `merge-preview` | `blocked` for files that conflict; `attention` when only generated files do (merge, then `regen --fix`) |
| `merge-check` | One of the `scripts/ci.sh` source checks fails on the merged tree. It is rerun on the base and on `HEAD`, so the message says whether the base already fails (`attention`), this branch fails alone, or only the combination does (`blocked`). When the base already fails, only findings it does not have are blamed on the branch |
| `merge-check`: "Reviewed generated files" | The merged sources no longer match a committed generated file, for example because one side changed a sample setting and the other its renderer. The fix is to merge and run `regen --fix` |
| `merge-names` | One side removes a type or package and the other adds a use of it. Git sees no conflict, but the merged code may not compile |

The checks are read from `scripts/ci.sh`: every `build/scripts/ci/check-*.py` step that needs only the
source tree. Generated files are checked by running the generators that `run-maintained-generation.py`
marks `source_only` on a second temporary copy. A run takes about 30 seconds, or about a minute when something fails. It tests commits, not
uncommitted changes, needs Git 2.38 or newer, and leaves the checkout, index, refs and configuration
alone. It compiles nothing and runs no tests, and it does not run the generators that need npm, Docker
or Git history (WPF diagrams, the workflow overview, the docs automation profile and its health
dashboard, source hashes). A clean preview does not replace a build or the hosted gates.

## Check overlap with other open pull requests

```bash
python build/python/cli/buildctl.py pr-overlap                 # or: make pr-overlap
python build/python/cli/buildctl.py pr-overlap --save-pulls artifacts/open-pulls.json
python build/python/cli/buildctl.py pr-overlap --pulls-json artifacts/open-pulls.json --json
```

`pr-overlap` answers the two publication rules that otherwise take one GitHub lookup per open pull
request (AGENTS.md rules 10 and 13; CLAUDE.md rules 11 and 13):

- **Overlap.** Open pull requests that change the same `src/<Project>/` directory as this branch, or
  the same file elsewhere. Outputs declared in `build/scripts/maintained-generation-outputs.json`
  are ignored because nearly every pull request rewrites them. Your own pull request (same head
  branch) is skipped. It prints a ready-to-paste `- Overlaps:` line for the PR body.
- **Removals.** Types (C# `class`/`record`/`interface`/`enum`/`struct`, F# `type`) whose declaration
  the branch deletes and does not declare anywhere else, and `PackageVersion` entries it removes
  from `Directory.Packages.props`. It then lists open pull requests whose *added* lines name a
  removed type, or reference a removed package from a project or props file. When GitHub omits a
  file's diff (very large or binary), the file is listed so you can inspect that branch yourself.
- **Migration numbers.** A migration this branch adds whose number the base or an open pull request
  also uses under another file name. Git merges both without a conflict.

The branch's changes are the commits since the merge base with `--base` plus uncommitted and
untracked working-tree files (`--committed-only` ignores the working tree). Pull-request data comes
from `gh api` when the GitHub CLI is installed, otherwise from the REST API with `GH_TOKEN` or
`GITHUB_TOKEN`; only `GET` requests are made and token values are redacted from errors.
`--pulls-json` reads a file saved by `--save-pulls`, which also works offline or in tests.

It is advisory: matching is textual, so a type reached through reflection or a renamed alias is not
found, and a clean result does not replace rule 13's requirement to merge current `main` and get a
green run immediately before merging. Exit codes: 0 report produced, 1 with `--fail-on-overlap`
when anything overlaps, 2 invalid arguments, unreadable input, or a failed GitHub request. Nothing
is written except explicit `--save-pulls`/`--output` files, which may not be tracked files.

## See the whole landing queue

```bash
git fetch origin main
python build/python/cli/buildctl.py landing              # every open pull request
python build/python/cli/buildctl.py landing --pr 1234    # one of them, with the files it shares with others
```

`landing` merges every open pull request in memory with `main` and with the others that change the
same hand-written files. With about 55 open pull requests it takes about 20 seconds. Conflicts between two
pull requests are listed for hand-written files only. It lists:

| Group | What to do |
| --- | --- |
| Merges cleanly now | Sorted so that the ones conflicting with the fewest others come first |
| Conflicts only in generated files, or in text the recovery command can merge | Merge `main`, run `resolve-generated-merge-conflicts.py --apply`, then `regen --fix` |
| Conflicts in database manifests | Merge `main`, then take and promote a new [schema snapshot](../../tools/schema_control/README.md#commands) |
| Needs a decision | Two people changed the same lines, or a reviewed source hash needs a new review; the files are named |
| Stacked | Based on another open pull request, which lands first |
| Targets another branch | Its base branch has no open pull request; the results are still against `main` |
| Could not be merged here | The head or the shared history is missing, for example in a shallow clone. Reported as not checked, also for migration numbers |

It also lists migration numbers claimed by two pull requests, migrations that must land in number
order, and the next free number of each set. Only Security Master enforces the order: its runner
refuses to start when a script is numbered below one the database has already applied.

A clean merge says nothing about compilation, tests or review. Every merge can change the list, so
run it again after each one. The command makes GitHub `GET` requests and fetches Git objects. It
creates no refs, changes no files and runs nothing from a pull request. Exit codes: 0 report produced,
2 invalid input or GitHub unavailable.

## Current pre-commit checks

The hook selects added, copied, modified, and renamed staged `.cs` and `.vb` files. Commits with
no such files, including documentation-only commits and source deletions, skip .NET formatting
and do not require the .NET SDK. F#, XAML, project files, and browser source are outside this formatter's scope.

For supported source changes, the hook reads the source, `.editorconfig`, `.globalconfig`, and
`global.json` blobs from the Git index into a temporary directory, preserving their repository paths.
It then checks that snapshot with:

```bash
dotnet format whitespace . --folder --verify-no-changes --verbosity minimal --include <staged-source-paths>
```

Folder mode avoids loading or restoring the solution. A missing SDK or formatting failure blocks
source commits. The snapshot is removed afterward; the hook never formats, stashes, or stages files
in your checkout. Partially staged files are checked as they will be committed, even when their
unstaged contents differ. Staged formatting configuration is used too.

## Run the staged check manually

```bash
./.githooks/pre-commit
```

When a source check fails, the hook prints a command scoped to the affected paths. For example:

```bash
dotnet format whitespace --folder --include src/Meridian.Core/Example.cs
```

This fix command edits working files. Review the result and stage only the intended hunks again,
especially for partially staged files; the hook does not stage fixes for you.

## Current pre-push checks

`.githooks/pre-push` checks whitespace in the `.cs` and `.vb` files changed by the commits being
pushed. For each pushed ref it diffs against the remote tip when Git knows it, or else against the
parent of the oldest commit not yet on any remote-tracking ref. It reads those files and the
`.editorconfig`, `.globalconfig`, and `global.json` blobs from the pushed commit (not the working
tree) into a temporary directory and runs the same folder-mode command as pre-commit. Pushes with no
such changes, and branch deletions, skip .NET formatting and do not require the SDK. A formatting
failure blocks the push and prints a scoped fix command. Do not bypass it with `--no-verify`.

For changes under `src/`, `docs/`, `tests/`, `build/`, or `.github/`, the hook also checks file
size, inline SHA-256, the test skip register, the dashboard type barrel, and duplicate helpers.
These checks read the working tree, so push from a clean checkout. See the
[CI ratchet fixes](../ai/ai-known-errors.md#ai-20261130-ci-ratchets-trip-on-first-push).

The hook compares the pushed tree with the regeneration stamp for those same paths. Run
`python build/python/cli/buildctl.py regen --fix` (after `npm ci` in the root and the dashboard; it stops at
once and names the command when their packages are missing), commit the reviewed outputs with your change,
and run `make verify-fast` or the touched lane before pushing.

To explicitly override all local pre-push validation for a push, set
`MERIDIAN_SKIP_PRE_PUSH_VALIDATION=1` for that Git command, for example:

```bash
MERIDIAN_SKIP_PRE_PUSH_VALIDATION=1 git push
```

The override is deliberately opt-in and prints a visible message. It does not change the hosted
`Meridian CI / quality-gate` or `Meridian CI / integration-gate` checks, and it does not replace
required human review or the repository's branch protections.

## Claude Code edit hook

`.claude/settings.json` registers a `PostToolUse` hook for `Edit`, `MultiEdit`, and `Write`. It runs
`.claude/hooks/format-csharp.sh`, which fixes whitespace in an edited `*.cs` file inside the project
with `dotnet format whitespace . --folder --include ./<file>` from that file's directory, so it does
not load the solution. It never blocks the agent: a missing SDK, a non-C# path, or a formatter error
exits successfully, with formatter output on stderr.

## Full-solution validation

CI retains the full-solution whitespace check in `scripts/ci.sh`, after solution restore:

```bash
dotnet format whitespace Meridian.sln --verify-no-changes --verbosity minimal --no-restore
```

Use `dotnet format Meridian.sln` or `make format` for a broader local formatting pass.

## Hook regression tests

```bash
python3 -m unittest discover -s tests/scripts -p test_git_hooks.py -v
```

These tests exercise installation in ordinary checkouts and linked worktrees, staged source and
configuration snapshots, pre-push range selection and real pushes to a local bare remote, partial staging, filenames with spaces or newlines, and unchanged
working files and index contents on success and failure.

## Regeneration after merges

The installer also enables `.githooks/post-merge`. After a successful merge, including a
fast-forward, it runs `python build/python/cli/buildctl.py regen --fix`. Install Python docs
requirements and both root/dashboard npm dependencies first. It regenerates local CI outputs
and reviewed snapshots without staging or committing anything. A failed hook prints the rerun
command; it cannot undo a merge that has already completed. If you edit files while it runs, it
stops and keeps your edits; rerun `regen --fix` when you are done. Resolve source conflicts before
running regeneration manually. Hooks apply to this clone, not GitHub's merge service.

See [generated output ownership](../engineering/generated-output-delivery.md) for which files
remain subject to commit review and freshness checks.
