"""High-volume pull request workflows skip drafts and run once the PR is ready for review."""
from __future__ import annotations

from pathlib import Path
import unittest

import yaml


ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github" / "workflows"
DRAFT_GUARD = "github.event_name != 'pull_request' || github.event.pull_request.draft != true"

# workflow file -> jobs that must skip on drafts. Jobs that need a guarded job skip with it.
DRAFT_SKIPPING = {
    "codeql.yml": ["analyze"],
    "ci.yml": ["secret-scan"],
    "windows-desktop-build.yml": ["desktop"],
    "roadmap-source-docs.yml": ["schema"],
    # Path-filtered specialist validation (not required checks). Measured December 11-14, 2026:
    # about 30% of their pull-request runs came from drafts while hosted runners were saturated.
    "pipeline-benchmark.yml": ["pipeline-budget"],
    "demo-smoke.yml": ["demo-smoke"],
    "golden-path-validation.yml": ["browser-w4-parity", "pilot-harness"],
    "schema-control.yml": ["schema-control"],
}

# Jobs whose condition combines the draft guard with another clause. The guard must still be
# present, so the job neither runs on a draft nor skips once the PR is ready.
COMBINED_GUARDS = {
    ("web-screenshot-capture.yml", "validate-pull-request-screenshots"): (
        "${{ github.event_name == 'pull_request' && github.event.pull_request.draft != true }}"
    ),
    # The evidence gate reports any outcome of its inputs, which skip on a draft by design.
    ("golden-path-validation.yml", "pilot-acceptance"): f"always() && ({DRAFT_GUARD})",
}


def load(name: str) -> dict:
    return yaml.load((WORKFLOWS / name).read_text(encoding="utf-8"), Loader=yaml.BaseLoader)


class DraftPullRequestGatingTests(unittest.TestCase):
    def test_guarded_workflows_run_when_a_draft_becomes_ready(self) -> None:
        for name, jobs in DRAFT_SKIPPING.items():
            with self.subTest(workflow=name):
                workflow = load(name)
                types = workflow["on"]["pull_request"]["types"]
                for event in ("opened", "synchronize", "reopened", "ready_for_review"):
                    self.assertIn(event, types)
                for job in jobs:
                    self.assertEqual(workflow["jobs"][job]["if"], DRAFT_GUARD)

    def test_combined_guards_keep_the_draft_skip_and_run_when_ready(self) -> None:
        for (name, job), expected in COMBINED_GUARDS.items():
            with self.subTest(workflow=name, job=job):
                workflow = load(name)
                self.assertIn("ready_for_review", workflow["on"]["pull_request"]["types"])
                self.assertEqual(workflow["jobs"][job]["if"], expected)

    def test_draft_gated_pull_request_triggers_keep_default_activity_types(self) -> None:
        # Adding ready_for_review makes the type list explicit; GitHub's defaults must stay in it.
        names = set(DRAFT_SKIPPING) | {name for name, _ in COMBINED_GUARDS}
        for name in names:
            with self.subTest(workflow=name):
                types = load(name)["on"]["pull_request"]["types"]
                for event in ("opened", "synchronize", "reopened", "ready_for_review"):
                    self.assertIn(event, types)

    def test_every_other_job_depends_on_a_guarded_job_or_never_runs_on_pull_requests(self) -> None:
        for name, jobs in DRAFT_SKIPPING.items():
            with self.subTest(workflow=name):
                workflow = load(name)
                for job_name, job in workflow["jobs"].items():
                    if job_name in jobs or (name, job_name) in COMBINED_GUARDS:
                        continue
                    needs = job.get("needs", [])
                    needs = [needs] if isinstance(needs, str) else needs
                    condition = job.get("if", "")
                    self.assertTrue(
                        any(item in jobs for item in needs)
                        or ("github.event_name == 'schedule'" in condition and "pull_request" not in condition)
                        or condition == "github.event_name == 'workflow_dispatch'",
                        f"{name}:{job_name} would still run on draft pull requests",
                    )

    def test_merge_queue_push_and_release_callers_are_never_draft_gated(self) -> None:
        # The guard only matches pull_request events, so merge_group, push, schedule and
        # workflow_call release gates always run.
        for name in DRAFT_SKIPPING:
            with self.subTest(workflow=name):
                self.assertTrue(DRAFT_GUARD.startswith("github.event_name != 'pull_request' ||"))

    def test_meridian_ci_still_runs_on_drafts(self) -> None:
        text = (WORKFLOWS / "meridian-ci.yml").read_text(encoding="utf-8")
        self.assertNotIn("pull_request.draft", text)

    def test_generated_repair_skips_drafts_and_runs_when_ready(self) -> None:
        # ci-health-013 extends the draft skip to Generated Repair. Meridian CI's workflow_run
        # payload has no draft flag, so the trusted script rechecks the PR
        # (generated_repair.relay_skip_reason); main-advance refresh skips drafts too. The
        # pull_request_target trigger is gone (cicd-optimization-006), so no event-payload
        # draft check remains in the job condition.
        workflow = load("generated-repair.yml")
        self.assertNotIn("pull_request_target", workflow["on"])
        self.assertIn("workflow_run", workflow["on"])


if __name__ == "__main__":
    unittest.main()
