import { test } from "node:test";
import assert from "node:assert/strict";
import { scanSource } from "./workstation-governance.mjs";

test("identifies new raw browse tables with stable identities across line shifts", () => {
  const source = 'function Queue(){return <table aria-label="Orders"><thead><tr><th>Order</th></tr></thead></table>}';
  const [first] = scanSource("src/screens/queue.tsx", source);
  assert.equal(first.rule, "rawBrowseTable");
  assert.equal(scanSource("src/screens/queue.tsx", "\n\n" + source)[0].id, first.id);
  assert.notEqual(scanSource("src/screens/queue.tsx", source.replace('"Orders"', '"Fills"'))[0].id, first.id);
});
test("permits declared statement and editing modules without exempting new browse owners", () => {
  const source = 'function Statement(){return <table><tbody /></table>}';
  assert.equal(scanSource("src/screens/reporting-screen.report-writer.tsx", source).length, 0);
  assert.equal(scanSource("src/screens/new-queue.tsx", source).length, 1);
});
test("checks formatting only in display expressions and status only in status badges", () => {
  const source = 'function View(){const calculated=value.toFixed(2); return <div><span>{value.toFixed(2)}</span><Badge>Ready</Badge><Badge>Detail</Badge><code>entity-fund-alpha</code></div>}';
  assert.deepEqual(scanSource("src/screens/view.tsx", source).map(item => item.rule), ["localDisplayFormatter", "adHocStatusBadge"]);
});
test("worksheet exceptions do not exempt browse tables elsewhere in the same owner file", () => {
  const file = "src/screens/accounting-screen.manual-journal-panel.tsx";
  assert.equal(scanSource(file, 'function Editor(){return <table className="accounting-journal-table"><tbody /></table>}').length, 0);
  assert.equal(scanSource(file, 'function Queue(){return <table aria-label="New records"><tbody /></table>}').length, 1);
});

test("keeps the same display checks after moving a screen into a nested feature", () => {
  const source = 'function Queue(){return <table aria-label="Orders"><tbody /></table>}';
  const [before] = scanSource("src/screens/queue.tsx", source);
  const [after] = scanSource("src/features/orders/views/queue.tsx", source);
  assert.equal(after.rule, before.rule);
  assert.notEqual(after.id, before.id);
});

test("flags money formatted to text in JSX, but not inside a passport primitive", () => {
  const source = 'function View(){const label=formatMoney(total); return <div><span>{formatMoney(total)}</span>'
    + '<AmountPassportTrigger selection={{ displayValue: formatAmountWithCode(total, "USD") }}>{formatAmountWithCode(total, "USD")}</AmountPassportTrigger>'
    + '<FinancialValue value={total} currency="USD" /></div>}';
  assert.deepEqual(scanSource("src/screens/view.tsx", source).map(item => item.rule), ["bareMoneyFormatter"]);
});
test("lets the primitives format the figure they wrap", () => {
  const source = 'function AmountCell(){return <span>{formatMoney(value)}</span>}';
  assert.equal(scanSource("src/components/accounting/AmountCell.tsx", source).length, 0);
  assert.equal(scanSource("src/components/accounting/OtherCell.tsx", source).length, 1);
});
test("passport-default screens may not carry a bare money formatter even when it is baselined", async () => {
  const { passportDefaultFiles } = await import("./workstation-governance.mjs");
  assert.ok(passportDefaultFiles.has("src/screens/portfolio-screen.tsx"));
  assert.ok(passportDefaultFiles.has("src/components/accounting/TrialBalanceTable.tsx"));
  assert.ok(passportDefaultFiles.has("src/screens/reporting-retained-amounts.tsx"));
});
