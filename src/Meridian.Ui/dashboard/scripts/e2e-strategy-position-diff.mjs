// Render the Strategy workstation in Chromium with isolated synthetic HTTP evidence.
// Run from the dashboard directory: MERIDIAN_CHROMIUM_PATH=/usr/bin/chromium node scripts/e2e-strategy-position-diff.mjs
import assert from "node:assert/strict";
import { chromium } from "playwright";
import { createServer } from "vite";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";

process.env.MERIDIAN_DEV_MODE = "fixture-only";
const server = await createServer({ server: { host: "127.0.0.1", port: 0, hmr: false, watch: null }, logLevel: "error" });
const snapshots = { hasPortfolio: true, hasLedger: false, hasCashFlow: false, hasFills: false, hasAuditTrail: false };
const runs = ["base", "target"].map(id => ({
  id, strategyName: `Synthetic ${id}`, mode: "backtest", engine: "MeridianNative", status: "Completed",
  dataset: "Synthetic", window: "2026-01", pnl: "40", sharpe: "Unavailable", lastUpdated: "2026-01-31", notes: ""
}));
const retainedScope = { asOf: "2026-01-31T16:00:00Z", ledgerCurrency: "USD", quantityUnit: "shares" };
const diff = {
  baseRunId: "base", targetRunId: "target", baseStrategyName: "Synthetic base", targetStrategyName: "Synthetic target",
  baseArtifactCompleteness: snapshots, targetArtifactCompleteness: snapshots, baseMode: "Backtest", targetMode: "Backtest",
  baseEngine: "MeridianNative", targetEngine: "MeridianNative", compatibilityWarnings: [], parameterChanges: [],
  metrics: {
    netPnlDelta: null, totalReturnDelta: null, fillCountDelta: null, baseNetPnl: null, targetNetPnl: null,
    baseTotalReturn: null, targetTotalReturn: null
  },
  addedPositions: [{
    symbol: "ADDED", changeType: "Added", baseQuantity: 0, targetQuantity: 0, basePnl: 0, targetPnl: 0,
    baseObservation: null, targetObservation: { ...retainedScope, totalPnl: "0", quantity: "0", averageCostBasis: "0", realizedPnl: "0", unrealizedPnl: "0" },
    changedFields: []
  }],
  removedPositions: [], modifiedPositions: [{
    symbol: "SYN", changeType: "Modified", baseQuantity: 4, targetQuantity: 4, basePnl: 40, targetPnl: 40,
    baseObservation: { ...retainedScope, totalPnl: "40", quantity: "4", averageCostBasis: "100", realizedPnl: "10", unrealizedPnl: "30" },
    targetObservation: { ...retainedScope, totalPnl: "40", quantity: "4", averageCostBasis: "100", realizedPnl: "25", unrealizedPnl: "15" },
    changedFields: ["realizedPnl", "unrealizedPnl"]
  }]
};

let browser;
try {
  await server.listen();
  const { port } = server.httpServer.address();
  browser = await chromium.launch(chromiumLaunchOptions());
  const page = await browser.newPage({ viewport: { width: 1366, height: 768 } });
  page.setDefaultTimeout(20000);
  const requests = [];
  const unexpectedWrites = [];
  const origin = `http://127.0.0.1:${port}`;
  await page.route("**/*", async route => {
    const request = route.request();
    const url = new URL(request.url());
    if (url.origin !== origin) return route.abort("blockedbyclient");
    const { pathname } = url;
    if (pathname === "/api/workstation/strategy" && request.method() === "GET")
      return route.fulfill({ json: { metrics: [], runs } });
    if (pathname === "/api/workstation/runs/diff" && request.method() === "POST") {
      requests.push(request.postDataJSON());
      return route.fulfill({ json: diff });
    }
    if (request.method() !== "GET") {
      unexpectedWrites.push(pathname);
      return route.fulfill({ status: 405 });
    }
    return route.continue();
  });
  await page.goto(`${origin}/workstation/strategy/promotions`);
  for (const run of runs) {
    const checkbox = page.getByRole("checkbox", { name: new RegExp(`Select ${run.strategyName}.*for compare and diff`, "i") });
    await checkbox.focus();
    await checkbox.press("Space");
  }
  await page.getByRole("button", { name: /diff 2 runs/i }).press("Enter");
  await page.getByRole("region", { name: /selected position diff detail for ADDED/i }).waitFor();
  const row = page.getByRole("row", { name: /Inspect SYN modified position diff/i });
  await row.focus();
  await row.press("Enter");
  const detail = page.getByRole("region", { name: /selected position diff detail for SYN/i });
  await detail.waitFor();
  const observations = detail.getByRole("table", { name: "Retained position observations" });
  for (const [label, base, target] of [
    ["Realized P&L", "10", "25"], ["Unrealized P&L", "30", "15"], ["Total P&L", "40", "40"],
    ["Ledger currency", "USD", "USD"], ["Quantity", "4 shares", "4 shares"]
  ]) {
    const field = observations.getByRole("row").filter({ has: page.getByText(label, { exact: true }) });
    const amounts = await field.getByRole("cell").allTextContents();
    assert.deepEqual(amounts.slice(-2), [base, target], label);
  }
  assert.match(await detail.innerText(), /currency is unverified/i);
  assert.equal(await detail.evaluate(element => element.contains(document.activeElement)), true);
  await page.keyboard.press("Escape");
  assert.equal(await row.evaluate(element => element.contains(document.activeElement)), true);
  const rightEdge = await detail.evaluate(element => element.getBoundingClientRect().right);
  const targetHeader = await observations.getByRole("columnheader", { name: "Target" }).boundingBox();
  assert.ok(targetHeader && targetHeader.x + targetHeader.width <= rightEdge + 1, "Inspector must show the Target column.");
  assert.deepEqual(requests, [{ baseRunId: "base", targetRunId: "target" }]);
  assert.deepEqual(unexpectedWrites, []);
  if (process.env.MERIDIAN_DIFF_SCREENSHOT) {
    // Include the full inspector in the capture without the workstation's fixed footer obscuring it.
    await page.setViewportSize({ width: 1440, height: 1250 });
    await detail.evaluate(element => element.scrollIntoView({ block: "center" }));
    await detail.screenshot({ path: process.env.MERIDIAN_DIFF_SCREENSHOT });
  }
  console.log("PASS: keyboard run selection, ordered diff request, retained position detail and no financial writes.");
} finally {
  await browser?.close();
  await server.close();
}
