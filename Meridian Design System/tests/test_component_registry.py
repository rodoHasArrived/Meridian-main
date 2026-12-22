import importlib.util
from pathlib import Path
import sys
import unittest


SCRIPTS = Path(__file__).resolve().parents[1] / "scripts"
sys.path.insert(0, str(SCRIPTS))
try:
    spec = importlib.util.spec_from_file_location("generate_families", SCRIPTS / "generate_families.py")
    registry = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(registry)
finally:
    sys.path.remove(str(SCRIPTS))


class ComponentRegistryTests(unittest.TestCase):
    def setUp(self):
        record, phantom, multiply_owned = registry.build(*registry.load())
        self.assertEqual(([], []), (phantom, multiply_owned))
        self.registry = registry.expand_registry(record)
        self.exports = {row["name"]: row for row in self.registry["exports"]}

    def test_native_table_mapping_exposes_its_contract_and_portable_source(self):
        grid = self.exports["DataGrid"]
        self.assertEqual(("meridian.DataGrid", "composites", "supported"), (grid["id"], grid["layer"], grid["lifecycle"]))
        self.assertIn("missing-versus-zero", grid["supportedStates"])
        self.assertEqual("available", grid["contract"]["implementation"]["wpf"]["availability"])
        self.assertEqual("available", grid["contract"]["implementation"]["browser"]["availability"])
        self.assertIn("components/core/format.js", self.registry["sourceContracts"][grid["source"]]["dependencies"])

    def test_lifecycle_preserves_public_release_candidates_and_retired_ids(self):
        self.assertEqual("experimental", self.exports["EvidenceRail"]["lifecycle"])
        self.assertEqual("release-candidate", self.exports["EvidenceRail"]["stability"])
        self.assertEqual("patterns", self.exports["OptimisticCell"]["layer"])
        retired = {row["name"]: row for row in self.registry["retiredExports"]}
        self.assertNotIn("DenseDataTable", self.exports)
        self.assertEqual("meridian.DataGrid", retired["DenseDataTable"]["replacement"])
        for row in self.registry["compatibility"]:
            self.assertEqual("retired", row["lifecycle"])
            self.assertTrue(row["retiredIn"].strip())

    def test_retired_browser_module_must_be_gone_and_stay_under_its_platform(self):
        registry.retired_path("browser", "src/Meridian.Ui/dashboard/src/design-system/primitives.tsx")
        with self.assertRaisesRegex(ValueError, "still exists"):
            registry.retired_path("browser", "src/Meridian.Ui/dashboard/src/components/ui/button.tsx")
        with self.assertRaisesRegex(ValueError, "Invalid browser implementation"):
            registry.retired_path("browser", "src/Meridian.Wpf/Styles/ThemeTokens.xaml")

    def test_rejects_invalid_platform_paths_and_missing_migration(self):
        with self.assertRaisesRegex(ValueError, "Invalid wpf implementation"):
            registry.platform_paths("wpf", ["src/Meridian.Wpf/../Meridian.Ui/button.tsx"])
        with self.assertRaisesRegex(ValueError, "requires a successor"):
            registry.add_contract(self.exports["Button"], {
                "lifecycle": "deprecated", "purpose": "Run an action.", "capabilities": ["Run"],
                "accessibility": "Name the action.", "financialSemantics": "Show scope.",
                "limitations": "The caller handles permission.",
            })
