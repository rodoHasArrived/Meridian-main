# Pilot Readiness Dashboard

_Auto-generated from canonical JSON payload._
_Generated: 1970-01-01T00:00:00+00:00_
Data sources: `docs/reference/provider-validation-matrix.md`, `docs/status/evidence/dk1-pilot-parity-runbook.md`, `artifacts/provider-validation/_automation`, `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs`, `src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs`, `src/Meridian.Ui.Shared/Services/Dk1TrustGateReadinessService.cs`, `artifacts/pilot-acceptance/latest/pilot-readiness.json`, `scripts/dev/*dk1*`, `tests/scripts/test_*dk1*`, `src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs`


Tracks whether DK1 pilot evidence, packet-bound operator sign-off, the trading readiness handoff, and local golden-path acceptance artifact remain present and synchronized.

## Summary

| Metric | Value |
| --- | ---: |
| Score | 61.1% |
| Passed checks | 6 |
| Gap checks | 2 |
| Missing evidence sources | 2 |
| Missing expected terms | 5 |

## Evidence Checks

| Category | Check | Status | Score | Evidence | Missing |
| --- | --- | --- | ---: | --- | --- |
| Golden Path Evidence | Pilot acceptance artifact proves all eight golden-path stage gates | Gap | 0/4 | - | sources: `artifacts/pilot-acceptance/latest/pilot-readiness.json`; terms: `"allStagesReady": true`, `"readyStageCount": 8`, `"stageGates"`, `"evidenceGraph"`, `"GovernedReportPack"` |
| Provider Evidence | Pilot provider matrix covers Alpaca, Robinhood, Yahoo, and Wave 1 status | Pass | 2/2 | `docs/reference/provider-validation-matrix.md` | - |
| Provider Evidence | DK1 parity runbook names generated packet and run-date artifact requirements | Pass | 2/2 | `docs/status/evidence/dk1-pilot-parity-runbook.md` | - |
| Operator Sign-off | Latest DK1 run has verified packet-bound operator sign-off | Gap | 0/3 | - | sources: `artifacts/provider-validation/_automation`; No dated DK1 validation run was found. |
| Automation | Provider validation, packet generation, and sign-off scripts are present | Pass | 2/2 | `scripts/dev/run-wave1-provider-validation.ps1`, `scripts/dev/generate-dk1-pilot-parity-packet.ps1`, `scripts/dev/prepare-dk1-operator-signoff.ps1` | - |
| Automation | DK1 packet and sign-off scripts have focused regression tests | Pass | 2/2 | `tests/scripts/test_generate_dk1_pilot_parity_packet.py`, `tests/scripts/test_prepare_dk1_operator_signoff.py` | - |
| Trading Readiness | Pilot posture is consumed by the shared trading readiness lane | Pass | 2/2 | `docs/status/evidence/dk1-pilot-parity-runbook.md`, `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs`, `src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs`, +1 more | - |
| Trading Readiness | DK1 runbook documents where operators inspect the trust gate | Pass | 1/1 | `docs/status/evidence/dk1-pilot-parity-runbook.md` | - |

## Follow-up Queue

- **Pilot acceptance artifact proves all eight golden-path stage gates**: Run PilotAcceptanceHarnessTests to regenerate the pilot readiness artifact before claiming golden-path readiness.
- **Latest DK1 run has verified packet-bound operator sign-off**: Retain the latest run's Wave 1 summary, reviewed packet, and bound sign-off file.

## Pilot Acceptance Artifact

| Field | Value |
| --- | --- |
| Status | not_generated |
| Path | `artifacts/pilot-acceptance/latest/pilot-readiness.json` |
| Detail | Run PilotAcceptanceHarnessTests to generate the golden-path pilot readiness artifact. |

---

_This dashboard is auto-generated. Do not edit manually._
