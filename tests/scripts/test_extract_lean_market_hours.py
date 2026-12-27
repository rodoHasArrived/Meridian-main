"""The LEAN market-hours extraction selects one entry and changes none of its values."""

import importlib.util
import json
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "extract_lean_market_hours", ROOT / "tools/interop/extract_lean_market_hours.py"
)
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def database() -> dict:
    entry = {"market": "usa", "tickers": ["*"], "calendars": ["us"], "schedule": "day"}
    return {
        "2": {
            "calendars": {"us": {"days": {"closed": ["20260101"]}}, "in": {"days": {"closed": ["20260126"]}}},
            "schedules": {"day": [{"monday-friday": []}], "night": [{"monday-friday": []}]},
            "entries": {
                "equity": [{**entry, "market": "india", "calendars": ["in"]}, entry],
                "future": [{**entry, "market": "cme"}],
            },
        }
    }


class ExtractionTests(unittest.TestCase):
    def test_selects_only_the_us_equity_entry_with_its_calendar_and_schedule(self):
        source = database()
        selected = MODULE.extract(source)["2"]
        self.assertEqual({"us": source["2"]["calendars"]["us"]}, selected["calendars"])
        self.assertEqual({"day": source["2"]["schedules"]["day"]}, selected["schedules"])
        self.assertEqual({"equity": [source["2"]["entries"]["equity"][1]]}, selected["entries"])

    def test_refuses_another_format_version_and_an_ambiguous_entry(self):
        with self.assertRaises(SystemExit):
            MODULE.extract({"entries": {}})
        ambiguous = database()
        ambiguous["2"]["entries"]["equity"].append(ambiguous["2"]["entries"]["equity"][1])
        with self.assertRaises(SystemExit):
            MODULE.extract(ambiguous)

    def test_embedded_file_is_exactly_one_extraction(self):
        embedded = json.loads(MODULE.TARGET.read_text(encoding="utf-8"))
        self.assertEqual(embedded, MODULE.extract(embedded))


if __name__ == "__main__":
    unittest.main()
