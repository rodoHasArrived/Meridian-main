"""buildctl ci-failures: failing tests from Meridian CI evidence and focused local reruns.

Every case uses synthetic TRX, Vitest and summary files, temporary repositories and a fake GitHub
client, so nothing here calls the network or depends on a real CI run.
"""

from __future__ import annotations

import argparse
import contextlib
import importlib.util
import io
import json
import os
import subprocess
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parents[2]
CLI = REPO_ROOT / "build/python/cli"
sys.path.insert(0, str(CLI))


def _load(name: str, file: str):
    spec = importlib.util.spec_from_file_location(name, CLI / file)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


ci = _load("ci_failures_under_test", "ci_failures.py")

RUNNER = "/home/runner/work/Meridian-main/Meridian-main"
# Built at runtime so secret scanners do not mistake the fixture for a credential.
SECRET_PASSWORD = "".join(("s3cret", "-Synthetic", "-Pw"))
SECRET_TOKEN = "ghp_" + "A1b2C3d4E5f6G7h8I9j0"


def trx(results: list[tuple[str, str, str, str, str]], assembly: str = "Synthetic.Ledger.Tests") -> bytes:
    """results: (class, method, outcome, message, stack)."""
    definitions, rows = [], []
    for index, (class_name, method, outcome, message, stack) in enumerate(results):
        test_id = f"id-{index}"
        definitions.append(
            f'<UnitTest name="{method}" id="{test_id}"><TestMethod codeBase="{RUNNER}/tests/{assembly}/bin/Release/'
            f'net10.0/{assembly}.dll" className="{class_name}" name="{method}" /></UnitTest>')
        output = (f"<Output><ErrorInfo><Message>{message}</Message><StackTrace>{stack}</StackTrace></ErrorInfo></Output>"
                  if outcome == "Failed" else "")
        rows.append(f'<UnitTestResult testId="{test_id}" testName="{class_name}.{method}" outcome="{outcome}">'
                    f"{output}</UnitTestResult>")
    return ('<?xml version="1.0" encoding="utf-8"?><TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f"<Results>{''.join(rows)}</Results><TestDefinitions>{''.join(definitions)}</TestDefinitions></TestRun>"
            ).encode()


ACCRUAL_FAILURE = (
    "Synthetic.Ledger.Tests.AccrualTests", "Thirty360_AccruesOneMonth", "Failed",
    f"Expected accrual to be 416.67M, but found 416.66M. Host=db.internal;Password={SECRET_PASSWORD};",
    f"   at FluentAssertions.Execution.Throw()\n   at Synthetic.Ledger.Tests.AccrualTests.Thirty360_AccruesOneMonth() in "
    f"{RUNNER}/tests/Synthetic.Ledger.Tests/AccrualTests.cs:line 42\n")


def vitest(file: str, failures: list[tuple[str, str, str]], *, file_status: str = "failed", file_message: str = "") -> bytes:
    """failures: (ancestor, title, message)."""
    assertions = [{"ancestorTitles": [ancestor], "fullName": f"{ancestor} {title}", "title": title,
                   "status": "failed", "failureMessages": [message]} for ancestor, title, message in failures]
    assertions.append({"ancestorTitles": ["x"], "fullName": "x passes", "title": "passes", "status": "passed",
                       "failureMessages": []})
    return json.dumps({"testResults": [{"name": f"{RUNNER}/src/Meridian.Ui/dashboard/{file}", "status": file_status,
                                        "message": file_message, "assertionResults": assertions}]}).encode()


def make_repo(root: Path, projects=("Synthetic.Ledger.Tests",)) -> None:
    for project in projects:
        path = root / "tests" / project / f"{project}.csproj"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("<Project />\n", encoding="utf-8")
    known = root / "docs/ai/ai-known-errors.md"
    known.parent.mkdir(parents=True, exist_ok=True)
    known.write_text("## Known issues\n\n### AI-20261201-accrual-rounding\n\n- Symptom: AccrualTests fails on rounding.\n",
                     encoding="utf-8")


def git(root: Path, *args: str) -> str:
    return subprocess.run(["git", *args], cwd=root, check=True, capture_output=True, text=True).stdout.strip()


def init_git(root: Path) -> str:
    git(root, "init", "-q")
    git(root, "config", "user.email", "fixture@example.invalid")
    git(root, "config", "user.name", "Fixture")
    git(root, "add", "-A")
    git(root, "commit", "-q", "-m", "fixture")
    return git(root, "rev-parse", "HEAD")


def args(**overrides) -> argparse.Namespace:
    values = dict(run=None, pr=None, sha=None, branch=None, from_dir=[], artifact_zip=[], repo=None,
                  include_integrations=False, run_local=False, fresh=True, json=False, output=None)
    values.update(overrides)
    return argparse.Namespace(**values)


def call(namespace: argparse.Namespace, root: Path) -> tuple[int, str, str]:
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = ci.cmd_ci_failures(namespace, root)
    return code, out.getvalue(), err.getvalue()


class ParserTests(unittest.TestCase):
    def test_trx_failure_maps_assembly_location_and_message(self):
        failures = ci.parse_trx(trx([ACCRUAL_FAILURE, ("Synthetic.Ledger.Tests.AccrualTests", "Act360", "Passed", "", "")]),
                                "a.trx", environ={})
        self.assertEqual(len(failures), 1)
        failure = failures[0]
        self.assertEqual(failure["project"], "Synthetic.Ledger.Tests")
        self.assertEqual(failure["className"], "Synthetic.Ledger.Tests.AccrualTests")
        self.assertEqual(failure["method"], "Thirty360_AccruesOneMonth")
        self.assertEqual(failure["location"], "tests/Synthetic.Ledger.Tests/AccrualTests.cs:42")
        self.assertIn("416.66M", failure["message"])

    def test_unreadable_trx_is_an_input_error(self):
        with self.assertRaises(ci.CiFailuresError):
            ci.parse_trx(b"<not-xml", "broken.trx")

    def test_vitest_failure_and_file_level_failure(self):
        message = "\x1b[31mAssertionError: expected 101.5 to be 101.25\x1b[39m\n at src/screens/bond.test.ts:17:9"
        failures = ci.parse_vitest(vitest("src/screens/bond.test.ts", [("Bond call", "prices at 101.25", message)]), "b.json")
        self.assertEqual(len(failures), 1)
        self.assertEqual(failures[0]["file"], "src/screens/bond.test.ts")
        self.assertEqual(failures[0]["location"], "src/Meridian.Ui/dashboard/src/screens/bond.test.ts:17")
        self.assertNotIn("\x1b", failures[0]["message"])
        crashed = ci.parse_vitest(vitest("src/x.test.ts", [], file_message="SyntaxError: Unexpected token"), "c.json")
        self.assertEqual(crashed[0]["testName"], "(test file failed to run)")
        self.assertIn("SyntaxError", crashed[0]["message"])

    def test_summary_and_steps(self):
        summary = json.dumps({"results": [
            {"name": "core-unit", "path": "tests/A/A.csproj", "exit_code": 0},
            {"name": "core-ledger", "path": "tests/B/B.csproj", "exit_code": 1,
             "command": ["dotnet", "test", "tests/B/B.csproj", "--filter", "Category!=Integration&FullyQualifiedName~B.Ledger"]},
        ]}).encode()
        slices = ci.parse_dotnet_summary(summary)
        self.assertEqual([s["name"] for s in slices], ["core-ledger"])
        self.assertEqual(slices[0]["filter"], "Category!=Integration&FullyQualifiedName~B.Ledger")
        steps = ci.parse_steps_tsv("Lint\t0\t3\nRun dashboard tests\t1\t660\n", "verify-browser")
        self.assertEqual(steps, [{"lane": "verify-browser", "name": "Run dashboard tests", "exitCode": "1"}])


class RedactionTests(unittest.TestCase):
    """Fixture G: synthetic secrets never reach the rendered report or the retained JSON."""

    def test_redaction_shapes(self):
        environ = {"MERIDIAN_LEDGER_CONNECTION_STRING": "Host=h;Username=u;Password=envOnlySecret99"}
        text = (f"Password={SECRET_PASSWORD}; token: {SECRET_TOKEN} postgres://user:hunter22@db/x "
                "Authorization: Bearer abcdefghijklmnop raw envOnlySecret99 Host=h;Username=u;Password=envOnlySecret99")
        cleaned = ci.redact(text, environ)
        for secret in (SECRET_PASSWORD, SECRET_TOKEN, "hunter22", "abcdefghijklmnop", "envOnlySecret99"):
            self.assertNotIn(secret, cleaned)
        self.assertIn("[redacted]", cleaned)

    def test_report_and_retained_json_omit_secrets(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            make_repo(root)
            evidence = root / "evidence"
            evidence.mkdir()
            (evidence / "ledger.trx").write_bytes(trx([ACCRUAL_FAILURE]))
            code, out, _ = call(args(from_dir=[str(evidence)], output="artifacts/report.json"), root)
            self.assertEqual(code, 1)
            retained = (root / "artifacts/report.json").read_text(encoding="utf-8")
            for text in (out, retained):
                self.assertNotIn(SECRET_PASSWORD, text)
                self.assertIn("Password=[redacted]", text)


class AnalysisTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.root = Path(self.tmp.name)
        make_repo(self.root, ("Synthetic.Ledger.Tests", "Meridian.Wpf.Tests"))

    def tearDown(self):
        self.tmp.cleanup()

    def evidence(self, **parts) -> dict:
        evidence = ci._empty_evidence()
        for key, value in parts.items():
            evidence[key] = value
        return evidence

    def test_shard_copies_are_deduplicated_into_one_filtered_command(self):
        failure = ci.parse_trx(trx([ACCRUAL_FAILURE]), "x.trx", environ={})
        report = ci.analyse(self.evidence(tests=failure + ci.parse_trx(trx([ACCRUAL_FAILURE]), "shard.trx", environ={})),
                            self.root, fresh=True)
        self.assertEqual(len(report["tests"]), 1)
        command = report["commands"][0]
        self.assertEqual(command["target"], "tests/Synthetic.Ledger.Tests/Synthetic.Ledger.Tests.csproj")
        self.assertIn("FullyQualifiedName~Synthetic.Ledger.Tests.AccrualTests.Thirty360_AccruesOneMonth", command["argv"])
        self.assertIn("--fresh", command["argv"])
        self.assertIn("dotnet_project=tests/Synthetic.Ledger.Tests/Synthetic.Ledger.Tests.csproj", command["hosted"])
        self.assertEqual(report["tests"][0]["knownErrors"], ["AI-20261201-accrual-rounding"])
        self.assertEqual(report["status"], "failed")

    def test_wpf_is_windows_only_and_unknown_assembly_is_reported(self):
        wpf = ci.parse_trx(trx([("Meridian.Wpf.Tests.ShellTests", "Opens", "Failed", "boom", "")],
                               assembly="Meridian.Wpf.Tests"), "w.trx")
        unknown = ci.parse_trx(trx([("Gone.Tests.X", "Y", "Failed", "boom", "")], assembly="Gone.Tests"), "g.trx")
        report = ci.analyse(self.evidence(tests=wpf + unknown), self.root, fresh=True)
        self.assertEqual(len(report["commands"]), 1)
        self.assertTrue(report["commands"][0]["windowsOnly"])
        self.assertIn("--full-wpf-build", report["commands"][0]["argv"])
        self.assertTrue(any("Gone.Tests" in w for w in report["warnings"]))
        if os.name != "nt":
            self.assertTrue(any("need Windows" in w for w in report["warnings"]))

    def test_failed_slice_without_a_failed_test_and_steps(self):
        slices = [{"name": "core-ledger", "project": "tests/B/B.csproj", "exitCode": 1, "evidenceError": None,
                   "filter": "FullyQualifiedName~B"}]
        steps = [{"lane": "verify-browser", "name": "Run dashboard tests", "exitCode": "1"}]
        jobs = [{"name": "verify-browser", "conclusion": "failure", "steps": [
                    {"name": "Run browser workstation lane", "conclusion": "failure"},
                    {"name": "Require every dashboard test file", "conclusion": "failure"}]},
                {"name": "quality-gate", "conclusion": "failure", "steps": [{"name": "Evaluate", "conclusion": "failure"}]}]
        with mock.patch.object(ci, "step_reproductions",
                               return_value={"Run dashboard tests": ("npm --prefix src/Meridian.Ui/dashboard run test",)}):
            report = ci.analyse(self.evidence(slices=slices, steps=steps), self.root, jobs=jobs, fresh=True)
        self.assertEqual(report["slices"][0]["name"], "core-ledger")
        names = [s["name"] for s in report["steps"]]
        self.assertEqual(names, ["Run dashboard tests", "Require every dashboard test file"])
        self.assertEqual(report["steps"][0]["commands"], ["npm --prefix src/Meridian.Ui/dashboard run test"])
        self.assertEqual(report["steps"][1]["commands"], ["bash scripts/ci.sh --lane verify-browser"])
        rendered = "\n".join(ci.render(report))
        self.assertIn("buildctl.py test --project tests/B/B.csproj --filter 'FullyQualifiedName~B'", rendered)

    def test_slice_explained_only_by_its_own_trx(self):
        failure = ci.parse_trx(trx([ACCRUAL_FAILURE]), "dotnet.zip:test-results/dotnet/core-ledger/core-ledger_net10.0_1.trx")
        slices = [{"name": "core-ledger", "project": "tests/Synthetic.Ledger.Tests/Synthetic.Ledger.Tests.csproj",
                   "exitCode": 1, "evidenceError": None, "filter": ""},
                  {"name": "core", "project": "tests/Synthetic.Ledger.Tests/Synthetic.Ledger.Tests.csproj",
                   "exitCode": 1, "evidenceError": None, "filter": "FullyQualifiedName~Synthetic.Core"}]
        report = ci.analyse(self.evidence(tests=failure, slices=slices), self.root, fresh=True)
        self.assertEqual([s["name"] for s in report["slices"]], ["core"], "the crashed sibling slice stays listed")

    def test_browser_command_escapes_title_for_vitest(self):
        failures = ci.parse_vitest(vitest("src/a.test.ts", [("Fee", "charges 0.5% (min $1)", "x")]), "a.json")
        command = ci.analyse(self.evidence(tests=failures), self.root)["commands"][0]
        self.assertEqual(command["cwd"], "src/Meridian.Ui/dashboard")
        self.assertEqual(command["argv"][-1], r"charges 0\.5% \(min \$1\)")

    def test_no_failures(self):
        report = ci.analyse(self.evidence(), self.root)
        self.assertEqual(report["status"], "no-failures-found")

    def test_real_step_reproduction_map_is_loaded(self):
        reproductions = ci.step_reproductions(REPO_ROOT)
        self.assertIn("Run dashboard tests", reproductions)


class CollectionTests(unittest.TestCase):
    def test_zip_is_read_in_memory_even_with_traversal_names(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            archive = root / "cache" / "meridian-ci-dotnet-1-1.zip"
            archive.parent.mkdir()
            with zipfile.ZipFile(archive, "w") as handle:
                handle.writestr("../../escape/ledger.trx", trx([ACCRUAL_FAILURE]))
                handle.writestr("artifacts/test-results/browser/run-x/batch-3.json",
                                vitest("src/a.test.ts", [("A", "b", "m")]))
                handle.writestr("artifacts/ci-summary/verify-browser/steps.tsv", "Run dashboard tests\t1\t5\n")
                handle.writestr("artifacts/test-results/browser/run-x/notes.json", "{}")
            before = sorted(p.relative_to(root) for p in root.rglob("*"))
            evidence = ci.collect_zip(archive, environ={})
            after = sorted(p.relative_to(root) for p in root.rglob("*"))
            self.assertEqual(before, after)
            self.assertFalse((root.parent / "escape").exists())
            self.assertEqual(sorted(t["kind"] for t in evidence["tests"]), ["browser", "dotnet"])
            self.assertEqual(evidence["steps"][0]["lane"], "verify-browser")

    def test_bad_archive_is_an_input_error(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            path = Path(tmp) / "x.zip"
            path.write_bytes(b"not a zip")
            with self.assertRaises(ci.CiFailuresError):
                ci.collect_zip(path)


class FakeGitHub:
    """Records downloads; serves a run with a failed browser job and a passing .NET job."""

    def __init__(self, archives: dict[int, bytes], *, fail_download: bool = False):
        self.repo = "synthetic/meridian"
        self.archives = archives
        self.downloads: list[int] = []
        self.fail_download = fail_download

    def get(self, path: str):
        if path.endswith("/artifacts?per_page=100"):
            return {"artifacts": [
                {"id": 1, "name": "meridian-ci-browser-7-1", "size_in_bytes": len(self.archives[1]), "expired": False},
                {"id": 2, "name": "meridian-ci-dotnet-7-1", "size_in_bytes": 10, "expired": False},
                {"id": 3, "name": "meridian-ci-docs-7-1", "size_in_bytes": 10, "expired": True},
                {"id": 4, "name": "meridian-ci-browser-7-1/../../evil", "size_in_bytes": 10, "expired": False},
            ]}
        raise AssertionError(path)

    def download(self, artifact_id: int, target: Path) -> None:
        self.downloads.append(artifact_id)
        if self.fail_download:
            raise ci.GitHubUnavailable("synthetic network failure")
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(self.archives[artifact_id])


def browser_archive() -> bytes:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as handle:
        handle.writestr("artifacts/test-results/browser/run-a/batch-1.json", vitest("src/a.test.ts", [("A", "b", "m")]))
    return buffer.getvalue()


class GitHubEvidenceTests(unittest.TestCase):
    JOBS = [{"name": "verify-browser", "conclusion": "failure"}, {"name": "verify-dotnet", "conclusion": "success"},
            {"name": "verify-docs-workflows", "conclusion": "failure"}]

    def test_only_failed_jobs_are_fetched_and_cache_is_reused(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            cache = Path(tmp) / "artifacts/ci-failures/7"
            client = FakeGitHub({1: browser_archive()})
            run = {"id": 7}
            first = ci.fetch_evidence(client, Path(tmp), run, self.JOBS, include_integrations=False, cache_dir=cache)
            self.assertEqual(client.downloads, [1])  # dotnet passed; docs expired; bad name refused
            self.assertTrue(any("expired" in w for w in first["warnings"]))
            self.assertTrue(any("unexpected name" in w for w in first["warnings"]))
            ci.fetch_evidence(client, Path(tmp), run, self.JOBS, include_integrations=False, cache_dir=cache)
            self.assertEqual(client.downloads, [1], "a repeated run reuses the cached archive")
            self.assertEqual(len(first["tests"]), 1)

    def test_download_writes_atomically(self):
        """Fixture F: an interrupted download leaves no partial archive that a rerun would trust."""
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            target = Path(tmp) / "a.zip"
            client = ci.GitHub.__new__(ci.GitHub)
            client.repo = "synthetic/meridian"
            client._overlap = mock.Mock(_redact=lambda text: text)
            client._source = mock.Mock(gh="/usr/bin/gh-fake", token=None)

            def interrupted(argv, stdout, **kwargs):
                stdout.write(b"PK partial")
                raise KeyboardInterrupt

            with mock.patch.object(ci.subprocess, "run", side_effect=interrupted):
                with self.assertRaises(KeyboardInterrupt):
                    client.download(9, target)
            self.assertEqual(list(Path(tmp).iterdir()), [])

    def test_github_unavailable_exits_3_with_offline_guidance(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            with mock.patch.object(ci, "GitHub", side_effect=ci.GitHubUnavailable("gh api failed: HTTP 401")):
                with mock.patch.object(ci, "_load_sibling", return_value=mock.Mock(repository_from_remote=lambda r: "a/b")):
                    code, _, err = call(args(run="7"), Path(tmp))
            self.assertEqual(code, 3)
            self.assertIn("--from-dir", err)

    def test_invalid_selectors_are_rejected_before_any_request(self):
        client = mock.Mock(repo="a/b")
        for namespace in (args(run="7; rm -rf /"), args(sha="not-a-sha"), args(branch="x y")):
            with self.assertRaises(ci.CiFailuresError):
                ci.resolve_run(client, REPO_ROOT, namespace)
        client.get.assert_not_called()


class ReviewFindingTests(unittest.TestCase):
    def test_parameterised_test_names_are_redacted(self):
        theory = ("Synthetic.Ledger.Tests.ConnectTests", f"Opens(password: {SECRET_PASSWORD})", "Failed", "boom", "")
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            make_repo(root)
            evidence = root / "evidence"
            evidence.mkdir()
            (evidence / "t.trx").write_bytes(trx([theory]))
            code, out, _ = call(args(from_dir=[str(evidence)], output="artifacts/r.json"), root)
            self.assertEqual(code, 1)
            for text in (out, (root / "artifacts/r.json").read_text(encoding="utf-8")):
                self.assertNotIn(SECRET_PASSWORD, text)

    def test_redacted_vitest_title_runs_the_whole_file(self):
        failures = ci.parse_vitest(vitest("src/a.test.ts", [("A", f"token: {SECRET_TOKEN}", "m")]), "a.json")
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            command = ci.analyse({**ci._empty_evidence(), "tests": failures}, Path(tmp))["commands"][0]
        self.assertNotIn("-t", command["argv"])
        self.assertNotIn(SECRET_TOKEN, json.dumps(command))

    def test_wpf_hosted_rerun_targets_windows(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            make_repo(root, ("Meridian.Wpf.Tests",))
            wpf = ci.parse_trx(trx([("Meridian.Wpf.Tests.ShellTests", "Opens", "Failed", "boom", "")],
                                   assembly="Meridian.Wpf.Tests"), "w.trx")
            hosted = ci.analyse({**ci._empty_evidence(), "tests": wpf}, root, fresh=True)["commands"][0]["hosted"]
        self.assertIn("runner=windows-latest", hosted)
        self.assertIn("enable_full_wpf_build=true", hosted)

    def test_only_the_runs_attempt_is_read(self):
        artifacts = [{"name": "meridian-ci-dotnet-7-1"}, {"name": "meridian-ci-dotnet-7-2"},
                     {"name": "meridian-ci-browser-7-1"}]
        self.assertEqual([a["name"] for a in ci.select_attempt(artifacts, 2)],
                         ["meridian-ci-dotnet-7-2", "meridian-ci-browser-7-1"])
        self.assertEqual([a["name"] for a in ci.select_attempt(artifacts, None)],
                         ["meridian-ci-dotnet-7-2", "meridian-ci-browser-7-1"])

    def test_json_run_local_keeps_stdout_parseable(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            make_repo(root)
            evidence = root / "evidence"
            evidence.mkdir()
            (evidence / "t.trx").write_bytes(trx([ACCRUAL_FAILURE]))
            seen = []

            def fake_run(argv, cwd=None, check=False, stdout=None, **kwargs):
                if argv[0] == "git":
                    return no_git(argv)
                seen.append(stdout)
                return subprocess.CompletedProcess(argv, 0)

            with mock.patch.object(ci.subprocess, "run", side_effect=fake_run):
                code, out, _ = call(args(from_dir=[str(evidence)], json=True, run_local=True), root)
            self.assertIsNotNone(seen[0], "child output must not inherit stdout in JSON mode")
            self.assertIn("reproduction", json.loads(out))


class OpenPullRequestTests(unittest.TestCase):
    def test_terms_and_search_exclude_the_runs_own_pull_request(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            make_repo(root)
            evidence = ci._empty_evidence()
            evidence["tests"] = ci.parse_trx(trx([ACCRUAL_FAILURE]), "x.trx", environ={}) + ci.parse_vitest(
                vitest("src/screens/bond-call.test.ts", [("A", "b", "m")]), "b.json")
            report = ci.analyse(evidence, root, fresh=True)
            self.assertEqual(ci.search_terms(report), ["AccrualTests", "bond-call.test.ts"])
            client = mock.Mock(repo="synthetic/meridian")
            client.get.side_effect = lambda path: {"items": [
                {"number": 12, "title": "fix accrual", "html_url": "u12"},
                {"number": 7, "title": "this run", "html_url": "u7"}]} if "AccrualTests" in path else {"items": []}
            found = ci.find_open_prs(client, ci.search_terms(report))
            self.assertEqual([pr["number"] for pr in found], [7, 12])
            self.assertTrue(all("is%3Apr%20is%3Aopen" in call.args[0] for call in client.get.call_args_list))
            self.assertEqual(ci._run_record({"id": 1, "pull_requests": [{"number": 7}]})["pullRequests"], [7])

    def test_local_directory_scan_ignores_this_commands_cache(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            stale = root / "ci-failures/123/local-results/run"
            stale.mkdir(parents=True)
            (stale / "buildctl-summary.trx").write_bytes(trx([ACCRUAL_FAILURE]))
            self.assertEqual(ci.collect_dir(root)["tests"], [])


class CommandTests(unittest.TestCase):
    def test_from_dir_exit_codes_and_tracked_output_refused(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            make_repo(root)
            init_git(root)
            empty = root / "empty"
            empty.mkdir()
            self.assertEqual(call(args(from_dir=[str(empty)]), root)[0], 0)
            self.assertEqual(call(args(from_dir=[str(root / "missing")]), root)[0], 2)
            evidence = root / "evidence"
            evidence.mkdir()
            (evidence / "ledger.trx").write_bytes(trx([ACCRUAL_FAILURE]))
            code, out, _ = call(args(from_dir=[str(evidence)], json=True), root)
            self.assertEqual(code, 1)
            self.assertEqual(json.loads(out)["tests"][0]["method"], "Thirty360_AccruesOneMonth")
            code, _, err = call(args(from_dir=[str(evidence)], output="docs/ai/ai-known-errors.md"), root)
            self.assertEqual(code, 2)
            self.assertIn("tracked", err)

    def test_working_tree_is_preserved(self):
        """Fixture I: unrelated uncommitted and untracked work is untouched by an analysis."""
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            make_repo(root)
            init_git(root)
            (root / "docs/ai/ai-known-errors.md").write_text("user edit in progress\n", encoding="utf-8")
            (root / "notes.txt").write_text("untracked user notes\n", encoding="utf-8")
            evidence = root / "artifacts/evidence"
            evidence.mkdir(parents=True)
            (evidence / "ledger.trx").write_bytes(trx([ACCRUAL_FAILURE]))
            status_before = git(root, "status", "--porcelain")
            call(args(from_dir=[str(evidence)]), root)
            self.assertEqual(git(root, "status", "--porcelain"), status_before)
            self.assertEqual((root / "notes.txt").read_text(encoding="utf-8"), "untracked user notes\n")


def no_git(argv, *unused, **kwargs):
    """Stand-in for git queries in a directory that is not a repository."""
    return subprocess.CompletedProcess(argv, 128, "", "")


class LocalReproductionTests(unittest.TestCase):
    def test_classification(self):
        ci_tests = [{"testName": n} for n in ("a", "b", "c", "d")]
        rows = ci.classify_local(ci_tests, [{"testName": "a"}], {"a": "failed", "b": "passed", "c": "skipped"})
        self.assertEqual([r["verdict"] for r in rows],
                         ["reproduced", "passed-locally", "skipped-locally", "not-found-locally"])

    def test_revision_note(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            make_repo(root)
            first = init_git(root)
            self.assertIsNone(ci.revision_note(root, {"headSha": first}))
            (root / "docs/ai/ai-known-errors.md").write_text("changed\n", encoding="utf-8")
            self.assertIn("uncommitted", ci.revision_note(root, {"headSha": first}))
            git(root, "commit", "-qam", "next")
            self.assertIn("descends from", ci.revision_note(root, {"headSha": first}))
            self.assertIn("does not contain", ci.revision_note(root, {"headSha": "0" * 40}))

    @unittest.skipIf(os.name == "nt", "the not-run path is for non-Windows hosts")
    def test_wpf_rerun_is_not_run_off_windows(self):
        """Fixture J: an unsupported platform reports NOT RUN, never a pass."""
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            report = {"tests": [{"testName": "W.T", "projectPath": "tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj"}],
                      "commands": [{"kind": "dotnet", "target": "tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj",
                                    "argv": ["python3", "x"], "windowsOnly": True}], "run": None}
            with mock.patch.object(ci.subprocess, "run", side_effect=no_git) as run, \
                    contextlib.redirect_stdout(io.StringIO()):
                result = ci.run_local(report, Path(tmp), Path(tmp) / "out")
            self.assertTrue(all(call.args[0][0] == "git" for call in run.call_args_list), "only git was queried")
            self.assertEqual(result["summary"], {"not-run-platform": 1})

    def test_dotnet_rerun_reads_the_local_trx(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            report = {"tests": [{"testName": "Synthetic.Ledger.Tests.AccrualTests.Thirty360_AccruesOneMonth",
                                 "projectPath": "tests/S/S.csproj"}],
                      "commands": [{"kind": "dotnet", "target": "tests/S/S.csproj", "argv": ["python3", "buildctl.py", "test"]}],
                      "run": None}

            def fake_run(argv, cwd=None, check=False, stdout=None, **kwargs):
                if argv[0] == "git":
                    return no_git(argv)
                run_id = argv[argv.index("--run-id") + 1]
                results = Path(argv[argv.index("--results-directory") + 1]) / run_id
                results.mkdir(parents=True)
                (results / "buildctl-summary.trx").write_bytes(trx([ACCRUAL_FAILURE]))
                return subprocess.CompletedProcess(argv, 1)

            with mock.patch.object(ci.subprocess, "run", side_effect=fake_run), contextlib.redirect_stdout(io.StringIO()):
                result = ci.run_local(report, root, root / "out")
            self.assertEqual(result["summary"], {"reproduced": 1})


if __name__ == "__main__":
    unittest.main()
