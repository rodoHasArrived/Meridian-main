"""Evidence-tool regressions: exact scope, mandatory outcomes and untracked inputs."""
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("provider_certification_runner", ROOT / "scripts/dev/run-provider-certification.py")
RUNNER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(RUNNER)
SCENARIO_SPEC = importlib.util.spec_from_file_location("provider_scenario_tool", ROOT / "scripts/dev/provider-scenario.py")
SCENARIO_TOOL = importlib.util.module_from_spec(SCENARIO_SPEC)
SCENARIO_SPEC.loader.exec_module(SCENARIO_TOOL)
REVISION = "c" * 40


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

    def test_exact_result_is_read_but_another_revision_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.packet(directory)
            result = RUNNER.packet_summary(path, REVISION)
            self.assertEqual("Passed", result["outcome"])
            with self.assertRaises(ValueError):
                RUNNER.packet_summary(path, "b" * 40)

    def test_rehashed_forged_pass_cannot_hide_failed_required_probe(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.packet(directory, probe_outcome="Failed")
            with self.assertRaisesRegex(ValueError, "contradicts"):
                RUNNER.packet_summary(path, REVISION)

    def test_rehashed_content_cannot_borrow_another_stable_result_digest(self):
        with tempfile.TemporaryDirectory() as directory:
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
        with tempfile.TemporaryDirectory() as directory:
            for name, mutate in defects.items():
                with self.subTest(defect=name), self.assertRaises(ValueError):
                    RUNNER.packet_summary(self.packet(directory, mutate=mutate), REVISION)

    def test_retained_connector_artifact_must_resolve_and_keep_its_bytes(self):
        with tempfile.TemporaryDirectory() as directory:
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
        with tempfile.TemporaryDirectory() as directory:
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
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "scenario.json"
            with self.assertRaises(ValueError):
                SCENARIO_TOOL.create_template(SCENARIO_TOOL.templates()["alpaca-daily.v1"], "../unbounded", 0, output)
            self.assertFalse(output.exists())


if __name__ == "__main__":
    unittest.main()
