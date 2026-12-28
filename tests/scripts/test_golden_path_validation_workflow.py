import os
import re
import subprocess
import sys
import tempfile
import textwrap
import unittest
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOW_PATH = REPO_ROOT / ".github" / "workflows" / "golden-path-validation.yml"


class GoldenPathValidationWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.workflow = WORKFLOW_PATH.read_text(encoding="utf-8")

    def job(self, job_id: str) -> str:
        match = re.search(
            rf"^  {re.escape(job_id)}:\n(?P<body>.*?)(?=^  [\w-]+:\n|\Z)",
            self.workflow,
            re.MULTILINE | re.DOTALL,
        )
        self.assertIsNotNone(match, f"Missing workflow job {job_id}")
        return match.group("body")

    def gate_script(self) -> str:
        gate = self.job("pilot-acceptance")
        self.assertIn("        shell: python\n", gate)
        match = re.search(r"^        run: \|\n((?:^          .*\n|^\n)+)", gate, re.MULTILINE)
        self.assertIsNotNone(match, "Missing executable acceptance gate")
        return textwrap.dedent(match.group(1))

    def test_workflow_runs_pilot_acceptance_harness(self) -> None:
        self.assertIn("Run pilot acceptance harness", self.workflow)
        self.assertIn("FullyQualifiedName~PilotAcceptanceHarnessTests", self.workflow)
        self.assertIn("tests/Meridian.Tests/Integration/EndpointTests/PilotAcceptanceHarnessTests.cs", self.workflow)

    def test_workflow_uses_repository_dotnet_sdk(self) -> None:
        for job_id in ["wpf-w4-acceptance", "pilot-harness"]:
            with self.subTest(job=job_id):
                self.assertIn("global-json-file: global.json", self.job(job_id))
        self.assertNotIn("dotnet-version:", self.workflow)
        self.assertNotIn("DOTNET_VERSION:", self.workflow)

    def test_workflow_publishes_pilot_readiness_artifact(self) -> None:
        self.assertIn("generate-pilot-readiness-dashboard.py", self.workflow)
        self.assertIn("artifacts/pilot-acceptance/latest/pilot-readiness.md", self.workflow)
        self.assertIn("artifacts/pilot-acceptance/latest/pilot-readiness-dashboard.md", self.workflow)
        self.assertIn("name: pilot-acceptance-evidence", self.workflow)

    def test_workflow_validates_pilot_readiness_dashboard_renderer(self) -> None:
        self.assertIn("Validate pilot readiness dashboard renderer", self.workflow)
        self.assertIn(
            "python3 -m unittest build/scripts/docs/tests/test_pilot_readiness_dashboard.py",
            self.workflow,
        )

    def test_all_evidence_jobs_can_start_in_parallel(self) -> None:
        for job_id in ["browser-w4-parity", "wpf-w4-acceptance", "pilot-harness"]:
            with self.subTest(job=job_id):
                header = self.job(job_id).split("    steps:\n", 1)[0]
                self.assertNotRegex(header, r"(?m)^    needs:")
                if job_id == "wpf-w4-acceptance":
                    # Windows Desktop Build owns WPF W4 on PRs and its nightly main run.
                    self.assertIn("    if: github.event_name == 'workflow_dispatch'\n", header)
                else:
                    # Only the draft skip (test_pr_draft_gating) may hold these jobs back.
                    self.assertIn(
                        "    if: github.event_name != 'pull_request' || github.event.pull_request.draft != true\n",
                        header,
                    )
        self.assertIn("    timeout-minutes: 35\n", self.job("pilot-harness"))
        self.assertNotIn("continue-on-error:", self.workflow)

    def test_parallel_jobs_keep_all_acceptance_checks(self) -> None:
        expected_commands = {
            "browser-w4-parity": [
                "command -v pwsh",
                "python3 -m unittest tests/scripts/test_generate_dk1_pilot_parity_packet.py",
                "python3 -m unittest tests/scripts/test_prepare_dk1_operator_signoff.py",
                "npm --prefix src/Meridian.Ui/dashboard run test:w4",
            ],
            "wpf-w4-acceptance": [
                'dotnet test tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj -c Release --no-restore --filter "Category=W4Acceptance" --logger "trx;LogFilePrefix=wpf-w4-acceptance" --results-directory artifacts/test-results/wpf-w4-acceptance /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true',
            ],
            "pilot-harness": [
                'dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~PilotAcceptanceHarnessTests" --logger "trx;LogFilePrefix=pilot-acceptance" --results-directory artifacts/test-results/pilot-acceptance /p:EnableWindowsTargeting=true',
                "python3 -m unittest build/scripts/docs/tests/test_pilot_readiness_dashboard.py",
                "python3 build/scripts/docs/generate-pilot-readiness-dashboard.py --output artifacts/pilot-acceptance/latest/pilot-readiness-dashboard.md --json-output artifacts/pilot-acceptance/latest/pilot-readiness-dashboard.json",
            ],
        }
        for job_id, commands in expected_commands.items():
            for command in commands:
                with self.subTest(job=job_id, command=command):
                    self.assertIn(command, self.job(job_id))

    def test_acceptance_gate_preserves_stable_check_and_requires_every_job(self) -> None:
        gate = self.job("pilot-acceptance")
        self.assertIn("    name: Pilot Acceptance Evidence\n", gate)
        # always() reports any input outcome; the draft clause skips the gate with its inputs.
        self.assertIn(
            "    if: always() && (github.event_name != 'pull_request' || github.event.pull_request.draft != true)\n",
            gate,
        )
        self.assertIn("    timeout-minutes: 5\n", gate)
        needs = re.search(r"^    needs:\n((?:^      - .*\n)+)", gate, re.MULTILINE)
        self.assertIsNotNone(needs)
        self.assertEqual(
            re.findall(r"^      - (.*)$", needs.group(1), re.MULTILINE),
            ["browser-w4-parity", "wpf-w4-acceptance", "pilot-harness"],
        )
        for variable, job_id in {
            "BROWSER_RESULT": "browser-w4-parity",
            "WPF_RESULT": "wpf-w4-acceptance",
            "PILOT_RESULT": "pilot-harness",
        }.items():
            self.assertIn(f"{variable}: ${{{{ needs.{job_id}.result }}}}", gate)
        self.assertNotIn("actions/checkout", gate)
        self.assertNotIn("dotnet ", gate)

    def run_gate(self, results: dict[str, str]) -> subprocess.CompletedProcess:
        keys = ("BROWSER_RESULT", "WPF_RESULT", "PILOT_RESULT", "EVENT_NAME")
        base_environment = {key: value for key, value in os.environ.items() if key not in keys}
        return subprocess.run(
            [sys.executable, "-c", self.gate_script()],
            env={**base_environment, **results},
            capture_output=True,
            text=True,
            timeout=10,
            check=False,
        )

    def test_acceptance_gate_passes_only_when_all_evidence_succeeds(self) -> None:
        self.assertIn("EVENT_NAME: ${{ github.event_name }}", self.job("pilot-acceptance"))
        success = dict.fromkeys(["BROWSER_RESULT", "WPF_RESULT", "PILOT_RESULT"], "success")
        manual = {**success, "EVENT_NAME": "workflow_dispatch"}
        automatic = {**success, "WPF_RESULT": "skipped", "EVENT_NAME": "pull_request"}
        cases = [("manual all succeeded", manual, 0), ("automatic WPF skipped", automatic, 0),
                 ("nightly WPF skipped", {**automatic, "EVENT_NAME": "schedule"}, 0)]
        for base_label, base in (("manual", manual), ("automatic", automatic)):
            for variable in success:
                for result in ["failure", "cancelled", "skipped", "unknown", ""]:
                    if base[variable] == result:
                        continue
                    cases.append((f"{base_label} {variable}={result!r}", {**base, variable: result}, 1))
                missing = {key: value for key, value in base.items() if key != variable}
                cases.append((f"{base_label} {variable} missing", missing, 1))
        # A manual run must produce WPF evidence; a missing event name is never automatic.
        cases.append(("manual WPF skipped", {**manual, "WPF_RESULT": "skipped"}, 1))
        cases.append(("unsupported event", {**automatic, "EVENT_NAME": "push"}, 1))
        cases.append(("event missing", {k: v for k, v in automatic.items() if k != "EVENT_NAME"}, 1))
        for label, results, expected_exit in cases:
            with self.subTest(case=label):
                completed = self.run_gate(results)
                self.assertEqual(completed.returncode, expected_exit, completed.stdout + completed.stderr)
                if expected_exit:
                    self.assertIn("::error::", completed.stdout)

    def test_filtered_suites_require_passing_trx_before_upload(self) -> None:
        for job_id, suite in [("pilot-harness", "pilot-acceptance"), ("wpf-w4-acceptance", "wpf-w4-acceptance")]:
            job = self.job(job_id)
            directory = f"artifacts/test-results/{suite}"
            check = (f"python build/scripts/ci/validate-test-results.py --results-dir {directory} "
                     f"--require-trx-prefix {suite} --output {directory}/evidence.json")
            self.assertLess(job.index("dotnet test"), job.index(check))
            self.assertLess(job.index(check), job.index("uses: actions/upload-artifact"))

    def test_partial_pilot_reports_fail_before_upload(self) -> None:
        job = self.job("pilot-harness")
        block = job.split("      - name: Require complete pilot reports\n", 1)[1].split("      - name:", 1)[0]
        script = textwrap.dedent(block.split("        run: |\n", 1)[1])
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as work:
            root = Path(work) / "artifacts/pilot-acceptance/latest"
            root.mkdir(parents=True)
            files = [root / f"pilot-readiness{suffix}.{ext}" for suffix in ("", "-dashboard") for ext in ("md", "json")]

            def check() -> int:
                return subprocess.run(["bash", "-e", "-c", script], cwd=work, capture_output=True, timeout=10).returncode

            for path in files:
                path.write_text("{}", encoding="utf-8")
            self.assertEqual(check(), 0)
            for path in files:
                with self.subTest(file=path.name):
                    path.unlink()
                    self.assertNotEqual(check(), 0)
                    path.mkdir()
                    self.assertNotEqual(check(), 0)
                    path.rmdir()
                    path.touch()
                    self.assertNotEqual(check(), 0)
                    path.write_text("{}", encoding="utf-8")

    def test_parallel_jobs_keep_failure_diagnostics(self) -> None:
        for job_id, step_name, artifact in [
            ("wpf-w4-acceptance", "Upload WPF W4 acceptance evidence", "wpf-w4-acceptance-evidence"),
            ("pilot-harness", "Upload pilot acceptance evidence", "pilot-acceptance-evidence"),
        ]:
            with self.subTest(job=job_id):
                upload = self.job(job_id).split(f"      - name: {step_name}\n", 1)[1]
                self.assertIn("        if: always()\n", upload)
                self.assertIn(f"          name: {artifact}\n", upload)
                self.assertIn("          if-no-files-found: ignore\n", upload)
                self.assertIn("          retention-days: 30\n", upload)

    def test_workflow_triggers_on_w4_browser_surfaces(self) -> None:
        for watched_path in [
            "src/Meridian.Ui/dashboard/package.json",
            "src/Meridian.Ui/dashboard/src/screens/**",
        ]:
            self.assertIn(watched_path, self.workflow)
        # WPF-only changes start Windows Desktop Build, which owns WPF W4 on automatic runs.
        for unwatched_path in ["src/Meridian.Wpf/**", "tests/Meridian.Wpf.Tests/**"]:
            self.assertNotIn(f'"{unwatched_path}"', self.workflow)

    def test_workflow_triggers_on_shared_golden_path_surfaces(self) -> None:
        for watched_path in [
            "src/Meridian.Application/Commands/LedgerCliCommand.cs",
            "src/Meridian.FinancialOperations/Ledger/TextJournal/**",
            "src/Meridian.Contracts/Workstation/**",
            "src/Meridian.Execution/**",
            "src/Meridian.Ledger/**",
            "src/Meridian.Strategies/**",
            "src/Meridian.Ui.Shared/**",
            "tests/Meridian.Tests/Application/Commands/LedgerCliCommandTests.cs",
        ]:
            self.assertIn(watched_path, self.workflow)


if __name__ == "__main__":
    unittest.main()
