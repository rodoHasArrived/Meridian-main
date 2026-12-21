"""Regression tests for build/scripts/docs/check-module-map-coverage.py."""

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MODULE_PATH = ROOT / "build" / "scripts" / "docs" / "check-module-map-coverage.py"

spec = importlib.util.spec_from_file_location("check_module_map_coverage", MODULE_PATH)
assert spec is not None and spec.loader is not None
module = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = module
spec.loader.exec_module(module)

HEADER = "# Module Map\n\n| Layer | Projects | Rule |\n| --- | --- | --- |\n"


def build(root: Path, projects: dict[str, str], rows: list[str]) -> None:
    for name, extension in projects.items():
        folder = root / "src" / name
        folder.mkdir(parents=True, exist_ok=True)
        (folder / f"{name}.{extension}").write_text("<Project />", encoding="utf-8")
    path = root / "docs" / "architecture" / "module-map.md"
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(HEADER + "\n".join(rows) + "\n\nAfter the table `src/Ignored` is prose.\n", encoding="utf-8")


class ModuleMapCoverageTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)

    def test_exact_and_pattern_entries_cover_projects(self) -> None:
        build(
            self.root,
            {"Meridian.Ledger": "csproj", "Meridian.FSharp.Ledger": "fsproj", "Meridian.Execution.Sdk": "csproj"},
            [
                "| Ledger | `src/Meridian.Ledger`, `src/Meridian.FSharp.Ledger` | Own books |",
                "| Execution | `src/Meridian.Execution*` | Own orders |",
            ],
        )
        self.assertEqual(module.check(self.root), [])

    def test_new_fsharp_project_without_a_row_is_reported(self) -> None:
        # The drift this check exists for: a new F# library was added to src/ but no layer row named it.
        build(
            self.root,
            {"Meridian.FSharp.Ledger": "fsproj", "Meridian.FSharp.Pricing": "fsproj"},
            ["| Ledger | `src/Meridian.FSharp.Ledger` | Own books |"],
        )
        errors = module.check(self.root)
        self.assertEqual(len(errors), 1)
        self.assertIn("`src/Meridian.FSharp.Pricing` is not named", errors[0])

    def test_stale_entry_and_unmatched_pattern_are_reported(self) -> None:
        build(
            self.root,
            {"Meridian.Core": "csproj"},
            ["| Core | `src/Meridian.Core`, `src/Meridian.Retired`, `src/Meridian.Gone*` | Rule |"],
        )
        errors = module.check(self.root)
        self.assertTrue(any("`src/Meridian.Retired` names no path" in error for error in errors))
        self.assertTrue(any("pattern `src/Meridian.Gone*` matches no project" in error for error in errors))

    def test_folders_without_project_files_are_not_required(self) -> None:
        build(self.root, {"Meridian.Core": "csproj"}, ["| Core | `src/Meridian.Core`, `src/Meridian.Ui/dashboard` | Rule |"])
        (self.root / "src" / "Meridian.Ui" / "dashboard").mkdir(parents=True)
        self.assertEqual(module.check(self.root), [])

    def test_prose_after_the_table_is_ignored(self) -> None:
        build(self.root, {"Meridian.Core": "csproj"}, ["| Core | `src/Meridian.Core` | Rule |"])
        self.assertEqual(module.check(self.root), [])

    def test_repository_module_map_names_every_source_project(self) -> None:
        self.assertEqual(module.check(ROOT), [])


if __name__ == "__main__":
    unittest.main()
