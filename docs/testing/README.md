# Testing Documentation

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-08

Use [Engineering](../engineering/README.md#buildtestrun) for current build and test commands.
This folder owns scenario-specific acceptance procedures and retained evidence.

| Task | Document | Scope |
| --- | --- | --- |
| Run the paper-cockpit regression slice | [Wave 2 acceptance tests](WAVE2_ACCEPTANCE_TESTS.md) | Automated checks and failure diagnosis. |
| Capture paper-session continuity evidence | [Wave 2 reliability runbook](wave2-cockpit-reliability-evidence-runbook.md) | Automated and manual evidence sequence. |
| Understand the original Wave 2 gates | [Wave 2 gate checklist](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/summaries/WAVE2_ACCEPTANCE_GATE_CHECKLIST.md) | Historical requirements and implementation snapshot. |
| Validate Alpaca account synchronization, orders, recovery, reference data and market data | [Alpaca paper sandbox](alpaca-paper-portfolio-sandbox.md) | Opt-in read-only, order-lifecycle, governed order-path, reference-data and market-data broker evidence, deterministic fixtures, and validation limits. |
| Verify Alpaca corporate-action coverage, revisions and source comparisons | [Corporate-action coverage](alpaca-corporate-action-coverage.md) | Public schema examples, independent issuer/exchange facts, synthetic broker effects, retained raw evidence and review-only boundaries. |
| Verify accounting trust corrections | [Accounting trust acceptance](accounting-trust-corrections.md) | Scenario checklist; operator decisions remain explicit. |
| Verify posted amount provenance | [W10 amount provenance](w10-amount-provenance.md) | Scoped evidence selection, review regressions, and validation limits. |
| Evaluate close readiness and mark freshness | [W10 operator acceptance](w10-mark-seam-operator-acceptance.md) | Current integration boundary, historical candidate evidence, population and pending operator decisions. |
| Inspect retained W10 evidence | [Candidate evidence packet](evidence/w10-615abde9/README.md) | Results bound to its recorded commit and environment. |
| Continue the SEAM refresh and blocker rechecks | [2026-10-06 SEAM continuation](evidence/w10-seam-refresh-20261006/README.md) | B1/D1 repair evidence, preserved operator decisions and SEAM-before-MARK session order. |
| Review the integrated SEAM browser reproduction | [2026-10-07 browser packet](evidence/w10-seam-merge-20261007/README.md) | Candidate-bound tests, rendered simulations and dependency identity; live decisions remain pending. |
| Review the SEAM selection and evidence consistency fixes | [Reviewed-source packet](evidence/w10-seam-reviewed-20261007/README.md) | Historical `12565b9` browser checks, WPF compilation and runtime history; later integration needs separate validation. |
| Validate endpoint isolation and concurrency | [Endpoint fixture isolation](endpoint-fixture-isolation.md) | Reproducible benchmark and recorded isolation evidence. |

A procedure describes what to verify; a retained packet records what was actually observed. Keep
packet dates, commits, and unresolved findings intact. Readiness and release acceptance remain in
the [readiness tracker](../product/implementation-todo-list.md) and [roadmap registry](../roadmap/README.md).

New packets keep a summary `README.md` and small, reviewable inputs (manifests, selected JSON,
screenshots). Raw logs, archives and payloads over 256 KB go to CI artifacts instead:
`build/scripts/ci/check-evidence-footprint.py` (docs CI lane) fails on any new raw file and on growth
of the 177 raw files recorded in `build/config/evidence-footprint-baseline.json`. Deleting retired
raw files is always allowed; lock the reduction in with `--tighten-baseline`.

## What each validation establishes

A green check proves only its own scope. Development verification on synthetic data does not imply
operator acceptance or production certification; see the
[solo-developer workflow](../ai/solo-developer-workflow.md#completion-vocabulary).

| Validation | Where it runs | What a pass establishes | What it does not establish |
| --- | --- | --- | --- |
| .NET unit roster (`run-dotnet-ci-tests.py`, filter `Category!=Integration&Category!=Performance`) | `Meridian CI / verify-dotnet`; `bash scripts/ci.sh --lane verify-dotnet` | Code behaves as its tests specify on Linux, using synthetic fixtures | WPF or Windows behavior, database behavior, live providers |
| PostgreSQL integration suites (`Meridian.Tests` ×2, `DirectLending`, `Demo`, `Rehearsal`) | `Meridian CI / integration-gate` (PostgreSQL 17) | Database-backed stores, migrations in use, and rehearsal evidence on a disposable server | Production data, upgrade of an existing installation |
| Database-gated tests in a local focused run | Your machine | Nothing, when skipped: a focused run can exit 0 with every database-gated test skipped | Run `python build/python/cli/buildctl.py gated-tests --base origin/main` to see which gated tests a change needs and whether they ran |
| Browser Vitest suites, lint, strict types and bundle build | `Meridian CI / verify-browser` | Dashboard behavior against fixtures and the generated route contracts | Behavior against a live host, other browsers than the test environment |
| WPF, lifecycle supervisor and setup tests (`net10.0-windows`) | Windows Desktop Build (path-filtered PRs, nightly, manual) | Desktop view models, shell navigation and installer logic on Windows | Anything when the workflow was not triggered; the Linux gate builds only a stub |
| Golden Path validation | Golden Path Validation (path-filtered PRs, nightly; WPF W4 on manual runs) | Browser W4 parity and the pilot harness | Operator acceptance |
| Seeded demo boot | Demo Smoke (path-filtered PRs, nightly, manual) | The demo seeds and serves | Correctness of non-demo configurations |
| Schema control | PostgreSQL Schema Control (path-filtered PRs, manual) | Migrations apply on PostgreSQL 16, policy and drift checks pass | Data migration of an existing installation |
| Docs and workflow checks (`verify-docs`, `verify-workflows`) | `Meridian CI / verify-docs-workflows` | Generated docs are fresh, registries validate, links and documented CLI flags resolve, script tests pass | That prose claims are true; reviewers still check claims against source |
| CodeQL and Secret Scan | CodeQL (PRs, merge groups, daily on `main`), CI / Secret Scan | Static analysis and secret scanning found nothing at their configured thresholds | Absence of vulnerabilities; C# runs with `build-mode: none`, so source-generator output is not analyzed |
| Provider smoke and validation workflows (IB API smoke, Robinhood options smoke, provider validation) | Manual or scheduled | The named adapter compiles or responds as scripted in that run | Live entitlement or acceptance unless a dated live run is retained; label results `synthetic-verified` or `live-untested` otherwise |
| Operator acceptance and production certification | Human review on a release commit | Recorded in the [readiness tracker](../product/implementation-todo-list.md) and roadmap evidence | Not produced by any automated check |

`Meridian CI / quality-gate` is the authoritative merge gate for the four canonical lanes. Workflow
triggers and job details: [workflow guide](../../.github/workflows/README.md) and
[CI/CD ownership](../engineering/ci-cd-optimization.md).

## Shared PostgreSQL fixtures

Set `MERIDIAN_TEST_POSTGRES_CONNECTION_STRING` to use one synthetic PostgreSQL server across
database fixtures. Each fixture retains its own schema, migrations, capability activation and
cleanup. An explicit domain connection variable takes precedence over this test-only alias;
the existing Docker fallback and disable-Docker policy remain unchanged.

The alias is consumed by test infrastructure. Leave production connection variables unset when
testing an unconfigured host, so fixture server selection does not change startup configuration.

The domain variables (for example `MERIDIAN_LEDGER_CONNECTION_STRING`) are the same ones the host
reads, and fixtures create schemas and clone and drop template databases on whatever server they
resolve. `PostgresTestServer` therefore accepts an external endpoint only when every host is
`localhost`, a loopback address, or a Unix socket path. Any other host fails the fixture with an
error naming the variable, host and database (never the password). For a disposable test server
elsewhere, set `MERIDIAN_TEST_POSTGRES_ALLOW_REMOTE=1`. A database on your own machine still
passes, so do not point these variables at local data you want to keep.
Linux containers running process-containment tests need an init or subreaper that collects exited
orphan processes; the containment assertions still require every worker and descendant to stop.

## Synthetic scenario contract

Default tests and demonstrations use seeded, deterministic synthetic scenarios. A scenario is acceptable when it fixes, in checked-in data or code:

- the institutions, parties, and accounts (synthetic identifiers only, no real account data),
- the market events, prices, corporate actions, statements, and broker events, with a fixed as-of date and seed,
- the expected outcomes with known values: holdings, cost basis, journals (balanced), reconciliation differences, and close balances.

Re-running a scenario must produce identical results. Existing examples:

- [`tests/fixtures/portfolio/mixed-credit-status-set.json`](../../tests/fixtures/portfolio/mixed-credit-status-set.json), generated by `generate_mixed_credit_status_set.py` next to it, with `source-payloads/` (synthetic funds, 50 direct loans, fixed income, equity, credit facility, as of 2026-06-04).
- Golden fixtures under `tests/fixtures/corporate-actions/golden`, `fund-economics/golden`, `schedules/golden`, and `security-master/` (terms, schedule validation).
- `tests/Meridian.Tests/Reconciliation/Fixtures` for reconciliation inputs.
- The seeded W10 population recorded in [`evidence/w10-615abde9/population.json`](evidence/w10-615abde9/population.json) (historical, commit-bound).

Simulated success proves Meridian's behavior against its own contract. It is not evidence of provider or custodian behavior; use the `synthetic-verified` and `live-untested` labels from the [solo-developer workflow](../ai/solo-developer-workflow.md#provider-evidence-labels).

Scenario index: [Synthetic scenario index](synthetic-scenario-index.md) lists each existing scenario with its path, coverage, seed or as-of date, consuming tests, and which outcomes are and are not asserted.

Follow-ups:

- Done: the index above; a python consistency check for the fund-economics worked examples (`tests/scripts/test_fund_economics_golden_consistency.py`).
- Blocked on dotnet: a C# end-to-end test over the mixed-credit set with expected recon differences and close balances (no C# test loads it today); a bank/custodian/broker/administrator scenario with close balances; multi-account corporate-action and fund-close assertions.
- Open, no tooling needed: a uniform seed and as-of convention for scenario manifests (many entries are "not recorded" in the index).

## Retained upstream evidence links

The [WAL checksum packet](evidence/wal-checksum-2026-10-07/README.md) retains third-party diagnostic
source and original Markdown under a checksum-bound manifest. The copied
`components/native/doc_benchmarks.md` contains an unresolved upstream-relative `../readme.md` link;
it is historical source context, not navigation to a maintained Meridian guide. The link checker
continues to report it rather than claiming it resolves. Use the packet's
[third-party notices](evidence/wal-checksum-2026-10-07/third-party-notices/README.md) and
[native component context](evidence/wal-checksum-2026-10-07/components/native/README.md) for provenance
and navigation. Do not repair links inside that immutable snapshot by changing its original bytes.
