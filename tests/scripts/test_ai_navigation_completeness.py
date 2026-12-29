"""Developer scenarios for complete dependency discovery and financial owner routing."""
from __future__ import annotations

import importlib.util
import json
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
REFRESH_NAVIGATION = (
    "Run python3 build/scripts/docs/generate-ai-navigation.py "
    "--json-output docs/ai/generated/repo-navigation.json "
    "--markdown-output docs/ai/generated/repo-navigation.md "
    "--recent-changes-output docs/ai/generated/recent-changes.md --summary"
)
SPEC = importlib.util.spec_from_file_location("navigation_completeness", ROOT / "build/scripts/docs/generate-ai-navigation.py")
assert SPEC and SPEC.loader
nav = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = nav
SPEC.loader.exec_module(nav)


class NavigationCompletenessTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)

    def write(self, path, content=""):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content, encoding="utf-8")
        return target

    def project(self, path, references=()):
        refs = "".join(f'<ProjectReference Include="{reference}" />' for reference in references)
        self.write(path, f"<Project><ItemGroup>{refs}</ItemGroup></Project>")

    def registry(self, modules):
        # JSON is a YAML subset and avoids a second fixture serializer.
        self.write("docs/source/data/source-modules.yml", json.dumps({"modules": modules}))

    def module(self, identifier, path, name, purpose):
        self.project(f"{path}/{name}.csproj")
        self.write(f"{path}/README.md", f"# {name}\n\n{purpose}\n")
        return {"id": identifier, "path": path, "name": name, "purpose": purpose,
                "owner_lane": "Synthetic financial owner", "readme": f"{path}/README.md"}

    def dataset(self):
        return nav.build_dataset(self.root, recent_days=0)

    def test_new_unseeded_financial_adapter_keeps_all_source_edges_but_no_test_edges(self):
        self.project("src/Meridian.Contracts/Meridian.Contracts.csproj")
        self.project("src/Unseeded/Unseeded.fsproj", [r"..\Meridian.Contracts\Meridian.Contracts.csproj"])
        self.project("src/Meridian.Application/Meridian.Application.csproj",
                     ["../Unseeded/Unseeded.fsproj", "../../tests/Helper/Helper.csproj", "../Outside/Absent.csproj"])
        self.project("tests/Helper/Helper.csproj", ["../../src/Unseeded/Unseeded.fsproj"])

        data = self.dataset()
        self.assertEqual({("Meridian.Application", "Unseeded"), ("Unseeded", "Meridian.Contracts")},
                         {(item["from"], item["to"]) for item in data["dependencies"]})
        self.assertTrue(all(set(item) == {"from", "to", "reason"} for item in data["dependencies"]))
        index = {item["name"]: item for item in data["projectIndex"]}
        self.assertEqual(["Unseeded"], index["Helper"]["covers"])
        self.assertFalse(index["Unseeded"]["catalogued"])
        self.assertNotIn("Unseeded", {item["name"] for item in data["projects"]})

    def test_registry_moves_owner_and_renames_project_without_a_second_inventory(self):
        module = self.module("SRC-DESIGN-FINANCIAL-OPERATIONS", "src/ChangedOwner", "Changed.Accounting",
                             "Prepare reviewed accounting instructions, never post journals.")
        self.registry([module])
        data = self.dataset()
        project = next(item for item in data["projects"] if item["name"] == "Changed.Accounting")
        route = next(item for item in data["taskRoutes"] if item["id"] == "accounting-operations")
        self.assertEqual(module["path"], project["path"])
        self.assertEqual(module["purpose"], project["summary"])
        self.assertEqual(["Changed.Accounting"], route["startProjects"])
        self.assertEqual([module["readme"]], route["authoritativeDocs"])
        self.assertEqual("Accounting preparation, reconciliation, and close",
                         nav._subsystem_for_path("src/ChangedOwner/Ledger/Preparation.cs", data["subsystems"]))
        indexed = next(item for item in data["projectIndex"] if item["name"] == "Changed.Accounting")
        self.assertTrue(indexed["catalogued"])
        self.assertEqual(project["subsystem"], indexed["subsystem"])

    def test_missing_owner_or_readme_does_not_advertise_an_unsupported_route(self):
        self.registry([{"id": "SRC-DESIGN-INSTRUMENTS", "path": "src/Missing", "readme": "src/Missing/README.md"}])
        self.assertNotIn("instrument-economics", {item["id"] for item in self.dataset()["taskRoutes"]})
        self.project("src/Missing/Missing.csproj")
        self.assertNotIn("instrument-economics", {item["id"] for item in self.dataset()["taskRoutes"]})
        self.write("src/Missing/README.md", "# Retained module")
        self.assertIn("instrument-economics", {item["id"] for item in self.dataset()["taskRoutes"]})

    def test_registry_cannot_route_to_an_owner_outside_the_checkout(self):
        (self.root / "src").mkdir()
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as outside:
            external = Path(outside)
            (external / "README.md").write_text("# External owner", encoding="utf-8")
            (external / "External.csproj").write_text("<Project />", encoding="utf-8")
            self.registry([{"id": "SRC-DESIGN-REPORTING", "path": "src/../../" + external.name,
                            "readme": str(external / "README.md")}])
            data = self.dataset()
        self.assertNotIn("governed-reporting", {item["id"] for item in data["taskRoutes"]})
        self.assertNotIn("External", {item["name"] for item in data["projects"]})

    def test_registry_backed_recent_changes_report_the_financial_owner(self):
        module = self.module("SRC-DESIGN-REPORTING", "src/Reports", "Synthetic.Reporting", "Govern retained reports.")
        self.registry([module])
        self.write("src/Reports/RetainedPopulation.cs", "// synthetic")
        data = self.dataset()
        git = SimpleNamespace(returncode=0, stdout="2026-12-05T09:00:00+00:00\tabc123\tRetain report population\nsrc/Reports/RetainedPopulation.cs\n")
        with patch.object(nav.subprocess, "run", return_value=git):
            changes = nav.collect_recent_source_changes(self.root, data["subsystems"], days=14, limit=40)
        self.assertEqual(1, len(changes))
        self.assertEqual("Governed reporting, retained populations, and shared read models", changes[0]["subsystem"])

    def test_malformed_existing_registry_fails_instead_of_inventing_financial_ownership(self):
        self.write("docs/source/data/source-modules.yml", 'modules: "not a module list"')
        with self.assertRaisesRegex(ValueError, "Invalid source-module registry"):
            self.dataset()


class CurrentRepositoryNavigationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.data = nav.build_dataset(ROOT, recent_days=0)
        cls.committed = json.loads((ROOT / "docs/ai/generated/repo-navigation.json").read_text(encoding="utf-8"))
        spec = importlib.util.spec_from_file_location("financial_context_budget", ROOT / "build/scripts/ai/context_budget.py")
        assert spec and spec.loader
        cls.consumer = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = cls.consumer
        spec.loader.exec_module(cls.consumer)

    def test_graph_contains_every_declared_source_edge_and_preserves_old_edges(self):
        sources = [item for item in self.data["projectIndex"] if item["area"] == "source"]
        names = {item["name"] for item in sources}
        expected = {(item["name"], target) for item in sources for target in item["projectReferences"] if target in names}
        actual = {(item["from"], item["to"]) for item in self.data["dependencies"]}
        self.assertEqual(expected, actual)
        committed_edges = {(item["from"], item["to"]) for item in self.committed["dependencies"]}
        self.assertEqual(expected, committed_edges, "Committed navigation edges are stale. " + REFRESH_NAVIGATION)
        self.assertEqual(len(committed_edges), len(self.committed["dependencies"]),
                         "Committed navigation contains duplicate edges. " + REFRESH_NAVIGATION)
        self.assertEqual(len(actual), len(self.data["dependencies"]))
        self.assertIn(("Meridian.Application", "Meridian.FinancialOperations"), actual)
        self.assertIn(("Meridian.Backtesting", "Meridian.Instruments"), actual)
        seeded = [item for item in self.data["projects"] if item["name"] in nav.PROJECT_SEEDS]
        self.assertTrue({(item["from"], item["to"]) for item in nav.build_dependencies(seeded)} <= actual)

    def test_existing_curated_routes_keep_their_payloads_and_new_routes_use_real_docs(self):
        existing = nav.build_routes(self.data["subsystems"], self.data["symbols"])
        actual = {item["id"]: item for item in self.data["taskRoutes"]}
        committed_routes = {item["id"]: item for item in self.committed["taskRoutes"]}
        self.assertEqual(actual, committed_routes, "Committed navigation routes are stale. " + REFRESH_NAVIGATION)
        self.assertEqual(len(committed_routes), len(self.committed["taskRoutes"]),
                         "Committed navigation contains duplicate route IDs. " + REFRESH_NAVIGATION)
        # These are the pre-expansion curated route identities/entry projects, not new
        # values read back through the implementation under test.
        baseline_starts = {
            "installed-runtime": ["Meridian.Launcher", "Meridian.LifecycleSupervisor", "Meridian.Setup"],
            "provider-work": ["Meridian.ProviderSdk", "Meridian.Infrastructure", "Meridian.Storage"],
            "browser-workstation": ["Meridian.Ui.Dashboard", "Meridian.Ui.Services", "Meridian.Ui.Shared"],
            "wpf-workflow": ["Meridian.Wpf", "Meridian.Ui.Services", "Meridian.Ui.Shared", "Meridian"],
            "storage-investigation": ["Meridian.Storage", "Meridian.Application"],
            "mcp-surface": ["Meridian.Mcp"],
            "ledger-mcp-reads": ["Meridian.Mcp", "Meridian.Ledger"],
        }
        for identifier, starts in baseline_starts.items():
            self.assertEqual(starts, actual[identifier]["startProjects"])
        for route in existing:
            self.assertEqual(route, actual[route["id"]])
        expected = {"accounting-operations": {"Meridian.FinancialOperations", "Meridian.Storage.Accounting", "Meridian.Ledger"},
                    "instrument-economics": {"Meridian.Instruments", "Meridian.ReferenceData"},
                    "governed-reporting": {"Meridian.Reporting", "Meridian.Reporting.ReadModels", "Meridian.Documents"}}
        for identifier, starts in expected.items():
            route = actual[identifier]
            self.assertEqual(starts, set(route["startProjects"]))
            self.assertTrue(all((ROOT / path).is_file() for path in route["authoritativeDocs"]))
            self.assertTrue(set(route) == set(existing[0]))
        self.assertIn("docs/domain/contractual-cash-flow-projection.md", actual["instrument-economics"]["authoritativeDocs"])

    def test_every_route_points_at_assets_that_exist(self):
        """A route that names a missing doc, project, symbol, skill or agent sends an assistant nowhere."""
        projects = {item["name"] for item in self.data["projects"]}
        subsystems = {item["id"] for item in self.data["subsystems"]}
        for seed in nav.TASK_ROUTE_SEEDS:
            # build_routes drops an unknown symbol silently, so check the seed itself.
            unknown = set(seed["startSymbols"]) - {item["name"] for item in nav.SYMBOL_CATALOG}
            self.assertFalse(unknown, f"{seed['id']} names symbols missing from SYMBOL_CATALOG: {sorted(unknown)}")
        for route in self.data["taskRoutes"]:
            with self.subTest(route=route["id"]):
                missing_docs = [path for path in route["authoritativeDocs"] if not (ROOT / path).is_file()]
                self.assertFalse(missing_docs, f"missing authoritative docs: {missing_docs}")
                self.assertTrue(route["authoritativeDocs"], "a route must name at least one authoritative doc")
                self.assertFalse(set(route["startProjects"]) - projects)
                self.assertFalse(set(route["subsystems"]) - subsystems)
                for symbol in route["startSymbols"]:
                    self.assertTrue((ROOT / symbol["path"]).is_file(), symbol["path"])
                skill = route["recommendedSkill"]
                self.assertTrue((ROOT / ".claude/skills" / skill / "SKILL.md").is_file(), f"unknown skill {skill}")
                agent = route["recommendedAgent"]
                self.assertTrue(any((ROOT / ".github/agents" / f"{agent}{suffix}").is_file()
                                    for suffix in (".md", ".agent.md")), f"unknown agent {agent}")
                keywords = route["keywords"]
                self.assertEqual(len(keywords), len({item.strip().lower() for item in keywords}), "duplicate keyword")

    def test_every_seeded_subsystem_is_reachable_through_a_task_route(self):
        """Execution/risk and backtesting had a subsystem but no route, so tasks there got no docs or skill."""
        routed = {subsystem for route in self.data["taskRoutes"] for subsystem in route["subsystems"]}
        self.assertFalse(set(nav.SUBSYSTEM_SEEDS) - routed,
                         "Add a TASK_ROUTE_SEEDS entry for each subsystem without a route.")

    def test_every_source_project_has_a_navigation_owner(self):
        """Fourteen src projects, portfolio records and identity among them, once belonged to no
        subsystem, so a task there got no route, docs or skill."""
        owned = {path for subsystem in self.data["subsystems"] for path in subsystem["projectPaths"]}
        source_projects = sorted({file.parent.relative_to(ROOT).as_posix()
                                  for pattern in ("src/*/*.csproj", "src/*/*.fsproj") for file in ROOT.glob(pattern)})
        self.assertGreater(len(source_projects), 30, "the src project glob found too little to prove anything")
        self.assertEqual([], [path for path in source_projects if path not in owned],
                         "Give each project a PROJECT_SEEDS entry or a FINANCIAL_ROUTES module, then refresh. "
                         + REFRESH_NAVIGATION)

    def test_a_shared_subsystem_alone_does_not_select_a_route(self):
        """Browser and WPF share one subsystem; the first declared route used to win for any file in it."""
        task = "fix null check"
        cases = [(["src/Meridian.Wpf/ViewModels/ShellViewModel.cs"], "wpf-workflow"),
                 (["src/Meridian.Risk/RiskRule.cs"], "pre-trade-risk"),
                 (["src/Meridian.Application/SecurityMaster/Any.cs"], "security-master"),
                 (["src/Meridian.Application/Pipeline/EventPipeline.cs"], None),
                 ([], None)]
        for targets, expected in cases:
            with self.subTest(targets=targets):
                subsystem, _, _ = self.consumer._score_subsystems(self.data, task, targets)
                route, _, _ = self.consumer._score_routes(self.data, task, subsystem, targets)
                self.assertEqual(expected, route)
        # Keyword-less text in a subsystem several routes share names the subsystem and no route.
        subsystem, _, _ = self.consumer._score_subsystems(self.data, "options chain greeks pricing", [])
        self.assertEqual("domain-ledger-fsharp", subsystem)
        self.assertEqual((None, None, 0), self.consumer._score_routes(self.data, "options chain greeks pricing", subsystem, []))

    def test_start_paths_exist_and_sit_inside_a_start_project(self):
        projects = {item["name"]: item["path"] for item in self.data["projects"]}
        seen = 0
        for route in self.data["taskRoutes"]:
            for path in route["startPaths"]:
                seen += 1
                self.assertTrue((ROOT / path).is_dir(), f"{route['id']}: {path} is not a folder")
                self.assertTrue(any(path == projects[name] or path.startswith(projects[name] + "/")
                                    for name in route["startProjects"] if name in projects),
                                f"{route['id']}: {path} is outside its start projects")
        self.assertGreater(seen, 0)

    def test_removing_a_route_leaves_its_subsystem_unreachable_and_is_detected(self):
        seeds = [seed for seed in nav.TASK_ROUTE_SEEDS if seed["id"] != "backtesting-work"]
        with patch.object(nav, "TASK_ROUTE_SEEDS", seeds):
            routes = nav.build_routes(self.data["subsystems"], self.data["symbols"])
        routed = {subsystem for route in routes for subsystem in route["subsystems"]}
        self.assertIn("backtesting-research", set(nav.SUBSYSTEM_SEEDS) - routed)

    def test_task_routing_consumer_recognizes_financial_work_and_source_paths(self):
        cases = [("Review accounting preparation and reconciliation close", "accounting-operations", "Meridian.FinancialOperations"),
                 ("Review instrument economics cash-flow and reference data", "instrument-economics", "Meridian.Instruments"),
                 ("Review reporting retained population restatement", "governed-reporting", "Meridian.Reporting")]
        for task, expected, project in cases:
            with self.subTest(task=task):
                subsystem, _, _ = self.consumer._score_subsystems(self.data, task, [f"src/{project}/Synthetic.cs"])
                route, _, _ = self.consumer._score_routes(self.data, task, subsystem)
                self.assertEqual(expected, subsystem)
                self.assertEqual(expected, route)

    def test_committed_catalog_agrees_with_mcp_routing_fixture(self):
        fixture = ROOT / "tests/scripts/fixtures/ai-navigation-routing.json"
        for case in json.loads(fixture.read_text(encoding="utf-8")):
            with self.subTest(task=case["task"]):
                targets = case.get("targetFiles", [])
                subsystem, _, scores = self.consumer._score_subsystems(self.committed, case["task"], targets)
                route, _, route_score = self.consumer._score_routes(self.committed, case["task"], subsystem, targets)
                self.assertEqual(case["subsystem"], subsystem)
                self.assertEqual(case["subsystemScore"], scores.get(subsystem))
                self.assertEqual(case["route"], route)
                self.assertEqual(case["routeScore"], route_score if route else None)


if __name__ == "__main__":
    unittest.main()
