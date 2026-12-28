// First-session check against a real host: seeds a demo in a temporary data root, serves it,
// finishes setup in a browser, opens all seven workspaces inside a minute, starts an investigation
// and reloads the page.
// Fails on a blank workspace, any 429, any read refused with 401, or an empty Portfolio.
//
//   node scripts/verify-demo-session.mjs --host <path to Meridian.dll> [--port 8124] [--output <dir>]
//   node scripts/verify-demo-session.mjs --base http://127.0.0.1:8123   (a demo that is already running)
//
// The host it starts gets no provider credentials and no way out to the network.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import fs from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { parseArgs } from "node:util";
import { chromium } from "playwright";

const WORKSPACES = ["trading", "portfolio", "accounting", "reporting", "strategy", "data", "settings"];
const BLANK_PAGE = /Workspace data unavailable|sign-in is required|Activation status unavailable|Too many requests/i;
/** Lets a screen start its own reads after its heading appears, so they count in this visit. */
const SETTLE_MS = 1_500;
/** The holdings the demo seeds (DemoTenantBlueprint). */
const SAMPLE_SYMBOLS = ["SPY", "MSFT", "AAPL", "TLT"];

const { values: args } = parseArgs({
    options: { host: { type: "string" }, base: { type: "string" }, port: { type: "string", default: "8124" }, output: { type: "string" } }
});
assert.ok(args.host || args.base, "Give --host <Meridian.dll> or --base <url>.");
if (args.output) await fs.mkdir(args.output, { recursive: true });

const browser = await chromium.launch({ executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH || undefined });
let demo = null;
let base = args.base;
try {
    if (args.host) {
        demo = await startDemo(path.resolve(args.host), Number(args.port));
        base = demo.base;
    }
    await verify(await browser.newPage({ viewport: { width: 1440, height: 900 } }));
} catch (error) {
    if (demo) console.error(demo.log().split("\n").slice(-60).join("\n"));
    throw error;
} finally {
    await browser.close();
    await demo?.stop();
}

async function verify(page) {
    page.setDefaultTimeout(20_000);
    const reads = [];
    const pageErrors = [];
    page.on("response", (response) => {
        const url = new URL(response.url());
        if (url.pathname.startsWith("/api/")) {
            reads.push({ at: Date.now(), status: response.status(), call: `${response.request().method()} ${url.pathname}` });
        }
    });
    page.on("pageerror", (error) => pageErrors.push(error.message));

    await page.goto(`${base}/workstation/`);
    await page.getByRole("button", { name: /Explore with sample data/ }).click();
    for (const step of ["Continue", "Continue"]) await page.getByRole("button", { name: step }).click();
    await page.getByRole("button", { name: "Create workspace" }).click();
    await page.getByText("Your sample workspace", { exact: true }).waitFor();
    await capture(page, "setup-finished");

    // Leave setup the way an operator does, then use the navigation, so the app is never reloaded.
    await page.getByRole("button", { name: /Explore the Portfolio desk/ }).click();
    const started = Date.now();
    for (const workspace of WORKSPACES) {
        const from = reads.length;
        await openWorkspace(page, workspace);
        await expectContent(page, workspace);
        console.log(`${workspace}: ${reads.length - from} API calls`);
        if (workspace === "portfolio") await expectSampleHoldings(page);
        await capture(page, workspace);
        if (workspace === "trading") {
            // The overview can load even if the host's brokerage notes break the Risk page.
            // Check that the operator can reach the control without activating it.
            await openWorkspace(page, "trading/risk");
            const halt = page.getByRole("button", { name: /open the execution circuit breaker to halt submission/i });
            await halt.waitFor();
            assert.ok(await halt.isEnabled(), "The demo kill switch is disabled.");
            await halt.scrollIntoViewIfNeeded();
            await capture(page, "trading-risk");
        }
    }
    await startInvestigation(page);
    const elapsed = Date.now() - started;
    assert.ok(elapsed < 60_000, `Visiting seven workspaces took ${elapsed} ms; the request budget is per minute.`);

    const beforeReload = reads.length;
    await page.reload();
    await expectContent(page, "settings");
    console.log(`reload: ${reads.length - beforeReload} API calls`);
    await capture(page, "reloaded");

    // Saving personal state needs a sign-in by design, so only refused reads count as failures.
    const refused = reads.filter(({ status, call }) => status === 429 || (status === 401 && call.startsWith("GET ")));
    const minute = reads.filter(({ at }) => at >= started).length;
    console.log(`${WORKSPACES.length} workspaces and a reload: ${minute} API calls in ${Math.round((Date.now() - started) / 1000)} s; refused: ${refused.length}`);
    if (args.output) await fs.writeFile(path.join(args.output, "api-calls.json"), JSON.stringify(reads, null, 1));
    const failures = [...new Set(reads.filter(({ status }) => status >= 400).map(({ status, call }) => `${status} ${call}`))];
    if (failures.length) console.log(`Answers of 400 and above:\n  ${failures.join("\n  ")}`);
    assert.deepEqual([...new Set(refused.map(({ status, call }) => `${status} ${call}`))], [], "The demo operator was refused a read.");
    assert.deepEqual(pageErrors, [], "The page raised an error.");
}

async function openWorkspace(page, workspace) {
    await page.locator(`.workstation-rail-desktop a[href="/workstation/${workspace}"]`).first().click();
    await page.waitForURL(new RegExp(`/workstation/${workspace}(?:[/?#]|$)`));
}

async function expectContent(page, workspace) {
    // The address changes before the screen does, so wait for the screen's own heading.
    await page.getByRole("heading", { level: 1, name: new RegExp(`^${workspace}$`, "i") }).waitFor();
    await page.waitForLoadState("networkidle");
    await page.waitForTimeout(SETTLE_MS);
    // A slow machine may still be drawing. What the screen says after the wait is what counts.
    const deadline = Date.now() + 15_000;
    let problem;
    do {
        problem = await contentProblem(page);
        if (!problem) return;
        await page.waitForTimeout(250);
    } while (Date.now() < deadline);
    assert.fail(`${workspace} ${problem}`);
}

async function contentProblem(page) {
    const main = page.locator("main").last();
    const text = await main.innerText();
    if (BLANK_PAGE.test(text)) return `shows no data:\n${text.slice(0, 600)}`;
    if (await page.locator("main[aria-busy=true], main [role=status][aria-busy=true]").count()) return `never finished loading:\n${text.slice(0, 600)}`;
    if (text.trim().length < 200 || text.includes("Preparing the workstation route")) return `is nearly empty:\n${text}`;
    return null;
}

async function expectSampleHoldings(page) {
    const text = await page.locator("main").last().innerText();
    for (const symbol of SAMPLE_SYMBOLS) assert.ok(text.includes(symbol), `Portfolio does not show the sample holding ${symbol}.`);
    assert.ok(!text.includes("Currency unavailable"), "Portfolio shows sample amounts without their currency.");
    assert.match(await page.locator("body").innerText(), /seeded|sample/i, "Portfolio does not say that its figures are samples.");
}

/** No one is signed in, so an investigation has to be kept, and stay listed, in this browser. */
async function startInvestigation(page) {
    await page.keyboard.press("Control+k");
    await page.getByText("Open investigations", { exact: true }).click();
    const dialog = page.getByRole("dialog", { name: "Investigations" });
    await dialog.getByText(/Saved in this browser for you only, because no one is signed in/).waitFor();
    await dialog.getByLabel("Question").fill("Why is this break open?");
    await dialog.getByRole("button", { name: "Start", exact: true }).click();
    await dialog.getByText(/^Started, with/).waitFor();
    await dialog.getByText("Why is this break open?").first().waitFor();
    await capture(page, "investigation");
    await page.keyboard.press("Escape");
    await dialog.waitFor({ state: "hidden" });
}

async function capture(page, name) {
    if (!args.output) return;
    // A picture is evidence, not a check: a busy machine may be too slow to take one.
    await page.screenshot({ path: path.join(args.output, `${name}.png`) })
        .catch((error) => console.log(`No picture of ${name}: ${error.message.split("\n")[0]}`));
}

async function startDemo(assembly, port) {
    const root = await fs.mkdtemp(path.join(os.tmpdir(), "meridian-demo-session-"));
    const config = path.join(root, "appsettings.json");
    await fs.writeFile(config, JSON.stringify({ dataRoot: path.join(root, "data") }));
    // Only what a process needs to run: no provider keys, database, proxy or inherited Meridian settings.
    const kept = ["PATH", "HOME", "TMPDIR", "TEMP", "TMP", "SystemRoot", "LANG", "DOTNET_ROOT", "DOTNET_CLI_HOME"];
    const env = Object.fromEntries(kept.filter((name) => process.env[name]).map((name) => [name, process.env[name]]));
    Object.assign(env, { HTTP_PROXY: "http://127.0.0.1:9", HTTPS_PROXY: "http://127.0.0.1:9", NO_PROXY: "localhost,127.0.0.1" });
    const child = spawn("dotnet", [assembly, "--seed-demo", "--http-port", String(port), "--config", config], { cwd: root, env });
    let output = "";
    for (const stream of [child.stdout, child.stderr]) stream.on("data", (chunk) => { output += chunk; });
    const exited = new Promise((resolve) => child.once("exit", resolve));
    const stop = async () => {
        child.kill("SIGTERM");
        const timer = setTimeout(() => child.kill("SIGKILL"), 15_000);
        await exited;
        clearTimeout(timer);
        await fs.rm(root, { recursive: true, force: true });
    };
    const base = `http://localhost:${port}`;
    const deadline = Date.now() + 180_000;
    while (Date.now() < deadline) {
        if (child.exitCode !== null) break;
        const answered = await fetch(`${base}/workstation/`).then((response) => response.ok, () => false);
        if (answered) return { base, stop, log: () => output };
        await new Promise((resolve) => setTimeout(resolve, 500));
    }
    await stop();
    throw new Error(`The demo host did not serve the workstation.\n${output}`);
}
