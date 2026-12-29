import datetime as dt
import importlib.util
import json
import tempfile
import unittest
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = REPO_ROOT / "build" / "scripts" / "ci" / "check-test-skip-register.py"
SPEC = importlib.util.spec_from_file_location("check_test_skip_register", SCRIPT_PATH)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(MODULE)

TODAY = dt.date(2026, 8, 1)

QUARANTINED_SOURCE = """using Xunit;

namespace Meridian.Tests.Example;

public sealed class ExampleTests
{
    [Fact(Skip = "Quarantined pending a product decision on the evidence-capture path.")]
    public void Disabled_Example()
    {
    }
}
"""

CONCATENATED_SOURCE = """using Xunit;

namespace Meridian.Tests.Example;

public sealed class DatabaseFactAttribute : FactAttribute
{
    public DatabaseFactAttribute()
    {
        if (!DockerAvailable)
        {
            Skip = "PostgreSQL tests are skipped because Docker is unavailable. " +
                "Start Docker to run them.";
        }
    }
}
"""


def entry(
    path: str,
    reason: str,
    test: str = "Disabled_Example",
    owner: str = "Storage",
    category: str = "quarantined",
    tracking: str = "PRD-112",
    review_by: str = "2027-01-01",
) -> dict:
    return {
        "path": path,
        "test": test,
        "reason": reason,
        "owner": owner,
        "category": category,
        "tracking": tracking,
        "review_by": review_by,
    }


class SkipRegisterFixture:
    """Minimal tests/ tree plus a register, for targeted mutation."""

    QUARANTINE_REASON = "Quarantined pending a product decision on the evidence-capture path."
    CONCATENATED_REASON = "PostgreSQL tests are skipped because Docker is unavailable. Start Docker to run them."
    QUARANTINE_PATH = "tests/Meridian.Tests/ExampleTests.cs"

    def __init__(self, root: Path) -> None:
        self.root = root
        self.tests_dir = root / "tests" / "Meridian.Tests"
        self.tests_dir.mkdir(parents=True)
        self.register_path = root / "register.json"

        (self.tests_dir / "ExampleTests.cs").write_text(QUARANTINED_SOURCE, encoding="utf-8")
        self.write_register([entry(self.QUARANTINE_PATH, self.QUARANTINE_REASON)])

    def write_register(self, entries: list[dict]) -> None:
        self.register_path.write_text(json.dumps({"skips": entries}), encoding="utf-8")

    def add_concatenated_skip(self) -> str:
        path = self.tests_dir / "DatabaseFactAttribute.cs"
        path.write_text(CONCATENATED_SOURCE, encoding="utf-8")
        return path.relative_to(self.root).as_posix()

    def sites(self) -> list:
        return MODULE.discover_skips(self.root / "tests", self.root)

    def problems(self, today: dt.date = TODAY) -> list[str]:
        entries = MODULE.load_register(self.register_path)
        return MODULE.evaluate(self.sites(), entries, today)


class DiscoverSkipsTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self._tmp.cleanup)
        self.fixture = SkipRegisterFixture(Path(self._tmp.name))

    def test_finds_attribute_skip(self):
        sites = self.fixture.sites()

        self.assertEqual(len(sites), 1)
        self.assertEqual(sites[0].reason, SkipRegisterFixture.QUARANTINE_REASON)
        self.assertEqual(sites[0].path, SkipRegisterFixture.QUARANTINE_PATH)

    def test_joins_concatenated_skip_reason(self):
        self.fixture.add_concatenated_skip()

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn(SkipRegisterFixture.CONCATENATED_REASON, reasons)

    def test_finds_interpolated_skip_reason(self):
        # An interpolated reason has no statically-known string, but the skip is just as real;
        # matching only plain literals left environment-gated skips entirely uninventoried.
        (self.fixture.tests_dir / "InterpolatedTests.cs").write_text(
            'public sealed class GatedFact : FactAttribute { public GatedFact() { Skip = $"skipped because {Variable}=true."; } }\n',
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn('$"skipped because {Variable}=true."', reasons)

    def test_finds_variable_skip_assignment_in_a_test_attribute(self):
        # DirectLendingDatabaseFactAttribute assigns a computed reason to its own Skip property.
        # There is no literal to record, but the tests it decorates really are disabled.
        (self.fixture.tests_dir / "GatedFactAttribute.cs").write_text(
            "public sealed class GatedFactAttribute : FactAttribute "
            "{ public GatedFactAttribute(string reason) { Skip = reason; } }\n",
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("reason", reasons)

    def test_finds_a_constant_skip_reason_on_an_ordinary_fact(self):
        # `[Fact(Skip = SkipReasons.Quarantine)]` disables the test just as a literal does, but
        # the file only *uses* FactAttribute rather than deriving from one. Requiring a declared
        # custom attribute for computed expressions missed every skip of this shape.
        (self.fixture.tests_dir / "ConstantSkipTests.cs").write_text(
            "public sealed class T {\n"
            "    [Fact(Skip = SkipReasons.Quarantine)]\n"
            "    public void Disabled() { }\n"
            "}\n",
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("SkipReasons.Quarantine", reasons)

    def test_finds_a_nameof_skip_reason_on_an_ordinary_fact(self):
        (self.fixture.tests_dir / "NameofSkipTests.cs").write_text(
            "public sealed class T {\n"
            "    [Theory(Skip = nameof(Disabled))]\n"
            "    public void Disabled() { }\n"
            "}\n",
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("nameof(Disabled)", reasons)

    def test_ignores_a_skip_property_on_a_non_test_attribute(self):
        # Bracket depth alone accepted `[UiOption(Skip = "cursor")]` — an ordinary attribute with
        # a string property that happens to be named Skip — and demanded a register entry for it.
        # Being inside brackets is not being inside a test attribute.
        (self.fixture.tests_dir / "OptionTests.cs").write_text(
            "public sealed class T {\n"
            '    [UiOption(Skip = "cursor")]\n'
            "    public string Value { get; set; }\n"
            "}\n",
            encoding="utf-8",
        )

        paths = {site.path for site in self.fixture.sites()}

        self.assertNotIn("tests/Meridian.Tests/OptionTests.cs", paths)

    def test_finds_a_skip_on_a_custom_fact_attribute(self):
        # Custom gated attributes in this repository are all named *Fact/*Theory, so the
        # convention is what distinguishes them from unrelated attributes.
        (self.fixture.tests_dir / "GatedUseTests.cs").write_text(
            "public sealed class T {\n"
            '    [DatabaseFact(Skip = "Requires PostgreSQL.")]\n'
            "    public void Disabled_Db() { }\n"
            "}\n",
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("Requires PostgreSQL.", reasons)

    def test_finds_a_skip_on_a_later_attribute_in_one_section(self):
        # `[Trait(...), Fact(Skip = ...)]` is one section holding two attributes. Recording only
        # the opener attributed the real skip to Trait and dropped it — a false green on a
        # genuinely disabled test.
        (self.fixture.tests_dir / "SectionTests.cs").write_text(
            "public sealed class T {\n"
            '    [Trait("Category", "Slow"), Fact(Skip = "held pending triage")]\n'
            "    public void Disabled_Section() { }\n"
            "}\n",
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("held pending triage", reasons)

    def test_ignores_a_non_test_attribute_later_in_one_section(self):
        # The mirror case: `[Fact, UiOption(Skip = "cursor")]` must not credit the option to Fact.
        (self.fixture.tests_dir / "SectionOptionTests.cs").write_text(
            "public sealed class T {\n"
            '    [Fact, UiOption(Skip = "cursor")]\n'
            "    public void Live_Test() { }\n"
            "}\n",
            encoding="utf-8",
        )

        paths = {site.path for site in self.fixture.sites()}

        self.assertNotIn("tests/Meridian.Tests/SectionOptionTests.cs", paths)

    def test_ignores_a_skip_property_on_an_ordinary_dto(self):
        # `Skip` is not reserved. Counting every assignment made the gate demand a register entry
        # for a pagination offset, so adding a test for any type with a Skip property blocked CI
        # with no test disabled anywhere.
        (self.fixture.tests_dir / "PagingTests.cs").write_text(
            "public sealed class T { void M() { var q = new SearchOptions { Skip = 10, Take = 5 }; } }\n",
            encoding="utf-8",
        )

        paths = {site.path for site in self.fixture.sites()}

        self.assertNotIn("tests/Meridian.Tests/PagingTests.cs", paths)

    def test_ignores_a_skip_example_inside_an_fsharp_block_comment(self):
        # The scan covers **/*.fs, whose comment syntax is (* ... *) and nests. Without it a
        # documentation example was inventoried as a real skipped test.
        (self.fixture.tests_dir / "DocumentedTests.fs").write_text(
            '(* Disable a case with (* nested *) [<Fact(Skip = "example reason")>] *)\n'
            "let value = 1\n",
            encoding="utf-8",
        )

        paths = {site.path for site in self.fixture.sites()}

        self.assertNotIn("tests/Meridian.Tests/DocumentedTests.fs", paths)

    def test_an_fsharp_type_variable_does_not_hide_a_later_skip(self):
        # 'T is a generic type parameter, not a character literal. Consuming to the next
        # apostrophe swallowed the real Skip below it and the gate reported full coverage
        # over an unregistered skipped test.
        (self.fixture.tests_dir / "GenericTests.fs").write_text(
            "let identity<'T> (value: 'T) : 'T = value\n"
            '[<Fact(Skip = "F# generic case pending a decision.")>]\n'
            "let ``disabled generic case`` () = ()\n",
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("F# generic case pending a decision.", reasons)

    def test_an_fsharp_character_literal_is_still_skipped_over(self):
        (self.fixture.tests_dir / "CharTests.fs").write_text(
            "let separator = ';'\n"
            "let newline = '\\n'\n"
            '[<Fact(Skip = "F# char case pending a decision.")>]\n'
            "let ``disabled char case`` () = ()\n",
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("F# char case pending a decision.", reasons)

    def test_ignores_an_fsharp_comment_inside_attribute_parentheses(self):
        # The attribute-paren tracking added for C# sections consumed `(*` as a parenthesis, so
        # the comment handler never ran and the example inside was inventoried as a real skip.
        (self.fixture.tests_dir / "AttrCommentTests.fs").write_text(
            '[<Fact((* example: Skip = "documented reason" *))>]\n'
            "let ``live case`` () = ()\n",
            encoding="utf-8",
        )

        paths = {site.path for site in self.fixture.sites()}

        self.assertNotIn("tests/Meridian.Tests/AttrCommentTests.fs", paths)

    def test_finds_an_fsharp_skip_after_a_semicolon_separator(self):
        # F# separates attributes inside `[< >]` with semicolons, not commas, so recognising only
        # commas kept the owner at Trait and omitted a real skipped fact.
        (self.fixture.tests_dir / "SemiAttrTests.fs").write_text(
            '[<Trait("Category", "Slow"); Fact(Skip = "F# section case.")>]\n'
            "let ``disabled section case`` () = ()\n",
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("F# section case.", reasons)

    def test_resolves_an_ordinary_fsharp_identifier_as_the_test(self):
        # Only ``quoted names`` resolved, so an ordinary binding keyed as <unknown> and every
        # other unknown-keyed skip in the file shared its owner and review date.
        (self.fixture.tests_dir / "PlainNameTests.fs").write_text(
            '[<Fact(Skip = "F# plain-name case.")>]\n'
            "let disabledCase () = ()\n",
            encoding="utf-8",
        )

        sites = {s.reason: s.test for s in self.fixture.sites()}

        self.assertEqual(sites.get("F# plain-name case."), "disabledCase")

    def test_finds_a_real_fsharp_skip_outside_a_block_comment(self):
        # The comment fix must not blind the scan to genuine F# skips.
        (self.fixture.tests_dir / "GatedTests.fs").write_text(
            "(* documentation *)\n"
            '[<Fact(Skip = "F# case pending a decision.")>]\n'
            "let ``disabled case`` () = ()\n",
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("F# case pending a decision.", reasons)

    def test_does_not_truncate_a_concatenation_at_an_interpolated_segment(self):
        # Recording only the leading literal would register a reason the runner never reports.
        (self.fixture.tests_dir / "MixedTests.cs").write_text(
            'public sealed class GatedFact : FactAttribute { public GatedFact() { Skip = "first part. " + $"set {Variable} to run."; } }\n',
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn('"first part. " + $"set {Variable} to run."', reasons)

    def test_reason_containing_a_semicolon_is_not_cut_short(self):
        (self.fixture.tests_dir / "SemicolonTests.cs").write_text(
            '[Fact(Skip = "blocked; pending review")]\npublic void Held() {}\n',
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("blocked; pending review", reasons)

    def test_attribute_skip_alongside_another_named_argument(self):
        (self.fixture.tests_dir / "MultiArgTests.cs").write_text(
            '[Fact(Skip = "held for review", DisplayName = "example")]\npublic void M() {}\n',
            encoding="utf-8",
        )

        reasons = {site.reason for site in self.fixture.sites()}

        self.assertIn("held for review", reasons)

    def test_ignores_a_skip_written_in_a_line_comment(self):
        # Broadening discovery to raw text would inventory documentation as a real skip and
        # fail the gate until somebody added a bogus register entry.
        (self.fixture.tests_dir / "DocumentedTests.cs").write_text(
            'public sealed class T {\n    // Example: Skip = "not a real skip";\n    void M() {}\n}\n',
            encoding="utf-8",
        )

        self.assertEqual(len(self.fixture.sites()), 1)

    def test_ignores_a_skip_written_in_a_block_comment(self):
        (self.fixture.tests_dir / "BlockDocumentedTests.cs").write_text(
            'public sealed class T {\n    /* Skip = "not a real skip"; */\n    void M() {}\n}\n',
            encoding="utf-8",
        )

        self.assertEqual(len(self.fixture.sites()), 1)

    def test_ignores_a_skip_inside_a_string_literal(self):
        # Parser and source-generator tests embed C# as fixture text.
        (self.fixture.tests_dir / "FixtureTests.cs").write_text(
            'public sealed class T {\n    const string Source = "[Fact(Skip = \\"inside a fixture\\")]";\n}\n',
            encoding="utf-8",
        )

        self.assertEqual(len(self.fixture.sites()), 1)

    def test_ignores_a_skip_inside_a_verbatim_string_literal(self):
        (self.fixture.tests_dir / "VerbatimFixtureTests.cs").write_text(
            'public sealed class T {\n    const string Source = @"Skip = ""inside a verbatim fixture"";";\n}\n',
            encoding="utf-8",
        )

        self.assertEqual(len(self.fixture.sites()), 1)

    def test_ignores_a_skip_inside_a_raw_string_literal(self):
        # A raw string holding quoted JSON let the scan resume inside the literal, so the
        # fixture text was inventoried as a real skipped test.
        (self.fixture.tests_dir / "RawFixtureTests.cs").write_text(
            'public sealed class T {\n'
            '    const string Payload = """\n'
            '        {"source":"Skip = reason","note":"not a real skip"}\n'
            '        """;\n'
            "}\n",
            encoding="utf-8",
        )

        self.assertEqual(len(self.fixture.sites()), 1)

    def test_ignores_a_skip_inside_a_multi_quote_raw_string(self):
        (self.fixture.tests_dir / "WideRawTests.cs").write_text(
            'public sealed class T {\n'
            '    const string Payload = """"\n'
            '        A raw string containing """ and Skip = "still not real";\n'
            '        """";\n'
            "}\n",
            encoding="utf-8",
        )

        self.assertEqual(len(self.fixture.sites()), 1)

    def test_does_not_match_an_identifier_ending_in_skip(self):
        (self.fixture.tests_dir / "IdentifierTests.cs").write_text(
            "public sealed class T { void M() { var shouldSkip = true; } }\n", encoding="utf-8"
        )

        self.assertEqual(len(self.fixture.sites()), 1)

    def test_ignores_build_output(self):
        obj_dir = self.fixture.tests_dir / "obj" / "Release"
        obj_dir.mkdir(parents=True)
        (obj_dir / "Generated.cs").write_text(QUARANTINED_SOURCE, encoding="utf-8")

        self.assertEqual(len(self.fixture.sites()), 1)


class NullMetadataTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self._tmp.cleanup)
        self.fixture = SkipRegisterFixture(Path(self._tmp.name))

    def test_a_null_owner_is_not_accepted_as_ownership(self):
        # str(None) is the non-empty string "None", so a null owner passed validation and the
        # gate reported the skip owned on metadata that names nobody.
        bad = entry(SkipRegisterFixture.QUARANTINE_PATH, SkipRegisterFixture.QUARANTINE_REASON)
        bad["owner"] = None
        self.fixture.write_register([bad])

        problems = self.fixture.problems()

        self.assertTrue(any("owner" in p for p in problems), msg=problems)


class EvaluateTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self._tmp.cleanup)
        self.fixture = SkipRegisterFixture(Path(self._tmp.name))

    def test_registered_skip_produces_no_problems(self):
        self.assertEqual(self.fixture.problems(), [])

    def test_unregistered_skip_fails(self):
        self.fixture.write_register([])

        problems = self.fixture.problems()

        self.assertTrue(any("not in the register" in p for p in problems), msg=problems)

    def test_stale_register_entry_fails(self):
        self.fixture.write_register(
            [
                entry(SkipRegisterFixture.QUARANTINE_PATH, SkipRegisterFixture.QUARANTINE_REASON),
                entry("tests/Meridian.Tests/Removed.cs", "A skip that no longer exists."),
            ]
        )

        problems = self.fixture.problems()

        self.assertTrue(any("matches no skip in the source" in p for p in problems), msg=problems)

    def test_changed_reason_fails_until_rereviewed(self):
        # Editing the reason in source must not silently keep the old approval.
        (self.fixture.tests_dir / "ExampleTests.cs").write_text(
            QUARANTINED_SOURCE.replace("evidence-capture path", "reporting path"), encoding="utf-8"
        )

        problems = self.fixture.problems()

        self.assertTrue(any("not in the register" in p for p in problems), msg=problems)
        self.assertTrue(any("matches no skip in the source" in p for p in problems), msg=problems)

    def test_expired_review_date_fails(self):
        self.fixture.write_register(
            [entry(SkipRegisterFixture.QUARANTINE_PATH, SkipRegisterFixture.QUARANTINE_REASON, review_by="2026-07-31")]
        )

        problems = self.fixture.problems()

        self.assertTrue(any("due for review" in p for p in problems), msg=problems)

    def test_review_date_today_is_still_within_window(self):
        self.fixture.write_register(
            [entry(SkipRegisterFixture.QUARANTINE_PATH, SkipRegisterFixture.QUARANTINE_REASON, review_by="2026-08-01")]
        )

        self.assertEqual(self.fixture.problems(), [])

    def test_missing_required_field_fails(self):
        incomplete = entry(SkipRegisterFixture.QUARANTINE_PATH, SkipRegisterFixture.QUARANTINE_REASON)
        del incomplete["owner"]
        self.fixture.write_register([incomplete])

        problems = self.fixture.problems()

        self.assertTrue(any("missing required field" in p and "owner" in p for p in problems), msg=problems)

    def test_unknown_category_fails(self):
        self.fixture.write_register(
            [entry(SkipRegisterFixture.QUARANTINE_PATH, SkipRegisterFixture.QUARANTINE_REASON, category="temporary")]
        )

        problems = self.fixture.problems()

        self.assertTrue(any("category 'temporary'" in p for p in problems), msg=problems)

    def test_malformed_review_date_fails(self):
        self.fixture.write_register(
            [entry(SkipRegisterFixture.QUARANTINE_PATH, SkipRegisterFixture.QUARANTINE_REASON, review_by="soon")]
        )

        problems = self.fixture.problems()

        self.assertTrue(any("is not an ISO date" in p for p in problems), msg=problems)

    def test_two_skips_sharing_a_reason_are_registered_independently(self):
        # Keyed on (path, reason) these were indistinguishable, so the gate had to reject the
        # ambiguity. The test identity separates them, and each now carries its own owner and
        # review date — which is the point: deleting one and reusing its reason elsewhere no
        # longer inherits the other's approval.
        second_skip = (
            f'    [Fact(Skip = "{SkipRegisterFixture.QUARANTINE_REASON}")]\n'
            "    public void Disabled_Other()\n"
            "    {\n"
            "    }\n"
        )
        (self.fixture.tests_dir / "ExampleTests.cs").write_text(
            QUARANTINED_SOURCE.replace("}\n", "}\n\n" + second_skip, 1),
            encoding="utf-8",
        )
        self.fixture.write_register(
            [
                entry(SkipRegisterFixture.QUARANTINE_PATH, SkipRegisterFixture.QUARANTINE_REASON),
                entry(
                    SkipRegisterFixture.QUARANTINE_PATH,
                    SkipRegisterFixture.QUARANTINE_REASON,
                    test="Disabled_Other",
                ),
            ]
        )

        self.assertEqual(self.fixture.problems(), [])

    def test_reusing_a_reason_for_a_different_test_needs_its_own_entry(self):
        # The transfer this key exists to prevent: the registered test is gone and a different
        # one now carries the same reason. On (path, reason) the gate saw no change at all.
        (self.fixture.tests_dir / "ExampleTests.cs").write_text(
            QUARANTINED_SOURCE.replace("Disabled_Example", "Disabled_Successor"), encoding="utf-8"
        )

        problems = self.fixture.problems()

        self.assertTrue(any("not in the register" in p for p in problems), msg=problems)
        self.assertTrue(any("matches no skip in the source" in p for p in problems), msg=problems)

    def test_evidence_carries_owner_and_category(self):
        entries = MODULE.load_register(self.fixture.register_path)

        evidence = MODULE.build_evidence(self.fixture.sites(), entries)

        self.assertEqual(evidence["skip_count"], 1)
        self.assertEqual(evidence["by_category"]["quarantined"], 1)
        self.assertEqual(evidence["skips"][0]["owner"], "Storage")

    def test_unregistered_skip_is_labelled_in_evidence(self):
        self.fixture.write_register([])
        entries = MODULE.load_register(self.fixture.register_path)

        evidence = MODULE.build_evidence(self.fixture.sites(), entries)

        self.assertEqual(evidence["by_category"]["unregistered"], 1)

    def test_quarantined_reason_filed_as_environment_gated_fails(self):
        self.fixture.write_register(
            [
                entry(
                    SkipRegisterFixture.QUARANTINE_PATH,
                    SkipRegisterFixture.QUARANTINE_REASON,
                    category="environment-gated",
                )
            ]
        )

        problems = self.fixture.problems()

        self.assertTrue(any("register it as 'quarantined'" in p for p in problems), msg=problems)


class TrackingResolutionTests(unittest.TestCase):
    """A quarantine's tracking must point at something that exists, not just be non-empty."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self._tmp.cleanup)
        self.root = Path(self._tmp.name)
        self.fixture = SkipRegisterFixture(self.root)
        roadmap = self.root / "docs" / "roadmap" / "data" / "roadmap-items.yml"
        roadmap.parent.mkdir(parents=True)
        roadmap.write_text("items:\n  - id: W9-ASSET-010\n  - id: W9-ASSET-0100\n", encoding="utf-8")
        (self.root / "docs" / "testing").mkdir(parents=True)
        (self.root / "docs" / "testing" / "quarantine.md").write_text("# Q\n", encoding="utf-8")
        self.resolver = MODULE.build_tracking_resolver(self.root)

    def problems_for(self, tracking: str) -> list[str]:
        self.fixture.write_register(
            [entry(SkipRegisterFixture.QUARANTINE_PATH, SkipRegisterFixture.QUARANTINE_REASON, tracking=tracking)]
        )
        entries = MODULE.load_register(self.fixture.register_path)
        return MODULE.evaluate(self.fixture.sites(), entries, TODAY, self.resolver)

    def test_known_roadmap_id_resolves(self):
        self.assertEqual(self.problems_for("W9-ASSET-010"), [])

    def test_github_reference_resolves(self):
        self.assertEqual(self.problems_for("#3241"), [])

    def test_existing_repository_path_resolves(self):
        self.assertEqual(self.problems_for("docs/testing/quarantine.md#tenant-admin"), [])

    def test_existing_repository_root_file_resolves(self):
        (self.root / "QUARANTINE.md").write_text("# Quarantine\n", encoding="utf-8")

        self.assertEqual(self.problems_for("QUARANTINE.md#tenant-admin"), [])

    def test_missing_repository_root_file_fails(self):
        problems = self.problems_for("MISSING.md")

        self.assertTrue(any("is not a roadmap/backlog ID" in p for p in problems), msg=problems)

    def test_untracked_placeholder_fails(self):
        problems = self.problems_for("TBD")

        self.assertTrue(any("is not a roadmap/backlog ID" in p for p in problems), msg=problems)

    def test_unknown_id_fails_even_when_it_prefixes_a_real_one(self):
        problems = self.problems_for("W9-ASSET-01")

        self.assertTrue(any("does not appear in any tracking source" in p for p in problems), msg=problems)

    def test_missing_path_fails(self):
        problems = self.problems_for("docs/testing/missing.md")

        self.assertTrue(any("does not exist in the repository" in p for p in problems), msg=problems)

    def test_parent_traversal_is_not_a_repository_path(self):
        problems = self.problems_for("../outside.md")

        self.assertTrue(any("is not a roadmap/backlog ID" in p for p in problems), msg=problems)


class RepositoryRegisterTests(unittest.TestCase):
    """The real repository's skips must all be owned, not just the synthetic fixture's."""

    def test_repository_skip_register_is_sound(self):
        entries = MODULE.load_register(MODULE.DEFAULT_REGISTER)
        sites = MODULE.discover_skips(REPO_ROOT / "tests", REPO_ROOT)

        # Use each entry's own review window rather than the wall clock so this suite does not
        # start failing on a date change; expiry itself is covered by EvaluateTests.
        problems = MODULE.evaluate(
            sites, entries, dt.date(1970, 1, 1), MODULE.build_tracking_resolver(REPO_ROOT)
        )

        self.assertEqual(problems, [])
        self.assertGreater(len(sites), 0)


if __name__ == "__main__":
    unittest.main()


class FingerprintFidelityTests(unittest.TestCase):
    """Two different reasons must never share one register key."""

    def test_escaped_backslash_is_not_reinterpreted_as_an_escape(self):
        # Chained str.replace decoded `\\` into a real backslash and then re-read it as the start
        # of the next escape, so this valid reason collapsed into "Requires C:" + newline. It then
        # shared a fingerprint with the genuinely different reason below, letting either inherit
        # the other's owner and review date.
        literal = MODULE.join_literals(r'"Requires C:\\network share"')
        newline = MODULE.join_literals(r'"Requires C:\nnetwork share"')

        self.assertEqual(literal, "Requires C:\\network share")
        self.assertEqual(newline, "Requires C:\nnetwork share")
        self.assertNotEqual(literal, newline)

    def test_known_escapes_still_decode(self):
        self.assertEqual(MODULE.join_literals(r'"line\nbreak"'), "line\nbreak")
        self.assertEqual(MODULE.join_literals(r'"tab\there"'), "tab\there")
        self.assertEqual(MODULE.join_literals(r'"say \"hi\""'), 'say "hi"')

    def test_a_semicolon_inside_a_block_comment_does_not_end_the_expression(self):
        expression = MODULE.read_expression("/* ; */ ReasonA; trailing", 0)

        self.assertIsNotNone(expression)
        self.assertEqual(MODULE.normalise_expression(expression), "/* ; */ ReasonA")

    def test_a_changed_producing_expression_changes_the_fingerprint(self):
        commented = MODULE.normalise_expression(MODULE.read_expression("/* ; */ ReasonA; x", 0))
        changed = MODULE.normalise_expression(
            MODULE.read_expression("CompletelyDifferentReason(); x", 0)
        )

        self.assertNotEqual(commented, changed)

    def test_a_semicolon_inside_a_line_comment_does_not_end_the_expression(self):
        expression = MODULE.read_expression("// ; note\nReasonB; trailing", 0)

        self.assertEqual(MODULE.normalise_expression(expression), "// ; note ReasonB")


class UnicodeEscapeTests(unittest.TestCase):
    def test_unicode_escape_does_not_collide_with_its_literal_spelling(self):
        # Dropping the backslash fingerprinted "\u0041" as "u0041" — identical to the distinct
        # literal reason "u0041", though xUnit reports "A" for the first.
        self.assertEqual(MODULE.join_literals(r'"\u0041"'), "A")
        self.assertEqual(MODULE.join_literals(r'"u0041"'), "u0041")
        self.assertNotEqual(MODULE.join_literals(r'"\u0041"'), MODULE.join_literals(r'"u0041"'))

    def test_hex_and_wide_unicode_escapes_decode(self):
        self.assertEqual(MODULE.join_literals(r'"\x41"'), "A")
        self.assertEqual(MODULE.join_literals(r'"\U00000041"'), "A")

    def test_previously_handled_escapes_are_unaffected(self):
        self.assertEqual(MODULE.join_literals(r'"line\nbreak"'), "line\nbreak")
        self.assertEqual(MODULE.join_literals(r'"Requires C:\\network share"'), "Requires C:\\network share")
        self.assertEqual(MODULE.join_literals(r'"say \"hi\""'), 'say "hi"')


class EnclosingTypeAndCodeOnlyIdentityTests(unittest.TestCase):
    def test_a_dto_assignment_beside_a_custom_fact_is_not_a_skip(self):
        # A file-wide flag inventoried this DTO assignment as a disabled test purely because the
        # file also declares a custom fact, so the gate demanded ownership for something that is
        # not a test and blocked a valid change.
        text = (
            "public sealed class WidgetFactAttribute : FactAttribute { }\n"
            "public sealed class WidgetTests\n"
            "{\n"
            '    private readonly SearchOptions _o = new() { Skip = "cursor" };\n'
            "}\n"
        )
        code = MODULE.blank_non_code(text, fsharp=False)
        position = text.index('Skip = "cursor"')

        self.assertFalse(MODULE.encloses_test_attribute(code, position))

    def test_a_skip_inside_the_custom_fact_itself_is_still_a_skip(self):
        text = (
            "public sealed class WidgetTests { }\n"
            "public sealed class WidgetFactAttribute : FactAttribute\n"
            "{\n"
            "    public WidgetFactAttribute()\n"
            "    {\n"
            '        Skip = "Docker is unavailable.";\n'
            "    }\n"
            "}\n"
        )
        code = MODULE.blank_non_code(text, fsharp=False)
        position = text.index('Skip = "Docker')

        self.assertTrue(MODULE.encloses_test_attribute(code, position))

    def test_identity_ignores_a_method_shaped_comment(self):
        text = '[Fact(Skip = "held")]\n// public void Placeholder()\npublic void RealTest() { }\n'
        code = MODULE.blank_non_code(text, fsharp=False)
        position = code.index("Skip")

        self.assertEqual(
            MODULE.resolve_test_identity(code, position, fsharp=False, in_attribute=True),
            "RealTest",
        )

    def test_blank_non_code_preserves_offsets(self):
        for fsharp, text in (
            (False, 'var a = "x"; /* c */ // d\nvar b = 1;\n'),
            (True, 'let a = "x" (* c (* nested *) *)\nlet b = 1\n'),
        ):
            with self.subTest(fsharp=fsharp):
                self.assertEqual(len(MODULE.blank_non_code(text, fsharp=fsharp)), len(text))


class VerbatimAndRawLiteralTests(unittest.TestCase):
    def test_verbatim_literals_keep_significant_whitespace(self):
        # These fell through to normalise_expression, which collapses runs of spaces, so both
        # spellings produced one register key though xUnit reports different reasons.
        wide = MODULE.literal_reason('@"A   B"')
        narrow = MODULE.literal_reason('@"A B"')

        self.assertEqual(wide, "A   B")
        self.assertEqual(narrow, "A B")
        self.assertNotEqual(wide, narrow)

    def test_verbatim_literals_decode_doubled_quotes(self):
        self.assertEqual(MODULE.literal_reason('@"say ""hi"""'), 'say "hi"')

    def test_raw_literals_keep_significant_whitespace(self):
        self.assertEqual(MODULE.literal_reason('"""A   B"""'), "A   B")

    def test_a_verbatim_literal_has_no_backslash_escapes(self):
        # @"C:\network" is a literal backslash-n, not a newline.
        self.assertEqual(MODULE.literal_reason(r'@"C:\network"'), r"C:\network")

    def test_a_non_literal_expression_is_still_not_a_literal_reason(self):
        self.assertIsNone(MODULE.literal_reason("SkipReasons.Quarantine"))


class UndecodableSourceTests(unittest.TestCase):
    def test_a_utf16_source_is_decoded_rather_than_skipped(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            path = Path(tmp) / "Utf16Tests.cs"
            path.write_bytes('[Fact(Skip = "held")]\npublic void T() { }\n'.encode("utf-16"))

            self.assertIn("Skip", MODULE.read_source(path))

    def test_an_undecodable_source_fails_the_gate_instead_of_being_ignored(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            tests_dir = Path(tmp) / "tests"
            tests_dir.mkdir()
            # Invalid UTF-8 with no BOM: previously the whole file was dropped, so any skip in it
            # needed no register entry while the gate still reported success.
            (tests_dir / "BrokenTests.cs").write_bytes(b'[Fact(Skip = "\xff\xfe held")]')

            with self.assertRaises(MODULE.GateFailure):
                MODULE.discover_skips(tests_dir, Path(tmp))


class EscapeCharacterTests(unittest.TestCase):
    def test_the_escape_character_does_not_collide_with_a_literal_e(self):
        self.assertEqual(MODULE.join_literals(r'"\e"'), "\x1b")
        self.assertEqual(MODULE.join_literals(r'"e"'), "e")
        self.assertNotEqual(MODULE.join_literals(r'"\e"'), MODULE.join_literals(r'"e"'))


def test_upcoming_reviews_warns_within_window_only():
    today = dt.date(2026, 12, 7)
    entries = [
        {"path": "a.cs", "owner": "o", "review_by": "2026-12-20"},
        {"path": "b.cs", "owner": "o", "review_by": "2027-02-01"},
        {"path": "c.cs", "owner": "o", "review_by": "2026-12-01"},
    ]
    warnings = MODULE.upcoming_reviews(entries, today)
    assert len(warnings) == 1 and warnings[0].startswith("a.cs")
