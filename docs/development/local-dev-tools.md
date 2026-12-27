# Local Development Tools

These `buildctl` commands cover jobs that used to need tribal knowledge: running the PostgreSQL
suites without Docker, knowing which of those suites your change needs, running just the tests that
name what you changed, seeing which projects and review lanes consume a changed type, finding an existing
synthetic fixture, reproducing a pinned financial defect, keeping several tasks apart in linked worktrees,
reclaiming build output on any platform, and turning a red CI run into the failing tests and the commands
that rerun them. All
are plain Python in the existing tooling; nothing new to install.

| Job | Command | Side effects |
| --- | --- | --- |
| Isolated test PostgreSQL | `python build/python/cli/buildctl.py dev-db up` | Creates and starts a cluster under `artifacts/dev-db/<name>/` only |
| Export it for tests | `eval "$(python build/python/cli/buildctl.py dev-db env)"` (PowerShell: `... dev-db env --shell pwsh \| Invoke-Expression`) | Prints one command; sets nothing itself |
| Check connection targets | `python build/python/cli/buildctl.py dev-db check` | Read-only |
| Gated tests for a change | `python build/python/cli/buildctl.py gated-tests --base origin/main` | Read-only (runs `docker info` unless `--no-docker-probe`) |
| Who names what you changed | `python build/python/cli/buildctl.py impact --base origin/main [--verbose]` | Read-only |
| Tests that name your change | `python build/python/cli/buildctl.py first-ring --from-git --explain [--run]` | Read-only; `--run` runs `buildctl test` per project |
| Find a fixture | `python build/python/cli/buildctl.py fixtures accrual 30/360` | Read-only |
| Reproduce a pinned defect | `python build/python/cli/buildctl.py defects SCH-DEF-007 [--run]` | Read-only; `--run` runs `buildctl test` |
| See all task worktrees | `python build/python/cli/buildctl.py worktrees [--sizes]` | Read-only; never rewrites another worktree's index |
| Start a task in its own worktree | `python build/python/cli/buildctl.py worktrees add ledger-fix` | Creates `claude/ledger-fix` and a worktree beside the checkout; current checkout untouched |
| Reclaim build output | `python build/python/cli/buildctl.py clean [--execute]` | Preview by default; `--execute` deletes regenerable output only |
| Which open PRs can land, and what blocks the rest | `python build/python/cli/buildctl.py landing [--pr N]` | GitHub GET requests; fetches Git objects without creating refs |
| Failing tests of a red CI run | `python build/python/cli/buildctl.py ci-failures [--pr N\|--run ID] [--compare] [--run-local] [--find-prs]` | GitHub GET requests only; caches the failed jobs' artifacts and logs under `artifacts/ci-failures/<run>/`; `--run-local` runs `buildctl test` or Vitest |

Make wrappers: `make dev-db-up`, `make dev-db-down`, `make dev-db-status`, `make fixtures Q="..."`,
`make defects Q=...`, `make gated-tests BASE=origin/main`, `make impact [FILE=...] [BASE=origin/main]`,
`make first-ring [BASE=origin/main] [RUN=1]`, `make worktrees [SIZES=1]`, `make worktree-add TOPIC=... [PREFIX=codex]`,
`make clean-generated [EXECUTE=1]`, `make ci-failures [PR=N|RUN=ID] [LOCAL=1] [FIND_PRS=1] [COMPARE=1]`.

## Isolated PostgreSQL without Docker (`dev-db`)

The PostgreSQL-backed suites (Security Master, ledger, direct lending, reporting and others) read a
suite-specific variable such as `MERIDIAN_SECURITY_MASTER_CONNECTION_STRING`, then the shared
test-only `MERIDIAN_TEST_POSTGRES_CONNECTION_STRING` (`PostgresTestServer.ResolveExternalConnectionString`),
and otherwise start a Testcontainers container. Without Docker, or when the registry rate-limits
image pulls, they skip or fail. `dev-db` gives them a native cluster instead:

```bash
python build/python/cli/buildctl.py dev-db up        # ~1 s once the binaries exist; safe to rerun
eval "$(python build/python/cli/buildctl.py dev-db env)"
python build/python/cli/buildctl.py test --project tests/Meridian.DirectLending.Tests/Meridian.DirectLending.Tests.csproj --filter "FullyQualifiedName~Postgres"
python build/python/cli/buildctl.py dev-db down      # keeps data; `reset --yes` deletes it
```

Prerequisite: PostgreSQL 16+ server binaries (`initdb`, `pg_ctl`, `pg_isready`, `createdb`). They are
found on `PATH`, in `--pg-bin`/`MERIDIAN_PG_BIN`, or in the usual install locations
(`/usr/lib/postgresql/*/bin`, `C:\Program Files\PostgreSQL\*\bin`, Homebrew). When they are missing,
`up` exits 3 with install guidance and creates nothing.

Isolation rules the command enforces:

- Each instance lives in `artifacts/dev-db/<name>/` (git-ignored) with an ownership marker,
  `meridian-dev-db.json`. `down`, `reset` and `env` refuse directories without that marker, symbolic
  links, and names outside `[a-z0-9-]`.
- The server listens on `127.0.0.1` only, on a port derived from the checkout path and instance name
  (55400–55999), so two worktrees do not collide. `--port` overrides it; `up` refuses a port that
  another process already holds instead of attaching to a server it did not create.
- Authentication is SCRAM with a random password in a `0600` file. `up` and `status` print it
  redacted; only `env` prints it, because you asked for the command that exports it.
- `env` exports only `MERIDIAN_TEST_POSTGRES_CONNECTION_STRING`. It never sets host variables such
  as `MERIDIAN_LEDGER_CONNECTION_STRING`, which the application itself reads.
- `fsync` is off: this is a disposable test cluster, not a store for anything you need to keep.
- An interrupted first `up` leaves the marker in state `initializing`; the next `up` stops and tells
  you to run `reset --yes`. A lock left by a killed `dev-db` process is reclaimed once its PID is gone.
- When run as root (containers), PostgreSQL is started as the `postgres` account through `runuser`.

`dev-db check` classifies every `MERIDIAN_*CONNECTION_STRING` in the environment (or the strings you
pass) as loopback, socket or remote, prints them with passwords masked, and exits 2 if any points at
another machine. Run it before a local test run when you are unsure what your shell exported.

## Who names what you changed (`impact`)

`first-ring` finds the *tests* that name a changed type. `impact` answers the same question for
source. It lists the projects, WPF files and browser files that name each type a change declares or
removes, and the review lanes they reach:

```text
$ python build/python/cli/buildctl.py impact --file src/Meridian.Storage/Ledger/ILedgerJournalStore.cs
Changed src/Meridian.Storage/Ledger/ILedgerJournalStore.cs
  project:   Meridian.Storage.Accounting  [accounting-operations]
Removed or renamed types (no longer declared in the owning project):
  LedgerPostingIdentity: still named by 9 file(s) — a break unless updated in this change
    Meridian.Execution: src/Meridian.Execution/Events/AutomatedTradeFillAccountingService.cs, ...
Review hints (advice from docs/ai/solo-developer-workflow.md; you set the tier):
  - Level 2 row "ledger and accounting rules": Accounting preparation, reconciliation, and close (owns the change).
```

- **Selection.** Paths come from `--file` (repeatable), `--from-git` (staged, unstaged, untracked)
  or `--base REF` (since the merge base, plus local changes). With no option it uses `--from-git`.
  Only C# and F# files under `src/` contribute type names. Other paths produce a warning that points
  to `recommend-validation`, never a silent "no impact".
- **Ownership.** A file belongs to the project that compiles it. `Meridian.Storage` removes
  `Ledger/**`, `SecurityMaster/**` and other folders, and `Meridian.Storage.Accounting` links them
  in, so those files report `Meridian.Storage.Accounting` and its subsystem. Subsystems, titles and
  skills come from the generated `docs/ai/generated/repo-navigation.json`. Without that file,
  projects are named by directory and a warning says how to regenerate it.
- **Consumers.** Files under `src/` (`.cs`, `.fs`, `.xaml`, `.ts`, `.tsx`; not `bin`, `obj`,
  `node_modules`, `wwwroot` or `dist`) that name the type as a whole word. A .NET project that
  cannot reference the declaring project is listed as "same name, no project reference": that is a
  different type, a comment or a string. Names under eight characters are not searched. A name used
  by more than 150 files is shown as counts per project unless you pass `--verbose`.
- **Removed types.** Types the diff stops declaring, and that no file in the owning project still
  declares, are listed first with every file that still names them, including files in the same
  project. A same-named type in an unrelated project does not hide the removal. Rule 13 applies:
  merge current `main`, run `pr-overlap` for open-PR uses, and get a green run before merging.
- **Compile ring.** The `src/` projects that reference the owning project directly or transitively,
  grouped by subsystem. These are the projects that recompile.
- **Browser and WPF.** Registered C#/TypeScript pairs from
  `build/config/contracts/type-parity-registry.json` are named with
  `check-contract-type-parity.py`. WPF consumers produce a reminder that only a Windows
  `--full-wpf-build` and `tests/Meridian.Wpf.Tests` prove them.
- **Review hints.** These quote the rows of the
  [tier table](../ai/solo-developer-workflow.md#verification-tiers) that the reached subsystems
  match: ledger and accounting, Security Master, providers and storage, execution, governed reports,
  and shared contracts. They are advice. You set the tier.
- `--json` emits the same structure for agents. `--history` adds the recent-commits view that
  `impact` printed before this change.

This is a word-boundary text search. It does not see reflection, DI registration by convention,
serialized property names or string-keyed routes. Follow it with `first-ring`,
`recommend-validation` and `gated-tests`; it prints all three with the same selection. Hosted
`Meridian CI / quality-gate` remains the merge authority.

## Tests that name your change (`first-ring`)

`recommend-validation` maps a changed file to every test project that transitively references its
project. That is the right proof before a push, but for a file in a core library it is a dozen
projects including the 24,000-test `Meridian.Tests`. While editing you usually want the tests that
name what you changed first. `first-ring` prints one filtered `buildctl test` command per test
project, and `--explain` shows why each class is selected:

```text
$ python build/python/cli/buildctl.py first-ring --changed-file src/Meridian.Ledger/AutomatedJournalApproval.cs --explain
tests/Meridian.Tests/Meridian.Tests.csproj: 10 class(es), ~145 test(s)
  python3 build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --filter 'FullyQualifiedName~...'
    Meridian.Tests.Ledger.PeriodCloseProjectorTests  <- AutomatedJournalApproval  [tests/Meridian.Tests/Ledger/PeriodCloseProjectorTests.cs]
    ...
```

A filtered run that executes no test is a failure, not a pass: `buildctl test` exits 3 and records
`failureReason: no-tests-executed` in the run receipt when the filter matches nothing. Plain
`dotnet test --filter` exits 0 in that case.

- A test file is selected when it names a type (or F# module) declared in a changed `src/` file,
  including fully qualified names, or when the test file itself changed. Names under eight
  characters are not searched; the output lists them.
- Types named by more than 60 test files (`--broad-files`) are left to the project-level checks, and
  a project with more than 40 selected classes (`--max-classes`) runs whole. Neither drops a class
  silently: both are reported.
- Types no test names, and shared helpers in non-test projects (`Meridian.TestSupport`) that name a
  changed type, are listed as warnings: tests that reach the change through them are not in the ring.
- Runs are grouped by the project that compiles each test file, not by its directory.
  `Meridian.Tests` removes `@(StorageCoreTestSource)` and `@(ExecutionTestSource)`, so those classes
  are filtered in `Meridian.Storage.Tests` and `Meridian.Execution.Tests`. Explicitly linked files
  (`<Compile Include="..\Meridian.Tests\...">`) run in every project that links them. Ownership
  expressions the scanner cannot evaluate are reported as warnings.
- Each command uses the same warm `--profile session:checks-...` that `recommend-validation` selects,
  so the first ring and the project check after it share incremental build outputs. `--fresh` uses
  isolated outputs instead.
- `--run` runs each command in turn through `buildctl test` (same locking, profiles and TRX skip
  summary) and stops at the first failing project. The filter shortens test execution only; the
  project still compiles in full.
- `recommend-validation` prints the same commands under "Fast first ring", and agent task packets
  (`build/scripts/ai/task_context.py`) include them.

A passing first ring is quick feedback, not proof. Run the `recommend-validation` project checks
before pushing; `Meridian CI / quality-gate` and `integration-gate` remain authoritative.

## Database-gated tests (`gated-tests`)

About a thousand tests use attributes such as `[LedgerDatabaseFact]`, `[SecurityMasterDatabaseFact]`
and `[FundAccountDatabaseFact]`. Without Docker or a connection string they set `Skip`, so a
focused `buildctl test` run on a store you changed can exit 0 while the store's own tests never ran.
`gated-tests` makes that visible:

```text
$ python build/python/cli/buildctl.py gated-tests --changed-file src/Meridian.Storage/Ledger/PostgresAccountingConfigurationStore.cs
Environment-gated tests that reference this change:
  Meridian.Tests.Storage.AccountingConfigurationPostgresStoreTests  [23 x LedgerDatabaseFact; SKIPS here; integration-gate suite meridian-integrations]  ...
  Meridian.Tests.Storage.LedgerJournalStoreTests  [12 x LedgerDatabaseFact; SKIPS here; integration-gate suite meridian-integrations]  ...
Run them (51+ test(s); filters select whole classes):
  against a disposable PostgreSQL container, as integration-gate does:
    python3 build/python/cli/buildctl.py integration-env run --suite meridian-integrations --filter '...'
  or after `buildctl dev-db up` and `eval "$(python3 build/python/cli/buildctl.py dev-db env)"`:
    python3 build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --filter '...'
```

- With no arguments it lists every gating attribute, its gate variables, how many of its tests a
  hosted lane runs, and whether they would run on this machine now. `--unlaned` lists
  database/Docker-gated tests that no hosted lane runs: `Meridian CI / quality-gate` sets
  `MERIDIAN_DISABLE_DOCKER_TESTS=true` and filters `Category!=Integration`, and `integration-gate`
  runs only the suites in `build/scripts/ci/integration_evidence.py`. Such a test runs only when
  someone runs it locally with a database.
- "References the change" is a text match: a gated test file names a type declared in a changed
  `.cs`/`.fs` file (or a changed `.sql`/`.json` file under `src/`), including by its fully qualified
  name, or is itself changed. A test that reaches the change only through another type is not listed.
- `recommend-validation` (and so agent task packets) and `push-readiness` use the same analysis:
  the first adds a coverage warning and the rehearsal commands, the second reports a `gated-tests`
  check that is `attention` when the tests would skip on this machine.
- `buildctl test` now also writes `buildctl-summary.trx` into its run directory, prints passed,
  failed and skipped counts with the skip reasons grouped, and records them as `testResults` in the
  `.ai/validation-runs/<run>.json` artifact. A run that skipped database-gated tests says so.
- Variable names are reported; their values never are.

None of this changes what the hosted gates run. `Meridian CI / integration-gate` stays the
authoritative run of the PostgreSQL suites.

## Fixture discovery (`fixtures`)

Synthetic fixtures live in `tests/fixtures/*`, per-project `Fixtures/`, `TestData/` and `golden/`
folders, and dashboard `dev-fixtures`. `fixtures` lists every set, or ranks the sets in which every
search term appears (path, file names, README first line, `description`/`scenario`/`name` fields,
file content), and shows which tests read each set:

```text
$ python build/python/cli/buildctl.py fixtures corporate actions dividend
tests/fixtures/corporate-actions  (13 files)
  scenario:  Issuer call at 101.5% of par. ...
  read by:   tests/Meridian.Backtesting.Tests/CorporateActionGoldenAdjustmentTests.cs
  ...
```

The index is computed on every call from the tree, so it cannot go stale and there is no generated
file to commit. Readers are found by literal path, file name, long hyphenated stem
(`Load("dividend-missing-prior-bar")`) or quoted path segments (`Path.Combine("fixtures", "x")`).
"No literal reference found" means exactly that, not proof that nothing loads the set.

## Known-defect reproduction (`defects`)

Financial defects that are not yet fixed are pinned by characterization tests tagged
`[Trait("Category", "KnownDefect")]`, registered in `tests/fixtures/schedules/KNOWN-DEFECTS.md` and
`tests/fixtures/corporate-actions/golden/KNOWN-DEFECTS.md`. `defects` joins the test, the registry row
and the fixture it loads, and prints a focused command:

```text
$ python build/python/cli/buildctl.py defects CA-DEF-001
CA-DEF-001  Meridian.Backtesting.Tests.CorporateActionKnownDefectTests.DividendFactor_MissingPriorBar_...
  at:       tests/Meridian.Backtesting.Tests/CorporateActionKnownDefectTests.cs:21
  registry: tests/fixtures/corporate-actions/golden/KNOWN-DEFECTS.md
  location: `src/Meridian.Backtesting/CorporateActionAdjustmentService.cs` (`BuildDividendFactors`)
  target:   TARGET (Idea #2 remainder): a dividend whose ex-date precedes the first available bar ...
  fixture:  dividend-missing-prior-bar
  run:      python build/python/cli/buildctl.py test --project ... --filter 'FullyQualifiedName~...'
```

`--run` executes that command when the selection belongs to one test project. A pinned test passes
while the defect is present; a fix makes it fail, and the fixing PR flips the assertion to the TARGET
and updates the registry. These are focused reproductions, not a replacement for the test roster or
the hosted `Meridian CI / quality-gate`.

## Parallel tasks in linked worktrees (`worktrees`)

Running several tasks at once (yours or agents') usually means several linked worktrees, each with
its own `bin`/`obj`, `artifacts/bin` profile outputs, a `dev-db` cluster and maybe uncommitted work.
`worktrees` shows them together:

```text
$ python build/python/cli/buildctl.py worktrees --sizes
3 worktree(s); base origin/main

/src/Meridian-main  [main, current]
  main  +0/-0 vs base
  verdict: keep - main checkout; current worktree

/src/Meridian-main.worktrees/ledger-fix
  claude/ledger-fix  +2/-14 vs base  upstream origin/claude/ledger-fix [gone]
  dev-db: default:55731 stopped
  `buildctl clean` would free 1.84 GB
  verdict: review - 2 commit(s) not in origin/main; upstream branch deleted (often a merged PR)

/src/Meridian-main.worktrees/old-spike
  claude/old-spike  +0/-40 vs base
  verdict: removable - clean, unlocked, HEAD contained in origin/main
    to remove (you run it): git worktree remove /src/Meridian-main.worktrees/old-spike
```

- Uncommitted changes are counted with `GIT_OPTIONAL_LOCKS=0`, so listing never refreshes or locks
  another worktree's index while a task is running there.
- `keep` means the main or current checkout, a locked worktree, a live `buildctl` validation lock, a
  running `dev-db` cluster (stop it with `dev-db down` there first) or conflicts. `review` means
  uncommitted work, commits not in the base, a stale lock, or a stopped `dev-db` cluster whose data
  `git worktree remove` would delete along with other ignored files. `removable` needs a clean tree, no
  live lock or cluster, and HEAD contained in the base. `stale` means the directory is gone and only
  Git's record remains.
- The command prints `git worktree remove` / `git worktree prune` for you to run and changes
  nothing itself. A squash-merged branch is not "contained"; the `[gone]` upstream hint is shown
  instead, so check the PR before removing it. `git worktree remove` also deletes ignored files
  in that worktree (local settings, logs), so look before you run it.
- `--sizes` measures what `buildctl clean` would free in each worktree; `--json` gives the whole
  inventory.

`worktrees add <topic>` creates `claude/<topic>` (`--prefix codex`, or an exact `--branch`) from
`origin/main` (or `main`, or `--base`) in `<parent>/<checkout>.worktrees/<topic>` (or `--path`),
outside every tree the repository's scanners walk. It uses `--no-track`, so the first
`git push -u origin <branch>` sets the upstream. It refuses `main`/`master`, a branch that already
exists, and a path that is not an empty directory, and it never changes the current checkout;
rerunning it for the worktree it created reports that worktree and changes nothing. It prints the
hooks setting the new worktree inherits (the shared `core.hooksPath`, see [git-hooks.md](git-hooks.md))
and the distinct `dev-db` port it will get. `--fetch` runs `git fetch origin main` first.

## Reclaiming build output on any platform (`clean`)

`scripts/dev/cleanup-generated.ps1` needs PowerShell, so on a Linux checkout or container without
`pwsh` there was no supported way to reclaim `bin`/`obj` and `artifacts/bin` profile output short of
`rm -rf`. `clean` selects the same categories, and `tests/scripts/test_buildctl_clean.py` fails if
the two lists drift:

```bash
python build/python/cli/buildctl.py clean                     # preview, largest first
python build/python/cli/buildctl.py clean --execute           # remove what the preview listed
python build/python/cli/buildctl.py clean --include-node-modules --include-temp --include-logs --include-visual-studio
```

- Default: `bin`, `obj`, `TestResults`, `BenchmarkDotNet.Artifacts` outside `docs/`, `artifacts/`,
  `.claude/` and the other skipped roots; children of `artifacts/bin`, `artifacts/obj` and
  `artifacts/publish`; stale `*_wpftmp.csproj` files. Everything else is opt-in by flag.
- A directory that holds any tracked file, a symbolic link, a directory that is or contains a
  nested Git checkout (for example a worktree under `.tmp/`), and any file or directory beneath a
  symbolic-link directory or inside a nested checkout are kept, never followed.
  `artifacts/dev-db` (including its `postmaster.pid`), `artifacts/provider-validation` and
  `.ai/validation-runs` are never candidates, even with `--include-logs`.
- `--execute` takes `.ai/locks/validation.lock`, the lock `buildctl build`/`test` use, for the whole
  plan-and-remove, so a build that starts meanwhile waits or refuses instead of losing its outputs.
  If another run already holds it, `clean` exits 3 and deletes nothing; `buildctl validation-status`
  shows the holder. Rerunning after a partial or interrupted removal finishes the job; exit 1 lists failures.
- `--json` prints the plan or result. Builds and restores recreate everything it removes.

## Failing tests of a red CI run (`ci-failures`)

When `Meridian CI / quality-gate` fails, the lane summary names the failed step and a whole-lane
command (`npm --prefix src/Meridian.Ui/dashboard run test` takes about 11 minutes; the .NET roster
longer). The failing test is inside an uploaded artifact: one of ~30 TRX files in a 29 MB .NET
archive, or one of ~95 Vitest JSON batches in the browser archive. `ci-failures` reads them and
prints each failing test, the first lines of its message, where it failed, and one focused command
per test project or test file:

```text
$ python build/python/cli/buildctl.py ci-failures --run 49216435788
Run 49216435788 (pull_request) on codex/execution-cost-evidence @ 61482f9efde5: completed/failure
Failed jobs: verify-dotnet, quality-gate

Failed tests (1):
  Meridian.Tests.Architecture.ProviderAssetClassCodeRatchetTests.NoFile_AddsVendorSpelledAssetClassCodes  [tests/Meridian.Tests/Meridian.Tests.csproj]
    at: tests/Meridian.Tests/Architecture/ProviderAssetClassCodeRatchetTests.cs:73
    | Expected offenders to be empty because brokerage asset-class codes belong in ProviderAssetClassCodeCatalog; ...

Rerun locally (focused: only the failed tests run, though a .NET project still compiles in full):
  tests/Meridian.Tests/Meridian.Tests.csproj  (1 test(s))
    python3 build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --profile session:checks-... --filter 'FullyQualifiedName~Meridian.Tests.Architecture.ProviderAssetClassCodeRatchetTests.NoFile_AddsVendorSpelledAssetClassCodes'
    hosted: gh workflow run targeted-test.yml --ref codex/execution-cost-evidence -f mode=dotnet-filtered -f dotnet_project=... -f 'dotnet_filter=...'

Failed steps:
  verify-dotnet: Run .NET non-integration test projects
    bash scripts/ci.sh --lane verify-dotnet
```

- **Which run.** With no selector it uses the latest `Meridian CI` run for `HEAD`. `--pr N` uses the
  pull request's head commit, `--sha`, `--branch` (for example `--branch main` when `main` is red) and
  `--run ID` select directly.
- **What it downloads.** Only the artifacts of jobs that failed (the integration archive, ~65 MB,
  only when `integration-gate` failed or with `--include-integrations`). Archives are cached under
  the git-ignored `artifacts/ci-failures/<run-id>/`, written through a temporary file and renamed, so
  an interrupted download leaves nothing a rerun would trust; a repeated call reuses them. Archives
  are read in memory and never extracted. The analysis is kept as `ci-failures.json` beside them.
- **What it prints.** .NET failures map to `tests/<Assembly>/<Assembly>.csproj` from the test
  assembly in the TRX, with the warm `--profile` that `recommend-validation` selects (`--fresh` for
  isolated outputs) and the matching `targeted-test.yml` dispatch. Browser failures print
  `npx vitest run <file> -t <title>` from the dashboard directory. A roster slice that failed without
  a failed test (build break, crash, missing evidence) prints its slice filter. Failed steps print
  what the step reported and the command `scripts/ci.sh` runs for it (see below), or the lane. A failing class named in
  `docs/ai/ai-known-errors.md` links that entry.
- **Failures that are not tests.** A build break, a ratchet or stale generated files produce no test
  result, so the command reads the job log (one GET request per failed job) and prints what the step
  reported: compiler errors with a `buildctl build --project` command, a check's finding without the
  advice printed after it, a failing script test with its `python3 -m unittest` command, or the stale
  file names from the documentation artifact. Steps that ran after an earlier failure are marked,
  because they usually clear with it:

  ```text
  Failed steps:
    verify-dotnet: Enforce no-new-god-file ratchet
      | File-size ratchet FAILED:
      | - NEW god file: src/Meridian.Ui.Shared/Services/WorkstationServiceCollectionExtensions.cs has 2001 lines (> 2000). ...
      python3 build/scripts/ci/check-file-size.py
    verify-dotnet: Require the complete roster  (ran after a failure above; usually clears with it)
  ```

- **`--compare`** answers "is this failure mine?". A pull request run tests the merge with `main`, so
  one break on `main` fails every open branch. It looks for each failure in up to 12 other failed runs
  within three days (`--compare-runs`; three of `main`, one per other branch) and reports the latest
  finished `main` run, ignoring cancelled ones:

  | Verdict | Meaning |
  | --- | --- |
  | `main-recovered` | `main` failed the same way and is green again: merge it and rerun |
  | `seen-on-main` | `main` failed the same way and has not recovered: look for the fix with `--find-prs` |
  | `seen-on-other-branches` | Other branches failed the same way: a shared base, a date-dependent test or a flake |
  | `same-check-other-cause` | The same check failed elsewhere for another reason, as a ratchet does: yours |
  | `only-here` | Not seen in the runs compared: yours, unless `main` has newer merges with no finished run. The output then says so, and to reproduce on `origin/main` first |
  | `not-comparable` | The output does not name what failed |
  | `not-compared` | No failed run to compare with, or a log could not be read: no conclusion |

  "The same way" means the same test with the same first message line, the same compiler error, or a
  finding or stale file with the same name. It shows where a failure was seen, not its cause.
- **Secrets.** Messages are shown with ANSI codes removed, runner paths made repository-relative,
  and connection-string passwords, tokens, URL credentials and the values (and password parts) of
  local secret-named environment variables replaced with `[redacted]`. The same applies to the
  retained JSON and job logs.
- **`--run-local`** runs each focused command here (`buildctl test`, with its locking and TRX
  summary, or Vitest with a JSON report) and classifies every CI failure as `reproduced`,
  `passed-locally`, `skipped-locally`, `not-found-locally`, or `not-run-platform` (WPF projects off
  Windows are never run and never reported as passing). It says when local `HEAD` is not the run's
  commit, or has uncommitted changes, because the rerun then tests different code; use
  `git worktree add --detach ../ci-<sha> <sha>` to reproduce a run exactly. Exit 1 when a failure
  reproduces, 0 when none does. A failure that passes locally is not fixed.
- **`--find-prs`** searches open pull requests whose title, body or comments name a failing class,
  test file or step (at most five GitHub searches; the run's own PR is excluded). It answers the
  "If `main` is red, search open PRs for the failing test" rule; matches are text matches, not
  verified fixes.
- **Offline and local runs.** `--artifact-zip FILE` reads archives you downloaded, and
  `--from-dir DIR` reads TRX, Vitest and `steps.tsv` files under a directory. After a local
  `bash scripts/ci.sh`, `ci-failures --from-dir artifacts` gives the same view of your own run.
- Exit codes: 0 nothing failed (or nothing reproduced with `--run-local`), 1 failures listed (or
  reproduced), 2 invalid input, 3 GitHub unavailable (install and authenticate `gh`, set `GH_TOKEN`,
  or use `--from-dir`/`--artifact-zip`).

These commands shorten the loop from a red check to a focused rerun. They are not the gate: rerun the
lane or `bash scripts/ci.sh` before pushing the fix, and `Meridian CI / quality-gate` decides.

## Related

Git hook installation, the read-only `push-readiness` check (with `--merge-preview` for breaks that
exist only after merging `main`), and `pr-overlap` (open pull requests
touching the same `src/<Project>/` directories, and new uses of types or packages a branch removes)
are documented in [git-hooks.md](git-hooks.md), as is `landing` (every open pull request merged in
memory with `main` and with the others).
