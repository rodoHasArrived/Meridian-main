from __future__ import annotations

import importlib.util
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT_PATH = Path(__file__).resolve().parents[2] / "scripts" / "check_workflow_docs_parity.py"
SPEC = importlib.util.spec_from_file_location("check_workflow_docs_parity", SCRIPT_PATH)
assert SPEC and SPEC.loader
module = importlib.util.module_from_spec(SPEC)
sys.modules["check_workflow_docs_parity"] = module
SPEC.loader.exec_module(module)


class CodeFenceRegexTests(unittest.TestCase):
    """Regression tests for CODE_FENCE_RE — was broken by escaped \\s in raw string."""

    def test_matches_plain_fence(self) -> None:
        self.assertIsNotNone(module.CODE_FENCE_RE.match("```"))

    def test_matches_bash_fence(self) -> None:
        m = module.CODE_FENCE_RE.match("```bash")
        self.assertIsNotNone(m)
        self.assertEqual(m.group("lang"), "bash")

    def test_matches_powershell_fence(self) -> None:
        m = module.CODE_FENCE_RE.match("```powershell")
        self.assertIsNotNone(m)
        self.assertEqual(m.group("lang"), "powershell")

    def test_matches_fence_with_trailing_whitespace(self) -> None:
        self.assertIsNotNone(module.CODE_FENCE_RE.match("```bash   "))

    def test_does_not_match_non_fence_line(self) -> None:
        self.assertIsNone(module.CODE_FENCE_RE.match("dotnet build"))

    def test_does_not_match_inline_code(self) -> None:
        self.assertIsNone(module.CODE_FENCE_RE.match("`single`"))


class SpecialContextRegexTests(unittest.TestCase):
    """Regression tests for SPECIAL_CONTEXT_RE — was broken by escaped \\b in raw string."""

    def test_matches_todo_keyword(self) -> None:
        self.assertIsNotNone(module.SPECIAL_CONTEXT_RE.search("This is a TODO item"))

    def test_matches_todo_at_line_start(self) -> None:
        self.assertIsNotNone(module.SPECIAL_CONTEXT_RE.search("TODO: fix this"))

    def test_matches_specialized(self) -> None:
        self.assertIsNotNone(module.SPECIAL_CONTEXT_RE.search("specialized setup required"))

    def test_matches_verify(self) -> None:
        self.assertIsNotNone(module.SPECIAL_CONTEXT_RE.search("verify current setup"))

    def test_matches_intended(self) -> None:
        self.assertIsNotNone(module.SPECIAL_CONTEXT_RE.search("intended workflow"))

    def test_matches_prerequisite(self) -> None:
        self.assertIsNotNone(module.SPECIAL_CONTEXT_RE.search("prerequisite is missing"))

    def test_matches_planned(self) -> None:
        self.assertIsNotNone(module.SPECIAL_CONTEXT_RE.search("planned feature"))

    def test_case_insensitive_todo(self) -> None:
        self.assertIsNotNone(module.SPECIAL_CONTEXT_RE.search("todo: lowercase"))

    def test_does_not_match_unrelated_text(self) -> None:
        self.assertIsNone(module.SPECIAL_CONTEXT_RE.search("make build"))


class ExtractExamplesTests(unittest.TestCase):
    """End-to-end: ParityChecker.extract_examples must find commands inside code fences."""

    def _make_checker(self) -> object:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            (root / "Makefile").write_text("build:\n\tdotnet build\n", encoding="utf-8")
            return module.ParityChecker(root)

    def test_extracts_command_from_bash_fence(self) -> None:
        checker = self._make_checker()
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            doc_path = Path(tmp) / "test.md"
            doc_path.write_text("Some docs\n\n```bash\nmake build\n```\n", encoding="utf-8")
            examples = checker.extract_examples(doc_path)
        self.assertTrue(any("make build" in ex.text for ex in examples), msg=f"Got: {[e.text for e in examples]}")

    def test_extracts_command_from_plain_fence(self) -> None:
        checker = self._make_checker()
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            doc_path = Path(tmp) / "test.md"
            doc_path.write_text("Some docs\n\n```\ndotnet restore\n```\n", encoding="utf-8")
            examples = checker.extract_examples(doc_path)
        self.assertTrue(any("dotnet restore" in ex.text for ex in examples), msg=f"Got: {[e.text for e in examples]}")

    def test_ignores_commands_outside_fence(self) -> None:
        checker = self._make_checker()
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            doc_path = Path(tmp) / "test.md"
            doc_path.write_text("Run `make build` to compile.\n", encoding="utf-8")
            examples = checker.extract_examples(doc_path)
        self.assertEqual(examples, [])


class ClassifyFindingTests(unittest.TestCase):
    """ParityChecker.classify must downgrade to warning when context contains special keywords."""

    def _make_checker(self) -> object:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            (root / "Makefile").write_text("build:\n\tdotnet build\n", encoding="utf-8")
            return module.ParityChecker(root)

    def _make_example(self, context: str) -> object:
        return module.CommandExample(
            file_path=Path("docs/HELP.md"),
            line_number=1,
            text="make nonexistent-target",
            context=context,
        )

    def test_classify_returns_fail_for_normal_context(self) -> None:
        checker = self._make_checker()
        example = self._make_example("Run this command to build the project")
        finding = checker.classify(example, "Unknown target", None)
        self.assertEqual(finding.severity, "fail")

    def test_classify_returns_warning_for_todo_context(self) -> None:
        checker = self._make_checker()
        example = self._make_example("TODO: verify current setup before using this command")
        finding = checker.classify(example, "Unknown target", None)
        self.assertEqual(finding.severity, "warning")

    def test_classify_returns_warning_for_specialized_context(self) -> None:
        checker = self._make_checker()
        example = self._make_example("This is a specialized workflow that requires manual setup")
        finding = checker.classify(example, "Unknown target", None)
        self.assertEqual(finding.severity, "warning")


class CommandOwnershipTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        for name, text in {
            "Makefile": "build:\n\tpretend: recipe\n.PHONY: build\n",
            "make/docs.mk": "docs.check: build\nvariable:=value\n",
            "src/Meridian/Program.cs": 'case "--host":',
            "src/Meridian.Application/Options.cs": 'case "--setup":',
            "src/Desktop/Desktop.csproj": "<Project/>",
            "src/Desktop/App.cs": 'case "--fixture":',
            "tools/probe.cs": 'case "--read-only":',
            "scripts/fixture.json": "{}",
            "build/scripts/docs/check.py": "",
        }.items():
            path = self.root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding="utf-8")
        self.checker = module.ParityChecker(self.root)

    def check_command(self, command):
        doc = self.root / "guide.md"
        doc.write_text(f"```bash\n{command}\n```\n", encoding="utf-8")
        example, = self.checker.extract_examples(doc)
        return self.checker.validate_example(example)

    def test_host_desktop_and_file_flags_are_not_interchangeable(self):
        for invocation, valid, invalid in (
            ("dotnet run", "--setup", "--fixture"),
            ("dotnet run --project src/Desktop/Desktop.csproj", "--fixture", "--read-only"),
            ("dotnet run --file tools/probe.cs", "--read-only", "--host"),
        ):
            with self.subTest(invocation=invocation):
                self.assertEqual([], self.check_command(f"{invocation} -- {valid}"))
                finding, = self.check_command(f"{invocation} -- {invalid}")
                self.assertEqual("fail", finding.severity)
                self.assertIn(invalid, finding.reason)

    def test_bad_file_never_falls_back_to_host_flags(self):
        for target in ("missing.cs", "scripts/fixture.json", "../outside.cs"):
            finding, = self.check_command(f"dotnet run --file {target} -- --host")
            self.assertIn(target, finding.reason)

    def test_shell_comment_does_not_hide_a_broken_command(self):
        self.assertEqual([], self.check_command("make docs.check # this checkout's target"))
        finding, = self.check_command("make deleted # this checkout's target")
        self.assertIn("deleted", finding.reason)

    def test_discovery_distinguishes_recipes_and_workflow_inputs(self):
        self.assertEqual({"build", "docs.check"}, self.checker.known_make_targets)
        self.assertEqual({"scripts/fixture.json", "build/scripts/docs/check.py"}, self.checker.known_scripts)


class SnippetLintTests(unittest.TestCase):
    def test_explicit_docs_paths_cannot_silently_lose_coverage(self):
        script = SCRIPT_PATH.parents[1] / "build/scripts/docs/lint-command-snippets.py"
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            guide = root / "guide.md"
            empty = root / "empty"
            empty.mkdir()
            guide.write_text("```bash\nmake desktop-test\n```\n", encoding="utf-8")
            for paths, expected in [
                ([root], 0), ([guide, root / "missing.md"], 2), ([empty], 2),
            ]:
                result = subprocess.run([sys.executable, script, "--docs", *paths], cwd=root,
                                        text=True, capture_output=True)
                self.assertEqual(expected, result.returncode, result.stderr)
            guide.write_text("```bash\nmake desktop-run\npwsh -File scripts/missing.ps1\n```\n", encoding="utf-8")
            result = subprocess.run([sys.executable, script, "--docs", guide], cwd=root,
                                    text=True, capture_output=True)
            self.assertEqual(1, result.returncode)
            self.assertIn("desktop-run", result.stdout)
            self.assertIn("scripts/missing.ps1", result.stdout)


if __name__ == "__main__":
    unittest.main()
