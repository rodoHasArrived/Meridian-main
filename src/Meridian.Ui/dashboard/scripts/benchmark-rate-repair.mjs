// Run from dashboard after SecurityRateRepairPickerTests has exported the two response bodies.
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { chromium } from "playwright";
import { createServer } from "vite";

const [directory, baseline] = process.argv.slice(2);
assert(directory && baseline, "Supply the fixture output directory and baseline Git revision");
const api = "/api/security-master/rate-repairs";
const browser = await chromium.launch({ executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH });
const samples = { full: [], summary: [] };
let labels;
try {
  for (const mode of ["full", "summary"]) {
    const body = readFileSync(resolve(directory, mode + ".json"));
    const server = await createServer({
      configFile: false, optimizeDeps: { entries: ["src/screens/security-master-rate-repair-queue.tsx"], include: ["react-dom/client"] }, resolve: { alias: { "@": resolve("src") } },
      server: { host: "127.0.0.1", hmr: false },
      plugins: [{
        name: "retained-picker",
        load(id) {
          if (mode === "full" && /\/(security-master-rate-repair-queue\.tsx|security-rate-repair\.api\.ts)$/.test(id)) {
            return execFileSync("git", ["show", baseline + ":src/Meridian.Ui/dashboard" + id.slice(process.cwd().length)], { encoding: "utf8" });
          }
        },
        configureServer(vite) {
          vite.middlewares.use(async (req, res, next) => {
            if (req.url === "/picker") {
              res.setHeader("Content-Type", "text/html");
              res.end(await vite.transformIndexHtml("/index.html", `<div id="root"></div><script type="module">
                import { createElement as h } from 'react';
                import { createRoot } from 'react-dom/client';
                import { MemoryRouter } from 'react-router-dom';
                import { SecurityRateRepairQueueRegion } from '/src/screens/security-master-rate-repair-queue.tsx';
                let root;
                window.unmount = () => root?.unmount();
                window.mount = () => {
                  root = createRoot(document.querySelector('#root'));
                  root.render(h(MemoryRouter, {initialEntries: ['/?rateRepair=queue']}, h(SecurityRateRepairQueueRegion)));
                };
              </script>`));
            } else if (req.url.startsWith(api)) {
              res.setHeader("Cache-Control", "no-store");
              res.setHeader("Content-Type", "application/json");
              if (req.url.startsWith(api + "/candidates?")) {
                res.end(JSON.stringify({ skip: 0, pageSize: 200, scannedCount: 0, isComplete: true,
                  asOfUtc: "2026-10-01T00:00:00Z", scopeLabel: "Synthetic", nextSkip: null, actions: [], issues: [], candidates: [] }));
              } else if (req.url === api + (mode === "summary" ? "?summary=true" : "")) res.end(body);
              else res.writeHead(404).end();
            } else next();
          });
        }
      }]
    });
    try {
      await server.listen();
      const page = await browser.newPage();
      const requests = [];
      page.on("request", request => { if (request.url().includes(api)) requests.push(request.url()); });
      page.on("pageerror", error => console.error(error));
      await page.goto(server.resolvedUrls.local[0] + "picker");
      await page.waitForFunction(() => window.mount);
      for (let run = 0; run < 8; run++) {
        requests.length = 0;
        const result = await page.evaluate(() => new Promise((done, reject) => {
          window.unmount();
          performance.clearResourceTimings();
          const start = performance.now();
          const observer = new MutationObserver(() => {
            const select = document.querySelector("select");
            if (select && !select.disabled && select.options.length === 51) {
              clearTimeout(timeout);
              observer.disconnect();
              const ms = performance.now() - start;
              const bytes = performance.getEntriesByType("resource").filter(e => e.initiatorType === "fetch")
                .reduce((sum, e) => sum + e.transferSize, 0);
              done({ ms, bytes, labels: Array.from(select.options, o => o.text) });
            }
          });
          observer.observe(document.body, { subtree: true, childList: true, attributes: true });
          const timeout = setTimeout(() => reject(Error(document.body.innerText.slice(0, 500))), 10000);
          window.mount();
        }));
        assert.equal(requests.length, 2);
        labels ??= result.labels;
        assert.deepEqual(result.labels, labels);
        if (run) samples[mode].push(result);
        console.log(JSON.stringify({ mode, run, ms: result.ms, bytes: result.bytes, requests: requests.length }));
      }
      await page.close();
    } finally { await server.close(); }
  }
} finally { await browser.close(); }

function median(values) {
  const sorted = [...values].sort((a, b) => a - b);
  const mid = Math.floor(sorted.length / 2);
  return (sorted[mid] + sorted[sorted.length - mid - 1]) / 2;
}

const apiRuns = readFileSync(resolve(directory, "runs.jsonl"), "utf8").trim().split("\n").map(line => JSON.parse(line));
const metrics = ["full", "summary"].map(mode => ({
  mode,
  payload: JSON.parse(readFileSync(resolve(directory, mode + "-query.json"), "utf8")).payload,
  apiMs: median(apiRuns.filter(row => row.name === mode && row.run).map(row => row.elapsed)),
  browserMs: median(samples[mode].map(row => row.ms)),
  bytes: median(samples[mode].map(row => row.bytes))
}));
console.log(JSON.stringify(metrics));
const [full, summary] = metrics;
assert(summary.payload * 2 <= full.payload && summary.bytes > 0 && summary.bytes * 2 <= full.bytes);
assert(summary.apiMs < full.apiMs && summary.browserMs < full.browserMs);
