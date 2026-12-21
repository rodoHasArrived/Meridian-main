// Run against Vite with synthetic middleware only. No account connections or financial writes.
import process from "node:process";
import assert from "node:assert/strict";
import fs from "node:fs/promises";
import path from "node:path";
import { chromium } from "playwright";

const output = process.argv[2] ?? "artifacts/personalization";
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
async function open(route) {
    await page.goto(base + route);
    await page.locator("main[aria-busy=false] h1").waitFor();
    await page.evaluate(() => globalThis.document.fonts.ready);
}
const desk = page.getByRole("dialog", { name: "My workstation" });
const rail = page.locator(".workstation-rail-desktop");
const favorites = () => rail.getByRole("button", { name: "Favorites and recent records" }).click();
const escape = () => page.keyboard.press("Escape");
async function capture(name) {
    await desk.evaluate(async el => Promise.all(el.getAnimations().map(animation => animation.finished)));
    await page.screenshot({ animations: "disabled", path: path.join(output, name + ".png") });
    if (!await page.evaluate(() => Boolean(globalThis.axe))) await page.addScriptTag({ path: "node_modules/axe-core/axe.min.js" });
    const violations = await desk.evaluate(async el => (await globalThis.axe.run(el)).violations
        .filter(v => ["critical","serious"].includes(v.impact)).map(v => [v.id, v.nodes[0]?.failureSummary]));
    assert.deepEqual(violations, []);
}
try {
    await open("trading/orders?symbol=AAA");
    await favorites();
    await desk.getByRole("button", { name: "Favorite Trading / Orders", exact: true }).click();
    await desk.getByRole("button", { name: "Arrange workspace" }).click();
    await desk.getByLabel("Starting workspace").selectOption("portfolio");
    await desk.getByLabel("Move Portfolio up", { exact:true }).click();
    await desk.getByLabel("Move Orders up", { exact:true }).click();
    await desk.getByLabel("Desktop inspector in Trading").selectOption("below");
    await capture("arrange");
    await escape();
    assert.match(await rail.getByRole("link", { name: "Favorite Trading / Orders" }).getAttribute("href"), /symbol=AAA/);
    await open("");
    await page.waitForURL("**/workstation/portfolio");
    await page.getByRole("link", { name: "Inspect AAPL", exact:true }).first().click();
    const inspector = page.getByRole("dialog", { name: /AAPL details/ });
    await inspector.getByRole("button", { name: "Favorite this record" }).click();
    await escape();
    await favorites();
    await desk.getByRole("link", { name:/AAPL/ }).first().waitFor();
    await capture("favorites");
    await desk.getByRole("button", { name:"Clear recent" }).click();
    assert.equal(await desk.getByRole("link", { name:/AAPL/ }).count(), 1);
    await escape();
    await rail.getByRole("link", { name: /Today.*Daily Control Tower/ }).click();
    await page.waitForURL(url=>url.pathname.endsWith("/today") || /^\/workstation\/?$/.test(url.pathname));
    await open("trading/orders");
    assert.equal(await page.locator(".workstation-shell").getAttribute("data-inspector-layout"), "below");
    assert.match(await rail.getByRole("group", {name:"Trading pages"}).getByRole("link").first().innerText(), /Orders/);
    const layouts = async () => {
        await page.locator("summary").filter({hasText:/^Views/}).click();
        await page.getByRole("button", {name:"Saved layouts",exact:true}).click();
    };
    await layouts();
    await page.getByRole("menuitem", {name:/Save current layout/}).click();
    await page.getByLabel("Layout name").fill("Orders desk");
    await page.getByRole("button", {name:"Save layout",exact:true}).click();
    await escape();
    await escape();
    await favorites();
    await desk.getByRole("button", {name:"Arrange workspace"}).click();
    await desk.getByRole("button", {name:"Reset arrangement"}).click();
    await escape();
    assert.equal(await page.locator(".workstation-shell").getAttribute("data-inspector-layout"), null);
    await layouts();
    await page.getByRole("menuitem", {name:/Orders desk/}).click();
    await page.locator('.workstation-shell[data-inspector-layout="below"]').waitFor();
    await page.setViewportSize({width: 820,height: 768});
    await page.locator(".workstation-nav-toggle:visible").click();
    await page.getByRole("dialog", {name:"Workspace navigation"}).getByRole("button", {name:"Favorites and recent records"}).click();
    await desk.waitFor();
    await capture("narrow");
    await escape();
    assert.deepEqual(errors, []);
} finally {
    await browser.close();
}
