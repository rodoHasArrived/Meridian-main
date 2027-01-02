// Synthetic HTTP evidence, real workstation routing and controls. Run with MERIDIAN_CHROMIUM_PATH set for a system browser.
import assert from "node:assert/strict";
import console from "node:console";
import process from "node:process";
import { URL } from "node:url";
import { chromium } from "playwright";
import { createServer } from "vite";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";

process.env.MERIDIAN_DEV_MODE = "fixture-only";
const server = await createServer({ server: { host: "127.0.0.1", port: 0, hmr: false, watch: null }, logLevel: "error" });
const securityId = "11111111-1111-4111-8111-111111111111";
const receiptId = "22222222-2222-4222-8222-222222222222";
const bookId = "33333333-3333-4333-8333-333333333333";
const lotId = "44444444-4444-4444-8444-444444444444";
const calculationId = "a5".repeat(32);
const impactId = "e7".repeat(32);
const revisionId = "88888888-8888-4888-8888-888888888888";
const reviewed = { contentSha256: impactId, dependencyFingerprint: "c3".repeat(32),
  securityId, revisionId, canonicalVersion: 6, capturedAt: "2026-01-15T09:00:00Z", asOf: "2026-01-15T00:00:00Z",
  books: { completeness: "Partial", basis: "Candidate fund books", bookIds: [bookId], issues: [] },
  periods: [], reports: { completeness: "Unavailable", runIds: [], issues: [] }, before: null, after: null, issues: [] };
const record = "/api/workstation/security-master/securities/" + securityId;
const instrument = { securityId, displayName: "Synthetic floating bond", status: "Active",
  classification: { assetClass: "Bond", subType: "FloatingRate", primaryIdentifierKind: "Ticker", primaryIdentifierValue: "SYN-FRN",
    matchedIdentifierKind: "Ticker", matchedIdentifierValue: "SYN-FRN", matchedProvider: null },
  economicDefinition: { currency: "USD", version: 7, effectiveFrom: "2026-01-15", subType: "FloatingRate", assetFamily: "FixedIncome", issuerType: "Corporate" } };
const change = { changeId: "7:TermsAmended", streamVersion: 7, eventType: "TermsAmended", changedAtUtc: "2026-01-15T10:00:00Z",
  effectiveAtUtc: null, actor: "synthetic-operator", origin: "Manual", sourceSystem: "workstation", sourceRecordId: null,
  reason: null, summary: "Terms amended.", changedFields: ["Coupon rate"], changedFieldsSummary: "Coupon rate" };
const usage = { securityId, version: 7, truncated: false,
  items: [
    { kind: "position-valuation", id: calculationId, label: "Bond position valuation · IFRS", asOf: "2026-02-01T00:00:00Z",
      status: "Partial", journalEntryId: null, ledgerBookId: bookId, priceReceiptId: receiptId },
    { kind: "price-receipt", id: receiptId, label: "Price selected for a retained bond valuation",
      asOf: "2026-02-01T10:00:00Z", status: "Retained", journalEntryId: null },
    ...["Acquisition", "Disposal"].map((kind, i) => ({
      kind: "tax-lot", id: lotId, label: kind + " · Primary", status: "Posted", asOf: "2026-0" + (i + 1) + "-15T00:00:00Z",
      ledgerBookId: bookId, journalEntryId: "55555555-5555-4555-8555-55555555555" + i,
      mutationBatchId: "66666666-6666-4666-8666-66666666666" + i, periodId: "77777777-7777-4777-8777-77777777777" + i
    }))
  ],
  untraced: [{ kind: "cash-flow-receipt", reason: "Cash-flow receipts are not shown because their tenant and company ownership cannot be verified." }]
};

let browser;
try {
  await server.listen();
  const origin = "http://127.0.0.1:" + server.httpServer.address().port;
  browser = await chromium.launch(chromiumLaunchOptions());
  for (const viewport of [{ width: 1440, height: 900 }, { width: 1366, height: 768 }]) {
    const page = await browser.newPage({ viewport });
    page.setDefaultTimeout(60000);
    const errors = [], writes = [], reads = [], usages = [];
    page.on("response", response => { if (response.status() >= 400) console.error("HTTP", response.status(), response.url()); });
    page.on("pageerror", error => errors.push(error.message));
    page.on("console", message => { if (message.type() === "error") errors.push(message.text()); });
    await page.route("**/*", handler => {
      const request = handler.request();
      const url = new URL(request.url());
      if (url.origin !== origin) return handler.abort("blockedbyclient");
      const path = url.pathname;
      if (request.method() !== "GET") {
        writes.push(path);
        return handler.fulfill({ status: 405 });
      }
      if (path === "/api/auth/me") return handler.fulfill({ json: { username: "synthetic-operator", companyId: "demo",
        role: "Operator", permissionNames: ["ViewSecurityMaster", "ViewLedgerReports"] } });
      if (path === "/api/workstation/operator/investigations" || path === "/api/health/events")
        return handler.fulfill({ json: [] });
      if (path === "/api/quality/drops")
        return handler.fulfill({ json: { configured: false, totalDropped: 0, dropsBySymbol: {}, timestamp: change.changedAtUtc } });
      if (path.endsWith("/setup-assistant/page-readiness"))
        return handler.fulfill({ json: { page: "/accounting/security-master/detail", evaluatedAtUtc: change.changedAtUtc,
          evaluatedBy: "fixture", capabilities: [] } });
      if (path === "/api/security-master/asset-classes/Bond")
        return handler.fulfill({ json: { assetClass: "Bond", termsVersion: 5, lotUnit: "FaceValue", cashFlowBehavior: "CalculatedBullet", fields: [] } });
      if (path === record) return handler.fulfill({ json: instrument });
      if (path === record + "/identity") return handler.fulfill({ json: { ...instrument, ...instrument.economicDefinition, assetClass: "Bond",
        aliases: [], identifiers: [{ kind: "Ticker", value: "SYN-FRN", isPrimary: true, validFrom: "2026-01-15", validTo: null }] } });
      if (path === record + "/trust-snapshot") return handler.fulfill({ json: { securityId, economicDefinition: instrument.economicDefinition,
        conflictAssessments: [], changeHistory: [change] } });
      if (path === record + "/passport/bond-readiness") {
        const query = Object.fromEntries(url.searchParams);
        reads.push(query);
        return handler.fulfill({ json: { ...query, securityId, securityVersion: 7, couponKind: "Floating",
          termsValidFrom: "2026-01-15T00:00:00Z", termsRecordedAt: change.changedAtUtc, workflows: [
            { workflow: "ContractualIncomeProjection", status: "Blocked", code: "HistoricalFixingMissing",
              reason: "Supply the observed SOFR fixing for 2026-01-15 for the payment on 2026-07-15.", evidenceAsOf: "2026-01-16T12:00:00Z" },
            { workflow: "QuotedValuation", status: "Ready", code: "QuoteEligible", reason: "A fresh quote supports valuation per 100 of face.",
              evidenceAsOf: "2026-02-01T10:00:00Z", modelVersion: "v4" }
          ] } });
      }
      if (path === "/api/security-master/" + securityId + "/published-impacts")
        return handler.fulfill({ json: [{ receiptId: impactId, revisionId, canonicalVersion: 6,
          fieldPath: "couponRate", publishedAt: change.changedAtUtc }] });
      if (path === "/api/security-master/impact-previews/" + impactId) return handler.fulfill({ json: reviewed });
      if (path === "/api/security-master/impact-previews/" + impactId + "/cash-flow-diff")
        return handler.fulfill({ json: { receiptId: impactId, status: "Unavailable", periods: [], reason: "Missing fixing." } });
      if (path.endsWith("/usage")) usages.push(path);
      if (path === "/api/security-master/" + securityId + "/revisions/6/usage")
        return handler.fulfill({ json: { ...usage, version: 6, items: [] } });
      if (path === "/api/security-master/" + securityId + "/revisions/7/usage") return handler.fulfill({ json: usage });
      if (path.endsWith("/workbench/revisions") || path.endsWith("/held-amendments")
        || path.endsWith("/conflicts") || path.endsWith("/exception-cases")) return handler.fulfill({ json: [] });
      return handler.continue();
    });
    const snapshot = async (name, region) => {
      await region.evaluate(el => el.scrollIntoView({ block: "center" }));
      assert.ok(await page.evaluate(() => globalThis.document.documentElement.scrollWidth <= globalThis.innerWidth + 1), "page overflow");
      assert.ok(await region.evaluate(el => el.scrollWidth <= el.clientWidth + 1), "panel overflow");
      if (process.env.MERIDIAN_EVIDENCE_DIR) await page.screenshot({ path: process.env.MERIDIAN_EVIDENCE_DIR + "/" + name + "-" + viewport.width + ".png" });
    };
    try {
      await page.goto(origin + "/workstation/accounting/security-master/detail?securityId=" + securityId + "&tab=passport", { waitUntil: "domcontentloaded" });
      const panel = page.getByRole("region", { name: "Bond workflow readiness" });
      await panel.getByLabel("Economic date (UTC)").fill("2026-02-01T12:00");
      await panel.getByLabel("Knowledge cutoff (UTC)").fill("2026-02-03T12:00");
      assert.equal(reads.length, 0);
      const check = panel.getByRole("button", { name: "Check readiness" });
      await check.focus();
      await page.keyboard.press("Enter");
      await panel.getByText("HistoricalFixingMissing").waitFor();
      assert.equal(reads[0].asOf, "2026-02-01T12:00:00Z");
      assert.equal(reads[0].knownAt, "2026-02-03T12:00:00Z");
      assert.equal(await panel.getByText("Ready", { exact: true }).count(), 1);
      await snapshot("readiness", panel);
      await panel.getByLabel("Knowledge cutoff (UTC)").fill("2026-02-04T12:00");
      assert.equal(await panel.getByText("Ready", { exact: true }).count(), 0);
      await page.getByRole("button", { name: "Inspect published corrections" }).press("Enter");
      await page.getByRole("button", { name: /couponRate.*reviewed version 6/ }).press("Enter");
      const current = page.getByRole("region", { name: "Current revision usage" });
      const lookup = current.getByRole("button", { name: "Find records that used version 6" });
      await lookup.waitFor();
      assert.deepEqual(usages, []);
      await lookup.press("Enter");
      await current.getByText(/tenant and company ownership/).waitFor();
      assert.deepEqual(usages, ["/api/security-master/" + securityId + "/revisions/6/usage"]);
      assert.ok(await current.getByText(/financial impact of version 6 remains unknown/).isVisible());
      assert.ok(await page.getByRole("region", { name: "Retained edit impact" }).isVisible());
      await snapshot("correction", current);
      await current.getByRole("button", { name: "Close usage" }).press("Enter");
      await page.getByRole("tab", { name: /^Events/ }).press("Enter");
      const dependencies = page.getByRole("region", { name: "What used this revision" });
      await dependencies.getByLabel("Revision", { exact: true }).selectOption("7");
      await dependencies.getByText(/tenant and company ownership/).waitFor();
      await dependencies.getByText("Price selected for a retained bond valuation", { exact: true }).waitFor();
      await dependencies.getByText("Valuation references").press("Enter");
      await dependencies.getByText(calculationId, { exact: true }).waitFor();
      assert.ok(await dependencies.getByText(receiptId, { exact: true }).first().isVisible());
      await snapshot("valuation", dependencies);
      await dependencies.getByText("Valuation references").press("Enter");
      const postings = dependencies.getByText("Posting references", { exact: true });
      assert.equal(await postings.count(), 2);
      await postings.nth(1).press("Enter");
      await dependencies.getByText(usage.items[3].mutationBatchId, { exact: true }).waitFor();
      assert.ok(await dependencies.getByText(usage.items[3].journalEntryId, { exact: true }).isVisible());
      assert.ok(!(await dependencies.getByText(usage.items[2].mutationBatchId, { exact: true }).isVisible()));
      await snapshot("usage", dependencies);
      assert.equal(usages.at(-1), "/api/security-master/" + securityId + "/revisions/7/usage");
      assert.deepEqual(writes, []);
      assert.deepEqual(errors, []);
      console.log("PASS", viewport.width, "keyboard, cutoffs, split outcome, invalidation, revision usage, no writes or overflow");
    } catch (error) {
      console.error("Diagnostics", { errors, writes, reads, text: (await page.locator("body").innerText()).slice(-1400) });
      throw error;
    } finally {
      await page.close();
    }
  }
} finally {
  await browser?.close();
  await server.close();
}
