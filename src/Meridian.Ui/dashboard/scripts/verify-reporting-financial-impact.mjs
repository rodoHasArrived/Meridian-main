// Run against a local fixture-only Vite server. All financial writes are intercepted.
import assert from "node:assert/strict";
import process from "node:process";
import console from "node:console";
import { URL } from "node:url";
import { chromium } from "playwright";

const base = `http://127.0.0.1:${Number(process.env.PORT ?? 5173)}/workstation/`;
const browser = await chromium.launch({ executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH || undefined });
try {
  const page = await browser.newPage({
    viewport: { width: 1366, height: 900 }, extraHTTPHeaders: { "x-meridian-scenario": "accounting.normal" }
  });
  page.setDefaultTimeout(30000);
  page.setDefaultNavigationTimeout(90000);
  const errors = [];
  const commands = [];
  page.on("pageerror", error => errors.push(error.message));
  page.on("console", message => {
    if (message.type() === "error" && /same key|route failed to render|Uncaught/.test(message.text())) errors.push(message.text());
  });
  async function checkPanel(label) {
    if (!await page.evaluate(() => !!globalThis.axe)) await page.addScriptTag({ path: "node_modules/axe-core/axe.min.js" });
    const panel = page.locator("details[open]").filter({ has: page.locator("summary").filter({ hasText: label }) }).first();
    const violations = await panel.evaluate(async element => {
      const findings = await globalThis.axe.run(element);
      return findings.violations.filter(item => ["critical", "serious"].includes(item.impact))
        .map(item => [item.id, item.nodes.map(node => node.target)]);
    });
    assert.deepEqual(violations, []);
  }
  await page.route(base + "__synthetic", route => route.fulfill({ contentType: "text/html", body: "<!doctype html><title>Synthetic reporting</title>" }));
  await page.goto(base + "__synthetic");
  const { baseline, current, journal, movement, support, preview, review, confirmation } =
    await page.evaluate(async () => ({ ...await import("/workstation/src/test/reporting-financial-impact-fixtures.ts") }));
  const timestamp = "2026-06-13T12:00:00Z";
  const parameters = {
    scope: { fundProfileId: "fund-1", entityScopeKind: "Portfolio", portfolioId: "portfolio-credit", dimensions: {} },
    periodId: current.periodId, asOfDate: current.asOfDate,
    ledgerBook: { ledgerBookId: journal.ledgerBookId, ledgerBookCode: "Primary GL" },
    accountingBasis: "Gaap", presentationCurrency: "USD", consolidationLevel: "Portfolio",
    outputFormat: "Pdf", finality: "Final", includeSupportingSchedules: true, includeEvidenceAppendix: true, templateParameters: {}
  };
  const run = {
    runId: current.runId, seriesId: "series", revision: current.revision, templateId: current.templateId, templateVersion: "1",
    scope: { tenantId: "tenant", organizationId: "firm", companyId: "company", fundId: "fund-1",
      bookId: journal.ledgerBookId, periodId: current.periodId },
    access: { policyId: "access", policyVersion: "1", mode: "Restricted", ownerPrincipalId: "maker",
      allowOwnerAccess: true, principals: [{ kind: "User", principalId: "maker" }], policyHash: "policy-hash" },
    snapshot: { snapshotId: "retained", snapshotHash: "b".repeat(64), reconciliationCheckpointId: "reconciliation",
      capturedAtUtc: timestamp, sourceCheckpointId: "source", sourceCheckpointHash: "source-hash", reconciliationCheckpointHash: "recon-hash",
      parametersCanonicalJson: JSON.stringify(parameters), parametersHash: "params-hash" },
    creationAuthority: { actorId: "maker", tenantId: "tenant", organizationId: "firm", companyId: "company",
      permissions: ["CreateRun"], origin: "HumanOperator", correlationId: "interaction", principalIds: ["maker"] },
    createdAtUtc: timestamp, restatementOfRunId: baseline.runId, executionState: "Succeeded", governanceState: "Released",
    version: 7, readiness: null, approval: null,
    release: { manifestId: "publication", releasedAtUtc: timestamp, evidenceIds: [], ...review.publication },
    auditTrail: [], normalizedParameters: parameters, actionAvailability: []
  };
  const posted = {
    ...journal, timestamp, description: "Dividend", totalDebits: 5, totalCredits: 5, isBalanced: true,
    lines: ["Cash", "Dividend income"].map((accountName, i) => ({
      entryId: `line-${i}`, journalEntryId: journal.journalEntryId, accountName, timestamp, description: "Dividend",
      accountType: i ? "Revenue" : "Asset", debit: i ? 0 : 5, credit: i ? 5 : 0
    }))
  };
  const routes = new Map([
    ["/runs/revised", run], ["/runs/series/series", { seriesId: run.seriesId, runs: [run], restatementRequests: [] }],
    ["/runs/revised/amounts", []], ["/comparisons/candidates", []],
    ["/movements/candidates", [baseline, current]], ["/movements/measures", [movement.measure]],
    ["/movements", movement], [`/movements/${movement.comparisonId}/contributions/part-1`, support],
    ["/movements/journal-candidates", { reports: [current], canPreview: true, canRegister: true }],
    ["/impact/simulations", preview], ["/impact/register", { history: [review], actions: [] }],
    ["/impact/register/revised", { history: [review], actions: [{ impactId: review.impactId, expectedVersion: 1, decisions: ["Confirm"] }] }],
    ["/impact/register/decisions", confirmation],
    [`/api/ledger/periods/${journal.periodId}/journal-entries`, [posted]],
    ["/api/ledger/books", [{ ledgerBookId: journal.ledgerBookId, baseCurrency: "USD" }]]
  ]);
  await page.route("**/api/**", route => {
    const request = route.request();
    const path = new URL(request.url()).pathname.replace("/api/fund-structure/reporting", "");
    if (request.method() !== "GET") {
      commands.push(path);
      if (!routes.has(path)) return route.abort();
      if (path === "/impact/register/decisions") routes.set("/impact/register/revised", { history: [review, confirmation], actions: [] });
    }
    return routes.has(path) ? route.fulfill({ json: routes.get(path) }) : route.fallback();
  });
  await page.goto(base + "reporting/runs/detail?runId=revised");
  const bridge = page.locator("summary").filter({ hasText: "Explain financial statement movements" });
  await bridge.focus({ timeout: 90000 });
  await page.keyboard.press("Enter");
  await page.locator("details[open] > summary").filter({ hasText: "Explain financial statement movements" }).waitFor();
  await page.getByLabel("Baseline publication").selectOption(baseline.runId);
  await page.getByRole("combobox", { name: "Financial statement" }).selectOption("NAV");
  await page.getByLabel("Supported measure").selectOption({ index: 1 });
  await page.getByRole("button", { name: "Explain movement" }).click();
  await page.getByRole("img", { name: /NAV bridge/ }).waitFor();
  assert.ok(await page.getByText("9,007,199,254,740,993.001 USD", { exact: true }).count());
  await checkPanel("Explain financial statement movements");
  await page.getByRole("button", { name: /Inspect retained journal/ }).click();
  await page.getByText("valuation-evidence-2", { exact: true }).waitFor();
  await page.getByRole("link", { name: /Open posted journal/ }).click();
  await page.getByLabel("Proposed correction").selectOption("ReplaceAmount");
  await page.getByLabel("Replacement amount (USD)").fill("4.750");
  await page.getByLabel("Reason for correction").fill("Withholding");
  await page.getByRole("button", { name: "Preview correction" }).click();
  await page.getByText("-0.25 USD", { exact: true }).waitFor();
  await checkPanel("Preview a correction and trace affected reports");
  await page.getByText("Register affected publications for review", { exact: true }).click();
  await page.getByLabel("Correction reference").fill(review.correctionReference);
  await page.getByLabel("Review owner").fill(review.owner);
  await page.getByLabel("Required action", { exact: true }).fill(review.requiredAction);
  await page.getByRole("button", { name: "Open impact reviews" }).click();
  await page.getByRole("link", { name: /in the register/ }).click();
  await page.getByText("Correction and restatement register", { exact: true }).click();
  await page.getByText("Original publication and governed evidence", { exact: true }).click();
  const download = page.getByRole("link", { name: /Download governed evidence/ });
  assert.match(await download.getAttribute("href"), /revised.*verified\.pdf/);
  await page.getByRole("combobox", { name: "Review action" }).selectOption("Confirm");
  await page.getByLabel("Review note").fill(confirmation.note);
  await checkPanel("Correction and restatement register");
  await page.getByRole("button", { name: "Record decision" }).click();
  await page.getByText(/Confirmed · AJ-27/).waitFor();
  assert.deepEqual(commands, ["/movements", "/impact/simulations", "/impact/register", "/impact/register/decisions"]);
  assert.deepEqual(errors, []);
  console.log("Verified retained movement, journal drill-through, correction preview and review register in Chromium.");
} finally {
  await browser.close();
}
