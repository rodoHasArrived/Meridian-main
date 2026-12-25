"""`buildctl landing` merges open pull requests in memory and reports what Git and GitHub do not."""
from __future__ import annotations

import argparse
from contextlib import redirect_stderr, redirect_stdout
import io
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "build/python/cli"))
import landing  # noqa: E402
import migration_numbers  # noqa: E402

LEDGER = "src/Meridian.Storage/Ledger/Migrations"
SECURITY = "src/Meridian.Storage/SecurityMaster/Migrations"
REFERENCE = "docs/reference/api-reference.md"
BLOCK = "<!-- BEGIN GENERATED HTTP DECLARATION REFERENCE -->\n{}<!-- END GENERATED HTTP DECLARATION REFERENCE -->\n"


class MigrationNumberTests(unittest.TestCase):
    def setUp(self) -> None:
        self.reservations = (REPO / migration_numbers.RESERVATIONS).read_text(encoding="utf-8")
        self.sets = migration_numbers.migration_sets(
            (REPO / migration_numbers.REGISTRY).read_text(encoding="utf-8"), self.reservations)

    def review(self, base: list[str], added: dict[str, list[str]]) -> dict:
        return migration_numbers.review(base, added, self.sets, migration_numbers.unavailable_numbers(self.reservations))

    def test_every_registered_set_has_a_number_pattern(self) -> None:
        registry = json.loads((REPO / migration_numbers.REGISTRY).read_text(encoding="utf-8"))
        self.assertEqual({item["id"] for item in registry["migration_sets"]}, {item["id"] for item in self.sets})

    def test_one_number_under_two_names_collides_but_a_stack_repeating_a_file_does_not(self) -> None:
        result = self.review([f"{LEDGER}/V_ledger_096__first.sql"], {
            "#1": [f"{LEDGER}/V_ledger_097__indexes.sql"],
            "#2": [f"{LEDGER}/V_ledger_097__proceeds.sql"],
            "#3": [f"{LEDGER}/V_ledger_097__proceeds.sql", f"{LEDGER}/V_ledger_098__later.sql"],
        })
        self.assertEqual([("ledger", 97)], [(row["set"], row["number"]) for row in result["collisions"]])
        self.assertEqual({"V_ledger_097__indexes.sql": ["#1"], "V_ledger_097__proceeds.sql": ["#2", "#3"]},
                         result["collisions"][0]["files"])
        self.assertEqual(99, result["nextFree"]["ledger"])
        self.assertEqual(1, result["nextFree"]["banking"], "a set nobody touches still has a next number")

    def test_a_number_already_on_the_base_collides(self) -> None:
        result = self.review([f"{LEDGER}/V_ledger_097__merged.sql"], {"#1": [f"{LEDGER}/V_ledger_097__late.sql"]})
        self.assertEqual(["V_ledger_097__merged.sql"], result["collisions"][0]["onBase"])

    def test_order_is_reported_only_where_the_runner_enforces_it(self) -> None:
        result = self.review([f"{SECURITY}/080_merged.sql", f"{LEDGER}/V_ledger_097__merged.sql"], {
            "#1": [f"{SECURITY}/079_late.sql", f"{LEDGER}/V_ledger_095__late.sql"]})
        self.assertEqual([("security-master", 79)], [(row["set"], row["number"]) for row in result["belowHighest"]])
        self.assertIn("refuses to start", "\n".join(migration_numbers.render(result)))

    def test_next_free_number_skips_retired_and_reserved_numbers(self) -> None:
        result = self.review([f"{SECURITY}/059_a.sql"], {"#1": [f"{SECURITY}/060_b.sql"]})
        self.assertEqual(62, result["nextFree"]["security-master"])

    def test_other_files_in_a_migration_directory_are_ignored(self) -> None:
        result = self.review([], {"#1": [f"{LEDGER}/README.md", "tests/V_ledger_097__fixture.sql"]})
        self.assertEqual([], migration_numbers.render(result))


class LandingTests(unittest.TestCase):
    """Six synthetic pull requests in a bare `origin`, fetched the way GitHub publishes them."""

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temp.cleanup)
        self.author, self.origin, self.repo = (Path(self.temp.name) / name for name in ("author", "origin.git", "clone"))
        self.author.mkdir()
        self.git("init", "-q", "--initial-branch=main")
        for path in (migration_numbers.REGISTRY, migration_numbers.RESERVATIONS):
            self.write(path, (REPO / path).read_text(encoding="utf-8"))
        self.write("src/Meridian.Ledger/Fees.cs", "one\ntwo\nthree\n")
        self.write(REFERENCE, "guidance\n" + BLOCK.format("| /api/old |\n"))
        self.write("database/manifest/migrations.json", '{"files": 1}\n')
        self.write(f"{LEDGER}/V_ledger_001__base.sql", "select 1;\n")
        self.commit("base")
        self.base = self.git("rev-parse", "HEAD")
        self.pulls: list[dict] = []
        self.pull(1, {"src/Meridian.Ledger/Fees.cs": "one\ntwo by first\nthree\n", f"{LEDGER}/V_ledger_002__fees.sql": "select 2;\n"})
        self.pull(2, {"src/Meridian.Ledger/Fees.cs": "one\ntwo by second\nthree\n", f"{LEDGER}/V_ledger_002__lots.sql": "select 2;\n"})
        self.pull(3, {"docs/other.md": "independent\n"}, title="Independent \x1b[31mchange")
        self.pull(4, {REFERENCE: "guidance\n" + BLOCK.format("| /api/four |\n")})
        self.pull(5, {"database/manifest/migrations.json": '{"files": 5}\n'})
        self.pull(6, {"docs/other.md": "independent\nstacked\n"}, parent="pr-3")
        self.git("switch", "-q", "main")
        self.write(REFERENCE, "guidance\n" + BLOCK.format("| /api/main |\n"))
        self.write("database/manifest/migrations.json", '{"files": 2}\n')
        self.commit("main moves on")
        subprocess.run(["git", "clone", "-q", "--bare", str(self.author), str(self.origin)], check=True, capture_output=True)
        for pull in self.pulls:
            self.git("update-ref", f"refs/pull/{pull['number']}/head", pull["headSha"], cwd=self.origin)
        subprocess.run(["git", "clone", "-q", "--single-branch", "--branch", "main", f"file://{self.origin}", str(self.repo)],
                       check=True, capture_output=True)
        self.saved = Path(self.temp.name) / "pulls.json"
        self.saved.write_text(json.dumps({"pulls": self.pulls}), encoding="utf-8")

    def git(self, *arguments: str, cwd: Path | None = None) -> str:
        return subprocess.run(["git", "-c", "user.name=Landing Test", "-c", "user.email=landing@example.invalid",
                               "-c", "commit.gpgsign=false", *arguments], cwd=cwd or self.author, check=True,
                              capture_output=True, text=True).stdout.strip()

    def write(self, path: str, content: str) -> None:
        target = self.author / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content, encoding="utf-8", newline="\n")

    def commit(self, message: str) -> None:
        self.git("add", "--all")
        self.git("commit", "-q", "-m", message)

    def pull(self, number: int, files: dict[str, str], title: str = "Synthetic change", parent: str | None = None) -> None:
        self.git("switch", "-q", "-c", f"pr-{number}", parent or self.base)
        for path, content in files.items():
            self.write(path, content)
        self.commit(f"pull {number}")
        self.pulls.append({"number": number, "title": title, "draft": False, "headRef": f"pr-{number}",
                           "headSha": self.git("rev-parse", "HEAD"), "baseRef": parent or "main"})

    def run_cli(self, *arguments: str) -> tuple[int, str, str]:
        parser = argparse.ArgumentParser()
        landing.add_parser(parser.add_subparsers(dest="command"))
        args = parser.parse_args(["landing", "--pulls-json", str(self.saved), *arguments])
        stdout, stderr = io.StringIO(), io.StringIO()
        with redirect_stdout(stdout), redirect_stderr(stderr):
            code = landing.cmd_landing(args, self.repo)
        return code, stdout.getvalue(), stderr.getvalue()

    def snapshot(self) -> tuple[str, ...]:
        return (self.git("for-each-ref", cwd=self.repo), self.git("status", "--porcelain", cwd=self.repo),
                self.git("write-tree", cwd=self.repo), (self.repo / ".git/config").read_text(encoding="utf-8"),
                str((self.repo / ".git/FETCH_HEAD").exists()))

    def test_sorts_pull_requests_by_what_their_conflicts_need(self) -> None:
        before = self.snapshot()
        code, out, err = self.run_cli("--json")
        self.assertEqual((0, ""), (code, err))
        report = json.loads(out)
        rows = report["pulls"]
        self.assertEqual({"1": "clean", "2": "clean", "3": "clean", "4": "regenerate", "5": "schema", "6": "clean"},
                         {number: row["state"] for number, row in rows.items()})
        self.assertEqual({"2": ["src/Meridian.Ledger/Fees.cs"]}, rows["1"]["conflictsWith"])
        self.assertEqual({}, rows["3"]["conflictsWith"], "a stack does not conflict with its own parent")
        self.assertEqual(3, rows["6"]["stackedOn"])
        self.assertEqual([2], [row["number"] for row in report["migrations"]["collisions"]])
        self.assertEqual(before, self.snapshot(), "no ref, index, checkout, configuration or FETCH_HEAD change")

    def test_text_report_names_actions_and_strips_control_characters(self) -> None:
        code, out, _ = self.run_cli()
        self.assertEqual(0, code)
        self.assertLess(out.index("#3 "), out.index("#1 "), "fewest conflicts with others first")
        self.assertIn("ledger 002 is claimed more than once", out)
        self.assertIn("#6 on #3", out)
        self.assertIn("resolve-generated-merge-conflicts.py --apply", out)
        self.assertNotIn("\x1b", out)
        self.assertIn("required checks and review still decide", out)
        _, single, _ = self.run_cli("--pr", "1")
        self.assertIn("with #2: src/Meridian.Ledger/Fees.cs", single)
        self.assertNotIn("#4 ", single)

    def test_missing_heads_are_unknown_not_clean(self) -> None:
        code, out, _ = self.run_cli("--no-fetch", "--json")
        self.assertEqual(0, code)
        self.assertEqual({"unknown"}, {row["state"] for row in json.loads(out)["pulls"].values()})

    def test_unchecked_pull_requests_are_never_called_free_of_conflicts(self) -> None:
        _, out, _ = self.run_cli("--no-fetch")
        self.assertIn("Not checked: #1, #2", out)
        self.assertIn("not checked against main or any other PR", out)
        self.assertNotIn("no conflicting edits", out)

    def test_one_unavailable_head_does_not_hide_the_others(self) -> None:
        self.git("update-ref", "-d", "refs/pull/5/head", cwd=self.origin)
        _, out, _ = self.run_cli("--json")
        report = json.loads(out)
        self.assertEqual([5], report["notInspected"])
        self.assertIn("#5 could not be fetched", report["problems"][0])
        self.assertEqual("clean", report["pulls"]["1"]["state"])

    def save(self, *extra: dict) -> None:
        for pull in self.pulls:  # publish heads created after setUp
            self.git("push", "-q", "--force", str(self.origin), f"{pull['headSha']}:refs/pull/{pull['number']}/head")
        self.saved.write_text(json.dumps({"pulls": [*self.pulls, *extra]}), encoding="utf-8")

    def test_a_fork_branch_named_main_is_not_the_parent_of_everything(self) -> None:
        self.pulls[2].update(headRef="main", fork=True)
        self.save()
        rows = json.loads(self.run_cli("--json")[1])["pulls"]
        self.assertIsNone(rows["1"]["stackedOn"])
        self.assertEqual("pr-3", rows["6"]["otherBase"])

    def test_conflicting_prose_beside_a_generated_block_needs_a_decision(self) -> None:
        block = BLOCK.format("| /api/old |\n")
        self.pull(7, {REFERENCE: "guidance by seven\n" + block})
        self.pull(8, {REFERENCE: "guidance by eight\n" + block})
        self.save()
        rows = json.loads(self.run_cli("--json")[1])["pulls"]
        self.assertEqual({"8": [REFERENCE]}, rows["7"]["conflictsWith"])
        self.assertEqual({}, rows["4"]["conflictsWith"], "only the generated block differs")

    def test_conflicts_without_a_shared_path_are_found(self) -> None:
        self.pull(7, {"docs/thing": "file\n"})
        self.pull(8, {"docs/thing/page.md": "directory\n"})
        self.save()
        rows = json.loads(self.run_cli("--json")[1])["pulls"]
        self.assertIn("8", rows["7"]["conflictsWith"])

    def test_file_names_cannot_control_the_terminal(self) -> None:
        result = migration_numbers.review(
            [f"{LEDGER}/V_ledger_002__a.sql"], {"#1": [f"{LEDGER}/V_ledger_002__\x1b[2J\n.sql"]},
            migration_numbers.migration_sets((REPO / migration_numbers.REGISTRY).read_text(encoding="utf-8"),
                                             (REPO / migration_numbers.RESERVATIONS).read_text(encoding="utf-8")))
        self.assertTrue(all(line.isprintable() for line in migration_numbers.render(result)))

    def test_a_shallow_clone_without_shared_history_is_unknown_not_clean(self) -> None:
        shutil.rmtree(self.repo)
        subprocess.run(["git", "clone", "-q", "--depth=1", "--single-branch", "--branch", "main",
                        f"file://{self.origin}", str(self.repo)], check=True, capture_output=True)
        code, out, _ = self.run_cli("--json")
        self.assertEqual(0, code)
        for number, row in json.loads(out)["pulls"].items():
            self.assertIn(row["state"], {"unknown", {"4": "regenerate", "5": "schema"}.get(number, "clean")})

    def test_refuses_unusable_input(self) -> None:
        self.assertEqual(2, self.run_cli("--base", "origin/missing")[0])
        self.assertEqual(2, self.run_cli("--base=--upload-pack=x")[0])
        self.saved.write_text(json.dumps({"pulls": [{"number": 1, "headSha": "--exec=x"}]}), encoding="utf-8")
        self.assertEqual(2, self.run_cli()[0])


if __name__ == "__main__":
    unittest.main()
