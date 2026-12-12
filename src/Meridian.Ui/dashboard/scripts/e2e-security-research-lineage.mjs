// Run from the dashboard directory with Node and an installed Playwright Chromium.
// MERIDIAN_CHROMIUM_PATH=/usr/bin/chromium node scripts/e2e-security-research-lineage.mjs
import assert from "node:assert/strict";
import { chromium } from "playwright";
import { createServer } from "vite";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";


process.env.MERIDIAN_DEV_MODE = "fixture-only";
const server = await createServer({ server: { host: "127.0.0.1", port: 0, hmr: false, watch: null }, logLevel: "error" });
const securityId = "11111111-1111-1111-1111-111111111111";
const digest = "a".repeat(64);
const revisionId = "33333333-1234-4321-a000-000000000001";
const termPath = "preferredTerms.dividendRate";
const changedTerm = { termPath, referenceField: "dividend_rate", previousValue: "0.05", proposedValue: "0.06" };
const securityPath = `/api/workstation/security-master/securities/${securityId}`;
const previewPath = `/api/security-master/${securityId}/revisions/${revisionId}/impact-preview`;
const security = {
  securityId, displayName: "Synthetic Preferred", status: "Active",
  classification: { assetClass: "PreferredEquity", subType: "Preferred", primaryIdentifierKind: "Ticker", primaryIdentifierValue: "SYN-P",
    matchedIdentifierKind: "Ticker", matchedIdentifierValue: "SYN-P", matchedProvider: null },
  economicDefinition: { currency: "USD", version: 7, effectiveFrom: "2026-09-01", subType: "Preferred", assetFamily: "Equities", issuerType: "Corporate" }
};
const snapshot = { securityId, economicDefinition: security.economicDefinition, conflictAssessments: [{
  conflict: { conflictId: "conflict-1", securityId, conflictKind: "FieldValue", fieldPath: termPath,
    providerA: "source-a", valueA: "0.05", providerB: "source-b", valueB: "0.06", status: "Open", detectedAt: "2026-11-01T12:00:00Z" },
  currentWinningValue: "0.05", challengerValue: "0.06", currentWinningSource: "source-a", challengerSource: "source-b",
  recommendation: "PreserveWinner", recommendedResolution: "Keep", recommendedWinner: "source-a", impactSeverity: "High",
  impactSummary: "", impactDetail: "", isBulkEligible: false
}] };
const draft = { revisionId, securityId, state: "Submitted", actor: "synthetic-maker", createdAt: "2026-11-01T12:00:00Z",
  updatedAt: "2026-11-01T12:00:00Z", fieldPath: termPath, fieldValue: "0.06", justification: "Synthetic source correction",
  fundProfileId: "synthetic-fund", baseVersion: 7, ageHours: 1, conflictId: "conflict-1", conflictCandidateSource: "source-b" };
const receipt = {
  contentSha256: digest, dependencyFingerprint: "b".repeat(64), capturedAt: "2026-11-14T10:01:00Z",
  asOf: "2026-11-01", securityId, revisionId, canonicalVersion: 7, fundProfileId: "synthetic-fund",
  previousTerms: { securityId, version: 7, assetSpecificTerms: { preferredTerms: { dividendRate: 0.05 } } },
  proposedTerms: { securityId, version: 8, assetSpecificTerms: { preferredTerms: { dividendRate: 0.06 } } },
  books: { completeness: "Complete", bookIds: [], basis: "Synthetic book review", issues: [] }, periods: [],
  reports: { completeness: "Complete", runIds: [], issues: [] }, before: null, after: null, issues: []
};
const match = {
  definitionId: "preferred-income", definitionRevision: "c".repeat(64), evidenceId: "20261102130000000-1234abcd",
  recordedAt: "2026-11-02T13:00:00Z",
  inputs: [{ securityId, streamVersion: 7, alias: "Preferred", symbol: "SYN-P",
    termPath, referenceField: "dividend_rate", sourceValue: "0.05", engineValue: 0.05 }]
};
const nextCursor = "opaque+page/2=";
const lineage = { receiptId: digest, securityId, canonicalVersion: 7, scannedRecords: 4,
  unknownRecords: 1, truncated: true, nextCursor, changedTerms: [changedTerm], matches: [match] };
const fingerprint = "d".repeat(64);
const record = {
  evidenceId: match.evidenceId, definitionId: match.definitionId, definitionRevision: match.definitionRevision,
  economicFingerprint: "e".repeat(64), kind: "Backtest", recordedAt: match.recordedAt, recordedBy: "synthetic-researcher",
  assumptions: { from: "2026-09-01", to: "2026-10-31" }, warnings: [], definition: { name: "Synthetic preferred research" },
  backtest: { outcomeFingerprint: fingerprint, securityTermInputs: match.inputs, dataQualityWarnings: [] }
};

const receiptPath = `/api/security-master/impact-previews/${digest}`;
const researchPath = `/api/workstation/strategy/builder/definitions/${match.definitionId}/research/evidence/${match.evidenceId}`;

let browser;
try {
  await server.listen();
  const origin = `http://127.0.0.1:${server.httpServer.address().port}`;
  browser = await chromium.launch(chromiumLaunchOptions());
  for (const denied of [false, true]) {
    const page = await browser.newPage({ viewport: { width: 1366, height: 768 } });
    const writes = [];
    const previews = [];
    let sourceAvailable = false;
    const reads = [];
    await page.route("**/*", route => {
      const request = route.request();
      const url = new URL(request.url());
      if (url.origin !== origin) return route.abort("blockedbyclient");
      if (request.method() === "POST" && url.pathname === previewPath) {
        previews.push(request.postDataJSON());
        return route.fulfill({ json: receipt });
      }
      if (request.method() !== "GET") {
        writes.push(url.pathname);
        return route.fulfill({ status: 405 });
      }
      const path = url.pathname;
      if (path.startsWith("/api/")) reads.push(path);
      if (path === securityPath) return route.fulfill({ json: security });
      if (path === securityPath + "/trust-snapshot") return route.fulfill({
        json: denied ? snapshot : { ...snapshot, conflictAssessments: [] }
      });
      if (path === `/api/security-master/${securityId}/published-impacts`) return route.fulfill({
        json: [{ revisionId, receiptId: digest, canonicalVersion: 7, fieldPath: termPath, publishedAt: "2026-11-15T10:01:00Z" }]
      });
      if (path === "/api/security-master/workbench/revisions") return route.fulfill({ json: [draft] });
      if (path === receiptPath) return route.fulfill({ json: receipt });
      if (path === receiptPath + "/cash-flow-diff") return route.fulfill({ json: {
        receiptId: digest, status: "NotBond", asOf: receipt.asOf, periods: []
      } });
      if (path === receiptPath + "/research-lineage") {
        if (denied) return route.fulfill({ status: 403, json: { title: "Forbidden" } });
        const cursor = url.searchParams.get("cursor");
        if (cursor === null) return route.fulfill({ json: lineage });
        assert.equal(cursor, nextCursor);
        return route.fulfill({ json: { ...lineage, scannedRecords: 2, unknownRecords: 1, truncated: false, nextCursor: null, matches: [] } });
      }
      if (path === researchPath) return sourceAvailable
        ? route.fulfill({ json: record }) : route.fulfill({ status: 403, json: { title: "Forbidden" } });
      return route.continue();
    });
    await page.goto(origin + "/workstation/accounting/security-master/detail?securityId=" + securityId);
    await page.getByRole("tab", { name: "Passport" }).press("Enter");
    if (denied) {
      await page.getByLabel("Fund profile id (required)").fill("synthetic-fund");
      await page.getByRole("button", { name: "Continue draft" }).press("Enter");
      await page.getByLabel("Impact economic date").fill("2026-11-01");
      await page.getByRole("button", { name: "Refresh impact preview" }).press("Enter");
    } else {
      await page.getByRole("button", { name: "Inspect published corrections" }).press("Enter");
      await page.getByRole("button", { name: /preferredTerms.dividendRate.*reviewed version 7/i }).press("Enter");
    }
    const impact = page.getByRole("region", { name: "Retained edit impact" });
    await impact.waitFor();
    assert.equal(reads.includes(receiptPath + "/research-lineage"), false);
    await impact.getByRole("button", { name: /inspect retained research/i }).press("Enter");
    const open = impact.getByRole("button", { name: /open retained research evidence/i });
    if (denied) {
      await impact.getByText(/permission denied|not authorized|permission to/i).first().waitFor();
      assert.equal(await open.count(), 0);
      assert.equal(reads.includes(researchPath), false);
    } else {
      await open.waitFor();
      const text = await impact.innerText();
      assert.match(text, /partial|additional|limit|truncated/i);
      assert.match(text, /unknown|without.*lineage|unavailable/i);
      assert.match(text, /dividend_rate/);
      assert.equal(reads.includes(researchPath), false);
      await open.press("Enter");
      const matchArticle = impact.getByRole("article", { name: `Research evidence ${match.evidenceId}` });
      await matchArticle.getByRole("alert").waitFor();
      assert.equal(await matchArticle.getByRole("region", { name: "Retained backtest record" }).count(), 0);
      sourceAvailable = true;
      await matchArticle.getByRole("button", { name: /retry opening evidence/i }).press("Enter");
      await impact.getByText(fingerprint, { exact: false }).first().waitFor();
      assert.match(await impact.innerText(), /2026-09-01/);
      assert.equal(reads.filter(path => path === researchPath).length, 2);
      assert.match(page.url(), new RegExp(securityId));
      if (process.env.MERIDIAN_LINEAGE_SCREENSHOT) {
        const evidence = impact.getByRole("region", { name: /research/i }).first();
        await evidence.screenshot({ path: process.env.MERIDIAN_LINEAGE_SCREENSHOT });
      }
      await impact.getByRole("button", { name: /load more records/i }).press("Enter");
      await impact.getByText(/6 retained records inspected.*unknown coverage: 2/i).waitFor();
      assert.equal(await matchArticle.getByRole("region", { name: "Retained backtest record" }).isVisible(), true);
      await matchArticle.getByRole("button", { name: "Close retained research evidence" }).press("Enter");
      assert.equal(await matchArticle.getByRole("region", { name: "Retained backtest record" }).count(), 0);
      assert.equal(await matchArticle.getByRole("button", { name: "Open retained research evidence" })
        .evaluate(element => document.activeElement === element), true);
      assert.equal(reads.filter(path => path === receiptPath + "/research-lineage").length, 2);
    }
    assert.deepEqual(previews, denied ? [{ asOf: "2026-11-01T00:00:00Z" }] : []);
    assert.deepEqual(writes, [], "Inspecting research must only read evidence.");
    await page.close();
  }
  console.log("PASS: published correction history, paginated research scan, scoped source retry and keyboard return; denied draft preview lookup.");
} finally {
  await browser?.close();
  await server.close();
}
