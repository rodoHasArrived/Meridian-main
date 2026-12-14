// Shared shell fixtures for tests: the shell geometry budget, the routine target, the viewports
// the shell is measured on and the standard shell routes. The data lives in
// scripts/shell-geometry.mjs so the screenshot capture and workstation smoke (plain Node scripts)
// read the same values.
export {
  SHELL_GEOMETRY_BUDGET,
  SHELL_GEOMETRY_BUDGET_ENFORCED,
  SHELL_GEOMETRY_TARGET,
  SHELL_GEOMETRY_TARGET_VIEWPORT,
  SHELL_GEOMETRY_VIEWPORTS,
  SHELL_STANDARD_ROUTES,
  describeShellGeometry,
  isShellGeometryTargetViewport,
  measureShellGeometry,
  resolveShellGeometryBudget,
  type ShellGeometryBudget,
  type ShellGeometryProbe,
  type ShellStandardRoute,
  type ShellViewport
} from "../../scripts/shell-geometry.mjs";

/** The seven top-level workspaces, in navigation order. Home is not a workspace. */
export const SHELL_WORKSPACES = ["Trading", "Portfolio", "Accounting", "Reporting", "Strategy", "Data", "Settings"] as const;
