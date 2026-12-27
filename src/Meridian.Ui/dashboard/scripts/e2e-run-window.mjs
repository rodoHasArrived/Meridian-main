// Run from dashboard after generating contracts. Starts its own loopback fixture server.
// MERIDIAN_CHROMIUM_PATH=/usr/bin/chromium node scripts/e2e-run-window.mjs [screenshot.png]
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { chromium } from "playwright";
import { createServer } from "vite";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";
import { AXE_TAGS } from "./smoke-workstation-a11y.mjs";

const names = ["Alpha", "Beta"];
const runs = names.map(strategyName => ({
  id: `sim-${strategyName.toLowerCase()}`, strategyName, engine: "Meridian Native", mode: "backtest", status: "Completed",
  dataset: "Synthetic", window: "239d", pnl: "0.0%", sharpe: "Not available", lastUpdated: "2025-08-27", notes: "Synthetic research"
}));
const comparisons = runs.map(({ id: runId, strategyName, mode, engine, status }, i) => ({
  runId, strategyName, mode, engine, status, netPnl: 0, totalReturn: 0, finalEquity: 100,
  maxDrawdown: i === 0 ? 100 : 0, sharpeRatio: null, fillCount: 0, lastUpdatedAt: "2025-08-27T00:00:00Z",
  promotionState: "ResearchOnly", hasLedger: false, hasAuditTrail: false
}));

function curve(runId) {
  const alpha = runId === runs[0].id;
  const points = Array.from({ length: 239 }, (_, i) => ({
    date: new Date(Date.UTC(2025, 0, i + 1)).toISOString().slice(0, 10),
    totalEquity: alpha && i === 1 ? 200 : 100, cash: 0, dailyReturn: alpha && i === 1 ? 1 : alpha && i === 2 ? -0.5 : 0,
    drawdownFromPeak: alpha && i > 1 ? 100 : 0, drawdownFromPeakPercent: alpha && i > 1 ? 0.5 : 0
  })).filter((_, i) => alpha || i !== 1);
  return { runId, initialEquity: 100, finalEquity: 100, maxDrawdown: alpha ? 100 : 0,
    maxDrawdownPercent: alpha ? 0.5 : 0, maxDrawdownRecoveryDays: 0, sharpeRatio: 0, sortinoRatio: 0, points };
}

async function exercise(page, base) {
  const commands = [];
  const failures = [];
  page.on("pageerror", error => failures.push(error.message));
  await page.route("**/api/**", route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path === "/api/workstation/strategy") return route.fulfill({ json: { metrics: [], runs } });
    if (path.startsWith("/api/workstation/runs/")) {
      commands.push([request.method(), path, request.postDataJSON()]);
      if (path.endsWith("/compare")) return route.fulfill({ json: comparisons });
      if (path.endsWith("/equity-curve")) return route.fulfill({ json: curve(path.split("/").at(-2)) });
      return route.abort();
    }
    return route.continue();
  });
  await page.goto(`${base}/workstation/strategy/promotions`);
  for (const name of names) {
    await page.getByRole("checkbox", { name: `Select ${name} for compare and diff`, exact: true }).click();
  }
  await page.getByRole("button", { name: /^Compare 2 runs: Alpha, Beta$/i }).click();
  const curves = page.getByRole("region", { name: "Compared run curves" });
  await curves.waitFor();
  const jump = page.getByRole("button", { name: "Inspect comparison", exact: true });
  await jump.click();
  assert(await page.getByRole("group", { name: "Run comparison", exact: true }).evaluate(el => document.activeElement === el));
  const peak = curves.getByRole("button", { name: /Inspect Alpha peak/ });
  await peak.press("Enter");
  await curves.getByText("Carried from 2025-01-01", { exact: true }).waitFor();
  const chart = curves.getByRole("slider", { name: "Move crosshair: Equity index" });
  const peer = curves.getByRole("slider", { name: "Move crosshair: Drawdown" });
  await chart.press("ArrowRight");
  assert.equal(await peer.getAttribute("aria-valuetext"), "2025-01-03");
  await chart.press("Enter");
  assert.match(await curves.getByRole("table", { name: "Run evidence on 2025-01-03" }).innerText(), /-50.00%/);
  const all = curves.getByRole("slider", { name: "Inspect all comparison dates" });
  await all.press("Home");
  for (let i = 0; i < 3; i++) await all.press("ArrowRight");
  assert.equal(await all.getAttribute("aria-valuetext"), "2025-01-04");
  await curves.getByText(/between plotted dates/).waitFor();
  await all.press("End");
  assert.equal(await all.getAttribute("aria-valuetext"), "2025-08-27");
  await curves.locator("summary").click();
  await curves.getByText(/sim-beta/).waitFor();
  await curves.locator("summary").click();
  await page.getByRole("button", { name: "Back to selection", exact: true }).click();
  assert(await jump.evaluate(el => document.activeElement === el));
  await jump.click();
  await peak.click();
  await page.evaluate(() => document.fonts.ready);
  if (process.argv[2]) await curves.screenshot({ path: process.argv[2] });
  await page.addScriptTag({ path: createRequire(import.meta.url).resolve("axe-core/axe.min.js") });
  for (const [width, height] of [[1366, 900], [1024, 768], [820, 640]]) {
    await page.setViewportSize({ width, height });
    await page.waitForFunction(() => document.body.scrollWidth <= window.innerWidth);
    const checks = await curves.evaluate(async (el, tags) => {
      const result = await window.axe.run(el, { preload: false, runOnly: { type: "tag", values: tags } });
      return { overflow: el.scrollWidth - el.clientWidth, violations: result.violations.map(v => v.id),
        passes: result.passes.length, incomplete: result.incomplete.map(v => v.id) };
    }, AXE_TAGS);
    console.log(width, checks);
    assert.equal(checks.overflow, 0);
    assert.deepEqual(checks.violations, []);
  }
  assert.deepEqual(commands, [
    ["POST", "/api/workstation/runs/compare", { runIds: runs.map(run => run.id) }],
    ...runs.map(run => ["GET", `/api/workstation/runs/${run.id}/equity-curve`, null])
  ]);
  assert.deepEqual(failures, []);
}

process.env.MERIDIAN_DEV_MODE = process.env.VITE_MERIDIAN_DEV_MODE = "fixture-only";
const server = await createServer({ server: { host: "127.0.0.1", port: 0, open: false } });
let browser;
try {
  await server.listen();
  browser = await chromium.launch(chromiumLaunchOptions());
  const page = await browser.newPage({ viewport: { width: 1366, height: 900 }, reducedMotion: "reduce" });
  await exercise(page, `http://127.0.0.1:${server.httpServer.address().port}`);
  console.log("Shared-window comparison passed.");
} finally {
  await browser?.close();
  await server.close();
}
