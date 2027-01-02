import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from urllib.parse import parse_qs, unquote, urlsplit

import yaml

from tests.scripts.workflow_assertions import assert_pinned_action


REPO_ROOT = Path(__file__).resolve().parents[2]
WEB_SCREENSHOT_CAPTURE_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "web-screenshot-capture.yml"
DESKTOP_SCREENSHOT_CAPTURE_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "desktop-screenshot-capture.yml"
DESKTOP_WORKFLOW_RUNNER_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "desktop-workflow-runner.yml"
RUN_DESKTOP_WORKFLOW_SCRIPT = REPO_ROOT / "scripts" / "dev" / "run-desktop-workflow.ps1"
CAPTURE_DESKTOP_SCREENSHOTS_SCRIPT = REPO_ROOT / "scripts" / "dev" / "capture-desktop-screenshots.ps1"
WEB_SCREENSHOT_ROUTES = REPO_ROOT / "scripts" / "dev" / "web-screenshot-routes.json"
WEB_SCREENSHOT_FIXTURES = REPO_ROOT / "scripts" / "dev" / "web-screenshot-fixtures.json"
WEB_SCREENSHOT_CAPTURE_SCRIPT = REPO_ROOT / "scripts" / "dev" / "capture-web-screenshots.mjs"
DESKTOP_WORKFLOWS = REPO_ROOT / "scripts" / "dev" / "desktop-workflows.json"
DESKTOP_SCREENSHOT_PROFILE = REPO_ROOT / "scripts" / "dev" / "workflow-profiles" / "screenshot-catalog.json"
WORKSTATION_ROUTE_CATALOG = REPO_ROOT / "src" / "Meridian.Ui" / "dashboard" / "src" / "lib" / "workspace.ts"
WORKSTATION_APP_SHELL = REPO_ROOT / "src" / "Meridian.Ui" / "dashboard" / "src" / "app.tsx"
ACCOUNTING_SCENARIO_PAYLOAD = REPO_ROOT / "src" / "Meridian.Ui" / "dashboard" / "src" / "scenarios" / "accounting-payload.ts"
WEB_SCREENSHOT_SCENARIOS = REPO_ROOT / "scripts" / "dev" / "web-screenshot-scenarios.mjs"


class RefreshScreenshotsWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        # Mirrors are build outputs. Render this fixture through the owning generator
        # so this tooling test also runs before npm has prepared a clean checkout.
        generator_path = REPO_ROOT / "build" / "scripts" / "generate-ui-api-routes-ts.py"
        spec = importlib.util.spec_from_file_location("screenshot_fixture_api_routes", generator_path)
        generator = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(generator)
        cls.api_routes_source = generator.render(generator.extract_routes(generator.SOURCE_FILE.read_text(encoding="utf-8")))
        cls.web_workflow = WEB_SCREENSHOT_CAPTURE_WORKFLOW.read_text(encoding="utf-8")
        install_action = yaml.load(
            (REPO_ROOT / ".github" / "actions" / "install-playwright-chromium" / "action.yml").read_text(encoding="utf-8"),
            Loader=yaml.BaseLoader,
        )
        cls.install_action_run = install_action["runs"]["steps"][0]["run"]
        cls.desktop_screenshot_workflow = DESKTOP_SCREENSHOT_CAPTURE_WORKFLOW.read_text(encoding="utf-8")
        cls.desktop_workflow_runner = DESKTOP_WORKFLOW_RUNNER_WORKFLOW.read_text(encoding="utf-8")
        cls.run_desktop_workflow_script = RUN_DESKTOP_WORKFLOW_SCRIPT.read_text(encoding="utf-8")
        cls.capture_desktop_screenshots_script = CAPTURE_DESKTOP_SCREENSHOTS_SCRIPT.read_text(encoding="utf-8")
        cls.web_screenshot_routes = json.loads(WEB_SCREENSHOT_ROUTES.read_text(encoding="utf-8"))
        cls.web_screenshot_fixtures = json.loads(WEB_SCREENSHOT_FIXTURES.read_text(encoding="utf-8"))
        cls.web_screenshot_capture_script = WEB_SCREENSHOT_CAPTURE_SCRIPT.read_text(encoding="utf-8")
        cls.desktop_workflows = json.loads(DESKTOP_WORKFLOWS.read_text(encoding="utf-8"))
        cls.workstation_route_catalog = WORKSTATION_ROUTE_CATALOG.read_text(encoding="utf-8")
        cls.workstation_app_shell = WORKSTATION_APP_SHELL.read_text(encoding="utf-8")
        cls.accounting_scenario_payload = ACCOUNTING_SCENARIO_PAYLOAD.read_text(encoding="utf-8")
        cls.web_screenshot_scenarios = WEB_SCREENSHOT_SCENARIOS.read_text(encoding="utf-8")

    def test_web_screenshot_job_installs_optional_native_packages(self) -> None:
        self.assertIn("run: npm ci --prefix src/Meridian.Ui/dashboard --include=optional", self.web_workflow)
        self.assertIn("cache-dependency-path: src/Meridian.Ui/dashboard/package-lock.json", self.web_workflow)
        self.assertIn("find \"$OUTPUT_DIR\" -maxdepth 1 -type f -name '*.png' -delete", self.web_workflow)
        self.assertIn("scripts/dev/validate-screenshot-captures.py", self.web_workflow)
        self.assertIn("--surface web", self.web_workflow)
        self.assertIn("--require-fresh", self.web_workflow)
        self.assertNotIn("pull-requests: write", self.web_workflow)
        pull_request = assert_pinned_action(
            self, self.web_workflow, "capture-web-screenshots", "peter-evans/create-pull-request"
        )
        checkout = assert_pinned_action(self, self.web_workflow, "capture-web-screenshots", "actions/checkout")
        self.assertEqual(checkout.get("with", {}).get("persist-credentials"), "false")
        capture_step = self.web_workflow.split("- name: Capture web screenshots", 1)[1].split(
            "- name: Validate web screenshot captures", 1
        )[0]
        self.assertNotIn("continue-on-error: true", capture_step)
        self.assertNotIn("continue-on-error: true", self.web_workflow)
        self.assertEqual(
            pull_request.get("if"),
            "${{ success() && (inputs.create_pr || github.event_name == 'schedule') && steps.validate_web.outcome == 'success'"
            " && github.ref == format('refs/heads/{0}', github.event.repository.default_branch) }}",
        )
        self.assertEqual(
            pull_request.get("with", {}).get("branch"),
            "automation/web-screenshot-capture-${{ github.run_id }}-${{ github.run_attempt }}",
        )
        self.assertEqual(pull_request.get("with", {}).get("base"), "${{ github.event.repository.default_branch }}")
        self.assertEqual(pull_request.get("with", {}).get("title"), "chore: refresh web workstation screenshot catalog")
        # The clean, lockfile-pinned install must not regress back to a mutable
        # `npm install`, which can silently drift the dependency tree in CI.
        self.assertNotIn("npm install --prefix", self.web_workflow)
        self.assertNotIn("git push", self.web_workflow)
        self.assertNotIn("<<<<<<<", self.web_workflow)
        self.assertNotIn(">>>>>>>", self.web_workflow)

    def test_web_screenshot_jobs_reuse_browser_cache_without_waiting_for_capture_success(self) -> None:
        workflow = yaml.load(self.web_workflow, Loader=yaml.BaseLoader)
        for job_name, job in workflow["jobs"].items():
            with self.subTest(job=job_name):
                steps = job["steps"]
                version = next(step for step in steps if step.get("id") == "playwright_version")
                restore = assert_pinned_action(self, self.web_workflow, job_name, "actions/cache/restore")
                save = assert_pinned_action(self, self.web_workflow, job_name, "actions/cache/save")
                install = next(step for step in steps if step.get("id") == "install_playwright")
                capture = next(step for step in steps if step.get("id") == "capture_web")

                self.assertIn("node_modules/playwright/package.json", version["run"])
                self.assertIn(".version", version["run"])
                self.assertIn('"$GITHUB_OUTPUT"', version["run"])
                self.assertLess(steps.index(version), steps.index(restore))
                key = restore["with"]["key"]
                for component in ("runner.os", "runner.arch", "steps.playwright_version.outputs.version", "chromium-headless-shell"):
                    self.assertIn(component, key)
                self.assertNotIn("hashFiles", key, "Unrelated dependency updates must not invalidate the browser cache")
                self.assertNotIn("restore-keys", restore["with"], "Do not restore browsers for a different Playwright version")
                self.assertEqual(restore["with"]["path"], "~/.cache/ms-playwright")
                self.assertEqual(save["with"]["path"], restore["with"]["path"])
                self.assertEqual(save["with"]["key"], "${{ steps.playwright_cache.outputs.cache-primary-key }}")
                self.assertEqual(
                    save["if"],
                    "${{ steps.playwright_cache.outputs.cache-hit != 'true' && steps.install_playwright.outcome == 'success' }}",
                )
                self.assertLess(steps.index(restore), steps.index(install))
                self.assertLess(steps.index(install), steps.index(save))
                self.assertLess(steps.index(save), steps.index(capture), "A route failure must not prevent caching a verified browser install")
                self.assertNotIn("if", install, "Verify the installed browser even on a cache hit")
                self.assertEqual(install["uses"], "./.github/actions/install-playwright-chromium")

    def test_web_screenshot_jobs_keep_clean_installs_and_use_headless_browser_only(self) -> None:
        workflow = yaml.load(self.web_workflow, Loader=yaml.BaseLoader)
        for job_name, job in workflow["jobs"].items():
            with self.subTest(job=job_name):
                steps = job["steps"]
                dependencies = next(step for step in steps if step.get("name") == "Install dashboard dependencies")
                self.assertTrue(dependencies["run"].startswith("npm ci "))
                for flag in ("--include=optional", "--prefer-offline", "--no-fund", "--timing"):
                    self.assertIn(flag, dependencies["run"])
                self.assertNotIn("--no-audit", dependencies["run"])
                install = next(step for step in steps if step.get("id") == "install_playwright")
                self.assertEqual(install["uses"], "./.github/actions/install-playwright-chromium")
                self.assertIn("playwright install chromium --only-shell", self.install_action_run)
                self.assertIn('timeout "$install_timeout_seconds"', self.install_action_run)
                self.assertIn('attempt=$((attempt + 1))', self.install_action_run)
                self.assertTrue(any("playwright install-deps chromium" in step.get("run", "") for step in steps))

    def test_web_screenshot_jobs_use_bounded_capture_workers(self) -> None:
        workflow = yaml.load(self.web_workflow, Loader=yaml.BaseLoader)
        self.assertEqual(workflow["env"]["CAPTURE_WORKERS"], "2")
        for job_name, job in workflow["jobs"].items():
            with self.subTest(job=job_name):
                capture = next(step for step in job["steps"] if step.get("id") == "capture_web")
                self.assertIn('--workers "$CAPTURE_WORKERS"', capture["run"])

    def test_desktop_screenshot_job_runs_capture_script_and_keeps_artifacts(self) -> None:
        self.assertIn("scripts/dev/capture-desktop-screenshots.ps1", self.desktop_screenshot_workflow)
        self.assertIn("scripts/dev/validate-screenshot-captures.py", self.desktop_screenshot_workflow)
        self.assertIn("--surface desktop", self.desktop_screenshot_workflow)
        self.assertIn("--require-fresh", self.desktop_screenshot_workflow)
        self.assertNotIn("continue-on-error: true", self.desktop_screenshot_workflow)
        self.assertIn(
            "if: ${{ success() && (inputs.create_pr || github.event_name == 'schedule')"
            " && github.ref == format('refs/heads/{0}', github.event.repository.default_branch) }}",
            self.desktop_screenshot_workflow,
        )
        self.assertIn("name: desktop-screenshots-complete-${{ github.run_number }}", self.desktop_screenshot_workflow)

    def test_desktop_screenshots_keep_one_complete_archive_including_failure_evidence(self) -> None:
        workflow = yaml.load(self.desktop_screenshot_workflow, Loader=yaml.BaseLoader)
        steps = workflow["jobs"]["capture-screenshots"]["steps"]
        uploads = [step for step in steps if step.get("uses", "").startswith("actions/upload-artifact@")]
        self.assertEqual(len(uploads), 1, "Catalog PNGs must not be uploaded twice")
        upload = uploads[0]
        self.assertEqual(upload["if"], "${{ always() }}")
        self.assertEqual(upload["with"]["path"], "artifacts/desktop-screenshot-capture/all-screenshots/")
        self.assertEqual(upload["with"]["retention-days"], "14")
        prepare = next(step for step in steps if step.get("name") == "Prepare complete screenshot artifact")
        self.assertEqual(prepare["if"], "${{ always() }}")
        self.assertLess(steps.index(prepare), steps.index(upload))
        for required in (
            'Copy-ScreenshotSet -SourceRoot $env:CAPTURE_DIR -Bucket "catalog"',
            'Copy-ScreenshotSet -SourceRoot "artifacts/desktop-workflows" -Bucket "workflow-runs"',
            "screenshot-artifact-manifest.json",
        ):
            self.assertIn(required, prepare["run"])

    def test_desktop_screenshot_wrapper_uses_fresh_artifact_root_by_default(self) -> None:
        self.assertIn("[string]$OutputRoot", self.capture_desktop_screenshots_script)
        self.assertIn("capture-{0}-{1}", self.capture_desktop_screenshots_script)
        self.assertIn("'-OutputRoot', $workflowArtifactRoot", self.capture_desktop_screenshots_script)
        self.assertIn("'-ScreenshotDirectory', $screenshotDirectory", self.capture_desktop_screenshots_script)
        self.assertNotIn("'-OutputRoot', 'artifacts/desktop-workflows'", self.capture_desktop_screenshots_script)

    def test_desktop_catalog_run_bundles_are_inside_generic_runner_artifact_upload(self) -> None:
        profile = json.loads(DESKTOP_SCREENSHOT_PROFILE.read_text(encoding="utf-8"))
        output_root = (REPO_ROOT / profile["screenshots"]["outputRoot"]).resolve()
        workflow = yaml.load(self.desktop_workflow_runner, Loader=yaml.BaseLoader)
        upload_roots = [
            (REPO_ROOT / path.strip()).resolve()
            for step in workflow["jobs"]["run-workflow"]["steps"]
            if step.get("uses", "").startswith("actions/upload-artifact@")
            for path in step["with"]["path"].splitlines()
            if path.strip()
        ]

        self.assertTrue(
            any(output_root.is_relative_to(upload_root) for upload_root in upload_roots),
            f"Catalog run bundles at {output_root} would be omitted from uploads {upload_roots}",
        )
        catalog = next(workflow for workflow in self.desktop_workflows["workflows"] if workflow["name"] == "screenshot-catalog")
        self.assertEqual(catalog["publish"]["directory"], "docs/screenshots/desktop")

    def test_desktop_workflow_runner_exposes_manual_capture_workflows(self) -> None:
        self.assertIn("manual-data", self.desktop_workflow_runner)
        self.assertIn("manual-strategy-and-trading", self.desktop_workflow_runner)
        self.assertIn("manual-accounting", self.desktop_workflow_runner)
        self.assertIn("scripts/dev/run-desktop-workflow.ps1", self.desktop_workflow_runner)

    def test_desktop_workflow_runner_generates_full_manual(self) -> None:
        workflow = yaml.load(self.desktop_workflow_runner, Loader=yaml.BaseLoader)
        options = workflow["on"]["workflow_dispatch"]["inputs"]["workflow"]["options"]
        self.assertIn("full-manual", options)
        steps = workflow["jobs"]["run-workflow"]["steps"]
        manual = next(step for step in steps if "generate-desktop-user-manual.ps1" in step.get("run", ""))
        self.assertEqual(manual["if"], "inputs.workflow == 'full-manual'")
        runner = next(step for step in steps if "run-desktop-workflow.ps1" in step.get("run", ""))
        self.assertEqual(runner["if"], "inputs.workflow != 'full-manual'")
        upload = next(step for step in steps if step.get("uses", "").startswith("actions/upload-artifact@"))
        self.assertIn("artifacts/desktop-manuals/", upload["with"]["path"])

    def test_desktop_strategy_runs_workflows_use_canonical_checklist_id(self) -> None:
        serialized = json.dumps(self.desktop_workflows)

        self.assertIn("desktop-screen-strategy-runs", serialized)
        self.assertNotIn("desktop-screen-strategy-research", serialized)

    def test_desktop_workflow_script_contains_context_selection_automation_elements(self) -> None:
        self.assertIn("ContextSelectionHint", self.run_desktop_workflow_script)
        self.assertIn("ContextSelectionHintButton", self.run_desktop_workflow_script)
        self.assertIn("SwitchContextButton", self.run_desktop_workflow_script)
        self.assertIn("Invoke-AutomationButton -Button $switchContextButton -Description 'switch context'", self.run_desktop_workflow_script)

    def test_web_screenshot_routes_cover_workstation_route_catalog_pages(self) -> None:
        captures = self.web_screenshot_routes.get("captures", [])
        captured_paths = {
            self.screenshot_coverage_path(capture.get("path"))
            for capture in captures
            if capture.get("path")
        }
        route_catalog = self.extract_workstation_route_catalog()

        compatibility_redirect_routes = {
            "accountingTrialBalanceLegacy",
            "dataAlertsLegacy",
            "dataSecurityMasterLegacy",
            "dataWatchlistLegacy",
            "settingsIntegrations",
            "settingsFeatureCoverage",
            "settingsAlpacaProviderSetup",
            "settingsBackendCapabilityCoverage",
            "settingsDiagnosticEndpoints",
            "strategyFormulaWorkbenchLegacy",
        }
        expected_paths = {
            self.screenshot_coverage_path(path)
            for key, path in route_catalog.items()
            if key not in compatibility_redirect_routes
        }
        expected_paths.add("/")

        missing_paths = sorted(
            expected for expected in expected_paths
            if not any(self.screenshot_route_matches(expected, captured) for captured in captured_paths)
        )
        self.assertEqual([], missing_paths, f"Missing web screenshot routes: {missing_paths}")

    def test_web_screenshot_routes_cover_explicit_app_routes(self) -> None:
        captures = self.web_screenshot_routes.get("captures", [])
        captured_paths = {
            self.screenshot_coverage_path(capture.get("path"))
            for capture in captures
            if capture.get("path")
        }
        route_paths = set(re.findall(r'<Route\s+path="([^"]+)"', self.workstation_app_shell))
        compatibility_redirect_routes = {
            "/accounting/trial-balance",
            "/data/alerts",
            "/data/security-master",
            "/data/security-master/*",
            "/data/watchlist",
            "/overview/*",
            "/research/*",
            "/data-operations/*",
            "/governance/*",
            "/strategy/formula-workbench",
        }
        explicit_pages = {
            self.screenshot_coverage_path(path)
            for path in route_paths
            if "*" not in path and path not in compatibility_redirect_routes
        }

        missing_paths = sorted(
            expected for expected in explicit_pages
            if not any(self.screenshot_route_matches(expected, captured) for captured in captured_paths)
        )
        self.assertEqual([], missing_paths, f"Missing explicit app route screenshots: {missing_paths}")

    def test_first_run_activation_gate_passes_during_capture(self) -> None:
        """The app shell blocks every route behind /api/workstation/first-run/ until it
        reports a completed activation. Without these fixtures the Playwright mock answers
        404, the shell renders the activation gate instead of .workstation-frame, and every
        capture times out (two 120s waits per route until the job ceiling)."""
        fixture_routes = self.web_screenshot_fixtures.get("routes", {})

        self.assertIn("/api/workstation/first-run/", fixture_routes)
        first_run = fixture_routes["/api/workstation/first-run/"]
        self.assertIs(True, first_run.get("isComplete"))
        self.assertFalse(first_run.get("workspace", {}).get("isSample"))

        self.assertIn("/api/demo/mode", fixture_routes)
        self.assertIn("enabled", fixture_routes["/api/demo/mode"])

    def test_capture_script_fails_fast_on_systemic_shell_mount_failures(self) -> None:
        """A shell that never mounts fails every route at the full navigation timeout
        (twice per route) until the CI job ceiling cancels the run. The capture script
        must label the frame-mount timeout and abort early when the failure is systemic."""
        self.assertIn("App shell failed to mount", self.web_screenshot_capture_script)
        self.assertIn("shellMountFailureLimit", self.web_screenshot_capture_script)
        self.assertIn("Aborting capture run", self.web_screenshot_capture_script)

    def test_strategy_designer_screenshot_route_has_fixture_evidence(self) -> None:
        captures = self.web_screenshot_routes.get("captures", [])
        designer_capture = next(
            (capture for capture in captures if capture.get("path") == "/strategy/designer"),
            None,
        )

        self.assertIsNotNone(designer_capture)
        self.assertEqual("web-strategy-designer", designer_capture.get("name"))
        self.assertEqual("Strategy Builder Workbench", designer_capture.get("waitForText"))

        fixture_routes = self.web_screenshot_fixtures.get("routes", {})
        self.assertIn("/api/workstation/strategy/designer/templates", fixture_routes)
        self.assertIn("/api/workstation/strategy/designer/field-catalog", fixture_routes)
        self.assertIn("/api/workstation/strategy/designer/drafts", fixture_routes)
        self.assertIn("/api/workstation/strategy/designer/drafts/strategy-designer-fixture-1", fixture_routes)
        self.assertEqual(
            [
                "/api/workstation/strategy",
                "/api/workstation/strategy/designer/templates",
                "/api/workstation/strategy/designer/field-catalog",
                "/api/workstation/strategy/designer/drafts",
                "/api/strategies/cost-and-fill-presets",
            ],
            designer_capture.get("requiredApiRoutes"),
        )
        self.assertIn("Equity momentum breakout", designer_capture.get("waitForTexts", []))
        self.assertEqual(
            "strategy-designer-fixture-1",
            fixture_routes["/api/workstation/strategy/designer/templates"][0]["document"]["documentId"],
        )

    def test_obligations_capture_has_loaded_agenda_fixture(self) -> None:
        capture = next(c for c in self.web_screenshot_routes["captures"] if c["id"] == "W02G")
        route = "/api/workstation/obligation-agenda"
        agenda = self.web_screenshot_fixtures["routes"][route]

        self.assertEqual("/portfolio/obligations", capture["path"])
        self.assertIn(route, capture["requiredApiRoutes"])
        self.assertIn("/api/ledger/books", capture["requiredApiRoutes"])
        self.assertEqual("Senior Term Facility A", agenda["items"][0]["subject"])
        self.assertTrue(any(source["status"] == "NoAuthority" for source in agenda["sources"]))
        self.assertIn(agenda["items"][0]["subject"], capture["waitForTexts"])

    def test_asset_detail_capture_auto_opens_an_exact_fixture_match(self) -> None:
        captures = self.web_screenshot_routes.get("captures", [])
        asset_capture = next(
            (capture for capture in captures if capture.get("id") == "W02D"),
            None,
        )

        self.assertIsNotNone(asset_capture)
        assert asset_capture is not None
        self.assertEqual("/portfolio/asset-detail?symbol=AAPL", asset_capture.get("path"))

        fixture_routes = self.web_screenshot_fixtures.get("routes", {})
        for fixture_path in (
            "/api/workstation/security-master/securities",
            "/api/workstation/security-master/securities/sec-dev-001",
            "/api/workstation/security-master/securities/sec-dev-001/identity",
            "/api/security-master/sec-dev-001/corporate-actions",
            "/api/security-master/sec-dev-001/trading-parameters",
        ):
            self.assertIn(fixture_path, fixture_routes)
            self.assertIn(fixture_path, asset_capture.get("requiredApiRoutes", []))

        self.assertEqual(
            "sec-dev-001",
            fixture_routes["/api/workstation/security-master/securities"][0]["securityId"],
        )
        self.assertEqual(
            "AAPL",
            fixture_routes["/api/workstation/security-master/securities"][0]["classification"]["primaryIdentifierValue"],
        )

        accounting_asset_capture = next(
            (capture for capture in captures if capture.get("id") == "W03B1"),
            None,
        )
        self.assertIsNotNone(accounting_asset_capture)
        assert accounting_asset_capture is not None
        self.assertEqual(
            "/accounting/security-master/detail?symbol=AAPL",
            accounting_asset_capture.get("path"),
        )
        self.assertTrue(
            set(asset_capture.get("requiredApiRoutes", [])).issubset(
                set(accounting_asset_capture.get("requiredApiRoutes", []))
            )
        )

    def test_accounting_journal_and_capital_captures_use_workbench_fixtures(self) -> None:
        captures = {
            capture.get("id"): capture
            for capture in self.web_screenshot_routes.get("captures", [])
        }
        fixture_routes = self.web_screenshot_fixtures.get("routes", {})
        journal_fixture_path = "/api/ledger/journal-entry-workbench"
        capital_fixture_path = "/api/ledger/private-capital/capital-account-workbench"

        self.assertIn(journal_fixture_path, fixture_routes)
        self.assertIn(capital_fixture_path, fixture_routes)
        self.assertIn(journal_fixture_path, captures["W03J"].get("requiredApiRoutes", []))
        self.assertIn(journal_fixture_path, captures["W03J1"].get("requiredApiRoutes", []))
        self.assertIn(capital_fixture_path, captures["W03K"].get("requiredApiRoutes", []))
        self.assertEqual(
            "/accounting/journal-entries/detail?journalEntryId=manual-je-fixture",
            captures["W03J1"].get("path"),
        )
        self.assertEqual(
            "manual-je-fixture",
            fixture_routes[journal_fixture_path]["drafts"][0]["journalEntryId"],
        )
        self.assertEqual(1, fixture_routes[capital_fixture_path]["investorAccountCount"])
        self.assertEqual(1, len(fixture_routes[capital_fixture_path]["investorAccounts"]))

    def test_accounting_detail_and_close_captures_use_typed_fixtures(self) -> None:
        captures = {
            capture.get("id"): capture
            for capture in self.web_screenshot_routes.get("captures", [])
        }
        fixture_routes = self.web_screenshot_fixtures.get("routes", {})
        trial_balance_path = "/api/workstation/runs/run-42/ledger/trial-balance"
        close_calendar_path = "/api/workstation/operations/continuity/close-calendar"

        self.assertIn(trial_balance_path, fixture_routes)
        self.assertIn(close_calendar_path, fixture_routes)
        self.assertIn(trial_balance_path, captures["W03I1"].get("requiredApiRoutes", []))
        self.assertIn(close_calendar_path, captures["W03I3"].get("requiredApiRoutes", []))
        self.assertEqual("acct-cash", fixture_routes[trial_balance_path][0]["financialAccountId"])
        self.assertEqual("workflow-close-1", fixture_routes[close_calendar_path]["items"][0]["workflowId"])
        self.assertNotIn("/api/workstation/accounting", fixture_routes)
        self.assertIn("AccountingScenarioPayload extends AccountingWorkspaceResponse", self.accounting_scenario_payload)
        self.assertIn("accountingPayload: AccountingScenarioPayload", self.accounting_scenario_payload)
        self.assertIn('"accounting.normal"', self.web_screenshot_scenarios)
        self.assertIn("Open source journal entry", captures["W03I1"].get("waitForTexts", []))
        self.assertIn("Open Operations Continuity", captures["W03I3"].get("waitForTexts", []))
        self.assertEqual(
            "Month-end investment income adjustment",
            captures["W03J1"].get("waitForText"),
        )
        self.assertIn("Retained posting evidence 1", captures["W03J1"].get("waitForTexts", []))
        self.assertIn("Evidence Workbench", captures["W03I5"].get("waitForTexts", []))
        self.assertIn("Document intake", captures["W03I5"].get("waitForTexts", []))

    def test_trial_balance_and_ledger_captures_wait_for_posted_period_data(self) -> None:
        captures = {capture["id"]: capture for capture in self.web_screenshot_routes["captures"]}
        fixtures = self.web_screenshot_fixtures["routes"]
        period = fixtures["/api/ledger/periods"][0]
        period_path = f"/api/ledger/periods/{period['periodId']}"
        balances = fixtures[f"{period_path}/trial-balance"]
        journals = fixtures[f"{period_path}/journal-entries"]
        cash = next(balance for balance in balances if balance["accountName"] == "Cash")
        run_label = f"the posted journal for period {period['label']}"

        # The heading and scope controls render before these requests finish.
        # Require both loaded balances and their journal details, so a faster
        # readiness check cannot publish the loading or empty interim view.
        trial_balance_texts = captures["W03D1"].get("waitForTexts", [])
        self.assertIn(f"{len(balances)} trial balance lines loaded for {run_label}.", trial_balance_texts)
        self.assertIn(
            f"Cash contributes ${cash['balance']:,.0f} across {cash['entryCount']} ledger entries for {run_label}.",
            trial_balance_texts,
        )
        for description in ("Cash sweep", "Capital contribution"):
            self.assertIn(description, {journal["description"] for journal in journals})
            self.assertIn(description, trial_balance_texts)
        self.assertTrue({
            f"Loading trial balance for {run_label}.",
            "Loading posted journal entries for this period.",
        }.issubset(captures["W03D1"].get("waitForAbsentTexts", [])))

        journal_line_descriptions = {
            line["description"] for journal in journals for line in journal["lines"]
        }
        for description in ("Cash sweep receipt", "Investor contribution recorded"):
            self.assertIn(description, journal_line_descriptions)
            self.assertIn(description, captures["W03I"].get("waitForTexts", []))
        self.assertTrue({
            "Loading ledger books.",
            "Loading ledger periods.",
            "Loading posted journal entries for this period.",
        }.issubset(captures["W03I"].get("waitForAbsentTexts", [])))

    def test_data_captures_wait_for_secondary_reads_to_settle(self) -> None:
        captures = {capture["id"]: capture for capture in self.web_screenshot_routes["captures"]}
        storage = self.web_screenshot_fixtures["routes"]["/api/workstation/data/storage-assurance"]
        self.assertIn(storage["health"]["rootLabel"], captures["W06K"]["waitForTexts"])
        # These optional APIs are unsupported by the current fixture catalog.
        # Capture their honest final state, rather than a transient loading frame.
        self.assertTrue({
            "Quality watch unavailable",
            "Maintenance read needs attention",
            "No maintenance executions recorded.",
        }.issubset(captures["W06K"]["waitForTexts"]))
        self.assertTrue({
            "Remediation history unavailable",
            "Backfill remediation history is unavailable.",
        }.issubset(captures["W06C"]["waitForTexts"]))
        self.assertIn("Loading durable remediation history…", captures["W06C"]["waitForAbsentTexts"])

    def test_operations_continuity_capture_retains_matching_detail_without_fallback(self) -> None:
        capture = next(c for c in self.web_screenshot_routes["captures"] if c["id"] == "W03G")
        fixtures = self.web_screenshot_fixtures["routes"]
        list_path = "/api/workstation/operations/continuity"
        self.assertIn(list_path, capture["requiredApiRoutes"])
        summaries = fixtures[list_path]
        self.assertEqual(1, len(summaries))
        summary = summaries[0]
        detail_path = f"{list_path}/{summary['workflowId']}"
        self.assertIn(detail_path, capture["requiredApiRoutes"])
        detail = fixtures[detail_path]
        for field in ("workflowId", "version", "fundAccountId", "periodId", "ledgerBookId"):
            self.assertEqual(summary.get(field), detail.get(field), field)

        # Each tab proves its own retained content. Timeline evidence belongs to
        # Evidence; the Board proves the selected workflow and shared readiness.
        self.assertEqual("/accounting/close", urlsplit(capture["path"]).path)
        self.assertEqual("Valuation and period operations", capture["waitForText"])
        self.assertIn('[role="tab"][data-tab-id="board"][aria-selected="true"]', capture["waitForSelectors"])
        workflow_selector = 'tr[aria-selected="true"]'
        self.assertIn(workflow_selector, capture["waitForSelectors"])
        evidence = next(c for c in self.web_screenshot_routes["captures"] if c["id"] == "W03G1")
        self.assertEqual("evidence", parse_qs(urlsplit(evidence["path"]).query)["closeTab"][0])
        self.assertEqual(summary["workflowId"], parse_qs(urlsplit(evidence["path"]).query)["workflowId"][0])
        self.assertIn(detail_path, evidence["requiredApiRoutes"])
        self.assertTrue(any(event["rationale"] in evidence["waitForTexts"] for event in detail["timeline"]))
        self.assertIn('[role="tab"][data-tab-id="evidence"][aria-selected="true"]', evidence["waitForSelectors"])
        self.assertIn(workflow_selector, evidence["waitForSelectors"])
        for selected_tab in (capture, evidence):
            self.assertIn("Selected workflow detail failed to load:", selected_tab["waitForAbsentTexts"])

        # The list fixture is also a prefix match. Preserve this sibling's object
        # contract instead of accidentally answering it with the workflow array.
        policy_path = f"{list_path}/approval-policy-matrix"
        self.assertIn(policy_path, capture["requiredApiRoutes"])
        self.assertIsInstance(fixtures[policy_path]["rows"], list)

        # The cockpit and shared decision are loaded together; a missing shared
        # endpoint rejects both even when selected workflow detail is available.
        command_center_path = "/api/workstation/operations/financial-operations-command-center"
        self.assertIn(command_center_path, capture["requiredApiRoutes"])
        command_center = fixtures[command_center_path]
        self.assertEqual(detail, command_center["activeWorkflow"])
        self.assertFalse(command_center["isReadyToComplete"])
        self.assertFalse(command_center["closeReadiness"]["isReadyToClose"])
        self.assertEqual(detail["fundAccountId"], command_center["closeReadiness"]["scope"]["fundAccountId"])
        self.assertEqual(detail["periodId"], command_center["closeReadiness"]["scope"]["periodId"])
        self.assertIn("3/7 workstreams ready across 1 close workflow.", capture["waitForTexts"])
        self.assertIn("Private-capital close cockpit unavailable", capture["waitForAbsentTexts"])
        self.assertIn("Private-capital close evidence is unavailable.", capture["waitForAbsentTexts"])

    def test_accounting_capture_contracts_use_current_operator_labels(self) -> None:
        captures = {
            capture.get("id"): capture
            for capture in self.web_screenshot_routes.get("captures", [])
        }

        self.assertEqual("Accounting today", captures["W03"].get("waitForText"))
        reconciliation = captures["W03A"]
        self.assertEqual("Reconciliation break queue", reconciliation.get("waitForText"))
        self.assertIn("Reconciliation run", reconciliation.get("waitForTexts", []))
        self.assertIn("Cash variance over tolerance.", reconciliation.get("waitForTexts", []))
        self.assertEqual(
            [
                '#reconciliation-run-picker[role="combobox"][value="Paper Index Mean Reversion · 1 open"]',
                '#reconciliation-break-queue tr[data-dense-row-id="run-42:cash"][aria-selected="true"]',
                '[aria-label="Case inspector"][data-case-id="run-42:cash"][aria-busy="false"]',
                '[aria-label="Case inspector"] [aria-label="Case decisions"] button:not([disabled])',
                '[aria-label="Case inspector"] summary:has-text("Case identifiers")',
            ],
            reconciliation.get("waitForSelectors"),
            "Reconciliation readiness must prove the loaded run, selected queue row, and corresponding inspector",
        )
        self.assertIn("Loading reconciliation break queue...", reconciliation.get("waitForAbsentTexts", []))
        self.assertEqual("Approval queue and audit gate", captures["W03C"].get("waitForText"))
        self.assertEqual("External GL Reconciliation", captures["W03D"].get("waitForText"))
        self.assertIn("These are sample figures, not your accounting records", captures["W03D"].get("waitForTexts", []))
        self.assertEqual("Configure", captures["W03F"].get("waitForText"))
        self.assertEqual(["Activation checklist"], captures["W03F"].get("waitForTexts"))
        readiness_path = "/api/accounting-system/production-readiness"
        self.assertIn(readiness_path, captures["W03F"].get("requiredApiRoutes", []))
        self.assertEqual("Ready", self.web_screenshot_fixtures["routes"][readiness_path]["status"])
        self.assertEqual(100, self.web_screenshot_fixtures["routes"][readiness_path]["score"])

    def test_reporting_capture_contracts_use_visible_governed_states(self) -> None:
        captures = {
            capture.get("id"): capture
            for capture in self.web_screenshot_routes.get("captures", [])
        }

        self.assertEqual("Report Packs", captures["W04A"].get("waitForText"))
        self.assertIn("Export queue", captures["W04C"].get("waitForTexts", []))
        self.assertNotIn("Run a governed report now", captures["W04C"].get("waitForTexts", []))
        self.assertIn("Review approval details", captures["W04E"].get("waitForTexts", []))
        self.assertNotIn("report-run-board-202605", captures["W04E"].get("waitForTexts", []))

        # The run-detail capture renders the governed screen, which loads its run from the
        # authoritative reporting endpoints instead of the workstation reporting read model.
        self.assertIn("Report lifecycle", captures["W04I2"].get("waitForTexts", []))
        self.assertIn("Immutable release artifacts", captures["W04I2"].get("waitForTexts", []))
        self.assertIn(
            "Report run unavailable",
            captures["W04I2"].get("waitForAbsentTexts", []),
        )

        governed_run_path = "/api/fund-structure/reporting/runs/report-run-investor-202605"
        self.assertIn(governed_run_path, captures["W04I2"].get("requiredApiRoutes", []))
        self.assertEqual(
            "Released",
            self.web_screenshot_fixtures["routes"][governed_run_path]["governanceState"],
        )

    def test_data_import_and_settings_captures_use_canonical_task_routes(self) -> None:
        captures = {
            capture.get("id"): capture
            for capture in self.web_screenshot_routes.get("captures", [])
        }
        captured_paths = {
            capture.get("path")
            for capture in self.web_screenshot_routes.get("captures", [])
        }

        # 77 after retiring W05E (web-strategy-formula-workbench): the Quant Lab Formulas tab is
        # withdrawn while /strategy/quant-lab?view=formulas stays in UNWIRED_WORKSTATION_ROUTES, so
        # the capture navigated to a route the screen now canonicalizes away and waited for text
        # that no longer renders.
        # 78 after adding W03O (web-accounting-capital-calls) for the new
        # /accounting/capital-calls issuance screen.
        # 80 after adding W02F (web-portfolio-loan-book) for the new /portfolio/loan-book
        # screen, which gives the browser the direct-lending read surface that previously
        # only the desktop client reached.
        # 82 includes dedicated Factor Paydown and Consolidation child workflows.
        # 85 after adding 1024px captures of Close Cockpit, Ledger Explorer and Trading
        # (UX Phase C), which check the narrow layout of the finance grid.
        # 86 after adding W02N (web-portfolio-nav) for the NAV prior-period comparison (UX Phase E).
        # 97 after adding W05H (web-strategy-builder) for the new /strategy/builder screen. It
        # takes a new id rather than reusing the retired W05E.
        # 98 after adding W07K (web-settings-backtest-costs) for the new
        # /settings/backtest-costs cost and fill preset editor.
        # 125 includes 15 disclosure states and 12 additional linked views.
        # 127 includes holdings migration and the portfolio obligations agenda.
        # 128 after adding W02V (web-portfolio-account-activity) for /portfolio/account-activity.
        # 131 after adding W02L (web-portfolio-tax-lots) for /portfolio/tax-lots.
        # 132 after adding W05W (web-strategy-workspaces) for /strategy/workspaces.
        # 135 adds the Strategy library alongside the existing overview and native editors.
        self.assertEqual(135, len(captures))
        self.assertEqual("/strategy/library", captures["W05L"].get("path"))
        self.assertIn("Partial library", captures["W05L"]["waitForAbsentTexts"])
        self.assertEqual("/strategy/workspaces", captures["W05W"].get("path"))
        self.assertEqual("/portfolio/holdings-migration", captures["W02H"].get("path"))
        self.assertEqual("/portfolio/account-activity", captures["W02V"].get("path"))
        self.assertEqual("/portfolio/tax-lots", captures["W02L"].get("path"))
        self.assertEqual("/strategy/builder", captures["W05H"].get("path"))
        self.assertEqual("/accounting/factor-paydown", captures["W03FP"].get("path"))
        self.assertEqual("/accounting/consolidation", captures["W03CO"].get("path"))
        self.assertNotIn("W05E", captures)
        self.assertEqual("/data/import", captures["W06I"].get("path"))
        self.assertEqual("/data/operations", captures["W06J"].get("path"))
        self.assertEqual("/data/assurance", captures["W06K"].get("path"))
        self.assertIn("File import", captures["W06I"].get("waitForTexts", []))
        self.assertIn("Selected Backfill", captures["W06C"].get("waitForTexts", []))
        self.assertEqual("/settings/accounting-systems", captures["W07B"].get("path"))
        self.assertEqual("/settings/providers/alpaca/setup", captures["W07C"].get("path"))
        self.assertEqual("/settings/diagnostics/advanced", captures["W07D"].get("path"))
        self.assertEqual(
            "/settings/diagnostics/advanced#diagnostic-endpoints",
            captures["W07E"].get("path"),
        )
        self.assertEqual(
            "/settings/diagnostics/advanced#runtime-feature-capabilities",
            captures["W07I"].get("path"),
        )
        self.assertEqual("/settings/providers/alpaca/advanced", captures["W07J"].get("path"))
        self.assertEqual("/settings/backtest-costs", captures["W07K"].get("path"))
        self.assertEqual([], captures["W07E"].get("waitForAbsentTexts", []))
        self.assertEqual([], captures["W07I"].get("waitForAbsentTexts", []))
        self.assertTrue({"W07B1", "W07C0", "W07D0"}.isdisjoint(captures))

        legacy_paths = {
            "/settings/integrations",
            "/settings#alpaca-provider-setup",
            "/settings#backend-capability-coverage",
            "/settings#diagnostic-endpoints",
            "/settings/feature-coverage",
        }
        self.assertTrue(legacy_paths.isdisjoint(captured_paths))

    def test_data_capture_uses_fixture_owned_import_and_diagnostics(self) -> None:
        captures = {
            capture.get("id"): capture
            for capture in self.web_screenshot_routes.get("captures", [])
        }
        fixture_routes = self.web_screenshot_fixtures.get("routes", {})
        data_fixture = fixture_routes["/api/workstation/data"]
        upload_catalog = data_fixture.get("uploadTemplates", {})

        self.assertEqual([".csv"], upload_catalog.get("acceptedFileExtensions"))
        self.assertEqual(
            "broker-execution-import",
            upload_catalog.get("templates", [])[0].get("templateId"),
        )
        self.assertIn("Broker execution import", captures["W06I"].get("waitForTexts", []))

        diagnostic_routes = {
            "/api/quality/dashboard",
            "/api/providers/capability-matrix",
            "/api/security-master/corporate-actions/inbox",
            "/api/security-master/quality-report/latest",
        }
        self.assertTrue(diagnostic_routes.issubset(fixture_routes))
        self.assertTrue(diagnostic_routes.issubset(captures["W06"].get("requiredApiRoutes", [])))
        self.assertEqual([], fixture_routes["/api/providers/capability-matrix"]["discoveryFailures"])
        self.assertEqual([], fixture_routes["/api/security-master/corporate-actions/inbox"]["errors"])
        self.assertEqual(0, fixture_routes["/api/security-master/quality-report/latest"]["violationCount"])

        provider_connections = fixture_routes["/api/providers/connections"]
        alpaca = next(connection for connection in provider_connections if connection.get("providerId") == "alpaca")
        self.assertEqual(
            "/workstation/settings/providers/alpaca/setup",
            alpaca.get("actionHref"),
        )
        self.assertEqual("Verified", alpaca.get("verificationState"))
        self.assertEqual("LocalEncryptedStore", alpaca.get("credentialSource"))
        self.assertTrue(str(alpaca.get("lastVerifiedAt", "")).startswith("2026-07-13"))

        routing_trust = fixture_routes["/api/provider-routing/trust-snapshots"][0]
        self.assertEqual(0.92, routing_trust.get("score"))
        self.assertTrue(routing_trust.get("isCertificationFresh"))
        self.assertTrue(str(fixture_routes["/api/status"].get("lastHeartbeatUtc", "")).startswith("2026-07-13"))

    def test_reporting_capture_fixture_has_coherent_readiness_schedule_and_scope(self) -> None:
        fixture_routes = self.web_screenshot_fixtures.get("routes", {})
        reporting_fixture = fixture_routes["/api/workstation/reporting"]
        reporting_summary = reporting_fixture["reporting"]

        self.assertEqual(1, reporting_fixture["reconciliationQueue"][0]["openBreakCount"])
        self.assertEqual(1, len(reporting_fixture["breakQueue"]))
        self.assertEqual("Active", reporting_summary["schedules"][0]["state"])
        self.assertEqual(1, reporting_summary["accessAudit"]["visibleScheduleCount"])
        self.assertEqual([], reporting_summary["accessAudit"]["denialReasons"])

    def test_web_screenshot_routes_require_fixture_coverage_for_each_capture(self) -> None:
        captures = self.web_screenshot_routes.get("captures", [])
        fixture_routes = self.web_screenshot_fixtures.get("routes", {})
        fixture_route_names = set(fixture_routes.keys())
        # The typed scenario owns accounting; its payload is verified through
        # the real Vite loader in web-screenshot-scenarios.test.mjs.
        self.assertNotIn("/api/workstation/accounting", fixture_route_names)
        fixture_route_names.add("/api/workstation/accounting")
        # The independently fetched break queue is also owned by the typed
        # accounting scenario. Verify its registration and endpoint binding here;
        # the Node/Vite resolver tests prove response bodies, status, and delays.
        dashboard_source = REPO_ROOT / "src" / "Meridian.Ui" / "dashboard" / "src"
        scenario_source = (dashboard_source / "scenarios" / "accounting.ts").read_text(encoding="utf-8")
        endpoint_source = (dashboard_source / "lib" / "workstation-endpoints.ts").read_text(encoding="utf-8")
        api_routes_source = self.api_routes_source
        self.assertRegex(scenario_source, r'method:\s*"GET",\s*path:\s*RECONCILIATION_API_ENDPOINTS\.breakQueue')
        self.assertRegex(endpoint_source, r'breakQueue:\s*UI_API_ROUTES\.ReconciliationBreakQueue\b')
        queue_path = re.search(r'ReconciliationBreakQueue:\s*"([^"]+)"', api_routes_source)
        self.assertIsNotNone(queue_path, "The typed break-queue endpoint must resolve to its shared API route")
        self.assertEqual("/api/workstation/reconciliation/break-queue", queue_path.group(1))
        self.assertNotIn(queue_path.group(1), fixture_route_names, "Typed queue data must not be duplicated in JSON fixtures")
        fixture_route_names.add(queue_path.group(1))

        self.assertGreater(len(captures), 0)
        for capture in captures:
            capture_name = capture.get("name", "<unnamed>")
            required_routes = capture.get("requiredApiRoutes")
            wait_for_texts = capture.get("waitForTexts")

            self.assertIsInstance(required_routes, list, f"{capture_name} must define requiredApiRoutes")
            self.assertGreater(len(required_routes), 0, f"{capture_name} must require at least one fixture route")
            self.assertIsInstance(wait_for_texts, list, f"{capture_name} must define waitForTexts")
            self.assertGreater(len(wait_for_texts), 0, f"{capture_name} must require at least one specific wait text")

            for required_route in required_routes:
                self.assertIn(
                    required_route,
                    fixture_route_names,
                    f"{capture_name} requires fixture route '{required_route}' that is missing from screenshot fixtures and typed scenarios",
                )

    def test_disclosures_retain_the_default_page_and_prove_the_open_state(self) -> None:
        captures = self.web_screenshot_routes["captures"]
        defaults = {item["path"] for item in captures if not item.get("openPanel")}
        panels = [item for item in captures if item.get("openPanel")]
        self.assertEqual(15, len(panels))
        self.assertEqual(len(panels), len({(item["path"], item["openPanel"]) for item in panels}))
        for item in panels:
            with self.subTest(capture=item["id"]):
                self.assertIn(item["path"], defaults)
                self.assertTrue(item["variant"].strip())
                self.assertRegex(item["waitForSelectors"][0], r'\[open\]|aria-expanded="true"')
                self.assertNotIn(item["openPanel"], item["waitForTexts"])

    def test_retained_review_and_close_tabs_prove_the_selected_panel(self) -> None:
        for path, parameter, expected in [
            ("/reporting/preview", "tab", {"preview", "validation", "changes", "approval", "evidence", "output"}),
            ("/accounting/close", "closeTab", {"blockers", "checklist", "approvals", "evidence"}),
        ]:
            observed = set()
            for capture in self.web_screenshot_routes["captures"]:
                route = urlsplit(capture["path"])
                query = parse_qs(route.query)
                if route.path != path or parameter not in query:
                    continue
                tab = query[parameter][0]
                observed.add(tab)
                self.assertIn(f'[role="tab"][data-tab-id="{tab}"][aria-selected="true"]', capture["waitForSelectors"])
            self.assertEqual(expected, observed)

    def test_web_screenshot_routes_do_not_reuse_an_unqualified_route_state(self) -> None:
        captures_by_path: dict[str, list[dict]] = {}
        for capture in self.web_screenshot_routes.get("captures", []):
            route_path = str(capture.get("path", "")).strip()
            if route_path:
                captures_by_path.setdefault(route_path, []).append(capture)

        ambiguous_paths: list[str] = []
        for route_path, captures in captures_by_path.items():
            if len(captures) < 2:
                continue

            variants = [str(capture.get("variant", "")).strip() for capture in captures]
            if not all(variants) or len(set(variants)) != len(variants):
                ambiguous_paths.append(route_path)

        self.assertEqual(
            [],
            sorted(ambiguous_paths),
            "Duplicate screenshot paths must declare distinct non-empty variant values",
        )

    def test_web_screenshot_api_mocks_do_not_intercept_vite_source_modules(self) -> None:
        self.assertIn('await page.route("**/api/**"', self.web_screenshot_scenarios)
        self.assertIn('if (!url.pathname.startsWith("/api/"))', self.web_screenshot_scenarios)
        self.assertIn("return route.continue();", self.web_screenshot_scenarios)

    def test_web_screenshot_capture_script_enforces_route_coverage(self) -> None:
        self.assertIn(
            "findMissingCaptureRoutePaths(allCaptures, routeCatalogPath, appShellPath)",
            self.web_screenshot_capture_script,
        )
        self.assertIn("WORKSTATION_ROUTE_CATALOG", self.web_screenshot_capture_script)
        self.assertIn("screenshotCoveragePath", self.web_screenshot_capture_script)
        for compatibility_route_key in (
            "dataSecurityMasterLegacy",
            "settingsIntegrations",
            "settingsFeatureCoverage",
            "settingsAlpacaProviderSetup",
            "settingsBackendCapabilityCoverage",
            "settingsDiagnosticEndpoints",
        ):
            self.assertIn(compatibility_route_key, self.web_screenshot_capture_script)
        # Coverage gaps are still enforced, but reported at the end of the run as a
        # non-zero failure instead of aborting before any screenshot is captured.
        self.assertIn("Live route(s) without a screenshot capture entry", self.web_screenshot_capture_script)
        self.assertIn("assertCaptureRouteStateIdentity(allCaptures)", self.web_screenshot_capture_script)
        self.assertIn("must use a unique route state", self.web_screenshot_capture_script)

    def test_web_screenshot_capture_script_excludes_all_compatibility_redirect_routes(self) -> None:
        # The JS coverage-exclusion lists must match the compatibility redirect
        # routes the coverage tests exclude below; otherwise the capture run fails
        # with "Live route(s) without a screenshot capture entry" for routes that
        # intentionally forward to an already-captured canonical screen.
        for compatibility_route_key in (
            "accountingTrialBalanceLegacy",
            "dataAlertsLegacy",
            "dataWatchlistLegacy",
            "strategyFormulaWorkbenchLegacy",
        ):
            self.assertIn(compatibility_route_key, self.web_screenshot_capture_script)
        for compatibility_app_route in (
            '"/accounting/trial-balance"',
            '"/data/alerts"',
            '"/data/watchlist"',
            '"/strategy/formula-workbench"',
        ):
            self.assertIn(compatibility_app_route, self.web_screenshot_capture_script)

    def test_web_screenshot_capture_script_honors_declared_route_redirects(self) -> None:
        # Captures that intentionally redirect to a canonical screen assert the
        # redirect destination instead of failing the strict path-identity check.
        self.assertIn("capture.expectedRedirectPath", self.web_screenshot_capture_script)
        self.assertIn(
            "new URL(toRouteUrl(baseUrl, capture.expectedRedirectPath.trim())).pathname",
            self.web_screenshot_capture_script,
        )

    def test_web_screenshot_evidence_captures_declare_expected_redirect(self) -> None:
        # The accounting/data evidence entry points are compatibility routes that
        # redirect to the reporting evidence workbench; declaring the redirect lets
        # each capture assert the intended destination and still produce an
        # entry-point-specific screenshot.
        captures = {
            capture.get("id"): capture
            for capture in self.web_screenshot_routes.get("captures", [])
        }
        for capture_id in ("W03I5", "W03L", "W06F"):
            self.assertEqual(
                "/reporting/evidence",
                captures[capture_id].get("expectedRedirectPath"),
                f"{capture_id} must declare its redirect to the reporting evidence workbench",
            )

    def test_web_screenshot_capture_script_isolates_per_route_failures(self) -> None:
        # A screen that fails to render is recorded and skipped so the run continues
        # through the remaining screens, then exits non-zero with a consolidated
        # summary. One broken screen must never abort the whole catalog.
        self.assertIn("::warning::Skipped ", self.web_screenshot_capture_script)
        self.assertIn("did not render correctly and were skipped", self.web_screenshot_capture_script)
        self.assertIn("Screenshot capture summary:", self.web_screenshot_capture_script)
        self.assertIn("route(s) failed to render", self.web_screenshot_capture_script)
        self.assertIn("readiness-timeout-ms", self.web_screenshot_capture_script)

        worker_start = "await runCaptureWorkers(captures, workers, async (capture) => {"
        self.assertIn(worker_start, self.web_screenshot_capture_script)
        capture_worker = self.web_screenshot_capture_script.split(worker_start, 1)[1]
        capture_worker = capture_worker.split("}, async (completed) => {", 1)[0]
        # Route failures become results for the scheduler and its checkpoint;
        # they must not reject the worker and abandon the remaining catalog.
        self.assertIn('status: "failed"', capture_worker)
        self.assertIn("return failed;", capture_worker)
        self.assertNotIn("throw error;", capture_worker)

    def test_web_screenshot_workflow_uploads_partial_catalog_on_failure(self) -> None:
        workflow = yaml.load(self.web_workflow, Loader=yaml.BaseLoader)
        self.assertEqual(workflow["env"]["CAPTURE_DIR"], "artifacts/web-screenshots/captures")
        for job in workflow["jobs"].values():
            steps = job["steps"]
            capture = next(step for step in steps if step.get("id") == "capture_web")
            validate = next(step for step in steps if step.get("id") == "validate_web")
            uploads = [step for step in steps if step.get("uses", "").startswith("actions/upload-artifact@")]
            self.assertEqual(len(uploads), 1, "Each run should retain one complete evidence archive")
            upload = uploads[0]
            self.assertEqual(upload["if"], "${{ always() }}")
            self.assertEqual(upload["with"]["path"], "artifacts/web-screenshots/")
            self.assertEqual(upload["with"]["retention-days"], "14")
            self.assertIn("github.run_attempt", upload["with"]["name"])
            # Setup failure cannot upload old tracked catalog PNGs as fresh evidence.
            self.assertEqual(capture["env"]["OUTPUT_DIR"], "${{ env.CAPTURE_DIR }}")
            self.assertEqual(validate["env"]["OUTPUT_DIR"], capture["env"]["OUTPUT_DIR"])
            self.assertEqual(validate["env"]["ROUTES_CONFIG"], capture["env"]["ROUTES_CONFIG"])
            self.assertNotIn("docs/screenshots/web", upload["with"]["path"])

    def test_web_screenshot_workflow_uploads_capture_manifest_for_diagnostics(self) -> None:
        workflow = yaml.load(self.web_workflow, Loader=yaml.BaseLoader)
        for job in workflow["jobs"].values():
            steps = job["steps"]
            summary = next(step for step in steps if step.get("name") == "Summarize web screenshot run")
            upload = next(step for step in steps if step.get("uses", "").startswith("actions/upload-artifact@"))
            self.assertEqual(summary["if"], "${{ always() }}")
            self.assertIn("scripts/dev/summarize-web-screenshots.py", summary["run"])
            self.assertIn('"$GITHUB_STEP_SUMMARY"', summary["run"])
            self.assertEqual(summary["env"]["SOURCE_SHA"], "${{ steps.checkout.outputs.commit }}")
            self.assertLess(steps.index(summary), steps.index(upload))
            self.assertEqual(upload["with"]["path"], "artifacts/web-screenshots/")

    def test_web_screenshot_publication_requires_validated_capture_and_opt_in(self) -> None:
        workflow = yaml.load(self.web_workflow, Loader=yaml.BaseLoader)
        self.assertEqual(workflow["permissions"], {"contents": "read"})
        self.assertEqual(workflow["on"]["workflow_dispatch"]["inputs"]["create_pr"]["type"], "boolean")
        self.assertEqual(workflow["on"]["workflow_dispatch"]["inputs"]["create_pr"]["default"], "true")
        dispatch = workflow["jobs"]["capture-web-screenshots"]
        self.assertEqual(dispatch.get("permissions", workflow["permissions"]), {"contents": "read"})
        steps = dispatch["steps"]
        stage = next(step for step in steps if step.get("name") == "Stage validated catalog refresh")
        publish = next(step for step in steps if step.get("id") == "refresh_pr")
        validate = next(step for step in steps if step.get("id") == "validate_web")
        self.assertEqual(stage["if"], publish["if"])
        self.assertIn("steps.validate_web.outcome == 'success'", publish["if"])
        self.assertIn("success() && (inputs.create_pr || github.event_name == 'schedule')", publish["if"])
        self.assertNotIn("continue-on-error", publish)
        self.assertLess(steps.index(validate), steps.index(stage))
        self.assertLess(steps.index(stage), steps.index(publish))
        self.assertIn('cp "$CAPTURE_DIR"/*.png "$OUTPUT_DIR/"', stage["run"])
        pr = workflow["jobs"]["validate-pull-request-screenshots"]
        self.assertEqual(pr["permissions"], {"contents": "read"})
        self.assertFalse(any(step.get("id") == "refresh_pr" for step in pr["steps"]))

    def test_web_screenshot_trigger_covers_capture_dependencies(self) -> None:
        workflow = yaml.load(self.web_workflow, Loader=yaml.BaseLoader)
        paths = workflow["on"]["pull_request"]["paths"]
        for dependency in (
            "scripts/dev/web-screenshot-scenarios.mjs",
            "scripts/dev/validate-screenshot-captures.py",
            "scripts/dev/summarize-web-screenshots.py",
        ):
            self.assertIn(dependency, paths)
        for job in workflow["jobs"].values():
            steps = job["steps"]
            tests = next(step for step in steps if step.get("name") == "Test screenshot harness")
            capture = next(step for step in steps if step.get("id") == "capture_web")
            self.assertIn("scripts/dev/capture-web-screenshots.test.mjs", tests["run"])
            self.assertIn("scripts/dev/web-screenshot-scenarios.test.mjs", tests["run"])
            self.assertLess(steps.index(tests), steps.index(capture))

    def test_web_screenshot_capture_script_retries_transient_route_failures(self) -> None:
        # A single flaky render must not fail the whole catalog: each route is
        # retried a bounded number of times (fresh context per attempt) before
        # it is recorded as failed.
        self.assertIn("captureRouteWithRetries(", self.web_screenshot_capture_script)
        self.assertIn('values.get("capture-retries")', self.web_screenshot_capture_script)
        self.assertIn("const captureAttempts = captureRetries + 1;", self.web_screenshot_capture_script)
        self.assertIn("maxAttemptsPerCapture", self.web_screenshot_capture_script)
        self.assertIn("attempt ${attempt}/${maxAttempts} failed", self.web_screenshot_capture_script)
        # The retry helper must open a fresh context per attempt.
        self.assertIn("result.attempts = attempt;", self.web_screenshot_capture_script)

    def test_web_screenshot_capture_script_fails_fast_when_dev_server_exits(self) -> None:
        # If the Vite dev server dies during startup, fail immediately with the
        # log tail instead of polling for the full navigation timeout.
        self.assertIn("Dev server exited before becoming ready", self.web_screenshot_capture_script)
        self.assertIn(
            "await waitForServer(`${normalizeBaseUrl(baseUrl)}/`, timeoutMs, server, logs);",
            self.web_screenshot_capture_script,
        )

    def test_web_screenshot_capture_script_hardens_chromium_launch(self) -> None:
        # Full-page screenshots of large routes can crash Chromium on a small
        # /dev/shm; disable the shared-memory transport in CI containers.
        self.assertIn("--disable-dev-shm-usage", self.web_screenshot_capture_script)

    def test_web_screenshot_capture_script_supports_targeted_capture_filters(self) -> None:
        self.assertIn('valueLists.get("capture")', self.web_screenshot_capture_script)
        self.assertIn('valueLists.get("capture-id")', self.web_screenshot_capture_script)
        self.assertIn('valueLists.get("capture-name")', self.web_screenshot_capture_script)
        self.assertIn("selectCaptures(allCaptures, captureSelectors)", self.web_screenshot_capture_script)
        self.assertIn("selectedCaptureCount", self.web_screenshot_capture_script)
        self.assertIn("totalCaptureCount", self.web_screenshot_capture_script)

    def test_web_screenshot_capture_script_fails_fast_on_browser_render_errors(self) -> None:
        self.assertIn("createPageErrorTracker(page)", self.web_screenshot_capture_script)
        self.assertIn("waitForCaptureStep", self.web_screenshot_capture_script)
        self.assertIn("Maximum update depth exceeded", self.web_screenshot_capture_script)
        self.assertIn("Meridian workstation route failed to render", self.web_screenshot_capture_script)
        self.assertIn("hit a browser render error", self.web_screenshot_capture_script)
        self.assertIn("error.stack ?? error.message", self.web_screenshot_capture_script)

    def test_web_screenshot_capture_waits_for_transitional_states_to_clear(self) -> None:
        self.assertIn("collectCaptureWaitForAbsentTexts(capture)", self.web_screenshot_capture_script)
        self.assertIn("waiting for transitional text", self.web_screenshot_capture_script)

        captures = {
            capture.get("id"): capture
            for capture in self.web_screenshot_routes.get("captures", [])
        }
        expected_absent_text = {
            "W01C": "Refreshing risk controls",
            "W01D": "Awaiting readiness payload",
            "W05C": "Scanning source for runtime parameters",
            "W06A": "Loading symbols…",
        }
        for capture_id, text in expected_absent_text.items():
            self.assertIn(text, captures[capture_id].get("waitForAbsentTexts", []))

        fixture_routes = self.web_screenshot_fixtures.get("routes", {})
        for fixture_path in (
            "/api/risk/rules",
            "/api/risk/rules/DrawdownCircuitBreaker/config",
        ):
            self.assertIn(fixture_path, fixture_routes)
            self.assertIn(fixture_path, captures["W01C"].get("requiredApiRoutes", []))

    def test_web_screenshot_capture_script_disables_vite_hmr(self) -> None:
        self.assertIn('MERIDIAN_SCREENSHOT_CAPTURE: "true"', self.web_screenshot_capture_script)

    def test_web_screenshot_capture_script_isolates_browser_context_per_capture(self) -> None:
        # The app shell persists workflow-continuity, activity, and focus state
        # across navigations, so captures sharing one browser context would
        # depend on visit order instead of showing each route's first-load state.
        self.assertIn("context = await browser.newContext();", self.web_screenshot_capture_script)
        self.assertIn("await context.close();", self.web_screenshot_capture_script)
        self.assertNotIn("const page = await browser.newPage();", self.web_screenshot_capture_script)

    def test_today_alias_and_legacy_redirect_captures_retain_operating_context(self) -> None:
        captures = {capture["id"]: capture for capture in self.web_screenshot_routes["captures"]}
        self.assertEqual("/", captures["W00B"]["path"])
        self.assertEqual(captures["W00A"]["waitForText"], captures["W00B"]["waitForText"])
        self.assertIn('table[aria-label="Today queue"]', captures["W00B"]["waitForSelectors"])
        self.assertEqual({"selector": '[aria-label="Today queue"]', "maxTop": 600}, captures["W00B"]["primaryTask"])
        for capture_id, source, target in (
            ("W01D1", "/trading/readiness", "/settings/diagnostics"),
            ("W03G2", "/accounting/operations-continuity", "/accounting/close"),
        ):
            with self.subTest(capture=capture_id):
                capture = captures[capture_id]
                original = urlsplit(capture["path"])
                redirected = urlsplit(capture["expectedRedirectPath"])
                self.assertEqual(source, original.path)
                self.assertEqual(target, redirected.path)
                self.assertTrue(original.query, "Compatibility evidence must include an explicit operating scope")
                self.assertEqual(parse_qs(original.query), parse_qs(redirected.query))
                self.assertTrue(original.fragment, "Compatibility evidence must include an explicit anchor")
                self.assertEqual(original.fragment, redirected.fragment)


    def test_instrument_dossier_capture_uses_retained_identity_and_real_position_rows(self) -> None:
        captures = {capture["id"]: capture for capture in self.web_screenshot_routes["captures"]}
        capture = captures["W02D1"]
        path = urlsplit(capture["path"]).path
        self.assertEqual("/records/instrument/sec-dev-001", path)
        self.assertTrue(self.screenshot_route_matches("/records/instrument/:id", path))
        fixtures = self.web_screenshot_fixtures["routes"]
        security_path = "/api/workstation/security-master/securities/sec-dev-001"
        household_path = "/api/portfolio/household"
        self.assertIn(security_path, capture["requiredApiRoutes"])
        self.assertIn(household_path, capture["requiredApiRoutes"])
        security = fixtures[security_path]
        self.assertEqual(path.rsplit("/", 1)[1], security["securityId"])
        self.assertEqual(security["displayName"], capture["waitForText"])
        account = parse_qs(urlsplit(capture["path"]).query).get("fundAccountId", [None])[0]
        linked = [row for row in fixtures[household_path]["positions"]
                  if (row.get("security") or {}).get("securityId") == security["securityId"]
                  and (account is None or row["fundAccountId"] == account)]
        self.assertTrue(linked, "The dossier capture must render a position linked by retained identity")
        self.assertIn('[role="tab"][data-tab-id="positions"][aria-selected="true"]', capture["waitForSelectors"])
        self.assertIn("Instrument unavailable", capture["waitForAbsentTexts"])
        self.assertIn("Loading instrument dossier…", capture["waitForAbsentTexts"])


    def test_period_operations_capture_preserves_governed_command_surfaces(self) -> None:
        capture = next(c for c in self.web_screenshot_routes["captures"] if c["id"] == "W03P")
        self.assertEqual("/accounting/workflow", urlsplit(capture["path"]).path)
        self.assertEqual("Valuation and period operations", capture["waitForText"])
        self.assertIn("#close-command-center", capture["waitForSelectors"])
        self.assertIn("#accounting-close-report-package", capture["waitForSelectors"])


    @staticmethod
    def screenshot_route_matches(expected: str, captured: str) -> bool:
        """A concrete retained record covers exactly one parameterized route shape."""
        expected_url = urlsplit(expected)
        captured_url = urlsplit(captured)
        if expected_url.fragment != captured_url.fragment:
            return False
        expected_segments = (expected_url.path or "/").split("/")
        captured_segments = (captured_url.path or "/").split("/")
        if len(expected_segments) != len(captured_segments):
            return False
        for pattern, actual in zip(expected_segments, captured_segments):
            if re.fullmatch(r":[A-Za-z_][A-Za-z0-9_]*", pattern):
                if not actual or re.search(r"%(?![0-9a-fA-F]{2})", actual):
                    return False
                try:
                    decoded = unquote(actual, errors="strict")
                except UnicodeDecodeError:
                    return False
                if (re.fullmatch(r":[A-Za-z_][A-Za-z0-9_]*", decoded)
                        or re.search(r"[/\\]", decoded)
                        or re.search(r"%2f|%5c", decoded, re.IGNORECASE)):
                    return False
            elif pattern != actual:
                return False
        return True


    def test_dynamic_screenshot_coverage_requires_a_concrete_single_record_segment(self) -> None:
        route = "/records/instrument/:id"
        self.assertTrue(self.screenshot_route_matches(route, "/records/instrument/sec-dev-001"))
        self.assertTrue(self.screenshot_route_matches(route, "/records/instrument/sec-dev-001?tab=positions"))
        self.assertTrue(self.screenshot_route_matches(f"{route}#evidence", "/records/instrument/sec-dev-001#evidence"))
        for capture in (
            "/records/instrument/", "/records/instrument", "/records/instrument/:id",
            "/records/instrument/%3Aid", "/records/instrument/sec-dev-001/other",
            "/records/instrument/sec-dev-001/", "/records/other/sec-dev-001",
            "/records/instrument/sec%2Fdev", "/records/instrument/sec%5Cdev",
            "/records/instrument/sec%252Fdev", "/records/instrument/sec%255Cdev",
            "/records/instrument/%invalid", "/records/instrument/%FF",
        ):
            with self.subTest(capture=capture):
                self.assertFalse(self.screenshot_route_matches(route, capture))
        self.assertFalse(self.screenshot_route_matches(f"{route}#evidence", "/records/instrument/sec-dev-001#other"))
        self.assertFalse(self.screenshot_route_matches("/accounting/close", "/accounting/close/extra"))


    @staticmethod
    def screenshot_coverage_path(route_path: str) -> str:
        parsed = urlsplit(route_path)
        path = parsed.path or "/"
        if not path.startswith("/"):
            path = f"/{path}"
        return f"{path}#{parsed.fragment}" if parsed.fragment else path

    def extract_workstation_route_catalog(self) -> dict[str, str]:
        match = re.search(
            r"export const WORKSTATION_ROUTE_CATALOG = \{(?P<body>.*?)\} as const;",
            self.workstation_route_catalog,
            flags=re.DOTALL,
        )
        self.assertIsNotNone(match, "WORKSTATION_ROUTE_CATALOG block was not found")
        assert match is not None

        return {
            key: path
            for key, path in re.findall(r'\n\s*([A-Za-z0-9_]+):\s*"([^"]+)"', match.group("body"))
        }


if __name__ == "__main__":
    unittest.main()


class ScreenshotRefreshPublicationTests(unittest.TestCase):
    """Both refresh workflows publish checked, validated, current catalogs."""

    def load(self, name: str) -> dict:
        return yaml.load((REPO_ROOT / ".github" / "workflows" / name).read_text(encoding="utf-8"), Loader=yaml.BaseLoader)

    def publish_step(self, workflow: dict) -> dict:
        for job in workflow["jobs"].values():
            for step in job["steps"]:
                if step.get("uses", "").startswith("peter-evans/create-pull-request@"):
                    return step
        self.fail("no create-pull-request step")

    def test_refresh_prs_use_a_token_that_triggers_required_checks(self) -> None:
        for name in ("web-screenshot-capture.yml", "desktop-screenshot-capture.yml"):
            with self.subTest(workflow=name):
                workflow = self.load(name)
                publish = self.publish_step(workflow)
                job = next(job for job in workflow["jobs"].values() if publish in job["steps"])
                self.assertEqual(job.get("permissions", workflow["permissions"]), {"contents": "read"})
                self.assertEqual(publish["with"]["token"], "${{ secrets.SCREENSHOT_PR_TOKEN }}")
                self.assertIn("actions/runs/${{ github.run_id }}", publish["with"]["body"])
                guard = publish.get("if", job.get("if"))
                self.assertIn("github.ref == format('refs/heads/{0}', github.event.repository.default_branch)", guard)
                self.assertIn("github.event_name == 'schedule'", guard)
                steps = job["steps"]
                stage = next(step for step in steps if step.get("id") == "stage_catalog")
                prepare = next(step for step in steps if step.get("id") == "prepare_refresh")
                self.assertEqual(stage.get("if", job.get("if")), guard)
                self.assertEqual(prepare["if"], "${{ steps.stage_catalog.outcome == 'success' }}")
                self.assertEqual(prepare["uses"], "./.github/actions/prepare-screenshot-refresh")
                self.assertEqual(prepare["with"]["pr-token-configured"], "${{ secrets.SCREENSHOT_PR_TOKEN != '' }}")
                self.assertNotIn("continue-on-error", prepare)
                self.assertLess(steps.index(stage), steps.index(prepare))
                self.assertLess(steps.index(prepare), steps.index(publish))
                self.assertEqual(publish["with"]["add-paths"].splitlines(), [
                    stage["env"]["OUTPUT_DIR"] + "/*.png",
                    "${{ steps.prepare_refresh.outputs.reviewed-paths }}",
                ])

    def test_refresh_preparation_requires_token_and_includes_only_reviewed_generated_changes(self) -> None:
        action = REPO_ROOT / ".github/actions/prepare-screenshot-refresh/action.yml"
        steps = yaml.load(action.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)["runs"]["steps"]
        self.assertEqual(steps[0]["if"], "inputs.pr-token-configured != 'true'")
        self.assertIn("SCREENSHOT_PR_TOKEN", steps[0]["run"])
        self.assertIn("exit 1", steps[0]["run"])
        regen = next(step for step in steps if "python build/python/cli/buildctl.py regen --fix" in step.get("run", ""))
        select = next(step for step in steps if step.get("id") == "reviewed")
        self.assertLess(steps.index(regen), steps.index(select))
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            report = root / "artifacts/maintained-generation/report.json"
            report.parent.mkdir(parents=True)
            report.write_text(json.dumps({"changed_outputs": {
                "modified": ["docs/status/doc-health-dashboard.md", "docs/status/TODO.md", "docs/diagrams/uml/test.png"],
                "added": ["src/Meridian.Ui/wwwroot/workstation/index.html", "docs/generated/database/new.md"],
                "deleted": ["docs/generated/database/old.md"],
            }}), encoding="utf-8")
            policy = root / "build/scripts/maintained-generation-outputs.json"
            policy.parent.mkdir(parents=True)
            policy.write_bytes((REPO_ROOT / policy.relative_to(root)).read_bytes())
            output = root / "output"
            subprocess.run(
                [sys.executable, "-c", select["run"]], cwd=root, check=True,
                env={**os.environ, "PYTHONPATH": str(REPO_ROOT / "build/scripts"), "GITHUB_OUTPUT": str(output)},
            )
            self.assertEqual(output.read_text(encoding="utf-8").splitlines(), [
                "paths<<EOF", "docs/status/doc-health-dashboard.md",
                "docs/generated/database/new.md", "docs/generated/database/old.md", "EOF",
            ])

    def test_refresh_workflows_run_weekly_and_default_to_opening_a_pr(self) -> None:
        for name in ("web-screenshot-capture.yml", "desktop-screenshot-capture.yml"):
            with self.subTest(workflow=name):
                workflow = self.load(name)
                self.assertEqual(len(workflow["on"]["schedule"]), 1)
                create_pr = workflow["on"]["workflow_dispatch"]["inputs"]["create_pr"]
                self.assertEqual((create_pr["type"], create_pr["default"]), ("boolean", "true"))

    def test_refresh_prs_never_reuse_a_branch_that_would_need_a_force_push(self) -> None:
        # Repository rules reject force-pushes (GH013), and create-pull-request
        # rebuilds an existing branch from the base, so each run needs a fresh
        # branch and closes the refresh PRs it supersedes.
        for name, prefix in (
            ("web-screenshot-capture.yml", "automation/web-screenshot-capture"),
            ("desktop-screenshot-capture.yml", "automation/desktop-screenshot-capture"),
        ):
            with self.subTest(workflow=name):
                workflow = self.load(name)
                publish = self.publish_step(workflow)
                self.assertEqual(
                    publish["with"]["branch"], f"{prefix}-${{{{ github.run_id }}}}-${{{{ github.run_attempt }}}}"
                )
                steps = next(job["steps"] for job in workflow["jobs"].values() if publish in job["steps"])
                close = steps[steps.index(publish) + 1]
                self.assertEqual(close["uses"], "./.github/actions/close-superseded-refresh-prs")
                self.assertEqual(close["if"], "${{ steps.refresh_pr.outputs.pull-request-number != '' }}")
                self.assertEqual(publish["id"], "refresh_pr")
                self.assertEqual(close["with"]["branch-prefix"], prefix)
                self.assertEqual(
                    close["with"]["keep-pr-number"], "${{ steps.refresh_pr.outputs.pull-request-number }}"
                )
                self.assertEqual(close["with"]["token"], publish["with"]["token"])

        action = (REPO_ROOT / ".github" / "actions" / "close-superseded-refresh-prs" / "action.yml").read_text(
            encoding="utf-8"
        )
        self.assertIn("select(.isCrossRepository | not)", action)
        self.assertIn("select(.number != ($ENV.KEEP_PR | tonumber))", action)
        self.assertNotIn("git push", action)

    def test_desktop_captures_are_validated_before_replacing_the_catalog(self) -> None:
        workflow = self.load("desktop-screenshot-capture.yml")
        steps = workflow["jobs"]["capture-screenshots"]["steps"]
        capture = next(step for step in steps if step.get("id") == "capture_desktop")
        validate = next(step for step in steps if step.get("name") == "Validate desktop screenshot captures")
        archive = next(step for step in steps if step.get("id") == "archive")
        self.assertLess(steps.index(validate), steps.index(archive))
        self.assertIn("-OutputDir $env:CAPTURE_DIR", capture["run"])
        self.assertIn('--output-dir "${{ env.CAPTURE_DIR }}"', validate["run"])
        self.assertNotIn("docs/screenshots", workflow["env"]["CAPTURE_DIR"])
        job = workflow["jobs"]["publish-screenshots"]
        self.assertEqual(job["needs"], "capture-screenshots")
        self.assertEqual(job["runs-on"], "ubuntu-latest")
        self.assertIn("success()", job["if"])
        steps = job["steps"]
        checkout = next(step for step in steps if step.get("id") == "checkout")
        download = next(step for step in steps if step.get("uses", "").startswith("actions/download-artifact@"))
        stage = next(step for step in steps if step.get("id") == "stage_catalog")
        self.assertEqual(checkout["with"]["ref"], "${{ needs.capture-screenshots.outputs.source-sha }}")
        self.assertEqual(download["with"]["artifact-ids"], "${{ needs.capture-screenshots.outputs.artifact-id }}")
        self.assertEqual(stage["env"]["CATALOG"], download["with"]["path"] + "/catalog")
        self.assertLess(steps.index(download), steps.index(stage))
        self.assertLess(stage["run"].index("validate-screenshot-captures.py"), stage["run"].index("-delete"))
        self.assertIn('cp "$CATALOG"/*.png "$OUTPUT_DIR/"', stage["run"])
        self.assertLess(steps.index(stage), steps.index(self.publish_step(workflow)))

    def test_web_routes_config_is_confined_to_scripts_dev(self) -> None:
        workflow = self.load("web-screenshot-capture.yml")
        steps = workflow["jobs"]["capture-web-screenshots"]["steps"]
        check = next(step for step in steps if step.get("id") == "validate_config")
        self.assertIn('base_dir = (repo_root / "scripts/dev")', check["run"])
        self.assertNotIn("${{", check["run"])
        for step_id in ("capture_web", "validate_web"):
            step = next(step for step in steps if step.get("id") == step_id)
            self.assertEqual(step["env"]["ROUTES_CONFIG"], "${{ steps.validate_config.outputs.safe_config }}")
