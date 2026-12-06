import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path("build/scripts/docs/validate-skill-packages.py")
ROOTS = (Path(".claude/skills"), Path(".agents/skills"))


class PortablePackageCliTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.repo = Path(temporary.name)
        self.script = self.repo / SCRIPT
        self.script.parent.mkdir(parents=True)
        shutil.copy(ROOT / SCRIPT, self.script)
        for root in ROOTS:
            directory = self.repo / root
            (directory / "_shared").mkdir(parents=True)
            shutil.copytree(ROOT / root / "meridian-cleanup", directory / "meridian-cleanup")

    def run_check(self):
        return subprocess.run([sys.executable, str(self.script)], capture_output=True, text=True)

    def test_both_portable_packages_are_counted(self):
        result = self.run_check()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("2 portable skill packages", result.stdout)

    def test_reports_missing_manifests_in_both_roots(self):
        for root in ROOTS:
            (self.repo / root / "unfinished").mkdir()
        result = self.run_check()
        self.assertEqual(result.returncode, 1)
        for root in ROOTS:
            self.assertIn(f"{root / 'unfinished'}: missing SKILL.md", result.stdout)

    def test_missing_root_and_malformed_resource_report_together(self):
        shutil.rmtree(self.repo / ROOTS[0])
        resource = ROOTS[1] / "meridian-cleanup" / "assets"
        (self.repo / resource).touch()
        result = self.run_check()
        self.assertEqual(result.returncode, 1)
        self.assertIn("missing portable skill root", result.stdout)
        self.assertIn(f"{resource}: expected a resource directory", result.stdout)
