// Run against Vite with synthetic middleware only. No account connections or financial writes.
import assert from "node:assert/strict";
import fs from "node:fs/promises";
import path from "node:path";
import { chromium } from "playwright";

const output = process.argv[2] ?? "artifacts/investigations";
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
const button = name => page.getByRole("button", { name });
const tab = name => page.getByRole("tab", { name, exact: true });
async function open(route) {
    await page.goto(base + route);
    await page.locator("main[aria-busy=false] h1").waitFor();
    await page.evaluate(() => document.fonts.ready);
}
async function capture(name) {
    await page.evaluate(() => document.fonts.ready);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth), 0);
    const selector = name === "value" ? '[aria-label="Value inspector"]' : ".review-filters";
    if (await page.locator(selector).count()) {
        if (!await page.evaluate(() => Boolean(window.axe))) {
            await page.addScriptTag({ path: "node_modules/axe-core/axe.min.js" });
        }
        const violations = await page.evaluate(async scope => {
            const result = await window.axe.run(document.querySelector(scope));
            return result.violations.filter(v => ["critical", "serious"].includes(v.impact))
                .map(v => [v.id, v.nodes.map(n => [n.target, n.failureSummary])]);
        }, selector);
        assert.deepEqual(violations, []);
    }
    await page.screenshot({ animations: "disabled", path: path.join(output, name + ".png") });
    console.log(name, await page.locator("table:visible").evaluateAll(tables =>
        tables.slice(0, 3).map(t => [t.getAttribute("aria-label"), Math.round(t.getBoundingClientRect().top)])));
}
try {
    await open("");
    await page.locator('[data-today-inbox-state="ready"]').waitFor();
    await capture("today");
    await button("Next item").click();
    await button("Previous item").click();
    await button(/^Blocked /).click();
    await page.waitForURL("**/*todayPriority=blocked*");
    await page.locator('button[aria-pressed=true]').filter({ hasText: "Blocked" }).waitFor();
    assert.equal(await button(/^Blocked /).getAttribute("aria-pressed"), "true");
    await capture("blocked");
    await page.goBack();
    await page.locator("button[aria-pressed=true]").filter({ hasText: "All severities" }).waitFor();

    await open("accounting/close");
    await page.getByRole("link", { name: "Review breaks" }).waitFor();
    await capture("close");
    await tab("Checklist").click();
    await button(/^All tasks/).waitFor();
    await capture("checklist");
    await button(/^Outstanding/).click();
    await page.waitForURL("**/*closeTasks=remaining*");
    await page.reload();
    await page.locator('[aria-label="Filter close tasks"] button[aria-pressed=true]').waitFor();
    assert.equal(await button(/^Outstanding/).getAttribute("aria-pressed"), "true");
    await tab("Blockers").click();
    await page.getByRole("table", { name: "Operations continuity blockers" }).waitFor();
    await capture("blockers");

    await open("accounting/reconciliation");
    const inspect = button(/^Inspect Expected/);
    await inspect.waitFor();
    await capture("breaks");
    await inspect.press("Enter");
    await page.getByRole("region", { name: "Value inspector" }).waitFor();
    await page.getByRole("textbox", { name: "Signed source number" }).waitFor();
    await page.getByRole("dialog", { name: "Expected" }).evaluate(el =>
        Promise.allSettled(el.getAnimations().map(animation => animation.finished)));
    await capture("value");
    await page.keyboard.press("Escape");
    await page.waitForFunction(() => document.activeElement?.getAttribute("aria-label")?.startsWith("Inspect Expected"));
    await button(/^Unassigned /).click();
    await page.waitForURL("**/*reconciliationStatus=Unassigned*");
    await page.setViewportSize({ width: 1100, height: 768 });
    await button(/^All statuses /).click();
    await page.locator("button[aria-pressed=true]").filter({ hasText: "All statuses" }).waitFor();
    await capture("narrow-breaks");
    await button("Inspect selected break").click();
    await button("Back to break queue").click();
    await button("Inspect selected break").waitFor();
    assert.deepEqual(errors, []);
} finally {
    await browser.close();
}
