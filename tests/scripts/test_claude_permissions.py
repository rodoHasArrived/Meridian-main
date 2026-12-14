import json
import unittest
from pathlib import Path


class ClaudePermissionsTests(unittest.TestCase):
    def test_repository_denies_reading_local_secrets(self) -> None:
        settings = Path(__file__).resolve().parents[2] / ".claude" / "settings.json"
        deny = json.loads(settings.read_text(encoding="utf-8"))["permissions"]["deny"]
        self.assertIsInstance(deny, list)
        for rule in (
            "Read(./data/.mdc/**)",
            "Read(./config/appsettings.json)",
            "Read(./.env*)",
            "Read(./**/.env*)",
        ):
            with self.subTest(rule=rule):
                self.assertIn(rule, deny)
