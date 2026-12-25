import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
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

// Runs the real batch runner against a stand-in Vitest. Each stand-in logs when it starts and ends,
// then reports one passing test per file; a file named in FAIL_FILE fails its batch.
function runBatches(t, { files, parallel, failFile = "" }) {
  const root = mkdtempSync(path.join(tmpdir(), "meridian-vitest-runner-"));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  mkdirSync(path.join(root, "src"));
  mkdirSync(path.join(root, "node_modules/vitest"), { recursive: true });
  for (let index = 1; index <= files; index += 1) writeFileSync(path.join(root, `src/f${index}.test.ts`), "");
  writeFileSync(path.join(root, "node_modules/vitest/vitest.mjs"), `
    import { appendFileSync, writeFileSync } from "node:fs";
    import { setTimeout } from "node:timers/promises";
    const files = process.argv.filter((arg) => arg.endsWith(".test.ts"));
    const failed = files.includes(process.env.FAIL_FILE);
    appendFileSync("events.log", "start\\n");
    console.log("begin " + files[0]);
    await setTimeout(failed ? 50 : 400);
    console.log("end " + files[0]);
    writeFileSync(process.argv.find((arg) => arg.startsWith("--outputFile=")).slice(13), JSON.stringify({
      success: !failed, numTotalTests: files.length, testResults: files.map((file) => ({ name: process.cwd() + "/" + file,
        assertionResults: [{ fullName: file, status: file === process.env.FAIL_FILE ? "failed" : "passed" }] })) }));
    appendFileSync("events.log", "end\\n");
    process.exit(failed ? 1 : 0);`);
  const environment = { ...process.env, DASHBOARD_VITEST_BATCH_SIZE: "1", FAIL_FILE: failFile,
    MERIDIAN_BROWSER_RESULTS_DIR: path.join(root, "results") };
  for (const name of ["DASHBOARD_VITEST_PARALLEL_BATCHES", "GITHUB_ACTIONS", "GITHUB_STEP_SUMMARY"]) delete environment[name];
  if (parallel) environment.DASHBOARD_VITEST_PARALLEL_BATCHES = parallel;
  const runner = fileURLToPath(new URL("./run-vitest-stable.mjs", import.meta.url));
  const { status, stdout } = spawnSync(process.execPath, [runner], { cwd: root, env: environment, encoding: "utf8" });
  let running = 0;
  let peak = 0;
  for (const event of readFileSync(path.join(root, "events.log"), "utf8").trim().split("\n")) {
    running += event === "start" ? 1 : -1;
    peak = Math.max(peak, running);
  }
  return { status, stdout, peak, summary: JSON.parse(readFileSync(path.join(root, "results/summary.json"), "utf8")) };
}

test("batches run one at a time by default, and a malformed setting does not change that", (t) => {
  for (const parallel of [undefined, "0", "many"]) {
    const { status, peak, summary } = runBatches(t, { files: 2, parallel });
    assert.equal(status, 0);
    assert.equal(peak, 1);
    assert.equal(summary.parallelBatches, 1);
  }
});

test("overlapping batches run every file once, in batch order, with unmixed output", (t) => {
  const { status, stdout, peak, summary } = runBatches(t, { files: 5, parallel: "2" });
  assert.equal(status, 0);
  assert.equal(peak, 2);
  assert.deepEqual(summary.counts, { passed: 5, failed: 0, skipped: 0, other: 0 });
  assert.deepEqual(summary.results.map((result) => result.files), [1, 2, 3, 4, 5].map((index) => [`src/f${index}.test.ts`]));
  assert.equal(new Set(summary.results.map((result) => result.report)).size, 5);
  for (const index of [1, 2, 3, 4, 5]) assert.ok(stdout.includes(`begin src/f${index}.test.ts\nend src/f${index}.test.ts\n`));
});

test("a failed overlapping batch fails the run, lets its neighbour finish and starts no more", (t) => {
  const { status, summary } = runBatches(t, { files: 6, parallel: "2", failFile: "src/f1.test.ts" });
  assert.equal(status, 1);
  assert.equal(summary.exitCode, 1);
  assert.deepEqual(summary.results.map((result) => result.exitCode), [1, 0]);
  assert.equal(summary.failedTests[0].file, "src/f1.test.ts");
});
