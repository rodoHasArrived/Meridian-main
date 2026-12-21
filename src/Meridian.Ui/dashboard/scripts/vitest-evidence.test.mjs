import assert from "node:assert/strict";
import test from "node:test";
import {
  readEvidence, identityDigest, failedTests, failedTestAnnotations, failedTestsMarkdown
} from "./vitest-evidence.mjs";

const report = { success: true, numTotalTests: 2, testResults: [{ name: "/repo/src/a.test.ts", assertionResults: [
  { fullName: "suite passes", status: "passed" }, { fullName: "suite skipped", status: "pending" }
] }] };
test("counts and identities are stable across batch ordering", () => {
  const result = readEvidence(report, "/repo", ["src/a.test.ts"]);
  assert.deepEqual(result.counts, { passed: 1, failed: 0, skipped: 1, other: 0 });
  assert.equal(identityDigest(result.identities), identityDigest(result.identities.toReversed()));
});
test("missing files, missing discovery, inconsistent totals and reported failures fail closed", () => {
  for (const invalid of [{}, { ...report, numTotalTests: 0 }, { ...report, success: false }, { ...report, testResults: [] }]) {
    assert.throws(() => readEvidence(invalid, "/repo"));
  }
  assert.throws(() => readEvidence(report, "/repo", ["src/missing.test.ts"]));
});

// Shapes taken from a Vitest 5 JSON report: an assertion failure and a file that failed to load.
const failingReport = { success: false, numTotalTests: 2, testResults: [
  { name: "/repo/src/a.test.ts", status: "failed", message: "", assertionResults: [
    { fullName: "ratchets reject, new | tables", status: "failed", failureMessages: [
      "\u001b[31mAssertionError: expected [ 'x' ] to deeply equal []\u001b[39m\n    at /repo/src/a.test.ts:2:75\n    at run (vitest.js:1:1)"] },
    { fullName: "ratchets pass", status: "passed", failureMessages: [] }] },
  { name: "/repo/src/b.test.ts", status: "failed", assertionResults: [],
    message: "Failed to resolve import \"./missing\" from \"src/b.test.ts\". Does the file exist?" },
  { name: "/repo/src/c.test.ts", status: "passed", message: "", assertionResults: [{ fullName: "c", status: "passed" }] }] };

test("failed tests and unloadable files are named with the error text, not the stack", () => {
  const { failures, total } = failedTests(failingReport, "/repo");
  assert.equal(total, 2);
  assert.deepEqual(failures, [
    { file: "src/a.test.ts", test: "ratchets reject, new | tables", message: "AssertionError: expected [ 'x' ] to deeply equal []" },
    { file: "src/b.test.ts", test: "(test file failed to load or run)",
      message: "Failed to resolve import \"./missing\" from \"src/b.test.ts\". Does the file exist?" }]);
  assert.deepEqual(failedTests(report, "/repo"), { failures: [], total: 0 });
  assert.deepEqual(failedTests(undefined, "/repo"), { failures: [], total: 0 });
  assert.equal(failedTests(failingReport, "/repo", 1).failures.length, 1);
  assert.equal(failedTests(failingReport, "/repo", 1).total, 2);
});

test("annotations escape workflow-command data and stop at the per-step limit", () => {
  const injected = [{ file: "src/a,b.test.ts", test: "t: 1, 2", message: "line\n::error::forged 100%" }];
  const [line] = failedTestAnnotations(injected, { filePrefix: "src/Meridian.Ui/dashboard/" });
  assert.equal(line, "::error file=src/Meridian.Ui/dashboard/src/a%2Cb.test.ts,title=Failed test%3A t%3A 1%2C 2::line%0A::error::forged 100%25");
  assert.equal(line.split("\n").length, 1);

  const many = Array.from({ length: 12 }, (_, index) => ({ file: "src/a.test.ts", test: `t${index}`, message: "m" }));
  const capped = failedTestAnnotations(many, { total: 30 });
  assert.equal(capped.length, 10);
  assert.match(capped.at(-1), /^::error title=More failed tests::21 more failed test\(s\)/);
  assert.equal(failedTestAnnotations(many.slice(0, 10)).length, 10);
  assert.deepEqual(failedTestAnnotations([]), []);
});

test("the summary table escapes cells and notes overflow", () => {
  const { failures } = failedTests(failingReport, "/repo");
  const markdown = failedTestsMarkdown(failures, { total: 60 }).join("\n");
  assert.match(markdown, /#### Failed tests/);
  assert.match(markdown, /\| ratchets reject, new \\\| tables \| src\/a\.test\.ts \|/);
  assert.match(markdown, /… 58 more/);
  assert.deepEqual(failedTestsMarkdown([]), []);
});
