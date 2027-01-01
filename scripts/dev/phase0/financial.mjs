import assert from "node:assert/strict";

const headlineSelector = 'dl[aria-label="Portfolio headline metrics"]';
const snapshotSelector = '[role="region"][aria-label$="brokerage sync snapshot"]';

// Fixed expectations are independent of the abbreviated legacy row labels.
async function assertHeadlines(headline, { pnl, positions }) {
  for (const [id, expected] of Object.entries({
    "total-exposure": "$1,275,000.00",
    "unrealized-pnl": pnl,
    cash: "$0.00",
    "open-positions": positions
  })) {
    const metric = headline.locator('[data-kpi-id="portfolio.' + id + '"]');
    const value = metric.locator("[data-kpi-rendered-value]");
    await value.waitFor();
    assert.equal(await value.innerText(), expected, id);
    assert.equal(await metric.getAttribute("data-kpi-display"), expected, id);
  }
}

async function holdings({ page, base, scenario, capture, check, audit }) {
  const headline = page.locator(headlineSelector);
  const exposure = headline.locator('[data-kpi-id="portfolio.total-exposure"]');
  const total = page.locator('[aria-label="Holdings total"]');
  await scenario("integrity.large");
  await page.goto(base + "/portfolio");
  await assertHeadlines(headline, { pnl: "$0.00", positions: "2" });
  assert.match(await headline.innerText(), /Gross exposure · as of 2026-11-30T21:00:00Z/);
  assert.match(await total.innerText(), /\$1,275,000\.00/);
  await exposure.scrollIntoViewIfNeeded();
  await audit(headlineSelector, "01-large");
  await capture("01-large");
  check(1, "Portfolio shows $1,275,000.00 gross exposure and verified zero P&L and cash.");

  await scenario("integrity.partial");
  await page.goto(base + "/portfolio");
  const partial = { pnl: "-$12,500.75", positions: "3" };
  await assertHeadlines(headline, partial);
  assert.match(await exposure.innerText(), /2 of 3 holdings valued/);
  assert.match(await exposure.innerText(), /1 of 3 marks needs review/);
  const unpriced = page.getByRole("row").filter({ hasText: "NVDA" });
  assert.match(await unpriced.innerText(), /No mark observed/);
  assert.match(await unpriced.innerText(), /10\.125/);
  await exposure.scrollIntoViewIfNeeded();
  await audit(headlineSelector, "02-partial");
  await capture("02-partial");

  const filter = page.getByRole("searchbox", { name: "Search positions by symbol" });
  await filter.fill("MSFT");
  await filter.press("Tab");
  const filteredCount = page.getByText("Showing 1 of 3 loaded positions", { exact: true });
  await filteredCount.waitFor();
  await assertHeadlines(headline, partial);
  assert.match(await exposure.innerText(), /2 of 3 holdings valued/);
  assert.match(await total.innerText(), /\$1,275,000\.00 · 2 of 3 holdings valued/);
  await filteredCount.scrollIntoViewIfNeeded();
  await capture("02-filtered");
  check(2, "An unpriced fractional holding limits coverage to 2 of 3. Filtering leaves exposure and retained P&L intact.");
}

async function brokerage({ page, base, scenario, loadModule, intercept, capture, audit, check }) {
  const { mixedCurrencyAccounts, mixedCurrencyTotals } = await loadModule("/src/test/financial-integrity-fixtures.ts");
  await scenario("integrity.large");
  await intercept(({ method, path, url }) => {
    if (method !== "GET") return;
    if (path === "/api/workstation/tables/portfolio-brokerage-accounts/views") return { status: 200, body: [] };
    if (path !== "/api/portfolio/household") return;
    assert.equal(url.searchParams.get("provider"), "alpaca");
    assert.equal(url.searchParams.has("fundAccountId"), false);
    return {
      status: 200,
      body: {
        providerId: "alpaca", asOf: "2026-11-30T21:00:00Z",
        accounts: mixedCurrencyAccounts, currencyTotals: mixedCurrencyTotals, positions: [], warnings: []
      }
    };
  });
  await page.goto(base + "/portfolio/brokerage-sync");
  const row = page.getByRole("row", { name: /EUR paper account.*-12,500\.75 EUR/ });
  await row.waitFor();
  assert.match(await row.innerText(), /-12,500\.75 EUR/);
  const snapshot = page.locator(snapshotSelector);
  const amounts = await snapshot.innerText();
  assert.ok(amounts.includes("10,000.00 EUR · $25,000.00"));
  assert.ok(amounts.includes("-12,500.75 EUR · $0.00"));
  assert.doesNotMatch(await page.locator("main").innerText(), /35,?000/);
  await snapshot.evaluate(element => element.scrollIntoView({ block: "center" }));
  await audit(snapshotSelector, "03-currencies");
  await capture("03-currencies");
  check(3, "USD and EUR equity stay separate. The euro overdraft agrees with the accessible row name.");
}

async function strategy({ page, base, scenario, routes, intercept, capture, audit, check }) {
  await scenario("accounting.normal");
  const path = "/api/workstation/strategy";
  const payload = routes[path];
  const historyPath = "/api/workstation/runs/history";
  const [first, second] = payload.runs;
  const runs = [
    { ...first, netPnlValue: { ...first.netPnlValue, exactValue: "9007199254740993.125" } },
    // Keep the original percentage in pnl and an unsupported Sharpe to exercise legacy payloads.
    { ...second, pnl: "+5%", totalReturn: 0.05, netPnl: null, netPnlValue: null,
      totalReturnValue: undefined, sharpe: "97.25", sharpeMethodology: null }
  ];
  await intercept(request => {
    if (request.method === "GET" && request.path === path) {
      return { status: 200, body: { ...payload, metrics: [], runs, plotTool: null } };
    }
    // The retained history request supersedes the initially loaded cards. Exercise
    // the same exact and missing values after that independent read completes.
    if (request.method === "GET" && request.path === historyPath) {
      const history = routes[historyPath].map(row => {
        if (row.runId === first.id) return { ...row, netPnl: null, netPnlValue: runs[0].netPnlValue };
        if (row.runId === second.id) return { ...row, netPnl: null, netPnlValue: null,
          totalReturn: runs[1].totalReturn, totalReturnValue: runs[1].totalReturnValue,
          sharpeRatio: Number(runs[1].sharpe), sharpeMethodology: runs[1].sharpeMethodology };
        return row;
      });
      return { status: 200, body: history };
    }
  });
  await Promise.all([
    page.waitForResponse(response => new URL(response.url()).pathname === historyPath && response.ok()),
    page.goto(base + "/strategy/lab")
  ]);
  const status = page.getByRole("status", { name: "PlotTool observations unavailable" });
  const tabs = page.getByRole("tablist", { name: "PlotTool views" }).getByRole("tab");
  for (const index of [0, 1]) {
    await status.waitFor();
    assert.match(await status.innerText(), /Run history and retained performance results remain available/);
    assert.equal(await tabs.nth(index).getAttribute("aria-selected"), "true");
    const panel = page.getByRole("tabpanel").filter({ has: status });
    assert.doesNotMatch(await panel.innerText(), /Distribution profile|Regression|Observation sheet/);
    assert.equal(await panel.locator('svg[role="img"], [aria-label="Study statistics"], [aria-label="PlotTool observation sheet"]').count(), 0);
    if (index === 0) await tabs.first().press("ArrowRight");
  }
  await audit('[role="tabpanel"]:has([aria-label="PlotTool observations unavailable"])', "04-lab");
  await capture("04-lab");
  await page.getByRole("link", { name: "View run history" }).press("Enter");
  const exact = page.getByRole("row", { name: /^Inspect Mean Reversion FX run detail/ });
  const missing = page.getByRole("row", { name: /^Inspect Index Momentum run detail/ });
  assert.match(await exact.getAttribute("aria-label"), /P&L \$9,007,199,254,740,993\.125, Return \+4\.20%, Sharpe 1\.41/);
  assert.match(await missing.getAttribute("aria-label"), /P&L Not available, Return \+5\.00%, Sharpe Not available/);
  const amount = exact.getByRole("gridcell", { name: "$9,007,199,254,740,993.125", exact: true });
  await amount.evaluate(element => element.scrollIntoView({ block: "center", inline: "center" }));
  assert.equal(await amount.innerText(), "$9,007,199,254,740,993.125");
  assert.doesNotMatch(await missing.innerText(), /97\.25/);
  await capture("04-history");
  check(4, "Both Strategy Lab tabs withhold unsupported observations. Retained run history keeps P&L, return and Sharpe distinct.");
}

export async function run(context) {
  await holdings(context);
  await brokerage(context);
  await strategy(context);
}
