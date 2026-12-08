# Git Hooks (Local Quality Gate)

Use the repository-managed pre-commit hook to check whitespace in staged C# and VB source before committing.

## Install

From the repository root:

```bash
./scripts/dev/install-git-hooks.sh
```

This configures `core.hooksPath` to `.githooks`, enabling the tracked hook scripts for this repository.
It works in ordinary checkouts and linked worktrees, where `.git` is a file. The relative hooks path
also lets each worktree use its own tracked hook version. `make install-hooks` uses this same installer;
`build/scripts/hooks/install-hooks.sh` remains a compatibility entrypoint. Rerunning it is safe.

Setting `core.hooksPath` makes Git ignore every hook in `.git/hooks` and any global
`core.hooksPath`. So the installer does not change anything, and exits 2, when:

- the repository already sets a different `core.hooksPath` (for example `.husky`), or
- `.git/hooks` contains executable hooks other than `*.sample` files, which would stop running.

Either call `.githooks/pre-commit` and `.githooks/pre-push` from your own hooks, or rerun with
`--force` (`make install-hooks FORCE=1`). A replaced local hooks path is saved in
`meridian.previousHooksPath`. A global `core.hooksPath` is reported but never changed. The installer
never deletes, moves, or edits hook files.

| Command | Effect |
| --- | --- |
| `./scripts/dev/install-git-hooks.sh --check` (`make hooks-status`) | Read-only status; exit 0 when installed and executable, 1 otherwise |
| `./scripts/dev/install-git-hooks.sh --uninstall` (`make uninstall-hooks`) | Removes Meridian's `core.hooksPath` only, restoring a saved previous value; leaves any other setting alone |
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

`commits`, `worktree` (uncommitted or untracked work that will not be pushed), `hooks` (tracked hooks
not active), and `pr-size` (more than 80 hand-authored files; outputs declared in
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

Pre-push covers the whitespace part of the pre-push checklist in `CLAUDE.md` and `AGENTS.md`. Still
run `python build/python/cli/buildctl.py regen --fix` and `make verify-fast` (or the touched lane)
yourself, and commit regenerated reviewed files in the same push.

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
command; it cannot undo a merge that has already completed. Resolve source conflicts before
running regeneration manually. Hooks apply to this clone, not GitHub's merge service.

See [generated output ownership](../engineering/generated-output-delivery.md) for which files
remain subject to commit review and freshness checks.
