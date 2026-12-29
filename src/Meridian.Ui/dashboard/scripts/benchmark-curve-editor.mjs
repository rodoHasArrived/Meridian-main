/* global document, window, requestAnimationFrame, performance */
import { readFileSync } from "node:fs";
import process from "node:process";
import console from "node:console";
import { URL } from "node:url";
// Run from the dashboard directory with Chromium installed. Seed the draft at
// selection time so setup cost doesn't dominate the actual workbench trial.
import assert from "node:assert/strict";
import path from "node:path";
import { chromium } from "playwright";
import { build } from "vite";

const entry = path.resolve("benchmark-entry.jsx");
const bundle = await build({
  configFile: false,
  define: { "process.env.NODE_ENV": JSON.stringify("production") },
  logLevel: "error",
  resolve: { alias: { "@": path.resolve("src") } },
  plugins: [{
    name: "seed-curve-editor",
    resolveId(id) { if (id === entry) return id; },
    load(id) {
      if (id.endsWith("/security-curve-workbench.tsx") && process.env.CURVE_BASELINE) {
        return readFileSync(process.env.CURVE_BASELINE, "utf8");
      }
      if (id === entry) return `
        import { createRoot } from "react-dom/client";
        import { SecurityCurveWorkbench } from "@/components/meridian/security-curve-workbench";
        createRoot(document.getElementById("root")).render(<SecurityCurveWorkbench />);
      `;
    },
    transform(code, id) {
      if (id.endsWith("/security-curve-workbench.tsx")) {
        return code.replace("setPoints([emptyPoint(), emptyPoint()])", "setPoints(Array.from({length:500}, emptyPoint))");
      }
    }
  }],
  build: { write: false, lib: { entry, name: "Editor", formats: ["iife"] } }
});
const js = [bundle].flat()[0].output.find(chunk => chunk.isEntry).code;
const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH });
try {
  const page = await browser.newPage();
  page.setDefaultTimeout(10000);
  page.on("pageerror", error => console.error(error));
  await page.route("**/*", route => {
    const url = new URL(route.request().url());
    if (url.pathname === "/") return route.fulfill({ contentType: "text/html", body: '<div id="root"></div>' });
    return route.fulfill({ json: url.pathname.endsWith("/curves")
      ? [{ curveId: "curve", curveKey: "Synthetic", currency: "USD", kind: "Discount" }] : [] });
  });
  await page.goto("http://localhost/");
  await page.addScriptTag({ content: js });
  await page.getByLabel("Stored curve").selectOption("curve");
  await page.locator("summary", { hasText: "Publish curve version" }).click();
  await page.locator('input[id$="-value-499"]').waitFor();
  const input = page.locator('input[id$="-value-249"]');
  await input.focus();
  await page.evaluate(() => document.addEventListener("input", () => {
    const start = performance.now();
    window.sample = new Promise(resolve => requestAnimationFrame(() => resolve(performance.now() - start)));
  }, true));
  const samples = [];
  for (let i = 0; i < 70; i++) {
    await page.keyboard.type("7");
    const ms = await page.evaluate(() => window.sample);
    assert.equal(await input.inputValue(), "7".repeat(i + 1));
    assert(await input.evaluate(el => el === document.activeElement));
    if (i >= 10) samples.push(ms);
  }
  console.log(JSON.stringify({ samples, p95: [...samples].sort((a,b) => a-b)[56] }));
} finally {
  await browser.close();
}
