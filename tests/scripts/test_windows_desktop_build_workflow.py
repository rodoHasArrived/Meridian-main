from __future__ import annotations

import posixpath
import re
import unittest
from pathlib import Path

import yaml


REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOW_PATH = REPO_ROOT / ".github" / "workflows" / "windows-desktop-build.yml"


class WindowsDesktopBuildWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.workflow = WORKFLOW_PATH.read_text(encoding="utf-8")

    def test_workflow_uses_isolated_wpf_validation_script(self) -> None:
        self.assertIn("Run isolated Windows validation", self.workflow)
        self.assertIn("python build/scripts/ci/run-windows-ci-tests.py", self.workflow)
        self.assertIn("artifacts/wpf-validation/windows-desktop-build", self.workflow)
        self.assertNotIn("dotnet test tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj", self.workflow)

    def test_smoke_publish_is_conditionally_gated(self) -> None:
        self.assertIn("Decide desktop smoke publish", self.workflow)
        self.assertIn("steps.desktop-smoke.outputs.run == 'true'", self.workflow)
        self.assertIn("run_smoke_publish:", self.workflow)
        self.assertIn("fetch-depth: 2", self.workflow)
        self.assertIn('"HEAD^1" "HEAD^2"', self.workflow)
        self.assertIn("git fetch origin $env:BASE_REF --depth=100", self.workflow)
        self.assertIn("git diff --name-only", self.workflow)
        self.assertIn("^build/scripts/(publish|install)/", self.workflow)

    def test_pr_smoke_publish_ignores_ordinary_wpf_source_changes(self) -> None:
        # The validation build already compiles src/Meridian.Wpf; only publish-shaping project
        # files repeat the win-x64 publish on a PR. Nightly and manual runs still always publish.
        self.assertIn("'^src/Meridian\\.Wpf/[^/]+\\.(csproj|props|targets)$',", self.workflow)
        self.assertNotIn("'^src/Meridian\\.Wpf/',", self.workflow)

    def test_only_non_pr_runs_save_the_nuget_cache(self) -> None:
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        setup = next(step for step in workflow["jobs"]["desktop"]["steps"]
                     if step.get("uses") == "./.github/actions/setup-dotnet-nuget")
        self.assertEqual(setup["with"]["save-cache"], "${{ github.event_name != 'pull_request' }}")
        action = yaml.load((REPO_ROOT / ".github/actions/setup-dotnet-nuget/action.yml").read_text(encoding="utf-8"),
                           Loader=yaml.BaseLoader)
        # Other adopters keep saving by default.
        self.assertEqual(action["inputs"]["save-cache"]["default"], "true")
        steps = {step.get("id"): step for step in action["runs"]["steps"]}
        self.assertTrue(steps["nuget"]["uses"].startswith("actions/cache@"))
        self.assertTrue(steps["nuget-restore"]["uses"].startswith("actions/cache/restore@"))
        self.assertEqual(steps["nuget"]["with"]["key"], steps["nuget-restore"]["with"]["key"])
        self.assertEqual(steps["nuget"]["with"]["path"], steps["nuget-restore"]["with"]["path"])

    def test_validation_artifact_is_uploaded_on_every_run(self) -> None:
        self.assertIn("Upload WPF validation artifacts", self.workflow)
        self.assertIn("if: always()", self.workflow)
        self.assertIn("windows-desktop-validation-${{ github.run_number }}", self.workflow)

    def test_only_successful_smoke_binaries_have_shorter_retention(self) -> None:
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        steps = workflow["jobs"]["desktop"]["steps"]
        uploads = {
            step["name"]: step for step in steps
            if step.get("uses", "").startswith("actions/upload-artifact@")
        }
        validation = uploads["Upload WPF validation artifacts"]
        smoke = uploads["Upload desktop smoke publish artifacts"]
        self.assertEqual(validation["if"], "always()")
        self.assertEqual(validation["with"]["retention-days"], "14")
        self.assertEqual(smoke["if"], "always()")
        self.assertEqual(smoke["with"]["path"], "artifacts/publish/desktop-smoke/")
        self.assertEqual(smoke["with"]["retention-days"], "${{ job.status == 'success' && 7 || 14 }}")
        # Retention must not replace publishing or the executable existence gate.
        for name in ("Restore WPF publish graph", "Smoke publish WPF app", "Confirm desktop executable"):
            step = next(step for step in steps if step.get("name") == name)
            self.assertEqual(step["if"], "steps.desktop-smoke.outputs.run == 'true'")
            self.assertNotIn("continue-on-error", step)
            self.assertLess(steps.index(step), steps.index(smoke))

    def test_path_filters_include_workflow_and_validation_scripts(self) -> None:
        self.assertIn('"scripts/dev/validate-wpf-dev.ps1"', self.workflow)
        self.assertIn('"scripts/dev/SharedBuild.ps1"', self.workflow)
        self.assertIn('".github/workflows/windows-desktop-build.yml"', self.workflow)

    def test_shared_setup_action_changes_trigger_windows_validation(self) -> None:
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        for event in ("pull_request",):
            with self.subTest(event=event):
                self.assertIn(".github/actions/setup-dotnet-nuget/**", workflow["on"][event]["paths"])

    def test_main_is_validated_nightly_not_on_every_push(self) -> None:
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        # Every merge started a Windows run that the next merge cancelled.
        self.assertNotIn("push", workflow["on"])
        self.assertIn("schedule", workflow["on"])
        # The nightly run takes over the smoke publish that main pushes used to perform.
        self.assertIn("if ($env:EVENT_NAME -eq 'schedule') {", self.workflow)

    def test_launcher_changes_trigger_windows_validation(self) -> None:
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        for event in ("pull_request",):
            with self.subTest(event=event):
                self.assertIn("src/Meridian.Launcher/**", workflow["on"][event]["paths"])


    def test_pull_requests_trigger_only_wpf_facing_and_windows_only_test_sources(self) -> None:
        # PRs no longer start this ~20-minute Windows job for every library in WPF's graph.
        # They run for the WPF-facing projects, the sources whose tests run only here, and the
        # Windows test projects themselves. The remaining graph is validated nightly.
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        project_paths = {
            path for path in workflow["on"]["pull_request"]["paths"]
            if path.startswith(("src/", "tests/"))
        }
        self.assertEqual(project_paths, {
            "src/Meridian.Launcher/**",
            "src/Meridian.LifecycleSupervisor/**",
            "src/Meridian.Setup/**",
            "src/Meridian.Ui.Services/**",
            "src/Meridian.Ui.Shared/**",
            "src/Meridian.Workstation.Abstractions/**",
            "src/Meridian.Wpf/**",
            "tests/Meridian.LifecycleSupervisor.Tests/**",
            "tests/Meridian.Setup.Tests/**",
            "tests/Meridian.TestSupport/**",
            "tests/Meridian.Wpf.Tests/**",
        })

    def test_windows_only_test_projects_and_their_direct_sources_trigger_on_pull_requests(self) -> None:
        # Supervisor and setup tests run on no other lane, so their own projects must stay on
        # the PR trigger even though deeper shared libraries moved to nightly.
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        paths = set(workflow["on"]["pull_request"]["paths"])
        shared_graph = {"src/Meridian.Contracts", "src/Meridian.Reporting"}
        for project in ("tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj",
                        "tests/Meridian.LifecycleSupervisor.Tests/Meridian.LifecycleSupervisor.Tests.csproj",
                        "tests/Meridian.Setup.Tests/Meridian.Setup.Tests.csproj"):
            text = (REPO_ROOT / project).read_text(encoding="utf-8")
            directories = {posixpath.dirname(project)} | {
                posixpath.dirname(posixpath.normpath(posixpath.join(posixpath.dirname(project), ref.replace("\\", "/"))))
                for ref in re.findall(r'ProjectReference\s+Include="([^"]+)"', text)
            }
            for directory in sorted(directories - shared_graph):
                with self.subTest(project=project, directory=directory):
                    self.assertIn(f"{directory}/**", paths)

    def test_every_wpf_graph_project_is_still_validated_nightly(self) -> None:
        # Projects dropped from the PR trigger are covered by the scheduled main run, which
        # builds the whole graph with no path filter.
        workflow = yaml.load(self.workflow, Loader=yaml.BaseLoader)
        self.assertIn("schedule", workflow["on"])
        self.assertNotIn("paths", workflow["on"]["schedule"][0])
        self.assertIn("workflow_dispatch", workflow["on"])

if __name__ == "__main__":
    unittest.main()
