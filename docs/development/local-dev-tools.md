# Local Development Tools

Three `buildctl` commands and the hook installer cover jobs that used to need tribal knowledge:
running the PostgreSQL suites without Docker, finding an existing synthetic fixture, reproducing a
pinned financial defect, and installing Git hooks without losing your own. All are plain Python or
Bash in the existing tooling; nothing new to install.

| Job | Command | Side effects |
| --- | --- | --- |
| Isolated test PostgreSQL | `python build/python/cli/buildctl.py dev-db up` | Creates and starts a cluster under `artifacts/dev-db/<name>/` only |
| Export it for tests | `eval "$(python build/python/cli/buildctl.py dev-db env)"` (PowerShell: `... dev-db env --shell pwsh \| Invoke-Expression`) | Prints one command; sets nothing itself |
| Check connection targets | `python build/python/cli/buildctl.py dev-db check` | Read-only |
| Find a fixture | `python build/python/cli/buildctl.py fixtures accrual 30/360` | Read-only |
| Reproduce a pinned defect | `python build/python/cli/buildctl.py defects SCH-DEF-007 [--run]` | Read-only; `--run` runs `buildctl test` |
| Git hooks | `bash scripts/dev/install-git-hooks.sh [--status\|--uninstall]` | Local Git config only |

Make wrappers: `make dev-db-up`, `make dev-db-down`, `make dev-db-status`, `make fixtures Q="..."`,
`make defects Q=...`, `make hooks-status`.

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

## Git hooks

See [git-hooks.md](git-hooks.md). The installer now refuses (exit 2, nothing changed) when enabling
`core.hooksPath=.githooks` would silently disable hooks you placed in `.git/hooks` or replace another
local `core.hooksPath`, and names the flag that resolves it.
