#!/usr/bin/env python3
"""Reject known obsolete or unsafe C# guidance examples; this is not a C# compiler."""

from __future__ import annotations

import argparse
import json
import re
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[4]
FENCE_OPEN = re.compile(r"^ {0,3}(`{3,}|~{3,})([^\r\n]*)$")
RULES = {
    "obsolete-moq": r"\b(?:new\s+Mock\s*<|Mock\.Of\s*<|It\.IsAny\s*<|Times\.(?:Once|Never)|_?mock\.Verify\s*\()",
    "unbounded-disconnect": r"DisconnectAsync\s*\(\s*CancellationToken\.None\s*\)",
    "credential-url-log": r"\b(?:_log(?:ger)?|logger)\.\w+\([^;]*\{\s*(?:url|uri)\s*\}",
    "null-as-empty": r"if\s*\(\s*(?:response|body)\s+is\s+null\s*\)\s*\{[^{}]*return\s+\[\]",
    "obsolete-module-signature": r"void\s+Register\s*\(\s*IServiceCollection\s+\w+\s*,\s*IConfiguration\b",
    "copied-market-builder": r"(?:internal|public)\s+static\s+class\s+MarketScenarioBuilder\b",
}


def csharp_blocks(markdown: str) -> list[str]:
    """Read top-level fenced blocks, including an unclosed block through EOF.

    Follow fence character, minimum length, up-to-three-space indentation, and
    closing-line rules. Track non-C# fences too, so Markdown examples containing
    C# fence text are not mistaken for executable examples. This is a focused
    fence reader, not a full Markdown/container parser.
    """
    blocks: list[str] = []
    closing: re.Pattern[str] | None = None
    capture = False
    lines: list[str] = []
    for line in markdown.splitlines():
        if closing is not None:
            if closing.fullmatch(line):
                if capture:
                    blocks.append("\n".join(lines))
                closing = None
                capture = False
                lines = []
            elif capture:
                lines.append(line)
            continue
        match = FENCE_OPEN.fullmatch(line)
        if match is None:
            continue
        fence, info = match.groups()
        if fence[0] == "`" and "`" in info:
            continue  # A backtick fence's info string cannot contain backticks.
        closing = re.compile(r" {0,3}" + re.escape(fence[0]) + "{" + str(len(fence)) + r",}[ \t]*")
        language = info.strip().split(maxsplit=1)
        capture = bool(language) and language[0].casefold() in {"csharp", "cs"}
    if closing is not None and capture:
        blocks.append("\n".join(lines))
    return blocks


def check_markdown(markdown: str) -> list[str]:
    """Check executable-looking C# fences, not prose discussing an anti-pattern."""
    blocks = csharp_blocks(markdown)
    return [name for name, pattern in RULES.items()
            if any(re.search(pattern, code, re.IGNORECASE) for code in blocks)]


def check_examples() -> dict[str, object]:
    findings: list[dict[str, object]] = []
    checked_files = 0
    for host in (".codex", ".claude"):
        for skill in ("meridian-provider-builder", "meridian-test-writer"):
            reference = "provider-patterns.md" if "provider" in skill else "test-patterns.md"
            for relative in ("SKILL.md", f"references/{reference}"):
                path = Path(host) / "skills" / skill / relative
                absolute = REPO_ROOT / path
                if not absolute.is_file():
                    findings.append({"path": path.as_posix(), "rules": ["missing-file"]})
                    continue
                checked_files += 1
                violations = check_markdown(absolute.read_text(encoding="utf-8"))
                if violations:
                    findings.append({"path": path.as_posix(), "rules": violations})
    return {"status": "fail" if findings else "pass", "checked_files": checked_files, "findings": findings}


def run_controls() -> dict[str, object]:
    """Exercise independent known-bad snippets and harmless neighboring syntax."""
    rejected = {
        "obsolete-moq": "var options = new Mock<IOptionsMonitor<Options>>();",
        "unbounded-disconnect": "await DisconnectAsync(CancellationToken.None);",
        "credential-url-log": '_logger.LogDebug("Fetching {Symbol} from {Url}", symbol, url);',
        "null-as-empty": "if (response is null) { return []; }",
        "obsolete-module-signature": "public void Register(IServiceCollection services, IConfiguration config) { }",
        "copied-market-builder": "internal static class MarketScenarioBuilder { }",
    }
    accepted = [
        "var options = Substitute.For<IOptionsMonitor<Options>>();",
        "await DisconnectAsync(shutdown.Token);",
        '_logger.LogWarning("Provider rejected request: {ReasonCode}", reasonCode);',
        "if (response is null) { throw new InvalidOperationException(); }",
        "public void Register(IServiceCollection services, DataSourceRegistry registry) { }",
        "var events = MarketScenarioBuilder.BuildSessionOpen(symbols, open, 1, 1);",
        "verifier.Verify(certificate);",
    ]
    failures: list[str] = []
    for rule, snippet in rejected.items():
        if rule not in check_markdown(f"```csharp\n{snippet}\n```\n"):
            failures.append(f"negative control did not detect {rule}")
    for index, snippet in enumerate(accepted):
        if check_markdown(f"```csharp\n{snippet}\n```\n"):
            failures.append(f"positive control {index + 1} was rejected")
    if check_markdown("Discuss `new Mock<Options>()` as an obsolete example in prose."):
        failures.append("prose was treated as executable example")
    unsafe = "await DisconnectAsync(CancellationToken.None);"
    rejected_fences = {
        "three-space-indentation": f"   ```csharp\n   {unsafe}\n   ```\n",
        "tilde-fence": f"~~~csharp\n{unsafe}\n~~~\n",
        "longer-backtick-close": f"````csharp\n{unsafe}\n`````\n",
        "long-tilde-fence": f"~~~~~cs\n{unsafe}\n~~~~~\n",
        "short-close-stays-open": f"````csharp\n```\n{unsafe}\n````\n",
        "different-close-stays-open": f"```csharp\n~~~\n{unsafe}\n```\n",
        "close-suffix-stays-open": f"```csharp\n```suffix\n{unsafe}\n```\n",
        "unclosed-csharp": f"```csharp\n{unsafe}\n",
        "unclosed-tilde": f"~~~cs\n{unsafe}\n",
        "info-string": f"```CS example\n{unsafe}\n```\n",
    }
    accepted_fences = {
        "closed-before-prose": f"```csharp\nawait DisconnectAsync(token);\n   ``` \t\n{unsafe}\n",
        "closed-tilde-before-prose": f"~~~cs\nawait DisconnectAsync(token);\n~~~~\n{unsafe}\n",
        "non-csharp": f"```text\n{unsafe}\n```\n",
        "nested-markdown-example": f"````markdown\n```csharp\n{unsafe}\n```\n````\n",
        "unclosed-non-csharp": f"~~~text\n```csharp\n{unsafe}\n```\n",
        "invalid-backtick-info": f"```csharp`invalid\n{unsafe}\n",
        "four-space-indent": f"    ```csharp\n    {unsafe}\n    ```\n",
    }
    for name, markdown in rejected_fences.items():
        if "unbounded-disconnect" not in check_markdown(markdown):
            failures.append(f"fence negative control did not detect {name}")
    for name, markdown in accepted_fences.items():
        if check_markdown(markdown):
            failures.append(f"fence positive control {name} was rejected")
    return {
        "status": "fail" if failures else "pass",
        "negative_controls": len(rejected),
        "positive_controls": len(accepted) + 1,
        "fence_negative_controls": len(rejected_fences),
        "fence_positive_controls": len(accepted_fences),
        "failures": failures,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--self-test", action="store_true", help="Run positive and negative checker controls.")
    parser.add_argument("--json", action="store_true", help="Emit JSON (the default output).")
    args = parser.parse_args()
    payload = run_controls() if args.self_test else check_examples()
    print(json.dumps(payload, indent=2))
    return 0 if payload["status"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
