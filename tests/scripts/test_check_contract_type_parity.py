"""Tests for the C#/TypeScript contract parity gate.

The gate exists to catch a class of drift the compiler cannot: the dashboard casts parsed JSON to
its interface, so a C# record that renames a member, changes its nullability, or turns a scalar
into a collection reaches the browser as a silently wrong shape. These tests pin the behaviours
that make the gate worth having — it fails on each of those three drifts, it fails when a registry
entry names something that no longer exists, and its known-divergence list ratchets down rather
than becoming a permanent allowance.
"""

from __future__ import annotations

import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

SCRIPT_PATH = Path(__file__).resolve().parents[2] / "build" / "scripts" / "ci" / "check-contract-type-parity.py"
SPEC = importlib.util.spec_from_file_location("check_contract_type_parity", SCRIPT_PATH)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(MODULE)

REPO_REGISTRY = (
    Path(__file__).resolve().parents[2] / "build" / "config" / "contracts" / "type-parity-registry.json"
)

CSHARP = """
namespace Meridian.Contracts.Workstation;

public sealed record SampleDto(
    string Title,
    bool IsBlocked,
    IReadOnlyList<SampleRowDto> Rows,
    SampleSelectionDto? Selection);

public sealed record OtherDto(
    string Name);
"""

TYPESCRIPT = """
export interface SampleDto {
  title: string;
  isBlocked: boolean;
  rows: SampleRowDto[];
  selection: SampleSelectionDto | null;
}

export interface OtherDto {
  name: string;
}
"""


class ContractTypeParityTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.root = Path(self._temp.name)
        (self.root / "cs").mkdir()
        (self.root / "ts").mkdir()
        self.csharp_path = self.root / "cs" / "Sample.cs"
        self.typescript_path = self.root / "ts" / "sample.ts"
        self.csharp_path.write_text(CSHARP, encoding="utf-8")
        self.typescript_path.write_text(TYPESCRIPT, encoding="utf-8")
        self.addCleanup(self._temp.cleanup)

    def pair(self, name: str) -> dict:
        return {
            "csharp_file": "cs/Sample.cs",
            "csharp_record": name,
            "typescript_file": "ts/sample.ts",
            "typescript_interface": name,
        }

    def write_registry(self, **overrides) -> Path:
        registry = {"pairs": [self.pair("SampleDto")], "known_divergences": []}
        registry.update(overrides)
        path = self.root / "registry.json"
        path.write_text(json.dumps(registry), encoding="utf-8")
        return path

    def run_gate(self, registry: Path) -> int:
        return MODULE.main(["--registry", str(registry), "--repo-root", str(self.root)])

    def test_matching_declarations_pass(self) -> None:
        self.assertEqual(0, self.run_gate(self.write_registry()))

    def test_renamed_member_fails(self) -> None:
        self.typescript_path.write_text(TYPESCRIPT.replace("title:", "heading:"), encoding="utf-8")
        self.assertEqual(1, self.run_gate(self.write_registry()))

    def test_nullability_drift_fails(self) -> None:
        # C# keeps `SampleSelectionDto?`; TypeScript drops the null union.
        self.typescript_path.write_text(
            TYPESCRIPT.replace("selection: SampleSelectionDto | null;", "selection: SampleSelectionDto;"),
            encoding="utf-8",
        )
        self.assertEqual(1, self.run_gate(self.write_registry()))

    def test_optional_marker_counts_as_nullable(self) -> None:
        # `selection?: T` is as good as `T | null` for a C# `T?`.
        self.typescript_path.write_text(
            TYPESCRIPT.replace("selection: SampleSelectionDto | null;", "selection?: SampleSelectionDto;"),
            encoding="utf-8",
        )
        self.assertEqual(0, self.run_gate(self.write_registry()))

    def test_collection_drift_fails(self) -> None:
        self.typescript_path.write_text(
            TYPESCRIPT.replace("rows: SampleRowDto[];", "rows: SampleRowDto;"), encoding="utf-8"
        )
        self.assertEqual(1, self.run_gate(self.write_registry()))

    def test_csharp_arrays_match_typescript_arrays_through_gate(self) -> None:
        self.csharp_path.write_text(
            CSHARP.replace("IReadOnlyList<SampleRowDto> Rows", "SampleRowDto[] Rows"),
            encoding="utf-8",
        )
        self.assertEqual(0, self.run_gate(self.write_registry()))

    def test_attributed_nullable_array_scalar_drift_fails_through_gate(self) -> None:
        self.csharp_path.write_text(
            CSHARP.replace(
                "IReadOnlyList<SampleRowDto> Rows",
                '[property: JsonPropertyName("rows")] SampleRowDto[]? Rows',
            ),
            encoding="utf-8",
        )
        self.typescript_path.write_text(
            TYPESCRIPT.replace("rows: SampleRowDto[];", "rows: SampleRowDto | null;"),
            encoding="utf-8",
        )
        self.assertEqual(1, self.run_gate(self.write_registry()))

    def test_missing_record_fails_rather_than_skipping(self) -> None:
        registry = self.write_registry(
            pairs=[
                {
                    "csharp_file": "cs/Sample.cs",
                    "csharp_record": "NoSuchDto",
                    "typescript_file": "ts/sample.ts",
                    "typescript_interface": "SampleDto",
                }
            ]
        )
        self.assertEqual(1, self.run_gate(registry))

    def test_empty_registry_is_rejected_not_vacuously_passed(self) -> None:
        registry = self.write_registry(pairs=[])
        self.assertEqual(2, self.run_gate(registry))

    def test_known_divergence_does_not_fail_while_it_still_diverges(self) -> None:
        # SampleDto is drifted and recorded as such; OtherDto is the enforced pair.
        self.typescript_path.write_text(TYPESCRIPT.replace("title:", "heading:"), encoding="utf-8")
        registry = self.write_registry(
            pairs=[self.pair("OtherDto")],
            known_divergences=[self.pair("SampleDto")],
        )
        self.assertEqual(0, self.run_gate(registry))

    def test_new_drift_still_fails_alongside_a_known_divergence(self) -> None:
        # Both drift: the recorded one is tolerated, the enforced one is not.
        self.typescript_path.write_text(
            TYPESCRIPT.replace("title:", "heading:").replace("name: string;", "label: string;"),
            encoding="utf-8",
        )
        registry = self.write_registry(
            pairs=[self.pair("OtherDto")],
            known_divergences=[self.pair("SampleDto")],
        )
        self.assertEqual(1, self.run_gate(registry))

    def test_repaired_divergence_must_be_promoted(self) -> None:
        # SampleDto agrees, yet is still recorded as diverging: the ratchet demands promotion so
        # the list cannot rot into a permanent allowance.
        registry = self.write_registry(
            pairs=[self.pair("OtherDto")],
            known_divergences=[self.pair("SampleDto")],
        )
        self.assertEqual(1, self.run_gate(registry))

    def test_report_retains_the_actual_findings_for_exemption_review(self) -> None:
        self.typescript_path.write_text(TYPESCRIPT.replace("title:", "heading:"), encoding="utf-8")
        registry = self.write_registry(
            pairs=[self.pair("OtherDto")],
            known_divergences=[self.pair("SampleDto")],
        )
        report = self.root / "report.json"
        self.assertEqual(
            0,
            MODULE.main([
                "--registry", str(registry), "--repo-root", str(self.root),
                "--json-output", str(report),
            ]),
        )
        findings = json.loads(report.read_text(encoding="utf-8"))["divergence_details"]["SampleDto"]
        self.assertEqual(2, len(findings))
        self.assertTrue(any("'title'" in finding for finding in findings))
        self.assertTrue(any("'heading'" in finding for finding in findings))

    def test_camel_case_matches_serializer_policy(self) -> None:
        self.assertEqual("explorerId", MODULE.camel_case("ExplorerId"))
        self.assertEqual("isBlocked", MODULE.camel_case("IsBlocked"))
        self.assertEqual("ioPath", MODULE.camel_case("IOPath"))

    def test_repository_registry_is_well_formed(self) -> None:
        registry = json.loads(REPO_REGISTRY.read_text(encoding="utf-8"))
        self.assertTrue(registry["pairs"], "the registry must enforce at least one pair")
        seen: set[tuple[str, str]] = set()
        for group in ("pairs", "known_divergences"):
            for entry in registry.get(group, []):
                for field in ("csharp_file", "csharp_record", "typescript_file", "typescript_interface"):
                    self.assertIn(field, entry)
                    self.assertTrue(str(entry[field]).strip())
                key = (group, entry["typescript_interface"])
                self.assertNotIn(key, seen, f"{entry['typescript_interface']} is listed twice in {group}")
                seen.add(key)

        enforced = {entry["typescript_interface"] for entry in registry["pairs"]}
        exempt = {entry["typescript_interface"] for entry in registry.get("known_divergences", [])}
        self.assertEqual(
            set(),
            enforced & exempt,
            "a pair cannot be both enforced and exempt",
        )

    def test_portfolio_and_run_provenance_contracts_are_enforced(self) -> None:
        registry = json.loads(REPO_REGISTRY.read_text(encoding="utf-8"))
        entries = {entry["typescript_interface"]: entry for entry in registry["pairs"]}
        required_members = {
            "PortfolioPositionSummary": (
                "accountScopeId", "entityScopeId", "sleeveScopeId", "vehicleScopeId",
            ),
            "PortfolioSummary": (
                "accountScopeId", "entityScopeId", "sleeveScopeId", "vehicleScopeId",
                "accountingBasis", "accountingPolicyId", "accountingPolicyVersion",
                "ruleId", "ruleVersion", "sourceEventId", "sourceJournalEntryId",
            ),
            "PositionDiffEntry": (
                "symbol", "baseQuantity", "targetQuantity", "basePnl", "targetPnl", "changeType",
            ),
            "RunFillSummary": ("mode",),
            "RunAttributionSummary": ("mode",),
        }
        for name, members in required_members.items():
            with self.subTest(contract=name):
                self.assertIn(name, entries, "repaired contracts must not return to exemptions")
                entry = entries[name]
                csharp = MODULE.parse_csharp_record(
                    (MODULE.REPO_ROOT / entry["csharp_file"]).read_text(encoding="utf-8"),
                    entry["csharp_record"],
                )
                typescript = MODULE.parse_typescript_interface(
                    (MODULE.REPO_ROOT / entry["typescript_file"]).read_text(encoding="utf-8"),
                    name,
                )
                self.assertIsNotNone(csharp)
                self.assertIsNotNone(typescript)
                self.assertEqual([], MODULE.compare(entry, csharp, typescript))
                for member in members:
                    with self.subTest(member=member):
                        self.assertIn(member, typescript)
                        missing_member = {key: value for key, value in typescript.items() if key != member}
                        self.assertTrue(
                            any(
                                f"'{member}' has no TypeScript declaration" in problem
                                for problem in MODULE.compare(entry, csharp, missing_member)
                            ),
                            "each required contract member must fail on drift",
                        )


class DocumentedMemberParsingTests(unittest.TestCase):
    """A documented member must be compared, not skipped.

    The parser split the interface body on ";" and dropped any chunk starting with a comment, so a
    member carrying a JSDoc block was invisible to the gate — it passed silently rather than being
    checked, which is the one failure mode a drift gate cannot afford.
    """

    def test_member_with_a_jsdoc_block_is_parsed(self):
        source = """
        export interface Sample {
          plain: string;
          /**
           * Explains the member, across
           * several lines.
           */
          documented?: string | null;
        }
        """

        members = MODULE.parse_typescript_interface(source, "Sample")

        self.assertIsNotNone(members)
        self.assertIn("documented", members)
        self.assertIn("plain", members)
        self.assertTrue(members["documented"]["nullable"])

    def test_member_documented_with_a_semicolon_in_its_jsdoc_is_parsed(self):
        # A JSDoc block is prose and may contain a semicolon. Splitting members on ";" before
        # stripping comments cut such a block in two, leaving fragments with no closing "*/" for
        # the strip to match, so the member fell out of the comparison entirely -- the silent pass
        # this gate was fixed to stop, reintroduced by punctuation.
        source = """
        export interface Sample {
          plain: string;
          /** First clause; second clause. */
          documented: string;
          /**
           * Multi-line; with a semicolon in the prose.
           */
          alsoDocumented?: number | null;
        }
        """

        members = MODULE.parse_typescript_interface(source, "Sample")

        self.assertIsNotNone(members)
        self.assertEqual({"plain", "documented", "alsoDocumented"}, set(members))
        self.assertEqual("string", members["documented"]["type"])
        self.assertTrue(members["alsoDocumented"]["nullable"])

    def test_member_with_a_leading_line_comment_is_parsed(self):
        source = """
        export interface Sample {
          // explains the member
          documented: string;
        }
        """

        members = MODULE.parse_typescript_interface(source, "Sample")

        self.assertIsNotNone(members)
        self.assertIn("documented", members)


class CsharpArrayParsingTests(unittest.TestCase):
    def test_array_brackets_and_outer_nullability_are_preserved(self) -> None:
        for type_text, nullable in (
            ("string[]", False),
            ("string[]?", True),
            ("string?[]", False),
            ("string?[]?", True),
            ("string[][]", False),
            ("string[]?[]?", True),
        ):
            for attributes in (
                "",
                '[property: JsonPropertyName("values")] ',
                '[property: JsonPropertyName("values")] [Required] ',
                '[Example(typeof(string[]), "brackets [] and )")] ',
            ):
                with self.subTest(type_text=type_text, attributes=attributes):
                    members = MODULE.parse_csharp_record(
                        f"public record Sample({attributes}{type_text} Values);", "Sample"
                    )
                    self.assertEqual(
                        {"Values": {"type": type_text, "nullable": nullable, "collection": True}},
                        members,
                    )

    def test_attributes_and_defaults_do_not_hide_neighboring_members(self) -> None:
        members = MODULE.parse_csharp_record(
            '''public record Sample(
                [property: Example(new[] { "a", "b" })] string[] Names,
                [property: Example("[]")] string?[]? Aliases = null,
                string Title = "default");''',
            "Sample",
        )
        self.assertEqual({"Names", "Aliases", "Title"}, set(members))
        self.assertTrue(members["Names"]["collection"])
        self.assertTrue(members["Aliases"]["nullable"])
        self.assertFalse(members["Title"]["collection"])




class CSharpArrayParsingTests(unittest.TestCase):
    def test_comments_do_not_hide_or_change_collection_parameters(self) -> None:
        members = MODULE.parse_csharp_record('''
            public record Sample(
                // A nullable collection, with documentation punctuation: [] ()
                IReadOnlyList<string>? Values = null,
                /* Another collection, with a default. */
                [property: Example("https://example.test/*value*/")]
                string[]? Tags = null);
        ''', "Sample")

        self.assertEqual({
            "Values": {"type": "IReadOnlyList<string>?", "nullable": True, "collection": True},
            "Tags": {"type": "string[]?", "nullable": True, "collection": True},
        }, members)

    def test_array_suffixes_and_nullability_survive_attribute_removal(self) -> None:
        for attribute in (
            "",
            '[property: JsonPropertyName("values")] ',
            '[property: Example(typeof(string[]))] [Optional] ',
            '[Description("]")] ',
            "[Example(']')] ",
            '[Example(new[] { "]", "(", "," })] ',
            r'[Description("escaped \"quote ],")] ',
            '[Description(@"verbatim ""quote ],")] ',
        ):
            for type_text, nullable in (
                ("string[]", False),
                ("string[]?", True),
                ("string?[]", False),
                ("string?[]?", True),
                ("string[][]", False),
                ("string[]?[]?", True),
            ):
                with self.subTest(attribute=attribute, type_text=type_text):
                    members = MODULE.parse_csharp_record(
                        f"public record Sample({attribute}{type_text}\n Values = null);",
                        "Sample",
                    )
                    self.assertEqual(
                        {"Values": {"type": type_text, "nullable": nullable, "collection": True}},
                        members,
                    )


class DocumentedMemberParsingTests(unittest.TestCase):
    """A documented member must be compared, not skipped.

    The parser split the interface body on ";" and dropped any chunk starting with a comment, so a
    member carrying a JSDoc block was invisible to the gate — it passed silently rather than being
    checked, which is the one failure mode a drift gate cannot afford.
    """

    def test_member_with_a_jsdoc_block_is_parsed(self):
        source = """
        export interface Sample {
          plain: string;
          /**
           * Explains the member, across
           * several lines.
           */
          documented?: string | null;
        }
        """

        members = MODULE.parse_typescript_interface(source, "Sample")

        self.assertIsNotNone(members)
        self.assertIn("documented", members)
        self.assertIn("plain", members)
        self.assertTrue(members["documented"]["nullable"])

    def test_member_documented_with_a_semicolon_in_its_jsdoc_is_parsed(self):
        # A JSDoc block is prose and may contain a semicolon. Splitting members on ";" before
        # stripping comments cut such a block in two, leaving fragments with no closing "*/" for
        # the strip to match, so the member fell out of the comparison entirely -- the silent pass
        # this gate was fixed to stop, reintroduced by punctuation.
        source = """
        export interface Sample {
          plain: string;
          /** First clause; second clause. */
          documented: string;
          /**
           * Multi-line; with a semicolon in the prose.
           */
          alsoDocumented?: number | null;
        }
        """

        members = MODULE.parse_typescript_interface(source, "Sample")

        self.assertIsNotNone(members)
        self.assertEqual({"plain", "documented", "alsoDocumented"}, set(members))
        self.assertEqual("string", members["documented"]["type"])
        self.assertTrue(members["alsoDocumented"]["nullable"])

    def test_member_with_a_leading_line_comment_is_parsed(self):
        source = """
        export interface Sample {
          // explains the member
          documented: string;
        }
        """

        members = MODULE.parse_typescript_interface(source, "Sample")

        self.assertIsNotNone(members)
        self.assertIn("documented", members)


if __name__ == "__main__":
    unittest.main()
