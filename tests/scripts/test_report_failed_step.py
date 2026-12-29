"""report-failed-step.py and the scripts/ci.sh run_step capture that calls it, on synthetic output."""
from __future__ import annotations

import importlib.util
import os
import re
import subprocess
import sys
import tempfile
import textwrap
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT = REPO_ROOT / "build/scripts/ci/report-failed-step.py"
SPEC = importlib.util.spec_from_file_location("report_failed_step", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)

SUMMARY_SPEC = importlib.util.spec_from_file_location(
    "summarize_ci_artifacts_for_failed_step", REPO_ROOT / "build/scripts/ci/summarize-ci-artifacts.py")
assert SUMMARY_SPEC and SUMMARY_SPEC.loader
SUMMARY = importlib.util.module_from_spec(SUMMARY_SPEC)
sys.modules[SUMMARY_SPEC.name] = SUMMARY
SUMMARY_SPEC.loader.exec_module(SUMMARY)

sys.path.insert(0, str(REPO_ROOT / "build/python/cli"))
from ci_triage import step_section  # noqa: E402

SECRET = "".join(("s3cret", "-Synthetic", "-Pw"))


def run(lines: list[str], *extra: str, step: str = "Enforce no-new-god-file ratchet") -> tuple[str, str]:
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
        log = Path(tmp) / "step.log"
        log.write_text("\n".join(lines) + "\n", encoding="utf-8")
        report = Path(tmp) / "out" / "failed-step.md"
        result = subprocess.run(
            [sys.executable, str(SCRIPT), "--lane", "verify-dotnet", "--step", step, "--exit-code", "1",
             "--log", str(log), "--report", str(report), *extra],
            capture_output=True, text=True, check=False)
        assert result.returncode == 0, result.stderr
        return result.stdout, report.read_text(encoding="utf-8")


class FindingTests(unittest.TestCase):
    def test_ratchet_finding_skips_the_advice_after_it(self) -> None:
        kind, lines = MODULE.finding([
            "File-size ratchet FAILED:",
            "- NEW god file: src/Ui/Extensions.cs has 2001 lines (> 2000). Split it.",
            "Baseline trend: 46 tracked file(s).",
            "TIGHT: 9 of 46 tracked file(s) are within 25 line(s) of their cap.",
            "- src/screens/data-screen.tsx: 2184/2184 (0 line(s) spare)",
        ])
        self.assertEqual("finding", kind)
        self.assertEqual(["File-size ratchet FAILED:",
                          "- NEW god file: src/Ui/Extensions.cs has 2001 lines (> 2000). Split it."], lines)

    def test_one_line_verdict_keeps_the_files_listed_above_it(self) -> None:
        _, lines = MODULE.finding([
            "> node scripts/workstation-governance.mjs && tsc --noEmit && vite build",
            "src/screens/a.tsx:57 bareMoneyFormatter: render amounts with FinancialValue.",
            "src/screens/b.tsx:68 bareMoneyFormatter: render amounts with FinancialValue.",
            '{"status":"failed","newViolations":2}',
        ])
        self.assertEqual(["src/screens/a.tsx:57 bareMoneyFormatter: render amounts with FinancialValue.",
                          "src/screens/b.tsx:68 bareMoneyFormatter: render amounts with FinancialValue.",
                          '{"status":"failed","newViolations":2}'], lines)

    def test_verdict_naming_a_file_needs_no_context(self) -> None:
        _, lines = MODULE.finding([
            "Bash: GNU bash 5.2; expected Bash for scripts/ci.sh",
            "  FAIL Python package PyYAML: expected 6.0.5 (build/scripts/ci/requirements.txt)",
        ])
        self.assertEqual(["  FAIL Python package PyYAML: expected 6.0.5 (build/scripts/ci/requirements.txt)"], lines)

    def test_vitest_failures_win_over_test_console_output(self) -> None:
        kind, lines = MODULE.finding(MODULE.read_lines_from_text("\n".join([
            "stderr | src/app.test.tsx > App > has no basic accessibility violations",
            "An update to AppRoot inside a test was not wrapped in act(...).",
            " ✓ src/a.test.ts (12 tests) 33ms",
            " FAIL  src/design-system/ratchets.test.ts > ratchets > lets no screen add raw tables",
            " FAIL  src/design-system/ratchets.test.ts > ratchets > lets no screen add raw tables",
            "[dashboard-test-runner] Invalid evidence: Browser report records a failure.",
        ])))
        self.assertEqual("tests", kind)
        self.assertEqual(["FAIL  src/design-system/ratchets.test.ts > ratchets > lets no screen add raw tables"], lines)

    # Shaped like run 51958363637's verify-browser log, where the message alone said
    # "expected [ …(2) ] to deeply equal []" and only the diff named the screen.
    RATCHET_FAILURE = (
        " FAIL  src/design-system/ratchets.test.ts > ratchets > lets no screen add raw tables",
        "AssertionError: Use DenseDataTable instead.: expected [ …(2) ] to deeply equal []",
        "",
        "- Expected",
        "+ Received",
        "",
        "- []",
        "+ [",
        '+   "rawScreenTables: src/screens/a-screen.tsx has 1 (baseline 0)",',
        '+   "rawScreenTextareas: src/screens/a-screen.tsx has 1 (baseline 0)",',
        "+ ]",
        "",
        " ❯ src/design-system/ratchets.test.ts:139:133",
        '    139|     expect(regressions, "Use DenseDataTable instead.").toEqual([]);',
    )

    def test_vitest_failure_shows_the_changed_lines_of_its_diff(self) -> None:
        kind, lines = MODULE.finding(MODULE.read_lines_from_text("\n".join(self.RATCHET_FAILURE)))
        self.assertEqual("tests", kind)
        self.assertEqual([
            "FAIL  src/design-system/ratchets.test.ts > ratchets > lets no screen add raw tables",
            '  +   "rawScreenTables: src/screens/a-screen.tsx has 1 (baseline 0)",',
            '  +   "rawScreenTextareas: src/screens/a-screen.tsx has 1 (baseline 0)",',
        ], lines)

    def test_object_diff_keeps_both_sides_and_skips_unchanged_lines(self) -> None:
        kind, lines = MODULE.finding([
            " FAIL  src/a.test.tsx > Panel > reports the inputs",
            "AssertionError: expected last \"vi.fn()\" call to have been called with [ { …(3) } ]",
            "- Expected",
            "+ Received",
            "",
            "  Object {",
            '-   "rate": "0.05",',
            '+   "rate": null,',
            '    "term": 12,',
            "  }",
            "",
            "Number of calls: 1",
        ])
        self.assertEqual(["FAIL  src/a.test.tsx > Panel > reports the inputs",
                          '  -   "rate": "0.05",', '  +   "rate": null,'], lines)

    def test_every_failed_test_is_named_before_any_diff_line(self) -> None:
        log = []
        for n in range(7):
            log += [line.replace("raw tables", f"raw tables {n}") for line in self.RATCHET_FAILURE]
        _, lines = MODULE.finding(MODULE.read_lines_from_text("\n".join(log)))
        names = [line for line in lines if line.startswith("FAIL")]
        self.assertEqual(7, len(names))
        # Eight lines in all: seven names, and the first test's first diff line in the room left.
        self.assertEqual(8, len(lines))
        self.assertEqual('  +   "rawScreenTables: src/screens/a-screen.tsx has 1 (baseline 0)",', lines[1])

    def test_a_diff_is_never_taken_from_the_next_failed_test(self) -> None:
        _, lines = MODULE.finding([
            " FAIL  src/a.test.ts > first > throws",
            "Error: boom",
            *self.RATCHET_FAILURE,
        ])
        self.assertEqual("FAIL  src/a.test.ts > first > throws", lines[0])
        self.assertTrue(lines[1].startswith("FAIL  src/design-system/ratchets.test.ts"))
        self.assertEqual(4, len(lines))

    def test_compile_errors_are_named_once(self) -> None:
        error = "/w/src/A.cs(3,5): error CS0246: The type or namespace name 'Scope' could not be found [/w/src/A.csproj]"
        kind, lines = MODULE.finding([error, "Build FAILED.", error])
        self.assertEqual("compile", kind)
        self.assertEqual(1, len(lines))
        self.assertIn("error CS0246", lines[0])

    def test_workflow_commands_in_the_output_are_dropped(self) -> None:
        lines = MODULE.read_lines_from_text("::group::inner\n::error::from the step\nFAILED: one check\n")
        self.assertEqual(["FAILED: one check"], lines)


class OutputTests(unittest.TestCase):
    def test_annotation_and_report_name_the_step_and_finding(self) -> None:
        stdout, report = run(["File-size ratchet FAILED:", "- NEW god file: src/A.cs has 2001 lines."],
                             "--annotate")
        self.assertEqual(
            "::error title=verify-dotnet%3A Enforce no-new-god-file ratchet failed (exit 1)::"
            "File-size ratchet FAILED:%0A- NEW god file: src/A.cs has 2001 lines.\n", stdout)
        self.assertIn("`Enforce no-new-god-file ratchet` exited 1.", report)
        self.assertIn("- NEW god file: src/A.cs has 2001 lines.", report)

    def test_without_annotate_nothing_is_printed(self) -> None:
        stdout, report = run(["error: one check failed"])
        self.assertEqual("", stdout)
        self.assertIn("error: one check failed", report)

    def test_message_cannot_start_another_workflow_command(self) -> None:
        stdout, _ = run(["check failed: 100% wrong", "  ::warning::injected"], "--annotate")
        self.assertEqual(1, len(stdout.splitlines()))
        self.assertIn("100%25 wrong", stdout)

    def test_credentials_are_redacted(self) -> None:
        stdout, report = run([f"connection failed: Host=db;Password={SECRET};Database=x"], "--annotate")
        self.assertNotIn(SECRET, stdout)
        self.assertNotIn(SECRET, report)
        self.assertIn("[redacted]", stdout)

    def test_report_fences_cannot_be_closed_by_the_output(self) -> None:
        _, report = run(["check failed:", "- ```injected", "- second"])
        self.assertEqual(2, report.count("```"))

    def test_missing_or_empty_output_still_exits_zero(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            report = Path(tmp) / "failed-step.md"
            result = subprocess.run(
                [sys.executable, str(SCRIPT), "--lane", "verify-docs", "--step", "S", "--exit-code", "2",
                 "--log", str(Path(tmp) / "absent.log"), "--report", str(report), "--annotate"],
                capture_output=True, text=True, check=False)
            self.assertEqual(0, result.returncode)
            self.assertIn("printed nothing", result.stdout)
            self.assertIn("printed nothing", report.read_text(encoding="utf-8"))

    def test_only_the_end_of_a_large_log_is_read(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            log = Path(tmp) / "step.log"
            log.write_text("early failure: not shown\n" + "x\n" * (MODULE.MAX_LOG_BYTES // 2 + 10)
                           + "late failure: shown\n", encoding="utf-8")
            lines = MODULE.read_lines(log)
        self.assertNotIn("early failure: not shown", lines)
        self.assertEqual("late failure: shown", lines[-1])


class LaneSummaryTests(unittest.TestCase):
    def test_failed_lane_summary_includes_the_report(self) -> None:
        summary = SUMMARY.build_summary(
            lane="verify-dotnet", exit_code=1, steps=[SUMMARY.StepResult("Restore", 1, 3)],
            dotnet_totals=[], failed_dotnet=[], known_findings=[], interesting_lines=[],
            failed_step_report="#### What the failed step reported\n\nbody\n")
        self.assertIn("#### What the failed step reported", summary)

    def test_passing_lane_summary_ignores_a_stale_report(self) -> None:
        summary = SUMMARY.build_summary(
            lane="verify-dotnet", exit_code=0, steps=[], dotnet_totals=[], failed_dotnet=[],
            known_findings=[], interesting_lines=[], failed_step_report="#### What the failed step reported\n")
        self.assertNotIn("What the failed step reported", summary)


def run_step_harness() -> str:
    """scripts/ci.sh's capture block, run_step and the overlap helpers, unchanged, with the lane's variables stubbed."""
    text = (REPO_ROOT / "scripts/ci.sh").read_text(encoding="utf-8")
    match = re.search(r'^ci_step_log=""\n.*?^run_step\(\) \{\n.*?^finish_overlap\(\) \{\n.*?^\}\n', text, re.S | re.M)
    assert match, "scripts/ci.sh no longer defines the step capture block, run_step and finish_overlap in order"
    return match.group(0)


@unittest.skipIf(os.name == "nt", "scripts/ci.sh runs under bash on Linux and macOS runners")
class RunStepCaptureTests(unittest.TestCase):
    def harness(self, tmp: Path, *, actions: bool, command: str = "", body: str | None = None,
                overlap: bool = False) -> subprocess.CompletedProcess[str]:
        script = textwrap.dedent(f"""\
            set -Eeuo pipefail
            selected_lane=verify-docs
            python_cmd={sys.executable!s}
            ci_summary_dir={tmp / "summary"}
            ci_steps_tsv={tmp / "steps.tsv"}
            mkdir -p "$ci_summary_dir"
            """) + run_step_harness() + (body or textwrap.dedent(f"""\
            status=0
            run_step "Synthetic step" bash -c {command!r} || status=$?
            echo "status=$status"
            """))
        env = {**os.environ, "RUNNER_TEMP": str(tmp)}
        env.pop("GITHUB_ACTIONS", None)
        env.pop("MERIDIAN_CI_OVERLAP_STATIC", None)
        if overlap:
            env["MERIDIAN_CI_OVERLAP_STATIC"] = "1"
        if actions:
            env["GITHUB_ACTIONS"] = "true"
        return subprocess.run(["bash", "-c", script], cwd=REPO_ROOT, env=env, capture_output=True,
                              text=True, check=False)

    def test_failed_step_in_actions_is_annotated_and_keeps_its_exit_code(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            result = self.harness(root, actions=True,
                                  command='echo "check FAILED:"; echo "- src/a.cs is wrong" >&2; exit 7')
            self.assertIn("status=7", result.stdout)
            self.assertIn("::error title=verify-docs%3A Synthetic step failed (exit 7)::check FAILED:%0A- src/a.cs is wrong",
                          result.stdout)
            self.assertIn("Synthetic step\t7\t", (root / "steps.tsv").read_text(encoding="utf-8"))
            self.assertIn("- src/a.cs is wrong", (root / "summary/failed-step.md").read_text(encoding="utf-8"))
            self.assertEqual(list(root.glob("meridian-ci-*")), [])

    def test_passing_step_in_actions_leaves_no_report_or_log(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            result = self.harness(root, actions=True, command='echo fine')
            self.assertIn("status=0", result.stdout)
            self.assertNotIn("::error", result.stdout)
            self.assertFalse((root / "summary/failed-step.md").exists())
            self.assertEqual(list(root.glob("meridian-ci-*")), [])

    def test_nested_ci_run_cannot_delete_the_running_steps_capture(self) -> None:
        # A script test that runs scripts/ci.sh inherits RUNNER_TEMP. Its run_step used to remove
        # the same fixed-name capture file mid-step, and the failure was reported as "printed nothing".
        nested = ('echo "check FAILED:"; echo "- src/a.cs is wrong"; '
                  'bash -c "$NESTED_HARNESS"; exit 7')
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            inner = textwrap.dedent(f"""\
                set -Eeuo pipefail
                selected_lane=verify-docs
                python_cmd={sys.executable!s}
                ci_summary_dir={root / "inner-summary"}
                ci_steps_tsv={root / "inner-steps.tsv"}
                mkdir -p "$ci_summary_dir"
                """) + run_step_harness() + 'run_step "Inner step" echo inner\n'
            os.environ["NESTED_HARNESS"] = inner
            try:
                result = self.harness(root, actions=True, command=nested)
            finally:
                os.environ.pop("NESTED_HARNESS", None)
            self.assertIn("status=7", result.stdout, result.stderr)
            self.assertIn("::error title=verify-docs%3A Synthetic step failed (exit 7)::check FAILED:%0A- src/a.cs is wrong",
                          result.stdout)
            self.assertNotIn("printed nothing", result.stdout)
            self.assertEqual(list(root.glob("meridian-ci-*")), [])

    def test_local_runs_do_not_capture_or_annotate(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            result = self.harness(root, actions=False, command='echo "check FAILED:" >&2; exit 4')
            self.assertIn("status=4", result.stdout)
            self.assertIn("check FAILED:", result.stderr)
            self.assertNotIn("::error", result.stdout)
            self.assertFalse((root / "summary/failed-step.md").exists())

    # Each step waits for the other's marker, so both can only pass while running together.
    MEETING = textwrap.dedent("""\
        begin_overlap
        run_step "One" bash -c 'touch "$RUNNER_TEMP/one"; for i in {1..100}; do [ -e "$RUNNER_TEMP/two" ] && echo met-two && exit 0; sleep 0.1; done; exit 1'
        run_step "Two" bash -c 'touch "$RUNNER_TEMP/two"; for i in {1..100}; do [ -e "$RUNNER_TEMP/one" ] && echo met-one && exit 0; sleep 0.1; done; exit 1'
        status=0; finish_overlap || status=$?
        echo "status=$status"
        run_step "After" echo later
        """)

    def test_overlapped_steps_run_together_and_replay_in_order(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            result = self.harness(root, actions=True, body=self.MEETING, overlap=True)
            self.assertIn("status=0", result.stdout, result.stderr)
            positions = [result.stdout.index(text) for text in (
                "::group::One", "met-two", "::group::Two", "met-one", "status=0", "::group::After", "later")]
            self.assertEqual(positions, sorted(positions))
            rows = [line.split("\t")[:2] for line in (root / "steps.tsv").read_text(encoding="utf-8").splitlines()]
            self.assertEqual(rows, [["One", "0"], ["Two", "0"], ["After", "0"]])

    def test_every_overlapped_failure_is_reported_and_none_can_pass(self) -> None:
        body = textwrap.dedent("""\
            begin_overlap
            run_step "Good" echo fine
            run_step "Bad" bash -c 'echo "check FAILED:"; echo "- src/a.ts is wrong"; exit 7'
            run_step "Killed" bash -c 'kill -9 $PPID; sleep 5'
            run_step "Worse" bash -c 'echo "check FAILED:"; echo "- src/b.ts is wrong"; exit 3'
            finish_overlap
            echo "not reached"
            """)
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            result = self.harness(root, actions=True, body=body, overlap=True)
            self.assertEqual(result.returncode, 7, result.stdout + result.stderr)
            self.assertNotIn("not reached", result.stdout)
            rows = [line.split("\t")[:2] for line in (root / "steps.tsv").read_text(encoding="utf-8").splitlines()]
            self.assertEqual(rows, [["Good", "0"], ["Bad", "7"], ["Killed", "1"], ["Worse", "3"]])
            # The log a developer downloads names the same outcomes.
            github_log = result.stdout.replace("::group::", "##[group]").replace("::endgroup::", "##[endgroup]")
            for name, code in rows:
                section = step_section(github_log, name, {row[0] for row in rows}, failed_only=True)
                self.assertEqual(bool(section), code != "0", (name, section))
            report = (root / "summary/failed-step.md").read_text(encoding="utf-8")
            for name in ("a", "b"):
                self.assertIn(f"- src/{name}.ts is wrong", report)
                self.assertRegex(result.stdout, rf"::error title=[^\n]*src/{name}\.ts is wrong")

    def test_without_the_opt_in_steps_run_one_at_a_time_and_stop_at_the_first_failure(self) -> None:
        body = textwrap.dedent("""\
            begin_overlap
            run_step "Bad" bash -c 'exit 7'
            run_step "Never" echo unreachable
            finish_overlap
            """)
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            result = self.harness(Path(tmp), actions=False, body=body)
            self.assertEqual(result.returncode, 7)
            self.assertNotIn("unreachable", result.stdout)


if __name__ == "__main__":
    unittest.main()
