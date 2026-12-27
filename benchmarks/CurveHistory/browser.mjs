import { execFileSync } from "node:child_process";
import { createRequire } from "node:module";
import { resolve } from "node:path";
import assert from "node:assert/strict";

const root = resolve("../../src/Meridian.Ui/dashboard");
const require = createRequire(root + "/package.json");
const { build } = require("vite");
const { chromium } = require("playwright");
const component = "src/components/meridian/security-curve-workbench.tsx";
const baseline = execFileSync("git", ["show", "a1a17734d104da380258f26be92e99615d680d60:src/Meridian.Ui/dashboard/" + component], { encoding: "utf8" });
await build({
  root, configFile: false, logLevel: "error", publicDir: false,
  resolve: { alias: { "@": root + "/src" } },
  plugins: [{
    name: "curve-benchmark",
    resolveId(id) {
      if (id === "bench.jsx" || id === "original.tsx") return root + "/" + id;
    },
    load(id) {
      if (id === root + "/original.tsx") return baseline;
      if (id === root + "/bench.jsx") return `
        import {createRoot} from "react-dom/client";
        import {SecurityCurveWorkbench as Original} from "original.tsx";
        import {SecurityCurveWorkbench as Candidate} from "./${component}";
        const Workbench = location.search === "?full" ? Original : Candidate;
        createRoot(document.body).render(<Workbench/>);`;
    }
  }],
  build: {
    write: true, outDir: resolve("obj"), emptyOutDir: false,
    rollupOptions: { input: "bench.jsx", output: { entryFileNames: "bench.js", codeSplitting: false } }
  }
});
const browser = await chromium.launch({ executablePath: process.env.CHROMIUM });
const base = "http://127.0.0.1:5319";
const session = { "X-Bench-Session": process.env.CURVE_SESSION };
try {
  console.log("Chromium", browser.version(), "latency", process.env.LATENCY ?? 0);
  const api = base + "/api/security-master/curves";
  const [fixture] = await (await fetch(api, { headers: session })).json();
  const path = api + "/" + fixture.curveId + "/versions";
  for (const suffix of ["", "?headersOnly=true", "/199"]) {
    const denied = await fetch(path + suffix, { headers: { "X-Bench-Session": "different-session" } });
    assert.equal(denied.status, 403);
    assert.equal(await denied.text(), "");
  }
  for (const size of [30, 365, 3650]) {
    let reference;
    for (let round = 0; round <= 5; round++) {
      for (const mode of round % 2 ? ["split", "full"] : ["full", "split"]) {
        const page = await browser.newPage({ extraHTTPHeaders: session });
        page.on("pageerror", console.error);
        if (process.env.LATENCY) {
          const cdp = await page.context().newCDPSession(page);
          await cdp.send("Network.enable");
          await cdp.send("Network.emulateNetworkConditions", {offline:false, latency:Number(process.env.LATENCY), downloadThroughput:-1, uploadThroughput:-1});
        }
        await page.goto(base + "/?" + mode);
        await page.waitForFunction(() => document.querySelector("select")?.options.length === 4);
        const result = await page.evaluate(async size => {
          const frame = () => new Promise(resolve => requestAnimationFrame(resolve));
          const select = (element, index) => {
            element.selectedIndex = index;
            element.dispatchEvent(new Event("change", { bubbles: true }));
          };
          const allocated = async () => (await fetch("/allocated")).json();
          const before = await allocated();
          performance.clearResourceTimings();
          const start = performance.now();
          const wait = async condition => {
            while (!condition()) {
              if (performance.now() - start > 15000) throw Error(document.body.innerText.slice(0, 400));
              await frame();
            }
          };
          const curve = document.querySelector("select");
          select(curve, [...curve.options].findIndex(o => o.text.startsWith("BENCH-" + size + " ")));
          const history = i => document.querySelector('select[id$="-history-' + i + '"]');
          await wait(() => history(0)?.options.length === 201);
          select(history(0), 199);
          select(history(1), 200);
          await wait(() => document.querySelector("tbody tr") &&
            document.body.textContent.split("SHA-256").length === 3);
          await frame();
          const ms = performance.now() - start;
          const resources = performance.getEntriesByType("resource").filter(r => r.name.includes("/versions"));
          const bytes = resources.reduce((n, r) => n + r.encodedBodySize, 0);
          const transfer = resources.reduce((n, r) => n + r.transferSize, 0);
          const alloc = await allocated() - before;
          if (document.querySelectorAll("tbody tr").length < size) {
            [...document.querySelectorAll("button")].find(b => b.textContent.includes("Show all")).click();
            await wait(() => document.querySelectorAll("tbody tr").length === size);
          }
          const output = JSON.stringify([...document.querySelectorAll("tbody td, p")].map(r => r.textContent));
          const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(output));
          return { ms, bytes, transfer, alloc, requests: resources.length, hash: [...new Uint8Array(digest)].join("."),
            first: document.querySelector("tbody tr").textContent };
        }, size);
        reference ??= result.hash;
        assert.equal(result.hash, reference);
        assert.equal(result.requests, mode === "full" ? 1 : 3);
        assert.match(result.first, /0\.99989999999999999801/);
        console.log(size, mode, round, result.ms.toFixed(1), result.bytes, result.transfer, result.alloc);
        if (round === 0 && mode === "split" && size === 30) {
          // Force an in-flight revision change. The response from v197 must never win.
          const inspect = page.getByLabel("Inspect version");
          await page.route("**/versions/197", async route => {
            await new Promise(resolve => setTimeout(resolve, 500));
            await route.continue();
          });
          const started = page.waitForRequest("**/versions/197");
          const cancelled = page.waitForEvent("requestfailed", r => r.url().endsWith("/versions/197"));
          await inspect.selectOption({ index: 197 });
          await started;
          const start = performance.now();
          await inspect.selectOption({ index: 198 });
          await cancelled;
          console.log("browser abort ms", (performance.now() - start).toFixed(1));
          await page.locator("p").filter({ hasText: /^v198 ·/ }).waitFor();
          assert.equal(await page.locator("p").filter({ hasText: /^v197 ·/ }).count(), 0);
        }
        await page.close();
      }
    }
  }
} finally { await browser.close(); }
