#!/usr/bin/env node
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import path from "node:path";
import { parseArgs } from "node:util";
import { fileURLToPath, pathToFileURL } from "node:url";
import { createScreenshotApiResolver } from "../web-screenshot-scenarios.mjs";

const repo = fileURLToPath(new URL("../../../", import.meta.url));
const dashboard = path.join(repo, "src/Meridian.Ui/dashboard");

const require = createRequire(path.join(dashboard, "package.json"));
const { chromium } = require("playwright");
const { createServer } = await import(pathToFileURL(require.resolve("vite")));
const routes = JSON.parse(await readFile(new URL("../web-screenshot-fixtures.json", import.meta.url), "utf8")).routes;
const axe = await readFile(require.resolve("axe-core/axe.min.js"), "utf8");
const suites = { financial: [1, 2, 3, 4], scope: [5, 6, 7, 16], trading: [8, 9, 10], operations: [11, 12, 13, 14, 15] };
const { values } = parseArgs({ options: {
  suite: { type: "string" }, viewport: { type: "string", default: "1366x768" },
  output: { type: "string", default: path.join(repo, "artifacts/phase0-browser") },
  channel: { type: "string" }, zoom: { type: "string", default: "100" },
  bundle: { type: "string", default: path.resolve(dashboard, "../wwwroot/workstation") }
} });
const bundle = path.resolve(values.bundle);
const zoom = Number(values.zoom);
assert.ok([100, 125, 150, 200].includes(zoom), "Expected --zoom 100, 125, 150 or 200");
const selected = values.suite ? [values.suite] : Object.keys(suites);
for (const name of selected) assert.ok(Object.hasOwn(suites, name), "Unknown suite " + name);
assert.match(values.viewport, /^\d{3,4}x\d{3,4}$/);
const [width, height] = values.viewport.split("x").map(Number);
const viewport = { width, height };
const origin = "http://127.0.0.1:5174";
const base = origin + "/workstation";
const hash = createHash("sha256").update(await readFile(path.join(bundle, "index.html"))).digest("hex");
const server = await createServer({
  root: dashboard, configFile: false, appType: "custom",
  server: { middlewareMode: true, hmr: false, ws: false },
  optimizeDeps: { noDiscovery: true, include: [] }, resolve: { alias: { "@": path.join(dashboard, "src") } }
});
const loadModule = name => server.ssrLoadModule(name);
try {
  const scenarios = await loadModule("/src/scenarios/index.ts");
  for (const name of selected) {
    const profile = await mkdtemp(path.join(tmpdir(), "meridian-phase0-"));
    let context;
    try {
      await mkdir(path.join(profile, "Default"));
      // Chromium stores native page zoom as a base-1.2 logarithm. Verify it after navigation.
      await writeFile(path.join(profile, "Default", "Preferences"), JSON.stringify({
        partition: { default_zoom_level: { x: Math.log(zoom / 100) / Math.log(1.2) } }
      }));
      context = await chromium.launchPersistentContext(profile, {
        ...(values.channel ? { channel: values.channel } : { executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH }),
        viewport, serviceWorkers: "block", timezoneId: "UTC", locale: "en-US"
      });
      await exercise(name, scenarios, context);
    } finally {
      await context?.close();
      await rm(profile, { recursive: true, force: true, maxRetries: 3 });
    }
  }
} finally {
  await server.close();
}

async function exercise(name, scenarios, context) {
  const output = path.join(values.output, values.viewport + (zoom === 100 ? "" : "-" + zoom), name);
  await mkdir(output, { recursive: true });
  const page = context.pages()[0] ?? await context.newPage();
  const cdp = await context.newCDPSession(page);
  page.setDefaultTimeout(35000);
  const requests = [], checks = [], audits = [], captures = [], errors = [], messages = [];
  const report = { name, hash, viewport, zoom, channel: values.channel ?? "chromium", browser: context.browser()?.version(), checks, captures, audits, requests, errors, messages };
  const save = (file, value) => writeFile(path.join(output, file), JSON.stringify(value, null, 2) + "\n");
  const resolvers = [];
  function scenario(scenarioId) {
    const resolver = createScreenshotApiResolver(scenarios, routes, { scenarioId, strict: true });
    resolvers.push(resolver);
    return resolver.scenario;
  }
  scenario();
  const resolve = (url, method = "GET") => resolvers.at(-1).resolve(String(url), method);
  let override;
  const intercept = handler => { override = handler; };
  page.on("pageerror", error => errors.push(error.message));
  page.on("console", entry => {
    if (["error", "warning"].includes(entry.type())) messages.push({ text: entry.text(), url: entry.location().url });
  });
  await page.routeWebSocket("**/*", socket => {
    if (new URL(socket.url()).host !== new URL(origin).host) errors.push("Unexpected socket " + socket.url());
    socket.close();
  });
  // No network passthrough. Even a typo in a mutation path cannot reach a real service.
  await page.route("**/*", async route => {
    const request = route.request(), method = request.method(), url = new URL(request.url());
    try {
      assert.equal(url.origin, origin, "Blocked external request " + url.href);
      if (url.pathname.startsWith("/workstation/") && method === "GET") {
        const file = request.isNavigationRequest() ? "index.html" : decodeURIComponent(url.pathname.slice("/workstation/".length));
        const asset = path.resolve(bundle, file);
        assert.ok(asset.startsWith(bundle + path.sep), "Invalid asset path");
        await route.fulfill({ path: asset });
        return;
      }
      assert.ok(url.pathname.startsWith("/api/"), "Unexpected request " + url.href);
      const raw = request.postData();
      const entry = { method, url: url.pathname + url.search, body: raw ? JSON.parse(raw) : null, raw,
        revision: request.headers()["x-meridian-preview-revision"] };
      requests.push(entry);
      let response = await override?.({ ...entry, url, path: url.pathname });
      if (!response) {
        assert.equal(method, "GET", "Unexpected write " + entry.url);
        response = resolve(url);
      }
      entry.status = response.status;
      if (response.delayMs) await new Promise(done => setTimeout(done, response.delayMs));
      await route.fulfill({ status: response.status, headers: { "x-meridian-scenario": name, ...response.headers },
        ...(response.status === 204 ? {} : { json: response.body }) });
    } catch (error) {
      errors.push(method + " " + url.pathname + " " + error.message);
      await route.abort().catch(() => {});
    }
  });
  async function capture(id) {
    const measured = await page.evaluate(() => ({
      width: innerWidth, height: innerHeight, dpr: devicePixelRatio, scale: visualViewport.scale
    }));
    assert.equal(measured.scale, 1);
    assert.ok(Math.abs(measured.dpr * 100 - zoom) < 0.01, "Requested browser zoom was not applied");
    assert.ok(Math.abs(measured.width - width * 100 / zoom) <= 1 && Math.abs(measured.height - height * 100 / zoom) <= 1);
    report.measured = measured;
    captures.push(id);
    // Browser zoom changes the CSS viewport. Capture its physical surface without clipping.
    await page.evaluate(async () => {
      await document.fonts.ready;
      await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
    });
    const { data } = await cdp.send("Page.captureScreenshot", { fromSurface: true, captureBeyondViewport: false });
    const pixels = Buffer.from(data, "base64");
    await writeFile(path.join(output, id + ".png"), pixels);
    assert.equal(pixels.readUInt32BE(16), width);
    assert.equal(pixels.readUInt32BE(20), height);
    await writeFile(path.join(output, id + ".aria.txt"), await page.locator("body").ariaSnapshot());
  }
  async function audit(selector, id) {
    if (!await page.evaluate(() => Boolean(window.axe))) await page.evaluate(axe);
    const target = typeof selector === "string" ? page.locator(selector).first() : selector;
    await target.waitFor();
    const result = await target.evaluate(async el => {
      const { passes, violations, incomplete } = await window.axe.run(el);
      return { passes: passes.map(rule => rule.id), violations, incomplete: incomplete.map(rule => rule.id) };
    });
    await save(id + ".audit.json", result);
    audits.push({ id, passes: result.passes.length, violations: result.violations.map(({ id }) => id) });
    assert.ok(result.passes.length);
    if (result.violations.length) errors.push(id + " accessibility violations " + audits.at(-1).violations.join(", "));
  }
  function check(id, description) {
    checks.push({ id, description });
    console.log("PASS", values.viewport, "E2E-" + String(id).padStart(2, "0"), description);
  }
  try {
    const { run } = await import("./" + name + ".mjs");
    await run({ page, base, routes, loadModule, intercept, requests, check, capture, audit, resolve, scenario, repo });
    for (const resolver of resolvers) resolver.assertNoUnexpectedRequests();
    assert.deepEqual(checks.map(item => item.id).sort((a, b) => a - b), suites[name]);
    for (const id of suites[name]) {
      const prefix = String(id).padStart(2, "0") + "-";
      assert.ok(captures.some(label => label.startsWith(prefix)), "Missing screenshot for " + id);
      assert.ok(audits.some(result => result.id.startsWith(prefix)), "Missing audit for " + id);
    }
    for (const message of messages) {
      const expected = requests.some(req => req.status >= 400 && origin + req.url === message.url
        && message.text.includes(String(req.status)) && message.text.startsWith("Failed to load resource"));
      if (!expected) errors.push(message.text);
    }
    assert.deepEqual(errors, []);
    report.passed = true;
  } catch (error) {
    errors.push(error.stack);
    await capture("failure").catch(() => {});
    console.error(errors.slice(0, 5));
    throw error;
  } finally {
    await page.close();
    await save("report.json", report);
  }
}
