"""`buildctl build`/`test` show what needs action, keep the full log, and survive a closed pipe."""
from __future__ import annotations

import io
import json
import os
import signal
import subprocess
import sys
import tempfile
import textwrap
import time
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[2]
CLI = REPO / "build/python/cli"
sys.path.insert(0, str(CLI))

import buildctl  # noqa: E402
import run_console  # noqa: E402

TRX = """<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
<UnitTestResult testId="1" testName="Meridian.Ledger.Tests.AccrualTests.Thirty360" outcome="Failed"><Output><ErrorInfo>
<Message>Expected interest to be 150.00M, but found 152.08M. Password=hunter2secret</Message>
<StackTrace>   at Meridian.Ledger.Tests.AccrualTests.Thirty360() in {root}/tests/Ledger/AccrualTests.cs:line 42</StackTrace>
</ErrorInfo></Output></UnitTestResult>
<UnitTestResult testId="2" testName="Meridian.Ledger.Tests.AccrualTests.Actual365" outcome="Passed" />
</Results><TestDefinitions>
<UnitTest id="1" storage="meridian.ledger.tests.dll"><TestMethod codeBase="/x/Meridian.Ledger.Tests.dll" className="Meridian.Ledger.Tests.AccrualTests" name="Thirty360" /></UnitTest>
</TestDefinitions></TestRun>"""


class StepTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="meridian console ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()

    def run_script(self, script: str, *, changed: set[str] | None = None, name: str = "build"):
        path = self.root / "fake.py"
        path.write_text("import os, subprocess, sys, time\nROOT = " + repr(self.root.as_posix()) + "\n" + textwrap.dedent(script),
                        encoding="utf-8")
        output = io.StringIO()
        with redirect_stdout(output):
            result = run_console.run_step(name, [sys.executable, str(path)], self.root,
                                          run_console.prepare_log(self.root, "run", name), changed=changed)
        return result, output.getvalue()

    def test_compiler_error_is_shown_once_and_the_copies_stay_in_the_log(self):
        result, shown = self.run_script("""
            for n in range(3000):
                print(f'  Copying file from "/a/{n}.dll" to "/b/{n}.dll".')
            error = f"{ROOT}/src/Ledger/Posting.cs(12,5): error CS0246: The type 'Money' could not be found [{ROOT}/src/Ledger/Ledger.csproj]"
            print(error)
            print('/sdk/Microsoft.Common.CurrentVersion.targets(2137,5): error MSB4181: The "MSBuild" task returned false but did not log an error.')
            print("Build FAILED.")
            print(error)
            sys.exit(1)
        """)
        self.assertEqual(result.exit_code, 1)
        self.assertEqual(result.errors, ["src/Ledger/Posting.cs(12): error CS0246: The type 'Money' could not be found"])
        self.assertEqual(shown.count("CS0246"), 1)
        self.assertNotIn("Copying", shown)
        self.assertEqual(result.log.read_text(encoding="utf-8").count("Copying"), 3000)
        self.assertEqual(run_console.render_build_step("build", result)[-1].split(" in ")[0], "build: FAILED (exit 1)")

    def test_only_warnings_in_changed_files_are_listed(self):
        result, _ = self.run_script("""
            print(f"  Meridian.Ledger -> {ROOT}/artifacts/bin/Meridian.Ledger.dll")
            for path, count in (("src/Old.cs", 40), ("src/Mine.cs", 1)):
                for line in range(1, count + 1):
                    for _ in range(2):
                        print(f"{ROOT}/{path}({line},1): warning CS1573: Parameter has no tag [{ROOT}/src/A.csproj]")
        """, changed={"src/Mine.cs"})
        rendered = "\n".join(run_console.render_build_step("build", result))
        self.assertIn("src/Mine.cs(1): warning CS1573", rendered)
        self.assertNotIn("src/Old.cs", rendered)
        self.assertIn("1 project(s), 40 warning(s) in unchanged files", rendered)
        self.assertIn("build: ok", rendered)

    def test_unrecognised_failure_shows_the_end_of_the_log_without_credentials(self):
        """Fixture G: a synthetic secret in failing output is not echoed."""
        result, _ = self.run_script("""
            print("early line")
            print("\\n".join(f"filler {n}" for n in range(50)))
            print("could not connect: Host=127.0.0.1;Password=synthetic-secret-1")
            sys.exit(7)
        """)
        rendered = "\n".join(run_console.render_build_step("build", result))
        self.assertIn("could not connect", rendered)
        self.assertNotIn("synthetic-secret-1", rendered)
        self.assertNotIn("early line", rendered)
        self.assertIn("FAILED (exit 7)", rendered)

    def test_live_errors_and_warnings_are_redacted(self):
        """Fixture G: a package feed error quotes the feed URL with its user name and password."""
        result, shown = self.run_script("""
            print(f"{ROOT}/A.csproj : error NU1301: Unable to load https://builder:synthetic-feed-pw@feed.invalid/v3/index.json. [{ROOT}/A.csproj]")
            print(f"{ROOT}/src/Mine.cs(1,1): warning CS0618: 'Connect(Password=synthetic-warning-pw)' is obsolete [{ROOT}/A.csproj]")
            sys.exit(1)
        """, changed={"src/Mine.cs"})
        everything = shown + "\n".join(run_console.render_build_step("build", result))
        self.assertIn("A.csproj: error NU1301: Unable to load https://", everything)
        self.assertIn("warning CS0618", everything)
        self.assertNotIn("synthetic-feed-pw", everything)
        self.assertNotIn("synthetic-warning-pw", everything)

    def test_every_msbuild_error_and_warning_shape_is_recognised(self):
        result, shown = self.run_script("""
            for _ in range(2):  # MSBuild repeats each one in its summary
                print(f"CSC : error CS8785: Generator 'JsonSourceGenerator' failed [{ROOT}/A.csproj]")
                print(f"{ROOT}/build/Assets.targets(12,5): error : The workstation bundle is missing. [{ROOT}/A.csproj]")
                print(f"{ROOT}/tests/T.cs(9,3): error xUnit1031: Test methods must not block [{ROOT}/T.csproj]")
                print(f"{ROOT}/src/A.cs(1,2): error CS1002: ; expected [{ROOT}/A.csproj]")
                print("MSBUILD : error MSB1009: Project file does not exist.")
                print(f"{ROOT}/tests/T.cs(4,3): warning xUnit2013: Do not use Equal [{ROOT}/T.csproj]")
            print("    1 Warning(s)")
            print("    5 Error(s)")
            sys.exit(1)
        """, changed={"tests/T.cs"})
        self.assertEqual(result.errors, [
            "CSC: error CS8785: Generator 'JsonSourceGenerator' failed",
            "build/Assets.targets(12): error: The workstation bundle is missing.",
            "tests/T.cs(9): error xUnit1031: Test methods must not block",
            "src/A.cs(1): error CS1002: ; expected",
            "MSBUILD: error MSB1009: Project file does not exist."])
        self.assertEqual(result.changed_warnings, ["tests/T.cs(4): warning xUnit2013: Do not use Equal"])
        self.assertNotIn("not recognised", "\n".join(run_console.render_build_step("build", result)))

    def test_errors_dotnet_counted_but_this_tool_missed_are_mentioned(self):
        result, _ = self.run_script("""
            print(f"{ROOT}/src/A.cs(1,2): error CS1002: ; expected [{ROOT}/A.csproj]")
            print("an error in some future format")
            print("    2 Error(s)")
            sys.exit(1)
        """)
        self.assertIn("dotnet counted 2 error(s), of which 1 recognised here",
                      "\n".join(run_console.render_build_step("build", result)))

    def test_failed_tests_come_from_the_trx_with_message_and_location(self):
        """Fixture H: the failing financial expectation is on screen, not buried."""
        result, _ = self.run_script("sys.exit(1)", name="test")
        results = self.root / "results"
        results.mkdir()
        (results / "a.trx").write_text(TRX.replace("{root}", self.root.as_posix()), encoding="utf-8")
        (results / "b.trx").write_text(TRX.replace("{root}", self.root.as_posix()), encoding="utf-8")
        rendered = "\n".join(run_console.render_test_step(result, results, self.root))
        self.assertEqual(rendered.count("FAILED Meridian.Ledger.Tests.AccrualTests.Thirty360"), 1)
        self.assertIn("Expected interest to be 150.00M, but found 152.08M", rendered)
        self.assertIn("at: tests/Ledger/AccrualTests.cs:42", rendered)
        self.assertNotIn("hunter2secret", rendered)
        self.assertNotIn("Actual365", rendered)

    def test_crashed_host_is_not_reported_as_only_its_failed_tests(self):
        result, _ = self.run_script("""
            print("The active test run was aborted. Reason: Test host process crashed")
            print("Test Run Aborted.")
            sys.exit(1)
        """, name="test")
        results = self.root / "results"
        results.mkdir()
        self.assertIn("Test host process crashed", "\n".join(run_console.render_test_step(result, results, self.root)))
        (results / "a.trx").write_text(TRX, encoding="utf-8")
        rendered = "\n".join(run_console.render_test_step(result, results, self.root))
        self.assertIn("Thirty360", rendered)
        self.assertIn("Test host process crashed", rendered)

    def test_host_crash_early_in_a_run_of_several_projects_is_mentioned(self):
        result, _ = self.run_script("""
            print("The active test run was aborted. Reason: Test host process crashed : Out of memory.")
            print("\\n".join(f"  Passed Later.Test{n}" for n in range(200)))
            sys.exit(1)
        """, name="test")
        results = self.root / "results"
        results.mkdir()
        (results / "a.trx").write_text(TRX, encoding="utf-8")
        rendered = "\n".join(run_console.render_test_step(result, results, self.root))
        self.assertIn("Test host process crashed : Out of memory.", rendered)
        self.assertIn("Thirty360", rendered)

    def test_test_output_that_looks_like_a_compiler_error_is_not_reported_as_one(self):
        result, shown = self.run_script("print('import.csv(3,1): error : synthetic row rejected')", name="test")
        self.assertEqual(result.errors, [])
        self.assertNotIn("synthetic row", shown)

    def test_surviving_child_process_does_not_hang_the_step(self):
        started = time.monotonic()
        result, _ = self.run_script("""
            child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(20)"])
            print(child.pid, flush=True)
        """)
        self.assertLess(time.monotonic() - started, 15)
        self.assertEqual(result.exit_code, 0)
        os.kill(int(result.log.read_text().strip()), signal.SIGTERM)

    def test_quiet_step_reports_progress(self):
        with patch.object(run_console, "PROGRESS_SECONDS", 0.2):
            _, shown = self.run_script("""
                print(f"  Meridian.Core -> {ROOT}/Meridian.Core.dll", flush=True)
                time.sleep(1.2)
            """)
        self.assertRegex(shown, r"\.\.\. \d+ s: 1 project\(s\) built, latest Meridian\.Core")

    def test_interrupt_stops_the_child_and_keeps_the_log(self):
        """Fixture F."""
        children = []
        real = subprocess.Popen

        def launch(*args, **kwargs):
            children.append(real(*args, **kwargs))
            return children[-1]

        with patch.object(run_console.subprocess, "Popen", side_effect=launch), \
                patch.object(run_console, "_stop", side_effect=lambda process: (process.kill(), process.wait())), \
                patch.object(run_console.time, "sleep", side_effect=KeyboardInterrupt), \
                self.assertRaises(KeyboardInterrupt):
            self.run_script("time.sleep(30)")
        self.assertIsNotNone(children[0].poll())
        self.assertTrue((self.root / ".ai/build-logs/run.build.log").is_file())

    def test_only_this_tools_oldest_logs_are_pruned(self):
        directory = self.root / run_console.LOG_ROOT
        directory.mkdir(parents=True)
        for n in range(run_console.RETAINED_LOGS + 5):
            path = directory / f"old-{n}.build.log"
            path.write_text("x")
            os.utime(path, (n, n))
        (directory / "notes.txt").write_text("kept")
        run_console.prepare_log(self.root, "new", "build")
        self.assertEqual(len(list(directory.glob("*.log"))), run_console.RETAINED_LOGS - 1)
        self.assertFalse((directory / "old-0.build.log").exists())
        self.assertTrue((directory / "notes.txt").exists())


class CommandTests(unittest.TestCase):
    """The commands end to end with a fake `dotnet` executable."""

    def setUp(self) -> None:
        if os.name == "nt":
            self.skipTest("the fake dotnet is a POSIX script")
        temporary = tempfile.TemporaryDirectory(prefix="meridian console ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.bin = self.root / "fake-bin"
        self.bin.mkdir()
        environment = {"PATH": f"{self.bin}{os.pathsep}{os.environ['PATH']}"}
        for target in (patch.object(buildctl, "REPO_ROOT", self.root), patch.dict(os.environ, environment)):
            target.start()
            self.addCleanup(target.stop)
        os.environ.pop("BUILD_VERBOSITY", None)

    def dotnet(self, body: str) -> None:
        script = self.bin / "dotnet"
        script.write_text(f"#!{sys.executable}\nimport pathlib, sys\nargs = sys.argv[1:]\nroot = pathlib.Path({str(self.root)!r})\n"
                          + textwrap.dedent(body), encoding="utf-8")
        script.chmod(0o755)

    def invoke(self, *arguments: str) -> tuple[int, str]:
        args = buildctl.build_parser().parse_args(list(arguments))
        output = io.StringIO()
        with redirect_stdout(output), redirect_stderr(output):
            code = {"build": buildctl.cmd_build, "test": buildctl.cmd_test}[args.command](args)
        return code, output.getvalue()

    def test_failed_test_run_is_short_and_its_receipt_names_the_logs(self):
        self.dotnet(f"""
            print("noise\\n" * 5000)
            if args[0] == "test":
                target = pathlib.Path(args[args.index("--results-directory") + 1]) / "buildctl-summary.trx"
                target.write_text({TRX!r})
                sys.exit(1)
        """)
        code, shown = self.invoke("test", "--project", "Ledger.Tests.csproj", "--run-id", "one")
        self.assertEqual(code, 1)
        self.assertLess(len(shown.splitlines()), 25)
        self.assertIn("FAILED Meridian.Ledger.Tests.AccrualTests.Thirty360", shown)
        self.assertIn("1 passed, 1 failed", shown)
        receipt = json.loads((self.root / ".ai/validation-runs/one.json").read_text())
        self.assertEqual(receipt["status"], "failed")
        self.assertEqual([Path(step["log"]).name for step in receipt["steps"]],
                         ["one.restore.log", "one.build.log", "one.test.log"])
        self.assertTrue(all(Path(step["log"]).read_text().count("noise") == 5000 for step in receipt["steps"]))

    def test_failed_build_stops_and_releases_the_lock(self):
        self.dotnet("""
            if args[0] == "build":
                print(f"{root}/src/A.cs(1,1): error CS1002: ; expected [{root}/A.csproj]")
                sys.exit(1)
        """)
        code, shown = self.invoke("build", "--project", "A.csproj")
        self.assertEqual(code, 1)
        self.assertIn("  src/A.cs(1): error CS1002: ; expected", shown)
        self.assertFalse((self.root / ".ai/locks/validation.lock").exists())

    def test_run_that_matched_no_test_is_not_called_ok(self):
        self.dotnet(f"""
            if args[0] == "test":
                target = pathlib.Path(args[args.index("--results-directory") + 1]) / "buildctl-summary.trx"
                target.write_text("<TestRun />")
        """)
        code, shown = self.invoke("test", "--project", "A.csproj", "--filter", "FullyQualifiedName~Missing")
        self.assertEqual(code, buildctl.NO_TESTS_EXECUTED_EXIT_CODE)
        self.assertNotIn("test: ok", shown)
        self.assertIn("No tests executed", shown)

    def test_explicit_verbosity_streams_dotnet_output(self):
        self.dotnet("")
        for options, environment in ((["--verbosity", "minimal"], {}), ([], {"BUILD_VERBOSITY": "minimal"})):
            with self.subTest(options=options), patch.dict(os.environ, environment), \
                    patch.object(buildctl, "_run_passthrough", return_value=0) as stream:
                self.assertEqual(self.invoke("build", "--project", "A.csproj", *options)[0], 0)
                self.assertEqual(stream.call_count, 2)
                self.assertIn("minimal", stream.call_args.args[0])
        self.assertFalse((self.root / run_console.LOG_ROOT).exists())

    def test_console_logger_chosen_by_the_caller_is_streamed(self):
        self.dotnet("")
        with patch.object(buildctl, "_run_passthrough", return_value=0) as stream:
            self.invoke("test", "--project", "A.csproj", "--logger", "console;verbosity=detailed")
        self.assertEqual([call.args[0][1] for call in stream.call_args_list], ["test"])


@unittest.skipIf(os.name == "nt", "uses a POSIX pipe")
class ClosedPipeTests(unittest.TestCase):
    def test_reader_that_stops_early_gets_no_traceback_and_the_real_exit_code(self):
        for expected in (0, 5):
            script = (f"import sys; sys.path.insert(0, {str(CLI)!r}); import run_console; run_console.tolerate_closed_pipe()\n"
                      "for n in range(20000): print('line', n)\n"
                      "print('done', file=sys.stderr)\n"
                      f"sys.exit({expected})")
            process = subprocess.Popen([sys.executable, "-c", script], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
            self.assertEqual(process.stdout.readline(), "line 0\n")
            process.stdout.close()
            errors = process.stderr.read()
            process.stderr.close()
            self.assertEqual((process.wait(timeout=30), errors), (expected, "done\n"))

    def test_character_the_console_cannot_encode_does_not_hide_the_message(self):
        """A Windows console on code page 1252 has no arrow character."""
        script = (f"import sys; sys.path.insert(0, {str(CLI)!r}); import run_console; run_console.tolerate_closed_pipe()\n"
                  "print('error CS1503: cannot convert \\u2192 here'); print('also \\u2192 here', file=sys.stderr)")
        run = subprocess.run([sys.executable, "-c", script], capture_output=True, check=False,
                             env=dict(os.environ, PYTHONIOENCODING="cp1252", PYTHONUTF8="0"))
        self.assertEqual((run.returncode, run.stdout, run.stderr),
                         (0, b"error CS1503: cannot convert ? here\n", b"also ? here\n"))

    def test_real_command_piped_to_a_short_reader(self):
        process = subprocess.Popen([sys.executable, str(CLI / "buildctl.py"), "defects"], cwd=REPO,
                                   stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        process.stdout.readline()
        process.stdout.close()
        errors = process.stderr.read()
        process.stderr.close()
        self.assertEqual((process.wait(timeout=60), errors), (0, ""))


if __name__ == "__main__":
    unittest.main()
