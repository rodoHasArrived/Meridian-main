// Run against a local Vite workstation started with MERIDIAN_DEV_MODE=fixture-only.
// Example: node scripts/e2e-backfill-session-evidence.mjs http://127.0.0.1:5173
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { chromium } from "playwright";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";

const origin = new URL(process.argv[2] ?? "http://127.0.0.1:5173");
assert(["localhost", "127.0.0.1", "[::1]"].includes(origin.hostname), "A local synthetic workstation is required.");
const executionId = "14665460-9a1c-41c3-b343-5f092bae28f7";
const receipt = {
  revisionId: "a".repeat(64), contentHash: "b".repeat(64), instrument: "SYNTH", granularity: "daily",
  feed: "historical", from: "2026-10-05", to: "2026-10-09", status: "Partial", rowCount: 3,
  calendar: "us-equity-sessions-v1", requestedProvider: "stooq", servingProvider: "stooq"
};
const completedAt = "2026-10-10T09:01:00Z";
const execution = {
  executionId, status: "Completed", startedAt: "2026-10-10T09:00:00Z", completedAt,
  symbols: ["SYNTH"], fromDate: receipt.from, toDate: receipt.to, symbolsProcessed: 1, barsDownloaded: 3,
  requestedProvider: "stooq", submissionEstimate: {}, autoRemediationSla: null,
  batchReceipts: [{ ...receipt, expectedSessionCount: 3, receivedSessionCount: 3 }]
};

async function inspectHistory(browser, viewport) {
  const page = await browser.newPage({ viewport });
  try {
    let unavailable = true;
    let reads = 0;
    const mutations = [];
    const receiptPath = `/api/backfill/executions/${executionId}/receipts/${receipt.revisionId}`;
    await page.route("**/api/backfill/**", async route => {
      const request = route.request();
      const path = new URL(request.url()).pathname;
      if (request.method() !== "GET") {
        mutations.push(path);
        return route.abort();
      }
      if (path === "/api/backfill/executions") return route.fulfill({ json: {
        executions: [execution], total: 1, timestamp: completedAt,
        autoRemediation: { total: 0, withReason: 0, lastOutcome: null, defaultProvider: "stooq" }
      } });
      if (path !== receiptPath) return route.continue();
      reads++;
      return unavailable ? route.fulfill({ status: 503, json: { title: "Synthetic outage" } }) : route.fulfill({
        json: { ...receipt, expectedSessions: ["2026-10-05", "2026-10-06", "2026-10-07"],
          receivedSessions: ["2026-10-05", "2026-10-07", "2026-10-09"] }
      });
    });
    await page.goto(new URL("/workstation/data/backfills", origin).href, { waitUntil: "domcontentloaded" });
    await page.locator("summary").filter({ hasText: "SYNTH" }).press("Enter");
    await page.locator("summary").filter({ hasText: "Retained batch receipts" }).press("Enter");
    const inspect = page.getByRole("button", { name: /Inspect sessions for SYNTH/ });
    assert.equal(reads, 0, "Listing receipts must not fetch revision files.");
    await inspect.press("Enter");
    const panel = page.getByRole("region", { name: "Session evidence" });
    await panel.getByText("Session dates could not be loaded.").waitFor();
    unavailable = false;
    await panel.getByRole("button", { name: "Retry" }).press("Enter");

    assert.equal(await panel.getByRole("list", { name: "missing session dates" }).innerText(), "2026-10-06");
    const group = panel.getByRole("combobox", { name: "Session dates" });
    await group.press("End");
    assert.equal(await panel.getByRole("list", { name: "additional session dates" }).innerText(), "2026-10-09");
    await group.press("ArrowUp");
    const observed = panel.getByRole("list", { name: "observed session dates" });
    assert.deepEqual(await observed.getByRole("listitem").allTextContents(), ["2026-10-05", "2026-10-07", "2026-10-09"]);

    await group.press("Home");
    await panel.scrollIntoViewIfNeeded();
    assert(await panel.evaluate(element => element.scrollWidth <= element.clientWidth + 1), "Inspector overflow");
    await page.addScriptTag({ path: createRequire(import.meta.url).resolve("axe-core/axe.min.js") });
    const violations = await panel.evaluate(async element => {
      const report = await window.axe.run(element, { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21aa", "wcag22aa"] } });
      return report.violations.map(issue => issue.id);
    });
    assert.deepEqual(violations, []);
    await panel.getByRole("button", { name: "Close session evidence" }).press("Enter");
    assert(await inspect.evaluate(element => element === document.activeElement), "Close must restore focus.");
    assert.deepEqual(mutations, []);
    console.log(`Passed history receipt investigation at ${viewport.width} × ${viewport.height}.`);
  } finally {
    await page.close();
  }
}

const browser = await chromium.launch(chromiumLaunchOptions());
try {
  await inspectHistory(browser, { width: 1366, height: 768 });
  await inspectHistory(browser, { width: 1920, height: 1080 });
} finally {
  await browser.close();
}
