import { createHash } from "node:crypto";
import path from "node:path";

export function readEvidence(report, root, expectedFiles = []) {
  const counts = { passed: 0, failed: 0, skipped: 0, other: 0 };
  const identities = [];
  const files = new Set();
  for (const suite of report.testResults ?? []) {
    const file = path.relative(root, suite.name).replaceAll(path.sep, "/");
    files.add(file);
    for (const test of suite.assertionResults ?? []) {
      const outcome = { passed: "passed", failed: "failed", pending: "skipped", skipped: "skipped", todo: "skipped" }[test.status] ?? "other";
      counts[outcome] += 1;
      identities.push(`${file}|${test.fullName}`);
    }
  }
  if (!counts.passed || identities.length !== report.numTotalTests) {
    throw new Error("Required browser batch has zero passing tests or incomplete result evidence.");
  }
  for (const file of expectedFiles) {
    if (!files.has(file)) throw new Error(`Missing expected browser result: ${file}`);
  }
  if (report.success !== true || counts.failed || counts.other) throw new Error("Browser report records a failure.");
  return { counts, identities: identities.sort() };
}

export function identityDigest(identities) {
  return createHash("sha256").update(JSON.stringify([...identities].sort())).digest("hex");
}

// GitHub shows at most 10 error annotations per step; the rest still reach the job summary.
export const ANNOTATION_LIMIT = 10;
export const FAILED_TEST_LIMIT = 50;
const MESSAGE_CHARS = 400;
// eslint-disable-next-line no-control-regex
const ANSI = /\u001b\[[0-9;]*m/g;

function firstMessage(text) {
  if (!text) return "";
  // Keep the error text, not the stack frames that follow it.
  const [head] = String(text).replace(ANSI, "").split(/\n\s+at /);
  return head.split(/\s+/).filter(Boolean).join(" ").slice(0, MESSAGE_CHARS);
}

/**
 * Name each failed test in a Vitest JSON report with its file and the start of its message, so a
 * red browser lane says which test failed. A file that failed to load or run has no assertion
 * results; it is reported once under its own name. Reading this never changes a verdict.
 */
export function failedTests(report, root, limit = FAILED_TEST_LIMIT) {
  const failures = [];
  for (const suite of report?.testResults ?? []) {
    const file = path.relative(root, suite.name ?? "").replaceAll(path.sep, "/");
    const failed = (suite.assertionResults ?? []).filter((test) => test.status === "failed");
    for (const test of failed) {
      failures.push({ file, test: test.fullName || test.title || "unknown", message: firstMessage(test.failureMessages?.[0]) });
    }
    if (!failed.length && suite.status === "failed") {
      failures.push({ file, test: "(test file failed to load or run)", message: firstMessage(suite.message) });
    }
  }
  return { failures: failures.slice(0, limit), total: failures.length };
}

function escapeCommand(value, property = false) {
  // Workflow-command escaping: an unescaped newline in a test message could start a new command.
  const escaped = String(value).replaceAll("%", "%25").replaceAll("\r", "%0D").replaceAll("\n", "%0A");
  return property ? escaped.replaceAll(":", "%3A").replaceAll(",", "%2C") : escaped;
}

/** At most `limit` lines; when tests overflow, the last line points to the job summary. */
export function failedTestAnnotations(failures, { total = failures.length, limit = ANNOTATION_LIMIT, filePrefix = "" } = {}) {
  const shown = total <= limit ? failures.slice(0, limit) : failures.slice(0, Math.max(limit - 1, 0));
  const lines = shown.map((failure) =>
    `::error file=${escapeCommand(filePrefix + failure.file, true)},title=${escapeCommand(`Failed test: ${failure.test}`, true)}::`
    + escapeCommand(failure.message || "No failure message recorded"));
  if (total > shown.length && limit > 0) {
    lines.push(`::error title=More failed tests::${total - shown.length} more failed test(s); see the job summary.`);
  }
  return lines;
}

export function failedTestsMarkdown(failures, { total = failures.length } = {}) {
  if (!failures.length) return [];
  const cell = (text) => String(text).replace(/\s+/g, " ").replaceAll("|", "\\|").replaceAll("`", "'");
  const lines = ["#### Failed tests", "", "| Test | File | Message |", "| --- | --- | --- |",
    ...failures.map((failure) => `| ${cell(failure.test)} | ${cell(failure.file)} | ${cell(failure.message)} |`)];
  if (total > failures.length) lines.push(`| … ${total - failures.length} more | | see the batch reports in the browser artifact |`);
  return [...lines, ""];
}
