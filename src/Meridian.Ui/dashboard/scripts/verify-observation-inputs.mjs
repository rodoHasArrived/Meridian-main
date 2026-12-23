// Run from the dashboard against local Vite with synthetic middleware only.
import fs from "node:fs/promises";
import path from "node:path";
import { chromium } from "playwright";
import assert from "node:assert/strict";
const output = process.argv[2] ?? "artifacts/observation-inputs";
await fs.mkdir(output, { recursive: true });
const browser = await chromium.launch({
    executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH || undefined,
});
try {
    const page = await browser.newPage({
        viewport: { width: 1366, height: 768 },
        extraHTTPHeaders: { "x-meridian-scenario": "accounting.normal" },
    });
    const errors = [];
    page.on("pageerror", (e) => errors.push(e.message));
    const id = "a0000000-0000-0000-0000-000000000001",
        security = {
            securityId: id,
            displayName: "Synthetic Equity",
            status: "Active",
            classification: {
                assetClass: "Equity",
                primaryIdentifierKind: "Ticker",
                primaryIdentifierValue: "ABC",
            },
            economicDefinition: { currency: "USD" },
        };
    const utcDate = "2026-07-01",
        observedAt = utcDate + "T00:00:01Z";
    const row = {
        observedAt,
        field: "Price",
        provider1: "North",
        provider2: "South",
        value1: "0.0000",
        value2: "0.0000",
        absoluteDifference: 0.00001,
        relativeDifferencePercent: 25,
        tolerancePercent: 0.5,
        severity: "Critical",
        informational: false,
        inputs: {
            triggerProvider: "West",
            firstAt: "2026-06-30T23:59:59.1234567Z",
            secondAt: "2026-07-01T00:00:00Z",
            firstValue: "0.00003",
            secondValue: "0.00004",
            absoluteDifference: "0.00001",
            separationMilliseconds: "876.5433",
        },
    };
    const n = Number(process.argv[3] || 2);
    assert.ok(n >= 2 && n <= 250);
    const result = {
        symbol: "ABC",
        utcDate,
        eventType: "Trade",
        status: "disagreement-recorded",
        statusExplanation: "Retained differences above tolerance.",
        comparisonsPerformed: n + 1,
        alertingDisagreementCount: n,
        informationalDifferenceCount: 0,
        disagreementsReturned: n,
        providers: ["North", "South", "West"].map((provider) => ({
            provider,
            observationCount: 10,
            firstObservedAt: utcDate + "T00:00:00Z",
            lastObservedAt: observedAt,
            intervalsOverGapThreshold: 0,
        })),
        disagreements: Array.from({ length: n }, (_, i) => (i === 1 ? { ...row, inputs: null } : row)),
        method: {
            comparisonWindowSeconds: 5,
            gapThresholdSeconds: 60,
            retentionDays: 7,
            priceTolerancePercent: 0.5,
            quoteTolerancePercent: 1,
            volumeTolerancePercent: 10,
            volumeMode: "Alert",
            retention: "Cleared on restart.",
        },
        comparedAt: "2026-07-01T00:05:00Z",
    };
    await page.route("http://127.0.0.1:5173/api/**", (r) => {
        let u = r.request().url();
        return u.includes(id)
            ? r.fulfill({
                  json: u.includes("identity")
                      ? { ...security, identifiers: [{ kind: "Ticker", value: "ABC", validFrom: "2019-01-01" }] }
                      : security,
              })
            : u.includes("quality/source-agreement")
              ? r.fulfill({ json: result })
              : r.continue();
    });
    await page.goto(
        "http://127.0.0.1:5173/workstation/records/instrument/" + id + "?tab=sources&sourceDate=" + utcDate,
    );
    const table = page.getByRole("table", { name: "Differences recorded between providers" });
    await table.waitFor();
    await page.evaluate(() => document.fonts.ready);
    await table.evaluate((t) => t.scrollIntoView({ block: "center" }));
    await page.screenshot({ path: path.join(output, "table.png") });
    const filter = page.getByRole("combobox", { name: "Observation inputs" });
    const inspect = page.getByRole("button", { name: /Inspect 876/ }).first();
    const region = page.getByRole("region", { name: "Observation inputs" });
    for (const width of [1366, 1024, 800]) {
        await page.setViewportSize({ width, height: 768 });
        const start = Date.now();
        await filter.selectOption("third");
        await page.getByText(n - 1 + " of " + n + " returned", { exact: false }).waitFor();
        console.log(width, "filter to count ms", Date.now() - start);
        await inspect.press("Enter");
        await region.waitFor();
        assert.ok((await region.innerText()).includes("0.00003"));
        assert.ok(await region.getByRole("heading").evaluate((el) => document.activeElement === el));
        await region.evaluate((t) => t.scrollIntoView({ block: "center" }));
        assert.equal(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth), 0);
        assert.equal(await region.evaluate((el) => el.scrollWidth - el.clientWidth), 0);
        assert.match(await region.innerText(), /Verify ticker identity/);
        await page.screenshot({ path: path.join(output, "inputs" + width + ".png") });
        if (width === 1366) {
            await page.addScriptTag({ path: "node_modules/axe-core/axe.min.js" });
            assert.deepEqual(
                [],
                await page.evaluate(async () =>
                    (await window.axe.run("[data-source-agreement-status]")).violations.map((v) => [
                        v.id,
                        v.nodes[0].target,
                        v.nodes[0].failureSummary,
                    ]),
                ),
            );
        }
        await page.getByRole("button", { name: "Back to difference" }).press("Enter");
        await region.waitFor({ state: "hidden" });
        assert.ok(await inspect.evaluate((el) => document.activeElement === el));
        await page.getByRole("button", { name: "Clear filters" }).click();
    }
    await filter.selectOption("third");
    await page.getByLabel("Differences recorded between providers more table actions").click();
    const download = page.waitForEvent("download");
    await page.getByRole("button", { name: "Export recorded differences", exact: true }).click();
    const csv = await fs.readFile(await (await download).path(), "utf8");
    assert.match(csv, /North 0\.00003 at 2026-06-30T23:59:59\.1234567Z/);
    assert.match(csv, /876\.5433 ms · triggered by West/);
    assert.doesNotMatch(csv, /\(rounded\)/);
    assert.deepEqual(errors, []);
    console.log(n, "rows, keyboard, layout, scoped axe and filtered CSV passed");
} finally {
    await browser.close();
}
