"""Diagnostics and cross-run comparison behind `buildctl ci-failures`, on synthetic job logs."""
from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "build/python/cli"))

import ci_failures as ci  # noqa: E402
import ci_steps  # noqa: E402
import ci_triage as triage  # noqa: E402

ROOT = "/home/runner/work/Meridian-main/Meridian-main/"
SECRET = "".join(("s3cret", "-Synthetic", "-Pw"))
SIZE_STEP = "Enforce no-new-god-file ratchet"
STALE_STEP = ci.STALE_STEP


def log(*lines: str) -> str:
    return "\n".join(f"2026-12-23T15:58:{index % 60:02d}.0000000Z {line}" for index, line in enumerate(lines))


def size_log(file: str = "src/Ledger/Posting.cs", lines: int = 2001, *, before: tuple[str, ...] = ()) -> str:
    return log(*before, f"##[group]{SIZE_STEP}", "File-size ratchet FAILED:",
               f"- NEW god file: {file} has {lines} lines (> 2000).",
               "Baseline trend: 46 tracked file(s).", "TIGHT: 1 of 46 tracked file(s) are near their cap.",
               "- src/Unrelated.cs: 2184/2184 (0 line(s) spare)",
               "##[endgroup]", "##[error]Process completed with exit code 1.", "##[group]Run set -euo pipefail",
               "- roster entry 'core' did not run")


COMPILE_LINE = (f"{ROOT}src/Meridian.Strategies/Promotion.cs(40,44): error CS0246: The type or namespace name "
                "'RunScope' could not be found")


class StepsTests(unittest.TestCase):
    def test_reads_commands_from_the_real_ci_script(self):
        steps = ci_steps.ci_steps(REPO_ROOT)
        self.assertEqual(steps[SIZE_STEP], ["python3", "build/scripts/ci/check-file-size.py"])
        self.assertIn(STALE_STEP, steps)
        self.assertIsNone(steps["Build web workstation .NET lane"], "needs a CI-only variable")

    def test_source_checks_exist_and_exclude_those_needing_built_output(self):
        checks = ci_steps.check_scripts(REPO_ROOT)
        self.assertGreaterEqual(len(checks), 10)
        self.assertFalse(ci_steps.NEEDS_BUILD_OUTPUT & set(checks))
        for argv in checks.values():
            self.assertTrue((REPO_ROOT / argv[1]).is_file(), argv)

    def test_continuations_inline_interpreter_and_operators(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            script = Path(tmp) / "scripts/ci.sh"
            script.parent.mkdir()
            script.write_text('run_step() {\n  :\n}\n  run_step "A" \\\n    "$python_cmd" a.py \\\n    --summary\n'
                              '  run_step "B" bash -c \'"$0" b.py && "$0" c.py\' "$python_cmd"\n'
                              '  run_step "C" tool "$SOMETHING"\n  run_step "D" tool || true\n', encoding="utf-8")
            steps = ci_steps.ci_steps(Path(tmp))
        self.assertEqual(steps["A"], ["python3", "a.py", "--summary"])
        self.assertEqual(steps["B"], ["bash", "-c", '"$0" b.py && "$0" c.py', "python3"])
        self.assertIsNone(steps["C"])
        self.assertIsNone(steps["D"])


class DiagnosticTests(unittest.TestCase):
    def test_finding_stops_before_advice_and_later_steps(self):
        found = triage.diagnose(triage.step_section(size_log(), SIZE_STEP))
        self.assertEqual(found["lines"], ["File-size ratchet FAILED:",
                                          "- NEW god file: src/Ledger/Posting.cs has 2001 lines (> 2000)."])

    def test_compile_errors_are_deduplicated_and_keep_the_project(self):
        project = f" [{ROOT}src/Meridian.Strategies/Meridian.Strategies.csproj]"
        found = triage.diagnose([f"##[error]{COMPILE_LINE}", COMPILE_LINE + project, COMPILE_LINE + project])
        self.assertEqual(found["kind"], "compile")
        self.assertEqual(len(found["errors"]), 1)
        self.assertTrue(found["errors"][0]["project"].endswith("Meridian.Strategies.csproj"))

    def test_success_and_warning_lines_are_not_findings(self):
        self.assertEqual(triage.finding_lines(["Status doc staleness check passed.", "stale-warning: repo: old",
                                               "ran 3 tests, failures=0, errors=0", "warning: missing optional tool"]), [])

    def test_unittest_failures_are_named(self):
        lines = ["Finished script module: test_x: failed", "FAIL: test_a (test_x.XTests.test_a)", "Traceback",
                 "AssertionError: 1 != 2"]
        self.assertEqual(triage.finding_lines(lines), ["FAIL: test_a (test_x.XTests.test_a)", "AssertionError: 1 != 2"])

    def test_step_without_a_named_group_uses_its_time_window(self):
        section = triage.window_section(log("before", "inside", "after"), "2026-12-23T15:58:01Z", "2026-12-23T15:58:01Z")
        self.assertEqual(section, ["inside"])

    def test_a_step_that_passed_is_not_a_failure(self):
        text = log(f"##[group]{SIZE_STEP}", "ok", "##[endgroup]", "##[group]Next check", "Next check FAILED:",
                   "##[error]Process completed with exit code 1.")
        known = {SIZE_STEP, "Next check"}
        self.assertEqual(triage.step_section(text, SIZE_STEP, known), ["ok"])
        self.assertEqual(triage.step_section(text, SIZE_STEP, known, failed_only=True), [])

    def test_overlapped_steps_are_judged_by_their_own_exit_code(self):
        text = log("##[group]Build", "src/a.ts is wrong", "Overlapped step finished with exit code 1.", "##[endgroup]",
                   "##[group]Lint", "clean", "Overlapped step finished with exit code 0.", "##[endgroup]",
                   "##[error]Process completed with exit code 1.")
        known = {"Build", "Lint"}
        self.assertEqual(triage.step_section(text, "Build", known, failed_only=True), ["src/a.ts is wrong"])
        self.assertEqual(triage.step_section(text, "Lint", known), ["clean"])
        self.assertEqual(triage.step_section(text, "Lint", known, failed_only=True), [])


class ComparisonTests(unittest.TestCase):
    TEST = {"kind": "dotnet", "className": "Ledger.AccrualTests", "method": "Accrues", "testName": "Ledger.AccrualTests.Accrues",
            "message": "Expected 416.67M, but found 416.66M."}

    def test_same_test_needs_the_same_message(self):
        same = log("[s]   Failed Ledger.AccrualTests.Accrues [1 s]", "[s]   Error Message:", "[s]    Expected 416.67M, but found 416.66M.")
        other = log("[s]   Failed Ledger.AccrualTests.Accrues [1 s]", "[s]   Error Message:", "[s]    Timed out.")
        longer_name = log("[s]   Failed Ledger.AccrualTests.AccruesDaily [1 s]")
        self.assertEqual(triage.compare_test(same, self.TEST), "same")
        self.assertEqual(triage.compare_test(other, self.TEST), "different")
        self.assertIsNone(triage.compare_test(longer_name, self.TEST))

    def test_ratchet_that_names_no_file_is_never_called_shared(self):
        test = {"kind": "browser", "file": "src/ds/ratchets.test.ts", "title": "adds none",
                "testName": "ratchets adds none", "message": "AssertionError: expected [ Array(1) ] to equal []"}
        text = log(" FAIL  src/ds/ratchets.test.ts > ratchets > adds none", "AssertionError: expected [ Array(1) ] to equal []")
        self.assertEqual(triage.compare_test(text, test), "different")

    def test_ratchet_findings_match_by_file_not_count(self):
        own = triage.diagnose(triage.step_section(size_log(), SIZE_STEP))
        def other(**kw):
            return triage.diagnose(triage.step_section(size_log(**kw), SIZE_STEP))
        self.assertEqual(triage.compare_step(own, other(lines=2005)), "same")
        self.assertEqual(triage.compare_step(own, other(file="src/Other/File.cs")), "different")
        self.assertIsNone(triage.compare_step(own, None))

    def test_partly_shared_findings_are_not_the_same_failure(self):
        own = {"kind": "finding", "lines": ["FAILED:", "- src/A.cs is too long", "- src/Mine.cs is too long"]}
        self.assertEqual(triage.compare_step(own, {"kind": "finding", "lines": ["FAILED:", "- src/A.cs is too long"]}), "different")
        self.assertEqual(triage.compare_step({**own, "lines": own["lines"][:2]}, own), "same")

    def test_control_characters_cannot_disguise_a_log_line(self):
        text = "a\x1b]0;title\x07b\rc\x08d\x9b2Je\u202ef\x1b[31mg\tz"
        self.assertEqual(triage.printable(text), "abcd2Jefg\tz")
        self.assertEqual(ci.redact("x\r\x1b]0;t\x07y\nz", {}), "xy\nz")

    def test_a_forks_main_is_not_this_repositorys_main(self):
        fork = {"id": 2, "head_branch": "main", "event": "pull_request", "created_at": "2026-12-23T00:00:00Z"}
        near = {"id": 3, "head_branch": "claude/b", "created_at": "2026-12-23T01:00:00Z"}
        own = {"id": 9, "headBranch": "claude/mine", "createdAt": "2026-12-23T01:00:00Z"}
        self.assertEqual([r["id"] for r in triage.candidate_runs([fork, near], own, 5)], [3, 2])
        self.assertNotEqual(triage.branch_label(fork), "main")

    def test_verdicts(self):
        main = {"conclusion": "success", "createdAt": "2026-12-24T00:00:00Z"}
        on_main = [{"branch": "main", "createdAt": "2026-12-23T00:00:00Z"}]
        self.assertEqual(triage.verdict(on_main, main, "claude/x"), "main-recovered")
        self.assertEqual(triage.verdict(on_main, {**main, "conclusion": "failure"}, "claude/x"), "seen-on-main")
        self.assertEqual(triage.verdict([{"branch": "b", "createdAt": ""}], main, "claude/x"), "seen-on-other-branches")
        self.assertEqual(triage.verdict([], main, "claude/x", 2), "same-check-other-cause")
        self.assertEqual(triage.verdict([], main, "claude/x"), "only-here")

    def test_candidates_put_main_first_and_take_one_run_per_branch(self):
        def run(number, branch, day):
            return {"id": number, "head_branch": branch, "created_at": f"2026-12-{day:02d}T00:00:00Z"}
        runs = [run(1, "claude/a", 23), run(2, "claude/a", 22), run(3, "main", 21), run(4, "claude/mine", 23),
                run(5, "claude/old", 1), run(6, "claude/b", 22)]
        own = {"id": 9, "headBranch": "claude/mine", "createdAt": "2026-12-23T01:00:00Z"}
        self.assertEqual([r["id"] for r in triage.candidate_runs(runs, own, 10)], [3, 1, 6])
        self.assertEqual(len(triage.candidate_runs(runs, own, 2)), 2)


class FakeClient:
    """GET-only client with one own run (10), a red main run (11) and another branch (12)."""

    repo = "synthetic/meridian"

    def __init__(self, logs: dict[int, str], main_now: str = "success"):
        self.logs, self.main_now, self.log_requests = logs, main_now, []

    def get(self, path: str):
        if "status=failure" in path:
            return {"workflow_runs": [
                {"id": 10, "head_branch": "claude/mine", "created_at": "2026-12-23T12:00:00Z"},
                {"id": 11, "head_branch": "main", "created_at": "2026-12-23T11:00:00Z"},
                {"id": 12, "head_branch": "claude/other", "created_at": "2026-12-23T13:00:00Z"}]}
        if "branch=main" in path:
            return {"workflow_runs": [{"id": 90, "head_branch": "main", "conclusion": "cancelled", "head_sha": "c" * 40, "created_at": "2026-12-24T02:00:00Z"},
                                      {"id": 91, "head_branch": "main", "conclusion": self.main_now, "head_sha": "a" * 40, "created_at": "2026-12-24T01:00:00Z"}]}
        if "/jobs?" in path:
            return {"jobs": [job(int(path.split("/runs/")[1].split("/")[0]))]}
        raise AssertionError(path)

    def job_log(self, job_id: int) -> str:
        self.log_requests.append(job_id)
        if job_id not in self.logs:
            raise ci.GitHubUnavailable("synthetic: log expired")
        return self.logs[job_id]


def job(run_id: int) -> dict:
    return {"id": run_id * 10, "name": "verify-dotnet", "conclusion": "failure", "steps": [
        {"name": "Run .NET lane", "conclusion": "failure"}, {"name": "Require the complete roster", "conclusion": "failure"}]}


class ExplainAndCompareTests(unittest.TestCase):
    RUN = {"id": 10, "headBranch": "claude/mine", "headSha": "b" * 40, "createdAt": "2026-12-23T12:00:00Z", "status": "completed"}

    def setUp(self):
        temporary = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        (self.root / "scripts").mkdir()
        (self.root / "scripts/ci.sh").write_text(f'run_step "{SIZE_STEP}" \\\n  "$python_cmd" build/scripts/ci/check-file-size.py\n',
                                                 encoding="utf-8")

    def report(self, client: FakeClient, step: str = SIZE_STEP) -> dict:
        evidence = ci._empty_evidence()
        evidence["steps"] = [{"lane": "verify-dotnet", "name": step, "exitCode": "1"}]
        report = ci.analyse(evidence, self.root, run=self.RUN, jobs=[job(10)], fresh=True)
        ci.explain_steps(report, client, self.root, [job(10)], self.root / "artifacts/ci-failures/10")
        return report

    def test_step_shows_its_finding_and_the_command_ci_ran(self):
        report = self.report(FakeClient({100: size_log()}))
        step, follow_on = report["steps"]
        self.assertIn("- NEW god file: src/Ledger/Posting.cs has 2001 lines (> 2000).", step["diagnostic"]["lines"])
        self.assertEqual(step["commands"], ["python3 build/scripts/ci/check-file-size.py"])
        self.assertTrue(follow_on["followOn"])
        self.assertNotIn("diagnostic", follow_on)

    def test_compile_error_names_the_project_to_build(self):
        project = self.root / "src/Meridian.Strategies/Meridian.Strategies.csproj"
        project.parent.mkdir(parents=True)
        project.write_text("<Project />", encoding="utf-8")
        step_name = "Build web workstation .NET lane"
        text = log(f"##[group]{step_name}", f"{COMPILE_LINE} [{ROOT}src/Meridian.Strategies/Meridian.Strategies.csproj]",
                   "##[error]Process completed with exit code 1.")
        step = self.report(FakeClient({100: text}), step_name)["steps"][0]
        self.assertTrue(step["diagnostic"]["lines"][0].startswith("src/Meridian.Strategies/Promotion.cs(40): error CS0246"))
        self.assertIn("build --project src/Meridian.Strategies/Meridian.Strategies.csproj", step["commands"][0])

    def test_logs_are_cached_redacted(self):
        """Fixture G: neither the report nor the retained log discloses a credential."""
        client = FakeClient({100: size_log(before=(f"Host=db.internal;Password={SECRET};",))})
        self.report(client)
        self.report(client)
        self.assertEqual(client.log_requests, [100], "a finished job's log is read once")
        retained = (self.root / "artifacts/ci-failures/10/job-100.log").read_text(encoding="utf-8")
        self.assertNotIn(SECRET, retained)
        self.assertIn("[redacted]", retained)

    def test_unavailable_log_is_a_warning_not_a_clean_result(self):
        report = self.report(FakeClient({}))
        self.assertEqual(report["status"], "failed")
        self.assertTrue(any("log expired" in w for w in report["warnings"]))

    def compare(self, main_now: str, main_log: str, other_log: str) -> tuple[dict, str]:
        client = FakeClient({100: size_log(), 110: main_log, 120: other_log}, main_now)
        report = self.report(client)
        report["comparison"] = ci.compare_runs(report, client, self.root, 12)
        return report["comparison"]["rows"][0], "\n".join(ci.render(report))

    def test_break_inherited_from_main_says_to_merge_once_main_is_green(self):
        row, text = self.compare("success", size_log(lines=2003), size_log(file="src/Else.cs"))
        self.assertEqual(row["verdict"], "main-recovered")
        self.assertEqual([m["branch"] for m in row["matches"]], ["main"])
        self.assertEqual(row["sameCheckOtherCause"], 1)
        self.assertIn("Merge current origin/main, then rerun.", text)
        self.assertIn("aaaaaaaaaaaa", text, "a cancelled main run says nothing about main")

    def test_break_still_on_main_points_to_an_existing_fix(self):
        row, text = self.compare("failure", size_log(), size_log())
        self.assertEqual(row["verdict"], "seen-on-main")
        self.assertIn("--find-prs", text)

    def test_other_causes_stay_with_this_branch(self):
        row, _ = self.compare("success", size_log(file="src/Else.cs"), size_log(file="src/Else2.cs"))
        self.assertEqual(row["verdict"], "same-check-other-cause")

    def test_untested_merges_on_main_stop_the_tool_from_blaming_the_branch(self):
        # FakeClient's newest main run is cancelled, so the merge it would have judged is still untested.
        clean = log(f"##[group]{SIZE_STEP}", "ok", "##[endgroup]")
        row, text = self.compare("success", clean, clean)
        self.assertEqual(row["verdict"], "only-here")
        self.assertIn("1 newer main run(s) have no result yet", text)
        self.assertIn("reproduce it on origin/main first", text)
        self.assertNotIn("Treat it as this branch's failure", text)

    def test_unreadable_logs_do_not_blame_the_branch(self):
        client = FakeClient({100: size_log(), 110: size_log(file="src/Else.cs")})  # run 12's log is gone
        report = self.report(client)
        report["comparison"] = ci.compare_runs(report, client, self.root, 12)
        self.assertEqual(report["comparison"]["rows"][0]["verdict"], "not-compared")
        self.assertIn("says nothing either way", "\n".join(ci.render(report)))
        self.assertTrue(any("log expired" in w for w in report["warnings"]))

    def test_stale_files_are_named_from_the_artifact(self):
        evidence = ci._empty_evidence()
        ci._add_member(evidence, "stale-patch", "generated-repair.patch",
                       b"diff --git a/docs/generated/a.md b/docs/generated/a.md\n--- a/x\n+++ b/x\n", {})
        evidence["steps"] = [{"lane": "verify-docs", "name": STALE_STEP, "exitCode": "1"}]
        step = ci.analyse(evidence, self.root, run=self.RUN, jobs=[], fresh=True)["steps"][0]
        self.assertEqual(step["diagnostic"]["lines"][1], "- docs/generated/a.md")
        self.assertIn("regen --fix", step["commands"][0])
        self.assertEqual(step["_stale"], ["docs/generated/a.md"])

    def test_offline_build_log_supplies_compile_errors(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            for name, content in (("build-logs/web-workstation-build.log", COMPILE_LINE + "\n"),
                                  ("ci-summary/verify-dotnet/steps.tsv", "Build web workstation .NET lane\t1\t9\n")):
                path = Path(tmp) / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(content, encoding="utf-8")
            report = ci.analyse(ci.collect_dir(Path(tmp)), self.root, fresh=True)
        self.assertIn("error CS0246", report["steps"][0]["diagnostic"]["lines"][0])

    def test_slow_downloads_are_reported_not_raised(self):
        client = ci.GitHub.__new__(ci.GitHub)
        client.repo, client._overlap = "synthetic/meridian", mock.Mock(_redact=lambda text: text)
        client._source = mock.Mock(gh="gh-fake", token=None)
        with mock.patch.object(ci.subprocess, "run", side_effect=ci.subprocess.TimeoutExpired("gh", 1)):
            with self.assertRaises(ci.GitHubUnavailable):
                client.job_log(5)
            with self.assertRaises(ci.GitHubUnavailable):
                client.download(5, self.root / "a.zip")
        self.assertFalse((self.root / "a.zip").exists())

    def test_token_is_not_forwarded_to_the_log_host(self):
        client = ci.GitHub.__new__(ci.GitHub)
        client.repo, client._overlap = "synthetic/meridian", mock.Mock(_redact=lambda text: text)
        client._source = mock.Mock(gh=None, token="synthetic-token")
        seen = {}

        def fake_open(request, timeout):
            seen["redirected"], seen["first"] = dict(request.headers), dict(request.unredirected_hdrs)
            raise ci.urllib.error.URLError("stop")

        with mock.patch.object(ci.urllib.request, "urlopen", side_effect=fake_open), self.assertRaises(ci.GitHubUnavailable):
            client.job_log(5)
        self.assertNotIn("Authorization", seen["redirected"])
        self.assertIn("Authorization", seen["first"])


if __name__ == "__main__":
    unittest.main()
