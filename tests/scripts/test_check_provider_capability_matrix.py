"""Regression tests for build/scripts/docs/check-provider-capability-matrix.py."""

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MODULE_PATH = ROOT / "build" / "scripts" / "docs" / "check-provider-capability-matrix.py"

spec = importlib.util.spec_from_file_location("check_provider_capability_matrix", MODULE_PATH)
assert spec is not None and spec.loader is not None
module = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = module
spec.loader.exec_module(module)

HEADER = (
    "# Provider Capability Matrix\n\n"
    "The matrix covers the {count} direct folders under Adapters.\n\n"
    "| Adapter folder (provider ID) | Streaming | Historical | Search | Options | Corporate actions | Brokerage | Capability boundary |\n"
    "| --- | --- | --- | --- | --- | --- | --- | --- |\n"
)

CATALOG = (
    "public static class ProviderCapabilityDescriptorCatalog\n{\n"
    "    public static IReadOnlyList<ProviderAdapterFamilyExclusion> ExcludedAdapterFamilies { get; } =\n"
    "    [\n"
    '        new("Core", "Shared primitives."),\n'
    '        new("Declarative", "Configuration-defined instances.")\n'
    "    ];\n}\n"
)


def build(root: Path, folders: list[str], rows: list[str], count: int | None = None) -> None:
    adapters = root / "src" / "Meridian.Infrastructure" / "Adapters"
    for folder in folders:
        (adapters / folder).mkdir(parents=True, exist_ok=True)
    (adapters / "Core").mkdir(parents=True, exist_ok=True)
    (adapters / "Core" / "ProviderCapabilityDescriptorCatalog.cs").write_text(CATALOG, encoding="utf-8")
    matrix = root / "docs" / "reference" / "provider-capability-matrix.md"
    matrix.parent.mkdir(parents=True, exist_ok=True)
    total = len(set(folders) | {"Core"}) if count is None else count
    matrix.write_text(HEADER.format(count=total) + "".join(r + "\n" for r in rows) + "\n## Next\n", encoding="utf-8")


ROW_CORE = "| `Core` | — | — | — | — | — | — | Shared. |"
ROW_DECL = "| `Declarative` | — | — | — | — | — | — | Per-instance historical providers. |"
ROW_ALPACA = "| `Alpaca` (`alpaca`) | Yes | Yes | Yes | Yes | Yes | Yes | Broker and data. |"


class CheckProviderCapabilityMatrixTests(unittest.TestCase):
    def run_check(self, folders, rows, count=None):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            build(root, folders, rows, count)
            return module.check(root)

    def test_complete_matrix_passes(self):
        self.assertEqual(self.run_check(["Alpaca", "Declarative"], [ROW_ALPACA, ROW_CORE, ROW_DECL]), [])

    def test_missing_folder_row_is_reported(self):
        errors = self.run_check(["Alpaca", "Declarative"], [ROW_ALPACA, ROW_CORE])
        self.assertTrue(any("`Declarative` has no row" in e for e in errors), errors)

    def test_row_without_folder_is_reported(self):
        errors = self.run_check(["Alpaca"], [ROW_ALPACA, ROW_CORE, ROW_DECL], count=2)
        self.assertTrue(any("row `Declarative` names no folder" in e for e in errors), errors)

    def test_stale_folder_count_is_reported(self):
        errors = self.run_check(["Alpaca", "Declarative"], [ROW_ALPACA, ROW_CORE, ROW_DECL], count=2)
        self.assertTrue(any("covers 2 direct folders" in e and "has 3" in e for e in errors), errors)

    def test_duplicate_row_is_reported(self):
        errors = self.run_check(["Alpaca", "Declarative"], [ROW_ALPACA, ROW_ALPACA, ROW_CORE, ROW_DECL])
        self.assertTrue(any("`Alpaca` has more than one row" in e for e in errors), errors)

    def test_excluded_family_with_yes_cell_is_reported(self):
        bad = "| `Declarative` | — | Yes | — | — | — | — | Claims a catalog slot. |"
        errors = self.run_check(["Alpaca", "Declarative"], [ROW_ALPACA, ROW_CORE, bad])
        self.assertTrue(any("excluded from the provider catalog" in e and "Historical" in e for e in errors), errors)

    def test_repository_matrix_is_current(self):
        self.assertEqual(module.check(ROOT), [])


if __name__ == "__main__":
    unittest.main()
