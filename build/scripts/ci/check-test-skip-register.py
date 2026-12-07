#!/usr/bin/env python3
"""Fail-closed inventory of every skipped .NET test under an owned lane.

Scope: the C# and F# test projects under ``tests/``. Python suites under ``tests/scripts`` are
**not** covered — the script runner reports its own skipped count, and those skips carry no owner,
tracking reference, or review date through this register. Extending the inventory to them is
tracked with ``PRD-112``; until then a green run here means "every .NET skip is owned", not
"nothing is silently disabled".

A skipped test reports the same green as a passing one. Left unregistered, skips accumulate
silently: a test quarantined "temporarily" during a refactor keeps the suite green for years
while the behaviour it covered goes unverified, and an environment-gated test that should run
in CI looks identical to one that legitimately cannot.

This gate makes every skip an explicit, owned, expiring decision:

- every ``Skip = "..."`` in a test project must have a matching register entry naming an
  owner, a category, tracking, and a review-by date;
- ``tracking`` must resolve: a roadmap/backlog ID present in ``roadmap-items.yml`` or the
  implementation TODO list, a GitHub ``#NNN`` reference, or an existing repository path;
- a reason that starts with ``Quarantined`` must be registered in the ``quarantined`` category;
- register entries whose ``review_by`` has passed fail the gate, so a quarantine cannot
  outlive its review without somebody re-deciding;
- register entries that match no skip in the source fail, so the register cannot rot after
  a test is re-enabled or deleted;
- the register stores the exact skip reason, so editing the reason forces re-review.

Categories:

- ``environment-gated`` — the test cannot run in this environment (no Docker, no Windows
  DPAPI). It is expected to run in the lane that does provide the dependency.
- ``quarantined`` — the test is disabled pending a product or design decision. This is a
  coverage gap and must carry a review date.

Run with ``--summary`` for a compact report, ``--json-output`` to attach machine-readable
skip evidence to a CI run.
"""

from __future__ import annotations

import argparse
import datetime as _dt
import json
import re
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
DEFAULT_REGISTER = REPO_ROOT / "build" / "config" / "testing" / "test-skip-register.json"
DEFAULT_TESTS_DIR = REPO_ROOT / "tests"

VALID_CATEGORIES = {"environment-gated", "quarantined"}
REQUIRED_FIELDS = ("path", "test", "reason", "owner", "category", "tracking", "review_by")

# A non-empty `tracking` string was all the gate required, so "TBD" or "see chat" satisfied it and
# a quarantine could carry an ID that resolves to nothing. Tracking must now be one of:
#   - a roadmap/backlog ID (e.g. W9-ASSET-010, PRD-016) that appears in a tracking source below;
#   - a GitHub issue or pull request reference such as #1234;
#   - a repository-relative path (optionally with a #anchor) that exists.
TRACKING_ID = re.compile(r"^[A-Z][A-Z0-9]*(?:-[A-Z0-9]+)+$")
TRACKING_ISSUE = re.compile(r"^#[1-9][0-9]*$")
TRACKING_SOURCES = (
    Path("docs") / "roadmap" / "data" / "roadmap-items.yml",
    Path("docs") / "product" / "implementation-todo-list.md",
)
# A reason that says "Quarantined" is a quarantine whatever category the entry claims; filing it
# as environment-gated would hide a coverage gap among skips that are expected to run elsewhere.
QUARANTINE_REASON_PREFIX = re.compile(r"^\s*Quarantined\b", re.IGNORECASE)

# Every `Skip = <expression>` in a test project, in any of the forms xUnit accepts:
#     [Fact(Skip = "plain literal")]
#     Skip = "first part " + "second part";        (compile-time concatenation)
#     Skip = $"...{DisableDockerVariable}=true.";  (interpolated)
#     Skip = reason;                               (variable or method result)
# Matching only plain literals silently ignored the interpolated and variable forms, so
# environment-gated skips built from a variable were never inventoried and the gate reported
# every skip owned while unowned conditional skips ran in CI.
SKIP_KEYWORD = re.compile(r"\bSkip\s*=\s*")
IDENTIFIER_CHAR = re.compile(r"[A-Za-z0-9_]")

# `Skip` is not a reserved word, so an ordinary DTO assignment such as
# `new SearchOptions { Skip = 10 }` reads identically to an xUnit skip. Treating those as skips
# made the required workflow lane demand a register entry for a pagination offset, so adding a
# test for any type with a `Skip` property could block CI with no test disabled anywhere.
# xUnit's Skip is a string, which separates the two: an expression that yields a string is a
# candidate, a numeric/boolean/null literal never is.
NON_STRING_LITERAL = re.compile(r"^\s*(?:[-+]?[0-9][\w.]*|true|false|null|None)\s*$")
BARE_IDENTIFIER = re.compile(r"^\s*[A-Za-z_][\w.]*\s*$")
# `Skip = reason;` inside a class deriving from FactAttribute/TheoryAttribute is a real skip with
# no statically-known string. Accepting the bare-identifier form only in files that declare such a
# type keeps DirectLendingDatabaseFactAttribute inventoried without re-admitting DTO assignments.
XUNIT_ATTRIBUTE_BASE = re.compile(
    r"(?::\s*|inherit\s+)(?:Xunit\.)?(?:Fact|Theory)(?:Attribute)?\b"
)
# `[<Fact(...)>]` in F# and `[Fact(...)]`/`[Theory(...)]`/`[DatabaseFact(...)]` in C#. Any
# attribute whose name ends in Fact or Theory is an xUnit test attribute by convention, which is
# how every custom gated attribute in this repository is named.
ATTRIBUTE_OPENER = re.compile(r"\[\s*<?\s*(?P<name>[A-Za-z_][\w.]*)")
XUNIT_TEST_ATTRIBUTE = re.compile(r"^(?:\w*\.)?\w*(?:Fact|Theory)(?:Attribute)?$")
ATTRIBUTE_NAME_AFTER_COMMA = re.compile(r"[,;]\s*(?P<name>[A-Za-z_][\w.]*)")
STRING_LITERAL = re.compile(r'"((?:[^"\\]|\\.)*)"')
# `@"A   B"` and `"""A   B"""` are pure literals too, but they carry no backslash escapes and
# their whitespace is significant. They previously fell through to normalise_expression, which
# collapses runs of spaces — so `@"A   B"` and `@"A B"` produced one register key even though
# xUnit reports different reasons, letting the actual skip text change without re-review.
VERBATIM_LITERAL = re.compile(r'^\s*@"(?P<body>(?:[^"]|"")*)"\s*$')
RAW_LITERAL = re.compile(r'^\s*(?P<fence>"{3,})(?P<body>.*?)(?P=fence)\s*$', re.DOTALL)
PURE_LITERAL_EXPRESSION = re.compile(
    r"""^ \s* " (?: [^"\\] | \\. )* "
        (?: \s* \+ \s* " (?: [^"\\] | \\. )* " )* \s* $
    """,
    re.VERBOSE,
)
WHITESPACE_RUN = re.compile(r"\s+")


class GateFailure(Exception):
    """Raised for gate-level failures that should exit 1 with a clear message."""


class SkipSite:
    def __init__(self, path: str, line: int, reason: str, test: str) -> None:
        self.path = path
        self.line = line
        self.reason = reason
        self.test = test

    @property
    def key(self) -> tuple[str, str, str]:
        # Keyed by the test as well as the file and reason. On (path, reason) alone, deleting one
        # skipped test and giving a different test in the same file the same reason left the key
        # unchanged: no stale entry, no unregistered skip, and the owner and review date silently
        # transferred to coverage nobody had reviewed.
        return (self.path, self.test, self.reason)

    def as_dict(self) -> dict[str, object]:
        return {"path": self.path, "test": self.test, "line": self.line, "reason": self.reason}


# Only the escapes that plausibly appear in a skip reason. An unknown escape decodes to the
# character itself, which matches how these reasons are written in practice.
ESCAPES = {
    "n": "\n", "t": "\t", "r": "\r", "0": "\0", "a": "\a", "b": "\b", "f": "\f", "v": "\v",
    # C# 13's ESC escape. Without it the fallback dropped the backslash, so `"\e"` fingerprinted
    # as the string "e" — identical to the distinct reason `"e"`.
    "e": "\x1b",
    '"': '"', "'": "'", "\\": "\\",
}
# C# and F# numeric escapes, keyed by marker to the number of hex digits they consume.
HEX_ESCAPES = {"u": 4, "U": 8, "x": 4}


def join_literals(literal_text: str) -> str:
    """Concatenate a C# string-literal expression into the single string it produces."""
    parts = STRING_LITERAL.findall(literal_text)
    joined = "".join(parts)
    # Decode in a single left-to-right pass. Chained str.replace calls decoded an escaped
    # backslash into a real one and then re-read it as the start of the *next* escape, so the
    # valid reason "Requires C:\\network share" became "Requires C:" + newline + "etwork share"
    # and collided with the genuinely different "Requires C:\nnetwork share" — two reasons
    # sharing one fingerprint means either can silently inherit the other's owner and review
    # date, which is the whole thing this register exists to prevent.
    out: list[str] = []
    i = 0
    length = len(joined)
    while i < length:
        ch = joined[i]
        if ch == "\\" and i + 1 < length:
            marker = joined[i + 1]
            # `\u0041` is the letter A. Dropping the backslash fingerprinted it as "u0041",
            # which is exactly the distinct literal reason "u0041" — one more way for two
            # different reasons to share a key and inherit each other's owner and review date.
            if marker in HEX_ESCAPES:
                digits = HEX_ESCAPES[marker]
                body = joined[i + 2 : i + 2 + digits]
                # \x takes 1-4 digits; \u and \U are fixed width.
                if marker == "x":
                    body = body[: len(body) - len(body.lstrip("0123456789abcdefABCDEF"))] or ""
                if len(body) == digits or (marker == "x" and body):
                    try:
                        out.append(chr(int(body, 16)))
                        i += 2 + len(body)
                        continue
                    except (ValueError, OverflowError):
                        pass
            out.append(ESCAPES.get(marker, marker))
            i += 2
            continue
        out.append(ch)
        i += 1
    return "".join(out)


def _is_char_literal(text: str, index: int) -> bool:
    """Return whether the apostrophe at *index* opens an F# character literal.

    A char literal is 'c', '\\n', or '\\u0041' — always a closing apostrophe within a few
    characters. A type variable ('T, 'TResult) or a primed identifier (value') has none.
    """
    rest = text[index + 1 : index + 12]
    if rest.startswith("\\"):
        return "'" in rest[1:]
    return len(rest) >= 2 and rest[1] == "'"


def find_skip_positions(text: str, fsharp: bool = False) -> list[tuple[int, bool]]:
    """Return offsets just past each `Skip =` that appears in real code.

    Broadening discovery to every textual occurrence would inventory documentation such as
    `// Example: Skip = "reason";` and fixture strings used by parser tests as though they were
    real skipped tests, failing the gate until somebody added a bogus register entry. This walks
    the source instead, stepping over comments and string literals so only assignments in code
    are reported.

    *fsharp* enables F#'s nesting `(* ... *)` block comments. The scan covers `**/*.fs`, so
    without this a documentation block containing an example `Skip = "reason"` was inventoried
    as a real skipped test and failed the required workflow lane.
    """
    positions: list[tuple[int, bool]] = []
    # One frame per open attribute section, holding the attribute that currently owns arguments
    # and that attribute's paren depth. Recording only the section opener was wrong in both
    # directions: `[Trait(...), Fact(Skip = "x")]` attributed the real skip to Trait and dropped
    # it — a false green — while `[Fact, UiOption(Skip = "cursor")]` attributed an unrelated
    # option to Fact. A C# attribute section holds several attributes separated by commas at
    # paren depth zero, so the owner has to advance across them.
    sections: list[dict] = []
    i = 0
    length = len(text)
    while i < length:
        ch = text[i]
        if fsharp and ch == "(" and i + 1 < length and text[i + 1] == "*":
            # Checked before the attribute-paren branches below: those consumed `(*` as an
            # opening parenthesis, so a comment inside `[<Fact((* Skip = "x" *))>]` was never
            # skipped and the example inside it was inventoried as a real disabled test.
            # `(*)` is F#'s multiplication operator used as a function, not a comment opener.
            if i + 2 < length and text[i + 2] == ")":
                i += 3
                continue
            nesting = 1
            i += 2
            while i < length and nesting > 0:
                if text.startswith("(*", i):
                    nesting += 1
                    i += 2
                    continue
                if text.startswith("*)", i):
                    nesting -= 1
                    i += 2
                    continue
                i += 1
            continue
        if ch == "[":
            opener = ATTRIBUTE_OPENER.match(text, i)
            sections.append({"name": opener.group("name") if opener else "", "parens": 0})
            i += 1
            continue
        if ch == "]":
            if sections:
                sections.pop()
            i += 1
            continue
        if sections and ch == "(":
            sections[-1]["parens"] += 1
            i += 1
            continue
        if sections and ch == ")":
            sections[-1]["parens"] = max(0, sections[-1]["parens"] - 1)
            i += 1
            continue
        if sections and ch in ",;" and sections[-1]["parens"] == 0:
            # A comma (C#) or semicolon (F#) at paren depth zero ends one attribute and begins
            # the next. Recognising only commas left `[<Trait(...); Fact(Skip = "held")>]` keyed
            # to Trait, so a real F# skip was omitted and the ownership gate stayed green.
            following = ATTRIBUTE_NAME_AFTER_COMMA.match(text, i)
            sections[-1]["name"] = following.group("name") if following else ""
            i += 1
            continue
        if ch == '"':
            # A C# raw string literal opens with three or more quotes and closes with the same
            # count. Treating its quotes as ordinary boundaries let the scan resume inside the
            # literal, so a fixture holding quoted JSON such as {"source":"Skip = reason"} was
            # inventoried as a real skipped test and failed the gate.
            fence = 0
            while i + fence < length and text[i + fence] == '"':
                fence += 1
            if fence >= 3:
                closing = '"' * fence
                end = text.find(closing, i + fence)
                i = length if end == -1 else end + fence
                continue

            verbatim = i > 0 and text[i - 1] == "@"
            i += 1
            while i < length:
                if verbatim:
                    if text[i] == '"':
                        if i + 1 < length and text[i + 1] == '"':
                            i += 2
                            continue
                        break
                else:
                    if text[i] == "\\":
                        i += 2
                        continue
                    if text[i] == '"':
                        break
                i += 1
            i += 1
            continue
        if ch == "'":
            # In F# an apostrophe also introduces a type variable ('T) and may end an
            # identifier (value'), neither of which closes. Consuming to the next apostrophe
            # there swallowed everything up to the following one — including a real
            # `Skip = ...` — and the gate then reported complete coverage over an
            # unregistered skipped test. Only a genuine short char literal is consumed.
            if fsharp and not _is_char_literal(text, i):
                i += 1
                continue
            # Character literal; a lone apostrophe inside one must not open a string.
            i += 1
            while i < length and text[i] != "'":
                i += 2 if text[i] == "\\" else 1
            i += 1
            continue
        if ch == "/" and i + 1 < length and text[i + 1] == "/":
            while i < length and text[i] != "\n":
                i += 1
            continue
        if ch == "/" and i + 1 < length and text[i + 1] == "*":
            i += 2
            while i + 1 < length and not (text[i] == "*" and text[i + 1] == "/"):
                i += 1
            i += 2
            continue
        if ch == "S" and text.startswith("Skip", i):
            before_is_identifier = i > 0 and IDENTIFIER_CHAR.match(text[i - 1]) is not None
            match = SKIP_KEYWORD.match(text, i)
            if match and not before_is_identifier:
                # Only the attribute that directly owns this argument counts, not any outer one.
                owner = sections[-1]["name"] if sections else ""
                in_test_attribute = bool(owner) and XUNIT_TEST_ATTRIBUTE.match(owner) is not None
                positions.append((match.end(), in_test_attribute))
                i = match.end()
                continue
        i += 1
    return positions


def read_expression(text: str, start: int) -> str | None:
    """Return the source of the assignment expression beginning at *start*.

    Consumes to the terminating `;` for a statement assignment, or to the closing `)` of the
    enclosing attribute for `[Fact(Skip = "...")]`, tracking string literals so a `;` or `)`
    inside a reason does not end the scan early.
    """
    depth = 0
    i = start
    length = len(text)
    while i < length:
        ch = text[i]
        # Comments before delimiters: `Skip = /* ; */ Reason;` put a semicolon at depth 0 that
        # ended the expression, fingerprinting the reason as "/*". Every later edit to the real
        # producing expression then reproduced that same key, so the entry kept its owner and
        # review date while the skip logic changed underneath it. F# `(* ... *)` is already safe
        # here because its opening paren raises the nesting depth.
        if ch == "/" and i + 1 < length:
            if text[i + 1] == "/":
                end = text.find("\n", i)
                i = length if end == -1 else end
                continue
            if text[i + 1] == "*":
                end = text.find("*/", i + 2)
                i = length if end == -1 else end + 2
                continue
        if ch == '"':
            # A C# raw string literal opens with three or more quotes and closes with the same
            # count. Treating its quotes as ordinary boundaries let the scan resume inside the
            # literal, so a fixture holding quoted JSON such as {"source":"Skip = reason"} was
            # inventoried as a real skipped test and failed the gate.
            fence = 0
            while i + fence < length and text[i + fence] == '"':
                fence += 1
            if fence >= 3:
                closing = '"' * fence
                end = text.find(closing, i + fence)
                i = length if end == -1 else end + fence
                continue

            verbatim = i > 0 and text[i - 1] == "@"
            i += 1
            while i < length:
                if verbatim:
                    if text[i] == '"':
                        if i + 1 < length and text[i + 1] == '"':
                            i += 2
                            continue
                        break
                else:
                    if text[i] == "\\":
                        i += 2
                        continue
                    if text[i] == '"':
                        break
                i += 1
            i += 1
            continue
        if ch in "([{":
            depth += 1
        elif ch in ")]}":
            if depth == 0:
                return text[start:i]
            depth -= 1
        elif ch == ";" and depth == 0:
            return text[start:i]
        elif ch == "," and depth == 0:
            # Another named argument in the same attribute ends this expression.
            return text[start:i]
        i += 1
    return None


def literal_reason(expression: str) -> str | None:
    """Return the exact reason string *expression* produces, or None if it is not a pure literal.

    A verbatim or raw literal has no escapes and its interior whitespace is significant, so it is
    decoded rather than routed through normalise_expression, which would collapse it.
    """
    raw = RAW_LITERAL.match(expression)
    if raw is not None:
        return raw.group("body")
    verbatim = VERBATIM_LITERAL.match(expression)
    if verbatim is not None:
        return verbatim.group("body").replace('""', '"')
    if PURE_LITERAL_EXPRESSION.match(expression):
        return join_literals(expression)
    return None


def normalise_expression(expression: str) -> str:
    """Collapse an expression's source to a stable single-line form."""
    return WHITESPACE_RUN.sub(" ", expression).strip()


def is_skip_expression(expression: str, declares_test_attribute: bool, in_attribute: bool) -> bool:
    """Return whether *expression* is a value xUnit would accept as a skip reason.

    `Skip` is an ordinary property name, so a DTO initializer such as
    `new SearchOptions { Skip = 10 }` is textually indistinguishable from a disabled test.
    Three signals separate them:

    - xUnit's Skip is a string, so a numeric, boolean, or null value never qualifies;
    - a `Skip =` inside an attribute application is a named argument to a test attribute.
      `[Fact(Skip = SkipReasons.Quarantine)]` and `[Fact(Skip = nameof(Method))]` are real skips
      even though neither is a literal, and neither appears in a file that *declares* a custom
      attribute — restricting computed expressions to such files missed both entirely;
    - outside an attribute, a computed expression counts only where a FactAttribute or
      TheoryAttribute subclass is declared, which is the shape DirectLendingDatabaseFactAttribute
      uses when it assigns `Skip = reason` to itself.
    """
    candidate = expression.strip()
    if not candidate or NON_STRING_LITERAL.match(candidate):
        return False
    # A quoted value is not enough on its own: `new SearchOptions { Skip = "cursor" }` is a
    # string-valued DTO assignment, and accepting every quoted expression made the required
    # workflow lane demand a register entry for a pagination cursor. The syntactic owner decides.
    return in_attribute or declares_test_attribute


# The decorated member follows an attribute; the enclosing type is what a statement assignment
# belongs to. Both are matched loosely — this is an identity for keying, not a parse.
MEMBER_AFTER = re.compile(
    r"\b(?:public|private|protected|internal|static|async|sealed|override|virtual|partial|extern|unsafe|new)\s+"
    r"[^\s(){};]+\s+(?P<name>[A-Za-z_]\w*)\s*(?:<[^>()]*>)?\s*\(",
)
# Both F# binding forms: ``quoted name with spaces`` and an ordinary identifier. Requiring a
# backtick resolved only the quoted form, so an ordinary `let disabledCase () = ...` keyed as
# <unknown> and any other unknown-keyed skip in the file shared its owner and review date.
FSHARP_MEMBER_AFTER = re.compile(
    r"\blet\s+(?:``(?P<quoted>[^`\n]+)``|(?P<plain>[A-Za-z_]\w*))\s*(?:\(|:|=)"
)
TYPE_BEFORE = re.compile(r"\b(?:class|record|struct|type)\s+(?P<name>[A-Za-z_]\w*)")
# The type declaration itself, through its base list, so the base can be tested for Fact/Theory.
TYPE_DECLARATION = re.compile(
    r"\b(?:class|record|struct|type)\s+(?P<name>[A-Za-z_]\w*)(?P<bases>[^{=\n]*)"
)


def encloses_test_attribute(text: str, position: int) -> bool:
    """Return whether the type enclosing *position* is an xUnit attribute subclass.

    This replaces a file-wide flag. A file that declares a custom `FactAttribute` *and* holds an
    unrelated string assignment such as `new SearchOptions { Skip = "cursor" }` had the DTO
    assignment inventoried as a disabled test, so the gate demanded an ownership entry for
    something that is not a test and blocked a valid change. The six real cases in this repository
    all assign `Skip` inside the attribute's own constructor, so scoping to the enclosing type
    keeps every one of them while dropping assignments that merely share a file.
    """
    enclosing = None
    for match in TYPE_DECLARATION.finditer(text, 0, position):
        enclosing = match
    return enclosing is not None and XUNIT_ATTRIBUTE_BASE.search(enclosing.group("bases")) is not None


def blank_non_code(text: str, fsharp: bool) -> str:
    """Replace comments and string bodies with spaces, preserving every offset.

    Identity resolution looks for the member a skip decorates by scanning forward, and the
    enclosing-type check scans backward for a type declaration. Both read source, so a comment or
    string containing method-shaped text — `// public void Placeholder()`, or an attribute
    argument quoting one — was selected as though it were code. Offsets are preserved so positions
    found by the scanner stay valid against the blanked copy.
    """
    out: list[str] = []
    i = 0
    length = len(text)
    depth = 0  # F# (* *) comments nest.
    while i < length:
        ch = text[i]
        if fsharp and text.startswith("(*", i):
            depth += 1
            out.append("  ")
            i += 2
            continue
        if fsharp and depth and text.startswith("*)", i):
            depth -= 1
            out.append("  ")
            i += 2
            continue
        if depth:
            out.append("\n" if ch == "\n" else " ")
            i += 1
            continue
        if text.startswith("//", i):
            end = text.find("\n", i)
            end = length if end == -1 else end
            out.append(" " * (end - i))
            i = end
            continue
        if not fsharp and text.startswith("/*", i):
            end = text.find("*/", i + 2)
            end = length if end == -1 else end + 2
            out.append("".join("\n" if c == "\n" else " " for c in text[i:end]))
            i = end
            continue
        if ch == '"':
            verbatim = i > 0 and text[i - 1] == "@"
            fence = 0
            while i + fence < length and text[i + fence] == '"':
                fence += 1
            if fence >= 3:
                closing = '"' * fence
                end = text.find(closing, i + fence)
                end = length if end == -1 else end + fence
                out.append("".join("\n" if c == "\n" else " " for c in text[i:end]))
                i = end
                continue
            start = i
            i += 1
            while i < length:
                if verbatim:
                    if text[i] == '"':
                        if i + 1 < length and text[i + 1] == '"':
                            i += 2
                            continue
                        break
                else:
                    if text[i] == "\\":
                        i += 2
                        continue
                    if text[i] == '"' or text[i] == "\n":
                        break
                i += 1
            i = min(i + 1, length)
            out.append("".join("\n" if c == "\n" else " " for c in text[start:i]))
            continue
        out.append(ch)
        i += 1
    return "".join(out)


def resolve_test_identity(text: str, position: int, fsharp: bool, in_attribute: bool) -> str:
    """Return the test or type the skip at *position* belongs to.

    The two forms need opposite directions. An attribute decorates the member that *follows* it,
    so `[Fact(Skip = ...)]` resolves forward. A `Skip = reason` statement belongs to the type that
    *encloses* it, so it resolves backward.

    Searching forward for both attributed `DirectLendingDatabaseFactAttribute`'s constructor
    assignment to whatever method happened to appear within the next few hundred characters — it
    keyed as `GetExternalConnectionString`. Renaming or replacing the attribute while keeping that
    helper would have left the registration untouched, which is the silent ownership transfer this
    identity exists to prevent.
    """
    if in_attribute:
        window = text[position : position + 600]
        pattern = FSHARP_MEMBER_AFTER if fsharp else MEMBER_AFTER
        match = pattern.search(window)
        if match:
            groups = match.groupdict()
            name = groups.get("name") or groups.get("quoted") or groups.get("plain")
            if name:
                return name.strip()

    preceding = [m.group("name") for m in TYPE_BEFORE.finditer(text, 0, position)]
    return preceding[-1] if preceding else "<unknown>"


def read_source(path: Path) -> str:
    """Read a test source, honouring a UTF-16/UTF-8 byte-order mark.

    MSBuild accepts UTF-16 sources, and `read_text(encoding="utf-8")` raises on them.
    """
    data = path.read_bytes()
    for bom, encoding in (
        (b"\xff\xfe", "utf-16"), (b"\xfe\xff", "utf-16"), (b"\xef\xbb\xbf", "utf-8-sig"),
    ):
        if data.startswith(bom):
            return data.decode(encoding)
    return data.decode("utf-8")


def discover_skips(tests_dir: Path, repo_root: Path) -> list[SkipSite]:
    """Return every skip declaration in the .NET/F# test projects, in stable order."""
    sites: list[SkipSite] = []
    for pattern in ("**/*.cs", "**/*.fs"):
        for path in sorted(tests_dir.glob(pattern)):
            posix = path.as_posix()
            if "/obj/" in posix or "/bin/" in posix:
                continue
            try:
                text = read_source(path)
            except OSError:
                continue
            except UnicodeDecodeError as error:
                # Silently dropping the file made every skip in it unregistered *and*
                # unreported, so the gate announced that all skips are owned while ignoring a
                # whole source. A gate whose claim is total coverage has to fail closed.
                raise GateFailure(
                    f"cannot decode test source {path.relative_to(repo_root).as_posix()}: {error}. "
                    "Skips in an unreadable file would go uninventoried."
                ) from error
            if "Skip" not in text:
                continue
            relative = path.relative_to(repo_root).as_posix()
            # Identity and enclosing-type checks run over code only. A comment or an unrelated
            # attribute string holding method-shaped text such as `public void Placeholder()`
            # was selected as the decorated test, so renaming the real test left the register key
            # unchanged and silently transferred its owner and review date.
            code = blank_non_code(text, fsharp=path.suffix == ".fs")
            for position, in_attribute in find_skip_positions(text, fsharp=path.suffix == ".fs"):
                expression = read_expression(text, position)
                if expression is None or not expression.strip():
                    continue
                if not is_skip_expression(
                    expression, encloses_test_attribute(code, position), in_attribute
                ):
                    continue
                line = text.count("\n", 0, position) + 1
                # A pure literal registers under the exact text the runner reports. Anything
                # interpolated or computed has no statically-known reason, so it registers
                # under its normalised source instead — still exact, still forcing re-review
                # when it changes, and no longer invisible.
                reason = literal_reason(expression)
                if reason is None:
                    reason = normalise_expression(expression)
                sites.append(
                    SkipSite(
                        relative,
                        line,
                        reason,
                        resolve_test_identity(code, position, path.suffix == ".fs", in_attribute),
                    )
                )
    return sites


def load_register(register_path: Path) -> list[dict]:
    if not register_path.is_file():
        raise GateFailure(f"skip register not found: {register_path}")
    try:
        payload = json.loads(register_path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:
        raise GateFailure(f"skip register is not valid JSON: {exc}") from exc

    entries = payload.get("skips") if isinstance(payload, dict) else payload
    if not isinstance(entries, list):
        raise GateFailure("skip register must contain a 'skips' array")
    return entries


def parse_review_date(value: str, entry_id: str) -> _dt.date:
    try:
        return _dt.date.fromisoformat(value)
    except (TypeError, ValueError) as exc:
        raise GateFailure(f"{entry_id}: review_by '{value}' is not an ISO date (YYYY-MM-DD)") from exc


def build_tracking_resolver(repo_root: Path):
    """Return a callable that explains why a tracking value does not resolve, or None if it does."""
    corpus = ""
    for relative in TRACKING_SOURCES:
        source = repo_root / relative
        if source.is_file():
            corpus += source.read_text(encoding="utf-8") + "\n"

    def resolve(tracking: str) -> str | None:
        value = tracking.strip()
        if TRACKING_ISSUE.match(value):
            return None
        if TRACKING_ID.match(value):
            if re.search(rf"(?<![\w-]){re.escape(value)}(?![\w-])", corpus):
                return None
            sources = ", ".join(path.as_posix() for path in TRACKING_SOURCES)
            return f"tracking ID '{value}' does not appear in any tracking source ({sources})"
        path_part = value.split("#", 1)[0]
        if path_part and not Path(path_part).is_absolute() and ".." not in Path(path_part).parts:
            # Any existing repository-relative file counts, including root files such as
            # README.md. A missing nested path is reported as missing; a missing bare word
            # (e.g. "TBD") falls through to the generic "not a tracking reference" error.
            if (repo_root / path_part).exists():
                return None
            if "/" in path_part:
                return f"tracking path '{path_part}' does not exist in the repository"
        return (
            f"tracking '{value}' is not a roadmap/backlog ID (e.g. W9-ASSET-010), "
            "a GitHub reference (#1234), or a repository-relative path"
        )

    return resolve


def evaluate(
    sites: list[SkipSite],
    entries: list[dict],
    today: _dt.date,
    tracking_resolver=None,
) -> list[str]:
    """Return one problem line per failure; an empty list means the inventory is sound.

    *tracking_resolver* (from :func:`build_tracking_resolver`) checks that each entry's tracking
    reference resolves. Synthetic fixtures without a repository behind them pass None.
    """
    problems: list[str] = []

    seen_keys: dict[tuple[str, str], SkipSite] = {}
    for site in sites:
        if site.key in seen_keys:
            first = seen_keys[site.key]
            problems.append(
                f"{site.path}:{site.line}: duplicate skip reason also at line {first.line}; "
                "identical reasons in one file cannot be registered independently — make each reason specific"
            )
            continue
        seen_keys[site.key] = site

    registered: dict[tuple[str, str], dict] = {}
    for index, entry in enumerate(entries):
        entry_id = f"skip register entry #{index + 1}"
        if not isinstance(entry, dict):
            problems.append(f"{entry_id}: entry must be an object")
            continue

        # `str(None)` is the non-empty string "None", so stringifying first let `"owner": null`
        # or `"tracking": null` pass and the gate report the skip owned and tracked on null
        # metadata. Every one of these fields must be a real non-empty string.
        missing = [
            field
            for field in REQUIRED_FIELDS
            if not (isinstance(entry.get(field), str) and entry[field].strip())
        ]
        if missing:
            problems.append(f"{entry_id}: missing required field(s): {', '.join(missing)}")
            continue

        category = entry["category"]
        if category not in VALID_CATEGORIES:
            problems.append(
                f"{entry_id} ({entry['path']}): category '{category}' is not one of "
                f"{', '.join(sorted(VALID_CATEGORIES))}"
            )
            continue

        if category != "quarantined" and QUARANTINE_REASON_PREFIX.match(entry["reason"]):
            problems.append(
                f"{entry_id} ({entry['path']}): reason starts with 'Quarantined' but category is "
                f"'{category}'; register it as 'quarantined'"
            )

        if tracking_resolver is not None:
            unresolved = tracking_resolver(entry["tracking"])
            if unresolved:
                problems.append(f"{entry_id} ({entry['path']}, {entry['test']}): {unresolved}")

        key = (entry["path"], entry["test"], entry["reason"])
        if key in registered:
            problems.append(f"{entry_id} ({entry['path']}): duplicate register entry for the same skip")
            continue
        registered[key] = entry

        try:
            review_by = parse_review_date(entry["review_by"], f"{entry_id} ({entry['path']})")
        except GateFailure as exc:
            problems.append(str(exc))
            continue

        if review_by < today:
            problems.append(
                f"{entry['path']}: skip owned by {entry['owner']} was due for review on {review_by.isoformat()}. "
                "Re-enable the test, or re-review and extend review_by."
            )

    for key, site in seen_keys.items():
        if key not in registered:
            problems.append(
                f"{site.path}:{site.line}: skip is not in the register. "
                "Add an entry naming owner, category, tracking, and review_by."
            )

    source_keys = set(seen_keys)
    for key, entry in registered.items():
        if key not in source_keys:
            path, test, reason = key
            excerpt = reason if len(reason) <= 60 else reason[:57] + "..."
            problems.append(
                f"{path}: register entry for '{test}' matches no skip in the source "
                f"(reason: \"{excerpt}\"). Remove the stale entry, or update it if the skip "
                "reason or the test it covers changed."
            )

    return problems


def build_evidence(sites: list[SkipSite], entries: list[dict]) -> dict:
    by_key = {(entry.get("path"), entry.get("test"), entry.get("reason")): entry for entry in entries if isinstance(entry, dict)}
    categorised: dict[str, int] = {category: 0 for category in sorted(VALID_CATEGORIES)}
    records = []
    for site in sites:
        entry = by_key.get(site.key, {})
        category = entry.get("category", "unregistered")
        categorised[category] = categorised.get(category, 0) + 1
        record = site.as_dict()
        record.update(
            {
                "owner": entry.get("owner"),
                "category": category,
                "tracking": entry.get("tracking"),
                "review_by": entry.get("review_by"),
            }
        )
        records.append(record)

    return {"skip_count": len(sites), "by_category": categorised, "skips": records}


def parse_arguments(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tests-dir", type=Path, default=DEFAULT_TESTS_DIR, help="Root of the test projects.")
    parser.add_argument("--register", type=Path, default=DEFAULT_REGISTER, help="Path to the skip register JSON.")
    parser.add_argument("--repo-root", type=Path, default=REPO_ROOT, help="Repository root for relative paths.")
    parser.add_argument("--json-output", type=Path, help="Write machine-readable skip evidence to this path.")
    parser.add_argument("--summary", action="store_true", help="Print a one-line summary.")
    parser.add_argument("--today", help="Override today's date (YYYY-MM-DD) for review-date checks.")
    return parser.parse_args(argv)


REVIEW_WARNING_DAYS = 14


def upcoming_reviews(entries: list[dict], today: _dt.date, days: int = REVIEW_WARNING_DAYS) -> list[str]:
    """Return warnings for entries whose review_by falls within ``days`` (not yet past)."""
    warnings: list[str] = []
    for entry in entries:
        try:
            review_by = _dt.date.fromisoformat(str(entry.get("review_by", "")))
        except ValueError:
            continue
        if today <= review_by <= today + _dt.timedelta(days=days):
            warnings.append(
                f"{entry.get('path')}: skip owned by {entry.get('owner')} is due for review on "
                f"{review_by.isoformat()} ({(review_by - today).days} day(s)). Re-review before it fails the gate."
            )
    return warnings


def main(argv: list[str] | None = None) -> int:
    args = parse_arguments(argv)
    today = _dt.date.fromisoformat(args.today) if args.today else _dt.date.today()

    try:
        entries = load_register(args.register.resolve())
    except GateFailure as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    sites = discover_skips(args.tests_dir.resolve(), args.repo_root.resolve())
    problems = evaluate(sites, entries, today, build_tracking_resolver(args.repo_root.resolve()))

    if args.json_output:
        evidence = build_evidence(sites, entries)
        args.json_output.parent.mkdir(parents=True, exist_ok=True)
        args.json_output.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")

    if args.summary:
        print(f"test-skip-register: {len(sites)} skip(s), {len(entries)} register entry(ies), {len(problems)} problem(s)")
    else:
        print(f"Found {len(sites)} skipped test declaration(s) across the test projects.")
        print(f"Register holds {len(entries)} entry(ies).")

    for warning in upcoming_reviews(entries, today):
        print(f"WARNING: {warning}", file=sys.stderr)

    if problems:
        print("", file=sys.stderr)
        print(f"Test skip register validation failed with {len(problems)} problem(s):", file=sys.stderr)
        for problem in problems:
            print(f"  {problem}", file=sys.stderr)
        return 1

    print("Every skipped test is registered, owned, and within its review window.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
