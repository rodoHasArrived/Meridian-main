"""buildctl impact: source consumers, compile ring and review lanes reached by a change.

Each case builds a small synthetic repository with its own navigation index, project references and
parity registry, so results do not depend on today's tree. One smoke check reads the real repository
to keep the linked-compile ownership honest about the conventions in use.
"""

from __future__ import annotations

import argparse
import contextlib
import importlib.util
import io
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
CLI = REPO_ROOT / "build/python/cli"
sys.path.insert(0, str(CLI))


def _load(name: str, file: str):
    spec = importlib.util.spec_from_file_location(name, CLI / file)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


impact = _load("consumer_impact_under_test", "consumer_impact.py")


def _project(*references: str) -> str:
    items = "".join(f'<ProjectReference Include="..\\{ref}\\{ref}.csproj" />' for ref in references)
    return f'<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{items}</ItemGroup></Project>\n'


NAVIGATION = {
    "subsystems": [
        {"id": "contracts", "title": "Shared contracts"},
        {"id": "domain-ledger-fsharp", "title": "Domain, Ledger, and F#"},
        {"id": "accounting-operations", "title": "Accounting operations"},
        {"id": "workstation-ui", "title": "Desktop and UI Workflows"},
    ],
    "projectIndex": [
        {"name": "Meridian.Contracts", "path": "src/Meridian.Contracts", "subsystem": "contracts"},
        {"name": "Synth.Ledger", "path": "src/Synth.Ledger", "subsystem": "domain-ledger-fsharp"},
        {"name": "Synth.Storage", "path": "src/Synth.Storage"},
        {"name": "Synth.Storage.Accounting", "path": "src/Synth.Storage.Accounting",
         "subsystem": "accounting-operations"},
        {"name": "Meridian.Wpf", "path": "src/Meridian.Wpf", "subsystem": "workstation-ui"},
        {"name": "Meridian.Ui.Dashboard", "path": "src/Meridian.Ui/dashboard", "subsystem": "workstation-ui"},
    ],
    "taskRoutes": [
        {"subsystems": ["domain-ledger-fsharp"], "recommendedSkill": "meridian-accounting"},
        {"subsystems": ["workstation-ui"], "recommendedSkill": "meridian-wpf-workstation"},
    ],
}

PARITY = {"pairs": [{"csharp_record": "SettlementInstructionDto",
                     "typescript_file": "src/Meridian.Ui/dashboard/src/types/settlement.ts",
                     "typescript_interface": "SettlementInstructionView"}]}

FILES = {
    "docs/ai/generated/repo-navigation.json": json.dumps(NAVIGATION),
    "build/config/contracts/type-parity-registry.json": json.dumps(PARITY),
    "src/Meridian.Contracts/Meridian.Contracts.csproj": _project(),
    "src/Meridian.Contracts/Settlement/SettlementInstructionDto.cs": (
        "namespace Meridian.Contracts.Settlement;\n"
        "public sealed record SettlementInstructionDto(string Account, decimal Amount);\n"
        "public enum Leg { Pay, Receive }\n"),  # under eight characters: never searched
    "src/Synth.Ledger/Synth.Ledger.csproj": _project("Meridian.Contracts"),
    "src/Synth.Ledger/SettlementPosting.cs": (
        "namespace Synth.Ledger;\npublic sealed class SettlementPosting { SettlementInstructionDto? Last; }\n"),
    "src/Synth.Ledger/AccrualJournalLine.cs": (
        "namespace Synth.Ledger;\npublic sealed record AccrualJournalLine(decimal Debit, decimal Credit);\n"),
    # No reference to Contracts: a same-named type here is a different type.
    "src/Synth.Storage/Synth.Storage.csproj": (
        '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Remove="Ledger/**/*.cs" /></ItemGroup></Project>\n'),
    "src/Synth.Storage/Legacy/SettlementInstructionDto.cs": (
        "namespace Synth.Storage.Legacy;\ninternal sealed class SettlementInstructionDto { }\n"),
    # Physically under Synth.Storage, compiled by Synth.Storage.Accounting.
    "src/Synth.Storage/Ledger/JournalStore.cs": (
        "namespace Synth.Storage.Ledger;\npublic sealed class JournalStore { AccrualJournalLine? Line; }\n"),
    "src/Synth.Storage.Accounting/Synth.Storage.Accounting.csproj": (
        '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
        '<Compile Include="../Synth.Storage/Ledger/**/*.cs" Link="Ledger/%(RecursiveDir)%(Filename)%(Extension)" />'
        '<ProjectReference Include="..\\Synth.Ledger\\Synth.Ledger.csproj" /></ItemGroup></Project>\n'),
    "src/Meridian.Wpf/Meridian.Wpf.csproj": _project("Synth.Ledger"),
    "src/Meridian.Wpf/ViewModels/SettlementViewModel.cs": (
        "namespace Meridian.Wpf;\npublic sealed class SettlementViewModel { SettlementInstructionDto? Row; }\n"),
    "src/Meridian.Ui/dashboard/src/types/settlement.ts": (
        "export interface SettlementInstructionDto { account: string; amount: number }\n"),
    "src/Meridian.Ui/dashboard/node_modules/x/index.ts": "SettlementInstructionDto\n",
    "src/Meridian.Wpf/obj/Debug/Generated.cs": "SettlementInstructionDto stale;\n",
    # Longer identifier containing the name: not a reference.
    "src/Synth.Ledger/Views.cs": "namespace Synth.Ledger;\nclass Views { int SettlementInstructionDtoCount; }\n",
}

CONTRACT = "src/Meridian.Contracts/Settlement/SettlementInstructionDto.cs"


def _git(root: Path, *arguments: str) -> str:
    return subprocess.run(["git", *arguments], cwd=root, check=True, capture_output=True, text=True).stdout


class SyntheticRepository(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="meridian impact ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        for relative, content in FILES.items():
            self.write(relative, content)

    def write(self, relative: str, content: str) -> None:
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")

    def commit_all(self) -> None:
        _git(self.root, "init", "-q", "-b", "main")
        _git(self.root, "-c", "user.email=t@example.invalid", "-c", "user.name=t", "add", "-A")
        _git(self.root, "-c", "user.email=t@example.invalid", "-c", "user.name=t", "commit", "-q", "-m", "base")

    def type_entry(self, result: dict, name: str) -> dict:
        return next(item for item in result["types"] if item["name"] == name)


class ConsumerTests(SyntheticRepository):
    def test_contract_consumers_are_grouped_by_project_with_wpf_browser_and_parity(self) -> None:
        result = impact.analyse(self.root, [CONTRACT])
        changed = result["changed"][0]
        self.assertEqual(changed["project"], "Meridian.Contracts")
        self.assertEqual(changed["declares"], ["SettlementInstructionDto"])
        self.assertEqual(result["ignoredShortNames"], ["Leg"])
        entry = self.type_entry(result, "SettlementInstructionDto")
        self.assertEqual(sorted(entry["consumers"]), ["Meridian.Ui.Dashboard", "Meridian.Wpf", "Synth.Ledger"])
        self.assertEqual(entry["consumers"]["Synth.Ledger"], ["src/Synth.Ledger/SettlementPosting.cs"])
        self.assertEqual(entry["wpf"], ["src/Meridian.Wpf/ViewModels/SettlementViewModel.cs"])
        self.assertEqual(entry["browser"], ["src/Meridian.Ui/dashboard/src/types/settlement.ts"])
        self.assertEqual(entry["parity"][0]["status"], "enforced")
        self.assertEqual(entry["parity"][0]["typescriptType"], "SettlementInstructionView")
        self.assertIn("settlement.ts SettlementInstructionView", "\n".join(impact.render(result)))
        every = [f for files in entry["consumers"].values() for f in files]
        self.assertFalse(any("node_modules" in f or "/obj/" in f for f in every))
        self.assertNotIn("src/Synth.Ledger/Views.cs", every)

    def test_same_name_in_a_project_without_a_reference_is_not_a_consumer(self) -> None:
        entry = self.type_entry(impact.analyse(self.root, [CONTRACT]), "SettlementInstructionDto")
        self.assertEqual(entry["nameOnly"], {"Synth.Storage": ["src/Synth.Storage/Legacy/SettlementInstructionDto.cs"]})
        self.assertNotIn("Synth.Storage", entry["consumers"])

    def test_compile_ring_is_the_reverse_reference_closure(self) -> None:
        ring = impact.analyse(self.root, [CONTRACT])["compileRing"]
        flat = sorted(name for names in ring.values() for name in names)
        self.assertEqual(flat, ["Meridian.Wpf", "Synth.Ledger", "Synth.Storage.Accounting"])
        self.assertEqual(ring["accounting-operations"], ["Synth.Storage.Accounting"])

    def test_linked_compile_include_owns_a_file_outside_its_directory(self) -> None:
        result = impact.analyse(self.root, ["src/Synth.Storage/Ledger/JournalStore.cs"])
        self.assertEqual(result["changed"][0]["project"], "Synth.Storage.Accounting")
        self.assertEqual(result["changed"][0]["subsystem"], "accounting-operations")
        line = self.type_entry(impact.analyse(self.root, ["src/Synth.Ledger/AccrualJournalLine.cs"]),
                               "AccrualJournalLine")
        self.assertEqual(line["consumers"], {"Synth.Storage.Accounting": ["src/Synth.Storage/Ledger/JournalStore.cs"]})
        self.assertEqual(line["nameOnly"], {})

    def test_linked_consumer_under_the_declaring_directory_is_still_a_consumer(self) -> None:
        self.write("src/Synth.Storage/Archive/AtomicArchiveWriter.cs",
                   "namespace Synth.Storage;\npublic sealed class AtomicArchiveWriter { }\n")
        self.write("src/Synth.Storage/Ledger/JournalStore.cs",
                   "namespace Synth.Storage.Ledger;\npublic sealed class JournalStore { AtomicArchiveWriter? W; }\n")
        self.write("src/Synth.Storage.Accounting/Synth.Storage.Accounting.csproj",
                   FILES["src/Synth.Storage.Accounting/Synth.Storage.Accounting.csproj"].replace(
                       "</ItemGroup>", '<ProjectReference Include="..\\Synth.Storage\\Synth.Storage.csproj" /></ItemGroup>'))
        entry = self.type_entry(impact.analyse(self.root, ["src/Synth.Storage/Archive/AtomicArchiveWriter.cs"]),
                                "AtomicArchiveWriter")
        self.assertEqual(entry["consumers"], {"Synth.Storage.Accounting": ["src/Synth.Storage/Ledger/JournalStore.cs"]})

    def test_financial_lanes_and_review_hints_are_advisory(self) -> None:
        result = impact.analyse(self.root, [CONTRACT])
        lanes = {lane["subsystem"]: lane for lane in result["lanes"]}
        self.assertTrue(lanes["contracts"]["owning"])
        self.assertEqual(lanes["domain-ledger-fsharp"]["skills"], ["meridian-accounting"])
        self.assertEqual(lanes["domain-ledger-fsharp"]["financial"], "ledger and accounting rules")
        hints = "\n".join(result["reviewHints"])
        self.assertIn("Level 2 row \"ledger and accounting rules\"", hints)
        self.assertIn("shared domain contracts", hints)
        self.assertIn("--full-wpf-build", hints)
        self.assertIn("check-contract-type-parity.py", hints)
        text = "\n".join(impact.render(result))
        self.assertIn("you set the tier", text)
        self.assertIn("not proof of safety", text)

    def test_next_commands_reuse_the_same_selection(self) -> None:
        result = impact.analyse(self.root, [CONTRACT])
        self.assertTrue(all(f"--changed-file {CONTRACT}" in command for command in result["next"]))
        self.assertTrue(any(" first-ring " in command for command in result["next"]))

    def test_broad_names_are_summarised(self) -> None:
        result = impact.analyse(self.root, [CONTRACT], broad_files=1)
        entry = self.type_entry(result, "SettlementInstructionDto")
        self.assertTrue(entry["broad"])
        text = "\n".join(impact.render(result))
        self.assertIn("Synth.Ledger: 1 file(s)", text)
        self.assertNotIn("SettlementPosting.cs", text)
        self.assertIn("SettlementPosting.cs", "\n".join(impact.render(result, verbose=True)))

    def test_non_source_change_warns_instead_of_claiming_no_impact(self) -> None:
        result = impact.analyse(self.root, ["docs/ai/generated/repo-navigation.json"])
        self.assertEqual(result["types"], [])
        self.assertTrue(any("source types only" in warning for warning in result["warnings"]))

    def test_missing_navigation_still_reports_by_directory(self) -> None:
        (self.root / "docs/ai/generated/repo-navigation.json").unlink()
        result = impact.analyse(self.root, [CONTRACT])
        self.assertEqual(result["changed"][0]["project"], "Meridian.Contracts")
        self.assertEqual(result["changed"][0]["subsystem"], "uncatalogued")
        self.assertTrue(any("regen --fix --docs-only" in warning for warning in result["warnings"]))

    def test_invalid_limits_are_rejected(self) -> None:
        with self.assertRaises(ValueError):
            impact.analyse(self.root, [CONTRACT], max_files=0)


class GitChangeTests(SyntheticRepository):
    def test_removed_type_still_named_elsewhere_is_reported_with_rule_13(self) -> None:
        self.commit_all()
        self.write(CONTRACT, "namespace Meridian.Contracts.Settlement;\n"
                             "public sealed record SettlementOrderDto(string Account, decimal Amount);\n")
        paths = impact._plan().collect_changed_paths(self.root)
        self.assertEqual(paths, [CONTRACT])
        result = impact.analyse(self.root, paths)
        removed = self.type_entry(result, "SettlementInstructionDto")
        self.assertTrue(removed["removed"])
        # The unrelated Synth.Storage class of the same name does not stand in for the removed contract.
        self.assertEqual(sorted(removed["consumers"]), ["Meridian.Ui.Dashboard", "Meridian.Wpf", "Synth.Ledger"])
        self.assertEqual(sorted(removed["nameOnly"]), ["Synth.Storage"])
        self.assertIn("Rule 13", "\n".join(result["reviewHints"]))
        text = "\n".join(impact.render(result))
        self.assertIn("Removed or renamed types", text)
        self.assertIn("a break unless updated in this change", text)

    def test_same_project_uses_of_a_removed_type_are_breaks(self) -> None:
        self.write("src/Meridian.Contracts/Settlement/Batch.cs",
                   "namespace Meridian.Contracts.Settlement;\n"
                   "public sealed record SettlementBatch(SettlementInstructionDto[] Items);\n")
        self.commit_all()
        self.write(CONTRACT, "namespace Meridian.Contracts.Settlement;\n")
        removed = self.type_entry(impact.analyse(self.root, impact._plan().collect_changed_paths(self.root)),
                                  "SettlementInstructionDto")
        self.assertEqual(removed["consumers"]["Meridian.Contracts"], ["src/Meridian.Contracts/Settlement/Batch.cs"])

    def test_removed_name_still_declared_in_the_same_project_is_not_reported_as_removed(self) -> None:
        self.write("src/Meridian.Contracts/Settlement/Moved.cs",
                   "namespace Meridian.Contracts.Settlement;\npublic sealed record SettlementInstructionDto(string A);\n")
        self.commit_all()
        self.write(CONTRACT, "namespace Meridian.Contracts.Settlement;\n")
        result = impact.analyse(self.root, impact._plan().collect_changed_paths(self.root))
        self.assertFalse(any(item["removed"] for item in result["types"]))

    def test_deleted_linked_file_keeps_the_project_that_compiled_it(self) -> None:
        self.write("src/Meridian.Wpf/ViewModels/JournalViewModel.cs",
                   "namespace Meridian.Wpf;\npublic sealed class JournalViewModel { JournalStore? Store; }\n")
        self.write("src/Meridian.Wpf/Meridian.Wpf.csproj", _project("Synth.Ledger", "Synth.Storage.Accounting"))
        self.commit_all()
        (self.root / "src/Synth.Storage/Ledger/JournalStore.cs").unlink()
        result = impact.analyse(self.root, impact._plan().collect_changed_paths(self.root))
        changed = result["changed"][0]
        self.assertFalse(changed["exists"])
        self.assertEqual(changed["project"], "Synth.Storage.Accounting")
        removed = self.type_entry(result, "JournalStore")
        self.assertTrue(removed["removed"])
        self.assertEqual(removed["consumers"], {"Meridian.Wpf": ["src/Meridian.Wpf/ViewModels/JournalViewModel.cs"]})
        self.assertEqual(removed["nameOnly"], {})

    def test_unrelated_same_named_type_edited_in_the_same_change_does_not_hide_a_removal(self) -> None:
        self.commit_all()
        self.write(CONTRACT, "namespace Meridian.Contracts.Settlement;\n")
        legacy = "src/Synth.Storage/Legacy/SettlementInstructionDto.cs"
        self.write(legacy, FILES[legacy] + "// edit\n")
        result = impact.analyse(self.root, impact._plan().collect_changed_paths(self.root))
        removed = self.type_entry(result, "SettlementInstructionDto")
        self.assertTrue(removed["removed"])
        self.assertIn("Synth.Ledger", removed["consumers"])
        self.assertIn("Meridian.Wpf", removed["consumers"])

    def test_deleting_one_linked_partial_file_is_not_a_removal(self) -> None:
        self.write("src/Synth.Storage/Ledger/JournalStore.cs",
                   "namespace Synth.Storage.Ledger;\npublic sealed partial class JournalStore { }\n")
        self.write("src/Synth.Storage/Ledger/JournalStore.More.cs",
                   "namespace Synth.Storage.Ledger;\npublic sealed partial class JournalStore { AccrualJournalLine? L; }\n")
        self.commit_all()
        (self.root / "src/Synth.Storage/Ledger/JournalStore.cs").unlink()
        result = impact.analyse(self.root, impact._plan().collect_changed_paths(self.root))
        self.assertFalse(any(item["removed"] for item in result["types"]))
        self.assertNotIn("Rule 13", "\n".join(result["reviewHints"]))

    def test_renamed_fsharp_module_keeps_its_callers(self) -> None:
        self.write("src/Synth.Ledger/Synth.Ledger.fsproj", "<Project />\n")
        self.write("src/Synth.Ledger/JournalValidation.fs",
                   "namespace Synth.Ledger\n\nmodule JournalValidation =\n    let validate x = x\n")
        self.write("src/Meridian.Wpf/ViewModels/Validate.cs",
                   "namespace Meridian.Wpf;\nclass Validate { object V = JournalValidation.validate(1); }\n")
        self.commit_all()
        self.write("src/Synth.Ledger/JournalValidation.fs",
                   "namespace Synth.Ledger\n\nmodule RenamedValidation =\n    let validate x = x\n")
        result = impact.analyse(self.root, impact._plan().collect_changed_paths(self.root))
        removed = self.type_entry(result, "JournalValidation")
        self.assertTrue(removed["removed"])
        self.assertEqual(removed["consumers"], {"Meridian.Wpf": ["src/Meridian.Wpf/ViewModels/Validate.cs"]})

    def test_partial_surviving_outside_the_change_keeps_its_owner(self) -> None:
        self.write(CONTRACT, "namespace Meridian.Contracts.Settlement;\n"
                             "public sealed partial record SettlementInstructionDto(string Account, decimal Amount);\n")
        self.write("src/Meridian.Contracts/Settlement/SettlementInstructionDto.More.cs",
                   "namespace Meridian.Contracts.Settlement;\npublic sealed partial record SettlementInstructionDto;\n")
        self.commit_all()
        (self.root / CONTRACT).unlink()
        entry = self.type_entry(impact.analyse(self.root, impact._plan().collect_changed_paths(self.root)),
                                "SettlementInstructionDto")
        self.assertFalse(entry["removed"])
        self.assertNotIn("Meridian.Contracts", entry["consumers"])
        self.assertEqual(sorted(entry["nameOnly"]), ["Synth.Storage"])
        self.assertIn("Synth.Ledger", entry["consumers"])

    def test_delegates_are_searched_when_changed_and_when_removed(self) -> None:
        callback = "src/Meridian.Contracts/Settlement/SettlementCallback.cs"
        self.write(callback, "namespace Meridian.Contracts.Settlement;\n"
                             "public delegate Task<bool> SettlementCallback(SettlementInstructionDto dto);\n")
        self.write("src/Meridian.Wpf/ViewModels/Callbacks.cs",
                   "namespace Meridian.Wpf;\nclass Callbacks { SettlementCallback? Cb; }\n")
        entry = self.type_entry(impact.analyse(self.root, [callback]), "SettlementCallback")
        self.assertEqual(entry["consumers"], {"Meridian.Wpf": ["src/Meridian.Wpf/ViewModels/Callbacks.cs"]})
        self.commit_all()
        (self.root / callback).unlink()
        removed = self.type_entry(impact.analyse(self.root, impact._plan().collect_changed_paths(self.root)),
                                  "SettlementCallback")
        self.assertTrue(removed["removed"])
        self.assertIn("Meridian.Wpf", removed["consumers"])

    def test_analysis_leaves_the_working_tree_unchanged(self) -> None:
        self.commit_all()
        self.write("src/Synth.Ledger/Unrelated.cs", "namespace Synth.Ledger; // user work in progress\n")
        self.write(CONTRACT, FILES[CONTRACT] + "// edit\n")
        before = _git(self.root, "status", "--porcelain=v1", "-uall")
        snapshot = {p: p.read_bytes() for p in self.root.rglob("*") if p.is_file() and ".git" not in p.parts}
        impact.analyse(self.root, impact._plan().collect_changed_paths(self.root))
        self.assertEqual(_git(self.root, "status", "--porcelain=v1", "-uall"), before)
        after = {p: p.read_bytes() for p in self.root.rglob("*") if p.is_file() and ".git" not in p.parts}
        self.assertEqual(after, snapshot)

    def test_unknown_base_is_a_usage_error(self) -> None:
        self.commit_all()
        with self.assertRaises(impact.ImpactError):
            impact.analyse(self.root, [CONTRACT], base="no-such-ref")


class CliTests(SyntheticRepository):
    def _run(self, *argv: str) -> tuple[int, str, str]:
        parser = argparse.ArgumentParser()
        impact.add_parser(parser.add_subparsers(dest="command"))
        args = parser.parse_args(["impact", *argv])
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = impact.cmd_impact(args, self.root)
        return code, out.getvalue(), err.getvalue()

    def test_traversal_path_is_refused(self) -> None:
        code, _, err = self._run("--file", "../outside.cs")
        self.assertEqual(code, 2)
        self.assertIn("impact:", err)

    def test_json_output_and_legacy_file_flag(self) -> None:
        self.commit_all()
        code, out, _ = self._run("--file", CONTRACT, "--json")
        self.assertEqual(code, 0)
        data = json.loads(out)
        self.assertEqual(data["paths"], [CONTRACT])
        self.assertIn("policy", data)

    def test_default_selection_is_local_changes_and_next_commands_say_so(self) -> None:
        self.commit_all()
        self.write(CONTRACT, FILES[CONTRACT] + "// edit\n")
        code, out, _ = self._run("--json")
        self.assertEqual(code, 0)
        data = json.loads(out)
        self.assertEqual(data["paths"], [CONTRACT])
        self.assertTrue(data["next"][0].endswith("first-ring --from-git --explain"))
        self.assertTrue(data["next"][2].endswith("gated-tests --base HEAD"))

    def test_base_selection_is_passed_through(self) -> None:
        self.commit_all()
        code, out, _ = self._run("--base", "main", "--json")
        self.assertEqual(code, 0)
        self.assertTrue(all("--base main" in command for command in json.loads(out)["next"]))

    def test_history_flag_keeps_the_previous_recent_commits_view(self) -> None:
        self.commit_all()
        code, out, _ = self._run("--changed-file", CONTRACT, "--history")
        self.assertEqual(code, 0)
        self.assertIn(f"Recent commits touching {CONTRACT}:", out)


class SharedSourceListTests(SyntheticRepository):
    """Two projects import one list: the first removes the files and the second compiles them."""

    def setUp(self) -> None:
        super().setUp()
        self.write("src/Meridian.Contracts/Shared.props",
                   '<Project><ItemGroup><WorkflowSource Include="$(MSBuildThisFileDirectory)Settlement/SettlementInstructionDto.cs" />'
                   '</ItemGroup></Project>\n')
        self.write("src/Meridian.Contracts/Meridian.Contracts.csproj",
                   '<Project Sdk="Microsoft.NET.Sdk"><Import Project="Shared.props" /><ItemGroup>'
                   '<Compile Remove="@(WorkflowSource)" /></ItemGroup></Project>\n')
        self.write("src/Synth.Workflows/Synth.Workflows.csproj",
                   '<Project Sdk="Microsoft.NET.Sdk"><Import Project="../Meridian.Contracts/Shared.props" /><ItemGroup>'
                   '<Compile Include="@(WorkflowSource)" Link="%(Filename)%(Extension)" /></ItemGroup></Project>\n')

    def test_file_belongs_to_the_project_that_compiles_it(self) -> None:
        linked, removed, warnings = impact.compile_overrides(self.root)
        self.assertEqual(linked[CONTRACT], "src/Synth.Workflows")
        self.assertIn(CONTRACT, removed)
        self.assertEqual(warnings, [])

    def test_deleted_file_keeps_its_owner_after_it_leaves_the_list(self) -> None:
        self.commit_all()
        (self.root / CONTRACT).unlink()
        self.write("src/Meridian.Contracts/Shared.props",
                   '<Project><ItemGroup><WorkflowSource Include="$(MSBuildThisFileDirectory)Settlement/Moved.cs" />'
                   '</ItemGroup></Project>\n')
        self.write("src/Meridian.Contracts/Settlement/Moved.cs", FILES[CONTRACT])
        result = impact.analyse(self.root, impact._plan().collect_changed_paths(self.root))
        owners = {item["path"]: item["project"] for item in result["changed"]}
        self.assertEqual(owners[CONTRACT], "Synth.Workflows")
        self.assertFalse(any(item["removed"] for item in result["types"]), "the type only moved between listed files")

    def test_undefined_list_is_a_warning_not_silent_ownership(self) -> None:
        self.write("src/Meridian.Contracts/Shared.props", "<Project />\n")
        linked, _, warnings = impact.compile_overrides(self.root)
        self.assertNotIn(CONTRACT, linked)
        self.assertTrue(any("@(WorkflowSource)" in warning for warning in warnings))


class RealRepositorySmoke(unittest.TestCase):
    def test_workflow_contracts_belong_to_their_own_assembly(self) -> None:
        linked, removed, _ = impact.compile_overrides(REPO_ROOT)
        routes = "src/Meridian.Contracts/Api/UiApiRoutes.cs"
        self.assertEqual(linked.get(routes), "src/Meridian.Contracts.Workflows")
        self.assertIn(routes, removed)
        hints = impact.analyse(REPO_ROOT, [routes])["reviewHints"]
        self.assertTrue(any("shared domain contracts" in hint for hint in hints), hints)

    def test_storage_ledger_files_belong_to_storage_accounting(self) -> None:
        linked, removed, _ = impact.compile_overrides(REPO_ROOT)
        ledger = [f for f in linked if f.startswith("src/Meridian.Storage/Ledger/")]
        if not ledger:
            self.skipTest("Meridian.Storage no longer links Ledger/ into another project")
        self.assertTrue(all(linked[f] == "src/Meridian.Storage.Accounting" for f in ledger))
        self.assertTrue(set(ledger) <= removed)


if __name__ == "__main__":
    unittest.main()
