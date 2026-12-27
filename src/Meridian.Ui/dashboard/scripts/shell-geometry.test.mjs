import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { describe, test } from "node:test";
import {
  SHELL_GEOMETRY_BUDGET,
  SHELL_GEOMETRY_BUDGET_ENFORCED,
  SHELL_GEOMETRY_TARGET,
  SHELL_GEOMETRY_TARGET_VIEWPORT,
  SHELL_GEOMETRY_VIEWPORTS,
  SHELL_STANDARD_ROUTES,
  describeShellGeometry,
  isShellGeometryTargetViewport,
  measureShellGeometry,
  resolveShellGeometryBudget
} from "./shell-geometry.mjs";

/** The seven top-level workspaces, in navigation order. Home is not a workspace. */
const SHELL_WORKSPACES = ["Trading", "Portfolio", "Accounting", "Reporting", "Strategy", "Data", "Settings"];

const remPx = (name, css) => {
  const match = new RegExp(`${name}:\\s*([0-9.]+)rem`).exec(css);
  if (!match) throw new Error(`${name} not found`);
  return Number(match[1]) * 16;
};

describe("shell geometry fixtures", () => {
  test("routes cover all seven workspaces and Home without an eighth workspace", () => {
    const workspaces = new Set(SHELL_STANDARD_ROUTES.map((route) => route.workspace).filter(Boolean));
    assert.deepEqual([...workspaces].sort(), [...SHELL_WORKSPACES].sort());
    assert.deepEqual(SHELL_STANDARD_ROUTES.filter((route) => route.workspace === null).map((route) => route.path), ["/"]);
    assert.equal(new Set(SHELL_STANDARD_ROUTES.map((route) => route.id)).size, SHELL_STANDARD_ROUTES.length);
  });

  test("measures the 1366x768 laptop target among the viewports", () => {
    assert.ok(SHELL_GEOMETRY_VIEWPORTS.some((viewport) =>
      viewport.width === SHELL_GEOMETRY_TARGET_VIEWPORT.width && viewport.height === SHELL_GEOMETRY_TARGET_VIEWPORT.height));
    assert.ok(SHELL_GEOMETRY_VIEWPORTS.map((viewport) => viewport.width).includes(1279));
  });

  test("identifies only the 1366x768 viewport as the routine-target viewport", () => {
    assert.equal(isShellGeometryTargetViewport({ width: 1366, height: 768 }), true);
    assert.equal(SHELL_GEOMETRY_VIEWPORTS.filter((viewport) => isShellGeometryTargetViewport(viewport)).length, 1);
    assert.equal(isShellGeometryTargetViewport({ width: 1440, height: 1100 }), false);
    assert.equal(isShellGeometryTargetViewport({ width: 1024, height: 900 }), false);
    assert.equal(isShellGeometryTargetViewport(null), false);
  });

  test("keeps the budget report-only until it is calibrated in a browser run", () => {
    assert.equal(SHELL_GEOMETRY_BUDGET_ENFORCED, false);
  });

  test("keeps the budget at or above the routine target", () => {
    assert.equal(SHELL_GEOMETRY_TARGET.contentMaxTopPx, 180);
    for (const key of ["mastheadMaxHeightPx", "workbenchMaxTopPx", "maxDocumentOverflowXPx"]) {
      assert.ok(SHELL_GEOMETRY_BUDGET[key] >= (SHELL_GEOMETRY_TARGET[key] ?? 0), key);
    }
  });

  // Floor checks only: these CSS variables are min-heights, so the rendered shell can be taller
  // (below 980px the masthead stacks into grid rows plus padding). Real heights are measured by
  // the capture and smoke probes.
  test("keeps the masthead and routine chrome min-height floors from app-shell.css inside the target", () => {
    const css = readFileSync(new URL("../src/styles/app-shell.css", import.meta.url), "utf8");
    const masthead = remPx("--shell-masthead-height", css);
    assert.ok(masthead <= (SHELL_GEOMETRY_TARGET.mastheadMaxHeightPx ?? 0));
    const chrome = masthead + remPx("--shell-title-min-height", css) + remPx("--shell-scope-min-height", css);
    assert.ok(chrome <= (SHELL_GEOMETRY_TARGET.contentMaxTopPx ?? 0));
  });
});

describe("describeShellGeometry", () => {
  const fits = { mastheadHeight: 48, workbenchTop: 49, contentTop: 170, documentOverflowX: 0 };

  test("returns no issues when the shell fits", () => {
    assert.deepEqual(describeShellGeometry(SHELL_GEOMETRY_BUDGET, fits), []);
    assert.deepEqual(describeShellGeometry(SHELL_GEOMETRY_TARGET, fits), []);
  });

  test("reports each breach with its limit", () => {
    assert.deepEqual(describeShellGeometry(SHELL_GEOMETRY_TARGET, { mastheadHeight: 60.4, workbenchTop: 100, contentTop: 212.6, documentOverflowX: 14 }), [
      "masthead height 60px (limit 56px)",
      "#workbench-content top 100px (limit 64px)",
      "workbench scroll region top 213px (limit 180px)",
      "page scrolls sideways by 14px (limit 0px)"
    ]);
  });

  test("reports a missing shell only where a limit applies", () => {
    const missing = { mastheadHeight: null, workbenchTop: null, contentTop: null, documentOverflowX: null };
    assert.deepEqual(describeShellGeometry(SHELL_GEOMETRY_BUDGET, missing), ["masthead height not found", "#workbench-content top not found"]);
  });

  test("applies route overrides and ignores invalid ones", () => {
    const budget = resolveShellGeometryBudget(SHELL_GEOMETRY_BUDGET, { workbenchMaxTopPx: 300, mastheadMaxHeightPx: "x" });
    assert.equal(budget.workbenchMaxTopPx, 300);
    assert.equal(budget.mastheadMaxHeightPx, SHELL_GEOMETRY_BUDGET.mastheadMaxHeightPx);
    assert.deepEqual(describeShellGeometry(budget, { ...fits, workbenchTop: 260 }), []);
  });
});

describe("measureShellGeometry", () => {
  test("reads the masthead, workbench and scroll region boxes and the document overflow", () => {
    const element = (rect) => ({ getClientRects: () => [rect], getBoundingClientRect: () => rect });
    const elements = {
      ".workstation-masthead": element({ height: 48, top: 0 }),
      "#workbench-content": element({ top: 49 }),
      "#workbench-content > .workbench-scroll": element({ top: 176 })
    };
    const doc = {
      querySelector: (selector) => elements[selector] ?? null,
      documentElement: { scrollWidth: 1380, clientWidth: 1366 }
    };
    assert.deepEqual(measureShellGeometry(doc), { mastheadHeight: 48, workbenchTop: 49, contentTop: 176, documentOverflowX: 14, viewportWidth: 1366 });
  });
});
