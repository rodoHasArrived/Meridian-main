import assert from "node:assert/strict";

const accountA = "11111111-1111-4111-8111-111111111111";
const accountB = "22222222-2222-4222-8222-222222222222";
const tradingPath = "/api/workstation/trading";
const unhealthyPath = "/api/quality/health/unhealthy";
const scopeBar = '[aria-label="Operating scope bar"]';
const ordersTable = '[aria-label="Open orders evidence"]';

// No operational service is available behind these auxiliary panels.
const unavailable = new Set([
  "/api/execution/journal/execution-quality", "/api/execution/journal/orders",
  "/api/execution/journal/summary", "/api/execution/notifications", "/api/execution/notifications/stream",
  "/api/maintenance/executions", "/api/maintenance/schedules/summary", "/api/maintenance/statistics",
  "/api/maintenance/status", "/api/maintenance/task-types", "/api/storage/working-sets",
  "/api/storage/lifecycle/storage-usage"
]);

async function installFixtures({ routes, loadModule, intercept }) {
  const { accountingPayload } = await loadModule("/src/scenarios/accounting-payload.ts");
  const { integrityTrading } = await loadModule("/src/test/financial-integrity-fixtures.ts");
  const { qualityWatchScenario: quality } = await loadModule("/src/features/data-quality-watch/quality-watch.scenario.ts");
  const reads = new Map([
    ["/api/quality/health", quality.health],
    ["/api/quality/latency/statistics", quality.latency],
    ["/api/quality/latency/high", quality.slow],
    ["/api/quality/errors/top-symbols", quality.noisy],
    ["/api/quality/completeness/summary", quality.completeness],
    ["/api/quality/completeness/low", quality.lowCompleteness],
    ["/api/quality/anomalies/unacknowledged", quality.anomalies],
    ["/api/quality/anomalies/stale", quality.stale],
    ["/api/providers/declarative-connectors/health", { evidenceRetained: true, instances: [] }],
    ["/api/symbols/search", []],
    ["/api/workstation/scope-options", {
      accounts: [{ accountId: accountA, displayName: "Account A" }, { accountId: accountB, displayName: "Account B" }]
    }]
  ]);
  const accountingBreak = {
    ...accountingPayload.breakQueue[0], category: "Cash", breakId: "break-a", status: "Open",
    reason: "Investigate cash.", signoffStatus: "Pending", lastUpdatedAt: "2026-05-01T10:15:00Z"
  };
  const recentEvents = [{
    id: "fill-1", type: "info", message: "Paper fill received", source: "Trading", timestamp: "2026-05-03T12:00:00Z"
  }];
  const state = { delayed: Promise.withResolvers(), restored: false, today: false };
  intercept(async ({ method, path, url }) => {
    if (method === "POST" && path === "/api/workstation/operator/visits/today-queue") return { status: 204 };
    if (method !== "GET") return;
    if (state.today && path === "/api/workstation/accounting") {
      return { status: 200, body: { ...accountingPayload, breakQueue: [accountingBreak] } };
    }
    if (state.today && path === "/api/status") return { status: 200, body: { ...routes[path], recentEvents } };
    // The selected order requests its own timeline. The request must follow the
    // new account even when the snapshot for the previous one arrives late.
    for (const [symbol, account] of [["AONLY", accountA], ["BONLY", accountB]]) {
      if (path === `/api/execution/journal/orders/order-${symbol}/timeline`) {
        assert.equal(url.searchParams.get("accountId"), account);
        return { status: 503, body: { message: "Synthetic timeline unavailable" } };
      }
    }
    if (path === tradingPath) {
      const fundAccountId = url.searchParams.get("fundAccountId");
      if (!fundAccountId) return { status: 200, body: integrityTrading };
      assert.ok([accountA, accountB].includes(fundAccountId));
      if (fundAccountId === accountA) await state.delayed.promise;
      const symbol = fundAccountId === accountA ? "AONLY" : "BONLY";
      return { status: 200, body: {
        ...integrityTrading, fundAccountId, positions: [], positionsAvailable: true, ordersAvailable: true,
        openOrders: [{ ...integrityTrading.openOrders[0], orderId: `order-${symbol}`, symbol }]
      } };
    }
    if (path === "/api/workstation/portfolio" && url.searchParams.has("fundAccountId")) {
      return { status: 200, body: { ...routes[path], fundAccountId: url.searchParams.get("fundAccountId") } };
    }
    if (path === unhealthyPath) return state.restored
      ? { status: 200, body: [] }
      : { status: 503, body: { message: "Unhealthy symbol service unavailable" } };
    if (reads.has(path)) return { status: 200, body: reads.get(path) };
    if (unavailable.has(path)) return { status: 503, body: { message: "Synthetic unavailable dependency" } };
  });
  return state;
}

async function selectAccount(page, id) {
  // A scope change remounts the header. Wait for the selected account before reopening
  // the picker so focus restoration from the first dialog cannot consume the second action.
  const open = page.locator(scopeBar).getByRole("button", { name: /^Operating scope/ });
  if (id === accountA) await open.press("Enter");
  else await open.click();
  const picker = page.getByRole("dialog", { name: "Operating scope" });
  await picker.getByLabel("Fund account", { exact: true }).fill(id);
  await picker.getByRole("button", { name: "Apply scope" }).press("Enter");
  await page.waitForURL(url => url.searchParams.get("fundAccountId") === id);
  await picker.waitFor({ state: "hidden" });
  const accountName = id === accountA ? "Account A" : "Account B";
  await page.locator(scopeBar).getByText(accountName, { exact: true }).waitFor();
}

// axe may omit placeholders and decorative glyphs. These controls use transparent
// containers over a solid surface, so measure the first painted background.
async function checkContrast(locator, pseudo, minimum) {
  const contrast = await locator.evaluate((el, pseudo) => {
    const { Color, getContrast } = window.axe.commons.color;
    const style = getComputedStyle(el, pseudo);
    const foreground = new Color();
    foreground.parseString(style.color);
    foreground.alpha *= Number(style.opacity);
    for (let parent = el; parent; parent = parent.parentElement) {
      const background = new Color();
      background.parseString(getComputedStyle(parent).backgroundColor);
      if (background.alpha === 1) return getContrast(background, foreground);
      if (background.alpha !== 0) throw new Error("Unexpected translucent background");
    }
    throw new Error("No painted background");
  }, pseudo);
  assert.ok(contrast >= minimum, locator + " contrast is " + contrast + ", expected at least " + minimum);
}

async function verifyNavigation(page, capture, audit) {
  const route = page.url();
  const masthead = page.locator(".workstation-masthead");
  assert.ok(await masthead.evaluate(el => el.scrollWidth <= el.clientWidth), "Masthead overflow");
  const toggle = page.getByRole("button", { name: "Compact workspace navigation" });
  const nav = page.getByRole("navigation", { name: "Workspaces" });
  if (await page.evaluate(() => matchMedia("(max-width: 980px)").matches)) {
    const open = page.getByRole("button", { name: "Open workspace navigation" });
    await open.press("Enter");
    const drawer = page.getByRole("dialog", { name: "Workspace navigation" });
    await drawer.getByRole("link", { name: /Orders, current page/ }).waitFor();
    await page.keyboard.press("Escape");
    await drawer.waitFor({ state: "hidden" });
  } else {
    const width = await nav.evaluate(el => el.clientWidth);
    await toggle.press("Enter");
    await nav.locator('[aria-current="location"]').waitFor();
    assert.ok(await nav.evaluate(el => el.scrollWidth <= el.clientWidth), "Rail overflow");
    assert.ok(await nav.evaluate(el => el.clientWidth) < width);
    await capture("06-compact");
    await audit(".workstation-rail-desktop", "06-compact");
    await toggle.press("Space");
    await nav.getByRole("link", { name: /Orders, current page/ }).waitFor();
  }
  assert.equal(page.url(), route);
}

async function verifyCompactRailResize({ page, base }) {
  // The runner applies native browser zoom. Resize to the breakpoint in CSS pixels.
  const zoom = await page.evaluate(() => devicePixelRatio);
  const viewport = page.viewportSize();
  async function resize(width) {
    await page.setViewportSize({ ...viewport, width: Math.round(width * zoom) });
    assert.equal(await page.evaluate(() => innerWidth), width);
  }

  const route = `${base}/trading/orders?fundAccountId=${accountA}&symbol=ZZTEST`;
  await page.evaluate(() => { localStorage.clear(); sessionStorage.clear(); });
  await resize(1280);
  await page.goto(route);
  await page.locator(ordersTable).getByRole("gridcell", { name: "AONLY", exact: true }).waitFor();

  const rail = page.getByRole("navigation", { name: "Workspaces" });
  const toggle = page.getByRole("button", { name: "Compact workspace navigation" });
  const tradingPages = nav => nav.getByRole("group", { name: "Trading pages" })
    .getByRole("link").evaluateAll(links => links.map(link => link.href));
  const original = await tradingPages(rail);
  assert.ok(original.length > 1, "Expected Orders and other Trading destinations");
  await toggle.click();
  await rail.locator('[aria-current="location"]').waitFor();

  await resize(980);
  await page.getByRole("button", { name: "Open workspace navigation" }).click();
  const drawer = page.getByRole("dialog", { name: "Workspace navigation" });
  await drawer.waitFor();
  assert.ok(await drawer.getByRole("button", { name: "Expand Portfolio pages" }).isVisible());
  const orders = drawer.getByRole("link", { name: /Orders, current page/ });
  await orders.waitFor();
  assert.equal(await orders.getAttribute("aria-current"), "page");
  const destinations = await tradingPages(drawer);
  assert.deepEqual(destinations, original);
  for (const href of destinations) {
    assert.equal(new URL(href).searchParams.get("fundAccountId"), accountA, href);
  }
  await page.keyboard.press("Escape");
  await drawer.waitFor({ state: "hidden" });

  await resize(981);
  await toggle.waitFor();
  assert.equal(await toggle.getAttribute("aria-pressed"), "true");
  assert.equal(await rail.getByRole("button").count(), 0);
  assert.equal(page.url(), route);
  await toggle.click();
  await rail.getByRole("link", { name: /Orders, current page/ }).waitFor();
  assert.deepEqual(await tradingPages(rail), original);
  assert.equal(page.url(), route);
  await page.setViewportSize(viewport);
}

async function verifyOrders({ page, base, requests, capture, audit, check }, state) {
  const scope = page.locator(scopeBar);
  const orders = page.locator(ordersTable);
  await page.goto(`${base}/trading/orders?symbol=ZZTEST&asOf=2026-04-28`);
  await orders.getByRole("gridcell", { name: "MSFT", exact: true }).waitFor();
  const retained = scope.locator(".operating-scope-bar-segment-retained");
  assert.deepEqual(await retained.locator(".operating-scope-bar-value").allInnerTexts(), ["ZZTEST", "as of 2026-04-28"]);
  assert.equal(await retained.getByText("Retained", { exact: true }).count(), 2);
  await scope.getByRole("button", { name: "Operating scope: Subject ZZTEST Retained, Period as of 2026-04-28 Retained" }).waitFor();
  assert.match(await scope.locator(".sr-only").innerText(), /Retained for other screens: Subject ZZTEST, Period as of 2026-04-28/);
  assert.ok(requests.some(request => request.method === "GET" && request.url === tradingPath));
  const picker = page.locator("[data-scope-bar-account-picker]");
  await picker.waitFor();
  assert.ok(await picker.evaluate(el => {
    const bounds = el.getBoundingClientRect();
    const actions = el.closest(".workstation-header-row").querySelector(".workstation-header-actions").getBoundingClientRect();
    return bounds.left >= 0 && bounds.right <= innerWidth &&
      (bounds.right <= actions.left || bounds.top >= actions.bottom || bounds.bottom <= actions.top);
  }), "Account picker extends past viewport or overlaps header actions");
  await capture("06-retained");
  await verifyNavigation(page, capture, audit);
  await audit(scopeBar, "06-retained");
  for (const icon of await page.locator(".workstation-actions > button:visible > svg").all()) {
    await checkContrast(icon, null, 3);
  }
  await checkContrast(picker.locator("input:placeholder-shown"), "::placeholder", 4.5);
  await checkContrast(orders.locator("th:not(.dense-data-table-sorted) .dense-data-table-sort-indicator").first(), null, 3);
  check(6, "Orders keeps the unsupported subject and historical date marked Retained while showing MSFT");

  // Change accounts within the same page, so an obsolete in-flight read can race the next one.
  const main = page.locator("main");
  const selected = orders.getByRole("gridcell", { name: "BONLY", exact: true });
  let first;
  try {
    [first] = await Promise.all([
      page.waitForRequest(request => {
        const url = new URL(request.url());
        return url.pathname === tradingPath && url.searchParams.get("fundAccountId") === accountA;
      }),
      selectAccount(page, accountA)
    ]);
    assert.doesNotMatch(await main.innerText(), /MSFT/);
    await selectAccount(page, accountB);
    await selected.waitFor();
  } finally {
    state.delayed.resolve();
  }
  // Cancellation and discarding a delayed response are both valid strategies.
  const response = await first.response();
  if (response) await response.finished();
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))));
  assert.ok(await selected.isVisible());
  assert.doesNotMatch(await main.innerText(), /AONLY|MSFT/);
  assert.match(await scope.locator(".sr-only").innerText(), /Account applies to Orders/);
  const params = new URL(page.url()).searchParams;
  assert.equal(params.get("fundAccountId"), accountB);
  assert.equal(params.get("symbol"), "ZZTEST");
  assert.equal(params.get("asOf"), "2026-04-28");
  await selected.scrollIntoViewIfNeeded();
  await capture("05-switch");
  await audit(ordersTable, "05-switch");
  check(5, "Changing A to B during loading prevents the first response or the prior book from appearing under B");
}

async function verifyAssurance({ page, base, requests, capture, audit, check }, state) {
  await page.evaluate(() => { localStorage.clear(); sessionStorage.clear(); });
  await page.goto(`${base}/data/assurance`);
  const main = page.locator("main");
  const retry = page.getByRole("button", { name: "Retry loading Unhealthy symbols" });
  const alert = page.getByRole("alert").filter({ has: retry });
  await alert.waitFor();
  await main.getByText("Evidence unavailable.", { exact: true }).waitFor();
  const unaffected = main.getByRole("row", { name: /NVDA/ }).first();
  await unaffected.waitFor();
  assert.match(await alert.innerText(), /Unhealthy symbol service unavailable/);
  const empty = main.getByText("No unhealthy symbols returned.", { exact: true });
  assert.equal(await empty.count(), 0);
  await retry.focus();
  assert.ok(await retry.evaluate(element => element === document.activeElement));
  await capture("07-unavailable");
  await audit(alert, "07-unavailable");
  state.restored = true;
  const retryIndex = requests.length;
  await retry.press("Enter");
  await empty.waitFor();
  await main.getByText("Unhealthy symbols loaded.", { exact: true }).waitFor();
  assert.ok(await unaffected.isVisible());
  assert.deepEqual(requests.slice(retryIndex).filter(request => request.url.startsWith("/api/quality/")).map(request => request.url), [unhealthyPath]);
  await empty.scrollIntoViewIfNeeded();
  await capture("07-retried");
  check(7, "A quality outage is unavailable while unaffected data stays visible and only a successful retry shows an empty list");
}

async function verifyToday({ page, base, capture, audit, check }, state) {
  state.today = true;
  const [status] = await Promise.all([
    page.waitForResponse(response => new URL(response.url()).pathname === "/api/status"),
    page.goto(`${base}/today`)
  ]);
  const [newer] = (await status.json()).recentEvents;
  assert.equal(newer.source, "Trading");
  assert.equal(newer.timestamp, "2026-05-03T12:00:00Z");
  // Other workspace signals can outrank this break. Select it before inspecting its proof.
  const cash = page.getByRole("row", { name: "Cash difference: Investigate cash", exact: true });
  await cash.getByRole("gridcell", { name: /^Review Cash difference: Investigate cash/ }).click();
  assert.equal(await cash.getAttribute("aria-selected"), "true");
  const evidence = page.locator("#daily-control-tower-evidence-detail");
  await evidence.getByText("2026-05-01 10:15 UTC", { exact: true }).waitFor();
  assert.match(await evidence.innerText(), /Accounting/);
  assert.match(await evidence.innerText(), /Investigate cash/);
  const brief = await evidence.getByRole("status").innerText();
  assert.match(brief, /Latest evidence: 2026-05-01 10:15 UTC/);
  assert.doesNotMatch(brief, /2026-05-03|Paper fill received/);
  await evidence.scrollIntoViewIfNeeded();
  await capture("16-accounting");
  await audit("#daily-control-tower-evidence-detail", "16-accounting");
  check(16, "The Control Tower links the cash break to its Accounting proof despite a more recent Trading event");
}

export async function run(context) {
  const state = await installFixtures(context);
  await verifyOrders(context, state);
  await verifyCompactRailResize(context);
  await verifyAssurance(context, state);
  await verifyToday(context, state);
}
