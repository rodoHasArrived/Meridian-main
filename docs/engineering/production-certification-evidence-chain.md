# Production-Certification Evidence Chain (PRD-000, PRD-013–PRD-017; PRD-111 Recovery)

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-11-14
**Scope:** the six evidence-gated P0 rows in the
[production-readiness tracker](../product/implementation-todo-list.md) — what evidence exists,
what an agent can still generate, and exactly which decisions and activations require a human.
The `PRD-015` recovery evidence gate is shared with the recovery portion of open P1 row `PRD-111`.

The tracker retains 14 of 21 P0 rows historically implementation-complete, 6 evidence-gated,
1 implementation-in-progress (`PRD-002`), and 0 production-certified. This ledger is the working surface for closing the 6: it records hosted
evidence as it is minted (run links, artifacts, dates), keeps the remaining human actions
explicit, and must be refreshed whenever a hosted run creates or invalidates evidence. It does
not change the tracker's release-gate semantics; the tracker stays authoritative for row state.

## First-Release Train And Scope

The release coordinator is `Desktop Installer Release`. Its reusable certification dependency
owns PostgreSQL/zero-skip, dependency, recovery-drill and documentation evidence; the coordinator
also runs published-host smoke and signed installer lifecycle certification at the event SHA.
It emits the completed evidence bundle and `release-candidate-evidence.json` only after upstream
jobs and the six-row P0 checker pass; failures retain upstream receipts and readiness summaries,
without a certified candidate JSON or completed bundle upload.
Follow [Deployment and Packaging Operations](../operators/deployment-packaging.md#one-commit-candidate-train)
for rehearsal, signing activation and the green-`main` `v0.1.0-rc.2` tag procedure.

The bounded first envelope is **Windows 11 x64 only** for numeric version `0.1.0`, including
release candidates, under [ADR-019's scope amendment](../adr/019-production-support-matrix-and-deployment-posture.md#first-release-architecture-scope-2026-11-14)
and `DEC-PRD014-FIRST-ENVELOPE-001`. Later versions retain native x64 and ARM64 requirements.
The bounded MSIX policy maps `0.1.0-rc.N` to `0.1.0.N` (`N=1..65534`) and stable `0.1.0`
to `0.1.0.65535`, preserving an installable RC-to-stable upgrade path.
Historical dual-architecture rehearsal receipts remain historical evidence. Missing signing,
recovery-objective acceptance or required-check activation remains a blocker; wiring this train
does not manufacture those decisions or close `PRD-002`.

## Ledger

| Row | Evidence gate (tracker) | Automation state | Hosted evidence to date | Remaining human action |
| --- | --- | --- | --- | --- |
| `PRD-000` | Core-team approval of ADR-019/ADR-020; clean installed publish/start/update/rollback receipts from the release commit | ADR-019 and ADR-020 are complete and implementation-linked; posture guard, lifecycle control plane, and receipts have focused proof | **Signed 2026-10-20** (`DEC-PRD000-SUPPORT-MATRIX-001`); ADR-019 now also requires and implements a non-Windows platform fail-closed | **Signed-tag receipts** from a release-candidate tag run: `v0.1.0-rc.1` (pushed 2026-10-21 on `c51c5d8d`) failed closed at eligibility and its tree's `verify-docs` lane is red, so the receipts come from `v0.1.0-rc.2` on a green `main` head once the signing secrets exist (see [PRD-014 activation](#prd-014-signing-secret-and-arm64-runner-activation)) |
| `PRD-013` | Successful `web-workstation`/`win-x64` hosted `Publish Smoke` run attached to the release commit | Workflow starts the exact published artifact with required auth and dedicated PostgreSQL, then fetches startup/health/shell/assets. Eight hosted attempts drove out the full defect chain (publish contract, PostgreSQL discovery, elevated initdb ACLs, exit mutex affinity, unbounded pg_ctl pipe drain, first-boot budgets, lifecycle-bridge DI); every fix is receipt-evidenced | **First green run exists:** [run #15 / 30347353295](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30347353295) on candidate `d64506650` (2026-07-28) — publish, install, supervised dedicated-database startup, and all endpoint probes passed | Re-dispatch on the frozen release commit and keep that run link here |
| `PRD-014` | Protected signing secret, native lifecycle receipts for the declared envelope, successful predecessor lookup, green tag workflow | Installer release creates SHA-256 checksums, SPDX SBOMs, GitHub attestations; tag release blocks on install/launch/update/repair/rollback/uninstall receipts for every supported architecture (x64 only for v0.1.0; first-release N-1 may be explicitly not applicable) | `v0.1.0-rc.1` pushed 2026-10-21 on `c51c5d8d` (merge of PR #3239); [tag run 39630903593](https://github.com/rodoHasArrived/Meridian-main/actions/runs/39630903593) failed closed at eligibility with `signing-secrets-unavailable` (both signing secrets empty); nothing built or published. `c51c5d8d`'s own `Meridian CI` is red on `verify-docs` (source-hash drift), so that tag cannot certify even with secrets | **Provision `MDC_SIGNING_CERT_PFX_BASE64` / `MDC_SIGNING_CERT_PASSWORD` in `desktop-release-signing`, then cut `v0.1.0-rc.2` from a green `main` head (green again since `6c961c09`)** (see [PRD-014 activation](#prd-014-signing-secret-and-arm64-runner-activation)) |
| `PRD-015` | Dated release-commit `production-recovery-drill-*` artifact, bound verification/reconciliation/acceptance evidence, and a separate independently evaluated receipt with `objectiveStatus: proven` under RPO 3600s/RTO 7200s | Schema-version-2 producer separates `backupDurationSeconds`/`restoreDurationSeconds` from objective measurements and records verified-point/loss milestones. The standalone validator recomputes point age and declared-loss-to-acceptance time; automation supplies no reconciliation or operator acceptance. | Green candidate archive round-trip receipts exist, including [first all-green certification run #19 / 30967937407](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30967937407) on `b3bd557876523b81a2791f4bfd814647035f389a`. Historical receipts prove archive operations/state probes only; no accepted recovery-objective evidence is recorded. | **Complete recovery and record operations-owner acceptance/review** on the frozen release commit; the row stays evidence-gated (see [PRD-015 review](#prd-015-recovery-drill-operator-review)) |
| `PRD-016` | Green hosted `Production Certification` run on the release commit; repository administrator activates it as a required release check | The workflow runs deterministic PostgreSQL integrations with Cobertura coverage, a zero-skip TRX gate, post-test schema capture, and NuGet/npm scans. Candidate `b3bd557876523b81a2791f4bfd814647035f389a` completed the ordered harness repair without narrowing either integration filter | **First all-green candidate run:** [#19 / 30967937407](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30967937407) on 2026-08-05 — `Meridian.Tests` 781/0/0, Direct Lending 7/0/0, zero-skip aggregate 788/0/0 with `certifiable: true`, and all four jobs green. The successful post-test schema capture produced header-only table and migration-ledger inventories after teardown, proving cleanup rather than substantive migrated-schema coverage | Re-dispatch on the frozen release commit, then **required-check activation** by a repository administrator (see [PRD-016 activation](#prd-016-required-check-activation)) |
| `PRD-017` | Local docs/hash validators and the hosted documentation evidence job green on the final candidate commit | `run-docs-automation.py --profile core` plus drift rejection runs inside `Production Certification` | The same-commit documentation job passed in [run #19 / 30967937407](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30967937407) on candidate `b3bd557876523b81a2791f4bfd814647035f389a` | None beyond keeping the frozen release commit drift-free (agent-runnable; commands below) |

`PRD-111` remains **open**. Its recovery-objective evidence uses the same `PRD-015` gate above;
its dated alert, incident, and diagnostics evidence and remaining observability instrumentation
are separate open requirements in the [tracker](../product/implementation-todo-list.md).
A green recovery job or `status: passed` archive receipt may still have `objectiveStatus: unproven`.
The historical hosted-run log below records archive execution; it does not certify recovery
objectives or provide reconciliation/acceptance that was never recorded.

## Hosted-Run Diagnosis: Production Certification run #4 (2026-07-27)

### 2026-09-06 regression diagnosis

[Run 34009195583](https://github.com/rodoHasArrived/Meridian-main/actions/runs/34009195583)
on `87f91548455be9932069b597ea0381a1a67917e4` passed recovery and documentation evidence but failed
dependency evidence and integration tests (899 passed, 6 failed, 0 skipped). Direct Lending did
not run because the first test command failed. This is not a release-certifying result.

The repair candidate updates Browserslist from 4.28.2 to 4.28.9 to remove the two high-severity
advisories. It restores authorized detailed-health schema tests, enables PostgreSQL error detail
only on the collision-diagnostic test connection, and verifies the retired Lean stop route's
explicit 501 problem response. Operations Continuity now carries typed journal provenance into
the posting command; seeded fixtures must retain their mark instead of entering as real data.
The PostgreSQL scenario also proves rejection of unmarked fixture evidence without a journal commit.
These changes require a fresh complete certification run; they do not close any P0 evidence gate.

The follow-up storage review found that `AuditChainService` logged a prior-tail read failure and
continued an append with an empty predecessor. The candidate now validates retained links before
extending the chain and refuses malformed or broken history without modifying it. A process-level
integration scenario starts three independent writers and checks all 36 retained entries, closing
the gap between the previous same-process concurrency test and the PRD-009 multi-process requirement.
Fresh hosted validation is required for this follow-up as well.

The WAL process-recovery scenario adds the PRD-009 low-volume termination proof: its child appends
one record without an explicit flush or commit, the parent observes the lifecycle-owned delayed
flush while the child is alive, then kills the child without disposal and recovers exactly that
record using a fresh WAL instance. This proves process termination recovery, not power-loss durability.

Run [30283696811](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30283696811)
(`workflow_dispatch`, `main` @ `104171091`) failed all four jobs. Per-job root causes and their
dispositions:

| Job | Root cause in run #4 | Disposition |
| --- | --- | --- |
| deterministic PostgreSQL integration and coverage evidence | 541 failed / 218 passed / 759 total in 10s — the main-wide PostgreSQL test-harness debt (shared-fixture poisoning, destructive tests, reference-equality assertions) documented in the [2026-07-27 audit §2](production-readiness-audit-2026-07-27.md). Failure modes are heterogeneous (missing relations, FK violations, NREs, assertion failures), not one root cause. | **Remediated on candidate `b3bd557876523b81a2791f4bfd814647035f389a`.** [Run 30967937407](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30967937407) first proved both unchanged integration filters and the zero-skip gate green. The 541/218/759 result remains the historical baseline. |
| NuGet and npm dependency evidence | `npm audit --audit-level=high` exits non-zero while the risk-accepted `react-router` advisory (GHSA-qwww-vcr4-c8h2, no patched 7.x, unreachable server-side path) exists — the job could never pass as written, which would also have hidden any new advisory behind the expected failure. | **Fixed in this candidate.** Advisories now gate through `build/scripts/ci/validate-npm-audit.py` against the reviewed register `build/config/security/npm-audit-accepted-advisories.json` (mirroring `KV-2026-002` in [known-vulnerabilities](../security/known-vulnerabilities.md)). Fail-closed: unlisted, expired, or ceiling-exceeding advisories and missing/error audit reports all fail; stale acceptances fail until pruned. |
| encrypted backup and clean restore drill | `invoke-production-recovery.ps1` connection-string parsing defect (`DbConnectionStringBuilder` property assignment adapted as a dictionary write) — every backup/restore/drill failed at preflight. | **Fixed on `main`** in `ff620a73e` (after run #4); `ProductionRecoveryScriptTests` proves the parse end-to-end. Candidate run #5 then surfaced the next defect in the chain: the runner image ships PostgreSQL 16 client tools and `pg_dump` 16 refuses to dump the `postgres:17` service. **Fixed in this candidate** by installing `postgresql-client-17` (PATH-pinned) in both PostgreSQL-service jobs — the same skew would have voided the integrations job's schema-evidence capture once its tests pass. |
| same-commit documentation evidence | Generated-doc drift on `main` @ `104171091` (`ai-inventory-report.json`, `doc-health-dashboard.md` stale against sources). | **Fixed on `main`** by the subsequent regeneration commits; the core profile is drift-free on this candidate. |

Earlier context: runs #1 (2026-07-21), #2 (scheduled, 2026-07-26), and #3 (2026-07-27, branch)
also failed; run #4 remains the authoritative historical baseline diagnosis, while run 30967937407
is the first all-green candidate evidence.
`Publish Smoke` history: 7 runs; the two green runs
([#6](https://github.com/rodoHasArrived/Meridian-main/actions/runs/29457840313),
[#7](https://github.com/rodoHasArrived/Meridian-main/actions/runs/29458571835), 2026-07-15)
published `collector`/`win-x64`, so the `web-workstation`/`win-x64` evidence PRD-013 requires has
never been minted.

## Human Action Register

Everything in this section requires a decision or privilege an agent does not hold. Each item
names the actor, the exact steps, and where to record the outcome.

### PRD-000: ADR-019/ADR-020 approval package

**Actor:** core-team.
**Decision:** approve the v1 production envelope — the single-operator, single-company,
single-node local workstation (Windows 11 x64, .NET 10, installer lane, loopback browser
workstation plus WPF shell, `AuthenticationMode.Required`, local WAL/atomic stores with
supervisor-managed dedicated local PostgreSQL) — and its lifecycle control plane.

Approving [ADR-019](../adr/019-production-support-matrix-and-deployment-posture.md) ratifies:

1. The support matrix in §1, including that container (`deploy/docker/`, `deploy/k8s/`),
   systemd, remote/browser-hosted `ProductionApi`, and multi-node topologies remain
   **experimental, fail-closed** material outside the v1 envelope.
2. The recorded scope amendment in §1: the `PRD-000` completion-evidence item "a
   `ProductionApi` integration test that starts successfully" is re-scoped to "the supported
   local-workstation posture composes and starts; every experimental posture fails closed with
   a diagnostic naming the prohibited bindings".
3. The enforcement seam: one typed `MeridianDeploymentPosture`, one
   `ProductionServiceRegistrationPolicy`, and the final-graph
   `ProductionRegistrationGuardService` validating the complete collection at host start.

Approving [ADR-020](../adr/020-lifecycle-control-plane.md) ratifies the per-user supervisor /
host process split, dedicated-PostgreSQL ownership rules, readiness contract, deterministic
drain/flush ordering, and lifecycle receipts.

**Recorded 2026-10-20** in one change: both ADR status lines read `Accepted (core-team sign-off 2026-10-20)`, `DEC-PRD000-SUPPORT-MATRIX-001` is in the decision log, and the tracker's `PRD-000` rows carry the signature. The same decision accepted the ~1 GB consumer download for the `v0.1.0-rc` line and amended the matrix OS row to "Windows 11 (x64 and ARM64)" so it matches the PRD-014 receipts. The steps below remain as the procedure that was followed.

**To record sign-off (all three, same change):**

1. Flip the **Status** line of both ADRs to `Accepted (core-team sign-off YYYY-MM-DD)`.
2. Append a decision to `docs/roadmap/data/decision-log.yml` (adjust date and wording only):

   ```yaml
   - id: DEC-PRD000-SUPPORT-MATRIX-001
     title: Ratify ADR-019/ADR-020 v1 local-workstation production envelope
     status: accepted
     decided_on: YYYY-MM-DD
     owner_lane: Runtime Host and Architecture
     summary: Core-team sign-off on the ADR-019 support matrix and typed deployment posture and the ADR-020 lifecycle control plane. This is the PRD-000 signed support matrix artifact; container, systemd, remote ProductionApi, and multi-node topologies stay experimental and fail closed. The PRD-000 completion-evidence amendment recorded in ADR-019 §1 is ratified.
     related_roadmap_items:
       - W7-LIVE-001
   ```

3. Update the `PRD-000` rows in the
   [tracker](../product/implementation-todo-list.md) and this ledger: the sign-off half of the
   gate closes; the clean installed publish/start/update/rollback receipts from the release
   commit remain.

### PRD-014: signing secret and ARM64 runner activation

**Actor:** repository administrator (secrets, runners) plus release engineering (tag).

1. Create the protected signing secrets the installer workflow consumes
   (`.github/workflows/desktop-installer-packaging.yml`): `MDC_SIGNING_CERT_PFX_BASE64`
   (base64 PFX) and `MDC_SIGNING_CERT_PASSWORD`. The workflow only releases the password on
   `refs/tags/v*`; store both as repository or environment secrets protected by a tag ruleset
   so only release tags can read them.
2. **First-envelope scope decision (2026-11-14):** v0.1.0 and its release candidates support
   Windows x64 only. ARM64 is formally excluded by the ADR-019 amendment and
   `DEC-PRD014-FIRST-ENVELOPE-001`, rather than accepted through emulation or a packaging-only
   check. Later releases retain native x64 and ARM64 certification. Historical ARM64 rehearsals
   used the hosted `windows-11-arm` label; current capacity and same-commit signed lifecycle
   evidence are still required before a later envelope can claim ARM64 support.
3. ~~Ensure the prior (N-1) release artifact is available.~~ **No longer required for the first
   release (2026-08-19).** The lane derives first-release mode from repository state: when no
   published predecessor exists, the update and rollback legs are recorded as `not-applicable`
   with a reason instead of failing closed. A failed release query stays fatal, so this cannot be
   mistaken for a missing predecessor. From the second release onward the N-1 artifact is required
   again, and is produced by the first release.
4. **Tagged 2026-10-21:** `v0.1.0-rc.1` is on `c51c5d8d2cab537cb422408f175587b59938c8a5`, the
   merge commit of [PR #3239](https://github.com/rodoHasArrived/Meridian-main/pull/3239) on
   `main`, pushed by the repository owner (the agent session's branch-scoped credential returned
   HTTP 403 for tag refs). The 2026-10-20 determination had chosen `a9d470c3` for its ten-workflow
   green receipt; the owner moved the target to the merge commit so the candidate contains the
   controls it certifies (ADR-019/ADR-020 signatures, the platform fail-closed guard, the
   concurrent-configuration lock shared with the WPF shell, and the credential-audit journal), which
   is the same-commit evidence the previous entry said a later candidate would need. The receipt
   trade-off is therefore reversed: `c51c5d8d` carries the controls but, unlike `a9d470c3`, has no
   green receipt of its own. Its `Meridian CI` push run
   ([39630535634](https://github.com/rodoHasArrived/Meridian-main/actions/runs/39630535634)) is
   **red**: `verify-docs` fails on the tracked `src/Meridian.Application` source-hash entry, which
   the merge left behind both parents (#3239 and #3243 each refreshed it), and the tag receipt below
   is failed and pending, not green. The tag fired
   [Desktop Installer Release run 39630903593](https://github.com/rodoHasArrived/Meridian-main/actions/runs/39630903593);
   its `validate-release-eligibility` outcome is recorded in the PRD-014 row above and in the
   paragraph that follows. That run cannot certify (see below); the install/launch/update/repair/
   rollback/uninstall receipts for x64 and ARM64 that are the PRD-014 evidence come from the
   `v0.1.0-rc.2` tag run.

   **Run 39630903593 outcome (2026-10-21 16:02 UTC):** `validate-release-eligibility` failed
   closed at "Validate signing prerequisites before builds" with
   `Release signing prerequisite failed (signing-secrets-unavailable); inspect the protected
   desktop-release-signing environment.` Both `MDC_SIGNING_CERT_PFX_BASE64` and
   `MDC_SIGNING_CERT_PASSWORD` were empty, so no build, certification or publish job ran; the
   non-secret readiness evidence is retained as artifact `release-signing-readiness-39630903593-1`.
   This is the documented fail-closed behaviour, not a defect.

   **Two blockers remain for this candidate, and the secrets are not the only one.**
   (a) Provision `MDC_SIGNING_CERT_PFX_BASE64` and `MDC_SIGNING_CERT_PASSWORD` in
   `desktop-release-signing`. (b) The tagged tree itself cannot certify: the tag workflow's
   packaging and publish jobs depend on the reusable `Meridian CI` job, and on `c51c5d8d` that job's
   `verify-docs` lane is red (the source-hash drift above), so re-running the immutable tag after the
   secrets exist would still stop at CI. `main` itself went green again at `6c961c09` (#3246, which
   refreshed the same source-hash entry;
   [run 39636989158](https://github.com/rodoHasArrived/Meridian-main/actions/runs/39636989158)) and
   every push since has been green (latest `52c1a6fe`,
   [run 39666795710](https://github.com/rodoHasArrived/Meridian-main/actions/runs/39666795710)).
   The corrected candidate is therefore a new tag, `v0.1.0-rc.2`, cut from the then-current `main`
   head once the secrets exist, provided that head carries a green `Meridian CI` push run; it contains
   the #3239 controls. `v0.1.0-rc.1` stays where it is as the record of this attempt; tags are not moved. When a tag run is re-run, re-run the failed
   **tag-push** run itself (the workflow's `workflow_dispatch` path is a rehearsal by design:
   `release-preflight.py` sets publication only for `push` events and the publish step is gated on
   `github.event_name == 'push'`, so a manual dispatch on the tag builds rehearsal-version packages
   and never publishes).

The consumer EXE has an additional mandatory certification gate. After human governance review
of the workflow changes, run a signed rehearsal on the reviewed commit. Retain
`consumer-setup-win-x64-lifecycle.json` from `consumer-install-certification-win-x64-<run>-<attempt>`:
it must prove installation of the exact signed `Meridian-Setup.exe`, authenticated startup,
installed bundled PostgreSQL readiness, repair, restart, uninstall and data preservation.
Published consumer predecessors require upgrade and rollback proof; the first consumer release
records explicit `not-applicable` N-1 steps backed by the successful repository lookup receipt.
Existing MSIX-only releases do not constitute a consumer predecessor. Lookup and checksum
failures cannot establish first-release mode.

Promotion verifies that the successful consumer receipt matches the EXE digest, source commit,
workflow run and attempt. Missing, failed, incomplete or mismatched consumer evidence blocks
promotion even when both MSIX lifecycles pass. The implementation and static tests establish
this gate's mechanism; PRD-014 consumer certification remains pending until a protected signed
Windows run produces that successful receipt on the frozen release commit.

#### PostgreSQL payload review and evidence

The checked-in [`postgresql-payload.json`](../../build/config/postgresql-payload.json) declares
PostgreSQL 17.11 / win-x64 from the explicit Windows 2025 hosted-runner installation. Human
governance review of the pull request accepts that version/source declaration; no prior approval
or successful certification of this declaration is asserted here. Packaging and installed-startup
smoke share one resolver, with missing or mismatched inputs rejected before consumer packaging.
Release evidence retains `postgresqlPayloads`, including the exact version/source, runner identity,
per-file SHA-256 hashes and canonical payload-tree hash from `win-x64-payload.json`.

For each payload change, review the source and declaration together, retain negative-resolution
test results, and rerun installed-startup plus the existing native upgrade/rollback certification
on the reviewed commit. Record their run links and receipts before claiming release evidence.
The [operator payload procedure](../operators/browser-workstation-installer.md#postgresql-payload-declaration)
describes resolution and the review steps. This entry changes no tracker row or certification result.

### PRD-015: recovery-drill operator review

**Actor:** operations owner. This review also supplies the recovery portion of open `PRD-111`.

1. After a green `Production Certification` run on the frozen release commit, download the dated
   `production-recovery-drill-<run id>-<attempt>` artifact (original receipt, backup manifest, and restored-state
   verification). Confirm `sourceCommit` and `drillSourceCommit` are that release commit,
   `manifestAuthenticated` is true, `manifestSha256` identifies the retained manifest (with its
   detached `manifest.hmac`), and `backupId` identifies the complete database/data-root unit.
   A retained backup from a different commit must not be relabeled as the release commit. Historical schema-version-1 receipts that call
   archive durations RPO/RTO prove the archive round trip only.
2. Review `lastVerifiedRecoverablePointAtUtc`, `recoverablePointVerifiedAtUtc`, and
   `recoverablePointEvidence` for the committed-work boundary recoverable before `simulatedLossAtUtc`.
   Confirm `lossDeclaredAtUtc` and the later restore milestone are present and chronologically valid.
   Do not substitute backup completion for the recoverable point or restore completion for acceptance.
3. Complete replay/reconciliation of the restored business/file state. The `recovery_probe` row and
   credential-vault probe are archive-state checks, not complete business reconciliation. Retain the
   reconciliation outcome and actual `reconciliationCompletedAtUtc`/`reconciliationEvidence`, then
   record actual `operatorAcceptedAtUtc`, named `operatorAcceptedBy`, and `operatorAcceptanceEvidence`.
4. Follow [Complete and validate the recovery evidence](../operators/failover-and-recovery.md#complete-and-validate-the-recovery-evidence)
   to supply completion-evidence JSON bound to the same `backupId`, `sourceCommit`, `simulatedLossAtUtc`,
   `drillSourceCommit`, `manifestSha256`, and `lossDeclaredAtUtc`, and run `validate-recovery-receipt.ps1` to write a separate evaluated
   receipt. The validator independently recomputes `measuredRpoSeconds` as simulated loss minus the
   verified point and `measuredRtoSeconds` as acceptance minus declared loss, with policy defaults
   RPO 3600s/RTO 7200s; explicit overrides can tighten those budgets. Missing/invalid/inconsistent
   timestamps or missing references/acceptor leave the objective `unproven`; complete valid evidence
   over a budget is `breached`. Both exit nonzero. Archive durations remain separately named.
5. Only a complete valid evaluated receipt with `objectiveStatus: proven`, backed by the retained
   verification, reconciliation, and acceptance records, meets the objective gate. Preserve the run
   URL, release commit, original artifact/receipt, completion evidence, and evaluated receipt in the
   release packet. Record a dated review in this ledger's [evidence log](#evidence-log), naming the
   run id, commit, reviewer, measured point age/loss-to-acceptance time, budgets, evidence references,
   and verdict. An incomplete or breached result keeps `PRD-015` evidence-gated and `PRD-111` open;
   repeat on the frozen candidate rather than inheriting an older candidate's green job.

### PRD-016: required-check activation

**Actor:** repository administrator.

1. A green `Production Certification` run on the release commit remains the precondition.
   Candidate `b3bd557876523b81a2791f4bfd814647035f389a` completed the
   [PostgreSQL harness-debt lanes](production-readiness-audit-2026-07-27.md) in the documented
   order, and run 30967937407 first proved all four jobs green without narrowing either integration
   filter. Re-dispatch on the frozen release commit before activation.
2. Then: repository **Settings → Rules → Rulesets** (or classic branch protection on `main`),
   add the workflow's job check runs as required status checks — `deterministic PostgreSQL
   integration and coverage evidence`, `NuGet and npm dependency evidence`, `encrypted backup
   and clean restore drill`, and `same-commit documentation evidence` — for the release
   branch/tag rules.
3. Record the activation (date, ruleset name) in the [evidence log](#evidence-log).

### PRD-013 / PRD-017: agent-runnable, human-verifiable

`Publish Smoke` (`project=web-workstation`, `runtime=win-x64`) and the documentation evidence
lane can be dispatched and kept green by an agent; they appear here because their **final**
evidence must be attached to the frozen release commit. Local pre-flight for PRD-017:

```bash
python3 build/scripts/docs/run-docs-automation.py --profile core
git diff --exit-code
bash scripts/ci.sh --lane verify-docs
```

## Evidence Log

Append-only; newest first. Every entry names the commit, the run or decision, and the outcome.

- **2026-10-05 — GitHub reconnection recheck and main refresh.** Integrated current main
  `433ff014b51244daeab8deca5fba812f9bb5fe6a` and regenerated the conflicting documentation
  health reports. [Certification #151](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37360660094)
  is now terminal: dependency evidence failed on the same unaccepted braces advisory; NuGet,
  integrations, recovery, and documentation passed. The
  [main receipt](../security/evidence/2026-10-05-braces/main-recheck-433ff.json) and
  [retained gate report](../security/evidence/2026-10-05-braces/hosted-151/npm-audit-gate.json)
  preserve the result and unchanged dependency/gate hashes. Dependency artifact
  `production-dependency-evidence-151-1` (ID `11367836066`) has verified ZIP SHA-256
  `80d7d434e508dbf5d4df3edfa5dfc6c354ed7706a9c343072fd742f4cd3ce4d1`.
  No exception or human approval
  is activated. These are main results; the refreshed proposal commit needs its own evidence.
- **2026-10-05 — concurrent main refresh.** Main advanced to
  `600cde87be9de99c615594cb1a2b09f507cd2b2f`; [certification #150](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37357037036)
  was pending with no jobs/artifacts at the refresh observation. The
  [recorded byte comparison](../security/evidence/2026-10-05-braces/main-recheck.json) confirms the
  npm graph, acceptance register, validator and certification workflow match the #147 baseline.
  The bounded proposal remains pending and the earlier evidence retains its original commit
  binding. NuGet updates do not establish a new dependency-certification result.

- **2026-10-05 — dependency failure rechecked; human decision pending.** Main
  `e3bf60bae577c132d8444a827ca4dc3181cc48a1` / [Production Certification #147, attempt 1](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37351972283)
  failed its dependency job on unaccepted `braces` advisory `GHSA-vfj7-8cjw-p6xm`; NuGet passed.
  The [security registry investigation and bounded proposal](../security/known-vulnerabilities.md#historical-october-5-investigation-and-unaccepted-proposal)
  (KV-2026-003) retains the raw audits, graph, registry recheck, artifact digest and expiry.
  The [parallel retained manifest](../security/evidence/2026-10-05-dependency-certification/manifest.json)
  also preserves source and bounded reachability evidence from this baseline. Hosted artifact
  [production-dependency-evidence-147-1](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37351972283/artifacts/11362468562)
  has verified ZIP SHA-256 `478075a50b84e225b37581089a9e2f28aad6d9ad95b29b811b3297e179a02d11`
  and hosted expiry `2027-01-03T17:54:46Z`. No compatible
  published patch was found; Tailwind 4 is a supported migration candidate requiring validation.
  **@rodoHasArrived** is the named human decision point; no risk was accepted and no gate changed.
  Any approved exception has a proposed hard expiry of 2026-10-19 00:00 UTC and requires fresh
  certification evidence for its own commit. This failed main run cannot certify a proposal or
  later implementation commit. Last verified green remains [#130 / 37073985831](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37073985831)
  on `2dbd8723acdb209b250a4416a87f64ae0271d611` (2026-10-02).

- **2026-10-02 — recovery-evidence correction** (source reviewed at `0feac3d50`; no new hosted run or
  operator acceptance): `PRD-015` and the recovery portion of `PRD-111` previously treated archive
  timers as objective measurements. Schema-version-1 `measuredRpoSeconds` was backup duration and
  `measuredRtoSeconds` was restore duration; every historical green recovery entry below is retained
  as archive round-trip/state-probe evidence only. Schema-version-2 now preserves those durations as
  `backupDurationSeconds`/`restoreDurationSeconds`, records the verified recoverable point and loss
  milestones, and requires actual reconciliation and attributed operator acceptance evidence before
  independent receipt validation can prove RPO/RTO. Retained-backup age and reconciliation/acceptance
  time count even when archive operations are fast. Missing/invalid evidence stays `unproven`;
  complete valid evidence that exceeds RPO 3600s or RTO 7200s is `breached`. **No accepted release-commit
  objective evidence is recorded by this correction:** `PRD-015` stays evidence-gated and `PRD-111`
  stays open. Commands and the required receipt/evidence packet are in
  [Failover and Recovery](../operators/failover-and-recovery.md#complete-and-validate-the-recovery-evidence).

- **2026-09-11** — **`Production Certification` wall-clock work, measured against run #61**
  ([34057693252](https://github.com/rodoHasArrived/Meridian-main/actions/runs/34057693252), the
  last green run on `main`). The run took 9m44s and `deterministic PostgreSQL integration and
  coverage evidence` took 9m39s of it, so that job alone *is* the workflow's duration — the other
  three finish in 41s–1m29s and none of their cost is on the critical path. Inside that job the
  step timings were: container init 24s, checkout 16s, `Install PostgreSQL 17 client tools` 17s,
  restore 21s, **build 3m05s**, **`Meridian.Tests` execution 4m49s** (932 tests), DirectLending
  build+test 17s, evidence capture and upload 6s. Three costs outside build and test were removed
  or cut: the client-tool install is gone from this job (the `postgres:17` service container
  already carries `pg_dump`/`psql` at exactly the server's major, so evidence capture now runs
  them in-container via `docker exec`, which also takes `apt.postgresql.org` — the host that
  stalled run #28 — off the critical path entirely); the service health probe now polls every 2s
  instead of every 10s, keeping its 100s tolerance window but no longer idling the runner ~8–12s
  after Postgres is already accepting connections; and `~/.nuget/packages` is cached in both .NET
  jobs on the pattern the other CI workflows already use. The recovery drill still installs
  `postgresql-client-17`, because `invoke-production-recovery.ps1` needs the binaries on the
  runner itself; that job is not on the critical path, so it was left alone rather than churned.
  Expect roughly 40s off a 9m39s critical path (~7%) once the package cache is warm — the first
  run after this change is a cache miss. **No hosted run has validated this yet**; the next
  certification run is the evidence. The remaining 82% is build (3m05s) and test execution
  (4m49s): `tests/xunit.runner.json` pins `maxParallelThreads: 2` on a 4-vCPU runner, which is
  the largest untaken lever and is deliberately left for a deliberate trial, since raising
  concurrency against the shared `meridian` database risks flakes on a fail-closed gate.

- **2026-08-19** — **FROZEN COMMIT `65dc0107`: all three evidence lanes green together with the
  authoritative merge gate**, which no commit in this repository had achieved before.
  - `Production Certification` [#31 / 32290441637](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32290441637) — all four jobs.
  - `Publish Smoke` `web-workstation`/`win-x64` [#21 / 32290444712](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32290444712).
  - `Desktop Installer Release` [#17 / 32287384452](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32287384452) — all seven jobs, now including `Meridian.Setup.Tests`.
  - `Meridian CI` / `quality-gate` [#2872 / 32287375296](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32287375296).

  This supersedes the `9ae0a3a3` set recorded below, which had the three lanes but no
  `quality-gate` run: a merge conflict with `main` was suppressing `pull_request` events, so three
  consecutive pushes were never checked at all. `65dc0107` contains `main` at `7785c566` and is
  mergeable.

  `verify-dotnet` failed once on this commit on
  `DedupWalOrderingTests.Consumer_RejectedEvent_DoesNotClaimTheIdentityOfALaterValidEvent`, one of
  1591 tests, in a file this branch does not touch. It was green on `main` at `7785c566` and on
  this branch before the merge, and it passed on a single re-run, so it was not treated as a
  regression and nothing was changed for it. If it recurs it needs a root cause rather than another
  re-run.

  The limit that still stands: every installed lifecycle receipt so far was anchored by a throwaway
  self-signed certificate, so they prove the mechanism and not `PRD-014`. A commit also cannot
  contain the evidence of its own runs, so this entry sits on a descendant of the commit it
  certifies, and any further branch change requires re-running the three lanes.

- **2026-08-19** — **`Meridian.Setup.Tests` had never executed in CI**, so the installer's
  transaction and payload tests were assurance on paper only. `run-dotnet-ci-tests.py` lists the
  project under `WINDOWS_ONLY_TEST_PROJECTS`, which the ubuntu lane skips and
  `verify_test_project_coverage()` accepts as "wired" without checking that any Windows lane runs
  it — and none did: the project was referenced by no workflow and no script. Its own source
  comment recorded the cause ("Added with the installer work but never wired to a lane"). It is now
  run by `verify-desktop-release-preflight`, the Windows job that already gates this lane.
  `Meridian.Setup` also had `SelfContained` set unconditionally while only ever being built with an
  explicit runtime identifier by the release script; it is now conditional on one, so the RID-less
  build a `ProjectReference` performs cannot ask for a self-contained application without a
  runtime identifier. The same "listed as windows-only, therefore assumed covered" reasoning still
  applies to `Meridian.LifecycleSupervisor.Tests`, which is at least referenced by
  `windows-desktop-build.yml` path triggers and `scripts/dev/validate-wpf-dev.ps1`; whether it is
  genuinely executed was not established here.

- **2026-08-19** — **ALL THREE EVIDENCE LANES GREEN ON ONE FROZEN COMMIT (`9ae0a3a3`)**, which is
  the first time that has been true in this repository. This was the real sequencing blocker behind
  every evidence-gated `P0` row: each lane's evidence had always sat on a different commit, and the
  release gate requires one.
  - `Production Certification` [#30 / 32283733150](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32283733150) — all four jobs.
  - `Publish Smoke` `web-workstation`/`win-x64` [#20 / 32283735422](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32283735422).
  - `Desktop Installer Release` [#15 / 32283738541](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32283738541) — **all seven jobs**: preflight, MSIX for `win-x64` and `win-arm64`, `package-consumer-setup`, and installed lifecycle certification for both architectures, the ARM64 leg on the hosted `windows-11-arm` runner (job 96173225616). `publish-desktop-installer-release` skipped, correctly: this was not a tag run.

  Two limits this set does **not** clear, stated so no later reader mistakes it for release
  evidence. Both lifecycle legs were anchored by a throwaway self-signed certificate, so they prove
  the mechanism and not `PRD-014`; that row still needs a tag run with the protected signing
  secret. And `main` advanced after the freeze and was merged into the branch, so the branch head
  is no longer `9ae0a3a3` — the evidence is pinned to the tree that produced it, and a real release
  tag needs these three lanes re-run on whatever commit is finally frozen for it.

- **2026-08-19** — `Desktop Installer Release` **produced `Meridian-Setup.exe` for the first time in
  the repository's history**
  ([run #13 / 32281331953](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32281331953),
  `a6703cdb`): `package-consumer-setup` completed its whole chain — build, release evidence, SPDX
  SBOM, checksums, and a 1,043,350,783-byte artifact upload. Every prior run had failed in the
  compile. The payload was a set of `EmbeddedResource` items, and Roslyn serialises resources into
  the PE image's mapped field data, so `csc` aborted with
  `ArgumentOutOfRangeException (Parameter 'mappedFieldDataStreamRva')` before emit; two
  self-contained .NET publishes plus a PostgreSQL server distribution per runtime are far past that
  ceiling, so this was never a size to trim but a delivery mechanism to replace. The payload is now
  a ZIP appended to the published executable behind a fixed 138-byte ASCII trailer carrying its
  offset, length, and SHA-256, appended **before** signing so it falls inside the Authenticode
  hash, and located by scanning backwards for a magic that is only accepted when its own position
  equals `offset + length` — the certificate table sits after it, so reading from EOF would not
  work, and single-file publishing rules out deriving the offset from the PE headers.
  `InstallationTransaction` is untouched. The build now runs the packaged executable with
  `--verify-payload`, so the writer and the reader cannot drift apart without this lane going red.
  The ~1 GB download was accepted for the `v0.1.0-rc` line on 2026-10-20 (`DEC-PRD000-SUPPORT-MATRIX-001`).
- **2026-08-19** — `Production Certification` run #28 on `a73d9cb4`
  ([32278123178](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32278123178))
  **did not fail on anything in the repository** and produced no usable frozen-commit evidence.
  Documentation and dependency evidence passed; both PostgreSQL-backed jobs stalled in
  `Install PostgreSQL 17 client tools`. The recovery drill sat in that step from 16:57 to 17:32
  before the job was cancelled, and deterministic integrations were still in it 45 minutes in.
  Run #27 had passed the same step minutes earlier on near-identical content, so the cause was
  `apt.postgresql.org`, not the diff. None of the step's three network calls was bounded — no
  `curl --max-time`, no `apt-get` timeout or retry — so an upstream stall consumed the job budget
  and then reported a cancellation naming no cause. Every call is now bounded, the whole install
  retries three times, and the step carries its own timeout. The run was cancelled and the frozen
  commit moved forward to `ab80e297`, which also carries the consumer-setup fix, so the re-freeze
  gains a fully green installer lane rather than six of seven.

- **2026-08-19** — `Production Certification` **GREEN again after a three-run regression on `main`**
  ([run #27 / 32266755834](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32266755834),
  candidate `25f73ed4`): all four jobs passed. This closes the regression that had failed
  [#23 / 31293316917](https://github.com/rodoHasArrived/Meridian-main/actions/runs/31293316917) (2026-08-09),
  [#24 / 31482487822](https://github.com/rodoHasArrived/Meridian-main/actions/runs/31482487822) (2026-08-11) and
  [#25 / 31924550471](https://github.com/rodoHasArrived/Meridian-main/actions/runs/31924550471) (2026-08-16) —
  none of which this ledger had recorded, in violation of its own Update Discipline.
  Baseline [#26 / 32264288888](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32264288888)
  on `e18c7fb2` isolated it: integrations, the recovery drill and documentation were already green;
  only `dependency-evidence` was red. Cause was entirely upstream — two advisories published after
  the 2026-08-05 green run, against an unchanged dependency graph: SSH.NET 2025.1.0 via
  Testcontainers (GHSA-q939-rpr3-3284, fixed in 2026.0.0 per OSV) and nanoid 3.3.16 via postcss
  (GHSA-2v37-7h3g-55p8, fixed in 3.3.18). The KV-2026-002 react-router acceptance was retired
  rather than renewed, because 7.18.2 now exists and `validate-npm-audit.py` fails closed on an
  acceptance that no longer matches a reported advisory. The two dependency gates also ran
  fail-fast in sequence, so one ecosystem's advisories masked the other's and the evidence artifact
  was uploaded incomplete; both are now scored and asserted together.
- **2026-08-19** — `Publish Smoke` `web-workstation`/`win-x64` green on current `main` content
  ([run #17 / 32264273659](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32264273659),
  `e18c7fb2`): publish, installed-startup preparation, and start-with-required-authentication all
  passed. The earlier green (#15, `d64506650`) sat on an abandoned branch commit that is not an
  ancestor of `main`, and #16 — the only green ever dispatched on the `main` ref — was `collector`,
  with both installed-startup steps skipped. The lane now names
  `web-workstation-installed-startup` in its evidence manifest only when those steps actually ran,
  so a `collector` or `win-arm64` dispatch can no longer be mistaken for `PRD-013` evidence, and
  release evidence is retained 90 days instead of 14.
- **2026-08-19** — `Desktop Installer Release` **first green packaging and first installed
  lifecycle certification in the repository's history**
  ([run #11 / 32272257476](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32272257476),
  `963c0288`). Six of seven jobs passed: preflight, `package-desktop-msix` for both `win-x64` and
  `win-arm64` (MSIX, SPDX SBOM, evidence manifest and SHA-256 checksums produced for the first
  time), and `clean install lifecycle` for both architectures. The ARM64 leg ran on the
  GitHub-hosted `windows-11-arm` runner (job 96136145806, `labels: ["windows-11-arm"]`), which is
  the direct evidence that the self-hosted-runner action in this ledger is obsolete. Both
  lifecycle legs ran in first-release mode against a throwaway self-signed certificate, so they
  prove the mechanism, **not** release evidence — `PRD-014` still needs a tag run with the
  protected secret.
  The one remaining failure is `package-consumer-setup`: `Meridian.Setup` embeds the whole runtime
  and PostgreSQL payload as a single assembly resource, and Roslyn's PE writer throws
  `ArgumentOutOfRangeException (Parameter 'mappedFieldDataStreamRva')` emitting it. That is a
  payload-delivery design defect rather than a packaging-script bug, and it blocks only the
  one-click `Meridian-Setup.exe`, not the desktop MSIX.
- **2026-08-19** — `Desktop Installer Release` diagnosed end to end; **still not green**. The
  preflight gate that had blocked every earlier run is green on `e18c7fb2`
  ([32263751166](https://github.com/rodoHasArrived/Meridian-main/actions/runs/32263751166)) — the two
  WPF tests were fixed on `main` by `b3d51086`. That exposed the defects behind it, none of which
  had ever executed: `dotnet publish` failed with its error written to a diagnostic log no job
  uploaded (now printed and uploaded); crossgen2 aborts ReadyToRun with NETSDK1096 on Sharpino.Lib
  (ReadyToRun disabled for the package); `package-consumer-setup` was never given the PostgreSQL
  payload it requires and checked no `dotnet publish` exit codes; the artifact-collection step
  could not parse; the lifecycle gate launched a non-existent executable name; the ARM64 leg
  targeted a runner that does not exist; and the N-1 lookup made the first release impossible.
  See the tracker's `PRD-014` row for what remains.

- **2026-08-05** — `Production Certification` **FIRST ALL-GREEN RUN**
  ([run #19 / 30967937407](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30967937407),
  candidate `b3bd557876523b81a2791f4bfd814647035f389a`): all four jobs passed.
  The unchanged filters produced `Meridian.Tests` **781 passed / 0 failed / 0 skipped** and
  `Meridian.DirectLending.Tests` **7 passed / 0 failed / 0 skipped**; the zero-skip validator
  reported **788 passed / 0 failed / 0 skipped** with `certifiable: true`. Dependency evidence,
  the encrypted recovery drill, and same-commit documentation were also green. Post-test schema
  capture completed successfully, but deterministic teardown left the table and migration-ledger
  inventories header-only; this is cleanup evidence, not substantive migrated-schema coverage.
  The frozen-release rerun, operator review, and repository-administrator activation remain open.
- **2026-07-28** — `Publish Smoke` `web-workstation`/`win-x64` **FIRST GREEN RUN**
  ([run #15 / 30347353295](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30347353295),
  follow-up candidate `d64506650`): the all-fixes head passed end to end — dashboard built
  and verified inside the publish, artifact installed from its own bundle, lifecycle
  supervisor started, dedicated PostgreSQL initialized and served, the Meridian host
  reached exact Ready, and the smoke fetched `startupz`, `healthz`, `/workstation/`, and a
  referenced asset with required authentication before a clean shutdown. This is the first
  successful `web-workstation` publish-smoke evidence in the repository's history; the
  `PRD-013` gate now needs only the same run repeated on the frozen release commit.
  Supporting proof: Targeted Test runs 86–88 (windows-latest) green across the supervisor
  ACL, runtime, and pipe-drain regression suites.
- **2026-07-28** — `Publish Smoke` `web-workstation`/`win-x64` sixth attempt
  ([30346070925](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30346070925),
  follow-up candidate `33f08690e`): **the pipe-drain fix is proven — the Meridian host was
  spawned for the first time in any hosted run**, and the supervisor fail-fasted in 16s
  with a receipt naming the real defect: the host exited with code 1, and the host's own
  log (also a first — `_logs/meridian-*.log` now exists in the artifact) shows
  `LifecycleSupervisorBridgeHostedService` failing DI activation because it demanded
  `Serilog.ILogger`, which the workstation graph does not register. The bridge only
  registers when the supervisor pipe is present, which is why no dev run ever constructed
  it. Fixed on the candidate by moving the bridge to the composition's
  `ILogger<T>`/`LogWarning` idiom; a sweep confirmed it was the only DI-activated hosted
  service with a bare Serilog dependency. Automated review also drove two budget-contract
  fixes: the installed readiness ceiling now covers first boot (300s), and the smoke's
  outer budget is derived from every configured deadline on the valid cold-start path
  (initdb 60 + pg_ctl 65 + drain grace 5 + readiness 300 + launcher overhead 30 = 460).
- **2026-07-28** — review follow-up on the follow-up candidate: with the pipe-drain fix in
  place, startup can now actually reach `WaitForReadinessAsync`, whose deadline comes from
  the installed manifest's `startupTimeoutSeconds = 60` — too tight for a first boot that
  self-extracts the compressed single-file host and runs first migrations, and the exact
  wall a 300s outer probe cannot help with (flagged by automated review on PR #2540). The
  installer-written lifecycle manifest now sets a 300s first-boot readiness ceiling; the
  deadline remains hard and fail-closed.
- **2026-07-28** — `Publish Smoke` `web-workstation`/`win-x64` fifth attempt
  ([30344404735](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30344404735),
  follow-up candidate `b6ff1da2b`): the supervisor exit crash is gone (empty stderr — the
  mutex guard held) and the database again ran perfectly for the whole session, but the
  host never bound in 300s. Cross-referencing the receipt timing (blocked-at-stop at
  probe-budget+3s in both run 11 and run 12) against the supervisor source pinned the real
  defect: `RunToolAsync` bounds the tool's exit wait but then awaits a full stdout/stderr
  drain — and `pg_ctl start` hands its redirected pipe write-handles to the `postgres.exe`
  daemon it spawns, so the drain blocks for the database's entire lifetime. Startup froze
  before the host was ever spawned, no deadline could fire, and only the stop request's
  cancellation released the await. Fixed on the candidate with a grace-bounded drain
  (failing tools have no surviving child, so their pipes close and full diagnostics still
  arrive), plus a grandchild-holds-pipe regression test.
- **2026-07-28** — `Publish Smoke` `web-workstation`/`win-x64` fourth attempt
  ([30343467051](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30343467051),
  follow-up candidate `fdebfe711`): **the elevated-initdb ACE fix is proven** — the
  dedicated PostgreSQL initialized, started on its manifest port in ~2s, served for the
  whole session, and shut down cleanly (`postgresql.log` retained; receipt
  `databaseOutcome: Succeeded`). The 90s `startupz` budget then expired while host startup
  was legitimately still in progress (no host logs yet — the compressed single-file host
  self-extracts and runs first migrations before Kestrel binds), and the receipt recorded
  `SucceededWithWarnings: startup blocked by a requested stop`. The stop also exposed a
  real supervisor exit defect: `Mutex.ReleaseMutex` throws `ApplicationException` from the
  post-await finally (thread affinity), turning clean shutdown into an unhandled exception.
  Fixed on the candidate: guarded release (process exit plus the existing
  `AbandonedMutexException` ownership path make release semantically safe) and a 300s
  first-boot probe budget (probes still exit early on success).
- **2026-07-28** — `Publish Smoke` `web-workstation`/`win-x64` third attempt
  ([30339833870](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30339833870),
  merged content `7d6ccd1ff`): the bundle-carrying publish, the artifact-bundle install, and
  the supervisor launch all succeeded; the run reached the final `startupz` probe, which
  refused for 90s. The preserved diagnostics (first run with failure-time artifact upload)
  contain the lifecycle receipt that pins the cause: the supervisor session failed in 0.4s
  because `initdb.exe` exited 1 — "could not change permissions of directory
  `.../data.initializing-*`: Permission denied". On an elevated context (CI runner,
  admin-run installer) initdb re-executes with a restricted token that drops the
  Administrators group, so a directory reachable only through group ACEs fails its
  permission fixup. Fixed in the post-merge follow-up candidate:
  `LifecycleSupervisorDatabase` now grants an explicit inheritable current-user ACE on the
  `postgresql` root before initdb (explicit user ACEs survive token restriction), with
  focused ACL tests. Also the installed-startup defect class `PRD-000`'s clean
  publish/start receipts exist to catch — the fix equally covers real elevated installs.
- **2026-07-28** — `Production Certification` run #8
  ([30339835410](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30339835410),
  merged content `7d6ccd1ff`): recovery drill green for the second consecutive run;
  dependency evidence and documentation evidence green for the third consecutive run;
  deterministic-integrations red only at the harness-debt test step with schema evidence
  captured. The 3-of-4-green pattern is stable on the merged content.
- **2026-07-28** — `Production Certification` run #7
  ([30339057032](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30339057032),
  candidate `d10d5c003`): **first-ever green recovery drill** — encrypted backup, hash
  verification, clean restore, restored business/file-state verification, and the dated
  `production-recovery-drill-30339057032` receipt all completed. Dependency evidence and
  documentation evidence green again; only deterministic-integrations remains red on the
  known harness debt, and its schema-evidence capture now succeeds. 3 of 4 certification
  jobs green on the candidate.
- **2026-07-28** — `Publish Smoke` `web-workstation`/`win-x64` second attempt
  ([30339059109](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30339059109),
  candidate `d10d5c003`): the PostgreSQL-discovery fix held and the run advanced to
  installed startup, which exposed the core `PRD-013` gap — the workstation bundle is
  gitignored vite output that neither MSBuild nor `publish.ps1` carried into the published
  artifact, so a clean-checkout artifact cannot serve `/workstation/` and the installer's
  repo-bundle assert fails. Fixed on the candidate: `publish.ps1` now builds the dashboard
  when the bundle is absent and always includes and verifies `wwwroot/workstation` in the
  web-workstation output; the installer prefers the published artifact's own bundle when
  the repo tree is absent; the smoke workflow ships its `install.log`/receipts on failure.
- **2026-07-28** — `Production Certification` run #6
  ([30338821749](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30338821749),
  candidate `ab2a2e936`): with matching client tools the drill's encrypted backup, hash
  verification, and staging all succeeded for the first time; the restore then hit a
  `Set-StrictMode` defect in `invoke-production-recovery.ps1` (`.Count` on the `$null` an
  empty restore root yields). Fixed on the candidate with an array subexpression. The
  first-ever `Publish Smoke` `web-workstation`/`win-x64` run
  ([30338532774](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30338532774))
  published and packaged the workstation host successfully, then failed preparing installed
  startup: the runner's PostgreSQL directory is the major-only name `17`, which the
  workflow's `[version]` sort refuses to parse. Fixed on the candidate with a
  leading-integer sort. Both workflows re-dispatched.
- **2026-07-28** — `Production Certification` run #5
  ([30338531236](https://github.com/rodoHasArrived/Meridian-main/actions/runs/30338531236),
  candidate `be0b5e247`): first run with the acceptance-gated npm audit. The recovery drill
  failed one layer deeper than run #4 — the connection-string parse now succeeds and the
  drill reaches `pg_dump`, which refuses the version skew (client 16 vs `postgres:17`
  service). Fixed on the candidate by installing matching `postgresql-client-17` in both
  PostgreSQL-service jobs; re-dispatched. A first-ever `Publish Smoke`
  `web-workstation`/`win-x64` run was also dispatched on the candidate.
- **2026-07-28** — candidate `claude/production-certification-evidence-aoyrom`: diagnosed all
  four failing `Production Certification` jobs from run #4 (table above); replaced the
  permanently-red raw `npm audit --audit-level=high` gate with the fail-closed accepted-advisory gate
  (`validate-npm-audit.py`, register `KV-2026-002`); verified the recovery-script fix
  `ff620a73e` and the regenerated documentation baseline are on `main`; confirmed no green
  `web-workstation`/`win-x64` publish-smoke evidence exists. Dispatched fresh
  `Production Certification` and `Publish Smoke (web-workstation/win-x64)` runs on the
  candidate; run links and outcomes to be appended when they complete.

## Update Discipline

- Refresh this ledger in the same change whenever a hosted run mints or invalidates evidence,
  an ADR status changes, a secret/runner/ruleset is activated, or a tracker row's evidence
  state moves.
- The tracker's release-gate snapshot remains the authoritative row state; this ledger carries
  the working detail (run ids, artifacts, reviewer names, dates) that the tracker links to.
