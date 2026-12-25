"""push-readiness --merge-preview: breaks that exist only once a branch is merged with its base."""
from __future__ import annotations

import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "build/python/cli"))

import merge_preview  # noqa: E402
import push_readiness  # noqa: E402

LIMIT_CHECK = '''import pathlib, sys
bad = [str(p) for p in sorted(pathlib.Path("src").rglob("*.cs")) if len(p.read_text().splitlines()) > 10]
if bad:
    print("Size ratchet FAILED:")
    print("\\n".join(f"- NEW god file: {p}" for p in bad))
    sys.exit(1)
'''

CATALOG = '''import sys
assert sys.argv[1:] == ["--dry-run", "--source-only"], sys.argv
print("Required: Render index: python3 build/scripts/render.py")
'''

RENDER = '''import pathlib, sys
names = sorted(p.stem for p in pathlib.Path("src").rglob("*.cs"))
if "Unrenderable" in names:
    print("Render FAILED: cannot render Unrenderable")
    sys.exit(1)
pathlib.Path("docs/index.md").write_text("\\n".join(names) + "\\n")
'''


def git_supports_merge_tree() -> bool:
    if not shutil.which("git"):
        return False
    version = subprocess.run(["git", "version"], capture_output=True, text=True, check=False).stdout.split()[2].split(".")
    return (int(version[0]), int(version[1])) >= (2, 38)


@unittest.skipUnless(git_supports_merge_tree(), "git merge-tree --write-tree needs Git 2.38 or newer")
class MergePreviewTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="meridian merge preview ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.repo = Path(temporary.name) / "checkout"
        self.repo.mkdir()
        environment = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
        environment.update({"GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_NOSYSTEM": "1",
                            "GIT_AUTHOR_NAME": "P", "GIT_AUTHOR_EMAIL": "p@example.invalid",
                            "GIT_COMMITTER_NAME": "P", "GIT_COMMITTER_EMAIL": "p@example.invalid"})
        patcher = patch.dict(os.environ, environment, clear=True)
        patcher.start()
        self.addCleanup(patcher.stop)
        self.git("init", "-q", "--template=", "-b", "main")
        self.write("scripts/ci.sh", 'run_step "Size ratchet" \\\n  "$python_cmd" build/scripts/ci/check-size.py\n')
        self.write("build/scripts/ci/check-size.py", LIMIT_CHECK)
        self.lines = [f"// line {n}" for n in range(9)]
        self.write("src/Ledger/Posting.cs", "\n".join(self.lines) + "\n")
        self.write("src/Ledger/Scope.cs", "public sealed record LedgerScope(string Id);\n")
        self.write("src/Ledger/Notes.cs", "// notes\n")
        self.commit("base")
        self.git("switch", "-q", "-c", "claude/task")

    def git(self, *arguments: str) -> str:
        return subprocess.run(["git", *arguments], cwd=self.repo, check=True, capture_output=True, text=True).stdout.strip()

    def write(self, relative: str, content: str) -> None:
        path = self.repo / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")

    def commit(self, message: str) -> None:
        self.git("add", "--all")
        self.git("commit", "-q", "-m", message)

    def on_main(self, relative: str, content: str | None) -> None:
        self.git("switch", "-q", "main")
        if content is None:
            (self.repo / relative).unlink()
        else:
            self.write(relative, content)
        self.commit("main change")
        self.git("switch", "-q", "claude/task")

    def checks(self, **options) -> tuple[dict, list[dict]]:
        report = push_readiness.inspect_push_readiness(self.repo, "main", recommendations=False, merge_preview=True, **options)
        return report, [item for item in report["checks"] if item["id"].startswith("merge-")]

    def test_limit_crossed_only_by_the_combination_is_blocked(self):
        self.write("src/Ledger/Posting.cs", "\n".join(["// branch", *self.lines]) + "\n")
        self.commit("one line at the top")
        self.on_main("src/Ledger/Posting.cs", "\n".join([*self.lines, "// main"]) + "\n")
        report, checks = self.checks()
        self.assertEqual(report["mergePreview"]["checks"][0]["origin"], "combination")
        self.assertEqual(checks[0]["status"], "blocked")
        self.assertIn("NEW god file: src/Ledger/Posting.cs", checks[0]["detail"])
        self.assertIn("| - NEW god file", push_readiness.render(report))

    def test_break_already_on_the_base_is_not_blamed_on_the_branch(self):
        self.write("src/Ledger/Notes.cs", "// branch\n")
        self.commit("unrelated")
        self.on_main("src/Ledger/Posting.cs", "// x\n" * 12)
        report, checks = self.checks()
        self.assertEqual(report["mergePreview"]["checks"][0]["origin"], "base")
        self.assertEqual(checks[0]["status"], "attention")

    def test_new_violation_is_reported_even_when_the_base_already_fails_the_check(self):
        self.write("src/Ledger/Mine.cs", "// x\n" * 12)
        self.commit("a second long file")
        self.on_main("src/Ledger/Posting.cs", "// x\n" * 12)
        report, checks = self.checks()
        item = report["mergePreview"]["checks"][0]
        self.assertEqual((item["origin"], item["baseAlsoFails"]), ("branch", True))
        self.assertEqual(item["lines"], ["- NEW god file: src/Ledger/Mine.cs"])
        self.assertEqual(checks[0]["status"], "blocked")

    def test_break_on_the_branch_alone(self):
        self.write("src/Ledger/Posting.cs", "// x\n" * 12)
        self.commit("too long")
        self.on_main("src/Ledger/Notes.cs", "// main\n")
        self.assertEqual(self.checks()[0]["mergePreview"]["checks"][0]["origin"], "branch")

    def test_type_removed_on_one_side_and_used_on_the_other(self):
        self.write("src/Ledger/Use.cs", "// LedgerScope in a comment\nvar scope = new LedgerScope(\"book\");\n")
        self.commit("use the type")
        # A string that looks like a declaration must not hide the removal.
        self.write("tests/Ratchet.cs", "{ \"record LedgerScope(\", 1 },\n")
        self.commit("ratchet text")
        self.on_main("src/Ledger/Scope.cs", None)
        report, checks = self.checks()
        self.assertEqual(report["mergePreview"]["crossedNames"],
                         [{"kind": "type", "name": "LedgerScope", "removedBy": "base", "usedBy": "branch",
                           "uses": ["src/Ledger/Use.cs:2", "tests/Ratchet.cs:1"], "useCount": 2}])
        self.assertEqual(checks[0]["id"], "merge-names")

    def test_moved_type_is_not_a_removal(self):
        self.write("src/Ledger/Use.cs", "var scope = new LedgerScope(\"book\");\n")
        self.commit("use the type")
        self.git("switch", "-q", "main")
        self.git("mv", "src/Ledger/Scope.cs", "src/Ledger/LedgerScope.cs")
        self.write("src/Ledger/LedgerScope.cs", "public sealed record LedgerScope(string Id, string? Tenant = null);\n")
        self.commit("move")
        self.git("switch", "-q", "claude/task")
        self.assertEqual(self.checks()[1][0]["status"], "pass")

    def test_conflicts_stop_before_unreliable_checks(self):
        self.write("src/Ledger/Notes.cs", "// branch\n")
        self.commit("branch notes")
        self.on_main("src/Ledger/Notes.cs", "// main\n")
        report, checks = self.checks()
        self.assertEqual(report["mergePreview"]["conflicts"], ["src/Ledger/Notes.cs"])
        self.assertEqual(report["mergePreview"]["checksRun"], 0)
        self.assertEqual(checks[0]["status"], "blocked")
        self.assertEqual(report["status"], "blocked")

    def test_generated_conflict_asks_for_regeneration(self):
        self.write("src/Ledger/Notes.cs", "// branch\n")
        self.commit("branch notes")
        self.on_main("src/Ledger/Notes.cs", "// main\n")
        report = merge_preview.preview(self.repo, "main", generated=({"src/Ledger/Notes.cs"}, ()))
        self.assertEqual((report["conflicts"], report["generatedConflicts"]), ([], ["src/Ledger/Notes.cs"]))
        self.assertEqual(report["checksRun"], 1)

    def with_generator(self) -> None:
        """A reviewed index rendered from the source files, current on both sides."""
        self.git("switch", "-q", "main")
        self.write("build/scripts/run-maintained-generation.py", CATALOG)
        self.write("build/scripts/render.py", RENDER)
        self.write("docs/index.md", "Notes\nPosting\nScope\n")
        self.commit("generator")
        self.git("switch", "-q", "-C", "claude/task")

    def test_generated_file_made_stale_only_by_the_combination(self):
        self.with_generator()
        self.write("build/scripts/render.py", RENDER.replace("p.stem", "p.stem.upper()"))
        self.write("docs/index.md", "NOTES\nPOSTING\nSCOPE\n")
        self.commit("render in capitals, regenerated")
        # The base adds a source whose line merges cleanly into the index in its old form.
        self.git("switch", "-q", "main")
        self.write("src/Ledger/Zero.cs", "// zero\n")
        self.commit("source only")
        self.git("switch", "-q", "claude/task")
        report, checks = self.checks()
        item = report["mergePreview"]["checks"][0]
        self.assertEqual((item["name"], item["lines"]), (merge_preview.STALE_FILES, ["- docs/index.md"]))
        self.assertEqual(item["origin"], "base")  # main itself was not regenerated

        self.git("switch", "-q", "main")
        self.write("docs/index.md", "Notes\nPosting\nScope\nZero\n")
        self.commit("regenerated on main")
        self.git("switch", "-q", "claude/task")
        report = merge_preview.preview(self.repo, "main", generated=({"docs/index.md"}, ()))
        self.assertEqual(report["generatedConflicts"], ["docs/index.md"])
        self.assertEqual(report["generatorsRun"], 0)

    def test_clean_merge_of_a_new_source_and_a_new_renderer_is_blocked(self):
        self.with_generator()
        self.write("build/scripts/render.py", RENDER.replace('"*.cs"', '"*.c*"'))
        self.commit("also render other extensions; nothing to render yet")
        self.on_main("src/Ledger/Extra.cc", "// not rendered by main\n")
        report, checks = self.checks()
        item = report["mergePreview"]["checks"][0]
        self.assertEqual((item["origin"], item["lines"]), ("combination", ["- docs/index.md"]))
        self.assertEqual(checks[0]["status"], "blocked")
        self.assertIn("regen --fix", checks[0]["remedy"])

    def test_generator_that_fails_on_the_merge_is_reported(self):
        self.with_generator()
        self.write("src/Ledger/Unrenderable.cs", "// x\n")
        self.commit("break the renderer")
        self.on_main("src/Ledger/Notes.cs", "// main\n")
        item = self.checks()[0]["mergePreview"]["checks"][0]
        self.assertEqual((item["name"], item["origin"]), ("Render index", "branch"))
        self.assertIn("cannot render Unrenderable", item["lines"][0])

    def test_unlistable_generators_are_not_reported_as_current(self):
        self.with_generator()
        self.write("build/scripts/run-maintained-generation.py", "raise SystemExit('missing module yaml')\n")
        self.commit("break the catalog")
        self.on_main("src/Ledger/Notes.cs", "// main\n")
        checks = self.checks()[1]
        self.assertEqual((checks[0]["id"], checks[0]["status"]), ("merge-preview", "attention"))
        self.assertIn("catalog could not be listed", checks[0]["detail"])

    def test_current_generated_files_pass_and_are_counted(self):
        self.with_generator()
        self.write("src/Ledger/Posting.cs", "// branch\n")
        self.commit("edit")
        self.on_main("src/Ledger/Notes.cs", "// main\n")
        report, checks = self.checks()
        self.assertEqual((checks[0]["status"], report["mergePreview"]["generatorsRun"]), ("pass", 1))
        self.assertIn("1 generators leave its reviewed files unchanged", checks[0]["detail"])
        self.assertEqual((self.repo / "docs/index.md").read_text(), "Notes\nPosting\nScope\n")

    def test_checkout_index_refs_and_uncommitted_work_are_unchanged(self):
        """Fixture I: unrelated work, including staged and untracked files, survives a preview."""
        self.write("src/Ledger/Posting.cs", "// x\n" * 12)
        self.commit("fails, so base and head are exported too")
        self.on_main("src/Ledger/Notes.cs", "// main\n")
        self.write("src/Ledger/Scope.cs", "// staged edit\n")
        self.git("add", "src/Ledger/Scope.cs")
        self.write("src/Ledger/Posting.cs", "// unstaged edit\n")
        self.write("private-notes.txt", "untracked\n")

        def state() -> tuple:
            return (self.git("status", "--porcelain=v1"), self.git("write-tree"), self.git("for-each-ref"),
                    self.git("rev-parse", "HEAD"), self.git("worktree", "list"), (self.repo / ".git/config").read_bytes(),
                    (self.repo / "private-notes.txt").read_text(), (self.repo / "src/Ledger/Posting.cs").read_text())

        before = state()
        # GIT_DIR from an outer Git command must not leak into the checks.
        with patch.dict(os.environ, {"GIT_DIR": str(self.repo / ".git")}):
            first = self.checks()[0]["mergePreview"]
        self.assertEqual(first, self.checks()[0]["mergePreview"], "a repeated preview reports the same")
        self.assertEqual(state(), before)

    def test_interrupted_preview_leaves_no_temporary_tree(self):
        """Fixture F: interrupting the checks removes the exported files; a rerun starts clean."""
        scratch = self.repo.parent / "scratch"
        scratch.mkdir()
        with patch.object(tempfile, "tempdir", str(scratch)), \
                patch.object(merge_preview, "run_checks", side_effect=KeyboardInterrupt):
            with self.assertRaises(KeyboardInterrupt):
                merge_preview.preview(self.repo, "main")
        self.assertEqual(list(scratch.iterdir()), [])

    def test_old_git_is_reported_as_not_checked(self):
        with patch.object(merge_preview, "_run", side_effect=lambda root, *a, **k: subprocess.CompletedProcess(
                a, 129 if a[0] == "merge-tree" else 0, b"abc\n", b"usage: git merge-tree")):
            checks = self.checks()[1]
        self.assertEqual((checks[0]["id"], checks[0]["status"]), ("merge-preview", "attention"))
        self.assertIn("Not checked", checks[0]["detail"])

    def test_branch_behind_its_base_points_to_the_preview(self):
        self.write("src/Ledger/Notes.cs", "// branch\n")
        self.commit("branch")
        self.on_main("src/Ledger/Other.cs", "// main\n")
        report = push_readiness.inspect_push_readiness(self.repo, "main", recommendations=False)
        position = next(item for item in report["checks"] if item["id"] == "base-position")
        self.assertIn("--merge-preview", position["remedy"])
        self.assertIsNone(report["mergePreview"])


if __name__ == "__main__":
    unittest.main()
