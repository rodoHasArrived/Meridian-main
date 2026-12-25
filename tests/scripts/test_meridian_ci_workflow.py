from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch


REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOW_PATH = REPO_ROOT / ".github" / "workflows" / "meridian-ci.yml"


class MeridianCiWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.workflow = WORKFLOW_PATH.read_text(encoding="utf-8")

    def test_quality_gate_is_stable_aggregator(self) -> None:
        self.assertIn("quality-gate:", self.workflow)
        self.assertIn("name: quality-gate", self.workflow)
        self.assertIn("needs:", self.workflow)
        self.assertIn("- verify-dotnet", self.workflow)
        self.assertIn("- verify-browser", self.workflow)
        self.assertIn("- verify-docs-workflows", self.workflow)
        self.assertIn("Evaluate Meridian CI lanes", self.workflow)
        # The docs and workflow lanes share a job but still report as separate lanes.
        self.assertIn("for lane in verify-dotnet verify-browser verify-docs verify-workflows; do", self.workflow)

    def test_quality_gate_passes_only_when_every_lane_reports_success(self) -> None:
        import yaml
        step = yaml.load(self.workflow, Loader=yaml.BaseLoader)["jobs"]["quality-gate"]["steps"][0]
        green = {"DOTNET_LANE_DECISION": "true", "DOTNET_RESULT": "success", "BROWSER_RESULT": "success",
                 "DOCS_WORKFLOWS_JOB_RESULT": "success", "DOCS_RESULT": "success", "WORKFLOWS_RESULT": "success"}
        self.assertEqual(set(step["env"]), set(green))
        bash = shutil.which("bash")
        if bash is None:
            self.fail("bash is required to run the gate's script")

        def gate(**changes: str) -> int:
            with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
                environment = {**os.environ, **green, **changes, "GITHUB_STEP_SUMMARY": str(Path(directory) / "summary.md")}
                return subprocess.run([bash, "-c", step["run"]], env=environment, capture_output=True, check=False).returncode

        self.assertEqual(gate(), 0)
        self.assertEqual(gate(DOTNET_LANE_DECISION="false"), 0)
        for name in green:
            # An empty value is a lane whose output never arrived, for example a renamed step id.
            for value in ("", "failure", "cancelled", "skipped"):
                with self.subTest(name=name, value=value):
                    self.assertNotEqual(gate(**{name: value}), 0)

    def test_parallel_lanes_use_scripts_ci_named_lanes(self) -> None:
        for lane in ("verify-dotnet", "verify-browser", "verify-docs", "verify-workflows"):
            with self.subTest(lane=lane):
                self.assertIn(f"bash scripts/ci.sh --lane {lane}", self.workflow)

    def test_dotnet_lane_uses_bounded_test_concurrency_without_changing_gate(self) -> None:
        dotnet_job = self.workflow.split("  verify-dotnet:\n", 1)[1].split("  verify-browser:\n", 1)[0]
        self.assertIn('MERIDIAN_CI_TEST_MAX_PARALLEL: "2"', dotnet_job)
        self.assertIn("bash scripts/ci.sh --lane verify-dotnet", dotnet_job)
        self.assertNotIn("continue-on-error", dotnet_job)
        gate = self.workflow.split("  quality-gate:\n", 1)[1]
        self.assertIn("- verify-dotnet", gate)
        self.assertIn('if [[ "$result" != "success" ]]', gate)

    def test_lane_artifacts_are_uploaded(self) -> None:
        self.assertIn("artifacts/ci-summary/", self.workflow)
        self.assertIn("artifacts/build-logs/", self.workflow)
        self.assertIn("artifacts/test-results/dotnet/", self.workflow)
        self.assertIn("src/Meridian.Ui/wwwroot/workstation/", self.workflow)

    def test_browser_lane_runs_full_dashboard_contract_checks(self) -> None:
        self.assertIn("bash scripts/ci.sh --lane verify-browser", self.workflow)

        ci_script = (REPO_ROOT / "scripts" / "ci.sh").read_text(encoding="utf-8")
        self.assertIn("Generate UI contracts", ci_script)
        self.assertIn("npm --prefix src/Meridian.Ui/dashboard run lint", ci_script)
        self.assertIn("npm --prefix src/Meridian.Ui/dashboard run typecheck:strict", ci_script)
        self.assertIn("npm --prefix src/Meridian.Ui/dashboard run test", ci_script)

    def test_lanes_do_not_queue_behind_other_jobs(self):
        import yaml
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        jobs = workflow["jobs"]
        # Every job is a fresh hosted-runner queue wait, so the lanes run and report their
        # verdicts in one job each, with no builder or shard hop in front of them.
        for removed in ("build-workstation", "dotnet-shards", "browser-shards", "verify-docs", "verify-workflows",
                        "service-backed-integrations"):
            self.assertNotIn(removed, jobs)
        # Five jobs: three lane jobs (docs and workflows share one), the aggregator, and an
        # integration gate that runs the suites itself instead of waiting on two more jobs.
        self.assertEqual(set(jobs), {"verify-dotnet", "verify-browser", "verify-docs-workflows", "quality-gate",
                                     "integration-gate"})
        for job in ("verify-dotnet", "verify-browser", "verify-docs-workflows", "integration-gate"):
            with self.subTest(job=job):
                self.assertEqual(jobs[job]["name"], job)
                self.assertNotIn("needs", jobs[job])
                self.assertNotIn("if", jobs[job])

    def test_dotnet_lane_prepares_workstation_assets_before_msbuild(self):
        import yaml
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        steps = workflow["jobs"]["verify-dotnet"]["steps"]
        names = [step.get("name") for step in steps]
        # ensure-workstation-assets.py installs from the lockfile, builds and validates the
        # bundle inside the lane, so Node must be ready before it runs.
        self.assertLess(names.index("Set up Node.js"), names.index("Run .NET lane"))
        ci_script = (REPO_ROOT / "scripts" / "ci.sh").read_text(encoding="utf-8")
        lane = ci_script.split("verify_dotnet() {\n", 1)[1].split("\n}\n", 1)[0]
        self.assertLess(lane.index("build/scripts/ensure-workstation-assets.py"),
                        lane.index("dotnet restore Meridian.sln"))

    def test_dotnet_lane_classifies_changes_in_job_and_gate_requires_agreement(self):
        import yaml
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        job = workflow["jobs"]["verify-dotnet"]
        steps = {step["name"]: step for step in job["steps"]}
        detect = steps["Detect .NET changes"]
        self.assertEqual(detect["id"], "changes")
        self.assertIn("build/scripts/ci/detect-dotnet-changes.py", detect["run"])
        self.assertIn('echo "dotnet=true"', detect["run"])
        self.assertEqual(job["outputs"]["dotnet-required"], "${{ steps.changes.outputs.dotnet }}")
        # Only the change decision may skip work; never a cache or other signal.
        guard = "steps.changes.outputs.dotnet == 'true'"
        for name in ("Check out repository", "Set up .NET SDK", "Cache NuGet packages", "Run .NET lane"):
            self.assertEqual(steps[name]["if"], guard)
        for name in ("Require the complete roster", "Upload .NET lane artifacts"):
            self.assertEqual(steps[name]["if"], f"always() && {guard}")
        # No separate changes job: every lane would otherwise wait for one more runner.
        self.assertNotIn("changes", workflow["jobs"])
        gate = workflow["jobs"]["quality-gate"]["steps"][0]
        self.assertEqual(gate["env"]["DOTNET_LANE_DECISION"], "${{ needs.verify-dotnet.outputs.dotnet-required }}")
        self.assertIn('if [[ "$DOTNET_LANE_DECISION" != "true" && "$DOTNET_LANE_DECISION" != "false" ]]; then',
                      gate["run"])
        # integration-gate classifies with verify-dotnet's exact steps instead of waiting for it,
        # so a docs-only skip in one job can never disagree with the other.
        integration = {step["name"]: step for step in workflow["jobs"]["integration-gate"]["steps"]}
        for name in ("Check out PR history for change detection", "Detect .NET changes"):
            with self.subTest(step=name):
                self.assertEqual(integration[name], steps[name])
        self.assertEqual(workflow["jobs"]["integration-gate"]["outputs"]["dotnet-required"],
                         "${{ steps.changes.outputs.dotnet }}")

    def test_dotnet_lane_proves_the_complete_roster(self):
        import yaml
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        job = workflow["jobs"]["verify-dotnet"]
        self.assertEqual(job["env"]["MERIDIAN_CI_DOTNET_SHARD"], "1/1")
        steps = {step["name"]: step for step in job["steps"]}
        merge = steps["Require the complete roster"]["run"]
        self.assertIn("build/scripts/ci/merge-dotnet-shard-summaries.py", merge)
        self.assertIn("--expected-shards 1", merge)
        names = list(steps)
        self.assertLess(names.index("Run .NET lane"), names.index("Require the complete roster"))
        # Release promotion requires this exact evidence name for the lane.
        self.assertEqual(
            steps["Upload .NET lane artifacts"]["with"]["name"],
            "meridian-ci-dotnet-${{ github.run_number }}-${{ github.run_attempt }}",
        )
        self.assertNotIn("continue-on-error", str(job))

    @unittest.skipUnless(shutil.which("bash"), "requires bash")
    def test_lane_evidence_keeps_the_original_summary_without_a_second_copy_of_results(self):
        import yaml
        jobs = yaml.load(self.workflow, Loader=yaml.BaseLoader)["jobs"]
        cases = (
            ("verify-dotnet", "Require the complete roster", "python build/", "dotnet",
             ("ci-dotnet-test-summary.json", "ci-dotnet-test-summary.md"), "core/core.trx",
             "artifacts/dotnet-shards/shard-1/dotnet", "artifacts/dotnet-shards/"),
            ("verify-browser", "Require every dashboard test file", "node src/", "browser",
             ("summary.json", "summary.md"), "run-1/batch-1.json",
             "artifacts/browser-shards/shard-1/artifacts/test-results/browser", "artifacts/browser-shards/"),
        )
        for job, step_name, merge_command, lane, summaries, result, kept, uploaded in cases:
            steps = {step["name"]: step for step in jobs[job]["steps"]}
            staging, merge = steps[step_name]["run"].split(merge_command, 1)
            self.assertIn("--expected-shards 1", merge)
            upload = next(step for name, step in steps.items() if name.startswith("Upload "))
            paths = upload["with"]["path"].split()
            # The lane results and the original summary both stay in the uploaded evidence.
            self.assertIn(f"artifacts/test-results/{lane}/", paths)
            self.assertIn(uploaded, paths)
            for present in (True, False):
                with self.subTest(job=job, summary_present=present), \
                        tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
                    root = Path(directory)
                    source = root / "artifacts/test-results" / lane
                    (source / result).parent.mkdir(parents=True)
                    (source / result).write_text("result")
                    if present:
                        for name in summaries:
                            (source / name).write_text(f"original {name}")
                    subprocess.run(["bash", "-c", staging], cwd=root, check=True)
                    copied = {path.name: path.read_text() for path in (root / uploaded).rglob("*") if path.is_file()}
                    # A lane that produced no summary stages none, so the merge still rejects it.
                    self.assertEqual(copied, {name: f"original {name}" for name in summaries} if present else {})
                    self.assertTrue((root / kept).is_dir())
                    self.assertTrue((source / result).is_file())

    def provider_repeat_step(self):
        import yaml
        job = yaml.load(self.workflow, Loader=yaml.BaseLoader)["jobs"]["verify-dotnet"]
        step = next(step for step in job["steps"]
                    if step.get("name") == "Repeat and reproduce offline provider certification")
        lines = step["run"].splitlines()
        start = next(index for index, line in enumerate(lines) if line.startswith("python - <<'PY'")) + 1
        script = "\n".join(lines[start:lines.index("PY", start)])
        return job, step, script

    def test_provider_repetition_runs_after_roster_and_retains_existing_artifact_contract(self):
        job, step, _ = self.provider_repeat_step()
        names = [entry.get("name") for entry in job["steps"]]
        self.assertLess(names.index("Require the complete roster"), names.index(step["name"]))
        self.assertLess(names.index(step["name"]), names.index("Upload .NET lane artifacts"))
        self.assertEqual(step["if"], "success() && steps.changes.outputs.dotnet == 'true'")
        self.assertEqual(step["timeout-minutes"], "15")
        self.assertIn("set -euo pipefail", step["run"])
        self.assertIn("tee artifacts/build-logs/provider-certification-repeat.log", step["run"])
        upload = next(entry for entry in job["steps"] if entry.get("name") == "Upload .NET lane artifacts")
        self.assertIn("artifacts/provider-certification/", upload["with"]["path"].splitlines())
        self.assertEqual(upload["with"]["retention-days"], "14")
        self.assertNotIn("continue-on-error", str(job))

    def test_provider_repetition_selects_passed_negative_control_and_propagates_runner_exit(self):
        _, _, script = self.provider_repeat_step()
        packets = [
            {"sampleCount": 12},
            {"Report": {"Capability": "edgar-admission-known-defects-v1", "Purpose": "NegativeControl", "Outcome": "Passed"}},
        ]
        paths = [Path("artifacts/provider-certification/metrics.json"), Path("artifacts/provider-certification/replay.json")]
        for code in (0, 7):
            with self.subTest(code=code), patch.object(Path, "glob", return_value=iter(paths)), \
                    patch.object(Path, "read_text", side_effect=[json.dumps(packet) for packet in packets]), \
                    patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], code)) as run:
                with self.assertRaises(SystemExit) as exited:
                    exec(compile(script, str(WORKFLOW_PATH), "exec"), {})
                self.assertEqual(exited.exception.code, code)
                run.assert_called_once_with([
                    sys.executable, "scripts/dev/run-provider-certification.py",
                    "--output", "artifacts/provider-certification/repeated",
                    "--configuration", "Release", "--repeats", "2", "--reproduce", str(paths[1]),
                ], check=False)

    def test_provider_repetition_refuses_missing_duplicate_or_reclassified_baseline(self):
        _, _, script = self.provider_repeat_step()
        report = {"Capability": "edgar-admission-known-defects-v1", "Purpose": "NegativeControl", "Outcome": "Passed"}
        cases = (
            ([], "exactly one"),
            ([report, report], "exactly one"),
            ([dict(report, Purpose="CapabilityCertification")], "Passed NegativeControl"),
            ([dict(report, Outcome="Failed")], "Passed NegativeControl"),
            ([dict(report, Outcome="Incomplete")], "Passed NegativeControl"),
        )
        for reports, message in cases:
            paths = [Path(f"artifacts/provider-certification/packet-{index}.json") for index in range(len(reports))]
            with self.subTest(reports=reports), patch.object(Path, "glob", return_value=iter(paths)), \
                    patch.object(Path, "read_text", side_effect=[json.dumps({"Report": item}) for item in reports]), \
                    patch.object(subprocess, "run") as run:
                with self.assertRaisesRegex(SystemExit, message):
                    exec(compile(script, str(WORKFLOW_PATH), "exec"), {})
                run.assert_not_called()

    def test_first_dotnet_shard_owns_static_checks_and_unsharded_runs_keep_them(self) -> None:
        ci_script = (REPO_ROOT / "scripts" / "ci.sh").read_text(encoding="utf-8")
        lane = ci_script.split("verify_dotnet() {\n", 1)[1].split("\n}\n", 1)[0]
        self.assertIn('if [[ "$dotnet_shard_index" -le 1 ]]; then\n    verify_dotnet_static', lane)
        self.assertIn("dotnet restore Meridian.sln", lane)
        self.assertIn("build/scripts/ci/run-dotnet-ci-tests.py", lane)
        static = ci_script.split("verify_dotnet_static() {\n", 1)[1].split("\n}\n", 1)[0]
        self.assertIn("dotnet format whitespace Meridian.sln --verify-no-changes", static)
        self.assertIn("dotnet build Meridian.WebWorkstation.slnf", static)
        self.assertIn("check-file-size.py", static)
        # Unset means the whole lane: parse_lane_shard reports index 0 for it.
        self.assertIn('dotnet_shard_index="$(parse_lane_shard MERIDIAN_CI_DOTNET_SHARD verify-dotnet)" || exit 2', ci_script)

    def test_browser_lane_proves_every_test_file(self):
        import yaml
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        job = workflow["jobs"]["verify-browser"]
        self.assertEqual(job["env"]["MERIDIAN_CI_BROWSER_SHARD"], "1/1")
        steps = {step["name"]: step for step in job["steps"]}
        # The browser lane always runs: no change classification may skip any step.
        self.assertNotIn("if", steps["Run browser workstation lane"])
        merge = steps["Require every dashboard test file"]
        self.assertEqual(merge["if"], "always()")
        self.assertIn("src/Meridian.Ui/dashboard/scripts/merge-vitest-shards.mjs", merge["run"])
        self.assertIn("--expected-shards 1", merge["run"])
        upload = steps["Upload browser lane artifacts"]
        self.assertEqual(upload["if"], "always()")
        # Release promotion requires this exact evidence name for the lane.
        self.assertEqual(upload["with"]["name"],
                         "meridian-ci-browser-${{ github.run_number }}-${{ github.run_attempt }}")
        self.assertNotIn("continue-on-error", str(job))

    def test_first_browser_shard_owns_static_checks_and_unsharded_runs_keep_them(self) -> None:
        ci_script = (REPO_ROOT / "scripts" / "ci.sh").read_text(encoding="utf-8")
        lane = ci_script.split("verify_browser() {\n", 1)[1].split("\n}\n", 1)[0]
        guarded = lane.split('if [[ "$browser_shard_index" -le 1 ]]; then\n')
        self.assertEqual(len(guarded), 3)
        # Every shard installs from the lockfile, generates contracts and runs its tests.
        for always in ("npm --prefix src/Meridian.Ui/dashboard ci --include=optional", "Generate UI contracts"):
            self.assertIn(always, guarded[0])
        between = guarded[1].split("\n  fi\n", 1)
        self.assertIn("run lint", between[0])
        self.assertIn("run typecheck:strict", between[0])
        self.assertIn("npm --prefix src/Meridian.Ui/dashboard run test", between[1])
        self.assertIn('-- --shard ${MERIDIAN_CI_BROWSER_SHARD}', between[1])
        self.assertIn("run build", between[0])
        self.assertIn("check-workstation-assets.py", guarded[2])
        self.assertIn("check-workstation-assets.py", guarded[2])
        self.assertIn('browser_shard_index="$(parse_lane_shard MERIDIAN_CI_BROWSER_SHARD verify-browser)" || exit 2', ci_script)
        # The runner and the verdict share one definition of the test-file roster.
        scripts = REPO_ROOT / "src" / "Meridian.Ui" / "dashboard" / "scripts"
        for name in ("run-vitest-stable.mjs", "merge-vitest-shards.mjs"):
            self.assertIn('from "./vitest-files.mjs"', (scripts / name).read_text(encoding="utf-8"))

    def test_docs_lane_keeps_subset_receipt_out_of_tracked_status_docs(self) -> None:
        ci_script = (REPO_ROOT / "scripts" / "ci.sh").read_text(encoding="utf-8")

        self.assertIn('handoff_summary_json="${ci_summary_dir}/ai-handoff-docs-automation-summary.json"', ci_script)
        self.assertIn('--summary-json "$handoff_summary_json"', ci_script)
        self.assertNotIn("--json-output docs/status/docs-automation-summary.json", ci_script)

    def test_promtool_checksum_is_verified_before_extracting_or_running_download(self) -> None:
        install = self.workflow.split("      - name: Install promtool\n", 1)[1].split("      - name:", 1)[0]
        self.assertIn('PROMETHEUS_VERSION: "3.1.0"', install)
        self.assertIn("9a9d1e115d1745826b13aec3f1409780b9fcf1d4206746cb4faee46ca5add70c", install)
        self.assertLess(install.index("sha256sum --check"), install.index("tar -xzf"))
        self.assertIn("set -euo pipefail", install)


if __name__ == "__main__":
    unittest.main()
