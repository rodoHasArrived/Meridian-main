# Documentation review on 2026-12-13: recovery, validation and entry points

**Status:** archived
**Owner:** core-team
**Reviewed:** 2026-12-13

This dated review describes main at `4bbb770f` (merge of #4206). It follows the
[earlier December 13 review](documentation-review-2026-12-13.md). That review's priorities 1 to 5
(API contracts, CLI help, the W10-MARK-001 blueprint, WPF entry points and task guides) are
covered by open pull requests #4199 and #4201, so this review took the carried-over items that no
open pull request touches:

- the backup, restore and recovery guide (carried-over priority 4 of the
  [December 10 review](documentation-review-2026-12-10.md));
- the validation and evidence map;
- the root README's capability table and first-run instructions; and
- the ADR index.

Each finding below was checked against the named source. Nothing in `src/` changed.

## Findings and corrections

| Area | Finding | Correction | Source checked |
| --- | --- | --- | --- |
| Recovery: restore target | In `-Mode Restore`, an omitted `-RestoreConnectionString` falls back to the source `-ConnectionString`, and `pg_restore` runs with `--clean --if-exists`. The guide documented only the data-root fallback. | Added a warning before the Clean Restore example. | `build/scripts/recovery/invoke-production-recovery.ps1` (`Restore` branch, `Invoke-Restore`) |
| Recovery: exercised scope | The guide said Production Certification "runs the same encrypted backup and clean restore path". The workflow runs only a fresh-backup `-Mode Drill` on `ubuntu-latest`. The guide did not say that no recovery objective has been proven, or that no retained-backup, Windows, operator-run or migration-rollback drill is recorded. | Added an "exercised so far" note at the top and narrowed the drill paragraph. | `.github/workflows/production-certification.yml` (`recovery-drill` job); `docs/engineering/production-certification-evidence-chain.md` |
| Recovery: completion input | The guide said to set the "environment variable" `MDC_RECOVERY_COMPLETION_JSON`. The job reads `vars.MDC_RECOVERY_COMPLETION_JSON`, a GitHub Actions configuration variable; a secret arrives empty. | Corrected. | `production-certification.yml` (`RECOVERY_COMPLETION_JSON: ${{ vars.MDC_RECOVERY_COMPLETION_JSON }}`) |
| Recovery: refusals and receipts | Seven refusals, the default receipt location, failure receipts, retention by last-write time, the absence of quiescing, the `SELECT 1`-only database check, the lack of rollback after a partial restore, and plaintext temp decryption were undocumented. | Added a refusal table and short paragraphs. | `invoke-production-recovery.ps1` |
| Recovery: key and placeholders | `-EncryptionKeyBase64` was undocumented. `MERIDIAN_RECOVERY_CONNECTION_STRING` read like a product variable but nothing in `src/` reads it. Completion JSON timestamp format and allowed fields were not stated. | Documented each. | `invoke-production-recovery.ps1`, `recovery-evidence.ps1`, `validate-recovery-receipt.ps1` |
| Evidence ledger | The drill artifact was named `production-recovery-drill-<run id>`; the real name ends `-<run id>-<attempt>`. | Corrected. | `production-certification.yml` |
| Validation map: integration gate | Said `integration-gate` runs through `.github/workflows/service-backed-integrations.yml`. It uses the composite action `.github/actions/service-backed-integrations`; Production Certification uses the reusable workflow. | Corrected and listed the four suites. | `.github/workflows/meridian-ci.yml`, `build/scripts/ci/integration_evidence.py` |
| Validation map: WPF on Linux | Said `verify-dotnet` compiles the desktop project's non-Windows stub. It builds `Meridian.WebWorkstation.slnf` (the host only) and the test roster; only WPF service files linked into `Meridian.Tests` compile on Linux. | Corrected. | `Meridian.WebWorkstation.slnf`, `build/scripts/ci/run-dotnet-ci-tests.py`, `tests/Meridian.Tests/Meridian.Tests.csproj` |
| Validation map: script suites | Said the guide-reference suite runs in the docs lane. `run-script-tests.py` runs in `verify-workflows`; hosted CI runs both lanes in one job, but a local `--lane verify-docs` does not. | Corrected. | `scripts/ci.sh` (`verify_workflows`) |
| Validation map: production certification | Said it is "called from Meridian CI". Meridian CI never calls it; installer packaging calls both, and it also runs weekly and on dispatch. | Corrected. | `production-certification.yml`, `desktop-installer-packaging.yml` |
| Validation map: browser lane | The row omitted lint, `typecheck:strict` and the built-asset check, and did not say the dashboard's Playwright scripts are in no `scripts/ci.sh` lane. | Added. | `scripts/ci.sh` (`verify_browser`) |
| Root README: capability table | Portfolio claimed "return measurement and attribution" as implemented; `W10-PERF-001` is `in_progress`. Accounting claimed intercompany as implemented without saying elimination (`W10-CONSOL-001`) and amendments are in progress and several increments await acceptance. Governance listed `Meridian.Workflow` as implemented; the design charter rates workflow automation a supported foundation. | Reworded each row to the registry status. | `docs/roadmap/data/roadmap-items.yml`; `docs/product/meridian-design-document.md` capability table |
| Root README: first run | Said `--seed-demo` "opens the browser workstation"; the host serves it but launches no browser, and the README gave no URL. The relaxed demo posture (anonymous Admin, in-memory posted records) and the open `PRD-018` were not mentioned. WPF was described as "Windows 10/11"; the release envelope is Windows 11 x64. | Added the URL, posture and readiness note; corrected the WPF row. Added core projects to the repository map. | `src/Meridian/DemoWorkspaceCli.cs`, `src/Meridian.Wpf/Meridian.Wpf.csproj`, ADR-019 |
| ADR index | ADR-024's record says "Accepted (amendment 2026-11-13 proposed, pending human review)". The index said "Accepted" and described the amendment's steps as implemented without saying the amendment is unapproved. | Corrected the row and added `build/scripts/docs/check-adr-index-status.py` with tests, so a dropped status or qualifier fails the script test suite. | `docs/adr/024-terms-payload-format-and-version-policy.md` |

Checked and found accurate: every relative link in the root README and Start Here; the recovery
script's parameters, defaults, guards, manifest and HMAC handling; the receipt and commit rules; the
`/startupz` and other routes the recovery guide cites; and `docs/testing/README.md`.

## Priorities for subsequent reviews

| Order | Open work | Impact, scope and verification |
| --- | --- | --- |
| 1 | Run and record a retained-backup drill and a standalone Restore on a Windows host with disposable stores, then update the "exercised so far" note. | Closes the largest gap between the recovery guide and evidence. Needs a Windows host and PostgreSQL; operator-owned. Large. |
| 2 | Decide whether `-Mode Restore` should require `-RestoreConnectionString` (as Drill does) instead of falling back to the source database. | A script behavior change with tests, owned by the recovery owner. This review only documented the fallback. Level 2. |
| 3 | Add script tests for retention, `BackupRoot` inside `DataRoot`, a successful `-AllowDataOverwrite` quarantine and the restore fallback. | None were found in `tests/scripts/test_production_recovery.py`. Small to medium. |
| 4 | Carried over: browser screenshot provenance, and the accounting and storage precision reviews. | As described in the [December 10 review](documentation-review-2026-12-10.md). Accounting docs are heavily touched by open Level 2 PRs (#4203, #4204, #4214); wait for them to settle. |
| 5 | Consider a generated capability-status table for the root README from the roadmap registry, so rows like Portfolio and Accounting cannot drift ahead of `roadmap-items.yml`. | Needs a mapping from README rows to roadmap IDs. Medium. |
