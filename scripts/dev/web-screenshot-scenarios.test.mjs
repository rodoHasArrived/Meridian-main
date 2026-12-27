import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { readFile } from "node:fs/promises";
import {
  createScreenshotApiResolver,
  loadScreenshotScenarioModule,
  scenarioCapture,
  setupScenarioApiMocking
} from "./web-screenshot-scenarios.mjs";

const repoRoot = fileURLToPath(new URL("../../", import.meta.url));
let source;
before(async () => {
  source = await loadScreenshotScenarioModule(path.join(repoRoot, "src/Meridian.Ui/dashboard"));
});
after(async () => source?.close());

test("default accounting screenshots use the typed payload without a JSON copy", async () => {
  const fixtures = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-fixtures.json"), "utf8"));
  assert.equal(Object.hasOwn(fixtures.routes, "/api/workstation/accounting"), false);
  const resolver = createScreenshotApiResolver(source.module, fixtures.routes, { strict: true });
  const response = resolver.resolve("http://localhost/api/workstation/accounting");
  assert.equal(response.status, 200);
  assert.deepEqual(response.body, source.module.accountingPayload);
  assert.equal(response.headers["x-meridian-scenario"], "accounting.normal");
  resolver.assertNoUnexpectedRequests();
});

test("default Portfolio captures carry a consistent marked book independent of the brokerage household", async () => {
  const fixtures = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-fixtures.json"), "utf8"));
  const resolver = createScreenshotApiResolver(source.module, fixtures.routes, { strict: true });
  const book = resolver.resolve("/api/workstation/portfolio").body;
  // 38 AAPL at 188.40 (cost 142.20) and 120 VTI at 254.50 (cost 205.00).
  assert.deepEqual(book.positions.map(row => [row.symbol, row.marketValue]), [
    ["AAPL", "7159.20"], ["VTI", "30540.00"]
  ]);
  const expected = [
    ["portfolio-total-exposure", "GrossMarketValue", "37699.20"],
    ["portfolio-unrealized-pnl", "MarkedPnl", "7695.60"],
    ["portfolio-cash", "Cash", "87500.00"],
    ["portfolio-value", "BookValue", "125199.20"]
  ];
  for (const [id, basis, amount] of expected) {
    const cards = book.metrics.filter(metric => metric.id === id);
    assert.equal(cards.length, 1, id);
    const value = cards[0].financialValue;
    assert.equal(value?.exactValue, amount, id);
    assert.equal(value.currency, "USD");
    assert.equal(value.basis, basis);
    assert.equal(value.availability, "Complete");
  }
  resolver.assertNoUnexpectedRequests();
});

test("the shared accounting payload retains the approval inbox capture's populated queue", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  const capture = routeConfig.captures.find((item) => item.path === "/accounting/approvals/inbox");
  assert.ok(capture, "Approval inbox capture must remain registered");
  const resolver = createScreenshotApiResolver(source.module, {}, { strict: true });
  const response = resolver.resolve("/api/workstation/accounting");
  const approvals = response.body.closePlans?.flatMap((plan) => plan.approvals) ?? [];
  assert.ok(approvals.length > 0, "Approval inbox screenshot requires a populated approval queue");
  for (const approval of approvals) {
    assert.ok(approval.approvalId, "Approval rows must link to a retained decision reference");
    assert.ok(capture.waitForTexts.includes(approval.label), "Approval readiness must match the shared payload");
  }
  resolver.assertNoUnexpectedRequests();
});

test("every screenshot variant preserves shared bodies, explicit status, headers, and delay", () => {
  for (const [id, status] of Object.entries({
    "accounting.normal": 200,
    "accounting.empty": 200,
    "accounting.delayed": 200,
    "accounting.forbidden": 403,
    "accounting.failed": 500
  })) {
    const scenario = source.module.getScenario(id);
    const expected = source.module.resolveScenarioResponse(scenario, "/api/workstation/accounting");
    const resolver = createScreenshotApiResolver(source.module, {
      "/api/workstation/accounting": { obsoleteDuplicate: true }
    }, { scenarioId: id, strict: true });
    const actual = resolver.resolve("http://localhost/api/workstation/accounting", "GET");
    assert.equal(actual.status, status, id);
    assert.deepEqual(actual, expected, id);
    if (id === "accounting.empty") assert.deepEqual(actual.body.reconciliationQueue, []);
    if (id === "accounting.delayed") assert.ok(actual.delayMs > 0);
  }
});

test("strict capture rejects unexpected children and write methods instead of prefix matching", () => {
  for (const [url, method] of [
    ["http://localhost/api/screenshot-only/undeclared?account=missing", "GET"],
    ["http://localhost/api/screenshot-only", "POST"]
  ]) {
    const resolver = createScreenshotApiResolver(source.module, {
      "/api/screenshot-only": { registered: true }
    }, { scenarioId: "accounting.normal", strict: true });
    assert.throws(() => resolver.resolve(url, method), (error) => {
      assert.match(error.message, /Unexpected API request/);
      assert.ok(error.message.includes(`${method} ${url}`));
      assert.ok(error.message.includes("accounting.normal"));
      return true;
    });
    assert.equal(resolver.unexpectedRequests.length, 1);
    assert.throws(() => resolver.assertNoUnexpectedRequests(), /Unexpected API request/);
  }
});

test("legacy fixture reads require an exact path and known supporting fixtures are available", () => {
  const resolver = createScreenshotApiResolver(source.module, {
    "/api/screenshot-only": { registered: true }
  }, { scenarioId: "accounting.normal", strict: true });
  assert.deepEqual(resolver.resolve("/api/screenshot-only?scope=all").body, { registered: true });
  assert.equal(resolver.resolve("/api/workstation/first-run/").status, 200);
  resolver.assertNoUnexpectedRequests();
});

test("every capture answers the investigations list the shell reads on page load", async () => {
  const fixtures = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-fixtures.json"), "utf8"));
  const endpoint = "/api/workstation/operator/investigations";
  for (const scenarioId of [undefined, "accounting.normal"]) {
    const resolver = createScreenshotApiResolver(source.module, fixtures.routes, { scenarioId, strict: true });
    const response = resolver.resolve(endpoint);
    assert.equal(response.status, 200);
    assert.deepEqual(response.body, []);
    assert.throws(() => resolver.resolve(endpoint, "POST"));
  }
});

test("the shell's declared first-run endpoint receives the retained screenshot workspace", async () => {
  const endpoints = await readFile(path.join(repoRoot, "src/Meridian.Ui/dashboard/src/lib/workstation-endpoints.ts"), "utf8");
  const statusPath = endpoints.match(/\bfirstRunStatus:\s*"([^"]+)"/)?.[1];
  assert.ok(statusPath, "The shell must declare its first-run status endpoint");
  const fixtures = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-fixtures.json"), "utf8"));
  const resolver = createScreenshotApiResolver(source.module, fixtures.routes, { strict: true });
  const response = resolver.resolve(`${statusPath}?capture=activation`);

  assert.equal(response.status, 200);
  assert.equal(response.body.isComplete, true);
  assert.equal(response.body.workspace.isSample, false,
    "Screenshot activation must use the retained primary workspace, not the sample bootstrap fallback");
  assert.deepEqual(response.body, fixtures.routes[statusPath]);
  resolver.assertNoUnexpectedRequests();
});

test("the first-run fixture cannot answer unknown children or activation writes", async () => {
  const fixtures = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-fixtures.json"), "utf8"));
  for (const [route, method] of [
    ["/api/workstation/first-run/unknown", "GET"],
    ["/api/workstation/first-run/", "POST"],
    ["/api/workstation/first-run/complete", "POST"]
  ]) {
    const resolver = createScreenshotApiResolver(source.module, fixtures.routes, { strict: true });
    assert.throws(() => resolver.resolve(route, method), /Unexpected API request/);
    assert.equal(resolver.unexpectedRequests.length, 1);
  }
});

test("scenario captures carry the preview selector and derive readiness from the same payload", () => {
  for (const id of Object.keys(source.module.scenarios)) {
    const scenario = source.module.getScenario(id);
    const preview = new URL(scenario.previewPath, "http://localhost");
    const capture = scenarioCapture({ name: id, path: `${preview.pathname}?filter=open` }, scenario, source.module);
    const parameters = new URL(capture.path, "http://localhost").searchParams;
    assert.equal(parameters.get("filter"), "open");
    for (const [key, value] of preview.searchParams) assert.equal(parameters.get(key), value);
    assert.equal(new URL(capture.path, "http://localhost").searchParams.get("scenario"), id);
    assert.equal(capture.previewUrl, source.module.scenarioPreviewUrl(scenario));
    assert.deepEqual(capture.waitForTexts, scenario.waitForTexts);
    assert.equal(capture.scenario, id);
    assert.ok(capture.name.includes(id.replaceAll(".", "-")));
  }
  const normal = source.module.getScenario("accounting.normal");
  assert.ok(normal.waitForTexts.includes(source.module.accountingPayload.reconciliationQueue[0].strategyName));
});

test("scoped financial screenshots do not silently use unscoped balances", () => {
  const resolver = createScreenshotApiResolver(source.module, {
    "/api/workstation/portfolio": { outdated: true }
  }, { scenarioId: "integrity.denied", strict: true });
  assert.equal(resolver.resolve("/api/workstation/portfolio").status, 403);
  assert.throws(() => resolver.resolve("/api/workstation/portfolio?account=B"), /Unexpected API request/);
});

test("custom financial datasets retain headings without waiting for other accounts' sample rows", () => {
  const capture = { name: "portfolio", path: "/portfolio", waitForText: "Execution-linked holdings", waitForTexts: ["VTI"] };
  const scenario = source.module.getScenario("integrity.partial");
  const selected = scenarioCapture(capture, scenario, source.module);
  assert.equal(selected.waitForText, capture.waitForText);
  assert.deepEqual(selected.waitForTexts, ["Total exposure", "NVDA"]);
});

test("populated scenarios preserve each selected route's readiness contract", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  const inbox = routeConfig.captures.find((capture) => capture.id === "W03I4");
  const reconciliation = routeConfig.captures.find((capture) => capture.id === "W03A");
  for (const id of ["accounting.normal", "accounting.delayed"]) {
    const scenario = source.module.getScenario(id);
    const selectedInbox = scenarioCapture(inbox, scenario, source.module);
    assert.equal(selectedInbox.waitForText, inbox.waitForText);
    assert.deepEqual(selectedInbox.waitForTexts, inbox.waitForTexts);
    assert.ok(!selectedInbox.waitForTexts.includes(source.module.accountingPayload.reconciliationQueue[0].strategyName));

    const selectedReconciliation = scenarioCapture(reconciliation, scenario, source.module);
    assert.equal(selectedReconciliation.waitForText, reconciliation.waitForText);
    for (const text of [...reconciliation.waitForTexts, ...scenario.waitForTexts]) {
      assert.ok(selectedReconciliation.waitForTexts.includes(text), `Missing readiness text: ${text}`);
    }
    assert.ok(selectedReconciliation.waitForTexts.includes("Reconciliation run"));
    assert.ok(selectedReconciliation.waitForTexts.includes(source.module.accountingPayload.breakQueue[0].reason));
    assert.deepEqual(selectedReconciliation.waitForSelectors, reconciliation.waitForSelectors);
    assert.ok(selectedReconciliation.requiredApiRoutes.includes("/api/workstation/reconciliation/break-queue"));
  }
});

test("scenario selection retains selectors and stale-state checks from the selected capture", () => {
  const capture = {
    name: "accounting-inbox",
    path: "/accounting/approvals/inbox",
    waitForText: "Close plan approvals",
    waitForTexts: ["Reviewer checklist"],
    waitForSelectors: ["[data-approval-ready]"],
    waitForAbsentTexts: ["Loading approvals"]
  };
  const selected = scenarioCapture(capture, source.module.getScenario("accounting.normal"), source.module);
  assert.deepEqual(selected.waitForSelectors, capture.waitForSelectors);
  assert.deepEqual(selected.waitForAbsentTexts, capture.waitForAbsentTexts);
});

function pageStub() {
  let handler;
  return {
    page: { async route(_pattern, callback) { handler = callback; } },
    async request(url, method = "GET") {
      let fulfilled;
      let continued = false;
      await handler({
        request: () => ({ url: () => url, method: () => method }),
        async fulfill(response) { fulfilled = response; },
        async continue() { continued = true; }
      });
      return { fulfilled, continued };
    }
  };
}

test("the Playwright adapter preserves error status and signals strict failure outside the UI", async () => {
  const stub = pageStub();
  const errors = [];
  const resolver = createScreenshotApiResolver(source.module, {}, { scenarioId: "accounting.forbidden", strict: true });
  await setupScenarioApiMocking(stub.page, resolver, (message) => errors.push(message));
  const forbidden = await stub.request("http://localhost/api/workstation/accounting");
  assert.equal(forbidden.fulfilled.status, 403);
  assert.equal(JSON.parse(forbidden.fulfilled.body).detail, "Accounting scenario access is forbidden.");
  const unexpected = await stub.request("http://localhost/api/screenshot-unknown");
  assert.equal(unexpected.fulfilled.status, 500);
  assert.match(errors[0], /Unexpected API request/);
  assert.throws(() => resolver.assertNoUnexpectedRequests(), /screenshot-unknown/);
  const moduleImport = await stub.request("http://localhost/workstation/src/lib/api/example.ts");
  assert.equal(moduleImport.continued, true);
});

test("the Playwright adapter waits for the declared response delay", async () => {
  const stub = pageStub();
  await setupScenarioApiMocking(stub.page, {
    scenario: { id: "delay-test" },
    resolve: () => ({ status: 200, body: { ready: true }, delayMs: 40 })
  }, (message) => assert.fail(message));
  const started = Date.now();
  const result = await stub.request("http://localhost/api/delayed");
  assert.ok(Date.now() - started >= 35);
  assert.equal(result.fulfilled.status, 200);
});


test("ledger readiness checks the search control and loaded book and period before capture", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  const fixtures = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-fixtures.json"), "utf8"));
  const capture = routeConfig.captures.find((item) => item.id === "W03I");
  const book = fixtures.routes["/api/ledger/books"][0];
  const period = fixtures.routes["/api/ledger/periods"].find((item) => item.ledgerBookId === book.ledgerBookId);
  const searchLabel = "Search by account, amount, journal ID, source, security, entity";

  assert.ok(capture.waitForSelectors.includes(`input#ledger-search[aria-label="${searchLabel}"]`));
  assert.ok(!capture.waitForTexts.includes(searchLabel), "An input's accessible label is not rendered text");
  assert.ok(capture.waitForSelectors.includes(`#ledger-book-select:has(option:checked[value="${book.ledgerBookId}"])`));
  assert.ok(capture.waitForSelectors.includes(`#ledger-period-select:has(option:checked[value="${period.periodId}"])`));
  assert.ok(capture.waitForTexts.includes("Cash sweep receipt"));
  assert.ok(capture.waitForTexts.includes("Investor contribution recorded"));
  assert.ok(capture.waitForAbsentTexts.includes("Loading posted journal entries for this period."));
});

test("journal readiness waits for the current heading and populated balanced draft", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  const fixtures = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-fixtures.json"), "utf8"));
  const capture = routeConfig.captures.find((item) => item.id === "W03J");
  const workbench = fixtures.routes["/api/ledger/journal-entry-workbench"];
  assert.ok(capture.requiredApiRoutes.includes("/api/ledger/journal-entry-workbench"));
  assert.equal(capture.waitForText, "Manual journal entry workbench");
  assert.ok(capture.waitForTexts.includes(capture.waitForText));
  assert.ok(capture.waitForTexts.includes(workbench.drafts[0].memo), "Readiness must prove the fixture draft loaded");
  assert.ok(capture.waitForTexts.includes("Balanced"), "Readiness must still prove the populated balance state");
  assert.ok(!capture.waitForTexts.includes("Manual journal entries"), "Removed introductory copy is not a readiness signal");
});

test("reconciliation readiness proves the loaded selected queue row and inspector", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  const capture = routeConfig.captures.find((item) => item.id === "W03A");
  const selectedBreak = source.module.accountingPayload.breakQueue[0];
  const selectedRun = source.module.accountingPayload.reconciliationQueue.find((run) => run.runId === selectedBreak.runId);
  assert.equal(capture.waitForText, "Reconciliation break queue");
  assert.ok(capture.waitForTexts.includes(selectedBreak.strategyName));
  assert.ok(capture.waitForTexts.includes(selectedBreak.reason));
  assert.ok(selectedRun, "The selected break must belong to a retained reconciliation run");
  assert.ok(capture.waitForSelectors.includes(`#reconciliation-run-picker[role="combobox"][value="${selectedRun.strategyName} · ${selectedRun.openBreakCount} open"]`));
  assert.ok(capture.waitForSelectors.some((selector) => selector.includes(`data-dense-row-id="${selectedBreak.breakId}"`) && selector.includes('aria-selected="true"')));
  assert.ok(capture.waitForSelectors.includes(`[aria-label="Case inspector"][data-case-id="${selectedBreak.breakId}"][aria-busy="false"]`));
  assert.ok(capture.waitForSelectors.some((selector) => selector.includes('[aria-label="Case inspector"]') && selector.includes(selectedBreak.breakId)));
  assert.ok(capture.waitForSelectors.some((selector) => selector.includes('[aria-label="Case decisions"]') && selector.includes('button:not([disabled])')));
  assert.ok(capture.waitForAbsentTexts.includes("Loading reconciliation break queue..."));
  for (const obsolete of ["Open breaks", "Intraday Vol Carry", "Statement runs", "Reconciliation Casework"]) {
    assert.ok(!capture.waitForTexts.includes(obsolete), `Readiness must not wait for hidden supporting content: ${obsolete}`);
  }
});

test("scenario fallback readiness waits for the selected break rather than an unselected run", () => {
  for (const id of ["accounting.normal", "accounting.delayed"]) {
    const scenario = { ...source.module.getScenario(id), waitForTexts: undefined };
    const capture = scenarioCapture({ name: "reconciliation", path: "/accounting/reconciliation" }, scenario, source.module);
    const selectedBreak = source.module.accountingPayload.breakQueue[0];
    assert.deepEqual(capture.waitForTexts, ["Reconciliation run", "Reconciliation break queue", selectedBreak.strategyName, selectedBreak.reason]);
  }
});

test("match workbench readiness proves the retained selected case and its evidence link", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  const capture = routeConfig.captures.find((item) => item.id === "W03I2");
  const selectedBreak = source.module.accountingPayload.breakQueue[0];
  assert.ok(capture.waitForTexts.includes(selectedBreak.reason));
  assert.ok(capture.waitForTexts.includes("Disagreement"));
  assert.ok(capture.waitForTexts.includes("Retained comparison and lineage"));
  assert.ok(capture.waitForTexts.includes("Retained evidence"));
  assert.ok(capture.waitForSelectors.includes(`[aria-label="Case inspector"][data-case-id="${selectedBreak.breakId}"][aria-busy="false"]`));
  assert.ok(capture.waitForSelectors.includes(`[aria-label="Case inspector"] a[href="/workstation/reporting/evidence?subjectKind=reconciliation-break&subjectId=${encodeURIComponent(selectedBreak.breakId)}"]:visible`));
  assert.ok(capture.waitForSelectors.includes(`#match-selected-case:has(option:checked[value="${selectedBreak.breakId}"])`));
  assert.ok(capture.waitForSelectors.includes('[aria-label="Case inspector"] summary:has-text("Case identifiers")'));
  for (const obsolete of ["Open breaks", "Record match decision", "Review retained evidence", "Source lineage"]) {
    assert.ok(!capture.waitForTexts.includes(obsolete), `Readiness must match retained case evidence: ${obsolete}`);
  }
});

test("exact report review readiness targets the selected accessible tab and its generated panel", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  const capture = routeConfig.captures.find((item) => item.id === "W04I1A");
  assert.ok(capture.waitForSelectors.includes('[role="tab"][data-tab-id="changes"][aria-selected="true"]'));
  assert.ok(capture.waitForSelectors.includes('[role="tabpanel"][id$="-panel-changes"]:not([hidden])'));
  assert.ok(!capture.waitForSelectors.includes("#tab-panel-changes:not([hidden])"));
  assert.ok(capture.requiredApiRoutes.includes("/api/fund-structure/reporting/runs/report-run-investor-202605/review"));
  assert.ok(capture.waitForTexts.includes("Reviewed run version 6"));
  const detail = routeConfig.captures.find((item) => item.id === "W04I2");
  assert.ok(detail.requiredApiRoutes.includes("/api/fund-structure/reporting/runs/report-run-investor-202605/review"));
  assert.ok(detail.waitForTexts.includes("Materiality not assessed"));
  assert.ok(detail.waitForAbsentTexts.includes("Review evidence unavailable"));
});

test("instrument readiness retains exact identity without requiring a visible internal key", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  const capture = routeConfig.captures.find((item) => item.id === "W02D1");
  assert.ok(capture.waitForTexts.includes("Ticker AAPL"));
  assert.ok(!capture.waitForTexts.includes("sec-dev-001"));
  assert.ok(capture.waitForSelectors.includes('[data-instrument-id="sec-dev-001"]'));
  assert.ok(capture.waitForSelectors.includes('[role="tab"][data-tab-id="positions"][aria-selected="true"]'));
  assert.ok(capture.waitForTexts.includes("38 units"));
  assert.ok(capture.waitForTexts.includes("alpaca-roth"));
  assert.ok(capture.requiredApiRoutes.includes("/api/workstation/security-master/securities/sec-dev-001"));
});

test("close readiness retains measured check coverage and the posting blocker", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  for (const name of ["web-accounting-operations-continuity", "web-close-legacy-redirect", "web-close-legacy-route"]) {
    const capture = routeConfig.captures.find((item) => item.name === name);
    assert.ok(capture.waitForTexts.includes("3/7 workstreams ready across 1 close workflow."));
    assert.ok(!capture.waitForTexts.includes("3/7 lanes ready across 1 close workflow."));
    assert.ok(capture.waitForTexts.includes("Balanced journal preview must be validated before posting."));
    assert.ok(capture.waitForTexts.includes("Evidence"));
    assert.ok(capture.waitForTexts.includes("Approvals"));
  }
});

test("empty and failed previews replace populated readiness with their explicit state", async () => {
  const routeConfig = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-routes.json"), "utf8"));
  const capture = routeConfig.captures.find((item) => item.id === "W03A");
  for (const id of ["accounting.empty", "accounting.forbidden", "accounting.failed"]) {
    const scenario = source.module.getScenario(id);
    const selected = scenarioCapture(capture, scenario, source.module);
    assert.equal(selected.waitForText, scenario.waitForTexts[0]);
    assert.deepEqual(selected.waitForTexts, scenario.waitForTexts);
    assert.deepEqual(selected.waitForSelectors, []);
    assert.deepEqual(selected.waitForAbsentTexts, capture.waitForAbsentTexts);
    assert.ok(!selected.waitForTexts.includes(source.module.accountingPayload.breakQueue[0].reason));
  }
});

test("a scenario capture of a route outside the scenario reads the screenshot fixture, not the generic dev fixture", async () => {
  const fixtures = JSON.parse(await readFile(path.join(repoRoot, "scripts/dev/web-screenshot-fixtures.json"), "utf8"));
  const workbenchPath = "/api/ledger/journal-entry-workbench";
  assert.ok(Object.hasOwn(fixtures.routes, workbenchPath), "Journal Entries capture depends on the screenshot workbench fixture");
  for (const scenarioId of ["accounting.normal", "accounting.empty"]) {
    // The scenario does not define the workbench, so it falls through to the screenshot fixture.
    const response = createScreenshotApiResolver(source.module, fixtures.routes, { scenarioId })
      .resolve(`http://localhost${workbenchPath}?fundProfileId=fund-alpha`);
    assert.equal(response.status, 200, scenarioId);
    assert.deepEqual(response.body, fixtures.routes[workbenchPath], scenarioId);
    // A scenario's explicit route still wins over a same-path fixture.
    const accounting = createScreenshotApiResolver(source.module, { "/api/workstation/accounting": { obsoleteDuplicate: true } }, { scenarioId })
      .resolve("http://localhost/api/workstation/accounting");
    assert.notDeepEqual(accounting.body, { obsoleteDuplicate: true }, scenarioId);
  }
});
