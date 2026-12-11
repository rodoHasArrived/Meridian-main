#!/usr/bin/env node
/**
 * Real security-detail screen and HTTP adapters in Chromium; deterministic synthetic responses
 * at the HTTP edge. Server arithmetic and persistence are verified by the corresponding .NET
 * and PostgreSQL tests. This check never contacts a financial provider or posts accounting.
 *
 * node scripts/e2e-bond-position-valuation.mjs [--port 5191] [--screenshot-dir <directory>]
 */
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import fs from "node:fs/promises";
import path from "node:path";
import process from "node:process";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";
import { bondValuationFixture, bondValuationQuery, retainedBondValuationFixture } from "../src/test/asset-market-valuation-fixture.ts";

const directory = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const args = new Map();
for (let index = 2; index < process.argv.length; index += 2) args.set(process.argv[index], process.argv[index + 1]);
const port = Number(args.get("--port") ?? 5191);
const screenshots = args.get("--screenshot-dir");
const url = `http://127.0.0.1:${port}/workstation`;
const securityId = bondValuationFixture.securityId;
const route = `/api/workstation/assets/${securityId}/market-valuation`;
const { positionId, ledgerBookId, accountId, economicStateId, economicStateVersion, valuationDate } = bondValuationQuery;

const operations = {
  subject: { securityId, displayName: "Synthetic USD fixed-rate bullet", assetClass: "Bond", primaryIdentifier: "SYNTHETIC", operationalProfile: [] },
  bookPositions: [{
    positionId, securityId, roleId: "synthetic-holder", positionSide: "Long", status: "Active", effectiveFrom: "2026-01-01", version: 1,
    primaryAccountId: "Assets:Bonds", evidenceLinks: [],
    bookContext: { ledgerBookId, fundProfileId: "fund-1", fundStructureNodeId: accountId, fundStructureNodeKind: "Account", displayName: "Synthetic GAAP book", baseCurrency: "USD", accountingBasis: "Gaap", accountingPolicyId: "synthetic-policy", accountingPolicyVersion: "1" },
    currentEconomicState: { economicStateId, positionId, asOfDate: valuationDate, currency: "USD", version: economicStateVersion, quantity: 1000000, carryingAmount: 970000, settlementDate: "2026-01-02", evidenceLinks: [] }
  }],
  termsHistory: [], lifecycleEvents: [], cashFlowProjectionRuns: [], projectedCashFlows: [], actualActivity: [], reconciliationRuns: [], reconciliationResults: [], ledgerProjections: [], workflowAudit: []
};

function backend() {
  let current = structuredClone(bondValuationFixture);
  let retained = null;
  const reads = [];
  const writes = [];
  return {
    reads, writes,
    correct() {
      current = { ...current, calculationId: "c".repeat(64), price: "99.00", marketValue: "1005000.00", unrealizedPnl: "20000.00", selectionReceiptId: "receipt-2", observedAsOf: "2026-04-01T17:00:00Z", knowledgeAsOf: "2026-04-01T19:00:00Z", bondExplanation: { ...current.bondExplanation, cleanMarketValue: "990000.00", dirtyMarketValue: "1005000.00", marketOverBookDifference: "20000.00", observationRevision: null } };
    },
    removeCompatibleAccrued() {
      current = { ...bondValuationFixture, status: "Partial", unrealizedPnl: null, bondExplanation: { ...bondValuationFixture.bondExplanation, completeness: "Partial", accruedInterestCarryingAmount: null, comparableCarryingValue: null, marketOverBookDifference: null }, blockers: [{ code: "MissingAccruedInterestCarrying", metric: "UnrealizedPnl", reason: "Provide a compatible retained accrued-interest balance for this settlement and accounting scope." }] };
    },
    handle(method, target, body) {
      const pathname = target.pathname;
      if (method === "GET" && pathname === `/api/workstation/security-master/securities/${securityId}`) return { securityId, displayName: "Synthetic USD fixed-rate bullet", status: "Active", classification: { assetClass: "Bond", subType: "FixedRate", primaryIdentifierKind: "CUSIP", primaryIdentifierValue: "SYNTHETIC" }, economicDefinition: { currency: "USD", version: 3, effectiveFrom: "2026-01-01", effectiveTo: null } };
      if (method === "GET" && pathname === `/api/workstation/assets/${securityId}/operations`) return operations;
      if (method === "GET" && pathname === route) {
        const query = Object.fromEntries(target.searchParams);
        reads.push(query);
        assert.equal(query.settlementDate, "2026-04-01", "valuation settlement is explicit, not the acquisition settlement");
        assert.equal(query.economicStateId, economicStateId);
        assert.equal(query.accountId, accountId);
        assert.equal(query.ledgerBookId, ledgerBookId);
        return current;
      }
      if (pathname === `${route}/retained` && method === "POST") {
        writes.push(body);
        assert.deepEqual(body, { valuation: { securityId, ...bondValuationQuery, selectionReceiptId: bondValuationFixture.selectionReceiptId }, expectedCalculationId: bondValuationFixture.calculationId });
        retained = structuredClone(retainedBondValuationFixture);
        return retained;
      }
      if (method === "GET" && pathname.startsWith(`${route}/retained`)) {
        assert.deepEqual(Object.fromEntries(target.searchParams), { positionId, ledgerBookId, accountId }, "reopen is scoped independently of current economic state");
        return pathname === `${route}/retained` ? (retained ? [retained] : []) : retained;
      }
      return undefined;
    }
  };
}

async function metric(panel, label, expected) {
  const row = panel.locator("dl > div").filter({ has: panel.page().getByText(label, { exact: true }) });
  await row.locator("dd").filter({ hasText: expected }).waitFor();
  assert.equal((await row.locator("dd").innerText()).trim(), expected);
}

async function verify(browser) {
  const page = await browser.newPage({ viewport: { width: 1440, height: 1100 } });
  page.setDefaultTimeout(30000);
  const failures = [];
  page.on("pageerror", error => failures.push(error.message));
  const mock = backend();
  await page.route("**/api/**", async intercepted => {
    const request = intercepted.request();
    const target = new URL(request.url());
    try {
      const body = request.postData() ? JSON.parse(request.postData()) : null;
      const response = mock.handle(request.method(), target, body);
      if (response !== undefined) return intercepted.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(response) });
      // Unrelated server sections remain unavailable; they cannot substitute demo financial data.
      if (target.pathname.includes(securityId)) return intercepted.fulfill({ status: 404, contentType: "application/json", body: JSON.stringify({ title: "Not provided by this synthetic fixture" }) });
      return intercepted.continue();
    } catch (error) {
      failures.push(`${request.method()} ${target.pathname}: ${error.message}`);
      return intercepted.fulfill({ status: 500, contentType: "application/json", body: JSON.stringify({ title: error.message }) });
    }
  });

  await page.goto(`${url}/accounting/security-master/detail?securityId=${securityId}`, { waitUntil: "domcontentloaded" });
  const panel = page.getByRole("region", { name: "Market valuation", exact: true });
  await panel.getByText("Choose a valuation settlement date to calculate, or reopen a retained result.").waitFor();
  assert.equal(mock.reads.length, 0);
  assert.equal(await panel.getByLabel("Valuation settlement date").inputValue(), "");
  await panel.getByLabel("Valuation settlement date").fill("2026-04-01");
  await metric(panel, "Clean market value · USD", "980,000.00");
  await metric(panel, "Settlement accrued interest · USD", "15,000.00");
  await metric(panel, "Dirty market value · USD", "995,000.00");
  await metric(panel, "Principal carrying amount · USD", "970,000.00");
  await metric(panel, "Recorded accrued-interest carrying amount · USD", "15,000.00");
  await metric(panel, "Comparable carrying value · USD", "985,000.00");
  await metric(panel, "Market-over-book difference · USD", "10,000.00");
  assert.equal(await panel.getByText("25,000.00", { exact: true }).count(), 0);
  await panel.getByRole("button", { name: "Retain calculation", exact: true }).click();
  await panel.getByText("Retained calculation saved.", { exact: false }).waitFor();
  assert.equal(mock.writes.length, 1);

  mock.correct();
  await panel.getByRole("button", { name: "Recalculate from current inputs" }).click();
  await metric(panel, "Market-over-book difference · USD", "20,000.00");
  await panel.getByRole("button", { name: "Load retained valuations" }).click();
  await panel.getByRole("button", { name: `Reopen valuation ${bondValuationFixture.calculationId}` }).click();
  await metric(panel, "Market-over-book difference · USD", "10,000.00");
  await panel.getByText("Valuation calculation and source evidence", { exact: true }).click();
  await metric(panel, "Observation revision", "Unavailable");
  await metric(panel, "Price selection receipt", "receipt-1");
  await metric(panel, "Price", "98.00");
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, "no horizontal page overflow at 1440px");
  await panel.getByText("Valuation calculation and source evidence", { exact: true }).click();
  if (screenshots) await panel.screenshot({ path: path.join(screenshots, "bond-valuation-retained-1440.png") });

  mock.removeCompatibleAccrued();
  await panel.getByRole("button", { name: "Recalculate from current inputs" }).click();
  await metric(panel, "Recorded accrued-interest carrying amount · USD", "Unavailable");
  await metric(panel, "Comparable carrying value · USD", "Unavailable");
  await metric(panel, "Market-over-book difference · USD", "Unavailable");
  await metric(panel, "Dirty market value · USD", "995,000.00");
  await panel.getByText(/Provide a compatible retained accrued-interest balance/).waitFor();
  assert.equal(await panel.getByText("Showing the original retained result.", { exact: false }).count(), 0, "current preview is never labeled as the original retained result");
  await page.setViewportSize({ width: 1280, height: 900 });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, "no horizontal page overflow at 1280px");
  if (screenshots) await panel.screenshot({ path: path.join(screenshots, "bond-valuation-unavailable-1280.png") });
  assert.deepEqual(failures, [], "no page exceptions or HTTP contract assertion failures");
  await page.close();
}

let server;
let browser;
const logs = [];
try {
  if (screenshots) await fs.mkdir(screenshots, { recursive: true });
  server = spawn(process.execPath, ["node_modules/vite/bin/vite.js", "--host", "127.0.0.1", "--port", String(port), "--strictPort"], { cwd: directory, stdio: ["ignore", "pipe", "pipe"], detached: process.platform !== "win32" });
  server.stdout.on("data", chunk => logs.push(chunk.toString()));
  server.stderr.on("data", chunk => logs.push(chunk.toString()));
  let ready = false;
  let waitingFor = "server startup";
  for (let attempt = 0; attempt < 60; attempt++) {
    try {
      const response = await fetch(`${url}/`);
      if (response.status >= 200 && response.status < 500) { ready = true; break; }
      waitingFor = `HTTP ${response.status}`;
    } catch (error) { waitingFor = String(error); }
    if (server.exitCode !== null || server.signalCode !== null) throw new Error(`Local Vite server exited: ${server.exitCode ?? server.signalCode}`);
    await new Promise(resolve => setTimeout(resolve, 500));
  }
  assert.equal(ready, true, `local workstation dev server starts: ${waitingFor}`);
  browser = await chromium.launch(chromiumLaunchOptions());
  await verify(browser);
  console.log("PASS rendered bond valuation: explicit settlement; seven USD amounts; receipt-pinned retention; price correction; original reopen; unavailable carrying; responsive layout.");
} catch (error) {
  console.error(logs.join("").split("\n").slice(-20).join("\n"));
  console.error(error.stack ?? error);
  process.exitCode = 1;
} finally {
  await browser?.close();
  if (server && server.exitCode === null) {
    if (process.platform !== "win32") process.kill(-server.pid, "SIGTERM");
    else server.kill("SIGTERM");
  }
}
