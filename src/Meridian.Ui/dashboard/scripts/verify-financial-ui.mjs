// Run against Vite with synthetic middleware only. No account connections or financial writes.
import assert from "node:assert/strict";
import fs from "node:fs/promises";
import path from "node:path";
import { chromium } from "playwright";

const output = process.argv[2] ?? "artifacts/financial-ui";
await fs.mkdir(output, { recursive: true });
const base = `http://127.0.0.1:${Number(process.env.PORT ?? 5173)}/workstation/`;
const browser = await chromium.launch({ executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH || undefined });
const page = await browser.newPage({
    viewport: { width: 1366, height: 768 },
    extraHTTPHeaders: { "x-meridian-scenario": "accounting.normal" }
});
page.setDefaultTimeout(12000);
const errors = [];
page.on("pageerror", error => errors.push(error.message));
async function capture(name) {
    await page.evaluate(() => document.fonts.ready);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth), 0);
    await page.screenshot({ path: path.join(output, name + ".png") });
}
async function checkAccessibility(selector) {
    await page.addScriptTag({ path: "node_modules/axe-core/axe.min.js" });
    const findings = await page.evaluate(async scope => {
        const result = await window.axe.run(document.querySelector(scope));
        return result.violations.filter(item => ["critical", "serious"].includes(item.impact))
            .map(item => [item.id, item.nodes.map(node => node.target)]);
    }, selector);
    assert.deepEqual(findings, []);
}
try {
    // The Accounting fixture has holdings but no watch-condition catalog.
    await page.route("**/api/portfolio/watch-conditions", route => route.fulfill({ json: {
        schemaVersion: 1, metrics: [], conditions: [], compatibilityNotes: [], authority: "synthetic"
    } }));
    await page.goto(base + "portfolio");
    const table = page.locator("[data-holdings-table] .table-workbench").first();
    const handle = table.getByRole("separator", { name: "Resize Symbol", exact: true });
    await handle.waitFor();
    await page.evaluate(() => document.fonts.ready);
    await handle.evaluate(el => el.scrollIntoView({ block: "center" }));
    const width = () => handle.evaluate(el => el.parentElement.offsetWidth);
    const start = await width();
    const box = await handle.boundingBox();
    const x = box.x + box.width / 2;
    const y = box.y + box.height / 2;
    await page.mouse.move(x, y);
    await page.mouse.down();
    await page.mouse.move(x + 90, y);
    await page.keyboard.press("Escape");
    await page.mouse.up();
    assert.equal(await width(), start);
    await page.mouse.move(x, y);
    await page.mouse.down();
    await page.mouse.move(x + 90, y);
    await page.mouse.up();
    assert.ok(await width() >= start + 89);
    await handle.press("End");
    assert.equal(await handle.getAttribute("aria-valuenow"), "720");
    await table.locator("[data-wide-first]").waitFor();
    await handle.press("Home");
    assert.equal(await width(), start);
    await table.getByText("Columns", { exact: true }).click();
    await table.getByLabel("Minimum width for Symbol").selectOption("200");
    assert.ok(await width() >= 200);
    await table.getByRole("button", { name: "Move Symbol right" }).click();
    assert.match(await table.locator("thead th").nth(1).innerText(), /Symbol/);
    await table.getByLabel("Pin first column when it fits").uncheck();
    await table.locator("[data-pin-first=false]").waitFor();
    await table.locator("summary").first().evaluate(el => el.scrollIntoView({ block: "start" }));
    await table.locator(".table-workbench-menu").first().evaluate(el => { el.scrollTop = 0; });
    await capture("portfolio-columns");
    assert.ok(await table.getByRole("button", { name: "Reset columns" }).evaluate(el => {
        el.scrollIntoView({ block: "nearest" });
        const box = el.getBoundingClientRect();
        return el.contains(document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2));
    }));
    await checkAccessibility(".table-column-option");
    await table.getByRole("button", { name: "Reset columns" }).click();
    await page.keyboard.press("Escape");
    assert.equal(await width(), start);
    await capture("portfolio-default");

    await page.goto(base + "settings/preferences");
    const session = page.getByLabel("Use for this session only");
    await session.check();
    const saved = () => page.evaluate(() => localStorage.getItem("meridian.workstation.density.v1"));
    const stored = await saved();
    for (const mode of ["Compact", "Spacious"]) {
        await page.getByRole("radio", { name: mode, exact: true }).click();
        await page.locator(`body[data-theme-density="${mode.toLowerCase()}"]`).waitFor();
        assert.equal(await saved(), stored);
    }
    await capture("density");
    await session.uncheck();
    assert.equal(await page.locator("body").getAttribute("data-theme-density") ?? "default", stored ?? "default");

    // Render real shared components with a known missing observation and zero.
    await page.evaluate(async () => {
        const dependency = name => import(performance.getEntriesByType("resource").find(r => r.name.includes("/deps/" + name + ".js?")).name);
        const { default: { createElement: h } } = await dependency("react");
        const { default: { createRoot } } = await dependency("react-dom_client");
        const { ChartCard } = await import("/workstation/src/components/charts/ChartCard.tsx");
        const { TimeSeriesChart } = await import("/workstation/src/components/charts/TimeSeriesChart.tsx");
        const { FormGrid, FormRow } = await import("/workstation/src/components/ui/form.tsx");
        const { Input } = await import("/workstation/src/components/ui/input.tsx");
        const container = document.createElement("section");
        container.id = "sample";
        container.style.cssText = "position:fixed;inset:0;background:hsl(var(--background));z-index:999;padding:4%;overflow:auto";
        document.body.append(container);
        const labels = Array.from({ length: 8 }, (_, i) => "2026-10-0" + (i + 1));
        const points = values => values.map((value, index) => ({ index, value }));
        const portfolio = [1, 4, 2, null, 2, 5, 3, 6];
        const benchmark = [0, 1, 3, 2, 4, 3, 4, 5];
        const root = createRoot(container);
        window.renderTotals = async () => {
            const { TableWorkbench } = await import("/workstation/src/components/meridian/table-workbench.tsx");
            root.render(h(TableWorkbench, {
                workbenchId: "sample-totals", ariaLabel: "Sample totals", sourceDescription: "Synthetic",
                getRowId: row => row.id, rows: Array.from({ length: 40 }, (_, index) => ({ id: String(index) })),
                columns: [{ id: "id", label: "Record", render: row => row.id },
                    { id: "amount", label: "Amount (USD)", numeric: true, render: () => 1 }],
                footerCells: { id: "Total", amount: 40 }
            }));
        };
        root.render(h("div", { style: { display: "grid", gap: "1rem" } },
            h(FormGrid, null,
                h(FormRow, { label: "Book", hint: "Accounting basis" }, h(Input, { defaultValue: "GAAP" })),
                h(FormRow, { label: "Quantity", error: "Enter a whole number" }, h(Input, { inputMode: "numeric" }))),
            h(ChartCard, { title: "Daily change", subtitle: "Synthetic observations · USD",
                readout: [{ label: "Cash", value: 0 }, { label: "Margin", value: null }] },
            h(TimeSeriesChart, { ariaLabel: "Daily change", labels, accessibleData: {
                columns: ["Date", "Portfolio", "Benchmark"],
                rows: labels.map((day, index) => [day, portfolio[index] ?? "Not available", benchmark[index]])
            }, series: [
                { label: "Portfolio", color: "var(--ws-text)", points: points(portfolio) },
                { label: "Benchmark", color: "var(--chart-crosshair)", points: points(benchmark) }
            ] }))));
    });
    await page.locator("#sample [data-series]").first().waitFor();
    const alternative = page.getByRole("table", { name: "Daily change data" });
    assert.equal(await alternative.getByRole("cell", { name: "Not available" }).count(), 1);
    assert.equal(await alternative.getByRole("cell", { name: "0", exact: true }).count(), 1);
    assert.equal(await page.locator('#sample [data-series="Portfolio"] path').count(), 2);
    assert.equal(await page.getByLabel("Quantity", { exact: true }).getAttribute("aria-invalid"), "true");
    for (const [theme, density, width] of [["light", "compact", 1100], ["dark", "spacious", 640]]) {
        await page.setViewportSize({ width, height: 768 });
        await page.evaluate(([appearance, spacing]) => {
            document.documentElement.setAttribute("data-theme", appearance);
            document.body.setAttribute("data-theme-density", spacing);
        }, [theme, density]);
        await page.getByLabel("Book", { exact: true }).focus();
        await page.evaluate(async () => {
            await Promise.all(document.querySelector("#sample").getAnimations({ subtree: true }).map(a => a.finished));
        });
        await capture(theme + "-" + density);
        await checkAccessibility("#sample");
    }
    await page.route("**/api/workstation/tables/sample-totals/views", route => route.fulfill({ json: [] }));
    await page.evaluate(() => window.renderTotals());
    const totals = page.locator("#sample .table-workbench");
    const wrap = totals.locator(".dense-data-table-wrap");
    await wrap.evaluate(el => { el.style.maxHeight = "200px"; });
    async function checkTotals() {
        const visible = await wrap.evaluate(el => {
            el.scrollTop = 120;
            const bottom = el.getBoundingClientRect().top + el.clientTop + el.clientHeight;
            const cells = [...el.querySelectorAll("tfoot td")];
            return el.scrollTop === 120 && cells.length === 2 &&
                cells.every(cell => Math.abs(cell.getBoundingClientRect().bottom - bottom) < 2) &&
                getComputedStyle(cells[0]).left === "auto";
        });
        assert.ok(visible, "Unpinning the first field must keep both totals in view");
    }
    await totals.getByRole("separator", { name: "Resize Record" }).press("End");
    await totals.locator("[data-wide-first]").waitFor();
    await checkTotals();
    await totals.getByRole("separator", { name: "Resize Record" }).press("Home");
    await totals.locator("[data-wide-first]").waitFor({ state: "detached" });
    await totals.getByText("Columns", { exact: true }).click();
    await totals.getByLabel("Pin first column when it fits").uncheck();
    await page.keyboard.press("Escape");
    await checkTotals();
    await capture("sticky-totals");
    assert.deepEqual(errors, []);
    console.log("Financial UI checks passed.");
} finally {
    await browser.close();
}
