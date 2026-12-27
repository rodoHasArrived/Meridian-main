#!/usr/bin/env node
import { spawn } from "node:child_process";
import { mkdir, readFile, writeFile, appendFile, mkdtemp } from "node:fs/promises";
import path from "node:path";
import process from "node:process";
import {
  readEvidence, identityDigest, failedTests, failedTestAnnotations, failedTestsMarkdown, FAILED_TEST_LIMIT
} from "./vitest-evidence.mjs";
import { findTestFiles, applyShard, toPosixPath } from "./vitest-files.mjs";

const root = process.cwd();
const sourceRoot = path.join(root, "src");
const vitestEntry = path.join(root, "node_modules", "vitest", "vitest.mjs");
const args = process.argv.slice(2);
const defaultBatchSize = 8;
const requestedBatchSize = Number.parseInt(process.env.DASHBOARD_VITEST_BATCH_SIZE ?? "", 10);
const batchSize = Number.isFinite(requestedBatchSize) && requestedBatchSize > 0
  ? requestedBatchSize
  : defaultBatchSize;
// Batches that may run at once, each still its own Vitest process with two workers. One is the
// default everywhere: raising the hosted value needs the paired benchmark in
// docs/engineering/ci-cd-optimization.md ("Benchmark promotion criteria").
const requestedParallelBatches = Number.parseInt(process.env.DASHBOARD_VITEST_PARALLEL_BATCHES ?? "", 10);
const parallelBatches = Number.isFinite(requestedParallelBatches) && requestedParallelBatches > 0
  ? requestedParallelBatches
  : 1;

const { passthroughArgs, shard } = parseRunnerArgs(args);
const outputRoot = path.resolve(process.env.MERIDIAN_BROWSER_RESULTS_DIR ?? path.join(root, "../../../artifacts/test-results/browser"));
await mkdir(outputRoot, { recursive: true });
// Unique report directories prevent a stale JSON file from satisfying discovery.
const reportDirectory = await mkdtemp(path.join(outputRoot, "run-"));
const results = [];
const started = performance.now();
let exitCode = 0;

if (hasExplicitFileFilter(args)) {
  exitCode = await runBatch(0, ["run", ...args], []);
} else {
  const allFiles = await findTestFiles(sourceRoot);
  const selectedFiles = shard ? applyShard(allFiles, shard.index, shard.total) : allFiles;
  if (selectedFiles.length === 0) {
    console.error("[dashboard-test-runner] No dashboard test files matched.");
    exitCode = 1;
  }
  const batches = chunk(selectedFiles, batchSize);
  console.log(`[dashboard-test-runner] Running ${selectedFiles.length} test files in ${batches.length} batch(es).`);
  let next = 0;
  // A failure stops new batches from starting; batches already running finish and are reported.
  const runNext = async () => {
    while (!exitCode && next < batches.length) {
      const index = next++;
      const files = batches[index].map((file) => toPosixPath(path.relative(root, file)));
      const code = await runBatch(index, ["run", ...passthroughArgs, ...files], files);
      exitCode ||= code;
    }
  };
  await Promise.all(Array.from({ length: parallelBatches }, runNext));
}

const counts = { passed: 0, failed: 0, skipped: 0, other: 0 };
for (const result of results) {
  for (const key of Object.keys(counts)) counts[key] += result.evidence?.counts[key] ?? 0;
}
const identities = results.flatMap(result => result.evidence?.identities ?? []);
// Diagnostics only: the verdict above already failed these batches.
const failedTestTotal = results.reduce((total, result) => total + (result.failedTestTotal ?? 0), 0);
const failedTestList = results.flatMap(result => result.failedTests ?? []).slice(0, FAILED_TEST_LIMIT);
const summary = { counts, testIdentityDigest: identities.length ? identityDigest(identities) : null,
  testSeconds: (performance.now() - started) / 1000, exitCode, batchSize, workers: 2, parallelBatches,
  shard: shard ?? null,
  commitSha: process.env.GITHUB_SHA, runId: process.env.GITHUB_RUN_ID, runAttempt: process.env.GITHUB_RUN_ATTEMPT,
  cacheHit: process.env.MERIDIAN_DEPENDENCY_CACHE_HIT ?? "not reported", queueSeconds: null, results,
  ...(failedTestTotal ? { failedTests: failedTestList, failedTestTotal } : {}) };
await writeFile(path.join(outputRoot, "summary.json"), JSON.stringify(summary, null, 2) + "\n");
const markdown = ["### Browser test evidence", "", `Tests: ${JSON.stringify(counts)}; test execution: ${summary.testSeconds.toFixed(3)}s`,
  `Run attempt: ${summary.runAttempt ?? "local"}; dependency cache hit: ${summary.cacheHit}`,
  "Queue time is reported separately by ci-metrics.py after the run completes.", "",
  "| Batch | Duration (s) | Result |", "| --- | ---: | --- |",
  ...results.map((r, i) => `| ${i + 1} | ${r.seconds.toFixed(3)} | ${r.error ?? r.exitCode} |`), "",
  ...failedTestsMarkdown(failedTestList, { total: failedTestTotal }),
  "Reproduce: `bash scripts/ci.sh --lane verify-browser`", ""].join("\n");
await writeFile(path.join(outputRoot, "summary.md"), markdown);
if (process.env.GITHUB_STEP_SUMMARY) await appendFile(process.env.GITHUB_STEP_SUMMARY, markdown);
if (process.env.GITHUB_ACTIONS === "true") {
  // Annotation paths are repository-relative so they attach to the file on the pull request.
  const filePrefix = `${toPosixPath(path.relative(path.resolve(root, "../../.."), root))}/`;
  for (const line of failedTestAnnotations(failedTestList, { total: failedTestTotal, filePrefix })) console.log(line);
}
process.exit(exitCode);

async function runBatch(index, vitestArgs, files) {
  const report = path.join(reportDirectory, `batch-${index + 1}.json`);
  const batchStart = performance.now();
  const code = await runVitest([...vitestArgs, "--reporter=default", "--reporter=json", `--outputFile=${report}`]);
  const result = { files, report, seconds: (performance.now() - batchStart) / 1000, exitCode: code };
  let parsed;
  try {
    parsed = JSON.parse(await readFile(report, "utf8"));
    result.evidence = readEvidence(parsed, root, files);
  } catch (error) {
    result.error = error.message;
    result.exitCode ||= 1;
    console.error(`[dashboard-test-runner] Invalid evidence: ${error.message}`);
    const { failures, total } = failedTests(parsed, root);
    if (total) Object.assign(result, { failedTests: failures, failedTestTotal: total });
  }
  // Batch order, not completion order. Indexes are handed out in sequence, so no gap remains.
  results[index] = result;
  return result.exitCode;
}

function parseRunnerArgs(rawArgs) {
  const passthroughArgs = [];
  let shard;

  for (let index = 0; index < rawArgs.length; index += 1) {
    const arg = rawArgs[index];

    if (arg === "--shard") {
      const value = rawArgs[index + 1];
      if (!value) {
        throw new Error("--shard requires a value like 1/4.");
      }

      shard = parseShard(value);
      index += 1;
      continue;
    }

    if (arg.startsWith("--shard=")) {
      shard = parseShard(arg.slice("--shard=".length));
      continue;
    }

    passthroughArgs.push(arg);
  }

  return { passthroughArgs, shard };
}

function parseShard(value) {
  const match = /^(\d+)\/(\d+)$/.exec(value);
  if (!match) {
    throw new Error(`Invalid shard value "${value}". Expected a value like 1/4.`);
  }

  const index = Number.parseInt(match[1], 10);
  const total = Number.parseInt(match[2], 10);
  if (index < 1 || total < 1 || index > total) {
    throw new Error(`Invalid shard value "${value}". Shard index must be between 1 and total.`);
  }

  return { index, total };
}

function hasExplicitFileFilter(rawArgs) {
  for (let index = 0; index < rawArgs.length; index += 1) {
    const arg = rawArgs[index];

    if (arg === "--shard") {
      index += 1;
      continue;
    }

    if (!arg.startsWith("-")) {
      return true;
    }
  }

  return false;
}

function chunk(files, size) {
  const batches = [];
  for (let index = 0; index < files.length; index += size) {
    batches.push(files.slice(index, index + size));
  }

  return batches;
}

function runVitest(vitestArgs) {
  return new Promise((resolve) => {
    const child = spawn(process.execPath, [vitestEntry, ...vitestArgs], {
      cwd: root,
      env: {
        ...process.env,
        NODE_OPTIONS: appendNodeOption(process.env.NODE_OPTIONS, "--max-old-space-size=4096")
      },
      shell: false,
      stdio: parallelBatches > 1 ? ["inherit", "pipe", "pipe"] : "inherit",
      windowsHide: true
    });
    // Overlapping batches print whole, one after another, instead of mixing lines.
    const output = [];
    child.stdout?.on("data", (chunk) => output.push(chunk));
    child.stderr?.on("data", (chunk) => output.push(chunk));

    // "close" follows "exit" once piped output has been read.
    child.on("close", (code, signal) => {
      process.stdout.write(Buffer.concat(output));
      if (signal) {
        console.error(`[dashboard-test-runner] Vitest exited from signal ${signal}.`);
        resolve(1);
        return;
      }

      resolve(code ?? 1);
    });

    child.on("error", (error) => {
      console.error(`[dashboard-test-runner] Failed to start Vitest: ${error.message}`);
      resolve(1);
    });
  });
}

function appendNodeOption(existing, option) {
  if (!existing) {
    return option;
  }

  if (existing.includes(option)) {
    return existing;
  }

  return `${existing} ${option}`;
}
