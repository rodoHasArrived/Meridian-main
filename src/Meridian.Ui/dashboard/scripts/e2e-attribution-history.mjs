// Run from the dashboard: MERIDIAN_CHROMIUM_PATH=/usr/bin/google-chrome node scripts/e2e-attribution-history.mjs
import assert from "node:assert/strict";
import { chromium } from "playwright";
import { createServer } from "vite";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";

process.env.MERIDIAN_DEV_MODE = process.env.VITE_MERIDIAN_DEV_MODE = "fixture-only";
const server = await createServer({ server: { host: "127.0.0.1", port: 0, hmr: false, watch: null }, logLevel: "error" });
const comparison = (historic) => ({
  status: "Ready", reason: null, subject: "Synthetic Strategy", currency: null,
  current: historic
    ? { label: "Sep 2026 (partial)", start: "2026-09-01", end: "2026-09-12", isPartial: true }
    : { label: "Oct 2026", start: "2026-10-01", end: "2026-10-31", isPartial: false },
  baseline: { label: "Aug 2026", start: "2026-08-01", end: "2026-08-31", isPartial: false },
  lines: [{ key: "symbol:AAPL", label: "AAPL", current: "20", prior: "10", change: "10", percentChange: "100", isTotal: false }],
  notes: ["Synthetic snapshot comparison; no investor return is calculated."], generatedAt: "2026-11-01T00:00:00Z"
});

let browser;
try {
  await server.listen();
  const origin = `http://127.0.0.1:${server.httpServer.address().port}`;
  browser = await chromium.launch(chromiumLaunchOptions());
  const page = await browser.newPage({ viewport: { width: 1366, height: 768 } });
  await page.clock.setFixedTime(new Date("2026-09-15T12:00:00Z"));
  const requests = [];
  const writes = [];
  await page.route("**/*", async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (url.origin !== origin) return route.abort("blockedbyclient");
    if (request.method() !== "GET") {
      writes.push(url.pathname);
      return route.fulfill({ status: 405 });
    }
    if (url.pathname === "/api/auth/me") return route.fulfill({ json: { username: "synthetic", permissionNames: ["ViewStrategies"] } });
    if (url.pathname === "/api/workstation/runs/portfolio-run-dev-1/attribution/period-comparison") {
      requests.push(url.searchParams.get("periodEnd"));
      return route.fulfill({ json: comparison(url.searchParams.has("periodEnd")) });
    }
    return route.continue();
  });
  await page.goto(`${origin}/workstation/portfolio/attribution`);
  const picker = page.getByRole("button", { name: "Comparison end date" });
  await picker.waitFor({ timeout: 60000 }).catch(async (error) => {
    console.error((await page.locator("body").innerText()).slice(0, 8000));
    throw error;
  });
  await picker.focus();
  await picker.press("Enter");
  await page.getByRole("button", { name: "Tuesday, September 15, 2026" }).press("Enter");
  await page.getByText("Requested 2026-09-15; the comparison ends on 2026-09-12 as returned by the service.").waitFor().catch(async (error) => {
    console.error("Attribution requests:", requests, (await page.locator("body").innerText()).slice(-8000));
    throw error;
  });
  assert.match(await page.getByRole("table", { name: "P&L by symbol vs prior month" }).innerText(), /AAPL/);
  await page.getByRole("button", { name: "Use last recorded day" }).press("Enter");
  await page.getByText(/Current: Oct 2026/).waitFor();
  assert.equal(requests[0], null);
  assert.deepEqual(requests.slice(-2), ["2026-09-15", null]);
  assert.deepEqual(writes, []);
  console.log("PASS: keyboard date selection, effective cutoff, reset and read-only synthetic workflow.");
} finally {
  await browser?.close();
  await server.close();
}
