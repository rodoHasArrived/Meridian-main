# Git Hooks (Local Quality Gate)

Use the repository-managed pre-commit hook to check whitespace in staged C# and VB source before committing.

## Install

From the repository root:

```bash
./scripts/dev/install-git-hooks.sh
```

This configures `core.hooksPath` to `.githooks`, enabling the tracked hook scripts for this repository.
Rerunning it is safe: it re-checks executable bits and leaves Git config unchanged.

### Existing hooks and hooks paths

Git ignores `.git/hooks` once `core.hooksPath` is set. The first install therefore stops with exit
code 2, changing nothing, when it finds hooks of your own there (`*.sample` files do not count), and
asks you to choose:

- `--chain-local-hooks` sets `meridian.hooks.chainLocal=true`. The tracked `pre-commit`, `pre-push`
  and `post-merge` hooks then run your same-named hook first, with the same arguments and standard
  input; if it fails, the commit or push stops. Other hook names (for example `commit-msg`) stay
  disabled while Meridian's hooks are installed.
- `--skip-local-hooks` leaves your hooks disabled while Meridian's hooks are installed.

It also refuses to replace a different local `core.hooksPath` (Husky, for example) unless you pass
`--replace-hooks-path`; the previous value is remembered. A global or system `core.hooksPath` is
reported and overridden for this repository only; global config is never edited.

```bash
./scripts/dev/install-git-hooks.sh --status     # exit 0 when installed; lists shadowed local hooks
./scripts/dev/install-git-hooks.sh --uninstall  # restore the previous local core.hooksPath (or unset it)
```

The installer never moves, edits or deletes files in `.git/hooks`. Local hooks are a fast
pre-check; the hosted `Meridian CI / quality-gate` remains the merge gate.
It works in ordinary checkouts and linked worktrees, where `.git` is a file. The relative hooks path
also lets each worktree use its own tracked hook version. `make install-hooks` uses this same installer;
`build/scripts/hooks/install-hooks.sh` remains a compatibility entrypoint.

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
