from __future__ import annotations

import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT_PATH = Path(__file__).resolve().parents[2] / "scripts" / "generate_contract_review_packet.py"
SPEC = importlib.util.spec_from_file_location("generate_contract_review_packet", SCRIPT_PATH)
assert SPEC and SPEC.loader
packet_module = importlib.util.module_from_spec(SPEC)
sys.modules["generate_contract_review_packet"] = packet_module
SPEC.loader.exec_module(packet_module)


class ContractReviewMatrixCliTests(unittest.TestCase):
    def test_gate_and_packet_use_canonical_matrix_and_keep_custom_override(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
            root = Path(temp)

            def git(*arguments: str) -> str:
                return subprocess.check_output(
                    ["git", *arguments], cwd=root, text=True, stderr=subprocess.STDOUT
                ).strip()

            def commit(message: str) -> str:
                git("add", "--all")
                git("-c", "user.name=Matrix Test", "-c", "user.email=matrix@example.invalid",
                    "commit", "-qm", message)
                return git("rev-parse", "HEAD")

            def write(relative_path: str, content: str) -> None:
                target = root / relative_path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_text(content, encoding="utf-8")

            git("init", "-q")
            route = "src/Meridian.Contracts/Api/UiApiRoutes.cs"
            canonical = "docs/reference/contract-compatibility-matrix.md"
            redirect = "docs/status/contract-compatibility-matrix.md"
            custom = "custom-contract-matrix.md"
            write(route, '    public const string RetiredRoute = "/old";\n')
            for matrix in (canonical, redirect, custom):
                write(matrix, "## Migration Notes\n")
            write("pr.md", "Migration notes describe the replacement and consumer action.\n")
            base = commit("Set up a shared route and review matrices")

            def run_checks(head: str, expected_matrix: str, accepted: bool, *override: str) -> None:
                arguments = ["--base", base, "--head", head, "--pr-body-file", "pr.md", *override]
                gate = subprocess.run(
                    [sys.executable, str(SCRIPT_PATH.with_name("check_contract_compatibility_gate.py")), *arguments],
                    cwd=root, text=True, capture_output=True,
                )
                packet = subprocess.check_output(
                    [sys.executable, str(SCRIPT_PATH), *arguments], cwd=root, text=True
                )
                self.assertEqual(0 if accepted else 1, gate.returncode, gate.stdout + gate.stderr)
                payload = json.loads(packet)
                self.assertEqual(accepted, payload["summary"]["matrixMigrationNoteAdded"])
                self.assertEqual(accepted, payload["summary"]["readyForCadenceReview"])
                if not accepted:
                    self.assertIn(expected_matrix, gate.stdout)
                    self.assertTrue(any(
                        finding["severity"] == "blocking" and expected_matrix in finding["message"]
                        for finding in payload["findings"]
                    ))

            write(route, "")
            write(redirect, "## Migration Notes\n\n- 2026-12-10: Move legacy clients to the replacement.\n")
            write(custom, "## Migration Notes\n\n- 2026-12-10: Move custom clients to the replacement.\n")
            removal = commit("Remove the route and document the non-canonical matrices")

            run_checks(removal, canonical, False)
            run_checks(removal, custom, True, "--matrix-doc", custom)

            write(canonical, "## Migration Notes\n\n- 2026-12-10: Move clients to the replacement.\n")
            migration = commit("Document the migration in the canonical matrix")
            run_checks(migration, canonical, True)

            # A note file of its own replaces the shared list entry; the directory's README does not count.
            git("checkout", "-q", removal)
            notes = "docs/reference/contract-migration-notes/"
            write(f"{notes}README.md", "# Notes\n\n- 2026-12-10: Example of the format.\n")
            run_checks(commit("Only explain the format"), notes, False)
            write(f"{notes}2026-12-10-retired-route.md", "# Retired route\n\n- 2026-12-10: Use the replacement.\n")
            separate = commit("Document the migration in its own file")
            run_checks(separate, canonical, True)
            git("checkout", "-q", "--detach", base)
            write(route, "")
            write(f"{notes}2026-12-10-retired-route.md", "# Retired route\n\n- 2026-12-10: Use the replacement.\n")
            run_checks(commit("Note file with a custom matrix"), custom, False, "--matrix-doc", custom)


class ContractReviewPacketTests(unittest.TestCase):
    def test_build_review_packet_marks_no_tracked_changes_ready(self) -> None:
        packet = packet_module.build_review_packet(
            base_ref="origin/main",
            head_ref="HEAD",
            changed_files=["README.md"],
            patch="",
            matrix_doc_path="docs/status/contract-compatibility-matrix.md",
            matrix_updated=False,
            matrix_migration_note_added=False,
            pr_migration_notes_present=None,
            generated_at_utc="2026-04-27T00:00:00+00:00",
        )

        self.assertEqual(packet["summary"]["contractChangeCategory"], "none")
        self.assertTrue(packet["summary"]["readyForCadenceReview"])
        self.assertEqual(packet["summary"]["trackedSurfaceCount"], 0)

    def test_build_review_packet_marks_additive_contract_change_for_review(self) -> None:
        patch = """
diff --git a/src/Meridian.Contracts/Workstation/TradingOperatorReadinessDtos.cs b/src/Meridian.Contracts/Workstation/TradingOperatorReadinessDtos.cs
@@ -109,0 +110 @@ public sealed record TradingOperatorReadinessDto(
+    IReadOnlyList<string>? NewWarnings = null);
"""

        packet = packet_module.build_review_packet(
            base_ref="origin/main",
            head_ref="HEAD",
            changed_files=["src/Meridian.Contracts/Workstation/TradingOperatorReadinessDtos.cs"],
            patch=patch,
            matrix_doc_path="docs/status/contract-compatibility-matrix.md",
            matrix_updated=False,
            matrix_migration_note_added=False,
            pr_migration_notes_present=None,
            generated_at_utc="2026-04-27T00:00:00+00:00",
        )

        self.assertEqual(packet["summary"]["contractChangeCategory"], "additive-or-compatible")
        self.assertTrue(packet["summary"]["readyForCadenceReview"])
        self.assertEqual(packet["trackedSurfaces"][0]["scope"], "workstation-dtos")

    def test_build_review_packet_blocks_breaking_change_without_migration_notes(self) -> None:
        patch = """
diff --git a/src/Meridian.Contracts/Api/UiApiRoutes.cs b/src/Meridian.Contracts/Api/UiApiRoutes.cs
@@ -433 +433,0 @@ public static class UiApiRoutes
-    public const string ExecutionSessionReplay = "/api/execution/sessions/{sessionId}/replay";
"""

        packet = packet_module.build_review_packet(
            base_ref="origin/main",
            head_ref="HEAD",
            changed_files=["src/Meridian.Contracts/Api/UiApiRoutes.cs"],
            patch=patch,
            matrix_doc_path="docs/status/contract-compatibility-matrix.md",
            matrix_updated=False,
            matrix_migration_note_added=False,
            pr_migration_notes_present=False,
            generated_at_utc="2026-04-27T00:00:00+00:00",
        )

        self.assertEqual(packet["summary"]["contractChangeCategory"], "potential-breaking")
        self.assertFalse(packet["summary"]["readyForCadenceReview"])
        self.assertTrue(any(finding["severity"] == "blocking" for finding in packet["findings"]))

    def test_build_review_packet_accepts_documented_breaking_change_for_review(self) -> None:
        patch = """
diff --git a/src/Meridian.Contracts/Api/UiApiRoutes.cs b/src/Meridian.Contracts/Api/UiApiRoutes.cs
@@ -433 +433,0 @@ public static class UiApiRoutes
-    public const string ExecutionSessionReplay = "/api/execution/sessions/{sessionId}/replay";
"""

        packet = packet_module.build_review_packet(
            base_ref="origin/main",
            head_ref="HEAD",
            changed_files=[
                "src/Meridian.Contracts/Api/UiApiRoutes.cs",
                "docs/status/contract-compatibility-matrix.md",
            ],
            patch=patch,
            matrix_doc_path="docs/status/contract-compatibility-matrix.md",
            matrix_updated=True,
            matrix_migration_note_added=True,
            pr_migration_notes_present=True,
            generated_at_utc="2026-04-27T00:00:00+00:00",
        )

        self.assertTrue(packet["summary"]["readyForCadenceReview"])
        self.assertEqual(packet["trackedSurfaces"][0]["scope"], "shared-ui-routes")

    def test_build_review_packet_blocks_breaking_change_without_pr_body_check(self) -> None:
        patch = """
diff --git a/src/Meridian.Contracts/Api/UiApiRoutes.cs b/src/Meridian.Contracts/Api/UiApiRoutes.cs
@@ -433 +433,0 @@ public static class UiApiRoutes
-    public const string ExecutionSessionReplay = "/api/execution/sessions/{sessionId}/replay";
"""

        packet = packet_module.build_review_packet(
            base_ref="origin/main",
            head_ref="HEAD",
            changed_files=[
                "src/Meridian.Contracts/Api/UiApiRoutes.cs",
                "docs/status/contract-compatibility-matrix.md",
            ],
            patch=patch,
            matrix_doc_path="docs/status/contract-compatibility-matrix.md",
            matrix_updated=True,
            matrix_migration_note_added=True,
            pr_migration_notes_present=None,
            generated_at_utc="2026-04-27T00:00:00+00:00",
        )

        self.assertFalse(packet["summary"]["readyForCadenceReview"])
        self.assertTrue(any("PR body was not supplied" in finding["message"] for finding in packet["findings"]))

    def test_render_markdown_includes_review_status_and_surfaces(self) -> None:
        packet = packet_module.build_review_packet(
            base_ref="origin/main",
            head_ref="HEAD",
            changed_files=["src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs"],
            patch="",
            matrix_doc_path="docs/status/contract-compatibility-matrix.md",
            matrix_updated=False,
            matrix_migration_note_added=False,
            pr_migration_notes_present=None,
            generated_at_utc="2026-04-27T00:00:00+00:00",
        )

        markdown = packet_module.render_markdown(packet)

        self.assertIn("Ready for cadence review: true", markdown)
        self.assertIn("src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs", markdown)
        self.assertIn("workstation-endpoints", markdown)

    def test_build_review_packet_blocks_continuity_member_rename_without_migration_notes(self) -> None:
        patch = """
diff --git a/src/Meridian.Contracts/Workstation/PortfolioContinuityDtos.cs b/src/Meridian.Contracts/Workstation/PortfolioContinuityDtos.cs
@@ -22 +22 @@ public sealed record PortfolioContinuityDto(
-    decimal UnsettledCash,
+    decimal PendingCash,
"""

        packet = packet_module.build_review_packet(
            base_ref="origin/main",
            head_ref="HEAD",
            changed_files=["src/Meridian.Contracts/Workstation/PortfolioContinuityDtos.cs"],
            patch=patch,
            matrix_doc_path="docs/status/contract-compatibility-matrix.md",
            matrix_updated=False,
            matrix_migration_note_added=False,
            pr_migration_notes_present=False,
            generated_at_utc="2026-04-27T00:00:00+00:00",
        )

        self.assertEqual(packet["summary"]["contractChangeCategory"], "potential-breaking")
        self.assertFalse(packet["summary"]["readyForCadenceReview"])


if __name__ == "__main__":
    unittest.main()
