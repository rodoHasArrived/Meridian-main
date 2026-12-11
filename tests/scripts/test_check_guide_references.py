from __future__ import annotations

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = REPO_ROOT / "build" / "scripts" / "docs" / "check-guide-references.py"
SPEC = importlib.util.spec_from_file_location("check_guide_references", SCRIPT_PATH)
assert SPEC and SPEC.loader
guard = importlib.util.module_from_spec(SPEC)
sys.modules["check_guide_references"] = guard
SPEC.loader.exec_module(guard)

HELP = 'const string Help = @"\n    --backfill   Run a backfill\n    --check-config  Validate\n";\n'


def scan(guide_text: str, extra_files: tuple[str, ...] = ()) -> list[str]:
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp_dir:
        root = Path(temp_dir)
        help_path = root / guard.HELP_SOURCE
        help_path.parent.mkdir(parents=True, exist_ok=True)
        help_path.write_text(HELP, encoding="utf-8")
        for relative in extra_files:
            target = root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text("", encoding="utf-8")
        guide = root / "docs/start/guide.md"
        guide.parent.mkdir(parents=True, exist_ok=True)
        guide.write_text(guide_text, encoding="utf-8")
        return guard.find_problems(root, ("docs/start/guide.md",))


class GuideReferenceTests(unittest.TestCase):
    def test_existing_path_and_documented_option_pass(self) -> None:
        text = (
            "Run `scripts/ci.sh`.\n\n```bash\n"
            "dotnet run --project src/Meridian/Meridian.csproj -- \\\n  --backfill --check-config\n```\n"
        )
        self.assertEqual(scan(text, ("scripts/ci.sh",)), [])

    def test_missing_path_is_reported(self) -> None:
        problems = scan("See `.github/workflows/renamed.yml`.\n")
        self.assertEqual(len(problems), 1)
        self.assertIn("renamed.yml", problems[0])

    def test_undocumented_host_option_is_reported(self) -> None:
        text = "```bash\ndotnet run --project src/Meridian/Meridian.csproj -- --run-backtest\n```\n"
        problems = scan(text)
        self.assertEqual(len(problems), 1)
        self.assertIn("--run-backtest", problems[0])

    def test_options_of_other_commands_are_ignored(self) -> None:
        text = "```bash\nnpm --prefix src/Meridian.Ui/dashboard ci --include=optional\n```\n"
        self.assertEqual(scan(text), [])

    def test_placeholders_and_line_suffixes_are_not_paths(self) -> None:
        text = "Use `src/<Project>/` and `scripts/ci.sh:42`.\n"
        self.assertEqual(scan(text, ("scripts/ci.sh",)), [])

    def test_repository_guides_have_no_problems(self) -> None:
        self.assertEqual(guard.find_problems(REPO_ROOT), [])


if __name__ == "__main__":
    unittest.main()
