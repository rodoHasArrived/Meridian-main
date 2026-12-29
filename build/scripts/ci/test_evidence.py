"""Read required TRX evidence without treating a zero-exit process as proof of tests."""
from __future__ import annotations
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def collect_trx(directory: Path, prefix: str) -> dict:
    files = sorted(directory.glob(f"{prefix}*.trx"))
    if not files:
        raise ValueError(f"Missing required TRX files: {directory}/{prefix}*.trx")
    counts = dict(passed=0, failed=0, skipped=0, other=0)
    identities = []
    for file in files:
        root = ET.parse(file).getroot()
        methods = {}
        for test in root.iter():
            if test.tag.rsplit("}", 1)[-1] == "UnitTest":
                method = next((m for m in test if m.tag.rsplit("}", 1)[-1] == "TestMethod"), None)
                methods[test.get("id")] = method.get("className", "") if method is not None else ""
        discovered = 0
        for result in root.iter():
            if result.tag.rsplit("}", 1)[-1] != "UnitTestResult":
                continue
            discovered += 1
            outcome = result.get("outcome", "").lower()
            key = {"passed": "passed", "failed": "failed", "notexecuted": "skipped", "skipped": "skipped"}.get(outcome, "other")
            counts[key] += 1
            # VSTest execution/test GUIDs and absolute adapter paths vary between runs.
            identities.append(f"{methods.get(result.get('testId'), '')}|{result.get('testName', '')}")
        if not discovered:
            raise ValueError(f"Zero discovered tests in required result file: {file}")
    if not counts["passed"]:
        raise ValueError(f"Required slice produced no passing tests: {directory}")
    digest = hashlib.sha256(json.dumps(sorted(identities), ensure_ascii=True).encode()).hexdigest()
    return {"counts": counts, "testIdentityDigest": digest, "testIdentities": sorted(identities),
            "trxFiles": [str(f) for f in files],
            "failedTests": failed_tests(files) if counts["failed"] else []}


# GitHub shows at most 10 error annotations per step; the rest still reach the summary.
ANNOTATION_LIMIT = 10
FAILED_TEST_LIMIT = 50
_MESSAGE_CHARS = 400


def _local(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def failed_tests(trx_files, limit: int = FAILED_TEST_LIMIT) -> list[dict]:
    """Name each failed TRX result with the first line of its message, so a red lane says which test."""
    failures = []
    for trx in trx_files:
        for result in ET.parse(trx).getroot().iter():
            if _local(result.tag) != "UnitTestResult" or result.get("outcome", "").lower() != "failed":
                continue
            message = next((" ".join((e.text or "").split()) for e in result.iter() if _local(e.tag) == "Message"), "")
            failures.append({"test": result.get("testName", "unknown"), "trx": Path(trx).name,
                             "message": message[:_MESSAGE_CHARS]})
            if len(failures) >= limit:
                return failures
    return failures


def _escape(value: str, *, prop: bool = False) -> str:
    # Workflow-command escaping: an unescaped newline in a test message could start a new command.
    value = value.replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
    return value.replace(":", "%3A").replace(",", "%2C") if prop else value


def failed_test_annotations(failures: list[dict], *, total: int | None = None,
                            limit: int = ANNOTATION_LIMIT) -> list[str]:
    """Return at most `limit` lines; when tests overflow, the last line points to the job summary."""
    total = len(failures) if total is None else total
    shown = failures[:limit] if total <= limit else failures[:max(limit - 1, 0)]
    lines = [f"::error title={_escape('Failed test: ' + f['test'], prop=True)}::"
             f"{_escape(f['message'] or 'No failure message recorded')} ({_escape(f['trx'])})"
             for f in shown]
    if total > len(shown) and limit > 0:
        lines.append(f"::error title=More failed tests::{total - len(shown)} more failed test(s); "
                     "see the job summary.")
    return lines


def failed_tests_markdown(failures: list[dict], *, total: int | None = None) -> list[str]:
    if not failures:
        return []
    cell = lambda text: text.replace("|", "\\|").replace("`", "'")  # noqa: E731
    lines = ["#### Failed tests", "", "| Test | Result file | Message |", "| --- | --- | --- |"]
    lines += [f"| {cell(f['test'])} | {cell(f['trx'])} | {cell(f['message'])} |" for f in failures]
    total = len(failures) if total is None else total
    if total > len(failures):
        lines.append(f"| … {total - len(failures)} more | | see TRX artifacts |")
    return lines + [""]
