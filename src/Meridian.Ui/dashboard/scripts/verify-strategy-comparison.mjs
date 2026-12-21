// Synthetic comparison reads only. Run with Vite on PORT.
import assert from "node:assert/strict";
import process from "node:process";
import fs from "node:fs/promises";
import { chromium } from "playwright";

const output = process.argv[2] ?? "artifacts/strategy-comparison";
await fs.mkdir(output, { recursive: true });
const browser = await chromium.launch({ executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH || undefined });
try {
  const page = await browser.newPage({ viewport: {width:1366,height:768}, extraHTTPHeaders: {"x-meridian-scenario":"accounting.normal"} });
  page.setDefaultTimeout(14000);
  const errors = [];
  page.on("pageerror", e => errors.push(e.message));
  const runs = ["Core", "Trend", "Carry", "Hedge"].map((strategyName, i) => ({
    strategyName, runId: "sample-" + i, status:"Completed", mode:"Backtest", engine:"Synthetic",
    netPnl:null, totalReturn:null, finalEquity:null, maxDrawdown:null, sharpeRatio:null,
    fillCount:0, lastUpdatedAt:"2025-04-01T00:00:00Z", promotionState:"None", hasLedger:false, hasAuditTrail:false
  }));
  await page.route("**/api/workstation/runs/compare", route => route.fulfill({json:runs}));
  for (const [index, run] of runs.entries()) {
    const points = Array.from({length:90}, (_, day) => ({
      date:new Date(Date.UTC(2025,0,day+1)).toISOString().slice(0,10),
      totalEquity:100+day*(index+1)/20+3*Math.sin(day/5+index)+Math.cos(day/2)
    })).filter((_, day) => index !== 2 || day !== 88);
    await page.route("**/api/workstation/runs/"+run.runId+"/equity-curve", route => route.fulfill({json:{runId:run.runId,points}}));
  }
  await page.goto("http://127.0.0.1:"+Number(process.env.PORT ?? 5173)+"/workstation/strategy/promotions?compare="+runs.map(r=>r.runId).join(","));
  const region = page.getByRole("region",{name:"Compared run curves"});
  await region.waitFor();
  await page.evaluate(()=>globalThis.document.fonts.ready);
  await region.evaluate(el=>el.scrollIntoView({block:"start"}));
  await page.screenshot({path:output+"/comparison.png"});
  await region.getByRole("button", {name:"Difference from baseline"}).click();
  await region.getByRole("combobox", {name:"Baseline"}).selectOption("sample-2");
  const cursor = region.getByRole("slider", {name:"Inspect all comparison dates"});
  await cursor.press("ArrowLeft");
  assert.equal(await cursor.getAttribute("aria-valuetext"), "2025-03-30");
  assert.match(await region.getByRole("list", {name:"Comparison values"}).innerText(), /Carried from 2025-03-29/);
  await region.evaluate(el=>el.scrollIntoView({block:"start"}));
  await page.screenshot({path:output+"/relative.png"});
  await region.getByRole("button", {name:/Inspect Trend .* widest index gap/}).click();
  assert.notEqual(await cursor.getAttribute("aria-valuetext"), "2025-03-30");
  await page.addScriptTag({path:"node_modules/axe-core/axe.min.js"});
  assert.equal(await cursor.evaluate(el => globalThis.document.activeElement === el), true);
  for (const [width, theme] of [[1366, "light"], [1366, "dark"], [980, "light"], [683, "dark"]]) {
    await page.evaluate(value => globalThis.document.documentElement.setAttribute("data-theme", value), theme);
    await page.setViewportSize({width, height:768});
    await page.evaluate(()=>new Promise(resolve=>globalThis.requestAnimationFrame(()=>globalThis.requestAnimationFrame(resolve))));
    assert.equal(await page.evaluate(()=>globalThis.document.documentElement.scrollWidth - globalThis.innerWidth), 0);
    if (width === 1366 && theme === "dark") {
      await region.evaluate(el=>el.scrollIntoView({block:"start"}));
      await page.screenshot({path:output+"/dark.png"});
    }
    const violations = await region.evaluate(async el => (await globalThis.window.axe.run(el)).violations
      .filter(v=>["critical","serious"].includes(v.impact)).map(v=>[v.id,v.nodes[0]?.failureSummary]));
    assert.deepEqual(violations,[]);
  }
  assert.deepEqual(errors,[]);
} finally {
  await browser.close();
}
