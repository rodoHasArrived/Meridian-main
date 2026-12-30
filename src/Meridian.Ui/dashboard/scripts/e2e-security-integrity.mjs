// Real workstation routes, deterministic HTTP responses. MERIDIAN_CHROMIUM_PATH=/usr/bin/chromium node scripts/e2e-security-integrity.mjs
import assert from "node:assert/strict";
import { Buffer } from "node:buffer";
import console from "node:console";
import process from "node:process";
import { URL } from "node:url";
import { chromium } from "playwright";
import { createServer } from "vite";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";

process.env.MERIDIAN_DEV_MODE = "fixture-only";
const server = await createServer({ server: { host: "127.0.0.1", port: 0, hmr: false, watch: null }, logLevel: "error" });
const securityId = "11111111-1111-4111-8111-111111111111";
const duplicate = "22222222-2222-4222-8222-222222222222";
const revisionId = "33333333-3333-4333-8333-333333333333";
const observationId = "44444444-4444-4444-8444-444444444444";
const route = "/workstation/accounting/security-master";
const record = "/api/workstation/security-master/securities/" + securityId;
const factors = "/api/security-master/" + securityId + "/factor-observations";
const plan = "/api/security-master/import/plan";
const batches = "/api/security-master/import/batches";
const accounting = { workflowId: revisionId, ledgerBookId: securityId, periodId: observationId,
  fundAccountId: duplicate, fundProfileId: "sample-fund", brokerSource: "Verified close" };
const filePlan = staged => ({
  rows: Array.from({ length: 500 }, (_, index) => ({ sourceRowNumber: index + 2, primaryIdentifier: "ROW-" + index,
    disposition: "Create", candidateSecurityIds: [], changedFields: [], issues: [],
    pendingRevisionId: staged ? "revision-" + index : null })),
  sourceRowKind: "csvLine", parseErrors: ["Missing identifier"], parseRefusals: [{ sourceRowNumber: 502, message: "Missing identifier" }]
});
function importReview(batchId, state, digest) {
  return { batchId, state, maker: "maker", accounting, fileSha256: "a".repeat(64), reviewSha256: digest.repeat(64),
    unstagedRows: [], rows: filePlan(true).rows.map((item, index) => ({
      sourceRowNumber: item.sourceRowNumber, revisionId: item.pendingRevisionId, workflowId: "workflow-" + index, state,
      actor: state === "Approved" ? "checker" : "maker",
      security: { securityId: "security-" + index, assetClass: "Equity", identifiers: [{ value: item.primaryIdentifier }],
        commonTerms: { displayName: "Listing " + index, currency: "USD" }, assetSpecificTerms: { exchange: "NYSE" } }
    })) };
}
const observed = { observationId, securityId, effectiveDate: "2026-12-01", factor: 0.861, source: "Trustee",
  recordedAt: "2026-12-27T00:00:00Z", recordedBy: "operator", evidenceRef: "Trustee report 12" };
const instrument = { securityId, displayName: "Agency pool", status: "Active",
  classification: { assetClass: "StructuredCredit", subType: "MBS", primaryIdentifierKind: "Ticker", primaryIdentifierValue: "POOL",
    matchedIdentifierKind: "Ticker", matchedIdentifierValue: "POOL", matchedProvider: null },
  economicDefinition: { currency: "USD", version: 7, effectiveFrom: "2026-09-01", subType: "MBS", assetFamily: "FixedIncome", issuerType: "Agency" } };
const identity = id => ({ securityId: id, displayName: id === duplicate ? "Second pool" : "Agency pool",
  status: "Active", assetClass: "StructuredCredit", version: 7, effectiveFrom: "2026-09-01", effectiveTo: null,
  aliases: [], identifiers: [{ kind: "Ticker", value: "POOL", isPrimary: id === securityId, validFrom: "2026-09-01", validTo: null }] });
const conflict = { conflictId: "00000000-1111-4222-8333-444444444444", securityId, conflictKind: "IdentifierAmbiguity",
  fieldPath: "Identifiers.Ticker", contestedIdentifier: "POOL", providerA: "Trustee", providerB: "File", valueA: securityId, valueB: duplicate,
  status: "Open", detectedAt: "2026-12-27T12:00:00Z" };

let browser;
try {
  await server.listen();
  const origin = "http://127.0.0.1:" + server.httpServer.address().port;
  browser = await chromium.launch(chromiumLaunchOptions());
  for (const viewport of [{ width: 1440, height: 900 }, { width: 1366, height: 768 }]) {
    const page = await browser.newPage({ viewport });
    page.setDefaultTimeout(35000);
    const errors = [], writes = [], history = [];
    let review;
    page.on("pageerror", error => errors.push(error.message));
    const snapshot = async name => {
      assert.ok(await page.evaluate(() => globalThis.document.documentElement.scrollWidth <= globalThis.innerWidth + 1), "horizontal overflow");
      if (process.env.MERIDIAN_EVIDENCE_DIR) await page.screenshot({ path: process.env.MERIDIAN_EVIDENCE_DIR + "/" + name + "-" + viewport.width + ".png" });
    };
    await page.route("**/api/**", async handler => {
      const req = handler.request();
      const url = new URL(req.url());
      const path = url.pathname;
      if (req.method() === "GET") {
        if (path === "/api/auth/me") return handler.fulfill({ json: { username: "synthetic-operator", companyId: "demo", role: "Operator", permissionNames: ["ViewSecurityMaster", "ModifySecurityMaster"] } });
        if (path === "/api/workstation/operations/continuity") return handler.fulfill({ json: [accounting] });
        if (review && path === batches + "/" + review.batchId) return handler.fulfill({ json: review });
        if (path === record) return handler.fulfill({ json: instrument });
        if (path === record + "/identity") return handler.fulfill({ json: identity(securityId) });
        if (path === record.replace(securityId, duplicate) + "/identity") return handler.fulfill({ json: identity(duplicate) });
        if (path === factors) return handler.fulfill({ json: history });
        if (path === "/api/security-master/exception-cases" || path.endsWith("/held-amendments") ||
          path.endsWith("/workbench/revisions")) return handler.fulfill({ json: [] });
        if (path === "/api/security-master/conflicts") return handler.fulfill({ json: [conflict] });
        return handler.continue();
      }
      if (req.method() !== "POST") return handler.fulfill({ status: 405 });
      writes.push({ path: path + url.search, body: req.postData() ? req.postDataJSON() : null });
      if (path === factors) {
        history.push(observed);
        return handler.fulfill({ status: 202, json: { observation: observed, caseStatus: "Unconfirmed" } });
      }
      if (path === factors + "/recovery/" + observationId)
        return handler.fulfill({ json: { observation: observed, caseStatus: "Opened" } });
      if (path === plan) return handler.fulfill({ json: filePlan(url.searchParams.get("stageDrafts") === "true") });
      if (path === batches) {
        review = importReview(writes.at(-1).body.batchId, "Draft", "b");
        return handler.fulfill({ json: { plan: filePlan(true), review } });
      }
      if (review && path.startsWith(batches + "/" + review.batchId + "/")) {
        if (writes.at(-1).body.expectedReviewSha256 !== review.reviewSha256) return handler.fulfill({ status: 409 });
        const [state, digest] = { submit: ["Submitted", "c"], approve: ["Approved", "d"], publish: ["Published", "e"] }[path.split("/").at(-1)];
        review = importReview(review.batchId, state, digest);
        return handler.fulfill({ json: review });
      }
      if (path === "/api/security-master/" + duplicate + "/workbench/lifecycle")
        return handler.fulfill({ json: { securityId: duplicate, state: "Draft", revisionId } });
      return handler.fulfill({ status: 405 });
    });
    try {
      const button = name => page.getByRole("button", { name, exact: true });
      await page.goto(origin + route + "/detail?securityId=" + securityId + "&tab=reference", { waitUntil: "domcontentloaded" });
      await button("Review or record factors").press("Enter");
      await page.getByLabel("Effective date", { exact: true }).fill(observed.effectiveDate);
      await page.getByLabel("Factor (0–1)").fill("0.861");
      await page.getByLabel("Source", { exact: true }).fill(observed.source);
      await page.getByLabel("Evidence reference (optional)").fill(observed.evidenceRef);
      await button("Review observation").press("Enter");
      await button("Confirm observation").scrollIntoViewIfNeeded();
      await snapshot("factor-review");
      await button("Confirm observation").press("Enter");
      await button("Recover review case").click();
      await page.getByText("Restatement case opened.").waitFor();
      assert.equal(writes.filter(write => write.path === factors).length, 1);
      assert.equal(writes.find(write => write.path === factors).body.factor, 0.861);
      await page.goto(origin + route, { waitUntil: "domcontentloaded" });
      await page.getByText("Import securities from CSV or JSON", { exact: true }).press("Enter");
      await page.getByLabel("Security file").setInputFiles({ name: "holdings.csv", mimeType: "text/csv", buffer: Buffer.from("ticker\n" + Array.from({ length: 500 }, (_, n) => "ROW-" + n).join("\n") + "\n,\n") });
      await button("Preview file").press("Enter");
      await button("Needs review").click();
      await page.getByText("Missing identifier", { exact: true }).waitFor();
      assert.equal(await button("Needs review").getAttribute("aria-pressed"), "true");
      assert.equal(await page.getByRole("table", { name: "Import results" }).getByRole("rowheader").count(), 1);
      await snapshot("import-preview");
      assert.equal(await button("Stage 500 individual drafts").count(), 0);
      await page.getByText("Stage drafts for individual review", { exact: true }).press("Enter");
      await button("Stage 500 individual drafts").press("Enter");
      await page.getByText(/500 drafts staged/).waitFor();
      assert.equal(writes.filter(write => write.path === plan + "?stageDrafts=true").length, 1);
      await page.getByLabel("Security file").setInputFiles({ name: "listings.csv", mimeType: "text/csv",
        buffer: Buffer.from("ticker\n" + Array.from({ length: 500 }, (_, n) => "ROW-" + n).join("\n") + "\n,\n") });
      await button("Preview file").click();
      await button("Review new securities as a batch").click();
      await button("Stage batch").click();
      await page.getByLabel("Independent reviewer", { exact: true }).fill("checker");
      await page.getByLabel("Review reason", { exact: true }).fill("Matched file");
      await button("Submit 500 drafts").click();
      await page.getByText(/500 submitted · 0 approved/).waitFor();
      assert.equal(writes.find(write => write.path === batches).body.eligibleRows.length, 500);
      const reviewUrl = await page.getByRole("link", { name: "Link for the independent reviewer" }).getAttribute("href");
      await page.goto(origin + reviewUrl, { waitUntil: "domcontentloaded" });
      const retained = page.getByRole("table", { name: "Retained import revisions" });
      const firstProposal = retained.locator("summary").first();
      await firstProposal.press("Enter");
      await retained.locator("pre").first().waitFor({ state: "visible" });
      assert.match(await retained.locator("pre").first().innerText(), /ROW-0/);
      await firstProposal.press("Enter");
      const reviewArea = page.getByRole("region", { name: "Retained import revisions scroll area" });
      assert.ok((await reviewArea.boundingBox()).height <= viewport.height / 2);
      await page.getByLabel("Review reason", { exact: true }).fill("Independently reviewed");
      await button("Approve 500 submitted").scrollIntoViewIfNeeded();
      await snapshot("import-batch");
      await button("Approve 500 submitted").click();
      await button("Publish 500 approved").click();
      await page.getByText(/500 published/).waitFor();
      assert.equal(writes.filter(write => write.path.startsWith(batches)).length, 4);
      await page.getByText("Import securities from CSV or JSON", { exact: true }).click();
      await button("Review duplicate").click();
      const endListing = page.getByRole("radio", { name: /End Ticker POOL/ });
      await endListing.press("Space");
      assert.equal(await endListing.isChecked(), true);
      await page.getByLabel("Fund profile ID for impact review").fill("sample-fund");
      await page.getByLabel("Reason for repair").fill("Duplicate vendor listing");
      await button("Stage draft").scrollIntoViewIfNeeded();
      await snapshot("identity-draft");
      await button("Stage draft").press("Enter");
      await page.getByText(/needs independent review/).waitFor();
      assert.equal(writes.at(-1).body.action, "EndIdentifier");
      assert.equal(writes.at(-1).body.expectedVersion, 7);
      assert.deepEqual(errors, []);
      console.log("Verified factor recovery, file staging, independent batch review and identity repair at", viewport);
    } catch (error) {
      console.error(errors, (await page.locator("body").innerText()).slice(0, 2500));
      if (process.env.MERIDIAN_EVIDENCE_DIR) await page.screenshot({ path: process.env.MERIDIAN_EVIDENCE_DIR + "/failure.png" });
      throw error;
    } finally {
      await page.close();
    }
  }
} finally {
  await browser?.close();
  await server.close();
}
