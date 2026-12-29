// Appended to the instrumented tab by profile-ledger.mjs. Only synthetic data.
import { Profiler } from "react";
import { createRoot, flushSync } from "react-dom/profiling";
import { MemoryRouter } from "react-router-dom";

const params = new URLSearchParams(location.search);
const n = Number(params.get("n"));
const memoRows = ["memo", "both"].includes(params.get("variant"));
const lazyFormat = ["lazy", "both"].includes(params.get("variant"));
const useVariantMemo = memoRows ? useMemo : (derive) => derive();
const root = createRoot(document.getElementById("root"));
let snapshot, sample;
function record(id, phase, duration) {
  sample[id] = (sample[id] ?? 0) + duration;
}
function measure(key, action) {
  const start = performance.now();
  const result = action();
  sample[key] = (sample[key] ?? 0) + performance.now() - start;
  return result;
}

function data(periodId) {
  const selectedBook = { accountingBasis: "GAAP", ledgerBookId: "book", fundProfileId: "fund" };
  const scope = { ...selectedBook, periodId, basis: "GAAP" };
  const journalLines = Array.from({ length: n }, (_, i) => {
    const journalEntryId = periodId + "-" + i;
    const exactValue = String(i + (periodId === "A" ? 1 : 2)) + (i === 0 ? ".123456789012345678" : ".25");
    const amount = Number(exactValue);
    return { ...selectedBook, periodId, journalEntryId, timestamp: "2026-01-01T00:00:00Z",
      totalDebits: amount, totalCredits: amount, isBalanced: true,
      description: "cash sweep " + (i % 100 === 0 ? "needle" : "regular"),
      postedLines: ["debit", "credit"].map(side => ({
        journalEntryId, entryId: side, accountName: side, debit: 0, credit: 0, [side]: amount,
        amountPassport: { exactValue, origin: "sourced", unit: "currency", currency: "USD", isZero: false,
          identity: { subjectKind: "ledger-amount", subjectId: journalEntryId + ":" + side + ":" + side, scope, revision: "1" } }
      }))
    };
  });
  return { selectedBook, journalLines, selectedPeriodId: periodId, periodsSettled: true, view: { periodSelector: { options: [1] }, baseCurrency: "USD" } };
}
const periods = [data("A"), data("B")];
let period = 0, direction = "asc", query = "cash";
function check(condition, label) {
  if (!condition) throw new Error(label + " " + JSON.stringify(sample));
}
function render(action, postedLedger = periods[period]) {
  sample = { action, query, period, direction };
  const tabSearchParams = new URLSearchParams({ ledgerSearch: query, ledgerSort: "debit:" + direction });
  measure("commit", () => flushSync(() => root.render(
    <MemoryRouter><Profiler id="ledger" onRender={record}>
      <Ledger postedLedger={postedLedger} tabSearchParams={tabSearchParams} />
    </Profiler></MemoryRouter>
  )));
  if (action === "unrelated" || action === "unsorted") {
    check(("flatten" in sample) !== memoRows && ("count" in sample) !== memoRows, "unstable memo");
    check(!("footer" in sample), "unexpected footer");
  }
  check(("precision" in sample) !== lazyFormat, "spreadsheet preparation timing");
  return sample;
}

function validate(model = null) {
  const { rows, columns, footerExport, postingCount, completePopulation } = snapshot;
  const step = query === "needle" ? 100 : 1;
  const count = n / step;
  check(rows.length === count * 3 && postingCount === count * 2 && completePopulation, "population");
  let whole = 0;
  for (let j = 0; j < count; j++) {
    const i = step * (direction !== "desc" ? j : count - j - 1);
    const id = (period ? "B-" : "A-") + i;
    const base = j * 3;
    whole += i + period + 1;
    check(rows[base].id === "journal:" + id && rows[base + 1].id === "posting:" + id + ":debit"
      && rows[base + 2].id === "posting:" + id + ":credit", "posting order");
    const amount = String(i + period + 1) + (i ? ".25" : ".123456789012345678");
    check(rows[base + 1].debit === amount && rows[base + 2].credit === amount, "retained decimal");
  }
  const total = String(whole + Math.floor((count - 1) / 4)) + "." + String(123456789012345678n + BigInt((count - 1) % 4) * 250000000000000000n);
  check(footerExport.source === "Balanced" && footerExport.debit.value === total
    && footerExport.credit.value === total, "footer " + footerExport.debit.value + " expected " + total);
  if (!model) return;
  check(model.rows.length === rows.length && model.footer[3].text === footerExport.debit.display, "shown totals");
  const special = direction === "asc" ? 0 : rows.length - 3;
  check(model.rows[special + 1][3].number === null && model.rows[special + 1][3].text.includes("123456789012345678"), "text precision");
  check(model.rows[special ? 1 : 4][3].format === "#,##0.00################;(#,##0.00################)", "numeric precision");
  for (let i = 0; i < rows.length; i++) {
    check(model.rows[i][1].text === rows[i].journal.journalEntryId
      && columns[3].exportValue(rows[i]) === rows[i].debit && columns[4].exportValue(rows[i]) === rows[i].credit, "export order");
  }
}
// Capture serialized CSV and the model immediately before the file writer.
function verifyCsv() {
  let text;
  window.captureCsv = (_, csv) => { text = csv; return true; };
  window.exportAll();
  const lines = text.split("\n");
  check(lines.length === snapshot.rows.length + 1, "CSV population");
  snapshot.rows.forEach((row, i) => {
    // Fixture fields preceding credit contain no commas or quotes.
    const [, id, , debit, credit] = lines[i + 1].split(",");
    check(id === row.journal.journalEntryId && debit === row.debit && credit === row.credit, "CSV amount/order");
  });
  window.captureCsv = null;
}
const settle = () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
window.warm = async () => {
  for (query of ["cash", "needle", "cash", "sweep", "cash"]) {
    render("warm");
    validate();
    await settle();
  }
};
window.trial = async () => {
  const samples = [];
  for (const search of ["cash", "needle"]) {
    check(search === query, "query");
    direction = "";
    render("setup");
    await settle();
    for (let i = 0; i < 3; i++) {
      samples.push({ ...render("unsorted") });
      validate();
      await settle();
    }
    direction = "asc";
    render("setup");
    await settle();
    for (const action of ["unrelated", "unrelated", "sort", "unrelated", "sort", "search", "search", "period", "period", "unrelated"]) {
      if (action === "sort") direction = direction === "asc" ? "desc" : "asc";
      if (action === "search") query = query === "cash" ? "needle" : "cash";
      if (action === "period") period = 1 - period;
      const row = render(action);
      validate();
      samples.push({ ...row });
      await settle();
    }
    sample = { action: "export", query };
    measure("shownExport", () => window.exportShown("xlsx"));
    check(window.shownModel && ("precision" in sample) === lazyFormat, "missing export or precision");
    validate(window.shownModel);
    window.shownModel = null;
    verifyCsv();
    samples.push({ ...sample });
    await settle();
    query = "needle";
    render("setup");
    await settle();
  }
  // Remove the precision outlier, then restore it beyond the DOM cap in period B.
  direction = "desc";
  period = 1;
  for (query of ["regular", "cash"]) {
    render("precision change");
    window.exportShown("xlsx");
    const model = window.shownModel;
    check(model.rows[1][3].format === (query === "regular" ? "#,##0.00;(#,##0.00)"
      : "#,##0.00################;(#,##0.00################)"), "stale format");
    if (query === "cash") validate(model);
    verifyCsv();
    window.shownModel = null;
    await settle();
  }
  direction = "asc";
  period = 0;
  query = "needle";
  const original = periods[0];
  for (const change of [{ selectedPeriodId: "B" }, { view: { periodSelector: { options: [1] }, baseCurrency: "EUR" } },
    ...Object.entries({ accountingBasis: "IFRS", ledgerBookId: "other", fundProfileId: "other" })
      .map(([key, value]) => ({ selectedBook: { ...original.selectedBook, [key]: value } }))]) {
    render("scope", { ...original, ...change });
    check(snapshot.footerExport.source === "Balance unavailable" && snapshot.rows[0].debit === null, "stale scope");
    render("restore");
    validate();
  }
  query = "cash";
  render("restore");
  validate();
  await settle();
  return samples;
};
