"""Dependency candidate adoption and scheduled reporting fail-closed contracts."""
from __future__ import annotations

import importlib.util
import io
import json
import os
from pathlib import Path
import shlex
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import yaml


ROOT = Path(__file__).resolve().parents[2]


def load(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / "build/scripts/ci" / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


locks = load("dependency-locks")
outcomes = load("summarize-repair-outcomes")


class LockCandidatesTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name) / "repo"
        self.root.mkdir()
        self.candidate = Path(self.temp.name) / "candidate"
        (self.candidate / "locks").mkdir(parents=True)
        subprocess.run(["git", "init", "-q"], cwd=self.root, check=True)
        for name, data in {
            "global.json": '{"sdk":{"version":"10.0.100"}}',
            "Directory.Build.props": "<Project />",
            "Meridian.sln": 'Project("{guid}") = "Example", "src/Example/Example.csproj", "{guid2}"\n',
            "src/Example/Example.csproj": "<Project />",
        }.items():
            target = self.root / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(data)
        subprocess.run(["git", "add", "."], cwd=self.root, check=True)
        self.name = "Example.packages.lock.json"
        data = b'{"version":1,"dependencies":{"net10.0":{}}}\n'
        (self.candidate / "locks" / self.name).write_bytes(data)
        self.manifest = dict(schemaVersion=1, profile="linux-portable", sourceCommit="a" * 40,
                             context=locks.PROFILES["linux-portable"], status="verified",
                             inputs=locks.restore_inputs(self.root), locks={self.name: locks.digest(data)})
        self.write_manifest()

    def write_manifest(self):
        (self.candidate / "manifest.json").write_text(json.dumps(self.manifest))

    def test_adoption_copies_only_verified_profile_and_preserves_other_contexts(self):
        unrelated = self.root / locks.LOCK_ROOT / "win-arm64" / self.name
        unrelated.parent.mkdir(parents=True)
        unrelated.write_text("preserve")
        result = locks.adopt(self.root, self.candidate)
        self.assertEqual(result["status"], "adopted")
        self.assertEqual(unrelated.read_text(), "preserve")
        self.assertEqual((self.root / locks.LOCK_ROOT / "linux-portable" / self.name).read_bytes(),
                         (self.candidate / "locks" / self.name).read_bytes())

    def test_changed_restore_inputs_refuse_before_any_write(self):
        (self.root / "global.json").write_text('{"sdk":{"version":"10.0.200"}}')
        with self.assertRaisesRegex(ValueError, "inputs differ"):
            locks.adopt(self.root, self.candidate)
        self.assertFalse((self.root / locks.LOCK_ROOT).exists())

    def test_fresh_git_checkouts_keep_every_restore_input_byte_identical(self):
        # Copy only actual restore inputs and applicable attributes, not the full
        # repository or its build outputs. No restore is needed to verify bytes.
        source = Path(self.temp.name) / "eol-source"
        source.mkdir()
        current = locks.restore_inputs(ROOT)
        attributes = {Path(".gitattributes")}
        for name in current:
            target = source / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes((ROOT / name).read_bytes())
            attributes.update(parent / ".gitattributes" for parent in Path(name).parents
                              if (ROOT / parent / ".gitattributes").is_file())
        for name in attributes:
            target = source / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes((ROOT / name).read_bytes())

        # Cover recognized families absent from the current tree and casing that
        # the input classifier accepts even on a case-sensitive filesystem.
        variants = [f"attribute-fixtures/{suffix[1:]}/Example{suffix.upper()}"
                    for suffix in sorted(locks.INPUT_SUFFIXES)]
        variants += [f"attribute-fixtures/{name}/{name.upper()}"
                     for name in sorted(locks.INPUT_NAMES)]
        for name in variants:
            target = source / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(b"first\nsecond\n")
        control = b"unrelated text\nsecond line\n"
        (source / "checkout-control.txt").write_bytes(control)
        locks.run(["git", "init", "--quiet", "--template="], source)
        locks.run(["git", "config", "core.autocrlf", "false"], source)
        locks.run(["git", "add", "."], source)
        locks.run(["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                   "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "restore-input fixture"], source)
        commit = locks.run(["git", "rev-parse", "HEAD"], source)
        expected = locks.restore_inputs(source)
        self.assertEqual({name: expected[name] for name in current}, current)

        for setting in ("false", "true"):
            with self.subTest(autocrlf=setting):
                work = Path(self.temp.name) / ("checkout-" + setting)
                locks.run(["git", "clone", "--quiet", "--no-checkout", str(source), str(work)], source)
                locks.run(["git", "config", "core.autocrlf", setting], work)
                locks.run(["git", "config", "core.eol", "lf"], work)
                locks.run(["git", "checkout", "--quiet", "--detach", commit], work)
                self.assertEqual(locks.restore_inputs(work), expected)
                for name in expected:
                    data = (work / name).read_bytes()
                    self.assertEqual(data, (source / name).read_bytes(), name)
                    self.assertNotIn(b"\r\n", data, name)
                expected_control = control.replace(b"\n", b"\r\n") if setting == "true" else control
                self.assertEqual((work / "checkout-control.txt").read_bytes(), expected_control)

    def test_published_lock_bytes_survive_git_add_and_fresh_checkouts(self):
        lf = b'{\n  "version": 1,\n  "dependencies": {"net10.0": {}}\n}\n'
        files = {
            (locks.LOCK_ROOT / "linux-portable" / self.name).as_posix(): lf,
            (locks.LOCK_ROOT / "windows-portable" / self.name).as_posix(): lf.replace(b"\n", b"\r\n"),
        }
        control = b"unrelated text\nsecond line\n"
        for add_setting in ("false", "true"):
            with self.subTest(add_autocrlf=add_setting):
                source = Path(self.temp.name) / ("lock-byte-source-" + add_setting)
                source.mkdir()
                attributes = {Path(".gitattributes")}
                for name, data in files.items():
                    target = source / name
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes(data)
                    attributes.update(parent / ".gitattributes" for parent in Path(name).parents
                                      if (ROOT / parent / ".gitattributes").is_file())
                for name in attributes:
                    target = source / name
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes((ROOT / name).read_bytes())
                (source / "checkout-control.txt").write_bytes(control)
                locks.run(["git", "init", "--quiet", "--template="], source)
                locks.run(["git", "config", "core.autocrlf", add_setting], source)
                locks.run(["git", "config", "core.safecrlf", "false"], source)
                locks.run(["git", "add", "."], source)
                locks.run(["git", "diff", "--cached", "--check"], source)
                locks.run(["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                           "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "raw lock-byte fixture"], source)
                commit = locks.run(["git", "rev-parse", "HEAD"], source)
                for name, expected in files.items():
                    # Read raw stdout: text=True would itself normalize CRLF and hide the defect.
                    blob = subprocess.check_output(["git", "show", f"{commit}:{name}"], cwd=source, timeout=30)
                    self.assertEqual(blob, expected, name)

                for checkout_setting in ("false", "true"):
                    with self.subTest(add_autocrlf=add_setting, checkout_autocrlf=checkout_setting):
                        work = Path(self.temp.name) / f"lock-byte-checkout-{add_setting}-{checkout_setting}"
                        locks.run(["git", "clone", "--quiet", "--no-checkout", str(source), str(work)], source)
                        locks.run(["git", "config", "core.autocrlf", checkout_setting], work)
                        locks.run(["git", "config", "core.eol", "lf"], work)
                        locks.run(["git", "checkout", "--quiet", "--detach", commit], work)
                        for name, expected in files.items():
                            self.assertEqual((work / name).read_bytes(), expected, name)
                        expected_control = control.replace(b"\n", b"\r\n") if checkout_setting == "true" else control
                        self.assertEqual((work / "checkout-control.txt").read_bytes(), expected_control)

    def test_lock_crlf_endings_keep_other_staged_whitespace_checks(self):
        relative = locks.LOCK_ROOT / "windows-portable" / self.name
        target = self.root / relative
        target.parent.mkdir(parents=True)
        attributes = {Path(".gitattributes")}
        attributes.update(parent / ".gitattributes" for parent in relative.parents
                          if (ROOT / parent / ".gitattributes").is_file())
        for name in attributes:
            path = self.root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes((ROOT / name).read_bytes())
        locks.run(["git", "config", "core.autocrlf", "false"], self.root)
        cases = (
            ("valid", b'{\r\n  "version": 1,\r\n  "dependencies": {}\r\n}\r\n', None),
            ("trailing-space", b'{\r\n  "version": 1, \r\n  "dependencies": {}\r\n}\r\n', "trailing whitespace"),
            ("blank-at-eof", b'{"version":1,"dependencies":{}}\r\n\r\n', "new blank line at EOF"),
            ("space-before-tab", b'{\r\n \t"version": 1,\r\n  "dependencies": {}\r\n}\r\n', "space before tab in indent"),
        )
        for name, data, diagnostic in cases:
            with self.subTest(case=name):
                target.write_bytes(data)
                locks.run(["git", "add", "."], self.root)
                result = subprocess.run(["git", "diff", "--cached", "--check"], cwd=self.root,
                                        capture_output=True, timeout=30)
                self.assertEqual(result.returncode, 0 if diagnostic is None else 2)
                if diagnostic is not None:
                    self.assertIn(diagnostic, result.stdout.decode("utf-8"))

    def test_old_crlf_candidate_inputs_are_refused_without_rewriting_the_manifest(self):
        # Model a pre-fix Windows artifact. Adoption must compare raw bytes;
        # normalizing either side would incorrectly accept this candidate.
        for name in self.manifest["inputs"]:
            path = self.root / name
            path.write_bytes(path.read_bytes().replace(b"\r\n", b"\n"))
        current = locks.restore_inputs(self.root)
        self.manifest["profile"] = "win-x64"
        self.manifest["context"] = locks.PROFILES["win-x64"]
        self.manifest["inputs"] = {
            name: locks.digest((self.root / name).read_bytes().replace(b"\n", b"\r\n"))
            for name in current
        }
        self.assertNotEqual(self.manifest["inputs"], current)
        self.write_manifest()
        original = (self.candidate / "manifest.json").read_bytes()
        with self.assertRaisesRegex(ValueError, "inputs differ"):
            locks.adopt(self.root, self.candidate)
        self.assertFalse((self.root / locks.LOCK_ROOT).exists())
        self.assertEqual((self.candidate / "manifest.json").read_bytes(), original)

    def test_untracked_restore_inputs_cannot_escape_the_fingerprint(self):
        (self.root / "src/Example/Directory.Build.props").write_text("<Project />")
        with self.assertRaisesRegex(ValueError, "Untracked restore inputs"):
            locks.adopt(self.root, self.candidate)
        self.assertFalse((self.root / locks.LOCK_ROOT).exists())

    def test_corrupted_missing_or_unexpected_candidate_bytes_are_rejected(self):
        target = self.candidate / "locks" / self.name
        original = target.read_bytes()
        target.write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "digest differs"):
            locks.adopt(self.root, self.candidate)
        target.unlink()
        with self.assertRaisesRegex(ValueError, "missing or unexpected"):
            locks.adopt(self.root, self.candidate)
        target.write_bytes(original)
        (target.parent / "extra.json").write_text("{}")
        with self.assertRaisesRegex(ValueError, "missing or unexpected"):
            locks.adopt(self.root, self.candidate)

    def test_path_traversal_or_unknown_project_is_rejected(self):
        data = (self.candidate / "locks" / self.name).read_bytes()
        (self.candidate / "locks" / self.name).unlink()
        self.manifest["locks"] = {"Other.packages.lock.json": locks.digest(data)}
        (self.candidate / "locks/Other.packages.lock.json").write_bytes(data)
        self.write_manifest()
        with self.assertRaisesRegex(ValueError, "missing solution project|Unknown project"):
            locks.adopt(self.root, self.candidate)

    def test_partial_solution_inventory_cannot_be_adopted_even_with_matching_inputs(self):
        (self.root / "src/Second").mkdir()
        (self.root / "src/Second/Second.csproj").write_text("<Project />")
        with (self.root / "Meridian.sln").open("a") as handle:
            handle.write('Project("{guid}") = "Second", "src/Second/Second.csproj", "{guid3}"\n')
        subprocess.run(["git", "add", "."], cwd=self.root, check=True)
        self.manifest["inputs"] = locks.restore_inputs(self.root)
        self.write_manifest()
        with self.assertRaisesRegex(ValueError, "missing solution project"):
            locks.adopt(self.root, self.candidate)
        self.assertFalse((self.root / locks.LOCK_ROOT).exists())

    def test_failure_manifest_cannot_be_adopted(self):
        self.manifest["status"] = "failed"
        self.write_manifest()
        with self.assertRaisesRegex(ValueError, "not a verified"):
            locks.adopt(self.root, self.candidate)

    def test_restore_modes_are_separate_and_rid_is_explicit(self):
        generate = locks.restore_command("dotnet", "win-arm64", generate=True)
        verify = locks.restore_command("dotnet", "win-arm64", generate=False)
        self.assertIn("--force-evaluate", generate)
        self.assertNotIn("--locked-mode", generate)
        self.assertIn("--locked-mode", verify)
        self.assertNotIn("--force-evaluate", verify)
        self.assertEqual(verify[-2:], ["--runtime", "win-arm64"])

    def test_wrong_native_os_is_rejected_before_clone(self):
        with patch.object(locks.platform, "system", return_value="Linux"):
            with self.assertRaisesRegex(ValueError, "requires native Windows"):
                locks.stage(self.root, "win-x64", self.root / "out", "dotnet")
        self.assertFalse((self.root / "out").exists())

    def test_existing_profile_inventory_cannot_be_silently_pruned(self):
        existing = self.root / locks.LOCK_ROOT / "linux-portable"
        existing.mkdir(parents=True)
        (existing / "Removed.packages.lock.json").write_text("retain")
        with self.assertRaisesRegex(ValueError, "inventory differs"):
            locks.adopt(self.root, self.candidate)
        self.assertEqual((existing / "Removed.packages.lock.json").read_text(), "retain")

    def test_disposable_checkout_keeps_unavailable_lfs_assets_offline_and_smudge_scoped(self):
        # A deterministic LFS smudge fixture needs no LFS installation or network.
        # Normal checkout must fail for its missing object, just like a local
        # clone of an Actions checkout that contains pointers but no LFS cache.
        calls = Path(self.temp.name) / "smudge-calls.txt"
        filter_script = Path(self.temp.name) / "lfs-filter.py"
        filter_script.write_text(
            "import os, pathlib, sys\n"
            "data = sys.stdin.buffer.read()\n"
            "if sys.argv[1] == 'smudge':\n"
            "    value = os.environ.get('GIT_LFS_SKIP_SMUDGE', '')\n"
            f"    with pathlib.Path({str(calls)!r}).open('a') as output:\n"
            "        output.write(value + '\\n')\n"
            "    if value != '1':\n"
            "        sys.stderr.write('missing LFS object in local origin\\n')\n"
            "        sys.exit(1)\n"
            "sys.stdout.buffer.write(data)\n",
            encoding="utf-8")
        command = (shlex.quote(Path(sys.executable).as_posix()) + " "
                   + shlex.quote(filter_script.as_posix()))
        environment = {
            "GIT_CONFIG_COUNT": "3",
            "GIT_CONFIG_KEY_0": "filter.restoreFixture.clean", "GIT_CONFIG_VALUE_0": command + " clean",
            "GIT_CONFIG_KEY_1": "filter.restoreFixture.smudge", "GIT_CONFIG_VALUE_1": command + " smudge",
            "GIT_CONFIG_KEY_2": "filter.restoreFixture.required", "GIT_CONFIG_VALUE_2": "true",
            "GIT_LFS_SKIP_SMUDGE": "0",
        }
        pointer = (b"version https://git-lfs.github.com/spec/v1\n"
                   b"oid sha256:" + b"a" * 64 + b"\nsize 123\n")
        (self.root / "docs").mkdir()
        (self.root / "docs/missing.png").write_bytes(pointer)
        (self.root / ".gitattributes").write_text("*.png filter=restoreFixture -text\n")
        with patch.dict(os.environ, environment):
            locks.run(["git", "add", "."], self.root)
            locks.run(["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                       "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "fixture"], self.root)
            commit = locks.run(["git", "rev-parse", "HEAD"], self.root)
            normal = Path(self.temp.name) / "normal"
            locks.run(["git", "clone", "--quiet", "--shared", "--no-checkout",
                       str(self.root), str(normal)], self.root)
            with self.assertRaisesRegex(ValueError, "missing LFS object"):
                locks.run(["git", "checkout", "--quiet", "--detach", commit], normal)

            project = self.root / "src/Example/Example.csproj"
            project.write_text("<Project><PropertyGroup><CurrentInput>true</CurrentInput></PropertyGroup></Project>")
            inputs = locks.restore_inputs(self.root)
            with locks.checkout(self.root, commit, inputs) as work:
                self.assertEqual((work / "docs/missing.png").read_bytes(), pointer)
                self.assertEqual((work / "src/Example/Example.csproj").read_bytes(), project.read_bytes())
                self.assertEqual(locks.restore_inputs(work), inputs)
                self.assertEqual(os.environ["GIT_LFS_SKIP_SMUDGE"], "0")
                with self.assertRaisesRegex(ValueError, "missing LFS object"):
                    locks.run(["git", "checkout", "--quiet", "--force", "--detach", commit], normal)
            self.assertEqual(locks.restore_inputs(self.root), inputs)
        self.assertEqual(calls.read_text().splitlines(), ["0", "1", "0"])


def archive(receipt, filename="generated-repair-result.json"):
    data = io.BytesIO()
    with zipfile.ZipFile(data, "w") as output:
        output.writestr(filename, json.dumps(receipt))
    return data.getvalue()


class OutcomeTests(unittest.TestCase):
    def setUp(self):
        self.run = dict(id=42, run_attempt=2, head_sha="a" * 40, created_at="2026-10-20T01:00:00Z",
                        path=outcomes.WORKFLOW, event="workflow_run", head_branch="main",
                        conclusion="success", jobs=[
                            {"name": "Validate and publish generated repair", "conclusion": "success"},
                            {"name": "Refresh stale open PR branches after main advances", "conclusion": "skipped"},
                        ])
        self.snapshot = {"workflow_runs": [self.run], "collection": {"runDataComplete": True, "complete": False}}
        self.receipt = dict(schema_version=1, workflow_run_id=42, run_attempt=2, outcome="noop")
        self.artifact = dict(id=7, name="generated-repair-outcome-publish-42-2", expired=False,
                             size_in_bytes=200, workflow_run=dict(id=42, head_sha="a" * 40))
        outer = self

        class API:
            def artifacts(self, run_id):
                return [outer.artifact]

            def download(self, artifact):
                return archive(outer.receipt)

        self.api = API()

    def test_workflow_success_does_not_become_repair_or_authoritative_ci_success(self):
        result = outcomes.summarize(self.snapshot, self.api)
        self.assertEqual(result["outcomeCounts"], {"noop": 1})
        self.assertIsNone(result["firstRepairedRevisionCiSuccessRate"])
        self.assertIsNone(result["latestRefreshBacklog"])
        self.assertFalse(result["collectionComplete"])
        self.assertEqual(result["missingReceipts"], [])

    def test_wrong_attempt_receipt_is_unavailable_not_reused(self):
        self.receipt["run_attempt"] = 1
        result = outcomes.summarize(self.snapshot, self.api)
        self.assertEqual(result["outcomeCounts"], {})
        self.assertEqual(len(result["missingReceipts"]), 1)

    def test_trusted_dispatch_is_counted_as_request_not_publication(self):
        self.receipt["outcome"] = "trusted-generation-requested"
        result = outcomes.summarize(self.snapshot, self.api)
        self.assertEqual(result["outcomeCounts"], {"trusted-generation-requested": 1})
        self.assertIsNone(result["firstRepairedRevisionCiSuccessRate"])

    def test_untrusted_pr_or_feature_dispatch_receipts_are_unavailable(self):
        for event in ("pull_request", "workflow_dispatch"):
            with self.subTest(event=event):
                self.run.update(event=event, head_branch="feature")
                result = outcomes.summarize(self.snapshot, self.api)
                self.assertEqual(result["outcomeCounts"], {})
                self.assertEqual(len(result["missingReceipts"]), 1)

    def test_expired_or_wrong_commit_artifact_is_unavailable(self):
        for update in ({"expired": True}, {"workflow_run": {"id": 42, "head_sha": "b" * 40}}):
            with self.subTest(update=update):
                previous = dict(self.artifact)
                self.artifact.update(update)
                result = outcomes.summarize(self.snapshot, self.api)
                self.assertEqual(result["outcomeCounts"], {})
                self.assertEqual(len(result["missingReceipts"]), 1)
                self.artifact = previous

    def test_zip_path_and_extra_members_are_rejected(self):
        with self.assertRaisesRegex(ValueError, "exact expected"):
            outcomes.decode_receipt(archive(self.receipt, "../generated-repair-result.json"), "publish", self.run)
        data = io.BytesIO()
        with zipfile.ZipFile(data, "w") as output:
            output.writestr("generated-repair-result.json", json.dumps(self.receipt))
            output.writestr("unexpected", "data")
        with self.assertRaisesRegex(ValueError, "exact expected"):
            outcomes.decode_receipt(data.getvalue(), "publish", self.run)

    def test_duplicate_attempts_cannot_inflate_counts(self):
        self.snapshot["workflow_runs"].append(self.run)
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            outcomes.summarize(self.snapshot, self.api)

    def test_latest_refresh_backlog_is_not_summed_across_scans(self):
        self.run["jobs"][0]["conclusion"] = "skipped"
        self.run["jobs"][1]["conclusion"] = "success"
        self.artifact["name"] = "generated-repair-outcome-refresh-42-2"
        self.receipt.update(outcome="refreshed", backlog=12)
        self.api.download = lambda _: archive(self.receipt, "generated-repair-refresh.json")
        result = outcomes.summarize(self.snapshot, self.api)
        self.assertEqual(result["latestRefreshBacklog"], 12)

    def test_incomplete_workflow_inventory_preserves_count_but_never_backlog_age(self):
        self.run["jobs"][0]["conclusion"] = "skipped"
        self.run["jobs"][1]["conclusion"] = "success"
        self.artifact["name"] = "generated-repair-outcome-refresh-42-2"
        self.receipt.update(outcome="refreshed", backlog=1, observed_at="2026-10-20T01:00:00Z",
                            waiting_requests=[{"pr_number": 23, "head_sha": "a" * 40, "base_sha": "b" * 40}])
        self.api.download = lambda _: archive(self.receipt, "generated-repair-refresh.json")
        self.snapshot["collection"]["runDataComplete"] = False
        result = outcomes.summarize(self.snapshot, self.api)
        self.assertEqual(result["latestRefreshBacklog"], 1)
        backlog = result["observedRefreshBacklog"]
        self.assertFalse(backlog["available"])
        self.assertIsNone(backlog["waiting"][0]["observedAgeLowerBoundSeconds"])


class MaintenanceWorkflowTests(unittest.TestCase):
    def workflow(self, name):
        return yaml.load((ROOT / ".github/workflows" / name).read_text(), Loader=yaml.BaseLoader)

    def test_python_updates_cover_every_maintained_requirements_owner(self):
        data = yaml.safe_load((ROOT / ".github/dependabot.yml").read_text())
        pip = [item for item in data["updates"] if item["package-ecosystem"] == "pip"]
        self.assertEqual(len(pip), 1)
        self.assertEqual(set(pip[0]["directories"]),
                         {"/build/scripts/ci", "/build/scripts/docs", "/tools/source_docs", "/tools/schema_control"})
        self.assertNotEqual(pip[0]["schedule"]["day"], "monday")

    def test_pinned_microsoft_families_never_get_single_package_major_updates(self):
        # ci-health-020: majors arrive one package at a time and always conflict with the
        # deliberate one-patch pin (test_central_package_versions.py). Every NuGet entry shares
        # the central Directory.Packages.props, so each one must ignore them.
        data = yaml.safe_load((ROOT / ".github/dependabot.yml").read_text())
        nuget = [item for item in data["updates"] if item["package-ecosystem"] == "nuget"]
        self.assertGreaterEqual(len(nuget), 3)
        for entry in nuget:
            ignored = {rule["dependency-name"]: rule.get("update-types") for rule in entry.get("ignore", [])}
            for family in ("Microsoft.Extensions.*", "Microsoft.AspNetCore.*"):
                with self.subTest(directory=entry["directory"], family=family):
                    self.assertEqual(ignored.get(family), ["version-update:semver-major"])

    def test_lock_candidates_require_native_profiles_and_read_only_dispatch(self):
        workflow = self.workflow("dependency-locks.yml")
        self.assertEqual(set(workflow["on"]), {"workflow_dispatch", "pull_request"})
        self.assertTrue({".gitattributes", "**/.gitattributes", "**/*.csproj", "**/*.fsproj", "**/*.targets", "**/*.props"}
                        .issubset(workflow["on"]["pull_request"]["paths"]))
        self.assertEqual(workflow["permissions"], {"contents": "read"})
        rows = workflow["jobs"]["validate"]["strategy"]["matrix"]["include"]
        self.assertEqual({row["profile"] for row in rows}, set(locks.PROFILES))
        for row in rows:
            expected = "ubuntu-latest" if row["profile"] == "linux-portable" else "windows-latest"
            self.assertEqual(row["os"], expected)

    def test_metrics_keep_incomplete_collection_red_and_do_not_claim_comparison(self):
        workflow = self.workflow("ci-metrics.yml")
        self.assertTrue(all(value == "read" for value in workflow["permissions"].values()))
        steps = workflow["jobs"]["report"]["steps"]
        collector = next(step for step in steps if step.get("id") == "collect")
        self.assertEqual(collector["continue-on-error"], "true")
        commands = "\n".join(step.get("run", "") for step in steps)
        self.assertNotIn("--comparison", commands)
        self.assertEqual(steps[-1]["if"], "always()")
        self.assertIn("--check-collection", steps[-1]["run"])
        self.assertIn("--input artifacts/ci-metrics/runs.json", steps[-1]["run"])
        self.assertIn("timedelta(seconds=1)", commands)


if __name__ == "__main__":
    unittest.main()
