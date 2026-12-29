// Run against the dashboard Vite development server. All API reads use the
// deterministic scenario middleware, including navigations and fresh contexts.
import assert from "node:assert/strict";
import fs from "node:fs/promises";
import path from "node:path";
import { chromium } from "playwright";
import { measureShellGeometry, SHELL_STANDARD_ROUTES } from "./shell-geometry.mjs";

const base = `http://127.0.0.1:${Number(process.env.PORT ?? 5173)}/workstation/`;
const output = process.argv[2] ?? "artifacts/phase-one";
await fs.mkdir(output, { recursive: true });
const browser = await chromium.launch({
    executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH || undefined
});
const options = {
    viewport: { width: 1366, height: 768 },
    extraHTTPHeaders: { "x-meridian-scenario": "accounting.normal" },
    permissions: ["clipboard-read", "clipboard-write"]
};
const page = await browser.newPage(options);
page.setDefaultTimeout(12000);

const errors = [];
page.on("pageerror", (error) => errors.push(error.message));
const rail = page.locator(".workstation-rail-desktop");
const heading = page.locator("h1:visible");
async function open(route) {
    console.log("Checking", route || "Home");
    await page.goto(base + route);
    // The legacy readiness bookmark now opens the retained console in Diagnostics.
    if (route === "trading/readiness") await page.waitForURL("**/settings/diagnostics");
    if (page.viewportSize().width > 980) await rail.locator("[aria-current]").first().waitFor();
    const geometry = await measureShell(page);
    assert.equal(await heading.count(), 1);
    const task = await heading.innerText();
    assert.ok(task && !task.includes("Route not found"), task);
    assert.ok((await page.title()).includes("Meridian"));
    assert.equal(geometry.overflow + geometry.clipped + geometry.overlaps, 0, JSON.stringify(geometry));
    return geometry;
}
async function matrix() {
    const roots = SHELL_STANDARD_ROUTES.map(item => item.path.slice(1)).filter(route => !route.includes("/"));
    const tasks = [
        "trading/orders",
        "trading/positions",
        "trading/readiness",
        "portfolio/asset-detail",
        "portfolio/brokerage-sync",
        "portfolio/cash-ladder",
        "accounting/ledger",
        "accounting/ledger?view=trial-balance",
        "accounting/reconciliation",
        "accounting/approvals",
        "reporting/library",
        "reporting/run",
        "strategy/promotions",
        "strategy/lab",
        "data/providers",
        "data/operations",
        "data/assurance",
        "settings/providers",
        "settings/diagnostics"
    ];
    const results = [];
    for (const [width, height] of [
        [1366, 768],
        [1440, 900],
        [1920, 1080],
        [1280, 720],
        [1100, 720],
        [981, 720],
        [980, 720],
        [1599, 900],
        [1600, 900],
        [1093, 614],
        [911, 512],
        [683, 384]
    ]) {
        await page.setViewportSize({ width, height });
        const routes =
            width === 1366
                ? [...roots, ...tasks]
                : [1440, 1920].includes(width)
                  ? roots
                  : ["accounting/reconciliation"];
        for (const route of routes) {
            const metrics = await open(route);
            results.push({ width, height, route, ...metrics });
            await fs.writeFile(path.join(output, "geometry.json"), JSON.stringify(results, null, 2));
            if (width === 1366) assert.ok(metrics.top <= 180 && metrics.available >= 560, JSON.stringify(metrics));
            if (width > 980) {
                assert.equal(await rail.locator("[aria-current]").count(), 1);
                assert.ok(
                    metrics.active >= metrics.masthead + metrics.notice && metrics.active < height - 28,
                    JSON.stringify(metrics)
                );
            }
            await page.screenshot({
                path: path.join(output, width + "-" + (route.replace(/[/?=]/g, "_") || "home") + ".png")
            });
        }
    }
}
async function measureShell(page) {
    await page.locator('main[aria-busy="false"] .workbench-scroll').waitFor();
    await page.waitForFunction(
        () =>
            !document
                .querySelector(".workbench-scroll")
                ?.innerText.includes("Preparing the workstation route.")
    );
    await page.evaluate(() => document.fonts.ready.then(() => undefined));
    const shared = await page.evaluate(measureShellGeometry);
    return page.evaluate(async shared => {

        await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        const box = (selector) => document.querySelector(selector)?.getBoundingClientRect();
        const height = (selector) => box(selector)?.height ?? 0;
        const scroll = document.querySelector(".workbench-scroll");
        const top = scroll.getBoundingClientRect().top + parseFloat(getComputedStyle(scroll).paddingTop);
        const controls = Array.from(
            document.querySelectorAll(".workstation-masthead, .workbench > header")
        ).flatMap((area) =>
            [...area.querySelectorAll("a, button, summary")]
                .filter((el) => el.checkVisibility())
                .map((el) => el.getBoundingClientRect())
                .filter((b) => b.width && b.height)
        );
        return {
            masthead: shared.mastheadHeight,
            title: height(".workstation-header-title"),
            scope: height(".workstation-header-scope"),
            notice: height(".workstation-provenance"),
            warnings:
                box(".workstation-shell").top -
                height(".workstation-masthead") -
                height(".workstation-provenance") +
                height(".workbench > header > [role=alert]"),
            top,
            available: scroll.getBoundingClientRect().bottom - top,
            firstAction:
                [...scroll.querySelectorAll("table, form, input, button")]
                    .find((el) => el.checkVisibility())
                    ?.getBoundingClientRect().top ?? null,
            overflow: shared.documentOverflowX,
            clipped: controls.filter((b) => b.left < 0 || b.right > innerWidth).length,
            overlaps: controls.filter((b, i) =>
                controls
                    .slice(i + 1)
                    .some((a) => a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top)
            ).length,
            active: box(".workstation-rail-desktop [aria-current]")?.top ?? null
        };
    }, shared);
}


try {
    await matrix();
    await page.setViewportSize(options.viewport);
    await open("portfolio?symbol=AAPL&scopeMode=complete");
    await page.keyboard.press("Tab");
    await page.locator(".skip-link:focus").waitFor();
    await page.keyboard.press("Enter");
    await page.locator("#workbench-content:focus").waitFor();
    await page.locator('summary[aria-label="More actions"]').click();
    await page.getByRole("button", { name: "Copy link to this view" }).click();
    const link = await page.evaluate(() => navigator.clipboard.readText());
    assert.equal(new URL(link).searchParams.get("scopeMode"), "complete");
    const recipient = await browser.newPage(options);
    recipient.on("pageerror", (error) => errors.push(error.message));
    const key = "meridian.workstation.operatingContext.v1";
    const preference = JSON.stringify({ symbol: "IBM", fundAccountId: "other-account" });
    await recipient.addInitScript(([key, value]) => localStorage.setItem(key, value), [key, preference]);
    await recipient.goto(link);
    await measureShell(recipient);
    assert.equal(new URL(recipient.url()).searchParams.get("fundAccountId"), null);
    assert.equal(await recipient.evaluate(key => localStorage.getItem(key), key), preference);
    assert.match(await recipient.locator(".workstation-header-scope").innerText(), /AAPL/);
    const trading = recipient.locator(".workstation-rail-desktop").getByRole("link", { name: /^Open Trading workspace/ });
    await trading.click();
    await recipient.waitForURL(url => url.pathname.endsWith("/trading"));
    await measureShell(recipient);
    const target = new URL(recipient.url());
    assert.equal(target.searchParams.get("scopeMode"), "complete");
    assert.equal(target.searchParams.get("symbol"), "AAPL");
    assert.equal(target.searchParams.get("fundAccountId"), null);
    assert.equal(await recipient.evaluate(key => localStorage.getItem(key), key), preference);
    await recipient.goto(base + "portfolio?scopeMode=complete&symbol=AAPL&fundAccountId=A&asOf=2026-11-30");
    await measureShell(recipient);
    for (const destination of ["Data", "Settings", "Trading"]) {
        await recipient.locator(".workstation-rail-desktop").getByRole("link", {
            name: new RegExp("^Open " + destination + " workspace")
        }).click();
        await recipient.waitForURL(url => url.pathname.endsWith("/" + destination.toLowerCase()));
        await measureShell(recipient);
        const params = new URL(recipient.url()).searchParams;
        assert.equal(params.get("scopeMode"), "complete");
        assert.equal(params.get("symbol"), "AAPL");
        assert.equal(params.get("fundAccountId"), "A");
        assert.equal(params.get("asOf"), "2026-11-30");
    }
    assert.equal(await recipient.evaluate(key => localStorage.getItem(key), key), preference);
    await recipient.goto(base + "trading/positions?scopeMode=complete&symbol=AAPL");
    await measureShell(recipient);
    await recipient.getByRole("link", { name: "Compare with Portfolio holdings" }).click();
    await recipient.waitForURL(url => url.pathname.endsWith("/portfolio") && url.searchParams.has("scopeMode"));
    await measureShell(recipient);
    const comparison = new URL(recipient.url());
    assert.equal(comparison.hash, "#compare-sources");
    assert.equal(comparison.searchParams.get("symbol"), "AAPL");
    assert.equal(comparison.searchParams.get("fundAccountId"), null);
    assert.equal(await recipient.evaluate(key => localStorage.getItem(key), key), preference);
    await recipient.close();
    assert.deepEqual(errors, []);
} finally {
    await browser.close();
}
