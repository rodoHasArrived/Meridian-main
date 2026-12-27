"""Keep .gitleaks.toml exceptions scoped to the placeholder they excuse.

Gitleaks 8.25 skips a whole file when any top-level ``[[allowlists]]`` entry's ``paths`` match
it, before any rule runs, even when that entry also sets ``condition = "AND"`` with ``regexes`` or
``stopwords``. Such an entry looks line-scoped but leaves every other line of the file unscanned.
Line-scoped exceptions therefore live under ``[[rules]] id = "generic-api-key"`` as
``[[rules.allowlists]]``, where a path match only excuses the listed placeholder or digest.
"""
from __future__ import annotations

import re
import tomllib
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
CONFIG = ROOT / ".gitleaks.toml"

# The whole-file exclusions the repository accepts: generated files that can never hold a
# credential. Adding one is a deliberate, reviewed decision.
WHOLE_FILE_EXCLUSIONS = {
    "generated-database-catalog-fingerprints": ["^database/manifest/catalog\\.json$"],
}


class GitleaksConfigTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.config = tomllib.loads(CONFIG.read_text(encoding="utf-8"))

    def test_default_rules_remain_active(self) -> None:
        self.assertIs(self.config.get("extend", {}).get("useDefault"), True)

    def test_top_level_allowlists_are_only_reviewed_whole_file_exclusions(self) -> None:
        entries = self.config.get("allowlists", [])
        for entry in entries:
            narrowing = sorted(set(entry) & {"condition", "regexes", "regexTarget", "stopwords", "commits"})
            self.assertEqual(
                narrowing, [],
                f"Top-level allowlist {entry.get('id')!r} sets {narrowing}, but Gitleaks 8.25 skips every "
                "file its paths match regardless; move it under [[rules.allowlists]].")
        self.assertEqual({entry.get("id"): entry.get("paths") for entry in entries}, WHOLE_FILE_EXCLUSIONS)

    def test_rule_exceptions_are_bound_to_a_path_and_a_placeholder(self) -> None:
        rules = self.config.get("rules", [])
        self.assertEqual([rule.get("id") for rule in rules], ["generic-api-key"],
                         "Only extend default rules here; do not redefine their detection.")
        rule = rules[0]
        self.assertEqual(sorted(set(rule) - {"allowlists"}), ["id"],
                         "Extending generic-api-key must not replace its regex, entropy or keywords.")
        exceptions = rule.get("allowlists", [])
        self.assertGreater(len(exceptions), 0)
        for entry in exceptions:
            label = entry.get("description", "<undescribed>")
            self.assertTrue(entry.get("description"), "Every exception explains what it excuses.")
            self.assertEqual(entry.get("condition"), "AND", f"{label}: path and placeholder must both match.")
            self.assertTrue(entry.get("paths"), f"{label}: exceptions must be scoped to a path.")
            self.assertTrue(entry.get("stopwords") or entry.get("regexes"),
                            f"{label}: a path-only exception excuses the whole file for this rule.")
            for pattern in entry.get("paths", []) + entry.get("regexes", []):
                re.compile(pattern)
            for stopword in entry.get("stopwords", []):
                self.assertGreaterEqual(len(stopword), 6, f"{label}: stopword {stopword!r} is too broad.")


if __name__ == "__main__":
    unittest.main()
