import assert from "node:assert/strict";

const journalPath = "/api/ledger/journal-entry-workbench";
const preflightPath = "/api/fund-structure/reporting/runs/readiness";
const dashboardPath = "/api/quality/dashboard";
const gap = {
  gapId: "1".repeat(24), symbol: "TSLA", provider: "polygon", eventType: "Trade",
  from: "2026-07-01T14:00:00Z", to: "2026-07-01T14:07:00Z", estimatedMissingEvents: 11,
  severity: "Significant", status: "Open", canBackfill: true, disabledReason: null
};
const repairPath = `/api/quality/gaps/${gap.symbol}`;
const optionalReads = new Set([
  "/api/config/changes", "/api/providers/catalog", "/api/providers/rate-limits", "/api/providers/health",
  "/api/symbols/registry", "/api/providers/activation", "/api/config/alpaca/feed",
  "/api/providers/capabilities", "/api/security-master/corporate-actions/calendar",
  "/api/resilience/circuit-breakers", "/api/financial-sync/connections"
]);

function dashboard(version, observedAt) {
  const health = {
    compositeScore: 89, status: "Amber", isPartial: false, coverageWeight: 1, openGaps: [gap], anomalyCount: 0,
    components: [
      { kind: "StoredCompleteness", label: "Stored completeness", weight: 0.4, score: 89,
        issueCount: 1, detail: "One missing trade interval." },
      { kind: "StreamingFreshness", label: "Streaming freshness", weight: 0.3, score: 100,
        issueCount: 0, detail: "The latest update is within threshold." },
      { kind: "AdapterGapIntegrity", label: "Adapter gap integrity", weight: 0.3, score: 78,
        issueCount: 1, detail: "One open provider gap." }
    ].map(component => ({ ...component, observedAt, availability: "Measured" }))
  };
  return {
    timestamp: observedAt, recentGaps: [], recentAnomalies: [],
    composite: {
      ...health, version, observedAt,
      symbols: [{
        ...health, symbol: gap.symbol, expectedEvents: 100, observedEvents: 89, issues: ["One open gap."],
        providerFreshness: [{ provider: gap.provider, lastEventAt: observedAt, ageMilliseconds: 0,
          status: "Fresh", completenessScore: 89, gapCount: 1 }]
      }]
    }
  };
}

function readiness({ template, parameters }) {
  const period = parameters.periodId;
  return {
    evaluationId: `report-readiness-${period}`, evaluatedAtUtc: "2026-07-03T18:00:00Z",
    resolvedTemplate: template, resolvedParameters: parameters, status: "Ready", canGenerateDraft: true,
    canGenerateFinal: true, blockingReasons: [], evidenceHash: "a".repeat(64),
    checks: [{
      checkId: "run-scope", label: "Fund, entity, period, and ledger scope", status: "Ready",
      summary: `Validated ${period} scope.`, issueCount: 0, blocksDraft: false, blocksFinal: false,
      route: null, evidenceReferences: [`period:${period}`]
    }]
  };
}

function installFixtures({ intercept, routes, resolve }) {
  const connections = ["polygon", "databento"].map(providerId => ({
    ...routes["/api/providers/connections"][0], providerId, capability: "Data",
    displayName: providerId === "polygon" ? "Polygon.io" : "Databento",
    actionHref: `/settings#provider-${providerId}`, externalAccountId: null,
    affectedWorkflows: ["Import", "Backfill"], maskedKeyPreview: "******DEMO"
  }));
  const routing = connections.map(({ providerId, displayName }) => ({
    providerFamilyId: providerId, connectionId: `${providerId}-research`, displayName: `${displayName} research`,
    connectionType: "MarketData", connectionMode: "Paper", enabled: true,
    externalAccountId: `SYN-${providerId.toUpperCase()}`, tenantId: "synthetic-tenant",
    credentialEnvironment: "paper", credentialReference: `${providerId}-research`,
    institutionId: providerId, tags: ["research"], productionReady: false
  }));
  const state = {
    journalOutage: true, periods: new Map(), verification: null, outcome: "None",
    version: "d".repeat(64), observedAt: "2026-07-03T18:00:00Z"
  };
  const ok = body => ({ status: 200, body });

  intercept(async ({ url, path, method, body }) => {
    if (method === "GET") {
      if (optionalReads.has(path)) return { status: 503, body: { detail: "Unavailable in this synthetic scenario." } };
      if (routing.some(row => path === `/api/workstation/provider-verification-history/${row.connectionId}`)) return ok([]);
      if (path === "/api/providers/connections") return ok(connections);
      if (path === "/api/provider-routing/connections") return ok(routing);
      if (path === journalPath) {
        assert.equal(url.searchParams.get("fundProfileId"), "demo-fund");
        if (state.journalOutage) return { status: 503, body: { detail: "Synthetic journal outage." } };
        return ok({ ...routes[path], fundProfileId: "demo-fund", drafts: [], auditTrail: [] });
      }
      if (path === "/api/workstation/accounting") {
        const data = resolve(url.href).body;
        return ok({ ...data, workspace: { ...data.workspace, openBreaks: 0 }, reconciliationQueue: [], breakQueue: [] });
      }
      if (path === "/api/workstation/reporting") return ok({ ...routes[path], reconciliationQueue: [], breakQueue: [] });
      if (path === dashboardPath) {
        await state.verification?.promise;
        return ok(dashboard(state.version, state.observedAt));
      }
    }
    if (method === "POST" && path === preflightPath) {
      assert.deepEqual(body.template, { name: "investor-monthly-statement", version: 1 });
      assert.equal(body.parameters.scope.fundProfileId, "demo-fund");
      assert.equal(body.parameters.finality, "Draft");
      await state.periods.get(body.parameters.periodId)?.promise;
      return ok(readiness(body));
    }
    if (method === "POST" && path === repairPath) {
      assert.deepEqual(body, { gapId: gap.gapId, dashboardVersion: state.version });
      const completed = state.outcome === "Completed";
      const receipt = {
        gapId: gap.gapId, provider: gap.provider, symbol: gap.symbol, gapStart: gap.from, gapEnd: gap.to,
        from: "2026-07-01", to: "2026-07-01", dashboardVersion: state.version, status: state.outcome,
        idempotencyKey: `demo-${state.outcome}`, message: completed ? "Processing finished." : "Submitted for processing."
      };
      if (completed) {
        state.version = "f".repeat(64);
        state.observedAt = "2026-07-03T18:02:00Z";
      }
      return { status: completed ? 200 : 202, body: receipt };
    }
  });
  return state;
}

async function center(locator) {
  await locator.evaluate(node => node.scrollIntoView({ block: "center", inline: "nearest", behavior: "instant" }));
}

async function enter(locator) {
  await center(locator);
  await locator.focus();
  assert.ok(await locator.evaluate(node => document.activeElement === node));
  await locator.press("Enter");
}

async function reports({ page, base, requests, check, capture, audit }, state) {
  const picker = page.getByLabel("Choose a report template to run");
  const scan = page.getByRole("region", { name: "Report run setup scan band" });
  await page.goto(`${base}/reporting/run`);
  await picker.waitFor();
  await scan.getByRole("status").filter({ hasText: "Readiness information incomplete" }).waitFor();
  assert.ok(requests.some(r => r.url === `${journalPath}?fundProfileId=demo-fund`));
  const main = await page.locator("main").innerText();
  assert.match(main, /Unposted journal entries\s+Not available/i);
  assert.doesNotMatch(main, /readiness clear|no issues found|monthly close package|saved report run views/i);
  await center(scan);
  await capture("11-journal-failed");
  await audit('[aria-label="Report run setup scan band"]', "11-journal-failed");
  check(11, "A journal outage leaves readiness incomplete and no saved presets are offered.");

  state.journalOutage = false;
  await page.goto(`${base}/reporting/run`);
  await scan.getByRole("status").filter({ hasText: "No issues found in loaded evidence" }).waitFor();
  await picker.focus();
  await page.keyboard.press("ArrowDown");
  await page.keyboard.press("Enter");
  const field = name => page.getByRole("textbox", { name, exact: true });
  const period = field("Accounting period ID");
  await period.fill("2026-06");
  await field("Report run as-of date").fill("2026-06-30");
  await field("Presentation currency").fill("USD");
  const run = page.getByRole("button", { name: "Run Investor Monthly Statement", exact: true });
  const gateSelector = '[aria-live="polite"]:has([aria-label="Report run readiness checks"])';
  const gate = page.locator(gateSelector);
  const ready = page.getByText("Draft ready", { exact: true });
  await ready.waitFor();
  assert.ok(await run.isEnabled());
  assert.match(await gate.innerText(), /Validated 2026-06 scope/);
  await center(gate);
  await capture("12-ready");

  try {
    for (const value of ["2026-05", "2026-04"]) {
      state.periods.set(value, Promise.withResolvers());
      await Promise.all([
        page.waitForRequest(req => req.url().endsWith(preflightPath) && req.postDataJSON().parameters.periodId === value),
        period.fill(value)
      ]);
      await page.getByText("Server readiness preflight in progress.", { exact: true }).waitFor();
      assert.ok(await run.isDisabled());
      assert.equal(await ready.count(), 0);
    }
    // Release the obsolete response first. April is still blocked until its own decision arrives.
    state.periods.get("2026-05").resolve();
    await center(gate);
    await capture("12-rechecking");
    await audit(gateSelector, "12-rechecking");
    assert.ok(await run.isDisabled());
    assert.doesNotMatch(await gate.innerText(), /draft ready|Validated 2026-0[56] scope/i);
  } finally {
    for (const hold of state.periods.values()) hold.resolve();
  }
  await ready.waitFor();
  assert.ok(await run.isEnabled());
  assert.match(await gate.innerText(), /Validated 2026-04 scope/);
  await center(gate);
  await capture("12-current");
  const writes = requests.filter(r => r.method !== "GET");
  assert.deepEqual(writes.map(r => r.url), [preflightPath, preflightPath, preflightPath]);
  assert.deepEqual(writes.map(r => r.body.parameters.periodId), ["2026-06", "2026-05", "2026-04"]);
  check(12, "Only the current period's preflight enables generation. No report was submitted.");
}

async function diagnostics({ page, base, requests, check, capture, audit }) {
  const before = requests.length;
  await page.goto(`${base}/data/providers`);
  const choices = page.getByRole("combobox", { name: "Configured Provider" });
  for (const [id, name] of [["databento", "Databento"], ["polygon", "Polygon.io"]]) {
    await choices.selectOption(`provider-row-${id}`);
    await enter(page.getByRole("button", { name: `View diagnostics for ${name}`, exact: true }));
    await page.getByRole("tab", { name: "Diagnostics", selected: true }).waitFor();
    const panel = page.getByRole("tabpanel", { name: "Diagnostics" });
    await panel.getByText(new RegExp(`Connection ${id}-research.*SYN-${id.toUpperCase()}`)).waitFor();
    const settings = page.getByRole("link", { name: `Open Settings for ${name}`, exact: true });
    assert.equal(await settings.getAttribute("href"), `/workstation/settings/providers/${id}/setup?connectionId=${id}-research`);
    assert.equal(await choices.inputValue(), `provider-row-${id}`);
    assert.ok(await panel.getByRole("button").filter({ hasText: "Verify credentials" }).isDisabled());
    await center(panel);
    await capture(`13-${id}`);
    await audit('[role="tabpanel"][id$="-diagnostics"]', `13-${id}`);
  }
  assert.ok(requests.slice(before).every(r => r.method === "GET" && !/\/verify\b|\/verification\//.test(r.url)));
  check(13, "Diagnostics shows the selected owned connection without credential verification.");
}

async function checkWidth(locator) {
  const { overflow, left, right, width } = await locator.evaluate(node => ({
    overflow: node.scrollWidth - node.clientWidth, left: node.getBoundingClientRect().left,
    right: node.getBoundingClientRect().right, width: innerWidth
  }));
  assert.ok(overflow <= 1 && left >= -1 && right <= width + 1, `${locator} clipped at ${width}px`);
}

async function activity({ page, capture, audit }, name, title) {
  const trigger = page.getByRole("button", { name: /^Activity (—|history)/ });
  const utilities = page.getByRole("button", { name: /^Workstation utilities/ });
  const compact = !await trigger.isVisible();
  if (compact) await enter(utilities);
  const dialog = page.getByRole("dialog", { name: "Activity", exact: true });
  await enter(trigger);
  await dialog.getByText(title, { exact: true }).waitFor();
  assert.ok(await dialog.evaluate(node => node.contains(document.activeElement)));
  await dialog.evaluate(node => Promise.allSettled(node.getAnimations()
    .filter(animation => animation.effect?.getTiming().iterations !== Infinity).map(animation => animation.finished)));
  await checkWidth(dialog.getByRole("list", { name: "Recorded actions" }));
  const clear = await dialog.getByRole("button", { name: "Clear", exact: true }).boundingBox();
  const close = await dialog.getByRole("button", { name: "Close panel" }).boundingBox();
  assert.ok(clear.x + clear.width <= close.x, "Clear overlaps Close panel");
  assert.doesNotMatch(await dialog.innerText(), /Verified resolved|Verification pending/);
  await capture(name);
  await audit('[aria-labelledby="activity-center-title"]', name);
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  const opener = compact ? utilities : trigger;
  await page.waitForFunction(element => element === document.activeElement, await opener.elementHandle());
}

async function remediation(context, state) {
  const { page, base, requests, check, capture, audit } = context;
  const repair = page.getByRole("button", { name: `Backfill gap ${gap.gapId} for TSLA`, exact: true });
  const status = page.getByRole("status", { name: "Gap remediation" });
  const toast = page.getByRole("region", { name: "Notifications", exact: true }).getByRole("status");
  const writes = () => requests.filter(r => r.method === "POST" && r.url === repairPath);
  const openGap = async () => {
    await page.goto(`${base}/data`);
    await enter(page.getByText("Review data diagnostics", { exact: true }));
    await enter(page.locator(".data-quality-region summary").filter({ hasText: gap.symbol }));
    await repair.waitFor();
    assert.ok(await repair.isEnabled());
    await page.getByText("Backfill covers full UTC day 2026-07-01.", { exact: true }).waitFor();
  };
  const receipt = async (title, revision) => {
    await status.filter({ hasText: title }).waitFor();
    const alert = toast.filter({ hasText: title });
    await alert.waitFor();
    const banner = await status.innerText();
    for (const value of [gap.symbol, gap.provider, gap.gapId, gap.from, gap.to, revision]) {
      assert.ok(banner.includes(value), `Missing gap evidence ${value}`);
    }
    assert.doesNotMatch(banner, /Verified resolved/);
    assert.ok((await alert.innerText()).includes(revision));
    await center(status);
    await checkWidth(status);
    await checkWidth(alert);
  };

  await openGap();
  await center(repair);
  await capture("14-target");
  const accepted = "Request accepted · Backfill pending";
  await enter(repair);
  await receipt(accepted, state.version);
  assert.doesNotMatch(await status.innerText(), /completed/i);
  assert.equal(writes().length, 1);
  await capture("14-accepted");
  await audit('[role="region"][aria-label="Notifications"]', "14-toast");
  await audit(".data-quality-region", "14-accepted");
  await activity(context, "14-activity", accepted);
  check(14, "A single keyboard request returning HTTP 202 remains pending in the banner, toast and Activity.");

  state.version = "e".repeat(64);
  state.observedAt = "2026-07-03T18:01:00Z";
  state.outcome = "Completed";
  await openGap();
  const submitted = state.version;
  state.verification = Promise.withResolvers();
  try {
    // Hold the refreshed dashboard until the UI has shown the unverified receipt.
    await Promise.all([page.waitForRequest(req => req.url().endsWith(dashboardPath)), enter(repair)]);
    await receipt("Backfill completed · Verification pending", submitted);
    await capture("15-verification-pending");
  } finally {
    state.verification.resolve();
  }
  const open = "Backfill completed · Gap remains open";
  await receipt(open, submitted);
  assert.ok((await status.innerText()).includes(state.version));
  assert.equal(writes().length, 2);
  assert.ok(await repair.isVisible());
  await capture("15-gap-open");
  await audit('[role="region"][aria-label="Notifications"]', "15-toast");
  await audit(".data-quality-region", "15-gap-open");
  await activity(context, "15-activity", open);
  check(15, "A completed backfill still shows the matching open gap after refresh and restores focus on Escape.");
}

export async function run(context) {
  const state = installFixtures(context);
  await reports(context, state);
  await diagnostics(context);
  await remediation(context, state);
}
