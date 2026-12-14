// @vitest-environment node
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import {
  SHELL_GEOMETRY_BUDGET,
  SHELL_GEOMETRY_BUDGET_ENFORCED,
  SHELL_GEOMETRY_TARGET,
  SHELL_GEOMETRY_TARGET_VIEWPORT,
  SHELL_GEOMETRY_VIEWPORTS,
  SHELL_STANDARD_ROUTES,
  SHELL_WORKSPACES,
  describeShellGeometry,
  isShellGeometryTargetViewport,
  measureShellGeometry,
  resolveShellGeometryBudget,
  type ShellGeometryBudget
} from "./shell-fixtures";

const remPx = (name: string, css: string) => {
  const match = new RegExp(`${name}:\\s*([0-9.]+)rem`).exec(css);
  if (!match) throw new Error(`${name} not found`);
  return Number(match[1]) * 16;
};

describe("shell fixtures", () => {
  it("routes cover all seven workspaces and Home without an eighth workspace", () => {
    const workspaces = new Set(SHELL_STANDARD_ROUTES.map((route) => route.workspace).filter(Boolean));
    expect([...workspaces].sort()).toEqual([...SHELL_WORKSPACES].sort());
    expect(SHELL_STANDARD_ROUTES.filter((route) => route.workspace === null).map((route) => route.path)).toEqual(["/"]);
    expect(new Set(SHELL_STANDARD_ROUTES.map((route) => route.id)).size).toBe(SHELL_STANDARD_ROUTES.length);
  });

  it("measures the 1366x768 laptop target among the viewports", () => {
    expect(SHELL_GEOMETRY_VIEWPORTS).toContainEqual(expect.objectContaining(SHELL_GEOMETRY_TARGET_VIEWPORT));
    expect(SHELL_GEOMETRY_VIEWPORTS.map((viewport) => viewport.width)).toContain(1279);
  });

  it("identifies only the 1366x768 viewport as the routine-target viewport", () => {
    expect(isShellGeometryTargetViewport({ width: 1366, height: 768 })).toBe(true);
    expect(SHELL_GEOMETRY_VIEWPORTS.filter((viewport) => isShellGeometryTargetViewport(viewport))).toHaveLength(1);
    expect(isShellGeometryTargetViewport({ width: 1440, height: 1100 })).toBe(false);
    expect(isShellGeometryTargetViewport({ width: 1024, height: 900 })).toBe(false);
    expect(isShellGeometryTargetViewport(null)).toBe(false);
  });

  it("keeps the budget report-only until it is calibrated in a browser run", () => {
    expect(SHELL_GEOMETRY_BUDGET_ENFORCED).toBe(false);
  });

  it("keeps the budget at or above the routine target", () => {
    expect(SHELL_GEOMETRY_TARGET.contentMaxTopPx).toBe(180);
    const keys: (keyof ShellGeometryBudget)[] = ["mastheadMaxHeightPx", "workbenchMaxTopPx", "maxDocumentOverflowXPx"];
    for (const key of keys) {
      expect(SHELL_GEOMETRY_BUDGET[key]).toBeGreaterThanOrEqual(SHELL_GEOMETRY_TARGET[key] ?? 0);
    }
  });

  // Floor checks only: these CSS variables are min-heights, so the rendered shell can be taller
  // (below 980px the masthead stacks into grid rows plus padding). Real heights are measured by
  // the capture and smoke probes.
  it("keeps the masthead and routine chrome min-height floors from app-shell.css inside the target", () => {
    const css = readFileSync(resolve(process.cwd(), "src/styles/app-shell.css"), "utf8");
    const masthead = remPx("--shell-masthead-height", css);
    expect(masthead).toBeLessThanOrEqual(SHELL_GEOMETRY_TARGET.mastheadMaxHeightPx ?? 0);
    const chrome = masthead + remPx("--shell-title-min-height", css) + remPx("--shell-scope-min-height", css);
    expect(chrome).toBeLessThanOrEqual(SHELL_GEOMETRY_TARGET.contentMaxTopPx ?? 0);
  });
});

describe("describeShellGeometry", () => {
  const fits = { mastheadHeight: 48, workbenchTop: 49, contentTop: 170, documentOverflowX: 0 };

  it("returns no issues when the shell fits", () => {
    expect(describeShellGeometry(SHELL_GEOMETRY_BUDGET, fits)).toEqual([]);
    expect(describeShellGeometry(SHELL_GEOMETRY_TARGET, fits)).toEqual([]);
  });

  it("reports each breach with its limit", () => {
    expect(describeShellGeometry(SHELL_GEOMETRY_TARGET, { mastheadHeight: 60.4, workbenchTop: 100, contentTop: 212.6, documentOverflowX: 14 })).toEqual([
      "masthead height 60px (limit 56px)",
      "#workbench-content top 100px (limit 64px)",
      "workbench scroll region top 213px (limit 180px)",
      "page scrolls sideways by 14px (limit 0px)"
    ]);
  });

  it("reports a missing shell only where a limit applies", () => {
    const missing = { mastheadHeight: null, workbenchTop: null, contentTop: null, documentOverflowX: null };
    expect(describeShellGeometry(SHELL_GEOMETRY_BUDGET, missing)).toEqual(["masthead height not found", "#workbench-content top not found"]);
  });

  it("applies route overrides and ignores invalid ones", () => {
    const budget = resolveShellGeometryBudget(SHELL_GEOMETRY_BUDGET, { workbenchMaxTopPx: 300, mastheadMaxHeightPx: "x" as unknown as number });
    expect(budget.workbenchMaxTopPx).toBe(300);
    expect(budget.mastheadMaxHeightPx).toBe(SHELL_GEOMETRY_BUDGET.mastheadMaxHeightPx);
    expect(describeShellGeometry(budget, { ...fits, workbenchTop: 260 })).toEqual([]);
  });
});

describe("measureShellGeometry", () => {
  it("reads the masthead, workbench and scroll region boxes and the document overflow", () => {
    const element = (rect: Partial<DOMRect>) => ({ getClientRects: () => [rect], getBoundingClientRect: () => rect });
    const elements: Record<string, unknown> = {
      ".workstation-masthead": element({ height: 48, top: 0 }),
      "#workbench-content": element({ top: 49 }),
      "#workbench-content > .workbench-scroll": element({ top: 176 })
    };
    const doc = {
      querySelector: (selector: string) => elements[selector] ?? null,
      documentElement: { scrollWidth: 1380, clientWidth: 1366 }
    } as unknown as Document;
    expect(measureShellGeometry(doc)).toEqual({ mastheadHeight: 48, workbenchTop: 49, contentTop: 176, documentOverflowX: 14, viewportWidth: 1366 });
  });
});
