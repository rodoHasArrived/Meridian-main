# Pilot Readiness Dashboard

_Auto-generated from canonical JSON payload._
_Generated: 1970-01-01T00:00:00+00:00_
Data sources: `docs/status/provider-validation-matrix.md`, `docs/status/evidence/dk1-pilot-parity-runbook.md`, `docs/status/kernel-readiness-dashboard.md`, `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs`, `src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs`, `src/Meridian.Ui.Shared/Services/Dk1TrustGateReadinessService.cs`, `artifacts/pilot-acceptance/latest/pilot-readiness.json`, `scripts/dev/*dk1*`, `tests/scripts/test_*dk1*`


Tracks whether DK1 pilot evidence, packet-bound operator sign-off, the trading readiness handoff, and local golden-path acceptance artifact remain present and synchronized.

## Summary

| Metric | Value |
| --- | ---: |
| Score | 47.1% |
| Passed checks | 4 |
| Gap checks | 3 |
| Missing evidence sources | 1 |
| Missing expected terms | 12 |

## Evidence Checks

| Category | Check | Status | Score | Evidence | Missing |
| --- | --- | --- | ---: | --- | --- |
| Golden Path Evidence | Pilot acceptance artifact proves all eight golden-path stage gates | Gap | 0/4 | - | sources: `artifacts/pilot-acceptance/latest/pilot-readiness.json`; terms: `"allStagesReady": true`, `"readyStageCount": 8`, `"stageGates"`, `"evidenceGraph"`, `"GovernedReportPack"` |
| Provider Evidence | Pilot provider matrix covers Alpaca, Robinhood, Yahoo, and Wave 1 status | Gap | 0/2 | `docs/status/provider-validation-matrix.md` | terms: `Alpaca`, `Robinhood`, `Yahoo`, `Wave 1` |
| Provider Evidence | DK1 parity runbook names generated packet and run-date artifact requirements | Pass | 2/2 | `docs/status/evidence/dk1-pilot-parity-runbook.md` | - |
| Operator Sign-off | Kernel dashboard records signed packet-bound DK1 operator sign-off | Gap | 0/3 | `docs/status/kernel-readiness-dashboard.md` | terms: `operatorSignoff.status=signed`, `operatorSignoff.validForDk1Exit=true`, `ready-for-operator-review` |
| Automation | Provider validation, packet generation, and sign-off scripts are present | Pass | 2/2 | `scripts/dev/run-wave1-provider-validation.ps1`, `scripts/dev/generate-dk1-pilot-parity-packet.ps1`, `scripts/dev/prepare-dk1-operator-signoff.ps1` | - |
| Automation | DK1 packet and sign-off scripts have focused regression tests | Pass | 2/2 | `tests/scripts/test_generate_dk1_pilot_parity_packet.py`, `tests/scripts/test_prepare_dk1_operator_signoff.py` | - |
| Trading Readiness | Pilot posture is consumed by the shared trading readiness lane | Pass | 2/2 | `docs/status/evidence/dk1-pilot-parity-runbook.md`, `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs`, `src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs`, +1 more | - |

## Follow-up Queue

- **Pilot acceptance artifact proves all eight golden-path stage gates**: Run PilotAcceptanceHarnessTests to regenerate the pilot readiness artifact before claiming golden-path readiness.
- **Pilot provider matrix covers Alpaca, Robinhood, Yahoo, and Wave 1 status**: Refresh the provider validation matrix before claiming DK1 pilot readiness.
- **Kernel dashboard records signed packet-bound DK1 operator sign-off**: Update the kernel dashboard with the current signed, packet-bound DK1 evidence.

## Pilot Acceptance Artifact

| Field | Value |
| --- | --- |
| Status | not_generated |
| Path | `artifacts/pilot-acceptance/latest/pilot-readiness.json` |
| Detail | Run PilotAcceptanceHarnessTests to generate the golden-path pilot readiness artifact. |

---

_This dashboard is auto-generated. Do not edit manually._
