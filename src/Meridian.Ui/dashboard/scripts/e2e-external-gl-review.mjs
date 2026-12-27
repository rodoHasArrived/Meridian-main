#!/usr/bin/env node
/* global process, URL, URLSearchParams, fetch, setTimeout, document, window, console, innerWidth */
/**
 * Run the real external GL review screen against a local synthetic HTTP edge.
 * No provider connection or live financial data is used.
 * MERIDIAN_CHROMIUM_PATH=/usr/bin/chromium node scripts/e2e-external-gl-review.mjs
 */
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";

const dashboard = fileURLToPath(new URL("../", import.meta.url));
const port = Number(process.env.MERIDIAN_GL_REVIEW_TEST_PORT ?? 58167);
const origin = `http://127.0.0.1:${port}`;
const server = spawn(process.execPath, ["node_modules/vite/bin/vite.js", "--host", "127.0.0.1", "--port", String(port), "--strictPort"], {
  cwd: dashboard, env: { ...process.env, BROWSER: "none", MERIDIAN_DEV_MODE: "fixture-only", VITE_MERIDIAN_DEV_MODE: "fixture-only" },
  stdio: ["ignore", "ignore", "inherit"]
});
const at = "2026-03-01T12:00:00Z";
const root = "/api/accounting-system/review";
const scope = { ledgerBookId: "10000000-0000-0000-0000-000000000001", providerId: "xero",
  fundProfileId: "fund-a", periodId: "10000000-0000-0000-0000-000000000002" };
const periods = ["January", "February"].map((label, index) => ({ label, status: "SoftClosed",
  periodId: index ? "10000000-0000-0000-0000-000000000003" : scope.periodId,
  startDate: index ? "2026-02-01" : "2026-01-01", endDate: index ? "2026-02-28" : "2026-01-31" }));
const revision = { kind: "Import", recordId: "source", sequence: 1, revisionId: "a".repeat(64), status: "Imported",
  recordedAtUtc: at, periodStart: periods[0].startDate, periodEnd: periods[0].endDate, actor: "synthetic" };
const bridge = { opening: "0", debit: "9007199254740993.0123", credit: "0", closing: "9007199254740993.0123", unexplained: "0" };
const zero = { ...bridge, debit: "0", closing: "0" };
const comparison = { currency: "USD", isReconciled: false, issues: [], balanceBasis: "Period", ledgerActivity: [],
  accounts: [{ externalAccountId: "100", externalAccountName: "Deposits", meridianAccounts: ["Bank", "Cash"],
    meridian: zero, provider: bridge, difference: bridge, meridianJournalIds: [], externalJournalIds: ["deposits-1"],
    issues: ["UnmappedDimension"], firstObserved: periods[0].startDate, isMatched: false }] };
const routePath = "/accounting/reconciliation/external-gl";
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
    let run;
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
        page: routePath, evaluatedAtUtc: at, evaluatedBy: "fixture", capabilities: []
      });
      if (path === "/api/accounting/onboarding/workspaces") return json([]);
      if (path === "/api/ledger/periods") return json(periods);
      if (path === "/api/accounting-system/posting/" + scope.fundProfileId + "/" + scope.ledgerBookId + "/policy")
        return json({ policy: null, canConfigure: false, connections: [] });
      if (path === "/api/ledger/books") return json([{ ...scope, displayName: "Main", baseCurrency: "USD" }]);
      if (path === "/api/accounting-system/providers") return json([
        { providerId: "xero", displayName: "Xero", supportsTrialBalance: true, state: "Available",
          supportsChartOfAccounts: true, requiresCredentials: true, supportsPosting: false, supportsJournalEntries: true,
          statusLabel: "Available", statusDetail: "Synthetic provider", evidenceKinds: [], mappingRequirements: [] }
      ]);
      if (path === "/api/accounting-system/mapping-profiles") return json([]);
      if (path === "/api/accounting-system/import/latest" || path === "/api/accounting-system/reconciliation/latest")
        return json(null);
      if (!path.startsWith(root)) return route.continue();
      const query = new URL(request.url()).searchParams;
      for (const key of ["ledgerBookId", "fundProfileId", "providerId"]) assert.equal(query.get(key), scope[key]);
      if (path === root) return json({ periods, canCertify: false, policies: [], transfers: [],
        history: { revisions: [revision], offset: 0, limit: 50, total: 1 },
        runs: run ? [{ ...run, completed: run.status === "Partial" ? 1 : 2, total: 2, differences: 1 }] : [] });
      if (path === root + "/revision") {
        assert.equal(query.get("revisionId"), revision.revisionId);
        return json({ revision, import: { chartAccounts: [{}], journalEntries: [{}], trialBalance: [{}] } });
      }
      if (path === root + "/run") {
        assert.equal(query.get("runId"), run.runId);
        return json(run);
      }
      assert.equal(request.method(), "POST");
      commands.push(path.slice(root.length));
      if (path === root + "/runs") {
        const selection = request.postDataJSON().periods;
        assert.deepEqual(selection, [{ periodId: periods[0].periodId, importRevisionId: revision.revisionId, fetchProvider: false },
          { periodId: periods[1].periodId, fetchProvider: true }]);
        run = { runId: "review-1", status: "Partial", requestedBy: "operator", createdAtUtc: at,
          periods: [{ ...periods[0], selection: selection[0], attempts: 1, importRevisionId: revision.revisionId, status: "Completed", comparison },
            { ...periods[1], selection: selection[1], attempts: 1, status: "Failed", recovery: "Retry after the cooldown." }] };
        return json(run);
      }
      assert.equal(path, root + "/runs/resume");
      assert.equal(query.get("runId"), run.runId);
      run = { ...run, status: "Completed", periods: [run.periods[0], { ...run.periods[1], status: "Completed",
        attempts: 2, recovery: null, comparison: { ...comparison, accounts: [], isReconciled: true } }] };
      return json(run);
    });
    try {
      await page.goto(origin + "/workstation" + routePath + "?" + new URLSearchParams(scope), { waitUntil: "domcontentloaded" });
      const load = page.getByRole("region", { name: "Retained source history" });
      await load.waitFor({ timeout: 60000 });
      assert.equal(await page.getByLabel("Book to reconcile").isDisabled(), true);
      assert.deepEqual(commands, []);
      await page.getByLabel("Retained revision").selectOption(revision.revisionId);
      await page.getByText("1 account · 1 journal · 1 balance").waitFor();
      await page.getByLabel("Current period source").selectOption(revision.revisionId);
      const add = page.getByRole("button", { name: "Add period" });
      await add.focus();
      await page.keyboard.press("Enter");
      await load.getByLabel("Ledger period").selectOption(periods[1].periodId);
      await page.getByLabel("Current period source").selectOption("new");
      await add.click();
      await page.getByRole("button", { name: "Compare 2 selected periods" }).click();
      await page.getByText("Retry after the cooldown.").waitFor();
      const review = page.getByRole("region", { name: "Multi-period review" });
      await review.getByText("Unmapped Dimension").waitFor();
      await review.getByText("First observed 2026-01-01").waitFor();
      await review.getByText("9,007,199,254,740,993.0123", { exact: true }).first().waitFor();
      await review.getByRole("button", { name: "Resume unfinished periods" }).click();
      await review.getByText("Reconciled", { exact: true }).waitFor();
      await review.getByText("Unmapped Dimension").waitFor();
      assert.deepEqual(commands, ["/runs", "/runs/resume"]);
      assert.equal(await review.getByText("Prepare reviewed CSV").count(), 0);
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
      await page.addScriptTag({ path: "node_modules/axe-core/axe.min.js" });
      const violations = await page.evaluate(async () => {
        const report = await window.axe.run(document.querySelector('[aria-label="Retained source history"]').closest("fieldset"));
        return report.violations.filter(v => ["critical", "serious"].includes(v.impact)).map(v => [v.id, v.nodes.map(n => n.target)]);
      });
      assert.deepEqual(violations, []);
      assert.deepEqual(errors, []);
      console.log(`Chromium ${width}×${height} retained the selected source and resumed only the incomplete period.`);
    } catch (error) {
      console.error({ commands, errors, text: (await page.locator("body").innerText()).slice(0, 2650) });
      throw error;
    } finally {
      await page.close();
    }
  }
} finally {
  await browser?.close();
  server.kill();
}
