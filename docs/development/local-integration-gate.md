# Local Integration-Gate Rehearsal

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-07

`Meridian CI / integration-gate` runs Meridian's PostgreSQL-backed suites (Meridian, Direct
Lending, Demo and the acceptance rehearsal). Reproducing it by hand means reading
`.github/workflows/meridian-ci.yml` and `.github/actions/service-backed-integrations/action.yml`,
starting PostgreSQL, exporting eight `MERIDIAN_*_CONNECTION_STRING` variables, creating three extra
databases, building four test projects, running six test processes with the right filters and
databases, and validating the TRX files: about twenty commands. `buildctl.py integration-env`
does it in two or three, against a server that can only be on this machine.

A local pass is rehearsal evidence. The hosted `integration-gate` (PostgreSQL 17 on
`ubuntu-latest`) remains the required check; `recommend-validation` lists it as required and
names this command as its optional local rehearsal.

## When to use this or `dev-db`

[`buildctl.py dev-db`](local-dev-tools.md) is a different tool. It runs a native, checkout-owned
PostgreSQL cluster and exports only `MERIDIAN_TEST_POSTGRES_CONNECTION_STRING`, the test-only
fallback. Use it for everyday PostgreSQL-backed test runs. Use `integration-env` when you need
what the hosted gate does: the eight host `MERIDIAN_*_CONNECTION_STRING` variables, the declared
suite processes and databases, and TRX validation.

## Quick start

With Docker running (a disposable PostgreSQL 17 container, the image the hosted job pins):

```bash
python3 build/python/cli/buildctl.py integration-env up      # start or reuse; create databases
python3 build/python/cli/buildctl.py integration-env run     # build, run all suites, validate TRX
python3 build/python/cli/buildctl.py integration-env down    # remove this checkout's container
```

With a PostgreSQL server you already run on this machine (no Docker):

```bash
export MERIDIAN_LOCAL_PG_PASSWORD='<your local password>'   # PowerShell: $env:MERIDIAN_LOCAL_PG_PASSWORD = '...'
python3 build/python/cli/buildctl.py integration-env up --external     # creates only missing databases
python3 build/python/cli/buildctl.py integration-env run --external --suite direct-lending
```

Make wrappers: `make integration-env-plan|up|run|down` with `EXTERNAL=1`, `PORT=`, `SUITE=`,
`FILTER=` and `NO_BUILD=1`.

## Actions

| Action | Effect | Changes anything? |
| --- | --- | --- |
| `plan` | Target, guard verdict, reachability, Docker and container ownership, databases, suites, per-process filters and databases, the build commands, and the inherited variables that will be withheld. `--json` for agents. | No |
| `up` | Container mode: create (or restart, or reuse) `meridian-integration-pg-<port>` bound to `127.0.0.1`, wait for readiness, create missing databases. `--external`: create only missing declared databases. | Local container and databases only |
| `env` | Print `bash` or `--shell pwsh` assignments of the eight connection strings, for running `dotnet test` yourself. With `--external` they reference `MERIDIAN_LOCAL_PG_PASSWORD` instead of containing it. | No |
| `run` | Build the selected projects (`--no-build` to reuse), run each declared process with its own database and filter (narrowed by `--filter`), validate TRX with `validate-test-results.py`, and write `run-summary.json`. | Test schemas inside the isolated databases; results under `artifacts/` |
| `down` | Remove the container `up` created for this checkout and its anonymous volume. Refused with `--external`. | Only that container |

`--suite` takes a declared suite name or prefix (`meridian`, `direct-lending`, `demo`,
`rehearsal`) and can repeat. `--filter` is ANDed into each selected suite's own filter, so the
suite's categories (for example `Category!=LiveProvider`) always stay in force; use it to
reproduce one failing integration test:

```bash
python3 build/python/cli/buildctl.py integration-env run --suite meridian \
  --filter "FullyQualifiedName~AtomicTaxLotJournalStoreTests" --no-build
```

## Results

Each run writes to a new `artifacts/test-results/local-integration/<UTC timestamp>/` (or
`--results-dir`, which must be empty so earlier TRX files can never count as evidence). It holds
per-suite TRX and coverage, `skip-evidence.json` from the same validator the hosted job uses, and
`run-summary.json`: commit and dirty flag, target (without password), suites, filter, withheld
variables, and every step's command, exit code and duration, with `"authoritative": false`. An
interrupted run (Ctrl+C) still writes a partial summary with `"outcome": "interrupted"`.

Exit codes: `0` passed, `1` a build, test process or TRX validation failed, `2` refused (nothing
changed), `3` a prerequisite is unavailable (nothing changed), `130` interrupted.

## Safety rules

- **Loopback only.** `--host` must be `localhost`, `127.0.0.0/8` or `::1`, for every action.
  There is no override; shared and production databases are never targets.
- **Inherited settings withheld.** `run` removes every inherited `MERIDIAN_*_CONNECTION_STRING`
  and `MERIDIAN_DATABASE_URL` from the test processes and replaces the eight it owns, so an
  exported production setting cannot reach a test. `plan` names what will be withheld.
- **Create, never drop.** Only the databases declared in
  `build/scripts/ci/integration_evidence.py` are created, and only when missing. Nothing drops,
  alters or truncates a database; tests create and remove their own schemas.
- **Owned containers only.** Containers carry `meridian.dev.role=integration-db` and a
  `meridian.dev.checkout` hash of the checkout path. `up`, `run` and `down` refuse a container
  without both, and `up` refuses a port another process already holds. Two checkouts run side by
  side with different `--port` values.
- **No secrets in output.** The container password is the disposable credential the hosted job
  already publishes. An external server's password comes from `MERIDIAN_LOCAL_PG_PASSWORD`, is
  passed to `psql` through `PGPASSWORD`, is redacted from every message and summary, and is not
  passed on to test processes except inside the connection strings.
- **Repeatable.** `up` is idempotent: rerunning after an interruption restarts a stopped owned
  container and creates only the databases that are still missing.

## How it stays aligned with CI

The suite list, filters, process split and databases are read at run time from
`integration_evidence.py`, and processes are prepared with the functions of
`run-service-backed-integrations.py` that the hosted job runs. The connection variable names,
image digest and container credential are constants checked against the `integration-gate` job
by `tests/scripts/test_integration_env.py`, so a workflow change that is not mirrored here fails
the script tests.

Differences from the hosted job: processes run one after another rather than in concurrent
database lanes; schema-dump evidence and the commit-bound receipt are not produced; `--external`
servers may run a PostgreSQL major other than 17 (`plan` says so).

## Platforms

The tool is Python and passes arguments without a shell, so it runs on Linux, macOS and Windows.
Validated on Linux with `--external` against PostgreSQL 16 (see the pull request that introduced
it). Container mode on Docker Desktop for Windows and macOS is expected to work but has not been
validated in this repository's sessions.
