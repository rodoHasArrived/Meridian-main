"""Migration waivers live in one file per script, so two pull requests with a waiver do not conflict."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import tempfile
import unittest

from tools.schema_control.cli import DEFAULT_WAIVERS, main
from tools.schema_control.waivers import load_waivers, shared_list, split_waivers, waiver_file

REPO = Path(__file__).resolve().parents[2]
LEDGER = "src/Meridian.Storage/Ledger/Migrations"


def waiver(name: str, rule: str = "migration-drop-object", reason: str = "Synthetic.") -> dict:
    return {"path": f"{LEDGER}/{name}.sql", "rule_id": rule, "reason": reason, "review_after": "2099-01-01"}


class WaiverTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.directory = self.root / "migration-waivers"

    def write(self, path: Path, *items: dict, **extra) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps({"version": 1, "destructive_changes": list(items), **extra}), encoding="utf-8")

    def test_the_repository_has_no_shared_list(self) -> None:
        self.assertTrue(load_waivers(REPO / DEFAULT_WAIVERS)["destructive_changes"])
        self.assertFalse(
            shared_list(REPO / DEFAULT_WAIVERS).exists(),
            "Run `python build/scripts/schema-control.py split-waivers` to move its entries into their own files.")

    def test_file_name_follows_the_script(self) -> None:
        self.assertEqual("Ledger/V_ledger_030__x.json", waiver_file(f"{LEDGER}/V_ledger_030__x.sql"))
        self.assertEqual("Meridian.Identity/001_a.json", waiver_file("src/Meridian.Identity/Migrations/001_a.sql"))
        for path in ("retired-set", "../../outside.sql", "a/../Migrations/x.sql"):
            target = (self.directory / waiver_file(path)).resolve()
            self.assertTrue(target.is_relative_to(self.directory.resolve()), path)
        with self.assertRaises(ValueError):
            waiver_file("")

    def test_split_keeps_every_waiver_and_can_run_twice(self) -> None:
        self.write(shared_list(self.directory), waiver("002_b"), waiver("001_a"), waiver("001_a", "migration-truncate"),
                   removed_migrations=[{"path": f"{LEDGER}/001_a.sql", "reason": "Duplicate.", "review_after": "2099-01-01"}])
        before = load_waivers(self.directory)
        self.assertEqual(["Ledger/001_a.json", "Ledger/002_b.json"], split_waivers(self.directory))
        self.assertEqual(before, load_waivers(self.directory))
        self.assertEqual(3, len(before["destructive_changes"]))
        self.assertEqual(1, len(before["removed_migrations"]))
        self.assertFalse(shared_list(self.directory).exists())
        self.assertEqual([], split_waivers(self.directory))

    def test_an_older_branch_list_adds_only_its_new_entry(self) -> None:
        self.write(self.directory / "Ledger/001_a.json", waiver("001_a"))
        self.write(shared_list(self.directory), waiver("001_a"), waiver("003_mine"))
        self.assertEqual(2, len(load_waivers(self.directory)["destructive_changes"]))
        self.assertEqual(["Ledger/003_mine.json"], split_waivers(self.directory))

    def test_contradicting_texts_are_refused_without_a_change(self) -> None:
        self.write(self.directory / "Ledger/001_a.json", waiver("001_a", reason="Reviewed."))
        self.write(shared_list(self.directory), waiver("001_a", reason="Different."), waiver("002_b"))
        with self.assertRaisesRegex(ValueError, "disagree"):
            split_waivers(self.directory)
        self.assertTrue(shared_list(self.directory).exists())
        self.assertFalse((self.directory / "Ledger/002_b.json").exists())

    def test_misplaced_repeated_and_misspelled_waivers_are_refused(self) -> None:
        cases = {"belongs in": ("Ledger/other.json", [waiver("001_a")], {}),
                 "repeats": ("Ledger/001_a.json", [waiver("001_a"), waiver("001_a")], {}),
                 "needs version 1": ("Ledger/001_a.json", [waiver("001_a")], {"destructive_change": []})}
        for message, (name, items, extra) in cases.items():
            with self.subTest(message):
                self.write(self.directory / name, *items, **extra)
                with self.assertRaisesRegex(ValueError, message):
                    load_waivers(self.directory)
                (self.directory / name).unlink()

    def test_a_list_that_is_not_fully_understood_is_not_deleted(self) -> None:
        for extra in ({"destructive_change": [waiver("001_a")]}, {"removed_migrations": ["text"]}):
            self.write(shared_list(self.directory), **extra)
            with self.assertRaises(ValueError):
                split_waivers(self.directory)
            self.assertTrue(shared_list(self.directory).exists())

    def test_missing_waivers_are_an_error_not_an_empty_list(self) -> None:
        with self.assertRaisesRegex(ValueError, "not found"):
            load_waivers(self.directory)

    def test_two_branches_with_a_waiver_merge_cleanly(self) -> None:
        def git(*arguments: str) -> None:
            subprocess.run(["git", "-c", "user.name=Waiver Test", "-c", "user.email=waiver@example.invalid",
                            "-c", "commit.gpgsign=false", *arguments], cwd=self.root, check=True, capture_output=True)
        git("init", "-q", "--initial-branch=main")
        self.write(self.directory / "Ledger/001_a.json", waiver("001_a"))
        git("add", "-A"); git("commit", "-qm", "base")
        for name in ("002_b", "003_c"):
            git("switch", "-q", "-c", name, "main")
            self.write(self.directory / f"Ledger/{name}.json", waiver(name))
            git("add", "-A"); git("commit", "-qm", name)
        git("merge", "-q", "--no-edit", "002_b")
        self.assertEqual(3, len(load_waivers(self.directory)["destructive_changes"]))


class OpenClaimTests(unittest.TestCase):
    """`new-migration` against a real `origin` that publishes pull request heads as GitHub does."""

    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        base = Path(temporary.name)
        self.author, self.origin, self.root = base / "author", base / "origin.git", base / "clone"
        self.author.mkdir()
        self.git("init", "-q", "--initial-branch=main")
        self.write("database/schema-control.json", json.dumps({
            "migration_reservations": "database/migration-reservations.json", "migration_search_roots": ["src"],
            "migration_sets": [{"id": "ledger", "directory": LEDGER, "schema": "ledger", "immutable": True}]}))
        self.write("database/migration-reservations.json", json.dumps({"version": 1, "migration_sets": [{
            "id": "ledger", "filename_template": "V_ledger_{ordinal:03d}__{slug}.sql",
            "ordinal_pattern": r"^V_ledger_(?P<ordinal>\d+)__", "reservations": [],
            "retired": [{"ordinal": 5, "reason": "Synthetic."}]}]}))
        self.write("docs/engineering/blueprints/README.md",
                   "# Plans\n\n<!-- migration-reservations:start -->\n<!-- migration-reservations:end -->\n")
        self.migration("V_ledger_001__base")
        self.commit("base")
        subprocess.run(["git", "clone", "-q", "--bare", str(self.author), str(self.origin)], check=True, capture_output=True)
        self.git("remote", "add", "origin", str(self.origin))
        subprocess.run(["git", "clone", "-q", str(self.origin), str(self.root)], check=True, capture_output=True)
        self.git("switch", "-q", "-c", "feature")
        self.migration("V_ledger_004__open")
        self.commit("open pull request")
        self.head = self.git("rev-parse", "HEAD")
        self.git("push", "-q", "origin", "HEAD:refs/pull/7/head")
        self.git("switch", "-q", "main")
        self.migration("V_ledger_002__merged_since")  # main moved on after the clone
        self.commit("main")
        self.git("push", "-q", "origin", "main")
        self.pulls = [{"number": 7, "title": "", "draft": False, "fork": False, "headRef": "feature",
                       "headSha": self.head, "baseRef": "main"}]

    def git(self, *arguments: str) -> str:
        return subprocess.run(["git", "-c", "user.name=Claim Test", "-c", "user.email=claim@example.invalid",
                               "-c", "commit.gpgsign=false", *arguments], cwd=self.author, check=True,
                              capture_output=True, text=True).stdout.strip()

    def write(self, path: str, content: str) -> None:
        (self.author / path).parent.mkdir(parents=True, exist_ok=True)
        (self.author / path).write_text(content, encoding="utf-8", newline="\n")

    def migration(self, name: str) -> None:
        self.write(f"{LEDGER}/{name}.sql", "SELECT 1;\n")

    def commit(self, message: str) -> None:
        self.git("add", "-A")
        self.git("commit", "-qm", message)

    def scaffold(self, *arguments: str, failure: Exception | None = None) -> tuple[int, str, list[str]]:
        import io
        import sys
        from contextlib import redirect_stderr, redirect_stdout
        from unittest.mock import patch
        cli = str(REPO / "build/python/cli")
        if cli not in sys.path:
            sys.path.insert(0, cli)
        import landing
        before = {path.name for path in (self.root / LEDGER).iterdir()}
        output = io.StringIO()
        with patch.object(landing, "open_pulls", side_effect=failure, return_value=(self.pulls, [])), \
                redirect_stdout(output), redirect_stderr(output):
            code = main(["--root", str(self.root), "new-migration", "--migration-set", "ledger", "--name", "mine", *arguments])
        return code, output.getvalue(), sorted({path.name for path in (self.root / LEDGER).iterdir()} - before)

    def refs(self) -> str:
        return subprocess.run(["git", "for-each-ref"], cwd=self.root, check=True, capture_output=True, text=True).stdout

    def test_skips_numbers_used_by_open_pull_requests_and_newer_main(self) -> None:
        refs = self.refs()
        code, output, created = self.scaffold()
        self.assertEqual((0, ["V_ledger_006__mine.sql"]), (code, created), output)  # 005 is retired
        self.assertIn("Numbers used by open pull requests: 004 (#7)", output)
        self.assertEqual(refs, self.refs())

    def test_refuses_a_requested_number_that_is_in_use(self) -> None:
        for number, user in (("4", "#7"), ("2", "main")):
            code, output, created = self.scaffold("--ordinal", number)
            self.assertEqual((2, []), (code, created))
            self.assertIn(f"used by {user}", output)

    def test_creates_nothing_when_open_pull_requests_cannot_be_read(self) -> None:
        code, output, created = self.scaffold(failure=OSError("offline"))
        self.assertEqual((2, []), (code, created))
        self.assertIn("--local-only", output)
        self.pulls[0].update(number=8, headSha="1" * 40)
        code, output, created = self.scaffold()
        self.assertEqual((2, []), (code, created))
        self.assertIn("#8 could not be fetched", output)

    def reserve_on_main(self, ordinal: int) -> None:
        path = "database/migration-reservations.json"
        register = json.loads((self.author / path).read_text(encoding="utf-8"))
        register["migration_sets"][0]["reservations"].append(
            {"ordinal": ordinal, "slug": "later", "description": "Later", "blueprint": "docs/engineering/blueprints/README.md"})
        self.write(path, json.dumps(register))
        self.commit("reserve")
        self.git("push", "-q", "origin", "main")

    def test_numbers_reserved_on_newer_main_are_skipped_but_can_be_requested(self) -> None:
        self.reserve_on_main(6)
        self.assertEqual(["V_ledger_007__mine.sql"], self.scaffold()[2])
        # Releasing a reservation on this branch and naming its number is the documented way to use it.
        self.assertEqual(["V_ledger_006__mine.sql"], self.scaffold("--ordinal", "6")[2])

    def test_a_checkout_without_origin_is_refused(self) -> None:
        subprocess.run(["git", "remote", "rename", "origin", "upstream"], cwd=self.root, check=True, capture_output=True)
        code, output, created = self.scaffold()
        self.assertEqual((2, []), (code, created))
        self.assertIn("no remote named `origin`", output)

    def test_local_only_uses_this_checkout(self) -> None:
        code, _, created = self.scaffold("--local-only", failure=AssertionError("must not be called"))
        self.assertEqual((0, ["V_ledger_002__mine.sql"]), (code, created))


if __name__ == "__main__":
    unittest.main()
