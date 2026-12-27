"""pr-overlap compares a change with open pull requests (rules 11 and 13) without changing anything."""
from __future__ import annotations

import argparse
from contextlib import redirect_stderr, redirect_stdout
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import textwrap
import unittest
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "build/python/cli"))
SPEC = importlib.util.spec_from_file_location("pr_overlap", REPO / "build/python/cli/pr_overlap.py")
overlap = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(overlap)
READINESS_SPEC = importlib.util.spec_from_file_location("push_readiness", REPO / "build/python/cli/push_readiness.py")
readiness = importlib.util.module_from_spec(READINESS_SPEC)
READINESS_SPEC.loader.exec_module(readiness)

LEDGER_RULE = textwrap.dedent("""\
    namespace Meridian.Ledger;

    public sealed class LegacyPostingRule
    {
        public decimal Amount { get; init; }
    }
    """)
PACKAGES = textwrap.dedent("""\
    <Project>
      <ItemGroup>
        <PackageVersion Include="Synthetic.Retired.Package" Version="1.0.0" />
        <PackageVersion Include="Synthetic.Kept.Package" Version="2.0.0" />
      </ItemGroup>
    </Project>
    """)


def pull(number: int, head: str, *files: dict, title: str = "Synthetic change", draft: bool = False) -> dict:
    return {"number": number, "title": title, "draft": draft, "headRef": head, "baseRef": "main",
            "url": f"https://example.invalid/pull/{number}", "files": list(files)}


def changed(filename: str, patch: str | None = "@@ -0,0 +1 @@\n+// synthetic", status: str = "modified") -> dict:
    return {"filename": filename, "previous_filename": None, "status": status, "patch": patch}


class PureFunctionTests(unittest.TestCase):
    def test_area_is_the_src_project_directory_only(self) -> None:
        self.assertEqual(overlap.area_of("src/Meridian.Ledger/Posting/Rule.cs"), "src/Meridian.Ledger")
        self.assertIsNone(overlap.area_of("src/Directory.Build.props"))
        self.assertIsNone(overlap.area_of("tests/Meridian.Tests/Ledger/RuleTests.cs"))
        self.assertIsNone(overlap.area_of("docs/README.md"))

    def test_removed_names_ignore_declarations_that_are_added_back(self) -> None:
        diff = textwrap.dedent("""\
            diff --git a/src/A/Old.cs b/src/A/Old.cs
            --- a/src/A/Old.cs
            +++ /dev/null
            @@ -1,2 +0,0 @@
            -public sealed record RetiredQuote(decimal Bid, decimal Ask);
            -internal interface IMovedService { }
            diff --git a/src/B/New.cs b/src/B/New.cs
            --- /dev/null
            +++ b/src/B/New.cs
            @@ -0,0 +1 @@
            +public interface IMovedService { }
            diff --git a/src/C/Types.fs b/src/C/Types.fs
            --- a/src/C/Types.fs
            +++ b/src/C/Types.fs
            @@ -1 +0,0 @@
            -type RetiredCashFlow = { Amount: decimal }
            diff --git a/Directory.Packages.props b/Directory.Packages.props
            --- a/Directory.Packages.props
            +++ b/Directory.Packages.props
            @@ -3 +2,0 @@
            -    <PackageVersion Include="Synthetic.Retired.Package" Version="1.0.0" />
            """)
        self.assertEqual(overlap.removed_names(diff), {
            "types": ["RetiredCashFlow", "RetiredQuote"], "packages": ["Synthetic.Retired.Package"]})

    def test_overlaps_line_is_ready_to_paste(self) -> None:
        self.assertEqual(overlap.overlaps_line([]), "- Overlaps: none")
        line = overlap.overlaps_line([{"number": 7, "areas": ["src/Meridian.Ledger"], "files": []},
                                      {"number": 9, "areas": [], "files": ["docs/guide.md"]}])
        self.assertEqual(line, "- Overlaps: #7 (src/Meridian.Ledger); #9 (docs/guide.md)")

    def test_tokens_are_redacted_from_messages(self) -> None:
        with patch.dict(os.environ, {"GH_TOKEN": "synthetic-token-value-123"}):
            message = overlap._redact("401 for synthetic-token-value-123 and ghp_abcdefghijklmnop0123")
        self.assertNotIn("synthetic-token-value-123", message)
        self.assertNotIn("abcdefghijklmnop0123", message)

    def test_repository_names_are_validated_before_any_request(self) -> None:
        for bad in ("owner", "owner/name/extra", "owner/na me", "../x/y", "-X/POST"):
            with self.assertRaises(overlap.OverlapError, msg=bad):
                overlap.GitHubSource(bad)


@unittest.skipUnless(os.name == "posix" and shutil.which("git"), "fixtures need Git on a POSIX host")
class PrOverlapRepositoryTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="meridian pr overlap ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.base = Path(temporary.name)
        self.repo = self.base / "checkout"
        self.repo.mkdir()
        environment = {key: value for key, value in os.environ.items() if not key.startswith(("GIT_", "GH_", "GITHUB_"))}
        (self.base / "global.gitconfig").write_text("", encoding="utf-8")
        environment.update({
            "GIT_CONFIG_GLOBAL": str(self.base / "global.gitconfig"), "GIT_CONFIG_NOSYSTEM": "1",
            "GIT_AUTHOR_NAME": "Overlap", "GIT_AUTHOR_EMAIL": "overlap@example.invalid",
            "GIT_COMMITTER_NAME": "Overlap", "GIT_COMMITTER_EMAIL": "overlap@example.invalid",
        })
        patcher = patch.dict(os.environ, environment, clear=True)
        patcher.start()
        self.addCleanup(patcher.stop)
        self.git("init", "--template=", "-b", "main")
        self.git("config", "commit.gpgsign", "false")
        self.write("src/Meridian.Ledger/LegacyPostingRule.cs", LEDGER_RULE)
        self.write("src/Meridian.Ledger/Journal.cs", "namespace Meridian.Ledger;\npublic sealed class Journal { }\n")
        self.write("src/Meridian.Ledger/Partial.One.cs", "public partial class SharedPartialType { }\n")
        self.write("src/Meridian.Ledger/Partial.Two.cs", "public partial class SharedPartialType { }\n")
        self.write("Directory.Packages.props", PACKAGES)
        self.write("docs/guide.md", "guide\n")
        self.write("docs/status/generated.md", "generated\n")
        self.write(readiness.POLICY, json.dumps({"whole_files": ["docs/status/generated.md"]}))
        self.commit("Initial fixture")
        self.git("update-ref", "refs/remotes/origin/main", "HEAD")
        self.git("switch", "-q", "-c", "claude/retire-legacy-rule")
        # The branch retires a type and a package and edits the ledger project.
        (self.repo / "src/Meridian.Ledger/LegacyPostingRule.cs").unlink()
        (self.repo / "src/Meridian.Ledger/Partial.Two.cs").unlink()
        self.write("Directory.Packages.props", PACKAGES.replace(
            '    <PackageVersion Include="Synthetic.Retired.Package" Version="1.0.0" />\n', ""))
        self.write("docs/status/generated.md", "regenerated\n")
        self.commit("Retire the legacy posting rule")

    def git(self, *arguments: str) -> str:
        return subprocess.run(["git", *arguments], cwd=self.repo, check=True, capture_output=True,
                              text=True).stdout.strip()

    def write(self, relative: str, content: str) -> None:
        path = self.repo / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")

    def commit(self, message: str) -> None:
        self.git("add", "--all")
        self.git("commit", "-q", "-m", message)

    def pulls(self) -> list[dict]:
        return [
            pull(101, "claude/ledger-rounding", changed("src/Meridian.Ledger/Rounding.cs")),
            pull(102, "claude/uses-retired-type", changed(
                "src/Meridian.Execution/Router.cs", "@@ -1 +1,2 @@\n var x = 1;\n+var rule = new LegacyPostingRule();")),
            pull(103, "claude/namespace-only", changed(
                "src/Meridian.Risk/Limits.cs", "@@ -0,0 +1 @@\n+using Synthetic.Retired.Package.Extensions;")),
            pull(104, "claude/references-retired-package", changed(
                "src/Meridian.Risk/Meridian.Risk.csproj",
                "@@ -0,0 +1 @@\n+    <PackageReference Include=\"Synthetic.Retired.Package\" />")),
            pull(105, "claude/generated-only", changed("docs/status/generated.md")),
            pull(106, "claude/retire-legacy-rule", changed("src/Meridian.Ledger/Journal.cs"), title="This branch"),
            pull(107, "claude/huge-diff", changed("src/Meridian.Storage/Big.cs", None)),
            pull(108, "claude/removes-it-too", changed(
                "src/Meridian.Wpf/Old.cs", "@@ -1 +0,0 @@\n-var rule = new LegacyPostingRule();")),
            pull(109, "claude/docs", changed("docs/guide.md", status="modified"), draft=True),
        ]

    def report(self, **kwargs) -> dict:
        return overlap.build_report(self.repo, "origin/main", self.pulls(), source="fixture", repo=None, **kwargs)

    def snapshot(self) -> tuple[str, str, str, str]:
        return (self.git("rev-parse", "HEAD"), self.git("status", "--porcelain=v1", "--untracked-files=all"),
                self.git("write-tree"), (self.base / "global.gitconfig").read_text(encoding="utf-8")
                + (self.repo / ".git/config").read_text(encoding="utf-8"))

    def test_reports_project_overlaps_and_new_uses_of_removed_names(self) -> None:
        report = self.report()
        self.assertEqual(report["removed"], {"types": ["LegacyPostingRule"], "packages": ["Synthetic.Retired.Package"]})
        self.assertEqual(report["areas"], ["src/Meridian.Ledger"])
        overlaps = {item["number"]: item for item in report["overlaps"]}
        # 101 shares the ledger project; 109 is not under src/ and the branch does not touch docs/guide.md.
        self.assertEqual(sorted(overlaps), [101])
        self.assertEqual(overlaps[101]["areas"], ["src/Meridian.Ledger"])
        conflicts = {item["number"]: item for item in report["removalConflicts"]}
        self.assertEqual(sorted(conflicts), [102, 104, 107])
        self.assertEqual(conflicts[102]["uses"], [{"kind": "type", "name": "LegacyPostingRule",
                                                   "file": "src/Meridian.Execution/Router.cs"}])
        self.assertEqual(conflicts[104]["uses"][0]["kind"], "package")
        self.assertEqual(conflicts[107]["patchUnavailable"], ["src/Meridian.Storage/Big.cs"])
        self.assertEqual(report["skipped"], [{"number": 106, "reason": "this branch's own pull request"}])
        self.assertEqual(report["overlapsLine"], "- Overlaps: #101 (src/Meridian.Ledger)")
        self.assertEqual(report["status"], "attention")

    def test_partial_types_still_declared_elsewhere_are_not_removed(self) -> None:
        self.assertNotIn("SharedPartialType", self.report()["removed"]["types"])

    def test_generated_outputs_do_not_count_as_overlap(self) -> None:
        self.assertNotIn(105, [item["number"] for item in self.report()["overlaps"]])

    def test_a_migration_number_claimed_by_an_open_pull_request_is_reported(self) -> None:
        directory = "src/Meridian.Storage/Ledger/Migrations"
        for path in ("database/schema-control.json", "database/migration-reservations.json"):
            self.write(path, (REPO / path).read_text(encoding="utf-8"))
        self.write(f"{directory}/V_ledger_902__mine.sql", "select 1;\n")
        pulls = [pull(301, "claude/same-number", changed(f"{directory}/V_ledger_902__theirs.sql", status="added")),
                 pull(302, "claude/other-number", changed(f"{directory}/V_ledger_903__theirs.sql", status="added")),
                 pull(303, "claude/edits-only", changed(f"{directory}/V_ledger_902__edited.sql"))]
        report = overlap.build_report(self.repo, "origin/main", pulls, source="fixture", repo=None)
        self.assertEqual([{"V_ledger_902__mine.sql": ["this branch"], "V_ledger_902__theirs.sql": ["#301"]}],
                         [row["files"] for row in report["migrationNumbers"]["collisions"]])
        self.assertIn("ledger 902 is claimed more than once", overlap.render(report))
        alone = overlap.build_report(self.repo, "origin/main", pulls[1:], source="fixture", repo=None)
        self.assertEqual([], alone["migrationNumbers"]["lines"])

    def test_uncommitted_work_is_included_and_left_untouched(self) -> None:
        self.write("docs/guide.md", "unrelated local edit\n")
        self.write("notes/scratch.txt", "untracked user file\n")
        before = self.snapshot()
        report = self.report()
        self.assertEqual(self.snapshot(), before)
        self.assertEqual(report["uncommittedPaths"], 2)
        self.assertIn(109, [item["number"] for item in report["overlaps"]])
        committed = self.report(committed_only=True)
        self.assertEqual(committed["uncommittedPaths"], 0)
        self.assertNotIn(109, [item["number"] for item in committed["overlaps"]])

    def test_clean_change_reports_none(self) -> None:
        report = overlap.build_report(self.repo, "origin/main", [pull(201, "x", changed("src/Other/A.cs"))],
                                      source="fixture", repo=None)
        self.assertEqual(report["overlaps"], [])
        self.assertEqual(report["overlapsLine"], "- Overlaps: none")

    def run_cli(self, *arguments: str) -> tuple[int, str, str]:
        parser = argparse.ArgumentParser()
        overlap.add_parser(parser.add_subparsers(dest="command"))
        args = parser.parse_args(["pr-overlap", *arguments])
        stdout, stderr = io.StringIO(), io.StringIO()
        with redirect_stdout(stdout), redirect_stderr(stderr):
            code = overlap.cmd_pr_overlap(args, self.repo)
        return code, stdout.getvalue(), stderr.getvalue()

    def saved_pulls(self) -> Path:
        path = self.base / "pulls.json"
        path.write_text(json.dumps({"pulls": self.pulls()}), encoding="utf-8")
        return path

    def test_cli_exit_codes_and_output_guard(self) -> None:
        pulls = str(self.saved_pulls())
        code, out, _ = self.run_cli("--pulls-json", pulls)
        self.assertEqual(code, 0)
        self.assertIn("- Overlaps: #101 (src/Meridian.Ledger)", out)
        self.assertIn("adds type LegacyPostingRule in src/Meridian.Execution/Router.cs", out)
        self.assertEqual(self.run_cli("--pulls-json", pulls, "--fail-on-overlap")[0], 1)
        code, out, _ = self.run_cli("--pulls-json", pulls, "--json")
        self.assertEqual(json.loads(out)["schemaVersion"], overlap.SCHEMA_VERSION)
        code, _, err = self.run_cli("--pulls-json", pulls, "--output", str(self.repo / "docs/guide.md"))
        self.assertEqual(code, 2)
        self.assertIn("tracked", err)
        self.assertEqual((self.repo / "docs/guide.md").read_text(encoding="utf-8"), "guide\n")
        self.assertEqual(self.run_cli("--pulls-json", pulls, "--base=--exec=evil")[0], 2)
        self.assertEqual(self.run_cli("--pulls-json", pulls, "--base", "origin/missing")[0], 2)
        bad = self.base / "bad.json"
        bad.write_text('{"pulls": "nope"}', encoding="utf-8")
        self.assertEqual(self.run_cli("--pulls-json", str(bad))[0], 2)

    def test_fetches_with_read_only_gh_api_calls(self) -> None:
        bin_dir = self.base / "bin"
        bin_dir.mkdir()
        log = self.base / "gh.log"
        responses = self.base / "responses"
        responses.mkdir()
        first_page = [{"number": n, "title": f"PR {n}", "draft": False, "head": {"ref": f"b{n}"},
                       "base": {"ref": "main"}, "html_url": "https://example.invalid"} for n in range(1, 101)]
        (responses / "list1.json").write_text(json.dumps(first_page), encoding="utf-8")
        (responses / "list2.json").write_text(json.dumps([{**first_page[0], "number": 101, "head": {"ref": "b101"}}]),
                                              encoding="utf-8")
        (responses / "files.json").write_text(json.dumps([{"filename": "src/Meridian.Ledger/X.cs", "status": "added",
                                                           "patch": "@@ -0,0 +1 @@\n+// x"}]), encoding="utf-8")
        gh = bin_dir / "gh"
        gh.write_text(textwrap.dedent(f"""\
            #!/usr/bin/env bash
            printf '%s\\n' "$*" >> '{log}'
            case "$*" in
              *"/pulls?state=open"*"page=1") cat '{responses}/list1.json' ;;
              *"/pulls?state=open"*"page=2") cat '{responses}/list2.json' ;;
              *"/files?"*) cat '{responses}/files.json' ;;
              *) echo '[]' ;;
            esac
            """), encoding="utf-8")
        gh.chmod(0o755)
        with patch.dict(os.environ, {"PATH": f"{bin_dir}{os.pathsep}{os.environ.get('PATH', '')}"}):
            client = overlap.GitHubSource("synthetic-owner/synthetic-repo")
            pulls = client.open_pulls(101)
        self.assertEqual(len(pulls), 101)
        self.assertEqual(client.requests, 2 + 101)
        calls = log.read_text(encoding="utf-8").splitlines()
        self.assertTrue(all(call.startswith("api -X GET repos/synthetic-owner/synthetic-repo/pulls") for call in calls))
        with patch.dict(os.environ, {"PATH": f"{bin_dir}{os.pathsep}{os.environ.get('PATH', '')}"}):
            self.assertEqual(len(overlap.GitHubSource("synthetic-owner/synthetic-repo").open_pulls(3)), 3)

    def test_push_readiness_includes_the_overlap_check(self) -> None:
        report = readiness.inspect_push_readiness(self.repo, "origin/main", recommendations=False,
                                                  pulls=self.pulls(), pulls_source="fixture")
        check = next(item for item in report["checks"] if item["id"] == "pr-overlap")
        self.assertEqual(check["status"], "attention")
        self.assertIn("#102", check["detail"])
        self.assertEqual(report["overlapsLine"], "- Overlaps: #101 (src/Meridian.Ledger)")
        quiet = readiness.inspect_push_readiness(self.repo, "origin/main", recommendations=False)
        self.assertNotIn("pr-overlap", [item["id"] for item in quiet["checks"]])


if __name__ == "__main__":
    unittest.main()
