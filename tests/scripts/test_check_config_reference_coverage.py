"""Regression tests for build/scripts/docs/check-config-reference-coverage.py."""

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MODULE_PATH = ROOT / "build" / "scripts" / "docs" / "check-config-reference-coverage.py"

spec = importlib.util.spec_from_file_location("check_config_reference_coverage", MODULE_PATH)
assert spec is not None and spec.loader is not None
module = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = module
spec.loader.exec_module(module)


class ConfigReferenceCoverageTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)

    def write(self, relative: str, text: str) -> None:
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def docs(self, environment: str = "", settings: str = "") -> None:
        self.write("docs/reference/environment-variables.md", environment)
        self.write("docs/reference/appsettings-schema.md", settings)

    def test_undocumented_variable_is_reported(self) -> None:
        # The drift this check exists for: an accounting control was readable but undocumented.
        self.write("src/Host/Ledger.cs", 'Parse(configuration["MERIDIAN_LEDGER_CHART_ENFORCEMENT"])')
        self.docs(environment="| `MERIDIAN_LEDGER_SCHEMA_OTHER` text without a table end")
        errors = module.check(self.root)
        self.assertTrue(any("`MERIDIAN_LEDGER_CHART_ENFORCEMENT` is read by src/Host/Ledger.cs" in e for e in errors))

    def test_longer_name_does_not_document_a_shorter_one(self) -> None:
        self.write("src/Host/A.cs", 'Get("MERIDIAN_LEDGER_SCHEMA")')
        self.docs(environment="`MERIDIAN_LEDGER_SCHEMA_VERSION` is prose")
        self.assertEqual(len(module.check(self.root)), 1)

    def test_table_entry_nothing_reads_is_reported_but_prose_is_not(self) -> None:
        self.write("src/Host/A.cs", 'Get("MDC_KEPT")')
        self.docs(environment="| `MDC_KEPT` | x |\n| `MDC_RETIRED` | x |\n\n`MDC_EXAMPLE` is an example.\n")
        errors = module.check(self.root)
        self.assertEqual(len(errors), 1)
        self.assertIn("`MDC_RETIRED` is listed but nothing", errors[0])

    def test_variable_read_only_by_packaging_scripts_is_current(self) -> None:
        self.write("build/package.ps1", "$env:MDC_PAYLOAD_ROOT")
        self.docs(environment="| `MDC_PAYLOAD_ROOT` | x |\n")
        self.assertEqual(module.check(self.root), [])

    def test_comments_and_prefix_groups_are_not_variables(self) -> None:
        self.write(
            "src/Host/A.cs",
            '/// <c>"MDC_IN_COMMENT"</c>\nif (name.StartsWith("MDC_GROUP")) return;\nvar secrets = new[] { "MDC_IB_PASSWORD" };\n',
        )
        self.docs()
        self.assertEqual(module.check(self.root), [])

    def test_undocumented_sections_are_reported(self) -> None:
        self.write(
            "src/Host/A.cs",
            'public const string SectionKey = "PaperTrading:Costs";\n'
            'configuration.GetSection("Ledger:DailyReconciliation");\n'
            'section.GetSection("Urls");\n',
        )
        self.docs(settings="| `PaperTrading:Gateway` | sibling |\n")
        errors = module.check(self.root)
        self.assertEqual(len(errors), 2)
        self.assertTrue(any("`PaperTrading:Costs`" in error for error in errors))
        self.assertTrue(any("`Ledger:DailyReconciliation`" in error for error in errors))

    def test_section_is_documented_by_its_parent_or_child(self) -> None:
        self.write(
            "src/Host/A.cs",
            'const string SectionName = "ApiHost";\nx.GetSection("Backfill:Providers");\n',
        )
        self.docs(settings="`ApiHost:Urls` and `Backfill`")
        self.assertEqual(module.check(self.root), [])

    def test_build_output_is_not_scanned(self) -> None:
        self.write("src/Host/obj/Generated.cs", 'Get("MDC_GENERATED")')
        self.docs()
        self.assertEqual(module.check(self.root), [])

    def test_repository_references_match_source(self) -> None:
        self.assertEqual(module.check(ROOT), [])


if __name__ == "__main__":
    unittest.main()
