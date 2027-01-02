import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import path from "node:path";

const previewPath = "/api/execution/orders/preview";
const submitPath = "/api/execution/orders/submit";
const sweepPath = "/api/execution/orders/cancel-all";
const controlsPath = "/api/execution/controls";
const ticketSelector = 'form:has([data-testid="order-preview"])';
const asOf = "2026-05-29T15:00:00.000Z";
const expiresAt = "2026-05-29T15:00:30.000Z";
const orderIds = Array.from({ length: 15 }, (_, i) => `OTHER-ACCOUNT-${i + 1}`);
const survivors = orderIds.slice(0, 12).map((orderId, i) => ({
  orderId, symbol: "MSFT", reason: `Recovery reason ${i + 1}`
}));

// The current blotter is empty. Cancellation is a manager-wide operation, including other accounts.
function executionControls() {
  return {
    cancelAll: {
      scope: "ConfiguredOrderManager", eligible: true, observedAt: asOf, openOrderCount: orderIds.length, orderIds,
      scopeDescription: "All working orders for the configured order manager, including other accounts and strategies. Account, session and blotter filters do not limit cancellation.",
      verificationLimit: "Only tracked open orders are counted. The sweep also covers parked approvals, pending replacements and broker-only orders it can identify."
    },
    circuitBreaker: { isOpen: false, reason: null, changedBy: "simulated", changedAt: asOf },
    defaultMaxPositionSize: 5000, symbolPositionLimits: {}, manualOverrides: [], asOf
  };
}

async function installTradingScenario({ page, routes, loadModule, intercept, repo }) {
  await page.clock.setFixedTime(new Date(asOf));
  const { paperOrderTerms, ticketPreview } = await loadModule("/src/test/order-ticket.ts");
  // Share the exact wire contract exercised by the .NET request-binding tests.
  const examples = JSON.parse(await readFile(path.join(repo, "tests/fixtures/execution/browser-order-requests.json"), "utf8"));
  const order = examples.find(example => example.type === "StopLimit");
  assert.ok(order?.stopPrice && order.limitPrice && order.fundAccountId);
  let revision = "v1";
  intercept(({ url, path, method, body }) => {
    if (method === "GET") {
      if (path === "/api/workstation/portfolio" || path === "/api/workstation/trading") {
        const workspace = { ...routes[path], fundAccountId: url.searchParams.get("fundAccountId") };
        if (path === "/api/workstation/trading") {
          assert.equal(workspace.fundAccountId, order.fundAccountId);
          workspace.openOrders = [];
          workspace.positionsAvailable = true;
          workspace.ordersAvailable = true;
          workspace.metrics = workspace.metrics.map(m => m.id === "orders" ? { ...m, value: "0", delta: null } : m);
        }
        return { status: 200, body: workspace };
      }
      if (path === controlsPath) return { status: 200, body: executionControls() };
      if (path === "/api/execution/journal/orders/PO-0/timeline") {
        assert.equal(url.searchParams.get("accountId"), order.fundAccountId);
        return { status: 503, body: { detail: "Synthetic journal outage" } };
      }
      if (path === "/api/execution/order-terms") return { status: 200, body: paperOrderTerms() };
      if (/^\/api\/execution\/(journal\/(execution-quality|orders|summary)|notifications(\/stream)?)$/.test(path)) {
        return { status: 503, body: { detail: "Synthetic journal or notification outage" } };
      }
    }
    if (method !== "POST") return;
    if (path === previewPath) {
      const position = revision === "v1"
        ? { currentQuantity: "-30", projectedQuantity: "-19.875" }
        : { currentQuantity: "-4", projectedQuantity: "6.125" };
      return {
        status: 200,
        body: ticketPreview(body, {
          ...position, revision, price: order.limitPrice, priceBasis: "Limit", observedAt: asOf,
          estimatedNotional: "1923.750000000000000010125"
        }, { fingerprint: `simulated-${revision}`, evaluatedAt: asOf, expiresAt })
      };
    }
    if (path === submitPath) return { status: 200, body: { success: true, orderId: "SIM-STOP-08", reason: null } };
    if (path === sweepPath) {
      return {
        status: 200,
        body: {
          actionId: "SIM-SWEEP-10", status: "Partial", message: "Some orders remain open.",
          brokerViewUnavailable: true, brokerVerified: false, requested: 15, cancelled: 3,
          occurredAt: asOf, incidentId: "synthetic-10", stillWorking: survivors
        }
      };
    }
  });

  return { order, changePosition() { revision = "v2"; } };
}

async function reviewTicket({ page, base, button, posts, check, capture, audit }, { order, changePosition }) {
  const details = page.getByRole("region", { name: "Order impact preview" });
  const submit = button("Submit order request");
  const review = page.getByRole("checkbox", { name: /I reviewed the order preview and risk warnings/i });
  await page.goto(`${base}/trading/orders?fundAccountId=${order.fundAccountId}`, { waitUntil: "domcontentloaded" });
  await button("New order").press("Enter");
  await page.getByRole("combobox", { name: "Order type" }).selectOption(order.type);
  await page.getByLabel("Order symbol", { exact: true }).fill(order.symbol);
  await page.getByLabel("Order quantity", { exact: true }).fill(order.quantity);
  await page.getByLabel("Stop order price", { exact: true }).fill(order.stopPrice);
  const limitPrice = page.getByLabel("Limit order price", { exact: true });
  await limitPrice.fill(order.limitPrice);
  await details.getByText("Reduces existing short position", { exact: true }).waitFor();
  assert.match(await details.innerText(), /Short 19\.875 MSFT shares/);
  assert.ok((await page.locator(ticketSelector).innerText()).includes(
    `Buy ${order.quantity} ${order.symbol} stop limit at a trigger of ${order.stopPrice} with a limit of ${order.limitPrice}.`
  ));
  assert.equal(await submit.isDisabled(), true);
  assert.equal(await review.isChecked(), false);
  // The action may be below the viewport during the audit. Check its visible label at every zoom.
  assert.match(await button("Close order ticket without submitting").innerText(), /^Close\b/);
  await limitPrice.scrollIntoViewIfNeeded();
  await capture("08-stop-limit");
  await audit(ticketSelector, "08-stop-limit");
  await review.press("Space");
  assert.equal(await submit.isEnabled(), true);

  // Keep the order unchanged. Only the position evidence changes between reviews.
  const firstPreview = posts(previewPath).at(-1);
  changePosition();
  await button("Run checks again").press("Enter");
  await details.getByText("Flips short position to long", { exact: true }).waitFor();
  assert.match(await details.getByRole("alert").innerText(), /would reverse the current position/);
  assert.equal(await review.isChecked(), false);
  assert.equal(await submit.isDisabled(), true);
  assert.equal(posts(submitPath).length, 0);
  assert.deepEqual(await details.locator("dd").allInnerTexts(), [
    "$1,923.750000000000000010125", "$190.000000000000000001", "Long 6.125 MSFT shares"
  ]);
  assert.deepEqual(await details.locator("dd").evaluateAll(values =>
    values.filter(value => value.scrollWidth > value.clientWidth + 1).map(value => value.innerText)
  ), [], "Order impact figures must fit without clipping");
  await details.scrollIntoViewIfNeeded();
  await capture("09-reversal");
  await audit(ticketSelector, "09-reversal");
  check(9, "Refreshed position reverses the projected holding and invalidates the prior acknowledgement");

  await review.press("Space");
  assert.equal(await submit.isEnabled(), true);
  await page.keyboard.press("Tab");
  assert.ok(await submit.evaluate(el => el === document.activeElement), "Tab from acknowledgement must reach Submit order");
  await page.keyboard.press("Enter");
  await page.getByText("Order submitted - SIM-STOP-08.", { exact: true }).first().waitFor();
  assert.equal(posts(submitPath).length, 1);
  const [sent] = posts(submitPath);
  assert.match(sent.body.clientOrderId, /^meridian-[0-9a-f-]{36}$/);
  assert.deepEqual(sent.body, { ...order, clientOrderId: sent.body.clientOrderId });
  assert.deepEqual(firstPreview.body, { ...order, clientOrderId: firstPreview.body.clientOrderId });
  assert.equal(sent.raw, posts(previewPath).at(-1).raw);
  assert.equal(sent.revision, "v2");
  check(8, "One simulated Stop Limit submission preserves the reviewed trigger, limit, quantity, account and revision");
}

async function verifyRecovery({ page, button, posts, requests, check, capture, audit }) {
  await page.getByText("No open orders require operator action.", { exact: true }).first().waitFor();
  const beforeReview = requests.length;
  await button("More order actions").press("Enter");
  await page.getByRole("menuitem", { name: /cancel all open orders/i }).press("Enter");
  const dialog = page.getByRole("dialog", { name: "Cancel all open orders" });
  await dialog.getByText("Review 15 open orders", { exact: true }).press("Enter");
  const isControlsRead = request => request.method === "GET" && request.url === controlsPath;
  assert.ok(requests.slice(beforeReview).some(isControlsRead), "Opening review must refresh cancellation eligibility");
  assert.match(await dialog.innerText(), /Account, session and blotter filters do not limit cancellation/);
  assert.match(await dialog.innerText(), /circuit breaker unchanged/);
  assert.deepEqual(await dialog.getByRole("listitem").allInnerTexts(), orderIds);
  const confirm = button("Confirm cancel all open orders");
  assert.equal(await confirm.isDisabled(), true);
  await capture("10-manager-review");
  await audit('[role="dialog"]', "10-manager-review");
  await dialog.getByRole("checkbox", { name: "I reviewed this trading action" }).press("Space");
  assert.equal(posts(sweepPath).length, 0);
  await page.keyboard.press("Tab");
  assert.ok(await dialog.getByRole("button", { name: "Cancel", exact: true }).evaluate(el => el === document.activeElement));
  await page.keyboard.press("Tab");
  assert.ok(await confirm.evaluate(el => el === document.activeElement), "Confirmation must be keyboard accessible");
  const beforeSweep = requests.length;
  await page.keyboard.press("Enter");
  const receipt = dialog.getByRole("status", { name: /Recovery required/ });
  await receipt.waitFor();
  const status = await receipt.innerText();
  assert.match(status, /Broker verification required/);
  assert.match(status, /SIM-SWEEP-10/);
  assert.match(status, /Verify current status/);
  const list = receipt.getByRole("list", { name: "Orders still working after cancellation" });
  assert.equal(await list.getAttribute("tabindex"), "0");
  assert.deepEqual(await list.getByRole("listitem").allInnerTexts(),
    survivors.map(item => `${item.orderId} · ${item.symbol} — ${item.reason}`));
  await page.keyboard.press("Tab");
  assert.ok(await list.evaluate(el => el === document.activeElement), "Keyboard focus must reach the recovery list");
  await page.keyboard.press("End");
  await page.waitForFunction(() => {
    const orders = document.querySelector('ul[aria-label="Orders still working after cancellation"]');
    return orders && orders.scrollTop + orders.clientHeight >= orders.scrollHeight - 1;
  });
  await capture("10-recovery");
  await audit('[role="dialog"]', "10-recovery");
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  const sweeps = posts(sweepPath);
  assert.equal(sweeps.length, 1);
  assert.equal(sweeps[0].body, null);
  assert.ok(requests.slice(beforeSweep, requests.indexOf(sweeps[0])).some(isControlsRead),
    "Confirmation must recheck cancellation eligibility before submission");
  assert.ok(!requests.some(request => request.method === "POST" && request.url.includes("circuit-breaker")));
  check(10, "Manager-wide cancellation rechecks eligibility, preserves broker uncertainty and exposes all 12 survivors by keyboard");
}

export async function run(context) {
  const scenario = await installTradingScenario(context);
  const controls = {
    ...context,
    button: name => context.page.getByRole("button", { name, exact: true }),
    posts: path => context.requests.filter(request => request.method === "POST" && request.url === path)
  };
  await reviewTicket(controls, scenario);
  await verifyRecovery(controls);
}
