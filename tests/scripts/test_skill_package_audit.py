"""Package audits must inspect eval content, not just the presence of filenames."""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / ".codex/skills/meridian-codex-skill-builder/scripts/skill_package_audit.py"
SPEC = importlib.util.spec_from_file_location("meridian_skill_package_audit_test", SCRIPT)
audit = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = audit
SPEC.loader.exec_module(audit)


class SkillPackageAuditTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temp.cleanup)
        self.skill = Path(self.temp.name) / "example-skill"
        (self.skill / "evals").mkdir(parents=True)
        self.case = {"id": 1, "description": "Meaningful negative control", "deterministic_command": ["python", "fixture.py"],
                     "expect": {"exit_code": 1, "json_equals": {"status": "fail"}}}
        self.write_cases([self.case])
        self.write_baseline({"skill_name": self.skill.name, "baselines": [{"eval_id": 1, "accepted_status": "pass"}]})

    def write_cases(self, cases):
        (self.skill / "evals/evals.json").write_text(json.dumps({"skill_name": self.skill.name, "evals": cases}))

    def write_baseline(self, value):
        (self.skill / "evals/benchmark_baseline.json").write_text(json.dumps(value))

    def findings(self):
        findings = []
        audit.validate_eval_files(self.skill, findings)
        return [finding.message for finding in findings]

    def test_valid_negative_fixture_is_accepted_without_execution(self):
        self.assertEqual(self.findings(), [])

    def test_malformed_json_is_a_finding(self):
        (self.skill / "evals/evals.json").write_text("{")
        self.assertIn("Invalid eval fixture", self.findings()[0])

    def test_empty_or_duplicate_cases_are_findings(self):
        for cases in [[], [self.case, self.case]]:
            self.write_cases(cases)
            with self.subTest(cases=cases):
                self.assertTrue(self.findings())

    def test_typo_in_assertion_name_is_a_finding(self):
        self.case["expect"]["json_equlas"] = {"status": "fail"}
        self.write_cases([self.case])
        self.assertIn("unsupported expectations", self.findings()[0])

    def test_wrong_skill_or_unknown_baseline_case_is_a_finding(self):
        for value in [{"skill_name": "other", "baselines": []},
                      {"skill_name": self.skill.name, "baselines": [{"eval_id": 9, "accepted_status": "pass"}]}]:
            self.write_baseline(value)
            with self.subTest(value=value):
                self.assertIn("Invalid eval baseline", self.findings()[0])

    def test_assurance_rate_baseline_is_not_reinterpreted_as_fixture_status(self):
        case = {"id": 1, "description": "Review persistence proof", "prompt": "Inspect the save workflow.",
                "assertions": ["State whether reload was verified"]}
        self.write_cases([case])
        self.write_baseline({"skill_name": self.skill.name, "baselines": [{"eval_id": 1, "accepted_pass_rate": 0.8}]})
        self.assertEqual(self.findings(), [])

    def test_invalid_assurance_rate_is_a_finding(self):
        self.write_cases([{"id": 1, "description": "Inspect", "prompt": "Inspect", "assertions": ["Show evidence"]}])
        self.write_baseline({"skill_name": self.skill.name, "baselines": [{"eval_id": 1, "accepted_pass_rate": True}]})
        self.assertIn("accepted_pass_rate", self.findings()[0])

    def test_python_syntax_error_is_reported_without_executing_script(self):
        scripts = self.skill / "scripts"
        scripts.mkdir()
        (scripts / "helper.py").write_text("def broken(:\n    pass\n")
        report = audit.validate_skill(self.skill)
        self.assertTrue(any("Invalid Python script" in f["message"] for f in report["findings"]))

    def test_valid_utf8_bom_script_is_accepted(self):
        scripts = self.skill / "scripts"
        scripts.mkdir()
        (scripts / "helper.py").write_bytes(b"\xef\xbb\xbfprint('valid Python')\n")
        report = audit.validate_skill(self.skill)
        self.assertFalse(any("Invalid Python script" in f["message"] for f in report["findings"]))


if __name__ == "__main__":
    unittest.main()
