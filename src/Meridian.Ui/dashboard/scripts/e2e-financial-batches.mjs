#!/usr/bin/env node
/* global process, URL, fetch, setTimeout, Buffer, document, window, console, innerWidth */
/**
 * Run the real Statement import screen against a local synthetic HTTP edge.
 * No provider connection or live financial data is used.
 * MERIDIAN_CHROMIUM_PATH=/usr/bin/chromium node scripts/e2e-financial-batches.mjs
 */
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";

const dashboard = fileURLToPath(new URL("../", import.meta.url));
const port = Number(process.env.MERIDIAN_BATCH_TEST_PORT ?? 58148);
const origin = `http://127.0.0.1:${port}`;
const server = spawn(process.execPath, ["node_modules/vite/bin/vite.js", "--host", "127.0.0.1", "--port", String(port), "--strictPort"], {
  cwd: dashboard, env: { ...process.env, BROWSER: "none", MERIDIAN_DEV_MODE: "fixture-only", VITE_MERIDIAN_DEV_MODE: "fixture-only" },
  stdio: ["ignore", "ignore", "inherit"]
});
const account = { accountId: "10000000-0000-0000-0000-000000000005", accountCode: "DEMO-1", institution: "Synthetic broker" };
const start = "2026-06-01";
const end = "2026-06-30";
const at = "2026-07-01T10:00:00Z";
const exact = "9007199254740993.01";
const scope = { fundAccountId: account.accountId, entityId: "entity-1", ledgerBookId: "primary-book", periodId: "period-6", fundProfileId: "fund-1" };
const statement = { name: "fees.csv", mimeType: "text/csv",
  buffer: Buffer.from("account,quantity,cashAmount,activityType,tradeDate,currency,externalTransactionId\nDEMO-1,0,-1,fee,2026-06-10,USD,F-1") };
const segment = { name: statement.name, id: "segment-a", connectorId: "csv", start, end, records: 1,
  pages: 0, sourceDigest: "a".repeat(64), canonicalDigest: "b".repeat(64), mappingRevision: "c".repeat(64), stagedAt: at };
const row = { segmentId: segment.id, outcome: "Included", number: 2, record: { tradeDate: "2026-06-10", externalTransactionId: "F-1",
  activityType: "fee", cashAmount: "-1", quantity: "0", currency: "USD", symbol: "" } };

let browser;
try {
  const deadline = Date.now() + 60_000;
  while (true) {
    try { if ((await fetch(origin)).ok) break; } catch { /* The fixture server is starting. */ }
    if (Date.now() >= deadline || server.exitCode != null) throw new Error("Fixture workstation did not start.");
    await new Promise(resolve => setTimeout(resolve, 300));
  }
  browser = await chromium.launch(chromiumLaunchOptions());
  for (const [width, height] of [[1440, 900], [1366, 768], [1280, 720]]) {
    const page = await browser.newPage({ viewport: { width, height }, reducedMotion: "reduce",
      extraHTTPHeaders: { "x-meridian-scenario": "accounting.normal" } });
    const errors = [];
    const commands = [];
    let batch;
    page.on("pageerror", e => errors.push(e.message));
    page.on("response", response => { if (response.status() >= 400) errors.push(response.status() + " " + response.url()); });
    page.on("console", e => { if (e.type() === "error") errors.push(e.text()); });
    page.on("requestfailed", r => { if (!r.failure()?.errorText.includes("ERR_ABORTED")) errors.push(r.url()); });
    page.setDefaultTimeout(20_000);
    await page.route("**/api/**", async route => {
      const request = route.request();
      const path = new URL(request.url()).pathname;
      const json = data => route.fulfill({ json: data });
      if (path === "/api/workstation/operator/investigations" || path === "/api/health/events") return json([]);
      if (path === "/api/quality/drops") return json({ configured: false, totalDropped: 0, dropsBySymbol: {}, timestamp: at });
      if (path.endsWith("/setup-assistant/page-readiness")) return json({
        page: "/accounting/statement-import", evaluatedAtUtc: at, evaluatedBy: "fixture", capabilities: []
      });
      if (path.endsWith("/statement-imports/accounts")) return json([account]);
      if (path.endsWith("/statement-connectors") || path.endsWith("/statement-mapping-profiles") || path.endsWith("/views")) return json([]);
      if (path.endsWith("/financial-batches/segments")) {
        const payload = request.postData() ?? "";
        assert.ok(payload.includes(batch.batchId) && payload.includes("fees.csv") && payload.includes(account.accountId));
        commands.push("Stage");
        batch = { ...batch, version: 3, status: "Staged", segments: [segment] };
        return json(batch);
      }
      if (!path.endsWith("/financial-batches")) return route.continue();
      const command = request.postDataJSON();
      commands.push(command.action);
      assert.equal(command.source.fundAccountId, account.accountId);
      assert.equal(command.source.periodStart, start);
      assert.equal(command.source.periodEnd, end);
      if (command.action === "List") return json(batch ? [batch] : []);
      if (command.action === "Create") {
        batch = { batchId: command.batchId, status: "Created", version: 1, segments: [], reviews: [],
          subject: { scope, start, end, sourceKind: "broker", institution: account.institution, externalAccountId: account.accountCode },
          history: [{ actor: "operator", action: "Create", status: "Created", version: 1, at }] };
      } else {
        assert.equal(command.version, batch.version);
        assert.equal(command.batchId, batch.batchId);
        if (command.action === "Rows") return json({ total: 1, offset: 0, rows: [row] });
        if (command.action === "Validate") {
          const ready = command.controls.length === 1;
          if (ready) assert.equal(command.controls[0].opening, exact);
          batch = { ...batch, version: command.version + 2, status: ready ? "Complete" : "NeedsAttention",
            assessment: { populationId: "population", selectionDigest: "selection", included: 1, duplicates: 0, excluded: 0, corrections: 0,
              controls: command.controls, findings: ready ? [] : [{ code: "BalanceControl", message: "Provide the USD control." }],
              totals: [{ currency: "USD", count: 1, increase: "0", decrease: "1",
                residual: ready ? "0" : null, issue: ready ? null : "Enter control" }] } };
        } else if (command.action === "Publish") {
          assert.equal(batch.status, "Complete");
          batch = { ...batch, version: 9, status: "Accepted", receipt: { runId: "retained-run", operationsWorkflowId: "test-ops",
            acceptedAt: at, closeHandoff: { fundAccountId: account.accountId, entityId: scope.entityId, workflowVersion: 3 } } };
        } else throw new Error("Unexpected action " + command.action);
      }
      return json(batch);
    });
    try {
      await page.goto(origin + "/workstation/accounting/statement-import?sourceMode=batches", { waitUntil: "domcontentloaded" });
      await page.getByRole("option", { name: "DEMO-1 · Synthetic broker" }).waitFor({ state: "attached", timeout: 60_000 });
      await page.getByLabel("Statement account").selectOption(account.accountId);
      await page.getByLabel("Accounting period start").fill(start);
      await page.getByLabel("Accounting period end").fill(end);
      await page.getByRole("button", { name: "Load period" }).focus();
      await page.keyboard.press("Enter");
      await page.getByRole("button", { name: "Create batch" }).click();
      await page.getByLabel("Statement segment", { exact: true }).setInputFiles(statement);
      await page.getByRole("button", { name: "Stage file" }).click();
      await page.getByRole("button", { name: "Check period" }).click();
      await page.getByLabel("Opening", { exact: true }).fill(exact);
      await page.getByLabel("Closing", { exact: true }).fill("9007199254740992.01");
      await page.getByLabel("Evidence reference").fill("Independent report p. 2");
      await page.getByRole("button", { name: "Save decisions and recheck" }).click();
      await page.getByRole("button", { name: "Review publication" }).waitFor();
      await page.getByRole("button", { name: "Inspect source rows" }).click();
      await page.getByText("1–1 of 1 rows in active segments").waitFor();
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
      await page.getByRole("button", { name: "Review publication" }).click();
      await page.keyboard.press("Escape");
      assert.equal(commands.includes("Publish"), false);
      await page.getByRole("button", { name: "Review publication" }).click();
      await page.getByRole("button", { name: "Publish to reconciliation" }).click();
      const link = page.getByRole("link", { name: "Review close readiness" });
      await link.waitFor();
      assert.match(await link.getAttribute("href"), /workflowVersion=3/);
      assert.equal(commands[0], "List");
      assert.deepEqual(commands.filter(c => c !== "List"), ["Create", "Stage", "Validate", "Validate", "Rows", "Publish"]);
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
      await page.addScriptTag({ path: "node_modules/axe-core/axe.min.js" });
      const violations = await page.evaluate(async () => {
        const report = await window.axe.run(document.querySelector('[aria-label="Import statement"]'));
        return report.violations.filter(v => ["critical", "serious"].includes(v.impact)).map(v => [v.id, v.nodes.map(n => n.target)]);
      });
      assert.deepEqual(violations, []);
      assert.deepEqual(errors, []);
      console.log(`Chromium ${width}×${height}: staged, checked, inspected and published with a scoped close handoff.`);
    } catch (error) {
      console.error({ commands, errors, text: (await page.locator("body").innerText()).slice(-1750) });
      throw error;
    } finally {
      await page.close();
    }
  }
} finally {
  await browser?.close();
  server.kill();
}
