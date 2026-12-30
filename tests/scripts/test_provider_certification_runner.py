"""Evidence-tool regressions: exact scope, mandatory outcomes and untracked inputs."""
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import contextlib
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("provider_certification_runner", ROOT / "scripts/dev/run-provider-certification.py")
RUNNER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(RUNNER)
SCENARIO_SPEC = importlib.util.spec_from_file_location("provider_scenario_tool", ROOT / "scripts/dev/provider-scenario.py")
SCENARIO_TOOL = importlib.util.module_from_spec(SCENARIO_SPEC)
SCENARIO_SPEC.loader.exec_module(SCENARIO_TOOL)
REVISION = "c" * 40
# Independently specified retained-result fixtures, without reproducing financial probes.
CAPABILITY_PACKETS = (
    "alpaca-historical-v1", "polygon-historical-v1", "polygon-options-v1", "alpaca-standard-options-v1",
    "fred-contractual-fixing-v1", "edgar-discovery-v1", "declarative-acquisition-v1", "alpaca-brokerage-http-v1",
    "alpaca-corporate-actions-v1", "bank-transactions-balances-v1", "openfigi-bond-identity-v1",
    "configuration-authored-scenario-v1", "alpaca-streaming-v1", "cross-provider-reconciliation-v1",
    "preferred-reviewed-distribution-v1", "fixed-income-independent-oracle-v1",
)
PLAN_PACKETS = {
    "ibkr": ("IBHistoricalDataProvider", "tws-adjusted-last"),
    "openfigi": ("OpenFigiClient", "mapping-v3"),
    "alphavantage": ("AlphaVantageHistoricalDataProvider", "daily-adjusted"),
    "twelvedata": ("TwelveDataHistoricalDataProvider", "daily-splits"),
    "fred": ("FredHistoricalDataProvider", "sofr-vintage"),
}
CONTROL_PACKETS = ("edgar-admission-known-defects-v1", "alpaca-contract-known-defects-v1")


class ProviderCertificationRunnerTests(unittest.TestCase):
    def packet(self, directory, outcome="Passed", probe_outcome="Passed", mutate=None):
        report = {
            "Capability": "synthetic-capability", "Evidence": [{"Probe": "required", "Outcome": probe_outcome,
                "Code": "verified", "ScenarioDigest": "a" * 64, "Artifacts": None}],
            "Requirements": [{"Probe": "required", "Mandatory": True, "Applicable": True}],
            "Scope": {"ProviderImplementation": "SyntheticProvider", "AdapterVersion": REVISION,
                "ConnectorRevision": None, "SourceSchema": "bars-v2", "Feed": "synthetic",
                "FrameworkVersion": "oss01-v2", "CatalogVersion": "representative-financial-v2",
                "Environment": "linux-x64", "SimulationClock": "2026-03-02T00:00:00+00:00", "Seed": 0,
                "EvidenceKind": "Synthetic", "DependencyVersions": {"WireMock.Net.Minimal": "2.36.0"}},
            "Purpose": "CapabilityCertification", "Outcome": outcome,
        }
        packet = {"SchemaVersion": 2, "Notice": "SYNTHETIC OR REVIEWED REPLAY — OFFLINE TEST EVIDENCE ONLY", "SourceRevision": REVISION,
                  "ResultDigest": "", "Report": report, "Execution": None}
        if mutate:
            mutate(packet)
        stable = json.dumps({"SourceRevision": REVISION, "Report": report}, indent=2).encode()
        packet["ResultDigest"] = hashlib.sha256(stable).hexdigest()
        raw = json.dumps(packet, indent=2).encode()
        path = Path(directory) / (hashlib.sha256(raw).hexdigest() + ".json")
        path.write_bytes(raw)
        return path

    @staticmethod
    def plan_fixture(packet, provider):
        report = packet["Report"]
        implementation, feed = PLAN_PACKETS[provider]
        report["Scope"].update(ProviderImplementation=implementation, SourceSchema="request-plan-v1", Feed=feed)
        excluded = {"date-window", "economic-basis"} if provider == "openfigi" else {"credential-batch-limit"}
        probes = ("endpoint-measurement instrument-class credential-entitlement parameters date-window "
                  "credential-batch-limit budget-reservation economic-basis pagination-progress "
                  "cancellation-partial response-identity durable-evidence").split()
        report.update(Capability=provider + "-request-plan-v1", Purpose="TransportAssessment", Outcome="Incomplete",
                      Requirements=[dict(Probe=p, Mandatory=True, Applicable=p not in excluded) for p in probes],
                      Evidence=[dict(Probe=p, Outcome="NotApplicable" if p in excluded else "NotEvaluated",
                                     Code="unavailable") for p in probes])

    def test_plan_cannot_drop_controls_or_assert_live_entitlement(self):
        for defect in ("missing", "optional", "entitlement", "wrong-provider", "no-artifact"):
            with self.subTest(defect=defect), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
                def corrupt(packet):
                    self.plan_fixture(packet, "fred")
                    report = packet["Report"]
                    if defect == "missing":
                        report["Requirements"].pop()
                        report["Evidence"].pop()
                    elif defect == "optional":
                        report["Requirements"][0]["Mandatory"] = False
                    elif defect == "wrong-provider":
                        report["Scope"]["ProviderImplementation"] = "AnotherProvider"
                    else:
                        report["Evidence"][2 if defect == "entitlement" else 0].update(
                            Outcome="Passed", ScenarioDigest="a" * 64)
                path = self.packet(directory, mutate=corrupt)
                with self.assertRaisesRegex(ValueError, "control roster|scope mismatch|live entitlement|plan artifact"):
                    RUNNER.packet_summary(path, REVISION)

    def test_plan_packets_are_required(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            self.roster_packets(directory, ("ibkr-request-plan-v1",))
            with self.assertRaisesRegex(ValueError, "missing: ibkr-request-plan-v1"):
                RUNNER.summarize_run(Path(directory), REVISION, 0, 1)

    def roster_packets(self, directory, omitted=()):
        entries = [(name, "CapabilityCertification", "Passed") for name in CAPABILITY_PACKETS]
        entries += [(name, "NegativeControl", "Passed") for name in CONTROL_PACKETS]
        entries.append(("native-transports-v1", "TransportAssessment", "Unsupported"))
        paths = {}
        for provider in PLAN_PACKETS:
            name = provider + "-request-plan-v1"
            if name not in omitted:
                paths[name] = self.packet(directory, mutate=lambda packet: self.plan_fixture(packet, provider))
        for name, purpose, outcome in entries:
            if name not in omitted:
                paths[name] = self.packet(directory, outcome, outcome,
                    mutate=lambda packet, name=name, purpose=purpose: packet["Report"].update(Capability=name, Purpose=purpose))
        return paths

    def test_run_summary_accepts_the_complete_retained_packet_roster(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            self.roster_packets(directory)
            summary = RUNNER.summarize_run(Path(directory), REVISION, 0, 1)
            self.assertEqual(24, len(summary["packets"]))
            self.assertEqual(16, sum(packet["purpose"] == "CapabilityCertification" for packet in summary["packets"]))
            self.assertEqual(2, sum(packet["purpose"] == "NegativeControl" for packet in summary["packets"]))
            self.assertTrue(RUNNER.negative_controls_passed(summary["packets"]))
            self.assertEqual(["Unsupported"], [packet["outcome"] for packet in summary["packets"]
                                              if packet["capability"] == "native-transports-v1"])

    def test_run_summary_rejects_missing_negative_control_packets(self):
        for omitted in ((CONTROL_PACKETS[0],), (CONTROL_PACKETS[1],), CONTROL_PACKETS):
            with self.subTest(omitted=omitted), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
                self.roster_packets(directory, omitted)
                with self.assertRaisesRegex(ValueError, "roster mismatch; missing:") as rejected:
                    RUNNER.summarize_run(Path(directory), REVISION, 0, 1)
                for name in omitted:
                    self.assertIn(name, str(rejected.exception))

    def test_negative_control_requires_expected_rejection_evidence(self):
        for capability in CONTROL_PACKETS:
            for outcome in ("Failed", "Incomplete", "InfrastructureFailure"):
                with self.subTest(capability=capability, outcome=outcome), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
                    self.roster_packets(directory, omitted=(capability,))
                    self.packet(directory, outcome, outcome, mutate=lambda packet:
                        packet["Report"].update(Capability=capability, Purpose="NegativeControl"))
                    summary = RUNNER.summarize_run(Path(directory), REVISION, 0, 1)
                    self.assertFalse(RUNNER.negative_controls_passed(summary["packets"]))

    def test_run_summary_rejects_missing_fix_assessment(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            self.roster_packets(directory, ("native-transports-v1",))
            with self.assertRaisesRegex(ValueError, "missing: native-transports-v1"):
                RUNNER.summarize_run(Path(directory), REVISION, 0, 1)

    def test_run_summary_rejects_duplicate_and_unexpected_packets(self):
        for defect in ("duplicate", "unexpected"):
            with self.subTest(defect=defect), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
                self.roster_packets(directory)
                def additional(packet):
                    packet["Report"]["Capability"] = CAPABILITY_PACKETS[0] if defect == "duplicate" else "unregistered-capability"
                    # Different execution bytes produce a second content-addressed packet for
                    # the same stable result, rather than overwriting the first file.
                    packet["Execution"] = {"StartedAtUtc": "2026-03-02T00:00:00+00:00",
                        "CompletedAtUtc": "2026-03-02T00:00:01+00:00", "ElapsedMilliseconds": 1000, "Probes": []}
                self.packet(directory, mutate=additional)
                with self.assertRaisesRegex(ValueError, defect + ":"):
                    RUNNER.summarize_run(Path(directory), REVISION, 0, 1)

    def test_run_summary_cannot_reclassify_required_capability_as_negative_control(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            paths = self.roster_packets(directory)
            paths[CAPABILITY_PACKETS[0]].unlink()
            self.packet(directory, "Failed", "Failed", mutate=lambda packet:
                packet["Report"].update(Capability=CAPABILITY_PACKETS[0], Purpose="NegativeControl"))
            with self.assertRaisesRegex(ValueError, "wrong purpose: alpaca-historical-v1 expected CapabilityCertification, got NegativeControl"):
                RUNNER.summarize_run(Path(directory), REVISION, 0, 1)

    def test_exact_result_is_read_but_another_revision_is_rejected(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            path = self.packet(directory)
            result = RUNNER.packet_summary(path, REVISION)
            self.assertEqual("Passed", result["outcome"])
            with self.assertRaises(ValueError):
                RUNNER.packet_summary(path, "b" * 40)

    def test_rehashed_forged_pass_cannot_hide_failed_required_probe(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            path = self.packet(directory, probe_outcome="Failed")
            with self.assertRaisesRegex(ValueError, "contradicts"):
                RUNNER.packet_summary(path, REVISION)

    def test_rehashed_content_cannot_borrow_another_stable_result_digest(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            path = self.packet(directory)
            data = json.loads(path.read_text())
            data["ResultDigest"] = "b" * 64
            raw = json.dumps(data, indent=2).encode()
            changed = Path(directory) / (hashlib.sha256(raw).hexdigest() + ".json")
            changed.write_bytes(raw)
            with self.assertRaisesRegex(ValueError, "stable result"):
                RUNNER.packet_summary(changed, REVISION)

    def test_optional_unsupported_does_not_turn_into_required_transport_coverage(self):
        requirements = [{"Probe": "required", "Mandatory": True, "Applicable": True},
                        {"Probe": "optional", "Mandatory": False, "Applicable": True}]
        evidence = [{"Probe": "required", "Outcome": "Passed"}, {"Probe": "optional", "Outcome": "Unsupported"}]
        self.assertEqual("Passed", RUNNER.aggregate_outcome(requirements, evidence))
        requirements[1]["Mandatory"] = True
        self.assertEqual("Incomplete", RUNNER.aggregate_outcome(requirements, evidence))

    def test_untracked_compile_and_fixture_inputs_are_relevant_but_output_is_not(self):
        self.assertEqual(["tests/NewCase.cs", "tests/fixtures/new.json", "build/Directory.props",
                          "Directory.Build.rsp", "local.props", "src/.editorconfig", "tests/fixture.resx", "tests/fixtures/new.csv"],
            RUNNER.untracked_source_files(["tests/NewCase.cs", "tests/fixtures/new.json", "build/Directory.props",
                                           "Directory.Build.rsp", "local.props", "src/.editorconfig", "tests/fixture.resx", "tests/fixtures/new.csv",
                                           "artifacts/result.json", "notes.txt"]))

    def test_dirty_revision_refuses_certification_and_names_the_inputs(self):
        error = io.StringIO()
        with patch.object(sys, "argv", ["runner", "--output", "unused"]), \
             patch.object(RUNNER.subprocess, "check_output",
                          side_effect=[REVISION, " M src/Existing.cs\n", "tests/NewCase.cs\nnotes.txt\n"]), \
             patch.object(RUNNER.subprocess, "run") as build, contextlib.redirect_stderr(error):
            with self.assertRaises(SystemExit) as stopped:
                RUNNER.main()
        self.assertEqual(2, stopped.exception.code)
        self.assertIn("tracked: ' M src/Existing.cs'", error.getvalue())
        self.assertIn("untracked source: 'tests/NewCase.cs'", error.getvalue())
        self.assertNotIn("notes.txt", error.getvalue())
        build.assert_not_called()

    def test_self_hashed_packets_cannot_drop_scope_or_evidence_requirements(self):
        defects = {
            "missing-feed": lambda p: p["Report"]["Scope"].pop("Feed"),
            "missing-schema": lambda p: p["Report"]["Scope"].update(SourceSchema=None),
            "missing-dependencies": lambda p: p["Report"]["Scope"].update(DependencyVersions={}),
            "negative-seed": lambda p: p["Report"]["Scope"].update(Seed=-1),
            "non-utc-clock": lambda p: p["Report"]["Scope"].update(SimulationClock="2026-03-02T00:00:00-07:00"),
            "false-notice": lambda p: p.update(Notice="LIVE CERTIFIED"),
            "unknown-field": lambda p: p["Report"].update(UnapprovedPayload="synthetic-account"),
            "missing-outcome": lambda p: p["Report"]["Evidence"][0].pop("Outcome"),
            "missing-fixture": lambda p: p["Report"]["Evidence"][0].update(ScenarioDigest=None),
            "dangling-receipt": lambda p: p["Report"]["Evidence"][0].update(ReceiptId="sha256:" + "b" * 64),
            "dangling-revision": lambda p: p["Report"]["Evidence"][0].update(ConnectorRevision="sha256:" + "b" * 64),
        }
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            for name, mutate in defects.items():
                with self.subTest(defect=name), self.assertRaises(ValueError):
                    RUNNER.packet_summary(self.packet(directory, mutate=mutate), REVISION)

    def test_retained_connector_artifact_must_resolve_and_keep_its_bytes(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            artifact = b'{"synthetic":true}'
            digest = hashlib.sha256(artifact).hexdigest()
            evidence_directory = Path(directory) / "evidence"
            evidence_directory.mkdir()
            retained = evidence_directory / (digest + ".json")
            retained.write_bytes(artifact)
            def attach(packet):
                packet["Report"]["Evidence"][0].update(ConnectorRevision="sha256:" + "b" * 64,
                    Artifacts=[{"Kind": "connector-revision", "Digest": digest, "RelativePath": f"evidence/{digest}.json"}])
            path = self.packet(directory, mutate=attach)
            self.assertEqual("Passed", RUNNER.packet_summary(path, REVISION)["outcome"])
            retained.write_bytes(b"{}")
            with self.assertRaisesRegex(ValueError, "artifact changed"):
                RUNNER.packet_summary(path, REVISION)

    def test_duplicate_fields_are_rejected(self):
        with self.assertRaises(ValueError):
            json.loads('{"Scope":1,"Scope":2}', object_pairs_hook=RUNNER.unique_object)

    def test_template_copy_preserves_provider_shape_and_refuses_overwrite(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            output = Path(directory) / "scenario.json"
            template = SCENARIO_TOOL.templates()["alpaca-daily.v1"]
            SCENARIO_TOOL.create_template(template, "synthetic-example", 23, output)
            scenario = json.loads(output.read_text())
            self.assertEqual("synthetic-example", scenario["Id"])
            self.assertEqual(23, scenario["Seed"])
            self.assertEqual("synthetic", scenario["EvidenceCategory"])
            self.assertEqual(json.loads(template.read_text())["Steps"], scenario["Steps"])
            with self.assertRaises(FileExistsError):
                SCENARIO_TOOL.create_template(template, "another-example", 0, output)

    def test_template_rejects_invalid_identity_without_writing_output(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            output = Path(directory) / "scenario.json"
            with self.assertRaises(ValueError):
                SCENARIO_TOOL.create_template(SCENARIO_TOOL.templates()["alpaca-daily.v1"], "../unbounded", 0, output)
            self.assertFalse(output.exists())


if __name__ == "__main__":
    unittest.main()
