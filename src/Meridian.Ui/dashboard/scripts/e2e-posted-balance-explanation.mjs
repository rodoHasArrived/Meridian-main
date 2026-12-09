#!/usr/bin/env node
/* global process, URLSearchParams, fetch, setTimeout, URL, document, window, console, requestAnimationFrame */
/**
 * Synthetic browser acceptance for the existing Trial balance → Explain change workflow.
 * Runs the real application in Chromium; only the HTTP edge supplies synthetic ledger records.
 * Server scope/authority and financial calculations are tested separately by the .NET endpoint tests.
 * Usage: MERIDIAN_CHROMIUM_PATH=/path/to/chromium node scripts/e2e-posted-balance-explanation.mjs
 *        [--port 5217] [--screenshot-dir /absolute/path]
 */
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import fs from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";
import { POSTED_EXPLANATION_SCOPE as scope, postedComparisonOnlyFixture, postedExplanationFixture } from "../src/test/posted-explanation-fixtures.ts";

const dashboard = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const args = process.argv.slice(2);
const option = (name, fallback) => args.includes(name) ? args[args.indexOf(name) + 1] : fallback;
const port = Number(option("--port", "5217"));
const screenshotDir = option("--screenshot-dir", null);
const origin = `http://127.0.0.1:${port}`;
const query = new URLSearchParams({ view: "trial-balance", ledgerBookId: scope.bookId, periodId: scope.periodId, comparison: "closing" });
const url = `${origin}/workstation/accounting/ledger?${query}`;
const fixture = postedExplanationFixture();
const book = { ledgerBookId: scope.bookId, fundProfileId: scope.fundProfileId, fundStructureNodeId: "synthetic-fund",
  fundStructureNodeKind: "Fund", displayName: fixture.bookName, baseCurrency: "USD", createdAt: scope.asOf,
  updatedAt: scope.asOf, accountingBasis: "Primary", accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "1" };
const periods = [fixture.current, fixture.baseline].map((period, index) => ({ periodId: period.periodId,
  ledgerBookId: scope.bookId, fiscalYear: 2026, periodNo: 12 - index, label: period.label,
  startDate: period.periodStart, endDate: period.periodEnd, status: period.status, openedAt: "2026-11-01T00:00:00Z",
  closedAt: index ? "2026-12-01T00:00:00Z" : null, version: 1, accountingBasis: "Primary" }));
const trialBalance = [
  ["Cash", "Asset", 42850, 70150, -27300], ["Investments", "Asset", 70000, 40000, 30000],
  ["Investment income", "Revenue", 0, 2500, 2500], ["Custody fees", "Expense", 150, 0, 150],
  ["Unallocated receipts", "Liability", 0, 350, 350]
].map(([accountName, accountType, debitTotal, creditTotal, balance]) => ({ accountName, accountType,
  debitTotal, creditTotal, balance, entryCount: accountName === "Cash" ? 5 : 1, symbol: null,
  financialAccountId: accountName === "Cash" ? "synthetic-usd-cash" : null, accountingBasis: "Primary" }));
const journals = fixture.explanation.entries.map(entry => {
  const amount = Number(entry.change); // Small exact synthetic values for the pre-existing numeric journal DTO only.
  const line = { entryId: entry.entryId, journalEntryId: entry.journalEntryId, accountName: "Cash", accountType: "Asset",
    symbol: null, financialAccountId: "synthetic-usd-cash", debit: Math.max(amount, 0), credit: Math.max(-amount, 0),
    description: entry.description, dimensions: null, accountingBasis: "Primary" };
  return { journalEntryId: entry.journalEntryId, periodId: scope.periodId, ledgerBookId: scope.bookId,
    timestamp: entry.recordedAtUtc, description: entry.description, totalDebits: Math.abs(amount),
    totalCredits: Math.abs(amount), isBalanced: true, accountingBasis: "Primary", lines: [line, { ...line,
      entryId: `${entry.entryId.slice(0, -1)}9`, accountName: "Synthetic counterpart", accountType: "Equity",
      financialAccountId: null, debit: line.credit, credit: line.debit }] };
});

async function waitUntilReady() {
  const deadline = Date.now() + 60_000;
  while (Date.now() < deadline) {
    try { if ((await fetch(origin)).ok) return; } catch { /* Vite is still starting. */ }
    await new Promise(resolve => setTimeout(resolve, 300));
  }
  throw new Error("Synthetic workstation did not start within 60 seconds.");
}

let browser;
const logs = [];
const browserFailures = [];
const server = spawn(process.platform === "win32" ? "npm.cmd" : "npm", ["run", "dev", "--", "--port", String(port), "--strictPort"], {
  cwd: dashboard, env: { ...process.env, BROWSER: "none", MERIDIAN_DEV_MODE: "fixture-only", VITE_MERIDIAN_DEV_MODE: "fixture-only" },
  stdio: ["ignore", "pipe", "pipe"], detached: process.platform !== "win32"
});
server.stdout.on("data", data => logs.push(data.toString()));
server.stderr.on("data", data => logs.push(data.toString()));
try {
  await waitUntilReady();
  if (screenshotDir) await fs.mkdir(screenshotDir, { recursive: true });
  browser = await chromium.launch(chromiumLaunchOptions());
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, reducedMotion: "reduce", acceptDownloads: true });
  const page = await context.newPage();
  page.on("requestfailed", request => browserFailures.push({ url: request.url(), failure: request.failure() }));
  page.on("response", response => { if (response.request().isNavigationRequest()) browserFailures.push({ navigation: response.url(), status: response.status(), headers: response.headers() }); });
  const exceptions = [];
  const explanationRequests = [];
  const writes = [];
  let stale = false;
  page.on("pageerror", error => exceptions.push(error.message));
  await context.route("**/api/**", async route => {
    const request = route.request();
    const parsed = new URL(request.url());
    const pathname = parsed.pathname;
    const json = body => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    if (pathname.startsWith("/api/ledger/") && request.method() !== "GET") {
      writes.push(`${request.method()} ${pathname}`);
      return route.fulfill({ status: 405, contentType: "application/json", body: JSON.stringify({ message: "Synthetic explanation is read-only." }) });
    }
    if (pathname === "/api/ledger/books") return json([book]);
    if (pathname === "/api/ledger/periods") return json(periods);
    if (pathname.endsWith("/trial-balance") && pathname.startsWith("/api/ledger/periods/")) return json(trialBalance);
    if (pathname.endsWith("/journal-entries") && pathname.startsWith("/api/ledger/periods/")) return json(journals);
    if (pathname.endsWith("/pnl-summary")) return json({ periodId: scope.periodId, ledgerBookId: scope.bookId,
      fiscalYear: 2026, periodNo: 12, label: "December 2026", totalRevenue: 2500, totalExpenses: 150, netIncome: 2350,
      periodOnPeriodVariance: null, openBreakCount: 0, signoffStatus: "Pending", completedAt: scope.asOf,
      revenueLines: [trialBalance[2]], expenseLines: [trialBalance[3]], accountingBasis: "Primary" });
    if (pathname === `/api/ledger/books/${scope.bookId}/periods/${scope.periodId}/comparison`) {
      if (!parsed.searchParams.has("explainAccountKey")) return json(postedComparisonOnlyFixture());
      explanationRequests.push(Object.fromEntries(parsed.searchParams));
      const result = postedExplanationFixture();
      if (stale) {
        result.explanation = { ...result.explanation, status: "StalePopulation", reason: "The retained population changed. Refresh the comparison.",
          explanationHash: null, priorBalance: null, currentBalance: null, change: null, classifiedChange: null,
          unclassifiedChange: null, reconciliationResidual: null, arithmeticReconciled: false, missingEvidenceCount: 0,
          unclassifiedEntryCount: 0, cancelledInheritedEntryCount: 0, totalEntryCount: 0, drivers: [], entries: [] };
      }
      return json(result);
    }
    if (pathname.startsWith("/api/workstation/tables/") && pathname.endsWith("/views")) return json([]);
    return route.continue(); // Other shell routes use the existing fixture-only development server.
  });
  await page.goto(url, { waitUntil: "domcontentloaded" });
  const trigger = page.getByRole("button", { name: "Explain change for Cash", exact: true });
  await trigger.waitFor({ timeout: 60_000 });
  await trigger.focus();
  await page.keyboard.press("Enter");
  const panel = page.getByRole("region", { name: "Explain change · Cash" });
  await panel.getByText("Arithmetic reconciled", { exact: true }).waitFor({ timeout: 30_000 });
  assert.equal(await panel.getByRole("heading", { name: "Explain change · Cash" }).evaluate(element => document.activeElement === element), true, "opening transfers keyboard focus");
  assert.match(await panel.innerText(), /Recorded classification incomplete/);
  assert.match(await panel.innerText(), /Independent evidence verification: not performed/);
  assert.match(await panel.innerText(), /72,700.00 USD/);
  const detailRail = page.getByRole("region", { name: "Trial-balance detail scroll area", exact: true });
  await detailRail.getByText("Selected-period movement", { exact: true }).waitFor();
  const detailText = await detailRail.innerText();
  assert.match(detailText, /27,300/);
  assert.match(detailText, /Net credit movement/);
  assert.match(detailText, /Selected-period movement excludes opening balances/);
  assert.match(detailText, /Closing balances vs prior close for cumulative balances/);
  assert.doesNotMatch(detailText, /Credit \/ payable|Debit \/ asset/);
  assert.match(await panel.innerText(), /27,650.00/);
  assert.match(await panel.innerText(), /5 contributing postings · 1 unclassified · 1 without retained evidence references/);
  assert.ok(explanationRequests.length > 0);
  // React's development StrictMode can restart an aborted effect; every request must retain scope.
  for (const request of explanationRequests) {
    assert.equal(request.expectedPopulationHash, scope.populationHash);
    assert.equal(request.explainAccountKey, scope.accountKey);
    assert.equal(request.asOf, scope.asOf);
    assert.equal(request.baselinePeriodId, scope.baselinePeriodId);
    assert.equal(request.measure, "ClosingBalances");
  }
  await panel.getByRole("button", { name: "Inspect postings for SecuritySold", exact: true }).click();
  await panel.getByRole("heading", { name: "Postings · SecuritySold", exact: true }).waitFor();
  assert.equal(await panel.getByRole("link", { name: "Open journal and amount proof", exact: true }).count(), 1);
  const proof = panel.getByRole("link", { name: "Open journal and amount proof", exact: true });
  assert.match(await proof.getAttribute("href"), /journalEntryId=00000000-0000-0000-0000-000000000902/);
  await panel.getByText("1 retained reference · posting identity", { exact: true }).click();
  assert.match(await panel.innerText(), /evidence:\/\/synthetic\/2/);
  const downloadPromise = page.waitForEvent("download");
  await panel.getByRole("button", { name: "Export analysis JSON", exact: true }).click();
  const download = await downloadPromise;
  const receipt = JSON.parse(await fs.readFile(await download.path(), "utf8"));
  assert.equal(receipt.response.explanation.currentBalance, "72700");
  assert.equal(receipt.response.explanation.entries.length, 5, "export preserves complete supported source cut after filtering");
  assert.equal(receipt.request.expectedPopulationHash, scope.populationHash);
  assert.equal(receipt.response.explanation.evidenceVerification, "NotPerformed");
  await panel.getByRole("button", { name: "Show all contributing postings", exact: true }).click();
  await page.addScriptTag({ path: path.join(dashboard, "node_modules/axe-core/axe.min.js") });
  const accessibility = await panel.evaluate(async element => window.axe.run(element, { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21aa"] } }));
  if (accessibility.violations.length) console.error(JSON.stringify(accessibility.violations, null, 2));
  assert.deepEqual(accessibility.violations.map(item => ({ id: item.id, impact: item.impact, nodes: item.nodes.length })), [], "explanation has no automated WCAG A/AA violations");
  for (const viewport of [{ width: 1440, height: 900 }, { width: 1366, height: 768 }]) {
    await page.setViewportSize(viewport);
    await panel.getByRole("heading", { name: "Explain change · Cash", exact: true }).scrollIntoViewIfNeeded();
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1), true, "no document horizontal overflow");
    const explanationBounds = await panel.boundingBox();
    const detailBounds = await page.getByRole("region", { name: "Trial-balance detail scroll area", exact: true }).boundingBox();
    assert.ok(explanationBounds && detailBounds, "explanation and existing detail rail remain visible");
    assert.ok(detailBounds.x + detailBounds.width <= viewport.width + 1,
      `existing detail rail fits within the desktop viewport: ${JSON.stringify({ viewport, detailBounds })}`);
    assert.ok(explanationBounds.x + explanationBounds.width <= detailBounds.x + 1, "explanation does not overlap the existing detail rail");
    if (screenshotDir) await page.screenshot({ path: path.join(screenshotDir, `posted-explanation-${viewport.width}.png`), fullPage: true });
  }
  await panel.getByRole("button", { name: "Close explanation", exact: true }).click();
  assert.equal(await trigger.evaluate(element => document.activeElement === element), true, "closing restores keyboard focus");
  await trigger.click();
  await panel.getByText("Arithmetic reconciled", { exact: true }).waitFor();
  await panel.getByRole("link", { name: "Open journal and amount proof", exact: true }).nth(1).click();
  await page.getByText("Synthetic sale settlement", { exact: true }).first().waitFor();
  assert.match(page.url(), /journalEntryId=00000000-0000-0000-0000-000000000902/);
  stale = true;
  await page.goto(url, { waitUntil: "domcontentloaded" });
  await trigger.click();
  await panel.getByText("The retained population changed. Refresh the comparison.", { exact: true }).waitFor();
  assert.equal(await panel.getByText("Arithmetic reconciled", { exact: true }).count(), 0);
  assert.equal(await panel.getByRole("button", { name: "Export analysis JSON", exact: true }).count(), 0);
  await panel.getByRole("button", { name: "Refresh comparison", exact: true }).click();
  assert.equal(await panel.count(), 0);
  assert.deepEqual(writes, [], "explanation navigation issues no financial writes");
  assert.deepEqual(exceptions, [], "rendered workflow has no uncaught browser exceptions");
  console.log(JSON.stringify({ result: "PASS", scope: "synthetic HTTP-edge browser workflow", viewports: ["1440x900", "1366x768"],
    checks: ["existing route", "pinned scope", "keyboard focus", "exact bridge", "period movement distinct from closing balance", "unclassified evidence", "driver drill-down", "source references", "complete JSON receipt", "journal navigation", "stale recovery", "read-only", "WCAG A/AA"],
    accessibilityViolations: 0, explanationRequests: explanationRequests.length, financialWrites: writes.length, uncaughtExceptions: exceptions.length }, null, 2));
} catch (error) {
  console.error(error);
  console.error(JSON.stringify(browserFailures, null, 2));
  console.error(logs.slice(-12).join(""));
  process.exitCode = 1;
} finally {
  await browser?.close();
  if (server.exitCode === null) {
    try { process.kill(-server.pid, "SIGTERM"); } catch { server.kill("SIGTERM"); }
  }
}
