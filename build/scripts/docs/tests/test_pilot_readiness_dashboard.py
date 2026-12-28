#!/usr/bin/env python3
"""Regression tests for pilot readiness dashboard artifact rendering."""

from __future__ import annotations

import contextlib
import hashlib
import importlib.util
import io
import json
import shutil
import sys
import tempfile
import unittest
from pathlib import Path


DOCS_SCRIPT_DIR = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(DOCS_SCRIPT_DIR))


def load_module(name: str, filename: str):
    spec = importlib.util.spec_from_file_location(name, DOCS_SCRIPT_DIR / filename)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Unable to load {filename}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


pilot_dashboard = load_module(
    "generate_pilot_readiness_dashboard_under_test",
    "generate-pilot-readiness-dashboard.py",
)


paper_replay_dashboard = load_module(
    "generate_paper_replay_reliability_dashboard_under_test",
    "generate-paper-replay-reliability-dashboard.py",
)

governance_dashboard = load_module(
    "generate_governance_readiness_dashboard_under_test",
    "generate-governance-readiness-dashboard.py",
)
evidence_continuity_dashboard = load_module(
    "generate_evidence_continuity_dashboard_under_test",
    "generate-evidence-continuity-dashboard.py",
)

REPO_ROOT = DOCS_SCRIPT_DIR.parents[2]
WAVE2_RUNBOOK = "docs/testing/wave2-cockpit-reliability-evidence-runbook.md"
TRADING_READINESS_SERVICE = "src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs"
WORKSTATION_ENDPOINTS = "src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs"
DK1_RUNBOOK = "docs/status/evidence/dk1-pilot-parity-runbook.md"
DK1_READINESS_SERVICE = "src/Meridian.Ui.Shared/Services/Dk1TrustGateReadinessService.cs"

PROVIDER_MATRIX = "docs/reference/provider-validation-matrix.md"
CONTRACT_MATRIX = "docs/reference/contract-compatibility-matrix.md"


class ReadinessDashboardEvidenceTests(unittest.TestCase):
    def test_paper_replay_sources(self) -> None:
        self.assert_evidence_required(paper_replay_dashboard, "replay-runbook", [WAVE2_RUNBOOK])
        self.assert_evidence_required(paper_replay_dashboard, "readiness-procedure", [WAVE2_RUNBOOK])
        self.assert_evidence_required(
            paper_replay_dashboard,
            "readiness-contract",
            [TRADING_READINESS_SERVICE],
        )

    def test_pilot_handoff_sources(self) -> None:
        self.assert_evidence_required(
            pilot_dashboard,
            "readiness-handoff",
            [DK1_RUNBOOK, TRADING_READINESS_SERVICE, WORKSTATION_ENDPOINTS, DK1_READINESS_SERVICE],
        )

    def test_reference_matrices_supply_readiness_signals(self) -> None:
        self.assert_evidence_required(pilot_dashboard, "provider-matrix", [PROVIDER_MATRIX])
        self.assert_evidence_required(governance_dashboard, "contract-governance", [CONTRACT_MATRIX])
        self.assert_evidence_required(
            governance_dashboard,
            "status-docs",
            [PROVIDER_MATRIX, CONTRACT_MATRIX],
        )
        self.assert_evidence_required(
            evidence_continuity_dashboard,
            "contract-packet",
            [CONTRACT_MATRIX, "scripts/generate_contract_review_packet.py"],
        )

    def test_handoff_wiring_does_not_supply_pilot_acceptance_evidence(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.copy_sources(
                root, [DK1_RUNBOOK, TRADING_READINESS_SERVICE, WORKSTATION_ENDPOINTS, DK1_READINESS_SERVICE]
            )

            payload = pilot_dashboard.build_dashboard(root)

            checks = {check["id"]: check for check in payload["checks"]}
            self.assertEqual("pass", checks["readiness-handoff"]["status"])
            self.assertEqual("gap", checks["pilot-acceptance-artifact"]["status"])
            self.assertEqual("not_generated", payload["pilot_acceptance_artifact"]["status"])

    def assert_evidence_required(self, dashboard, check_id: str, sources: list[str]) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.copy_sources(root, sources)
            check = next(check for check in dashboard.build_dashboard(root)["checks"] if check["id"] == check_id)
            self.assertEqual("pass", check["status"], check)
            self.assertCountEqual(sources, check["matched_paths"])

            for source in sources:
                with self.subTest(check=check_id, missing_source=source):
                    (root / source).unlink()
                    check = next(
                        check for check in dashboard.build_dashboard(root)["checks"] if check["id"] == check_id
                    )
                    self.assertEqual("gap", check["status"])
                    self.assertEqual([source], check["missing_patterns"])
                    self.copy_sources(root, [source])

    @staticmethod
    def copy_sources(root: Path, sources: list[str]) -> None:
        for source in sources:
            target = root / source
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(REPO_ROOT / source, target)


class Dk1DashboardSignoffTests(unittest.TestCase):
    def assert_signoff(self, root: Path, status: str, reason: str = "") -> None:
        for dashboard, check_id in (
            (pilot_dashboard, "kernel-signoff"),
            (evidence_continuity_dashboard, "kernel-evidence-link"),
        ):
            with self.subTest(check=check_id):
                payload = dashboard.build_dashboard(root)
                check = next(item for item in payload["checks"] if item["id"] == check_id)
                self.assertEqual(status, check["status"], check)
                self.assertEqual(check["weight"] if status == "pass" else 0, check["score"])
                self.assertEqual(payload["passed_weight"], sum(item["score"] for item in payload["checks"]))
                if reason:
                    self.assertIn(reason, check["validation_error"])

    def test_same_run_signoff_passes_on_both_dashboards(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_dk1_run(root)
            self.assert_signoff(root, "pass")
            pilot = pilot_dashboard.build_dashboard(root)
            self.assertEqual("not_generated", pilot["pilot_acceptance_artifact"]["status"])

    def test_prose_and_older_signed_packets_cannot_supply_the_latest_signoff(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            stub = root / "docs/status/kernel-readiness-dashboard.md"
            stub.parent.mkdir(parents=True)
            stub.write_text("operatorSignoff.status=signed operatorSignoff.validForDk1Exit=true "
                            "ready-for-operator-review", encoding="utf-8")
            self.assert_signoff(root, "gap", "No dated")
            write_dk1_run(root)
            incomplete = root / "artifacts/provider-validation/_automation/2026-12-10"
            incomplete.mkdir()
            self.assert_signoff(root, "gap", "wave1-validation-summary.json")
            self.assertEqual(
                "gap",
                next(c for c in governance_dashboard.build_dashboard(root)["checks"]
                     if c["id"] == "kernel-governance")["status"],
            )

    def test_invalid_same_run_evidence_stays_a_gap(self) -> None:
        cases = [
            ("packet timestamp", "signoff", ("packetReview", "generatedAtUtc"), "2026-12-09T14:00:00.1234568Z", "bind"),
            ("copied packet", "signoff", ("packetReview", "path"), "older/dk1-pilot-parity-packet.json", "bind"),
            ("changed readiness counts", "signoff", ("packetReview", "readySampleCount"), 2, "bind"),
            ("replaced sample", "packet", ("sampleReview", "samples", 0, "id"), "another-sample", "bind"),
            ("contradictory sample", "packet", ("sampleReview", "samples", 0, "missingRequirements"),
             ["sample proof"], "ready samples"),
            ("recorded decision mismatch", "packet", ("operatorSignoff", "approvals", 0, "signedBy"),
             "different-owner", "recorded owner decisions"),
            ("newer summary", "summary", ("generatedAtUtc",), "2026-12-09T14:01:00Z", "same successful run"),
            ("failed summary", "summary", ("result",), "failed", "same successful run"),
            ("partial packet", "packet", ("operatorSignoff", "status"), "partial", "complete, bound"),
            ("string flag", "packet", ("operatorSignoff", "validForDk1Exit"), "true", "complete, bound"),
            ("missing owner", "signoff", ("approvals",), [], "decisions are missing"),
            ("old decision", "signoff", ("approvals", 0, "signedAtUtc"), "2026-12-09T13:59:00Z", "valid decision"),
            ("denied decision", "signoff", ("approvals", 0, "decision"), "denied", "valid decision"),
        ]
        for name, artifact, fields, value, reason in cases:
            with self.subTest(name=name), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                paths = write_dk1_run(root)
                path = paths[artifact]
                payload = json.loads(path.read_text(encoding="utf-8"))
                field = payload
                for key in fields[:-1]:
                    field = field[key]
                field[fields[-1]] = value
                path.write_text(json.dumps(payload), encoding="utf-8")
                self.assert_signoff(root, "gap", reason)

    def test_missing_and_malformed_approval_file_stay_a_gap(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            signoff = write_dk1_run(root)["signoff"]
            payload = json.loads(signoff.read_text(encoding="utf-8"))
            payload["signoffs"] = payload.pop("approvals")
            signoff.write_text(json.dumps(payload), encoding="utf-8")
            self.assert_signoff(root, "pass")
            payload["approvals"] = []
            signoff.write_text(json.dumps(payload), encoding="utf-8")
            self.assert_signoff(root, "gap", "decisions are missing")
            signoff.unlink()
            self.assert_signoff(root, "gap", "Cannot read dk1-operator-signoff.json")
            signoff.write_text("{", encoding="utf-8")
            self.assert_signoff(root, "gap", "not valid JSON")


def write_dk1_run(root: Path) -> dict[str, Path]:
    run_date = "2026-12-09"
    directory = root / "artifacts/provider-validation/_automation" / run_date
    directory.mkdir(parents=True)
    paths = {
        "summary": directory / "wave1-validation-summary.json",
        "packet": directory / "dk1-pilot-parity-packet.json",
        "signoff": directory / "dk1-operator-signoff.json",
    }
    owners = ["Data", "Provider Reliability", "Trading"]
    packet_id = {
        "generatedAtUtc": "2026-12-09T14:00:00.1234567Z",
        "sourceSummary": paths["summary"].relative_to(root).as_posix(),
        "sourceResult": "passed",
        "status": "ready-for-operator-review",
    }
    sample = {"id": "sample", "status": "ready", "missingRequirements": []}
    document = {"name": "Evidence", "gate": "parity", "path": "docs/reference/provider-validation-matrix.md",
                "status": "validated", "missingRequirements": []}
    dependency = {"provider": "example", "status": "represented", "missingRequirements": []}
    review = {
        **packet_id,
        "generatedAtUtc": "2026-12-09T09:00:00.1234567-05:00",
        "path": paths["packet"].relative_to(root).as_posix(),
        "requiredSampleCount": 1,
        "readySampleCount": 1,
        "evidenceDocumentCount": 1,
        "validatedEvidenceDocumentCount": 1,
        "trustRationaleContractStatus": "validated",
        "baselineThresholdContractStatus": "validated",
        "requiredSearchDependencyCount": 1,
        "representedSearchDependencyCount": 1,
        "searchDependencyReviewStatus": "represented",
        "validForOperatorReview": True,
        "blockers": [],
        "samples": [sample],
        "evidenceDocuments": [document],
        "searchDependencies": [dependency],
    }
    approvals = [
        {"owner": owner, "signedBy": "synthetic-test-owner", "decision": "approved",
         "signedAtUtc": "2026-12-10T14:00:00Z", "rationale": "Reviewed the synthetic test packet."}
        for owner in owners
    ]
    payloads = {
        "summary": {"dateStamp": run_date, "generatedAtUtc": "2026-12-09T13:59:00Z", "result": "passed"},
        "packet": {
            **packet_id,
            "dateStamp": run_date,
            "blockers": [],
            "sampleReview": {"requiredCount": 1, "samples": [sample]},
            "evidenceDocuments": [document],
            "trustRationaleContract": {"status": "validated"},
            "baselineThresholdContract": {"status": "validated"},
            "searchDependencyReview": {
                "requiredCount": 1, "status": "represented", "dependencies": [dependency]
            },
            "operatorSignoff": {
                "status": "signed", "requiredBeforeDk1Exit": True, "validForDk1Exit": True,
                "packetBindingStatus": "valid", "packetBindingMissingRequirements": [],
                "missingOwners": [], "requiredOwners": owners, "signedOwners": owners,
                "packetReview": review, "sourcePath": paths["signoff"].relative_to(root).as_posix(),
                "approvals": approvals,
            },
        },
        "signoff": {"packetReview": review, "approvals": approvals},
    }
    for name, path in paths.items():
        path.write_text(json.dumps(payloads[name]), encoding="utf-8")
    return paths


class Dk2DashboardSignoffTests(unittest.TestCase):
    def check(self, root: Path, status: str, reason: str = "") -> None:
        payload = governance_dashboard.build_dashboard(root)
        check = next(item for item in payload["checks"] if item["id"] == "kernel-governance")
        self.assertEqual(status, check["status"], check)
        self.assertEqual(check["weight"] if status == "pass" else 0, check["score"])
        self.assertEqual(payload["passed_weight"], sum(item["score"] for item in payload["checks"]))
        if reason:
            self.assertIn(reason, check["validation_error"])

    def test_audit_and_both_bound_owner_decisions_pass(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.write_run(root)
            self.check(root, "pass")
            report = json.dumps(governance_dashboard.build_dashboard(root))
            self.assertNotIn("synthetic-owner", report)
            self.assertNotIn("private-review-reference", report)

    def test_dk1_prose_and_newer_incomplete_run_cannot_pass(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            write_dk1_run(root)
            redirect = root / "docs/status/kernel-readiness-dashboard.md"
            redirect.parent.mkdir(parents=True)
            redirect.write_text("Reconciliation + governance Governance/Fund Ops owner Operator Sign-off")
            self.check(root, "gap", "No dated DK2")
            self.write_run(root)
            self.check(root, "pass")
            (root / "artifacts/dk2-reconciliation/2026-12-11").mkdir()
            self.check(root, "gap", "Cannot read reconciliation-evidence.json")

    def test_changed_audit_bytes_invalidate_otherwise_matching_approval(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            audit_path, _ = self.write_run(root)
            audit_path.write_bytes(audit_path.read_bytes() + b"\n")
            self.check(root, "gap", "hash the exact same-run")

    def test_invalid_audit_and_approval_records_stay_gaps(self) -> None:
        cases = [
            ("audit", ("snapshotWasAuthoritative",), False, "must be ready"),
            ("audit", ("hasInvalidChronology",), True, "must be ready"),
            ("audit", ("status",), "Blocked", "must be ready"),
            ("audit", ("waiverRequested",), True, "must be ready"),
            ("audit", ("criticalOpenBreakCount",), 1, "open critical break"),
            ("audit", ("openBreakCount",), 1, "must be ready"),
            ("audit", ("maxObservedAbsoluteVariance",), 0.010001, "retained policy limits"),
            ("audit", ("maxObservedBreakAgeTicks",), 864_000_000_001, "retained policy limits"),
            ("audit", ("breachReasons",), ["break-age"], "must be ready"),
            ("audit", ("asOf",), "2026-12-09T19:05:00Z", "selected run"),
            ("audit", ("asOf",), "9999-12-31T23:59:59-01:00", "incomplete or unreadable"),
            ("signoff", ("strategyRunId",), "prior-strategy-run", "same-run reconciliation audit"),
            ("signoff", ("reconciliationRunId",), "prior-reconciliation-run", "same-run reconciliation audit"),
            ("signoff", ("dateStamp",), "2026-12-09", "same-run reconciliation audit"),
            ("signoff", ("approvals",), [], "Both Trading"),
            ("signoff", ("approvals", 1, "owner"), "Trading", "one affirmative decision"),
            ("signoff", ("approvals", 1, "owner"), "Provider Reliability", "one affirmative decision"),
            ("signoff", ("approvals", 1, "decision"), "denied", "one affirmative decision"),
            ("signoff", ("approvals", 1, "approvalEvidence"), "", "one affirmative decision"),
            ("signoff", ("approvals", 1, "approvedAtUtc"), "2026-12-10T14:05:00.1234566-05:00",
             "recorded after this evaluation"),
        ]
        for artifact, fields, value, reason in cases:
            with self.subTest(artifact=artifact, fields=fields, value=value), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                audit_path, signoff_path = self.write_run(root)
                target = audit_path if artifact == "audit" else signoff_path
                payload = json.loads(target.read_text(encoding="utf-8"))
                row = payload
                for key in fields[:-1]:
                    row = row[key]
                row[fields[-1]] = value
                target.write_text(json.dumps(payload), encoding="utf-8")
                if artifact == "audit":
                    signoff = json.loads(signoff_path.read_text(encoding="utf-8"))
                    signoff["evidenceSha256"] = hashlib.sha256(audit_path.read_bytes()).hexdigest()
                    signoff_path.write_text(json.dumps(signoff), encoding="utf-8")
                self.check(root, "gap", reason)

    @staticmethod
    def write_run(root: Path) -> tuple[Path, Path]:
        run = root / "artifacts/dk2-reconciliation/2026-12-10"
        run.mkdir(parents=True)
        audit_path = run / "reconciliation-evidence.json"
        signoff_path = run / "dk2-operator-signoff.json"
        scope = {
            "strategyRunId": "synthetic-strategy-run",
            "reconciliationRunId": "synthetic-reconciliation-run",
            "reconciliationSnapshotFingerprint": "sha256:" + "a" * 64,
        }
        audit_path.write_text(json.dumps({
            **scope, "evidenceVersion": 1, "status": "Ready", "snapshotWasAuthoritative": True,
            "asOf": "2026-12-10T19:05:00.1234567Z", "reconciliationRunCreatedAt": "2026-12-10T19:00:00Z",
            "openBreakCount": 0, "criticalOpenBreakCount": 0, "breachReasons": [],
            "policy": {"maxOpenBreakCount": 0, "maxCriticalOpenBreakCount": 0,
                       "maxAbsoluteVariance": 0.01, "maxBreakAgeHours": 24},
            "maxObservedAbsoluteVariance": 0.01, "maxObservedBreakAgeTicks": 864_000_000_000,
            "waiverRequested": False,
            "secondaryApprovalRequired": False, "hasInvalidChronology": False,
        }), encoding="utf-8")
        signoff_path.write_text(json.dumps({
            **scope, "contractName": "dk2-reconciliation-signoff", "schemaVersion": 1, "dateStamp": run.name,
            "evidenceSha256": hashlib.sha256(audit_path.read_bytes()).hexdigest(),
            "approvals": [
                {"owner": owner, "approvedBy": "synthetic-owner", "decision": "approved",
                 "approvalEvidence": "private-review-reference", "approvedAtUtc": "2026-12-10T14:05:00.1234567-05:00"}
                for owner in ("Trading", "Governance/Fund Ops")
            ],
        }), encoding="utf-8")
        return audit_path, signoff_path


class PilotReadinessDashboardTests(unittest.TestCase):
    def test_dashboard_loads_pilot_acceptance_stage_artifact(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            artifact_path = root / "artifacts" / "pilot-acceptance" / "latest" / "pilot-readiness.json"
            artifact_path.parent.mkdir(parents=True)
            artifact_path.write_text(json.dumps(build_artifact()), encoding="utf-8")

            payload = pilot_dashboard.build_dashboard(root)

            artifact = payload["pilot_acceptance_artifact"]
            self.assertEqual("loaded", artifact["status"])
            self.assertTrue(artifact["all_stages_ready"])
            self.assertEqual(8, artifact["ready_stage_count"])
            self.assertEqual(2, artifact["evidence_edge_count"])
            self.assertEqual(0, artifact["evidence_self_edge_count"])
            self.assertEqual("dataset/pilot/unit", artifact["key_evidence"]["dataset_evidence_id"])
            self.assertEqual("portfolio/unit", artifact["key_evidence"]["portfolio_evidence_id"])
            self.assertEqual("ledger/unit", artifact["key_evidence"]["ledger_evidence_id"])
            self.assertEqual(2, artifact["ledger_artifact_count"])
            self.assertEqual(
                "/api/workstation/runs/run-paper-unit/ledger/journal",
                artifact["ledger_artifact_refs"][0]["route"],
            )
            self.assertEqual("Governed report pack lineage", artifact["stage_gates"][-1]["label"])
            self.assertEqual(["W4"], artifact["stage_gates"][-1]["wave_claims"])
            acceptance_check = next(
                check for check in payload["checks"] if check["id"] == "pilot-acceptance-artifact"
            )
            self.assertEqual("pass", acceptance_check["status"])

    def test_golden_path_requires_matching_pilot_reports(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            source = root / pilot_dashboard.PILOT_ACCEPTANCE_ARTIFACT
            source.parent.mkdir(parents=True)
            summary = source.with_suffix(".md")
            dashboard = source.with_name("pilot-readiness-dashboard.json")
            markdown = dashboard.with_suffix(".md")
            artifact = build_artifact()
            source.write_text(json.dumps(artifact), encoding="utf-8")
            rows = [
                f"| {gate['stage']} | {', '.join(gate['waveClaims'])} | {gate['status']} | evidence |"
                for gate in artifact["stageGates"]
            ]
            report = "# Meridian Pilot Readiness\n- Report pack: `report-unit`\n" + "\n".join(rows)
            summary.write_text(report, encoding="utf-8")

            def generate() -> None:
                with contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(0, pilot_dashboard.main([
                        "--root", tmp, "--json-output", str(dashboard), "--output", str(markdown),
                    ]))

            def check(expected: int) -> None:
                with contextlib.redirect_stderr(io.StringIO()) as errors:
                    code = pilot_dashboard.main(["--root", tmp, "--verify-pilot-reports"])
                self.assertEqual(expected, code, errors.getvalue())
                if expected:
                    self.assertIn("Pilot report verification failed", errors.getvalue())

            generate()
            check(0)
            for path in (source, summary, dashboard, markdown):
                original = path.read_bytes()
                with self.subTest(file=path.name):
                    path.unlink()
                    check(1)
                    self.assertFalse(path.exists())
                    path.mkdir()
                    check(1)
                    path.rmdir()
                    for bad in ("", "  ", "{", "{}", "[]"):
                        path.write_text(bad, encoding="utf-8")
                        check(1)
                    path.write_bytes(original)
            summary.write_text(report.rsplit("\n", 1)[0], encoding="utf-8")
            check(1)
            summary.write_text(report, encoding="utf-8")
            source.write_text(json.dumps({**artifact, "reportPackId": "other"}), encoding="utf-8")
            check(1)
            summary.write_text(report.replace("report-unit", "other"), encoding="utf-8")
            check(1)
            # Diagnostic rendering remains possible even when CI must reject the evidence.
            for bad in ("{", json.dumps({**artifact, "readyStageCount": 0})):
                source.write_text(bad, encoding="utf-8")
                generate()
                check(1)

    def test_dashboard_rejects_inconsistent_stage_count_claims(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            artifact = build_artifact()
            artifact["readyStageCount"] = 8
            artifact["totalStageCount"] = 8
            artifact["stageGates"] = artifact["stageGates"][:-1]
            artifact_path = root / "artifacts" / "pilot-acceptance" / "latest" / "pilot-readiness.json"
            artifact_path.parent.mkdir(parents=True)
            artifact_path.write_text(json.dumps(artifact), encoding="utf-8")

            payload = pilot_dashboard.build_dashboard(root)

            acceptance_check = next(
                check for check in payload["checks"] if check["id"] == "pilot-acceptance-artifact"
            )
            artifact_summary = payload["pilot_acceptance_artifact"]
            self.assertFalse(artifact_summary["all_stages_ready"])
            self.assertIn("GovernedReportPack", artifact_summary["missing_stages"])
            self.assertIn(
                "consistent stage gates and evidence graph",
                acceptance_check["missing_terms"],
            )
            self.assertEqual("gap", acceptance_check["status"])

    def test_dashboard_flags_evidence_graph_self_edges(self) -> None:
        artifact = build_artifact()
        artifact["evidenceGraph"].append(
            {
                "fromEvidenceId": "run-paper-unit",
                "toEvidenceId": "run-paper-unit",
                "relationship": "summarized-by",
            }
        )

        loaded = pilot_dashboard.load_pilot_acceptance_artifact_from_payload(
            artifact,
            "artifacts/pilot-acceptance/latest/pilot-readiness.json",
        )

        self.assertEqual(1, loaded["evidence_self_edge_count"])
        self.assertFalse(loaded["all_stages_ready"])
        self.assertTrue(
            any("self-edge" in issue for issue in loaded["consistency_issues"])
        )

    def test_dashboard_flags_missing_route_only_ledger_artifacts(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            artifact = build_artifact()
            artifact["ledgerArtifactRefs"] = [
                {
                    "artifactId": "ledger:journal",
                    "kind": "ledger-journal",
                    "path": "workstation/evidence/ledger/journal.json",
                    "route": "/api/workstation/runs/run-paper-unit/ledger/journal",
                    "generatedAt": "2026-04-29T00:00:00Z",
                    "hash": None,
                    "retained": True,
                }
            ]
            artifact_path = root / "artifacts" / "pilot-acceptance" / "latest" / "pilot-readiness.json"
            artifact_path.parent.mkdir(parents=True)
            artifact_path.write_text(json.dumps(artifact), encoding="utf-8")

            payload = pilot_dashboard.build_dashboard(root)

            artifact_summary = payload["pilot_acceptance_artifact"]
            acceptance_check = next(
                check for check in payload["checks"] if check["id"] == "pilot-acceptance-artifact"
            )
            self.assertFalse(artifact_summary["all_stages_ready"])
            self.assertTrue(
                any("Ledger artifact ref" in issue for issue in artifact_summary["consistency_issues"])
            )
            self.assertIn("route-only ledger artifact refs", acceptance_check["missing_terms"])
            self.assertEqual("gap", acceptance_check["status"])

    def test_dashboard_rejects_missing_wave_claims(self) -> None:
        artifact = build_artifact()
        artifact["stageGates"][4]["waveClaims"] = []

        loaded = pilot_dashboard.load_pilot_acceptance_artifact_from_payload(
            artifact,
            "artifacts/pilot-acceptance/latest/pilot-readiness.json",
        )

        self.assertFalse(loaded["all_stages_ready"])
        self.assertTrue(
            any(
                "PaperSession W2-W4 claims are none; expected W2." == issue
                for issue in loaded["consistency_issues"]
            )
        )

    def test_dashboard_requires_blocker_when_claimed_stage_is_not_ready(self) -> None:
        artifact = build_artifact()
        artifact["stageGates"][7]["status"] = "ReviewRequired"
        artifact["stageGates"][7]["blockers"] = []

        loaded = pilot_dashboard.load_pilot_acceptance_artifact_from_payload(
            artifact,
            "artifacts/pilot-acceptance/latest/pilot-readiness.json",
        )

        self.assertFalse(loaded["all_stages_ready"])
        self.assertTrue(
            any(
                "GovernedReportPack carries W2-W4 claims but records no blocker" in issue
                for issue in loaded["consistency_issues"]
            )
        )

    def test_dashboard_marks_missing_pilot_acceptance_artifact_without_failing(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            payload = pilot_dashboard.build_dashboard(Path(tmp))

            artifact = payload["pilot_acceptance_artifact"]
            self.assertEqual("not_generated", artifact["status"])
            self.assertEqual([], artifact["stage_gates"])
            acceptance_check = next(
                check for check in payload["checks"] if check["id"] == "pilot-acceptance-artifact"
            )
            self.assertEqual("gap", acceptance_check["status"])
            self.assertIn(
                "artifacts/pilot-acceptance/latest/pilot-readiness.json",
                acceptance_check["missing_patterns"],
            )
            self.assertLess(payload["score_percent"], 100.0)

    def test_markdown_renders_stage_gate_section_from_artifact(self) -> None:
        payload = {
            "title": "Pilot Readiness Dashboard",
            "description": "Tracks pilot readiness.",
            "generated_at": "2026-04-29T00:00:00Z",
            "score_percent": 100.0,
            "summary": {
                "passed_checks": 1,
                "gap_checks": 0,
                "missing_source_count": 0,
                "missing_term_count": 0,
            },
            "checks": [],
            "pilot_acceptance_artifact": pilot_dashboard.load_pilot_acceptance_artifact_from_payload(
                build_artifact(),
                "artifacts/pilot-acceptance/latest/pilot-readiness.json",
            ),
        }

        rendered = pilot_dashboard.render_pilot_readiness_dashboard_markdown(payload)

        self.assertIn("## Pilot Acceptance Artifact", rendered)
        self.assertIn("Governed report pack lineage", rendered)
        self.assertIn("| Governed report pack lineage | W4 | Ready |", rendered)
        self.assertIn("### Ledger Artifact Refs", rendered)
        self.assertIn("ledger-journal", rendered)
        self.assertIn("### Evidence Graph", rendered)
        self.assertIn("feeds-run", rendered)
        self.assertIn("No stage blockers were recorded", rendered)


def build_artifact() -> dict:
    return {
        "generatedAtUtc": "2026-04-29T00:00:00Z",
        "providerEvidenceId": "provider-evidence/unit",
        "datasetEvidenceId": "dataset/pilot/unit",
        "researchRunId": "run-backtest-unit",
        "comparedRunIds": ["run-backtest-unit", "run-paper-unit"],
        "promotionAuditId": "promotion-audit-unit",
        "paperSessionId": "PAPER-UNIT",
        "replayVerificationAuditId": "replay-audit-unit",
        "reconciliationRunId": "reconciliation-unit",
        "continuityRunId": "run-paper-unit",
        "portfolioEvidenceId": "portfolio/unit",
        "ledgerEvidenceId": "ledger/unit",
        "reportPackId": "report-unit",
        "reportPackRelatedRunIds": ["run-backtest-unit", "run-paper-unit"],
        "readyStageCount": 8,
        "totalStageCount": 8,
        "allStagesReady": True,
        "stageGates": build_expected_stage_gates(camel_case=True),
        "ledgerArtifactRefs": [
            {
                "artifactId": "ledger:journal",
                "kind": "ledger-journal",
                "path": None,
                "route": "/api/workstation/runs/run-paper-unit/ledger/journal",
                "generatedAt": "2026-04-29T00:00:00Z",
                "hash": None,
                "retained": True,
            },
            {
                "artifactId": "ledger:trial-balance",
                "kind": "ledger-trial-balance",
                "path": None,
                "route": "/api/workstation/runs/run-paper-unit/ledger/trial-balance",
                "generatedAt": "2026-04-29T00:00:00Z",
                "hash": None,
                "retained": True,
            },
        ],
        "evidenceGraph": [
            {
                "fromEvidenceId": "dataset/pilot/unit",
                "toEvidenceId": "run-backtest-unit",
                "relationship": "feeds-run",
            },
            {
                "fromEvidenceId": "run-paper-unit",
                "toEvidenceId": "report-unit",
                "relationship": "summarized-by",
            },
        ],
    }


def build_expected_stage_gates(camel_case: bool = False) -> list[dict]:
    evidence_key = "evidenceIds" if camel_case else "evidence_ids"
    wave_claims_key = "waveClaims" if camel_case else "wave_claims"
    return [
        {
            "stage": "TrustedData",
            "label": "Trusted provider and dataset evidence",
            "status": "Ready",
            evidence_key: ["provider-evidence/unit", "dataset/pilot/unit"],
            "blockers": [],
            wave_claims_key: ["W2", "W3", "W4"],
            "validation": "Unit artifact loaded.",
        },
        {
            "stage": "ResearchRun",
            "label": "Research run evidence retained",
            "status": "Ready",
            evidence_key: ["run-backtest-unit", "dataset/pilot/unit"],
            "blockers": [],
            wave_claims_key: ["W3"],
            "validation": "Research run loaded.",
        },
        {
            "stage": "RunComparison",
            "label": "Baseline and candidate run comparison",
            "status": "Ready",
            evidence_key: ["run-backtest-unit", "run-paper-unit"],
            "blockers": [],
            wave_claims_key: ["W3"],
            "validation": "Run comparison loaded.",
        },
        {
            "stage": "PaperPromotion",
            "label": "Paper promotion approval audit",
            "status": "Ready",
            evidence_key: ["promotion-audit-unit"],
            "blockers": [],
            wave_claims_key: ["W2", "W3"],
            "validation": "Promotion audit loaded.",
        },
        {
            "stage": "PaperSession",
            "label": "Paper session replay verification",
            "status": "Ready",
            evidence_key: ["PAPER-UNIT", "replay-audit-unit"],
            "blockers": [],
            wave_claims_key: ["W2"],
            "validation": "Replay audit loaded.",
        },
        {
            "stage": "PortfolioLedgerReview",
            "label": "Portfolio and ledger continuity",
            "status": "Ready",
            evidence_key: ["portfolio/unit", "ledger/unit"],
            "blockers": [],
            wave_claims_key: ["W3", "W4"],
            "validation": "Portfolio and ledger evidence loaded.",
        },
        {
            "stage": "Reconciliation",
            "label": "Reconciliation run casework",
            "status": "Ready",
            evidence_key: ["reconciliation-unit"],
            "blockers": [],
            wave_claims_key: ["W3", "W4"],
            "validation": "Reconciliation run loaded.",
        },
        {
            "stage": "GovernedReportPack",
            "label": "Governed report pack lineage",
            "status": "Ready",
            evidence_key: ["report-unit", "run-paper-unit"],
            "blockers": [],
            wave_claims_key: ["W4"],
            "validation": "Report pack links to pilot evidence.",
        },
    ]


if __name__ == "__main__":
    unittest.main()
