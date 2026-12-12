"""Regression checks for missing evidence, fixture integrity and live-trace scope."""

from __future__ import annotations

import contextlib
import copy
import importlib.util
import io
import json
import os
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / ".codex/skills/_shared/scripts/simple_skill_eval_runner.py"
SPEC = importlib.util.spec_from_file_location("meridian_simple_eval_runner_test", SCRIPT)
runner = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = runner
SPEC.loader.exec_module(runner)


def fixture_case() -> dict:
    return {"id": 1, "description": "Verify admitted observations", "prompt": "Review observations.",
            "deterministic_command": ["{python}", "-c", 'print(\'{"status":"pass","count":2}\')'],
            "expect": {"exit_code": 0, "json_equals": {"status": "pass"}, "json_min": {"count": 2}}}


class EvidenceChecks(unittest.TestCase):
    def check(self, output: str, *, case: dict | None = None, exit_code: int = 0):
        return runner.check_expectations(case or fixture_case(), subprocess.CompletedProcess([], exit_code, output, ""))

    def test_empty_stdout_cannot_satisfy_json_assertions(self):
        result = self.check("")
        self.assertEqual(result.status, "fail")
        self.assertIn("required JSON evidence is missing", " ".join(result.checks))

    def test_null_or_scalar_stdout_cannot_satisfy_paths(self):
        for output in ["null", "true", "7", '"pass"', "[]"]:
            with self.subTest(output=output):
                self.assertEqual(self.check(output).status, "fail")

    def test_missing_paths_are_failed_results(self):
        self.assertEqual(self.check('{"status":"pass"}').status, "fail")

    def test_malformed_duplicate_or_nonfinite_json_fails(self):
        for output in ['{', '{"status":"fail","status":"pass","count":2}',
                       '{"status":"pass","count":NaN}', '{"status":"pass","count":Infinity}',
                       '{"status":"pass","count":1e999}']:
            with self.subTest(output=output):
                self.assertEqual(self.check(output).status, "fail")

    def test_json_min_rejects_boolean_and_string_counts(self):
        for value in [True, "2", None, {}, []]:
            with self.subTest(value=value):
                self.assertEqual(self.check(json.dumps({"status": "pass", "count": value})).status, "fail")

    def test_json_equals_does_not_coerce_booleans_recursively(self):
        case = fixture_case()
        for actual, expected in [(True, 1), ([True], [1]), ({"x": True}, {"x": 1})]:
            case["expect"] = {"exit_code": 0, "json_equals": {"value": expected}}
            with self.subTest(actual=actual):
                self.assertEqual(self.check(json.dumps({"value": actual}), case=case).status, "fail")

    def test_expected_null_is_valid_evidence_when_field_exists(self):
        case = fixture_case()
        case["expect"] = {"exit_code": 0, "json_equals": {"value": None}}
        self.assertEqual(self.check('{"value":null}', case=case).status, "pass")

    def test_numeric_json_equality_accepts_equivalent_finite_numbers(self):
        self.assertTrue(runner.json_equal({"values": [2]}, {"values": [2.0]}))

    def test_array_paths_support_indices_and_fail_cleanly_out_of_range(self):
        case = fixture_case()
        case["expect"] = {"exit_code": 0, "json_equals": {"rows.0.status": "pass"}}
        self.assertEqual(self.check('{"rows":[{"status":"pass"}]}', case=case).status, "pass")
        for path in ["rows.1.status", "rows.-1.status", "rows.².status"]:
            case["expect"]["json_equals"] = {path: "pass"}
            self.assertEqual(self.check('{"rows":[{"status":"pass"}]}', case=case).status, "fail")

    def test_expected_negative_exit_still_checks_error_evidence(self):
        case = fixture_case()
        case["expect"] = {"exit_code": 1, "json_equals": {"status": "incomplete"}}
        self.assertEqual(self.check('{"status":"incomplete"}', case=case, exit_code=1).status, "pass")
        self.assertEqual(self.check("", case=case, exit_code=1).status, "fail")

    def test_unexpected_nonzero_exit_cannot_pass_from_payload(self):
        self.assertEqual(self.check('{"status":"pass","count":2}', exit_code=1).status, "fail")

    def test_command_expansion_preserves_literal_json_braces(self):
        command = runner.expand_command(fixture_case()["deterministic_command"], ROOT)
        self.assertEqual(command[0], sys.executable)
        self.assertIn('{"status":"pass","count":2}', command[2])

    def test_actual_subprocess_checks_fixture_output(self):
        result = runner.run_deterministic(fixture_case(), ROOT, 5)
        self.assertEqual(result.status, "pass", result.checks)

    def test_launch_failure_is_not_an_expected_exit(self):
        case = fixture_case()
        case["expect"]["exit_code"] = 127
        with patch.object(runner.subprocess, "Popen", side_effect=FileNotFoundError("missing executable")):
            result = runner.run_deterministic(case, ROOT, 5)
        self.assertEqual(result.status, "fail")
        self.assertIsNone(result.exit_code)

    def test_timeout_is_explicit_failed_evidence(self):
        with patch.object(runner.subprocess, "Popen") as start, patch.object(runner, "stop_process_tree", return_value=None) as stop:
            start.return_value.communicate.side_effect = subprocess.TimeoutExpired(["fixture"], 5)
            result = runner.run_deterministic(fixture_case(), ROOT, 5)
            stop.assert_called_once_with(start.return_value)
        self.assertEqual(result.status, "fail")
        self.assertIn("timed out", result.checks[0])

    @unittest.skipUnless(os.name == "posix", "POSIX process-group integration; Windows taskkill has a separate contract check")
    def test_timeout_stops_descendant_before_it_can_write(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            marker = Path(directory) / "late-write"
            child = f"import time;from pathlib import Path;time.sleep(0.6);Path({str(marker)!r}).write_text('late')"
            parent = f"import subprocess,sys,time;subprocess.Popen([sys.executable,'-c',{child!r}]);time.sleep(5)"
            result = runner.execute(fixture_case(), [sys.executable, "-c", parent], 0.15)
            self.assertEqual(result.status, "fail")
            time.sleep(0.7)
            self.assertFalse(marker.exists(), "a timed-out descendant continued writing")

    def test_windows_cleanup_targets_only_owned_pid_and_tree(self):
        from unittest.mock import Mock
        process = Mock(pid=12345)
        with patch.object(runner.os, "name", "nt"), patch.object(runner.subprocess, "run", return_value=subprocess.CompletedProcess([], 0)) as stop:
            self.assertIsNone(runner.stop_process_tree(process))
        self.assertEqual(stop.call_args.args[0], ["taskkill", "/PID", "12345", "/T", "/F"])
        self.assertEqual(stop.call_args.kwargs["timeout"], 5)


class FixtureContractChecks(unittest.TestCase):
    def payload(self):
        return {"skill_name": "example-skill", "evals": [fixture_case()]}

    def test_empty_suite_is_not_a_vacuous_pass(self):
        with self.assertRaisesRegex(ValueError, "at least one"):
            runner.validate_cases({"skill_name": "example-skill", "evals": []}, "example-skill")

    def test_duplicate_ids_are_rejected(self):
        payload = self.payload()
        payload["evals"].append(copy.deepcopy(payload["evals"][0]))
        with self.assertRaisesRegex(ValueError, "duplicate eval"):
            runner.validate_cases(payload, "example-skill")

    def test_skill_identity_and_boolean_ids_are_rejected(self):
        payload = self.payload()
        with self.assertRaisesRegex(ValueError, "skill_name"):
            runner.validate_cases(payload, "different-skill")
        payload["evals"][0]["id"] = True
        with self.assertRaisesRegex(ValueError, "positive integer"):
            runner.validate_cases(payload, "example-skill")

    def test_legacy_fixture_identity_comes_from_owning_directory(self):
        payload = self.payload()
        del payload["skill_name"]
        self.assertEqual(len(runner.validate_cases(payload, "example-skill")), 1)

    def test_missing_command_or_expectation_is_rejected(self):
        for key in ["deterministic_command", "expect"]:
            payload = self.payload()
            del payload["evals"][0][key]
            with self.subTest(key=key), self.assertRaises(ValueError):
                runner.validate_cases(payload, "example-skill")

    def test_unknown_assertion_key_cannot_be_silently_ignored(self):
        payload = self.payload()
        payload["evals"][0]["expect"]["json_equal"] = {"status": "pass"}
        with self.assertRaisesRegex(ValueError, "unsupported expectations"):
            runner.validate_cases(payload, "example-skill")

    def test_minimum_is_finite_numeric_not_boolean(self):
        for value in [True, "1", float("inf"), float("nan")]:
            payload = self.payload()
            payload["evals"][0]["expect"]["json_min"] = {"count": value}
            with self.subTest(value=value), self.assertRaisesRegex(ValueError, "finite numbers"):
                runner.validate_cases(payload, "example-skill")

    def test_prompt_only_fixture_requires_assertions_in_package_audit(self):
        payload = self.payload()
        del payload["evals"][0]["deterministic_command"]
        with self.assertRaisesRegex(ValueError, "prompt with assertions"):
            runner.validate_cases(payload, "example-skill", require_commands=False)
        payload["evals"][0]["assertions"] = ["Do not fabricate missing evidence"]
        self.assertEqual(len(runner.validate_cases(payload, "example-skill", require_commands=False)), 1)


class RunnerCommandChecks(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temp.cleanup)
        self.skill = Path(self.temp.name) / "example-skill"
        self.evals = self.skill / "evals"
        self.evals.mkdir(parents=True)
        self.write_cases([fixture_case()])
        self.baseline = {"skill_name": self.skill.name, "baselines": [{"eval_id": 1, "accepted_status": "pass"}]}
        (self.evals / "benchmark_baseline.json").write_text(json.dumps(self.baseline))

    def write_cases(self, cases):
        (self.evals / "evals.json").write_text(json.dumps({"skill_name": self.skill.name, "evals": cases}))

    def invoke(self, *args):
        output, error = io.StringIO(), io.StringIO()
        with patch.object(sys, "argv", ["run_evals.py", *args]), contextlib.redirect_stdout(output), contextlib.redirect_stderr(error):
            code = runner.main(self.skill)
        return code, output.getvalue(), error.getvalue()

    def test_success_is_labeled_fixture_only(self):
        code, output, _ = self.invoke("--all", "--dry-run", "--json")
        payload = json.loads(output)
        self.assertEqual(code, 0)
        self.assertEqual(payload["evidence_mode"], "deterministic-fixture")
        self.assertEqual(payload["behavior_status"], "not-evaluated")

    def test_invalid_fixture_does_not_execute_commands(self):
        self.write_cases([])
        with patch.object(runner, "execute") as run:
            code, _, error = self.invoke("--all")
        self.assertEqual(code, 2)
        self.assertIn("at least one", error)
        run.assert_not_called()

    def test_unknown_baseline_id_is_rejected_before_execution(self):
        self.baseline["baselines"][0]["eval_id"] = 99
        (self.evals / "benchmark_baseline.json").write_text(json.dumps(self.baseline))
        with patch.object(runner, "execute") as run:
            code, _, error = self.invoke("--all")
        self.assertEqual(code, 2)
        self.assertIn("unique known", error)
        run.assert_not_called()

    def test_missing_eval_id_is_an_explicit_error(self):
        code, _, error = self.invoke("--eval-id", "99")
        self.assertEqual(code, 2)
        self.assertIn("not found", error)

    def test_live_success_is_unreviewed_and_skips_fixture_comparison(self):
        transcript = '{"type":"turn.completed"}\n'
        before = (self.evals / "benchmark_baseline.json").read_bytes()
        with patch.object(runner, "execute", return_value=subprocess.CompletedProcess([], 0, transcript, "")):
            code, output, _ = self.invoke("--all", "--live-run", "--json")
        payload = json.loads(output)
        self.assertEqual(code, 3)
        self.assertEqual(payload["status"], "unreviewed")
        self.assertEqual(payload["regressions"], [])
        self.assertEqual(payload["behavior_status"], "not-evaluated")
        self.assertEqual((self.evals / "benchmark_baseline.json").read_bytes(), before)

    def test_empty_malformed_or_failed_live_trace_cannot_pass(self):
        for trace in ["", "not-json", "null", '{"type":"turn.started"}',
                      '{"type":"error"}\n{"type":"turn.completed"}']:
            with self.subTest(trace=trace), patch.object(runner, "execute", return_value=subprocess.CompletedProcess([], 0, trace, "")):
                code, output, _ = self.invoke("--all", "--live-run", "--json")
                self.assertEqual(code, 1)
                self.assertEqual(json.loads(output)["results"][0]["status"], "fail")

    def test_failed_live_rerun_does_not_reuse_previous_trace(self):
        artifacts = self.evals / "artifacts"
        artifacts.mkdir()
        trace = artifacts / "eval-1.jsonl"
        trace.write_text('{"type":"turn.completed"}')
        with patch.object(runner.subprocess, "Popen", side_effect=FileNotFoundError("codex unavailable")):
            code, _, _ = self.invoke("--all", "--live-run", "--json")
        self.assertEqual(code, 1)
        self.assertEqual(trace.read_text(), "")

    def test_unimplemented_live_mode_remains_disabled(self):
        with patch.object(sys, "argv", ["run_evals.py", "--all", "--live-run"]), contextlib.redirect_stderr(io.StringIO()), patch.object(runner, "execute") as run:
            self.assertEqual(runner.main(self.skill, allow_live=False), 2)
        run.assert_not_called()

    def test_missing_live_prompt_clears_previous_trace(self):
        artifacts = self.evals / "artifacts"
        artifacts.mkdir()
        trace = artifacts / "eval-1.jsonl"
        trace.write_text('{"type":"turn.completed"}')
        case = fixture_case()
        del case["prompt"]
        result = runner.run_live(case, self.skill, 1)
        self.assertEqual(result.status, "fail")
        self.assertEqual(trace.read_text(), "")

    def test_nonpositive_or_nonfinite_timeout_is_rejected(self):
        for value in ["0", "-1", "nan", "inf"]:
            with self.subTest(value=value), self.assertRaises(SystemExit) as raised:
                self.invoke("--all", "--timeout-seconds", value)
            self.assertEqual(raised.exception.code, 2)


if __name__ == "__main__":
    unittest.main()
