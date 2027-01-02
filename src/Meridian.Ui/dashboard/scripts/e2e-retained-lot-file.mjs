#!/usr/bin/env node
/* global process, URL, console, window */
/** Run against the fixture-only workstation. Use real routes, the command palette and a browser download. */
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { chromium } from "playwright";
import { chromiumLaunchOptions } from "./design-system-smoke-helpers.mjs";

const bookId = "11111111-1111-4111-8111-111111111111";
const accountId = "99999999-9999-4999-8999-999999999999";
const statementDate = "2026-06-30";
const stagedAtUtc = "2026-07-01T10:00:00Z";
const book = { ledgerBookId: bookId, fundProfileId: "synthetic-entity", fundStructureNodeId: bookId,
  fundStructureNodeKind: "Fund", displayName: "Synthetic entity book", baseCurrency: "USD",
  createdAt: stagedAtUtc, updatedAt: stagedAtUtc, accountingBasis: "Primary",
  accountingPolicyId: "policy", accountingPolicyVersion: "1" };
const files = [
  { stageId: "a".repeat(32), sourceFileName: "first.csv", accountId: "SYNTH-1" },
  { stageId: "b".repeat(32), sourceFileName: "second.csv", accountId: "SYNTH-2" }
].map(file => ({ ...file, asOfDate: statementDate, stagedBy: "synthetic", stagedAtUtc, sourceSystem: "meridian",
  profileId: "meridian-open-lots-v1", profileRevision: 1, status: "Ready" }));
const [first, second] = files;
function stage(file) {
  const totals = { lots: 1, knownLongCost: 100, knownShortCost: 0, unknownCostLots: 0 };
  const acquisitionDate = "2024-01-05";
  return { ...file, stageHash: file.stageId.repeat(2), unmappedColumns: [], diagnostics: [],
    rows: [{ accountId: file.accountId, asOfDate: file.asOfDate, rowNumber: 2, disposition: "Accepted", instrumentIdType: "TICKER", instrumentId: "XYZ", lotId: "0007",
      acquisitionDate, holdingPeriodStart: null, quantity: 10, costPerUnit: null, costTotal: 100, currency: "USD" }],
    controlTotals: { lots: 1, currencies: [{ currency: "USD", ...totals }],
      instruments: [{ instrumentKey: "TICKER:XYZ:USD", quantity: 10, ...totals, unknownDateLots: 0,
        earliestAcquisition: acquisitionDate, latestAcquisition: acquisitionDate }] } };
}

const opening = { ledgerBookId: bookId, bookName: book.displayName, currency: "USD",
  accounts: [{ accountId, displayName: "Synthetic account", institution: "Synthetic broker" }],
  accountId: null, statementDate: null, lotFileId: null, statementDates: [], lotFiles: [], review: null, canPost: false };
const review = { status: "Blocked", openingDate: "2026-07-01", cash: null, securitiesCost: "0", total: null,
  positions: [], lots: [], blockers: ["The closing statement is unavailable."], notes: [],
  selfAttested: false, attestation: "No posting attestation is available while this review is blocked.", reviewToken: null, posted: null };
const receipt = { journalEntryId: "30000000-0000-4000-8000-000000000001", periodId: "22222222-2222-4222-8222-222222222222",
  postedAtUtc: "2026-07-02T11:30:00Z", postedBy: "synthetic", journals: 2 };
const acquired = { symbol: "XYZ", lotId: "0007", acquiredDate: "2024-01-05", holdingPeriodStart: "2024-01-05",
  quantity: "10", cost: "100", journalEntryId: "40000000-0000-4000-8000-000000000001" };
const posted = { ...review, status: "Posted", cash: "250.25", securitiesCost: "100", total: "350.25", blockers: [],
  positions: [{ symbol: "XYZ", name: null, statementQuantity: null, lotQuantity: "10", cost: "100", lots: 1, matches: true }],
  lots: [acquired],
  selfAttested: true, attestation: "Self-attested.", posted: receipt };
const journal = { ledgerBookId: bookId, periodId: receipt.periodId, journalEntryId: receipt.journalEntryId,
  timestamp: receipt.postedAtUtc, description: "Opening cash from the statement of 2026-06-30",
  totalDebits: 250.25, totalCredits: 250.25, lineCount: 2, lines: ["Cash", "Capital"].map((accountName, i) => ({
    entryId: "30000000-0000-4000-8000-00000000000" + (i + 2), journalEntryId: receipt.journalEntryId,
    accountName, accountType: i ? "Equity" : "Asset", timestamp: receipt.postedAtUtc, description: "Opening cash",
    debit: i ? 0 : 250.25, credit: i ? 250.25 : 0
  })) };
const acquisition = { ...journal, journalEntryId: acquired.journalEntryId,
  description: "Opening lot of XYZ acquired 2024-01-05", totalDebits: 100, totalCredits: 100,
  lines: journal.lines.map((line, i) => ({ ...line, entryId: "40000000-0000-4000-8000-00000000000" + (i + 2),
    journalEntryId: acquired.journalEntryId, accountName: i ? "Capital" : "Securities", description: "Opening lot of XYZ",
    debit: i ? 0 : 100, credit: i ? 100 : 0 })) };
const stagePath = "/api/portfolio/lot-exchange/stages";
const csv = file => "account,quantity\n" + file.accountId + ",10\n";
const base = "http://127.0.0.1:" + Number(process.argv[2] ?? "5164") + "/workstation";
const original = base + "/portfolio/tax-lots?stageId=" + first.stageId;

async function palette(tab) {
  await tab.keyboard.press("Control+k");
  await tab.locator("#command-palette-search").waitFor();
  return tab.locator(".command-palette-results");
}

async function checkPanel(panel) {
  const issues = await panel.evaluate(async element => {
    const { violations } = await window.axe.run(element, {
      runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] }
    });
    return violations.map(rule => [rule.id, rule.nodes.map(node => node.target)]);
  });
  assert.deepEqual(issues, []);
}

const browser = await chromium.launch(chromiumLaunchOptions());
try {
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, reducedMotion: "reduce" });
  context.setDefaultTimeout(90000);
  const errors = [];
  const reads = [];
  const downloads = [];
  let alreadyPosted = false;
  let pastRecentFiles = false;
  context.on("page", tab => tab.on("pageerror", error => errors.push(error.message)));
  await context.route("**/api/**", route => {
    const request = route.request();
    const { pathname, searchParams } = new URL(request.url());
    if (!pathname.startsWith("/api/ledger/") && !pathname.startsWith("/api/portfolio/lot-exchange/") &&
        !pathname.startsWith("/api/portfolio/holdings-migrations/")) return route.continue();
    if (request.method() !== "GET") {
      errors.push(request.method() + " " + pathname);
      return route.fulfill({ status: 405 });
    }
    const send = json => route.fulfill({ json });
    if (pathname === "/api/ledger/books") return send([book]);
    if (pathname === "/api/ledger/periods/" + receipt.periodId + "/journal-entries") return send([acquisition, journal]);
    if (pathname === "/api/ledger/books/" + bookId + "/account-opening") {
      if (!searchParams.has("accountId")) return send(opening);
      const lotFileId = searchParams.get("lotFileId");
      if (searchParams.get("accountId") !== accountId ||
          (lotFileId && (lotFileId !== first.stageId || searchParams.get("statementDate") !== statementDate))) {
        errors.push("Opening selection changed");
        return route.fulfill({ status: 400 });
      }
      if (alreadyPosted) return send({ ...opening, accountId, statementDate, statementDates: [statementDate], review: posted });
      return send({ ...opening, accountId, statementDate, statementDates: [statementDate], review, lotFileId,
        lotFileListIncomplete: pastRecentFiles,
        lotFiles: pastRecentFiles && !lotFileId ? [] : [{ lotFileId: first.stageId, fileName: first.sourceFileName,
          externalAccount: first.accountId, stagedAtUtc, stagedBy: first.stagedBy }] });
    }
    if (pathname === "/api/portfolio/lot-exchange/profiles") return send({ profiles: [], unreadable: 0 });
    if (pathname === "/api/portfolio/holdings-migrations/stages") return send({ stages: [], unreadable: 0, truncated: false });
    if (pathname === stagePath) return send({ stages: files, unreadable: 0, truncated: false });
    for (const file of files) {
      const path = stagePath + "/" + file.stageId;
      if (pathname === path) {
        reads.push(file.stageId);
        return send(stage(file));
      }
      if (pathname === path + "/lots.csv") {
        downloads.push(file.stageId);
        return route.fulfill({ body: csv(file), contentType: "text/csv" });
      }
    }
    return route.continue();
  });

  const page = await context.newPage();
  await page.goto(base + "/accounting/close", { waitUntil: "domcontentloaded" });
  await page.getByRole("link", { name: "Valuation and period operations", exact: true }).click();
  const panel = page.getByRole("region", { name: "Opening balances", exact: true });
  await panel.getByRole("button", { name: "Review opening balances" }).click();
  await panel.getByLabel("Account", { exact: true }).selectOption(accountId);
  const file = panel.getByLabel("Lot file", { exact: true });
  await file.waitFor();
  const inspect = panel.getByRole("link", { name: "Inspect selected lot file in a new tab" });
  assert.equal(await inspect.count(), 0);
  await file.selectOption(first.stageId);
  await inspect.waitFor();
  await page.addScriptTag({ path: createRequire(import.meta.url).resolve("axe-core/axe.min.js") });
  await checkPanel(panel);
  assert.ok((await panel.innerText()).includes("Pending checks"));
  assert.equal(await panel.getByRole("link", { name: /Inspect opening journal/ }).count(), 0);
  assert.equal(await panel.getByRole("button", { name: "Post opening balances" }).count(), 0);
  const [tab] = await Promise.all([context.waitForEvent("page"), inspect.click()]);
  const summary = tab.locator('[aria-label="Stage summary"]');
  await summary.getByText(first.accountId).waitFor();
  assert.equal(tab.url(), original);
  const jump = tab.getByRole("button", { name: "Go to file review" });
  await jump.focus();
  await tab.keyboard.press("Enter");
  const heading = tab.getByRole("heading", { name: /3\. Review first\.csv/ });
  assert.ok(await heading.evaluate(node => node.ownerDocument.activeElement === node && node.getBoundingClientRect().top >= 0
    && node.getBoundingClientRect().bottom <= window.innerHeight), "The selected review is visible and has keyboard focus");
  assert.equal(tab.url(), original);
  const menu = await palette(tab);
  await menu.getByRole("button", { name: /Pin Tax lots/i }).first().click();
  await tab.keyboard.press("Escape");
  await tab.getByRole("button", { name: /Open stage second\.csv,/ }).click();
  await summary.getByText(second.accountId).waitFor();
  assert.equal(new URL(tab.url()).searchParams.get("stageId"), second.stageId);

  const previouslyRead = reads.length;
  const pinned = (await palette(tab)).locator('a[href*="stageId=' + first.stageId + '"]').first();
  await pinned.focus();
  await tab.keyboard.press("Enter");
  await tab.waitForURL(original);
  await summary.getByText(first.accountId).waitFor();
  assert.ok(reads.slice(previouslyRead).includes(first.stageId), "The pin must re-read the selected stage");
  const [download] = await Promise.all([tab.waitForEvent("download"),
    tab.getByRole("button", { name: "Download lots CSV", exact: true }).click()]);
  assert.deepEqual(downloads, [first.stageId]);
  assert.equal(download.suggestedFilename(), "open-lots-" + first.stageId + ".csv");
  let contents = "";
  for await (const chunk of await download.createReadStream()) contents += chunk.toString();
  assert.equal(contents, csv(first));
  await download.delete();
  await tab.close();
  assert.equal(await file.inputValue(), first.stageId);
  assert.equal(await panel.getByLabel("Closing statement").inputValue(), statementDate);
  assert.equal(await panel.getByLabel("Account", { exact: true }).inputValue(), accountId);
  pastRecentFiles = true;
  await file.selectOption("");
  await panel.getByText("Find a file outside this list").click();
  await panel.getByLabel("Saved Tax lots link").fill(original);
  await checkPanel(panel);
  await panel.getByRole("button", { name: "Review linked file" }).click();
  await inspect.waitFor();
  assert.equal(await file.inputValue(), first.stageId);
  assert.equal(await inspect.getAttribute("href"), new URL(original).pathname + new URL(original).search);
  // A second session has already posted the opening. Re-reading it must not replay any action.
  alreadyPosted = true;
  await panel.getByRole("button", { name: "Reload opening" }).click();
  const inspectJournal = panel.getByRole("link", { name: "Inspect opening journal in a new tab" });
  await inspectJournal.waitFor();
  const holdings = panel.getByRole("table", { name: "Opening holdings" });
  await holdings.getByText("Posted quantity").waitFor();
  assert.doesNotMatch(await holdings.innerText(), /Agrees|On the statement/i);
  await checkPanel(panel);
  assert.equal(await inspect.count(), 0);
  assert.equal(await panel.getByRole("button", { name: "Post opening balances" }).count(), 0);
  const inspectAcquisition = panel.getByRole("link", { name: "Inspect lot 0007 journal in a new tab" });
  for (const [link, expected] of [[inspectJournal, journal], [inspectAcquisition, acquisition]]) {
    const [entry] = await Promise.all([context.waitForEvent("page"), link.click()]);
    await entry.getByText(expected.description, { exact: false }).first().waitFor();
    assert.deepEqual(Object.fromEntries(new URL(entry.url()).searchParams),
      { ledgerBookId: bookId, periodId: receipt.periodId, journalEntryId: expected.journalEntryId });
    await entry.close();
  }
  assert.ok((await panel.innerText()).includes("350.25 USD"));
  assert.deepEqual(errors, []);
  console.log("Verified pin, CSV path, filename and content, older file, receipt, cash and acquisition journals. Three opening states passed axe.");
} finally {
  await browser.close();
}
