// Run from the dashboard with node scripts/profile-ledger.mjs [rounds] [output.json].
import { readFileSync, writeFileSync } from "node:fs";
import { resolve } from "node:path";
import { build } from "vite";
import { chromium } from "playwright";
import assert from "node:assert/strict";

const screen = resolve("src/screens/finance-standard-pages-screen.tsx");
const source = readFileSync(screen, "utf8").replaceAll("\r", "");
function section(start, end) {
  const i = source.indexOf(start), j = source.indexOf(end, i);
  assert(i >= 0 && j > i, "Ledger source changed near " + start);
  return source.slice(i, j);
}

// Compile the real tab's derivation, amount cells and workbench JSX. Supply settled
// inputs directly so network, route effects and surrounding panels cannot skew trials.
const fixture = section("import ", "interface FinanceStandardScreenProps")
  + section("const LEDGER_EXPLORER_COLUMNS", "export function LedgerExplorerScreen")
  + `function Ledger({ postedLedger, tabSearchParams }) {
    const setTabSearchParams = () => {};
    const searchText = tabSearchParams.get(LEDGER_SEARCH_PARAM) ?? "";
  ` + section("const rawSort = tabSearchParams.get", "const postedLedger = useAccounting")
  + section("const baseCurrency = postedLedger.view.baseCurrency;\n  const selectedFundId", "  if (!active)")
  + "const table = " + section("<TableWorkbench<(typeof ledgerRows)", "\n              </div>")
  + `; snapshot = { ...table.props, postingCount };
    return <Profiler id="table" onRender={record}>{table}</Profiler>;
  }\n` + readFileSync("scripts/ledger-fixture.tsx", "utf8");

// In comparison modes, bypass only the new memos or move precision back
// to render. Check anchors so drift cannot silently benchmark identical modes.
let entry = fixture;
function replaceOnce(expr, replacement) {
  assert.equal(entry.split(expr).length, 2, expr);
  entry = entry.replace(expr, replacement);
}
for (const name of ["ledgerSort", "ledgerRows", "postingCount"]) {
  replaceOnce(`const ${name} = useMemo(`, `const ${name} = useVariantMemo(`);
}
for (const [key, expr] of Object.entries({
  flatten: "sortedRows.flatMap(group => group.rows)",
  count: "ledgerRows.reduce((count, row) => count + (row.posting ? 1 : 0), 0)",
  footer: "ledgerFooter(filteredRows, baseCurrency)",
  precision: "ledgerNumberFormat(ledgerRows, baseCurrency)"
})) replaceOnce(expr, `measure("${key}", () => ${expr})`);
replaceOnce("const table = ", "const eager = lazyFormat ? undefined : getXlsxNumberFormats(); const table = ");
replaceOnce("getXlsxNumberFormats={getXlsxNumberFormats}", "getXlsxNumberFormats={lazyFormat ? getXlsxNumberFormats : undefined}");
replaceOnce('exportType: "decimal" as const', 'exportType: "decimal" as const, exportNumberFormat: eager?.[side]');

// One production profiling bundle, fresh document per variant. Mode never
// changes within a mount, so each variant has a fixed hook sequence.
const result = await build({
  configFile: false, logLevel: "error", publicDir: false,
  resolve: { alias: { "@": resolve("src") } },
  plugins: [{ name: "profile-ledger", enforce: "pre",
    transform(code, id) {
      if (id.endsWith("/table-workbench.tsx")) {
        return code.replace("async function exportAll", "window.exportAll = exportAll; async function exportAll")
          .replaceAll("!downloadCsv(", "!window.captureCsv(")
          .replace("async function exportShown", "window.exportShown = exportShown; async function exportShown")
          .replace(/await downloadShownXlsx\(.*?;/, "window.shownModel = model;");
      }
      if (id.replaceAll("\\", "/") === screen.replaceAll("\\", "/")) return entry;
    }
  }],
  build: { write: false, rollupOptions: { input: screen, output: { format: "iife" } } }
});
const script = result.output.find(chunk => chunk.isEntry).code;
const variants = ["baseline", "memo", "lazy", "both"];
const rounds = Number(process.argv[2] ?? 4);
assert(Number.isInteger(rounds) && rounds > 0);
const browser = await chromium.launch({ channel: process.env.CHROME_CHANNEL ?? "chrome" });
const report = { chrome: browser.version(), rounds, runs: [] };
try {
  for (let round = 0; round < rounds; round++) {
    for (const n of [5000, 10000]) {
      for (let i = 0; i < variants.length; i++) {
        const variant = variants[(i + round) % variants.length];
        const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
        const errors = [];
        page.on("pageerror", e => { errors.push(e.message); console.error(e); });
        page.on("console", m => { if (["warning", "error"].includes(m.type())) errors.push(m.text()); });
        await page.route("**/*", route => route.request().isNavigationRequest()
          ? route.fulfill({ contentType: "text/html", body: "<!doctype html><title>Ledger profile</title><div id='root'></div>" })
          : route.fulfill({ json: [] }));
        await page.goto(`http://localhost/ledger?n=${n}&variant=${variant}`);
        await page.addScriptTag({ content: script });
        const cdp = await page.context().newCDPSession(page);
        const heap = async () => {
          await cdp.send("HeapProfiler.collectGarbage");
          return (await cdp.send("Runtime.getHeapUsage")).usedSize;
        };
        await page.evaluate(() => window.warm());
        assert.equal(await page.title(), "Ledger profile");
        assert(await page.locator("table[aria-label='Ledger Explorer results'] tbody tr").count());
        const before = await heap();
        const samples = await page.evaluate(() => window.trial());
        const after = await heap();
        assert.deepEqual(errors, []);
        assert(samples.every(s => s.action === "export" || s.table > 0 && s.ledger > 0));
        report.runs.push({ round, variant, n, before, after, samples });
        writeFileSync(process.argv[3] ?? "ledger-profile.json", JSON.stringify(report, null, 2));
        console.log(round, n, variant, Math.round(after / 1048576), "MiB", samples.length);
        await page.close();
      }
    }
  }
} finally { await browser.close(); }
