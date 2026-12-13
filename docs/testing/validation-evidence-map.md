# Validation and Evidence Map

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-10

This update reviewed check routing and evidence boundaries.

This page answers one question for every kind of check Meridian runs: **what does a pass actually
establish, and what does it not?** Use it before writing "verified", "tested", "accepted" or
"certified" in a PR, a status document or a stakeholder summary.

It is a map, not a second source of commands or status. Commands live in
[Engineering: Build/Test/Run](../engineering/README.md#buildtestrun), lane ownership in
[CI/CD ownership and rollout](../engineering/ci-cd-optimization.md), and delivery status in the
[roadmap registry](../roadmap/README.md) and the
[Implementation and Readiness Tracker](../product/implementation-todo-list.md).

## The evidence ladder

Each rung adds evidence the rungs below cannot supply. A higher rung does not replace a lower one,
and no rung is implied by the ones beneath it.

```mermaid
flowchart BT
    A["Implemented<br/>code merged on main"] --> B["Development-verified<br/>automated checks on synthetic data"]
    B --> C["Service-backed verified<br/>PostgreSQL and host integration suites"]
    C --> D["Live-verified (providers only)<br/>dated run against the real vendor"]
    C --> E["Independently reviewed<br/>separate reviewer, Level 2 and 3 changes"]
    D --> F["Operator-accepted<br/>owner exercises the workflow and records a decision"]
    E --> F
    F --> G["Production-certified<br/>release evidence chain, supported deployment only"]
```

| Rung | Means | Does not mean |
| --- | --- | --- |
| Implemented | The code path exists on `main`. | That it is reachable from a user workflow, configured by default, or correct. |
| Development-verified | Automated tests pass against Meridian's own contracts and deterministic synthetic fixtures. | Provider, custodian or broker behavior; operator usability; production fitness. |
| Service-backed verified | The behavior holds against a real PostgreSQL server and the composed host. | Behavior against a live vendor, a production database, or production data volumes. |
| Live-verified | A provider use was exercised against the real service, with a dated record kept privately by the owner. | Coverage of any other endpoint, entitlement, account type or date than the one recorded. |
| Independently reviewed | The evidence identifies the reviewer, commit, scope and decision. Record a separate agent review as AI critique and identify human review explicitly. | Operator acceptance or review of a later commit. |
| Operator-accepted | The owner exercised the workflow and recorded an acceptance decision against named evidence. | Production certification, or acceptance of later commits. |
| Production-certified | The release evidence chain passed for the supported deployment posture. | Support for unsupported postures (see [ADR-019](../adr/019-production-support-matrix-and-deployment-posture.md)). |

Provider claims use the four labels from the
[solo-developer workflow](../ai/solo-developer-workflow.md#provider-evidence-labels):
`synthetic-verified`, `live-verified`, `live-untested` and `unsupported`. Review levels (1, 2, 3)
are defined in the same document.

## What each check establishes

| Check | Where it runs | Establishes | Does not establish |
| --- | --- | --- | --- |
| .NET unit and contract tests | `scripts/ci.sh --lane verify-dotnet`; `Meridian CI / quality-gate` | Behavior of the C# and F# code against in-process fakes and golden fixtures; formatting and analyzer ratchets. | Database behavior, vendor behavior, Windows-only WPF rendering. |
| Database-gated tests in a focused local run | Your machine, without PostgreSQL or Docker | Nothing for the skipped tests: a focused run can exit 0 with every database-gated test it selected skipped. | That the change works against a database. Run `python build/python/cli/buildctl.py gated-tests --base origin/main` to list the gated tests a change needs and which hosted lane runs them. |
| First-ring tests (`buildctl first-ring`) | Your machine | That the test classes naming a changed type pass. | Behavior reached through other types, shared test helpers or consumer projects; run the `recommend-validation` project checks before pushing. |
| Service-backed integration tests | `Meridian CI / integration-gate` via `.github/workflows/service-backed-integrations.yml` | PostgreSQL-backed persistence, migrations and composed-host behavior on a disposable server. | Production database configuration, data volume, or recovery of real data. |
| PostgreSQL schema control | `.github/workflows/schema-control.yml` | Migration inventory, ordinal reservations and rebuild safety for schema changes. | That a migration is safe to apply to a specific installed database without a backup. |
| Browser workstation tests | `scripts/ci.sh --lane verify-browser` (`npm --prefix src/Meridian.Ui/dashboard run test`, then `run build`) | Vitest view-model and component behavior, contract generation, design-system asset sync, and a type-checked bundle. | End-to-end behavior against a running host with real data; visual correctness. |
| Demo smoke | `.github/workflows/demo-smoke.yml` | The database-less seeded demo starts and serves the workstation. | Anything about non-demo data roots or configured providers. |
| WPF on Linux | `verify-dotnet` on Linux | The desktop project compiles its non-Windows stub. | Any WPF behavior. The stub contains no WPF views. |
| WPF on Windows | `.github/workflows/windows-desktop-build.yml`; `tests/Meridian.Wpf.Tests` | Desktop build and view-model tests on Windows. | Pixel-level layout or operator usability; use the screenshot workflows and operator review for those. |
| Synthetic provider tests | Default .NET test roster | Adapter parsing, contract mapping and failure handling against recorded or simulated payloads (`synthetic-verified`). | That the vendor still returns that shape, honors that entitlement, or applies that rate limit. |
| Provider validation packet | `.github/workflows/provider-validation.yml` (weekly and manual) | A reproducible review packet and operator sign-off template for the Wave 1 provider set. | A live-verified result. The packet becomes evidence only after the owner reviews and records it. |
| Live-vendor and broker sandbox checks | Opt-in procedures such as the [Alpaca paper sandbox](alpaca-paper-portfolio-sandbox.md) | `live-verified` for the specific uses, accounts and dates recorded. | Other accounts, live (non-paper) trading, or later dates. |
| Security scans | Secret Scan (`gitleaks`) in `.github/workflows/ci.yml`; `.github/workflows/codeql.yml` (PRs and daily) | Absence of matched secret patterns; CodeQL findings for analyzed languages. | A security review, threat model, or penetration test. C# is analyzed with `build-mode: none`, so source-generator output is not analyzed; `main` is analyzed by the daily schedule, not on push. |
| Documentation checks | `scripts/ci.sh --lane verify-docs` | Front-matter, links, generated-doc freshness, source-README hashes, rules engine, skill and agent definitions, status-claim wording, and the guide drift check below. | That prose is accurate about behavior. Reviewers must still check claims against source. |
| Generated-output checks | `python build/python/cli/buildctl.py regen --fix` and the pre-push hook | Reviewed generated views match their sources for the pushed tree. | Correctness of the source the view is generated from. |
| Workflow hygiene | `scripts/ci.sh --lane verify-workflows` | Lane manifest consistency, action pinning and workflow vocabulary. | That a workflow's job logic is correct. |
| Golden-path and release readiness | `.github/workflows/golden-path-validation.yml`; `.github/workflows/release-readiness.yml` | Readiness dashboards and pilot-readiness evidence are internally consistent and current. Golden Path runs browser W4 parity and the pilot harness on pull requests and nightly; its WPF W4 job runs only on manual dispatch, and Windows Desktop Build covers those tests otherwise. | Operator acceptance; they report on evidence, they do not create it. |
| Production certification | `.github/workflows/production-certification.yml` (called from Meridian CI and installer packaging) | The release evidence chain described in [production certification evidence chain](../engineering/production-certification-evidence-chain.md). | Support outside the posture in ADR-019. |

## Reading a green pull request

Read the jobs and their summaries for the candidate commit. Meridian CI routes work by change
scope, so a green aggregate can include deliberate docs-only skips of .NET, browser or
service-backed suites. Credit development and integration verification only to checks that ran
and passed. Those checks do not establish:

- a provider is `live-verified`;
- an accounting, valuation or reconciliation rule is economically correct beyond the cases its
  tests assert (Level 2 review still applies);
- an operator has accepted the workflow;
- the build is production-certified.

A merged PR is not a closed roadmap item. Status changes only when the roadmap row and its
evidence agree ([claim rules](../product/README.md#stakeholder-claim-rules)).

## Writing an honest "Checks actually run" section

List only commands you ran, with their result. Mark anything you did not run as not run, and say
why. Prefer the narrowest command that covers the touched area:

```bash
python build/python/cli/buildctl.py recommend-validation
bash scripts/ci.sh --lane verify-docs
```

When a local machine cannot run a lane reliably, use the manual `Targeted Test` workflow described
in [CLAUDE.md](../../CLAUDE.md#quick-commands) rather than reporting an unexecuted check as passing.

## Drift protection for this page

`build/scripts/docs/check-cli-flag-docs.py` separately checks every documented `Meridian` command in
`README.md` and `docs/` against the flags declared in `src/`; see the [CLI Reference](../reference/cli-reference.md).

`build/scripts/docs/check-guide-references.py` checks that every repository path written in
backticks on this page and on [Common Workflows](../start/common-workflows.md) exists, and that
every `--option` used in a `Meridian.csproj` command on those pages is a documented host option.
Its regression suite, `tests/scripts/test_check_guide_references.py`, runs in the docs lane
through `build/scripts/ci/run-script-tests.py`.

`build/scripts/docs/check-doc-path-references.py` applies the path half of that check to every
canonical documentation lane (reference, operators, architecture, start, development, testing,
security and domain), with a baseline for intentional legacy paths. Its suite,
`tests/scripts/test_check_doc_path_references.py`, also asserts that the current tree has no new
missing paths. It establishes that named paths exist, not that the surrounding text is accurate.

`build/scripts/docs/check-doc-route-citations.py` does the same for `/api/...` routes cited in
those lanes and in `docs/ai/claude`, with a baseline for intentional historical citations. Its
suite, `tests/scripts/test_check_doc_route_citations.py`, asserts that the current tree has no new
unresolved citations and no method mismatches. Where a citation names a method (`POST /api/...`,
or a method cell beside one route in a table), the method must be one mapped for that path,
unless the resolver cannot see every mapping of the path. A pass means that a mapping matches the
path and, where checked, the method. It does not establish the permission or behavior the
document describes.
