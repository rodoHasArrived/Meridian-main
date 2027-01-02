#!/usr/bin/env node
/* global process, URL, console, window */
/** Run against the local fixture-only Vite server. Supply synthetic ledger responses at the HTTP edge. */
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { chromium } from "playwright";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";

const bookId = "11111111-1111-4111-8111-111111111111";
const periodId = "22222222-2222-4222-8222-222222222222";
const sourceEventId = "89999999-1111-4000-8000-123456789012";
const book = { ledgerBookId: bookId, fundProfileId: "synthetic-entity", fundStructureNodeId: bookId,
  fundStructureNodeKind: "Fund", displayName: "Synthetic entity book", baseCurrency: "USD",
  createdAt: "2026-01-01T00:00:00Z", updatedAt: "2026-01-01T00:00:00Z", accountingBasis: "Primary",
  accountingPolicyId: "policy", accountingPolicyVersion: "1" };
const period = { periodId, ledgerBookId: bookId, label: "June 2026", status: "HardClosed",
  startDate: "2026-06-01", endDate: "2026-06-30", fiscalYear: 2026, periodNo: 6, version: 3 };
const month = { ledgerBookId: bookId, bookName: book.displayName, fundProfileId: book.fundProfileId, currency: "USD",
  periodId, status: "Locked", periods: [{ ...period, version: "3" }], accounts: [], bookChecks: [
    { key: "trial-balance", status: "Done", count: 0, items: [], summary: "Debits and credits agree." },
    { key: "sign-offs", status: "Done", count: 0, items: [], summary: "All required checks are complete." }
  ], trialBalance: { debits: "4120.55", credits: "4120.55", tied: true }, openChecks: 0, notes: [], canManage: false };
const journal = { journalEntryId: "30000000-0000-4000-8000-000000000001", periodId, sourceEventId,
  accountingDate: period.endDate, recordedAt: "2026-07-01T00:30:00Z", description: "Capital contribution",
  accountingBasis: "Primary", accountingPolicyId: "policy", accountingPolicyVersion: "3", postingKind: "Originating",
  lines: ["Cash", "Capital"].map((account, i) => ({
    account, accountType: i ? "Equity" : "Asset", entryId: "30000000-0000-4000-8000-00000000000" + (i + 2),
    debit: i ? "0" : "4120.55", credit: i ? "4120.55" : "0",
    currency: { functionalCurrency: "USD", transactionCurrency: "USD", transactionDebit: i ? "0" : "4120.55",
      transactionCredit: i ? "4120.55" : "0", fxRateToFunctional: "1" }
  })) };
const evidence = { ledgerBookId: bookId, periodId, periodVersion: "3", startDate: period.startDate, endDate: period.endDate,
  closedAt: "2026-07-03T01:00:00Z", closedBy: "Synthetic controller", closeEventId: "40000000-0000-4000-8000-000000000001",
  contentHashSha256: "a".repeat(64), periodCount: 1, historyCount: 0, history: false, offset: 0, matchingCount: 1,
  pageSize: 20, journals: [journal] };

const viewports = [[1440, 900], [1366, 768], [1280, 720], [960, 650]];
async function checkAccessibility(page, region, name) {
  await page.addScriptTag({ path: createRequire(import.meta.url).resolve("axe-core/axe.min.js") });
  const violations = await region.evaluate(async element => {
    const audit = await window.axe.run(element, {
      runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] }
    });
    return audit.violations.map(rule => ({ id: rule.id, targets: rule.nodes.map(node => node.target) }));
  });
  assert.deepEqual(violations, [], "Automated accessibility checks on " + name);
}

const base = "http://127.0.0.1:" + Number(process.argv[2] ?? "5164") + "/workstation";
const browser = await chromium.launch(chromiumLaunchOptions());
try {
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, reducedMotion: "reduce" });
  context.setDefaultTimeout(90000);
  const page = await context.newPage();
  const errors = [];
  const reads = [];
  let deny = false;
  let relocked = false;
  const recordError = error => errors.push(error.message);
  page.on("pageerror", recordError);
  context.on("page", tab => tab.on("pageerror", recordError));
  await context.route("**/api/**", route => {
    const request = route.request();
    const { pathname, searchParams } = new URL(request.url());
    if (pathname === "/api/symbols/search" && request.method() === "GET" && searchParams.get("q") === "ZZA") {
      return route.fulfill({ json: { query: "ZZA", results: [{ symbol: "ZZAUTO", exchange: "SYNTH", currency: "USD" }] } });
    }
    if (!pathname.startsWith("/api/ledger/")) return route.continue();
    if (request.method() !== "GET") {
      errors.push(request.method() + " " + pathname);
      return route.fulfill({ status: 405 });
    }
    const send = json => route.fulfill({ json });
    if (pathname === "/api/ledger/books") return send([book]);
    if (pathname === "/api/ledger/periods") return send([period]);
    if (pathname === "/api/ledger/books/" + bookId + "/month-close") {
      return send(relocked ? { ...month, periods: [{ ...period, version: "5" }] } : month);
    }
    if (pathname === "/api/ledger/books/" + bookId + "/periods/" + periodId + "/month-close/evidence") {
      reads.push(Object.fromEntries(searchParams));
      if (deny) return route.fulfill({ status: 403, json: { detail: "Denied" } });
      return send({ ...evidence, referenceId: searchParams.get("referenceId"),
        ...(searchParams.get("history") === "true" ? { history: true, matchingCount: 0, journals: [] } : {}) });
    }
    if (pathname === "/api/ledger/periods/" + periodId + "/journal-entries") {
      return send([{ ledgerBookId: bookId, periodId, journalEntryId: journal.journalEntryId, timestamp: journal.recordedAt,
        description: "Current capital posting", totalDebits: 4120.55, totalCredits: 4120.55, lineCount: 2,
        lines: journal.lines.map(line => ({ entryId: line.entryId, journalEntryId: journal.journalEntryId,
          timestamp: journal.recordedAt, accountName: line.account, accountType: line.accountType,
          description: "Current capital posting", debit: Number(line.debit), credit: Number(line.credit) })) }]);
    }
    return route.continue();
  });
  await page.goto(base + "/accounting/close", { waitUntil: "domcontentloaded" });
  await page.getByRole("link", { name: "Check the month", exact: true }).click();
  const panel = page.getByRole("region", { name: "Lock evidence", exact: true });
  await panel.getByRole("button", { name: "Inspect lock evidence" }).focus();
  await page.keyboard.press("Enter");
  const summary = panel.locator("summary").filter({ hasText: journal.description });
  await summary.focus();
  await page.keyboard.press("Enter");
  await panel.getByRole("table").waitFor();
  assert.match(await panel.innerText(), /4,120\.55/);
  await checkAccessibility(page, panel, "expanded lock evidence");
  for (const [width, height] of viewports) {
    await page.setViewportSize({ width, height });
    assert.ok(await panel.evaluate(element => element.scrollWidth <= element.clientWidth + 1), "panel overflow at " + width);
    if (process.env.MERIDIAN_EVIDENCE_DIR && width === 1440) {
      await panel.scrollIntoViewIfNeeded();
      await panel.screenshot({ path: process.env.MERIDIAN_EVIDENCE_DIR + "/locked-journal.png" });
      // Keep the complete checklist inside the viewport, below the sticky workstation header.
      await page.setViewportSize({ width, height: 1460 });
      const monthPanel = page.locator("#month-close");
      await monthPanel.evaluate(element => element.scrollIntoView({ block: "center" }));
      await monthPanel.screenshot({ path: process.env.MERIDIAN_EVIDENCE_DIR + "/after.png" });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
  const [posted] = await Promise.all([context.waitForEvent("page"),
    panel.getByRole("link", { name: /Open current posted journal/ }).click()]);
  await posted.getByText("Current capital posting", { exact: false }).first().waitFor();
  assert.equal(new URL(posted.url()).searchParams.get("journalEntryId"), journal.journalEntryId);
  await posted.close();
  await panel.getByLabel("Journal population").selectOption("history");
  await panel.getByText("No journals from other periods were retained.").waitFor();
  await panel.getByLabel("Journal population").selectOption("month");
  await summary.waitFor();
  await panel.getByLabel(/Journal, line/).fill(sourceEventId);
  deny = true;
  await panel.getByRole("button", { name: "Find journals" }).click();
  await panel.getByText(/permission to read/).waitFor();
  assert.equal(await summary.count(), 0);
  deny = false;
  await panel.getByRole("button", { name: "Retry evidence" }).click();
  await summary.waitFor();
  assert.equal(reads.at(-1).referenceId, sourceEventId);
  const [bookmark] = await Promise.all([context.waitForEvent("page"),
    panel.getByRole("link", { name: "Open this lock in a new tab" }).click()]);
  const contribution = bookmark.locator("#month-lock").getByText(/Capital contribution/);
  await contribution.waitFor();
  assert.equal(new URL(bookmark.url()).searchParams.get("lockVersion"), "3");
  assert.equal(new URL(bookmark.url()).searchParams.has("referenceId"), false);
  const reference = bookmark.getByLabel(/Journal, line/);
  await contribution.click();
  await reference.fill(sourceEventId);
  const beforeSubject = reads.length;
  // Workstation context may change. Only the book, ledger period and version identify the retained population.
  await bookmark.getByRole("button", { name: /^Operating scope:/ }).click();
  const picker = bookmark.getByRole("dialog", { name: "Operating scope" });
  const subject = picker.getByRole("combobox", { name: "Subject symbol" });
  await subject.fill("ZZA");
  await picker.getByRole("option", { name: /ZZAUTO.*SYNTH.*USD/ }).waitFor();
  const apply = picker.getByRole("button", { name: "Apply scope", exact: true });
  await checkAccessibility(bookmark, picker, "subject suggestions");
  for (const [width, height] of viewports) {
    await bookmark.setViewportSize({ width, height });
    assert.ok(await subject.evaluate(input => input === document.activeElement && input.getAttribute("aria-expanded") === "true"),
      "Subject keeps keyboard focus and suggestions at " + width);
    assert.ok(await apply.evaluate(button => {
      const dialog = button.closest('[role="dialog"]');
      const bounds = dialog.getBoundingClientRect();
      const rect = button.getBoundingClientRect();
      return dialog.scrollWidth <= dialog.clientWidth + 1 && rect.top >= bounds.top && rect.bottom <= bounds.bottom;
    }), "Apply scope visible with suggestions at " + width);
  }
  await bookmark.keyboard.press("ArrowDown");
  await bookmark.keyboard.press("Enter");
  assert.equal(await subject.inputValue(), "ZZAUTO");
  await apply.click();
  const selected = bookmark.getByRole("button", { name: /^Operating scope:.*ZZAUTO/ });
  await selected.waitFor();
  await bookmark.waitForURL(url => url.searchParams.get("symbol") === "ZZAUTO");
  assert.equal(await reference.inputValue(), sourceEventId);
  assert.ok(await bookmark.locator("#month-lock").getByRole("table").isVisible());
  assert.equal(reads.length, beforeSubject);
  await bookmark.reload({ waitUntil: "domcontentloaded" });
  await contribution.waitFor();
  await selected.waitFor();
  assert.equal(await reference.inputValue(), "");
  const applied = new URL(bookmark.url()).searchParams;
  assert.equal(applied.get("ledgerBookId"), bookId);
  assert.equal(applied.get("periodId"), periodId);
  assert.equal(applied.get("lockVersion"), "3");
  assert.match(await bookmark.locator("#month-lock").innerText(), /Whole book/);
  assert.equal(reads.at(-1).referenceId, undefined);
  assert.equal(reads.at(-1).symbol, undefined);
  const count = reads.length;
  relocked = true;
  await bookmark.reload({ waitUntil: "domcontentloaded" });
  await bookmark.getByText("This link does not match the current lock").waitFor();
  assert.equal(await contribution.count(), 0);
  assert.equal(reads.length, count);
  await bookmark.close();
  relocked = false;
  // Older links without a version deliberately follow the current lock.
  await page.goto(base + "/accounting/workflow?ledgerBookId=" + bookId + "&periodId=" + periodId + "#month-lock",
    { waitUntil: "domcontentloaded" });
  const linked = page.locator("#month-lock").getByText(/Capital contribution/);
  await linked.waitFor();
  await page.reload({ waitUntil: "domcontentloaded" });
  await linked.waitFor();
  assert.ok(reads.every(read => read.periodVersion === "3"));
  assert.deepEqual(errors, []);
  console.log("Month review passed in Chromium", browser.version(), "with", reads.length, "synthetic snapshot reads and no ledger writes.");
} finally {
  await browser.close();
}
