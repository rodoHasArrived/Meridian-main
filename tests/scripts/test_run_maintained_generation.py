"""Exercise maintained generation with real Git snapshots and controlled producers."""

from __future__ import annotations

import importlib.util
import io
import os
import subprocess
import sys
import tempfile
import tracemalloc
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest import mock
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[2] / "build/scripts/run-maintained-generation.py"
SPEC = importlib.util.spec_from_file_location("maintained_generation_under_test", SCRIPT)
assert SPEC is not None and SPEC.loader is not None
generation = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = generation
SPEC.loader.exec_module(generation)

STRUCTURE = "docs/generated/repository-structure.md"
OVERVIEW = "docs/generated/workflows-overview.md"
BASELINE = "docs/source/generated/source-hashes/SRC-APP.json"
HELP = "docs/HELP.md"
COVERAGE = "docs/status/coverage-report.md"
COVERAGE_MARKER = "<!-- auto-sync:coverage -->"
ASSET_ROOT = "src/Meridian.Ui/wwwroot/workstation/"
OLD_ASSET = ASSET_ROOT + "assets/app-old12345.js"
NEW_ASSET = ASSET_ROOT + "assets/app-new67890.js"
BEGIN = "<!-- BEGIN AUTO-GENERATED: WORKFLOW-MANIFEST-HELP -->"
END = "<!-- END AUTO-GENERATED: WORKFLOW-MANIFEST-HELP -->"
EMPTY_CHANGES = {"added": [], "modified": [], "deleted": []}


class MaintainedGenerationTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temp.cleanup)
        self.repo = Path(self.temp.name)
        self.git("init", "--initial-branch=main")
        self.git("config", "core.autocrlf", "false")
        self.policy = {
            "whole_files": [STRUCTURE, OVERVIEW],
            "whole_trees": [ASSET_ROOT],
            "hybrid_files": {HELP: [[BEGIN, END]]},
        }
        self.write(HELP, self.hybrid("Reviewed operator guidance.", "old commands"))
        self.git("add", "--all")

    def git(self, *args: str) -> subprocess.CompletedProcess:
        return subprocess.run(
            ["git", "--literal-pathspecs", *args], cwd=self.repo,
            capture_output=True, check=True,
        )

    def write(self, path: str, text: str) -> None:
        target = self.repo / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text, encoding="utf-8", newline="\n")

    @staticmethod
    def hybrid(prose: str, generated: str) -> str:
        return f"# Help\n\n{prose}\n\n{BEGIN}\n{generated}\n{END}\n\nReviewed footer.\n"

    @staticmethod
    def step(name: str, *, optional: bool = False):
        return generation.Step(name, ("fixture-command", name), optional)

    def test_snapshot_captures_dirty_tracked_and_nonignored_untracked_files(self) -> None:
        self.write(".gitignore", "ignored/\n")
        self.write("tracked.txt", "indexed value\n")
        self.git("add", "--all")
        self.write("tracked.txt", "local user edit\n")
        self.write("new file.txt", "untracked value\n")
        self.write("ignored/scratch.txt", "ignore this\n")

        state = generation.snapshot(self.repo)

        self.assertEqual(b"local user edit\n", state["tracked.txt"])
        self.assertEqual(b"untracked value\n", state["new file.txt"])
        self.assertNotIn("ignored/scratch.txt", state)
        self.assertFalse(any(path.startswith(".git/") for path in state))

    def test_snapshot_reuse_detects_same_length_edit_with_restored_mtime(self) -> None:
        self.write(BASELINE, '{"reviewed": "first"}\n')
        self.git("add", "--all")
        before = generation.snapshot(self.repo, self.policy)
        original = dict(before)
        baseline = self.repo / BASELINE
        original_stat = baseline.stat()
        self.write(BASELINE, '{"reviewed": "other"}\n')
        os.utime(baseline, ns=(original_stat.st_atime_ns, original_stat.st_mtime_ns))
        self.assertEqual(original_stat.st_size, baseline.stat().st_size)
        self.assertEqual(original_stat.st_mtime_ns, baseline.stat().st_mtime_ns)

        after = generation.snapshot(self.repo, self.policy, reuse=before)

        self.assertIsNot(before, after)
        self.assertEqual(b'{"reviewed": "other"}\n', after[BASELINE])
        self.assertEqual(b'{"reviewed": "first"}\n', before[BASELINE])
        self.assertEqual(original, before)
        self.assertEqual(
            {"added": [], "modified": [BASELINE], "deleted": []},
            generation.changes(before, after),
        )
        self.assertEqual([BASELINE], generation.validate_changes(before, after, self.policy))

    def test_snapshot_reuse_rereads_unchanged_file_before_sharing_bytes(self) -> None:
        self.write("source.txt", "unchanged protected source\n")
        source = self.repo / "source.txt"
        before = generation.snapshot(self.repo, self.policy)
        read_bytes = Path.read_bytes
        reads = []

        def observe_read(path: Path) -> bytes:
            reads.append(path)
            return read_bytes(path)

        with patch.object(Path, "read_bytes", new=observe_read):
            after = generation.snapshot(self.repo, self.policy, reuse=before)

        self.assertEqual(1, reads.count(source), "reusable content must still be read from disk")
        self.assertIsNot(before, after)
        self.assertEqual(before, after)
        self.assertEqual(b"unchanged protected source\n", after["source.txt"])
        self.assertIs(before["source.txt"], after["source.txt"])

    def test_snapshot_reuse_propagates_read_failure_instead_of_returning_old_bytes(self) -> None:
        self.write("source.txt", "retained source bytes\n")
        source = self.repo / "source.txt"
        before = generation.snapshot(self.repo, self.policy)
        original = dict(before)
        read_bytes = Path.read_bytes
        failure = PermissionError("injected source reread failure")
        failed_reads = []

        def fail_source_read(path: Path) -> bytes:
            if path == source:
                failed_reads.append(path)
                raise failure
            return read_bytes(path)

        with patch.object(Path, "read_bytes", new=fail_source_read):
            with self.assertRaises(PermissionError) as raised:
                generation.snapshot(self.repo, self.policy, reuse=before)

        self.assertIs(failure, raised.exception)
        self.assertEqual([source], failed_reads)
        self.assertEqual(original, before)
        self.assertEqual(b"retained source bytes\n", before["source.txt"])

    def test_snapshot_reuse_preserves_additions_deletions_and_shares_unchanged_large_bytes(self) -> None:
        large_content = bytes(range(256)) * 4096
        (self.repo / "large.bin").write_bytes(large_content)
        self.write("removed.txt", "retained deleted-file bytes\n")
        self.git("add", "--all")
        before = generation.snapshot(self.repo, self.policy)
        original = dict(before)
        (self.repo / "removed.txt").unlink()
        added_content = b"new binary source\x00\xff\n"
        (self.repo / "added.bin").write_bytes(added_content)

        after = generation.snapshot(self.repo, self.policy, reuse=before)

        self.assertIsNot(before, after)
        self.assertEqual({HELP, "large.bin", "added.bin"}, set(after))
        self.assertEqual(added_content, after["added.bin"])
        self.assertEqual(large_content, after["large.bin"])
        self.assertIs(before["large.bin"], after["large.bin"])
        self.assertEqual(original, before)
        self.assertEqual(b"retained deleted-file bytes\n", before["removed.txt"])
        self.assertNotIn("added.bin", before)
        self.assertEqual(
            {"added": ["added.bin"], "modified": [], "deleted": ["removed.txt"]},
            generation.changes(before, after),
        )

    def test_changes_report_additions_modifications_and_tracked_deletions(self) -> None:
        self.write(OLD_ASSET, "old bundle\n")
        self.write(STRUCTURE, "old structure\n")
        self.git("add", "--all")
        before = generation.snapshot(self.repo)
        (self.repo / OLD_ASSET).unlink()
        self.write(NEW_ASSET, "new bundle\n")
        self.write(STRUCTURE, "new structure\n")

        self.assertEqual(
            {"added": [NEW_ASSET], "modified": [STRUCTURE], "deleted": [OLD_ASSET]},
            generation.changes(before, generation.snapshot(self.repo)),
        )

    def test_snapshot_shares_equal_bytes_but_reads_same_size_timestamp_preserved_changes(self) -> None:
        self.write("unchanged.txt", "unchanged content\n" * 4096)
        self.write("changed.txt", "original bytes\n")
        self.git("add", "--all")
        before = generation.snapshot(self.repo)
        changed = self.repo / "changed.txt"
        original_stat = changed.stat()
        self.write("changed.txt", "modified bytes\n")
        os.utime(changed, ns=(original_stat.st_atime_ns, original_stat.st_mtime_ns))

        reused = generation.snapshot(self.repo, reuse=before)
        fresh = generation.snapshot(self.repo)

        self.assertEqual(original_stat.st_size, changed.stat().st_size)
        self.assertEqual(original_stat.st_mtime_ns, changed.stat().st_mtime_ns)
        self.assertEqual(fresh, reused)
        self.assertIs(before["unchanged.txt"], reused["unchanged.txt"])
        self.assertEqual(b"modified bytes\n", reused["changed.txt"])
        self.assertEqual(b"original bytes\n", before["changed.txt"])
        self.assertEqual({"added": [], "modified": ["changed.txt"], "deleted": []},
                         generation.changes(before, reused))

    def test_snapshot_reuse_preserves_added_deleted_and_untracked_paths(self) -> None:
        self.write("deleted.txt", "tracked original\n")
        self.git("add", "--all")
        self.write("untracked.txt", "existing untracked content\n" * 128)
        before = generation.snapshot(self.repo)
        original_entries = dict(before)
        (self.repo / "deleted.txt").unlink()
        self.write("added.txt", "new untracked content\n")

        reused = generation.snapshot(self.repo, reuse=before)

        self.assertEqual(generation.snapshot(self.repo), reused)
        self.assertIs(before["untracked.txt"], reused["untracked.txt"])
        self.assertNotIn("deleted.txt", reused)
        self.assertNotIn("added.txt", before)
        self.assertEqual(original_entries, before)
        self.assertEqual({"added": ["added.txt"], "modified": [], "deleted": ["deleted.txt"]},
                         generation.changes(before, reused))

    def test_snapshot_reuses_only_exact_bytes_without_mutating_the_prior_snapshot(self) -> None:
        originals = {"stable.bin": b"stable" * 8192, "changed.bin": b"original" * 4096,
                     "deleted.bin": b"keep original deletion evidence", "empty.bin": b""}
        for name, content in originals.items():
            (self.repo / name).write_bytes(content)
        self.git("add", "--all")
        before = generation.snapshot(self.repo)
        changed = self.repo / "changed.bin"
        original_stat = changed.stat()
        replacement = b"replaced" * 4096
        changed.write_bytes(replacement)
        # Equal length and timestamps cannot hide a byte change.
        os.utime(changed, ns=(original_stat.st_atime_ns, original_stat.st_mtime_ns))
        (self.repo / "deleted.bin").unlink()
        (self.repo / "added.bin").write_bytes(b"")

        after = generation.snapshot(self.repo, reuse=before)

        self.assertIsNot(before, after)
        self.assertIs(before["stable.bin"], after["stable.bin"])
        self.assertIs(before["empty.bin"], after["empty.bin"])
        self.assertIsNot(before["changed.bin"], after["changed.bin"])
        self.assertEqual(replacement, after["changed.bin"])
        self.assertEqual(b"", after["added.bin"])
        self.assertEqual({name: before[name] for name in originals}, originals)
        self.assertEqual({"added": ["added.bin"], "modified": ["changed.bin"], "deleted": ["deleted.bin"]},
                         generation.changes(before, after))

    def test_repeated_snapshots_bound_retained_and_peak_content_allocations(self) -> None:
        file_size = 2 * 1024 * 1024
        for index in range(4):
            (self.repo / f"large-{index}.bin").write_bytes(bytes([index]) * file_size)
        payload_size = 4 * file_size

        tracemalloc.start()
        try:
            before = generation.snapshot(self.repo)
            retained = [before] + [generation.snapshot(self.repo, reuse=before) for _ in range(3)]
            current, peak = tracemalloc.get_traced_memory()
        finally:
            tracemalloc.stop()

        self.assertEqual(4, len(retained))
        self.assertTrue(all(state == before for state in retained))
        # Allow another full payload for dictionaries/path machinery and generous
        # temporary-read overhead. Four independent payloads exceed both bounds.
        self.assertLess(current, 2 * payload_size, f"Retained traced bytes: {current}")
        self.assertLess(peak, 2 * payload_size + 2 * file_size, f"Peak traced bytes: {peak}")

    def test_generation_bounds_snapshot_allocation_between_producers(self) -> None:
        file_size = 2 * 1024 * 1024
        for index in range(4):
            (self.repo / f"large-{index}.bin").write_bytes(bytes([index]) * file_size)
        payload_size = 4 * file_size

        tracemalloc.start()
        try:
            report = generation.run_generation(self.repo, [self.step("first"), self.step("second")],
                                               self.policy, runner=lambda root, step: 0)
            _, peak = tracemalloc.get_traced_memory()
        finally:
            tracemalloc.stop()

        self.assertTrue(report["successful"], report)
        self.assertEqual(EMPTY_CHANGES, report["changed_outputs"])
        self.assertLess(peak, 2 * payload_size + 2 * file_size, f"Peak traced bytes: {peak}")
    def test_snapshot_reuse_detects_same_length_dirty_edits_with_unchanged_timestamp(self) -> None:
        self.write("tracked.txt", "indexed value\n")
        self.git("add", "--all")
        source = self.repo / "tracked.txt"
        source.write_bytes(b"local\x00before\n")
        before = generation.snapshot(self.repo)
        original_stat = source.stat()
        source.write_bytes(b"local\x00after!\n")
        os.utime(source, ns=(original_stat.st_atime_ns, original_stat.st_mtime_ns))

        after = generation.snapshot(self.repo, reuse=before)

        self.assertEqual(original_stat.st_size, source.stat().st_size)
        self.assertEqual(original_stat.st_mtime_ns, source.stat().st_mtime_ns)
        self.assertEqual(b"local\x00before\n", before["tracked.txt"])
        self.assertEqual(b"local\x00after!\n", after["tracked.txt"])
        self.assertIsNot(before["tracked.txt"], after["tracked.txt"])
        self.assertEqual({"added": [], "modified": ["tracked.txt"], "deleted": []},
                         generation.changes(before, after))

    def test_snapshot_reuse_preserves_additions_deletions_empty_files_and_binary_bytes(self) -> None:
        self.write("deleted.txt", "remove this\n")
        self.write("emptied.txt", "truncate this\n")
        self.write("empty.txt", "")
        self.git("add", "--all")
        before = generation.snapshot(self.repo)
        (self.repo / "deleted.txt").unlink()
        self.write("emptied.txt", "")
        self.write("new-empty.txt", "")
        (self.repo / "new-binary.dat").write_bytes(b"\x00\xff\x00")

        after = generation.snapshot(self.repo, reuse=before)

        self.assertIsNot(before, after)
        self.assertEqual(b"remove this\n", before["deleted.txt"])
        self.assertNotIn("deleted.txt", after)
        self.assertEqual(b"truncate this\n", before["emptied.txt"])
        self.assertEqual(b"", after["emptied.txt"])
        self.assertEqual(b"", after["new-empty.txt"])
        self.assertEqual(b"\x00\xff\x00", after["new-binary.dat"])
        self.assertIs(before["empty.txt"], after["empty.txt"])
        self.assertEqual(
            {"added": ["new-binary.dat", "new-empty.txt"],
             "modified": ["emptied.txt"], "deleted": ["deleted.txt"]},
            generation.changes(before, after),
        )

    def test_catalog_preserves_required_producers_without_duplicate_commands(self) -> None:
        steps = generation.discover_steps(self.repo)
        required = [step.command for step in steps if not step.optional]
        self.assertEqual(len(required), len(set(required)))
        flattened = "\n".join(" ".join(command) for command in required)
        for producer in (
            "generate-ui-api-routes-ts.py", "generate-workspace-catalog-ts.py",
            "dashboard run build", "validate-roadmap-registry.py", "validate-source-readmes.py",
            "scan-source-todos.py", "render-adapter-readiness.py", "render-roadmap-docs.py",
            "render-source-docs.py", "render-roadmap-diagrams.py", "render-source-diagrams.py",
            "npm run generate-diagrams", "generate-structure-docs.py --workflows-only",
            "run-docs-automation.py --profile core",
            "generate-contract-manifest.py", "render-production-readiness.py",
            "scripts/generate_program_state_summary.py",
        ):
            with self.subTest(producer=producer):
                self.assertIn(producer, flattened)
        self.assertNotIn("generate-workflow-manifest.py", flattened,
                         "The core profile owns this producer; do not execute it twice per pass")
        self.assertEqual(["Render UML diagrams"], [step.name for step in steps if step.optional])
        advisory = next(step.command[-1] for step in steps if step.optional)
        self.assertIn("-tpng", advisory)
        self.assertIn("-tsvg", advisory)
        self.assertRegex(generation.PLANTUML_IMAGE, r"^plantuml/plantuml@sha256:[0-9a-f]{64}$")
        self.assertEqual(2, advisory.count(generation.PLANTUML_IMAGE))

    def test_workflow_commands_cannot_extend_or_recurse_into_catalog(self) -> None:
        expected = generation.discover_steps(self.repo)
        self.write(".github/workflows/documentation.yml", """jobs:
  regenerate-docs:
    steps:
      - run: python3 build/scripts/run-maintained-generation.py --docs-only
      - run: make unrelated-command
""")
        self.assertEqual(expected, generation.discover_steps(self.repo))
        self.assertFalse(any("run-maintained-generation.py" in step.command
                             for step in expected))

    def test_docs_only_is_the_same_required_catalog_without_browser_generation(self) -> None:
        full = generation.discover_steps(self.repo)
        docs = generation.discover_steps(self.repo, docs_only=True)
        self.assertEqual(full[len(generation.BROWSER_STEPS):], docs)
        self.assertEqual(full[:len(generation.BROWSER_STEPS)], list(generation.BROWSER_STEPS))
        flattened = "\n".join(" ".join(step.command) for step in docs)
        self.assertNotIn("generate-ui-api-routes-ts.py", flattened)
        self.assertNotIn("generate-workspace-catalog-ts.py", flattened)
        self.assertNotIn("dashboard run build", flattened)
        self.assertIn("generate-diagrams", flattened)

    def test_core_profile_keeps_validation_and_report_coverage(self) -> None:
        path = SCRIPT.parent / "docs/run-docs-automation.py"
        spec = importlib.util.spec_from_file_location("docs_profile_under_test", path)
        profile = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = profile
        self.addCleanup(sys.modules.pop, spec.name, None)
        spec.loader.exec_module(profile)
        expected = {
            "scan-todos", "validate-docs-structure", "check-docfx-navigation",
            "validate-agent-definitions", "validate-adapter-readiness",
            "check-adapter-readiness-matrix", "generate-structure-docs",
            "generate-health-dashboard", "validate-examples", "check-ai-inventory",
            "check-ai-handoff-strict", "check-ai-contract-drift", "prompt-route-linter",
            "handoff-packet-generator", "check-handoff-packet-schema", "check-ai-routing-parity",
            "check-mode-escalation", "generate-coverage", "generate-pilot-readiness-dashboard",
            "generate-paper-replay-reliability-dashboard", "generate-evidence-continuity-dashboard",
            "generate-governance-readiness-dashboard", "generate-api-contract-coverage-dashboard",
            "generate-workflow-manifest",
        }
        self.assertTrue(expected.issubset(profile.PROFILE_CONFIG["core"]))
        self.assertEqual(1, profile.PROFILE_CONFIG["core"].count("generate-workflow-manifest"))

    def test_example_validation_cannot_force_an_extra_generation_pass(self) -> None:
        path = SCRIPT.parent / "docs/run-docs-automation.py"
        spec = importlib.util.spec_from_file_location("docs_profile_order_under_test", path)
        profile = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = profile
        self.addCleanup(sys.modules.pop, spec.name, None)
        spec.loader.exec_module(profile)
        # It scans every docs/**/*.md, so it must follow every Markdown producer in the profile.
        self.assertEqual("validate-examples", profile.PROFILE_CONFIG["core"][-1])

        path = SCRIPT.parent / "docs/validate-examples.py"
        spec = importlib.util.spec_from_file_location("validate_examples_under_test", path)
        validator = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = validator
        self.addCleanup(sys.modules.pop, spec.name, None)
        spec.loader.exec_module(validator)
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            (root / "docs/status").mkdir(parents=True)
            (root / "docs/guide.md").write_text("```json\n{}\n```\n", encoding="utf-8")
            report = root / "docs/status/example-validation.md"
            first = validator.run_validation(root, "docs/", report).scanned_files
            report.write_text("# previous report\n", encoding="utf-8")
            # A previous copy of the report is not an input to the next one.
            self.assertEqual(first, validator.run_validation(root, "docs/", report).scanned_files)

    def test_late_producer_reaches_fixed_point_and_second_invocation_is_empty(self) -> None:
        self.write(STRUCTURE, "old registry\n")
        self.write(OVERVIEW, "old overview\n")
        self.git("add", "--all")
        steps = [self.step("consumer"), self.step("late-producer")]

        def runner(root: Path, step) -> int:
            if step.name == "consumer":
                self.write(OVERVIEW, (root / STRUCTURE).read_text(encoding="utf-8"))
            else:
                self.write(STRUCTURE, "current registry\n")
            return 0

        report = generation.run_generation(self.repo, steps, self.policy, runner=runner)

        self.assertTrue(report["successful"], report)
        self.assertTrue(report["converged"], report)
        self.assertEqual(3, len(report["passes"]))
        self.assertEqual([STRUCTURE, OVERVIEW], report["changed_outputs"]["modified"])
        self.assertEqual(EMPTY_CHANGES, report["passes"][-1]["changed_outputs"])
        self.assertEqual(b"current registry\n", (self.repo / OVERVIEW).read_bytes())
        settled = generation.snapshot(self.repo)

        second = generation.run_generation(self.repo, steps, self.policy, runner=runner)

        self.assertTrue(second["successful"], second)
        self.assertEqual(1, len(second["passes"]))
        self.assertEqual(EMPTY_CHANGES, second["changed_outputs"])
        self.assertEqual(settled, generation.snapshot(self.repo))

    def test_nonconverging_generator_fails_at_the_iteration_cap(self) -> None:
        self.write(STRUCTURE, "a\n")

        def runner(root: Path, step) -> int:
            old = (root / STRUCTURE).read_text(encoding="utf-8")
            self.write(STRUCTURE, "b\n" if old == "a\n" else "a\n")
            return 0

        report = generation.run_generation(
            self.repo, [self.step("oscillating")], self.policy,
            max_passes=2, runner=runner,
        )

        self.assertFalse(report["successful"], report)
        self.assertFalse(report["converged"], report)
        self.assertEqual(2, len(report["passes"]))

    def test_generation_shares_unchanged_payload_across_producers_and_convergence_passes(self) -> None:
        self.write(STRUCTURE, "old registry\n")
        self.write(OVERVIEW, "old overview\n")
        (self.repo / "large-input.bin").write_bytes(b"z" * (1024 * 1024))
        self.git("add", "--all")
        retained = []
        real_snapshot = generation.snapshot

        def capture(root, policy=None, *, reuse=None, names=None):
            state = real_snapshot(root, policy, reuse=reuse, names=names)
            retained.append(state)
            return state

        def runner(root: Path, step) -> int:
            if step.name == "consumer":
                self.write(OVERVIEW, (root / STRUCTURE).read_text(encoding="utf-8"))
            else:
                self.write(STRUCTURE, "current registry\n")
            return 0

        with mock.patch.object(generation, "snapshot", side_effect=capture):
            report = generation.run_generation(
                self.repo, [self.step("consumer"), self.step("late-producer")],
                self.policy, runner=runner,
            )

        self.assertTrue(report["successful"], report)
        self.assertEqual(3, len(report["passes"]))
        self.assertEqual(EMPTY_CHANGES, report["passes"][-1]["changed_outputs"])
        self.assertEqual(b"current registry\n", (self.repo / OVERVIEW).read_bytes())
        # Keep every snapshot alive: the resource invariant is one retained immutable
        # payload per unchanged version, rather than another full copy after each producer.
        self.assertEqual(len(retained), len({id(state) for state in retained}))
        self.assertEqual(1, len({id(state["large-input.bin"]) for state in retained}))
        for path in (STRUCTURE, OVERVIEW):
            current = [state[path] for state in retained if state[path] == b"current registry\n"]
            self.assertGreater(len(current), 1)
            self.assertEqual(1, len({id(content) for content in current}))
        self.assertEqual(b"old registry\n", retained[0][STRUCTURE])
        self.assertEqual(b"old overview\n", retained[0][OVERVIEW])

    @unittest.skipIf(os.name == "nt", "Windows does not implement POSIX executable file modes")
    def test_executable_mode_changes_fail_and_restore_original_mode(self) -> None:
        self.write("source.py", "reviewed source\n")
        self.git("add", "source.py")
        source = self.repo / "source.py"
        source.chmod(0o644)

        def runner(root: Path, step) -> int:
            (root / "source.py").chmod(0o755)
            return 0

        report = generation.run_generation(self.repo, [self.step("mode-change")], self.policy, runner=runner)
        self.assertFalse(report["successful"])
        self.assertEqual(["source.py"], report["protection_violations"])
        self.assertEqual(0o644, source.stat().st_mode & 0o777)
        self.assertEqual("reviewed source\n", source.read_text())

    def test_advisory_failure_does_not_mask_nonconvergence_at_the_iteration_cap(self) -> None:
        self.write(STRUCTURE, "a\n")

        def runner(root: Path, step) -> int:
            if step.optional:
                return 9
            old = (root / STRUCTURE).read_text(encoding="utf-8")
            self.write(STRUCTURE, "b\n" if old == "a\n" else "a\n")
            return 0

        report = generation.run_generation(
            self.repo, [self.step("uml", optional=True), self.step("oscillating")],
            self.policy, max_passes=2, runner=runner,
        )

        self.assertFalse(report["successful"], report)
        self.assertFalse(report["converged"], report)
        self.assertEqual(2, len(report["passes"]))
        self.assertEqual("No fixed point after 2 passes", report["error"])
        self.assertEqual(1, len(report["failed_steps"]))
        self.assertEqual("uml", report["failed_steps"][0]["name"])
        self.assertTrue(report["failed_steps"][0]["optional"])

    def test_successful_build_reports_obsolete_hash_removal_and_is_repeatable(self) -> None:
        self.write(OLD_ASSET, "stale bytes\n")
        self.git("add", "--all")

        def runner(root: Path, step) -> int:
            for asset in (root / ASSET_ROOT / "assets").glob("*.js"):
                asset.unlink()
            self.write(NEW_ASSET, "current bytes\n")
            return 0

        steps = [self.step("browser-build")]
        report = generation.run_generation(self.repo, steps, self.policy, runner=runner)

        self.assertTrue(report["successful"], report)
        self.assertEqual([OLD_ASSET], report["changed_outputs"]["deleted"])
        self.assertEqual([NEW_ASSET], report["changed_outputs"]["added"])
        self.assertFalse((self.repo / OLD_ASSET).exists())
        second = generation.run_generation(self.repo, steps, self.policy, runner=runner)
        self.assertTrue(second["successful"], second)
        self.assertEqual(EMPTY_CHANGES, second["changed_outputs"])

    def test_mandatory_failure_is_reported_even_when_files_do_not_change(self) -> None:
        report = generation.run_generation(
            self.repo, [self.step("broken-generator")], self.policy,
            runner=lambda root, step: 23,
        )

        self.assertFalse(report["successful"], report)
        self.assertTrue(any(
            failure["name"] == "broken-generator" and failure["return_code"] == 23
            and not failure["optional"] for failure in report["failed_steps"]
        ), report)

    def test_advisory_failure_is_reported_without_masking_successful_required_steps(self) -> None:
        called = []

        def runner(root: Path, step) -> int:
            called.append(step.name)
            return 9 if step.optional else 0

        report = generation.run_generation(
            self.repo, [self.step("uml", optional=True), self.step("required")],
            self.policy, runner=runner,
        )

        self.assertTrue(report["successful"], report)
        self.assertIn("required", called)
        self.assertTrue(any(
            failure["name"] == "uml" and failure["optional"]
            and failure["return_code"] == 9 for failure in report["failed_steps"]
        ), report)

    def test_missing_npm_packages_stop_generation_before_any_producer_runs(self) -> None:
        dashboard = "src/Meridian.Ui/dashboard"
        self.write("package.json", '{"devDependencies": {"@synthetic/viz": "1.0.0", "present": "1.0.0"}}')
        self.write("node_modules/present/package.json", "{}")
        self.write(f"{dashboard}/package.json", '{"dependencies": {"react": "1.0.0"}, "optionalDependencies": {"native": "1"}}')
        steps = [generation.Step("Build UI", ("npm", "--prefix", dashboard, "run", "build")),
                 generation.Step("Diagrams", ("npm", "run", "generate-diagrams")),
                 generation.Step("Advisory", ("npm", "--prefix", "missing", "run", "x"), True)]
        problems = generation.missing_packages(self.repo, steps)
        self.assertEqual(problems, [
            f"Build UI needs react, not installed here. Run: npm --prefix {dashboard} ci --include=optional",
            "Diagrams needs @synthetic/viz, not installed here. Run: npm ci"])
        stamp = self.repo / generation.STAMP
        stamp.parent.mkdir(parents=True)
        stamp.write_text('{"tree": "kept"}', encoding="utf-8")
        with patch.object(sys, "argv", ["regen", "--repo", str(self.repo)]), \
                patch.object(generation, "discover_steps", return_value=steps), \
                patch.object(generation, "run_generation") as producers:
            self.assertEqual(generation.main(), 2)
        producers.assert_not_called()
        self.assertTrue(stamp.is_file(), "nothing was generated, so an earlier stamp is still true")

        self.write("node_modules/@synthetic/viz/package.json", "{}")
        self.write(f"{dashboard}/node_modules/react/package.json", "{}")
        self.assertEqual(generation.missing_packages(self.repo, steps), [])

    def test_later_pass_skips_only_steps_whose_declared_inputs_are_unchanged(self) -> None:
        self.write("src/App.cs", "class App {}\n")
        ran = []

        def runner(root: Path, step) -> int:
            ran.append(step.name)
            if step.name == "Docs" and ran.count("Docs") == 1:
                self.write(STRUCTURE, "structure\n")
            return 0

        steps = [generation.Step("Build", ("true",), inputs=("src/",)), generation.Step("Undeclared", ("true",)),
                 generation.Step("Docs", ("true",))]
        report = generation.run_generation(self.repo, steps, self.policy, runner=runner)
        self.assertTrue(report["successful"])
        self.assertEqual(ran, ["Build", "Undeclared", "Docs", "Undeclared", "Docs"])
        self.assertEqual(report["passes"][1]["steps"][0]["status"], "skipped")

    def test_changed_inputs_rerun_a_step_with_declared_inputs(self) -> None:
        ran = []

        def runner(root: Path, step) -> int:
            ran.append(step.name)
            if step.name == "Late" and ran.count("Late") == 1:
                self.write(STRUCTURE, "new input\n")
            return 0

        steps = [generation.Step("Reader", ("true",), inputs=("docs/generated/",)), generation.Step("Late", ("true",))]
        self.assertTrue(generation.run_generation(self.repo, steps, self.policy, runner=runner)["successful"])
        self.assertEqual(ran, ["Reader", "Late", "Reader", "Late"])

    def test_declared_inputs_match_real_paths(self) -> None:
        root = SCRIPT.parents[2]
        tops = {path.name for path in root.iterdir()}
        for step in generation.discover_steps(root):
            for prefix in step.inputs:
                first = prefix.split("/")[0]
                self.assertTrue(any(top == first or "/" not in prefix and top.startswith(first) for top in tops), prefix)

    def test_missing_executable_becomes_a_reported_failure(self) -> None:
        def runner(root: Path, step) -> int:
            raise FileNotFoundError("fixture executable is not installed")

        report = generation.run_generation(
            self.repo, [self.step("missing-command")], self.policy, runner=runner,
        )

        self.assertFalse(report["successful"], report)
        self.assertTrue(any(
            failure["name"] == "missing-command" and failure["return_code"] != 0
            for failure in report["failed_steps"]
        ), report)

    def test_hybrid_generated_region_can_change_while_existing_user_prose_is_preserved(self) -> None:
        # The index deliberately differs: protection is relative to invocation start.
        self.write(HELP, self.hybrid("User's uncommitted prose edit.", "old commands"))
        before = generation.snapshot(self.repo)

        def runner(root: Path, step) -> int:
            self.write(HELP, self.hybrid("User's uncommitted prose edit.", "current commands"))
            return 0

        report = generation.run_generation(
            self.repo, [self.step("workflow-manifest")], self.policy, runner=runner,
        )

        self.assertTrue(report["successful"], report)
        self.assertEqual([HELP], report["changed_outputs"]["modified"])
        self.assertEqual([], generation.validate_changes(before, generation.snapshot(self.repo), self.policy))
        self.assertIn(b"User's uncommitted prose edit.", (self.repo / HELP).read_bytes())

    def test_protection_rejects_baseline_unknown_generated_file_and_manual_prose(self) -> None:
        self.write(BASELINE, '{"reviewed": true}\n')
        self.write("docs/generated/README.md", "Handwritten ownership rules.\n")
        before = generation.snapshot(self.repo)
        self.write(BASELINE, '{"reviewed": false}\n')
        self.write("docs/generated/README.md", "Unreviewed ownership rules.\n")
        self.write(HELP, self.hybrid("Rewritten manual prose.", "new commands"))

        violations = generation.validate_changes(before, generation.snapshot(self.repo), self.policy)

        for path in (BASELINE, "docs/generated/README.md", HELP):
            self.assertTrue(any(path in violation for violation in violations), violations)

    def test_protection_violation_restores_invocation_start_baseline_and_prose(self) -> None:
        self.write(BASELINE, '{"reviewed": "user-local-baseline"}\n')
        self.write(HELP, self.hybrid("User's existing prose.", "old commands"))
        before = generation.snapshot(self.repo)

        def runner(root: Path, step) -> int:
            self.write(BASELINE, '{"reviewed": "silently-accepted-new-hashes"}\n')
            self.write(HELP, self.hybrid("Destroyed prose.", "new commands"))
            return 0

        report = generation.run_generation(
            self.repo, [self.step("unsafe-generator")], self.policy, runner=runner,
        )

        self.assertFalse(report["successful"], report)
        self.assertTrue(report["protection_violations"], report)
        self.assertEqual(before[BASELINE], (self.repo / BASELINE).read_bytes())
        self.assertEqual(before[HELP], (self.repo / HELP).read_bytes())

    def test_shared_snapshot_retains_original_rollback_bytes_across_producers(self) -> None:
        self.write(BASELINE, '{"reviewed": "indexed-baseline"}\n')
        self.git("add", BASELINE)
        self.write(BASELINE, '{"reviewed": "user-local-baseline"}\n')
        self.write(STRUCTURE, "old generated content\n")
        before = generation.snapshot(self.repo)
        protected = self.repo / BASELINE
        original_stat = protected.stat()
        called = []

        def runner(root: Path, step) -> int:
            called.append(step.name)
            if step.name == "authorized-output":
                self.write(STRUCTURE, "new generated content\n")
            else:
                self.write(BASELINE, '{"reviewed": "evil-local-baseline"}\n')
                os.utime(protected, ns=(original_stat.st_atime_ns, original_stat.st_mtime_ns))
                self.assertEqual(original_stat.st_size, protected.stat().st_size)
                self.assertEqual(original_stat.st_mtime_ns, protected.stat().st_mtime_ns)
            return 0

        report = generation.run_generation(
            self.repo, [self.step("authorized-output"), self.step("unauthorized-output")],
            self.policy, runner=runner,
        )

        self.assertEqual(["authorized-output", "unauthorized-output"], called)
        self.assertFalse(report["successful"], report)
        self.assertEqual([BASELINE], report["protection_violations"])
        self.assertEqual(before[BASELINE], protected.read_bytes())
        self.assertEqual(b'{"reviewed": "user-local-baseline"}\n', before[BASELINE])
        self.assertEqual(b"new generated content\n", (self.repo / STRUCTURE).read_bytes())
        self.assertEqual({"added": [], "modified": [STRUCTURE], "deleted": []},
                         report["changed_outputs"])

    def test_generator_created_symlink_and_normal_prose_mutation_are_both_restored(self) -> None:
        self.write(BASELINE, '{"reviewed": "preserve-local-baseline"}\n')
        self.git("add", "--all")
        before = generation.snapshot(self.repo)
        external = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(external.cleanup)
        external_file = Path(external.name) / "external-baseline.json"
        external_file.write_bytes(b"external content must not be overwritten\n")

        def runner(root: Path, step) -> int:
            (root / BASELINE).unlink()
            try:
                (root / BASELINE).symlink_to(external_file)
            except (OSError, NotImplementedError) as exc:
                self.skipTest(f"Symlinks unavailable: {exc}")
            self.write(HELP, self.hybrid("Unauthorized prose mutation.", "new commands"))
            return 0

        report = generation.run_generation(
            self.repo, [self.step("unsafe-link-generator")], self.policy, runner=runner,
        )

        self.assertFalse(report["successful"], report)
        self.assertEqual(sorted([BASELINE, HELP]), report["protection_violations"])
        self.assertFalse((self.repo / BASELINE).is_symlink())
        self.assertEqual(before, generation.snapshot(self.repo))
        self.assertEqual(b"external content must not be overwritten\n", external_file.read_bytes())

    def test_late_protection_violation_restores_invocation_original_after_shared_snapshot(self) -> None:
        self.write(HELP, self.hybrid("User's existing prose.", "original commands"))
        self.write(BASELINE, '{"reviewed": "user-local-baseline"}\n')
        before = generation.snapshot(self.repo)

        def runner(root: Path, step) -> int:
            if step.name == "allowed-producer":
                self.write(HELP, self.hybrid("User's existing prose.", "updated commands"))
                self.write(STRUCTURE, "authorized generated output\n")
            else:
                self.write(HELP, self.hybrid("Unauthorized prose.", "updated commands"))
                (root / BASELINE).unlink()
            return 0

        report = generation.run_generation(
            self.repo, [self.step("allowed-producer"), self.step("unsafe-producer")],
            self.policy, runner=runner,
        )

        self.assertFalse(report["successful"], report)
        self.assertEqual(sorted([BASELINE, HELP]), report["protection_violations"])
        self.assertEqual(before[HELP], (self.repo / HELP).read_bytes())
        self.assertEqual(before[BASELINE], (self.repo / BASELINE).read_bytes())
        self.assertEqual(b"authorized generated output\n", (self.repo / STRUCTURE).read_bytes())

    def test_preexisting_symlink_fails_before_any_generator_runs(self) -> None:
        self.write("source.txt", "Existing user-owned target.\n")
        link = self.repo / "existing-link.txt"
        try:
            link.symlink_to("source.txt")
        except (OSError, NotImplementedError) as exc:
            self.skipTest(f"Symlinks unavailable: {exc}")
        called = []

        def runner(root: Path, step) -> int:
            called.append(step.name)
            return 0

        with self.assertRaisesRegex(ValueError, "Symlinks are not supported"):
            generation.run_generation(
                self.repo, [self.step("should-not-run")], self.policy, runner=runner,
            )

        self.assertFalse(called)
        self.assertTrue(link.is_symlink())
        self.assertEqual(b"Existing user-owned target.\n", link.read_bytes())

    def test_coverage_prefix_refresh_preserves_the_entire_handwritten_suffix(self) -> None:
        self.policy["whole_files"].append(COVERAGE)
        self.policy["protected_suffixes"] = {COVERAGE: COVERAGE_MARKER}
        suffix = f"{COVERAGE_MARKER}\n\nReviewed coverage explanation.\n\nManual follow-up.\n"
        self.write(COVERAGE, "# Coverage\nOld generated counters.\n" + suffix)
        self.git("add", "--all")

        def runner(root: Path, step) -> int:
            self.write(COVERAGE, "# Coverage\nCurrent generated counters.\n" + suffix)
            return 0

        report = generation.run_generation(
            self.repo, [self.step("coverage")], self.policy, runner=runner,
        )

        self.assertTrue(report["successful"], report)
        self.assertEqual([COVERAGE], report["changed_outputs"]["modified"])
        self.assertEqual(
            suffix.encode(),
            generation.protected_content(COVERAGE, (self.repo / COVERAGE).read_bytes(), self.policy),
        )

    def test_coverage_suffix_mutation_removal_or_file_deletion_is_rejected(self) -> None:
        self.policy["whole_files"].append(COVERAGE)
        self.policy["protected_suffixes"] = {COVERAGE: COVERAGE_MARKER}
        original = f"# Generated coverage\n{COVERAGE_MARKER}\nReviewed prose.\n".encode()
        before = {COVERAGE: original}
        for after in (
            {COVERAGE: f"# New coverage\n{COVERAGE_MARKER}\nUnauthorized prose.\n".encode()},
            {COVERAGE: b"# Coverage without its handwritten suffix\n"},
            {},
        ):
            with self.subTest(after=after):
                self.assertEqual([COVERAGE], generation.validate_changes(before, after, self.policy))

    def test_coverage_without_a_handwritten_suffix_can_be_created_and_refreshed(self) -> None:
        self.policy["whole_files"].append(COVERAGE)
        self.policy["protected_suffixes"] = {COVERAGE: COVERAGE_MARKER}

        def runner(root: Path, step) -> int:
            self.write(COVERAGE, "# Generated coverage\nCurrent counters.\n")
            return 0

        report = generation.run_generation(
            self.repo, [self.step("coverage")], self.policy, runner=runner,
        )

        self.assertTrue(report["successful"], report)
        self.assertEqual([COVERAGE], report["changed_outputs"]["added"])
        self.assertEqual(
            [], generation.validate_changes(
                {COVERAGE: b"# Old generated coverage\n"},
                {COVERAGE: b"# Current generated coverage\n"}, self.policy,
            ),
        )

    def test_hybrid_protection_rejects_missing_duplicate_and_reversed_markers(self) -> None:
        for malformed in (
            b"# Help\nNo markers.\n",
            f"{BEGIN}\n{BEGIN}\nbody\n{END}\n".encode(),
            f"{BEGIN}\nbody\n{END}\n{END}\n".encode(),
            f"{END}\nbody\n{BEGIN}\n".encode(),
        ):
            with self.subTest(content=malformed), self.assertRaises(ValueError):
                generation.protected_content(HELP, malformed, self.policy)

    def test_malformed_hybrid_fails_before_running_generators(self) -> None:
        self.write(HELP, "# User prose without generated markers\n")
        called = []

        def runner(root: Path, step) -> int:
            called.append(step.name)
            return 0

        with self.assertRaisesRegex(ValueError, "generated markers"):
            generation.run_generation(
                self.repo, [self.step("should-not-run")], self.policy, runner=runner,
            )

        self.assertFalse(called)
        self.assertEqual(b"# User prose without generated markers\n", (self.repo / HELP).read_bytes())


    def test_generation_shares_unchanged_payload_across_producers_and_convergence_passes(self) -> None:
        self.write(STRUCTURE, "old registry\n")
        self.write(OVERVIEW, "old overview\n")
        (self.repo / "large-input.bin").write_bytes(b"z" * (1024 * 1024))
        self.git("add", "--all")
        retained = []
        real_snapshot = generation.snapshot

        def capture(root, policy=None, *, reuse=None, names=None):
            state = real_snapshot(root, policy, reuse=reuse, names=names)
            retained.append(state)
            return state

        def runner(root: Path, step) -> int:
            if step.name == "consumer":
                self.write(OVERVIEW, (root / STRUCTURE).read_text(encoding="utf-8"))
            else:
                self.write(STRUCTURE, "current registry\n")
            return 0

        with patch.object(generation, "snapshot", side_effect=capture):
            report = generation.run_generation(
                self.repo, [self.step("consumer"), self.step("late-producer")],
                self.policy, runner=runner,
            )

        self.assertTrue(report["successful"], report)
        self.assertEqual(3, len(report["passes"]))
        self.assertEqual(EMPTY_CHANGES, report["passes"][-1]["changed_outputs"])
        self.assertEqual(b"current registry\n", (self.repo / OVERVIEW).read_bytes())
        # Keep every snapshot alive: the resource invariant is one retained immutable
        # payload per unchanged version, rather than another full copy after each producer.
        self.assertEqual(len(retained), len({id(state) for state in retained}))
        self.assertEqual(1, len({id(state["large-input.bin"]) for state in retained}))
        for path in (STRUCTURE, OVERVIEW):
            current = [state[path] for state in retained if state[path] == b"current registry\n"]
            self.assertGreater(len(current), 1)
            self.assertEqual(1, len({id(content) for content in current}))
        self.assertEqual(b"old registry\n", retained[0][STRUCTURE])
        self.assertEqual(b"old overview\n", retained[0][OVERVIEW])


    def test_late_protection_violation_restores_invocation_original_after_shared_snapshot(self) -> None:
        self.write(HELP, self.hybrid("User's existing prose.", "original commands"))
        self.write(BASELINE, '{"reviewed": "user-local-baseline"}\n')
        before = generation.snapshot(self.repo)

        def runner(root: Path, step) -> int:
            if step.name == "allowed-producer":
                self.write(HELP, self.hybrid("User's existing prose.", "updated commands"))
                self.write(STRUCTURE, "authorized generated output\n")
            else:
                self.write(HELP, self.hybrid("Unauthorized prose.", "updated commands"))
                (root / BASELINE).unlink()
            return 0

        report = generation.run_generation(
            self.repo, [self.step("allowed-producer"), self.step("unsafe-producer")],
            self.policy, runner=runner,
        )

        self.assertFalse(report["successful"], report)
        self.assertEqual(sorted([BASELINE, HELP]), report["protection_violations"])
        self.assertEqual(before[HELP], (self.repo / HELP).read_bytes())
        self.assertEqual(before[BASELINE], (self.repo / BASELINE).read_bytes())
        self.assertEqual(b"authorized generated output\n", (self.repo / STRUCTURE).read_bytes())

    def test_edits_made_during_a_local_run_are_kept(self) -> None:
        """The post-merge hook runs for minutes in a checkout someone keeps working in."""
        self.write("src/Edited.cs", "// before\n")
        self.write("src/Deleted.cs", "// removed by the developer\n")
        self.write(STRUCTURE, "old\n")
        self.git("add", "--all")
        called = []

        def runner(root: Path, step) -> int:
            called.append(step.name)
            self.write(STRUCTURE, "regenerated\n")
            self.write("src/Edited.cs", "// my edit\n")
            self.write("src/New.cs", "// my new file\n")
            (root / "src/Deleted.cs").unlink()
            return 0

        report = generation.run_generation(self.repo, [self.step("first"), self.step("second")], self.policy,
                                           runner=runner, keep_unexpected=True)

        self.assertEqual(["first"], called, "it stops instead of generating from half-finished edits")
        self.assertFalse(report["successful"], report)
        self.assertEqual(["src/Deleted.cs", "src/Edited.cs", "src/New.cs"], report["protection_violations"])
        self.assertEqual("// my edit\n", (self.repo / "src/Edited.cs").read_text(encoding="utf-8"))
        self.assertEqual("// my new file\n", (self.repo / "src/New.cs").read_text(encoding="utf-8"))
        self.assertFalse((self.repo / "src/Deleted.cs").exists())
        self.assertEqual("regenerated\n", (self.repo / STRUCTURE).read_text(encoding="utf-8"))
        originals = self.repo / report["originals"]
        self.assertEqual("// before\n", (originals / "src/Edited.cs").read_text(encoding="utf-8"))
        self.assertEqual("// removed by the developer\n", (originals / "src/Deleted.cs").read_text(encoding="utf-8"))
        self.assertFalse((originals / "src/New.cs").exists())

    def test_symlink_and_mode_change_made_during_a_local_run_are_kept(self) -> None:
        if os.name == "nt":
            self.skipTest("needs POSIX modes and symlinks")
        self.write("tool.sh", "echo hi\n")
        self.git("add", "--all")
        tool = self.repo / "tool.sh"
        for change, expected in ((lambda root: tool.chmod(0o755), "tool.sh"),
                                 (lambda root: (root / "link.md").symlink_to(root / HELP), "link.md")):
            with self.subTest(expected):
                tool.chmod(0o644)
                report = generation.run_generation(
                    self.repo, [self.step("one")], self.policy, keep_unexpected=True,
                    runner=lambda root, step: change(root) or 0)
                self.assertEqual([expected], report["protection_violations"])
                self.assertFalse(report["successful"])
        self.assertTrue((self.repo / "link.md").is_symlink())

    def test_local_command_explains_a_kept_edit_and_leaves_no_stamp(self) -> None:
        self.write("notes.txt", "before\n")
        self.git("add", "--all")
        (self.repo / generation.STAMP).parent.mkdir(parents=True)
        (self.repo / generation.STAMP).write_text("{}")

        def execute(root: Path, step) -> int:
            self.write("notes.txt", "my edit\n")
            return 0

        output = io.StringIO()
        real = generation.run_generation
        with patch.object(sys, "argv", ["regen", "--repo", str(self.repo), "--keep-unexpected"]), \
                patch.object(generation, "discover_steps", return_value=[self.step("Render docs")]), \
                patch.object(generation, "load_policy", return_value=self.policy), \
                patch.object(generation, "run_generation", lambda *a, **k: real(*a, runner=execute, **k)), \
                redirect_stdout(output), redirect_stderr(output):
            self.assertEqual(1, generation.main())
        for expected in ("changed: notes.txt", 'after the step "Render docs"', "run regen again", generation.ORIGINALS):
            self.assertIn(expected, output.getvalue())
        self.assertEqual("my edit\n", (self.repo / "notes.txt").read_text(encoding="utf-8"))
        self.assertFalse((self.repo / generation.STAMP).exists())

    def test_source_only_generators_run_without_git_npm_or_docker(self) -> None:
        """`push-readiness --merge-preview` runs these in an exported tree that has none of them."""
        steps = [step for step in generation.discover_steps(self.repo) if step.source_only]
        self.assertGreater(len(steps), 5)
        for step in steps:
            with self.subTest(step=step.name):
                self.assertEqual("python3", step.command[0])
                source = (SCRIPT.parents[2] / step.command[1]).read_text(encoding="utf-8")
                self.assertNotIn("subprocess.", source)

    def test_partial_generation_is_a_listing_and_never_leaves_a_stamp(self) -> None:
        run = subprocess.run([sys.executable, str(SCRIPT), "--repo", str(self.repo), "--source-only"],
                             capture_output=True, text=True, check=False)
        self.assertEqual(2, run.returncode, run.stderr)
        self.assertIn("needs --dry-run", run.stderr)
        self.assertFalse((self.repo / generation.STAMP).exists())


if __name__ == "__main__":
    unittest.main()
