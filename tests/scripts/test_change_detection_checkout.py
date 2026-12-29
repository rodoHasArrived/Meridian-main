"""Contract tests for the sparse change-detection checkouts.

Meridian CI (verify-dotnet, integration-gate), the reusable service-backed integrations
workflow and CodeQL classify a pull request from a second, full-history ``blob:none``
checkout. The detectors read only commit and tree history (``git diff --name-only``), so the
checkout materializes just the detector scripts instead of lazily downloading every blob of
the head tree a second time. These tests keep the sparse file list complete: a detector that
starts loading another repository file must also add it to every sparse list.
"""

from __future__ import annotations

import ast
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
CI_SCRIPTS = "build/scripts/ci"
DOTNET_DETECTOR = f"{CI_SCRIPTS}/detect-dotnet-changes.py"
CODEQL_DETECTOR = f"{CI_SCRIPTS}/detect-codeql-languages.py"
STEP = "Check out PR history for change detection"

# (workflow, job) -> the exact scripts its detection checkout must materialize.
EXPECTED = {
    (".github/workflows/meridian-ci.yml", "verify-dotnet"): [DOTNET_DETECTOR],
    (".github/workflows/meridian-ci.yml", "integration-gate"): [DOTNET_DETECTOR],
    (".github/workflows/service-backed-integrations.yml", "integration-evidence"): [DOTNET_DETECTOR],
    (".github/workflows/codeql.yml", "analyze"): [CODEQL_DETECTOR, DOTNET_DETECTOR],
}


def _checkout_step(workflow: str, job: str) -> dict:
    data = yaml.load((ROOT / workflow).read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
    jobs = data["jobs"]
    if job not in jobs:
        # Reusable workflows name their single job differently; find the one with the step.
        matches = [j for j in jobs.values() if any(s.get("name") == STEP for s in j.get("steps", []))]
        if len(matches) != 1:
            raise AssertionError(f"{workflow}: expected one job with {STEP!r}, found {len(matches)}")
        return next(s for s in matches[0]["steps"] if s.get("name") == STEP)
    return next(s for s in jobs[job]["steps"] if s.get("name") == STEP)


def _sparse_paths(step: dict) -> list[str]:
    return [line.strip() for line in step["with"]["sparse-checkout"].splitlines() if line.strip()]


def _repository_files_loaded_by(script: str) -> set[str]:
    """Repository files a detector loads: sibling ``*.py`` literals and non-stdlib imports."""
    tree = ast.parse((ROOT / script).read_text(encoding="utf-8"))
    loaded: set[str] = set()
    for node in ast.walk(tree):
        if isinstance(node, ast.Constant) and isinstance(node.value, str) and node.value.endswith(".py"):
            loaded.add(f"{CI_SCRIPTS}/{node.value}")
        elif isinstance(node, ast.Import):
            loaded.update(alias.name.split(".")[0] for alias in node.names)
        elif isinstance(node, ast.ImportFrom) and node.module and node.level == 0:
            loaded.add(node.module.split(".")[0])
    stdlib = set(sys.stdlib_module_names) | {"__future__"}
    return {name for name in loaded if name not in stdlib}


class ChangeDetectionCheckoutTests(unittest.TestCase):
    def test_every_detection_checkout_is_sparse_and_keeps_history(self) -> None:
        for (workflow, job), scripts in EXPECTED.items():
            with self.subTest(workflow=workflow, job=job):
                step = _checkout_step(workflow, job)
                options = step["with"]
                self.assertEqual(options["persist-credentials"], "false")
                self.assertEqual(options["ref"], "${{ github.sha }}")
                # Full history and trees are what the base...head diff needs.
                self.assertEqual(options["fetch-depth"], "0")
                self.assertEqual(options["filter"], "blob:none")
                self.assertEqual(options["sparse-checkout-cone-mode"], "false")
                self.assertEqual(sorted(_sparse_paths(step)), sorted(scripts))

    def test_sparse_lists_cover_every_file_a_detector_loads(self) -> None:
        for (workflow, job), scripts in EXPECTED.items():
            for script in scripts:
                with self.subTest(workflow=workflow, job=job, script=script):
                    self.assertTrue((ROOT / script).is_file())
                    missing = _repository_files_loaded_by(script) - set(scripts)
                    self.assertEqual(missing, set(), f"{script} loads files the sparse checkout omits")

    @unittest.skipUnless(shutil.which("git"), "git is required")
    def test_detectors_classify_from_a_sparse_partial_clone(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
            origin = Path(temp) / "origin"
            origin.mkdir()

            def git(cwd: Path, *args: str) -> str:
                return subprocess.run(["git", *args], cwd=cwd, check=True, capture_output=True,
                                      text=True).stdout.strip()

            git(origin, "init", "-q", "-b", "main")
            git(origin, "config", "user.email", "ci@example.invalid")
            git(origin, "config", "user.name", "ci")
            git(origin, "config", "uploadpack.allowFilter", "true")
            for script in (DOTNET_DETECTOR, CODEQL_DETECTOR):
                target = origin / script
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(ROOT / script, target)
            (origin / "src").mkdir()
            (origin / "src" / "Ledger.cs").write_text("class Ledger {}\n", encoding="utf-8")
            git(origin, "add", "-A")
            git(origin, "commit", "-q", "-m", "base")
            base = git(origin, "rev-parse", "HEAD")
            (origin / "docs").mkdir()
            (origin / "docs" / "guide.md").write_text("# Guide\n", encoding="utf-8")
            git(origin, "add", "-A")
            git(origin, "commit", "-q", "-m", "docs only")
            docs_head = git(origin, "rev-parse", "HEAD")
            (origin / "src" / "Ledger.cs").write_text("class Ledger { }\n", encoding="utf-8")
            git(origin, "commit", "-q", "-am", "source")
            source_head = git(origin, "rev-parse", "HEAD")

            # Mirror actions/checkout: sparse (non-cone) list, blob:none fetch, then checkout.
            clone = Path(temp) / "clone"
            clone.mkdir()
            git(clone, "init", "-q")
            git(clone, "remote", "add", "origin", origin.as_uri())
            git(clone, "sparse-checkout", "set", "--no-cone", CODEQL_DETECTOR, DOTNET_DETECTOR)
            git(clone, "fetch", "-q", "--filter=blob:none", "origin", "+refs/heads/main:refs/remotes/origin/main")
            git(clone, "checkout", "-q", "--force", source_head)
            materialized = sorted(line[2:] for line in git(clone, "ls-files", "-t").splitlines()
                                  if line.startswith("H "))
            self.assertEqual(materialized, sorted((CODEQL_DETECTOR, DOTNET_DETECTOR)))
            # Blobs outside the sparse list stay unfetched; the diff below must not need them.
            git(clone, "config", "remote.origin.url", (Path(temp) / "unreachable").as_uri())

            def decide(script: str, head: str, *extra: str) -> str:
                output = Path(temp) / "decision"
                output.unlink(missing_ok=True)
                subprocess.run([sys.executable, "-I", script, "--base", base, "--head", head,
                                *extra, "--github-output", str(output)],
                               cwd=clone, check=True, capture_output=True, text=True)
                return output.read_text(encoding="utf-8").strip()

            self.assertEqual(decide(DOTNET_DETECTOR, docs_head), "dotnet=false")
            self.assertEqual(decide(DOTNET_DETECTOR, source_head), "dotnet=true")
            self.assertEqual(decide(CODEQL_DETECTOR, docs_head, "--language", "csharp"), "analyze=false")
            self.assertEqual(decide(CODEQL_DETECTOR, source_head, "--language", "csharp"), "analyze=true")


if __name__ == "__main__":
    unittest.main()
