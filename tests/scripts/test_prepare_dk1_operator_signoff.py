from __future__ import annotations

import json
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = REPO_ROOT / "scripts" / "dev" / "prepare-dk1-operator-signoff.ps1"


class PrepareDk1OperatorSignoffTests(unittest.TestCase):
    def test_writes_required_owner_template(self) -> None:
        pwsh = shutil.which("pwsh")
        if pwsh is None:
            self.skipTest("pwsh is not available")

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
            output_path = Path(temp_dir) / "dk1-operator-signoff.json"

            subprocess.run(
                [
                    pwsh,
                    "-NoProfile",
                    "-File",
                    str(SCRIPT_PATH),
                    "-OutputPath",
                    str(output_path),
                    "-Json",
                ],
                cwd=REPO_ROOT,
                check=True,
                capture_output=True,
                text=True,
            )

            payload = json.loads(output_path.read_text(encoding="utf-8-sig"))

            self.assertEqual(
                ["Data", "Provider Reliability", "Trading"],
                payload["requiredOwners"],
            )
            self.assertEqual(
                ["Data", "Provider Reliability", "Trading"],
                [row["owner"] for row in payload["approvals"]],
            )
            self.assertEqual(
                ["pending", "pending", "pending"],
                [row["decision"] for row in payload["approvals"]],
            )

    def test_validate_accepts_signed_owner_file(self) -> None:
        pwsh = shutil.which("pwsh")
        if pwsh is None:
            self.skipTest("pwsh is not available")

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
            signoff_path = Path(temp_dir) / "dk1-operator-signoff.json"
            signoff_path.write_text(json.dumps(_build_signed_signoff()), encoding="utf-8")

            result = subprocess.run(
                [
                    pwsh,
                    "-NoProfile",
                    "-File",
                    str(SCRIPT_PATH),
                    "-OutputPath",
                    str(signoff_path),
                    "-Validate",
                    "-Json",
                ],
                cwd=REPO_ROOT,
                check=True,
                capture_output=True,
                text=True,
            )

            review = json.loads(result.stdout)

            self.assertEqual("signed", review["status"])
            self.assertTrue(review["validForDk1Exit"])
            self.assertEqual([], review["missingOwners"])
            self.assertEqual(
                ["Data", "Provider Reliability", "Trading"],
                review["signedOwners"],
            )

    def test_validate_rejects_missing_required_owner(self) -> None:
        pwsh = shutil.which("pwsh")
        if pwsh is None:
            self.skipTest("pwsh is not available")

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
            signoff_path = Path(temp_dir) / "dk1-operator-signoff.json"
            payload = _build_signed_signoff()
            payload["approvals"] = payload["approvals"][:2]
            signoff_path.write_text(json.dumps(payload), encoding="utf-8")

            result = subprocess.run(
                [
                    pwsh,
                    "-NoProfile",
                    "-File",
                    str(SCRIPT_PATH),
                    "-OutputPath",
                    str(signoff_path),
                    "-Validate",
                    "-Json",
                ],
                cwd=REPO_ROOT,
                check=False,
                capture_output=True,
                text=True,
            )

            self.assertNotEqual(0, result.returncode)
            review = json.loads(result.stdout)
            self.assertEqual("partial", review["status"])
            self.assertFalse(review["validForDk1Exit"])
            self.assertEqual(["Trading"], review["missingOwners"])

    def test_packet_path_binds_template_and_validation_to_reviewed_packet(self) -> None:
        pwsh = shutil.which("pwsh")
        if pwsh is None:
            self.skipTest("pwsh is not available")

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
            temp_path = Path(temp_dir)
            output_path = temp_path / "dk1-operator-signoff.json"
            packet_path = temp_path / "dk1-pilot-parity-packet.json"
            packet = _build_ready_packet()
            generated_at = "2026-04-26T17:00:00.1234567+00:00"
            packet["generatedAtUtc"] = generated_at
            packet_path.write_text(json.dumps(packet), encoding="utf-8")

            subprocess.run(
                [
                    pwsh,
                    "-NoProfile",
                    "-File",
                    str(SCRIPT_PATH),
                    "-OutputPath",
                    str(output_path),
                    "-PacketPath",
                    str(packet_path),
                    "-Json",
                ],
                cwd=REPO_ROOT,
                check=True,
                capture_output=True,
                text=True,
            )

            payload = json.loads(output_path.read_text(encoding="utf-8-sig"))
            self.assertEqual(generated_at, payload["packetReview"]["generatedAtUtc"])
            self.assertEqual("ready-for-operator-review", payload["packetReview"]["status"])
            self.assertTrue(payload["packetReview"]["validForOperatorReview"])
            self.assertEqual(4, payload["packetReview"]["readySampleCount"])
            self.assertEqual(4, payload["packetReview"]["validatedEvidenceDocumentCount"])
            self.assertEqual(2, payload["packetReview"]["representedSearchDependencyCount"])
            self.assertEqual("represented", payload["packetReview"]["searchDependencyReviewStatus"])

            payload["approvals"] = _build_signed_signoff()["approvals"]
            output_path.write_text(json.dumps(payload), encoding="utf-8")

            result = subprocess.run(
                [
                    pwsh,
                    "-NoProfile",
                    "-File",
                    str(SCRIPT_PATH),
                    "-OutputPath",
                    str(output_path),
                    "-PacketPath",
                    str(packet_path),
                    "-Validate",
                    "-Json",
                ],
                cwd=REPO_ROOT,
                check=True,
                capture_output=True,
                text=True,
            )

            review = json.loads(result.stdout)
            self.assertEqual("signed", review["status"])
            self.assertTrue(review["validForDk1Exit"])
            self.assertEqual("valid", review["packetBindingStatus"])
            self.assertEqual([], review["packetBindingMissingRequirements"])

    def test_validate_rejects_signoff_bound_to_different_packet(self) -> None:
        pwsh = shutil.which("pwsh")
        if pwsh is None:
            self.skipTest("pwsh is not available")

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
            temp_path = Path(temp_dir)
            output_path = temp_path / "dk1-operator-signoff.json"
            reviewed_packet_path = temp_path / "reviewed-packet.json"
            current_packet_path = temp_path / "current-packet.json"
            reviewed_packet_path.write_text(json.dumps(_build_ready_packet()), encoding="utf-8")
            current_packet = _build_ready_packet()
            current_packet["generatedAtUtc"] = "2026-04-26T18:30:00Z"
            current_packet_path.write_text(json.dumps(current_packet), encoding="utf-8")

            subprocess.run(
                [
                    pwsh,
                    "-NoProfile",
                    "-File",
                    str(SCRIPT_PATH),
                    "-OutputPath",
                    str(output_path),
                    "-PacketPath",
                    str(reviewed_packet_path),
                    "-Json",
                ],
                cwd=REPO_ROOT,
                check=True,
                capture_output=True,
                text=True,
            )

            payload = json.loads(output_path.read_text(encoding="utf-8-sig"))
            payload["approvals"] = _build_signed_signoff()["approvals"]
            output_path.write_text(json.dumps(payload), encoding="utf-8")

            result = subprocess.run(
                [
                    pwsh,
                    "-NoProfile",
                    "-File",
                    str(SCRIPT_PATH),
                    "-OutputPath",
                    str(output_path),
                    "-PacketPath",
                    str(current_packet_path),
                    "-Validate",
                    "-Json",
                ],
                cwd=REPO_ROOT,
                check=False,
                capture_output=True,
                text=True,
            )

            self.assertNotEqual(0, result.returncode)
            review = json.loads(result.stdout)
            self.assertEqual("signed", review["status"])
            self.assertFalse(review["validForDk1Exit"])
            self.assertEqual("invalid", review["packetBindingStatus"])
            self.assertIn("packetPath", review["packetBindingMissingRequirements"])
            self.assertIn("packetGeneratedAtUtc", review["packetBindingMissingRequirements"])

    def test_validate_rejects_signoff_bound_to_stale_search_dependency_review(self) -> None:
        pwsh = shutil.which("pwsh")
        if pwsh is None:
            self.skipTest("pwsh is not available")

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
            temp_path = Path(temp_dir)
            output_path = temp_path / "dk1-operator-signoff.json"
            packet_path = temp_path / "dk1-pilot-parity-packet.json"
            packet_path.write_text(json.dumps(_build_ready_packet()), encoding="utf-8")

            subprocess.run(
                [
                    pwsh,
                    "-NoProfile",
                    "-File",
                    str(SCRIPT_PATH),
                    "-OutputPath",
                    str(output_path),
                    "-PacketPath",
                    str(packet_path),
                    "-Json",
                ],
                cwd=REPO_ROOT,
                check=True,
                capture_output=True,
                text=True,
            )

            payload = json.loads(output_path.read_text(encoding="utf-8-sig"))
            payload["approvals"] = _build_signed_signoff()["approvals"]
            payload["packetReview"]["representedSearchDependencyCount"] = 1
            output_path.write_text(json.dumps(payload), encoding="utf-8")

            result = subprocess.run(
                [
                    pwsh,
                    "-NoProfile",
                    "-File",
                    str(SCRIPT_PATH),
                    "-OutputPath",
                    str(output_path),
                    "-PacketPath",
                    str(packet_path),
                    "-Validate",
                    "-Json",
                ],
                cwd=REPO_ROOT,
                check=False,
                capture_output=True,
                text=True,
            )

            self.assertNotEqual(0, result.returncode)
            review = json.loads(result.stdout)
            self.assertEqual("signed", review["status"])
            self.assertFalse(review["validForDk1Exit"])
            self.assertEqual("invalid", review["packetBindingStatus"])
            self.assertIn(
                "packetRepresentedSearchDependencyCount",
                review["packetBindingMissingRequirements"],
            )


def _build_signed_signoff() -> dict[str, object]:
    return {
        "approvals": [
            {
                "owner": "Data",
                "signedBy": "data.ops",
                "signedAtUtc": "2026-04-26T15:58:00Z",
                "decision": "approved",
                "rationale": "Provider packet reviewed.",
            },
            {
                "owner": "Provider Reliability",
                "signedBy": "provider.reliability",
                "signedAtUtc": "2026-04-26T16:00:00Z",
                "decision": "approved",
                "rationale": "Threshold and evidence checks accepted.",
            },
            {
                "owner": "Trading",
                "signedBy": "trading.owner",
                "signedAtUtc": "2026-04-26T16:02:00Z",
                "decision": "approved",
                "rationale": "Cockpit readiness gate accepted.",
            },
        ]
    }


def _build_ready_packet() -> dict[str, object]:
    samples = [
        "DK1-ALPACA-QUOTE-GOLDEN",
        "DK1-ALPACA-PARSER-EDGE-CASES",
        "DK1-ROBINHOOD-SUPPORTED-SURFACE",
        "DK1-YAHOO-HISTORICAL-FALLBACK",
    ]
    docs = [
        ("DK1 pilot parity runbook", "parity", "docs/status/evidence/dk1-pilot-parity-runbook.md"),
        ("DK1 trust rationale mapping", "explainability", "docs/status/evidence/dk1-trust-rationale-mapping.md"),
        ("DK1 baseline trust thresholds", "calibration", "docs/status/evidence/dk1-baseline-trust-thresholds.md"),
        ("Provider validation matrix", "parity", "docs/reference/provider-validation-matrix.md"),
    ]
    search_dependencies = _build_search_dependencies()
    return {
        "generatedAtUtc": "2026-04-26T17:00:00Z",
        "sourceSummary": "artifacts/provider-validation/_automation/unit/wave1-validation-summary.json",
        "sourceResult": "passed",
        "status": "ready-for-operator-review",
        "sampleReview": {
            "requiredCount": 4,
            "samples": [
                {
                    "id": sample_id,
                    "status": "ready",
                    "missingRequirements": [],
                }
                for sample_id in samples
            ],
        },
        "searchDependencyReview": {
            "requiredCount": len(search_dependencies),
            "representedCount": len(search_dependencies),
            "status": "represented",
            "dependencies": search_dependencies,
        },
        "trustRationaleContract": {
            "status": "validated",
            "missingRequirements": [],
        },
        "baselineThresholdContract": {
            "status": "validated",
            "missingRequirements": [],
        },
        "evidenceDocuments": [
            {
                "name": name,
                "gate": gate,
                "status": "validated",
                "path": path,
                "missingRequirements": [],
            }
            for name, gate, path in docs
        ],
        "blockers": [],
    }


def _build_search_dependencies() -> list[dict[str, object]]:
    return [
        {
            "provider": "OpenFIGI",
            "dependency": "Identifier mapping API",
            "risk": "Quota, uptime, and mapping ambiguity can degrade symbol-search confidence.",
            "governanceAction": "Represent in DK1 packet searchDependencyReview.",
            "evidenceAnchors": ["OpenFigiClientTests", "OpenFigiClientAmbiguityTests"],
            "status": "represented",
            "missingRequirements": [],
        },
        {
            "provider": "EDGAR",
            "dependency": "SEC company ticker and reference-data endpoints",
            "risk": "Public endpoint availability can degrade reference-data lookup quality.",
            "governanceAction": "Represent in DK1 packet searchDependencyReview.",
            "evidenceAnchors": ["EdgarSymbolSearchProviderTests", "EdgarReferenceDataProviderTests"],
            "status": "represented",
            "missingRequirements": [],
        },
    ]


if __name__ == "__main__":
    unittest.main()
