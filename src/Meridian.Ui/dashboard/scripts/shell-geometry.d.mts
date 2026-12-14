export interface ShellViewport {
  id?: string;
  width: number;
  height: number;
}

export interface ShellGeometryBudget {
  /** Largest masthead height in px; null skips the check. */
  mastheadMaxHeightPx: number | null;
  /** Largest top of #workbench-content in px; null skips the check. */
  workbenchMaxTopPx: number | null;
  /** Largest top of the workbench scroll region in px; null skips the check. */
  contentMaxTopPx: number | null;
  /** Largest document horizontal overflow in px; null skips the check. */
  maxDocumentOverflowXPx: number | null;
}

export interface ShellGeometryProbe {
  mastheadHeight: number | null;
  workbenchTop: number | null;
  contentTop: number | null;
  documentOverflowX: number | null;
  viewportWidth?: number | null;
}

export interface ShellStandardRoute {
  id: string;
  path: string;
  workspace: "Trading" | "Portfolio" | "Accounting" | "Reporting" | "Strategy" | "Data" | "Settings" | null;
}

export const SHELL_GEOMETRY_TARGET_VIEWPORT: Readonly<ShellViewport>;
export const SHELL_GEOMETRY_VIEWPORTS: readonly Readonly<Required<ShellViewport>>[];
export const SHELL_GEOMETRY_BUDGET: Readonly<ShellGeometryBudget>;
export const SHELL_GEOMETRY_BUDGET_ENFORCED: boolean;
export const SHELL_GEOMETRY_TARGET: Readonly<ShellGeometryBudget>;
export const SHELL_STANDARD_ROUTES: readonly Readonly<ShellStandardRoute>[];
export function isShellGeometryTargetViewport(viewport: Partial<ShellViewport> | null | undefined): boolean;
export function resolveShellGeometryBudget(base?: ShellGeometryBudget, overrides?: Partial<ShellGeometryBudget>): ShellGeometryBudget;
export function describeShellGeometry(budget: ShellGeometryBudget | null | undefined, probe: ShellGeometryProbe | null | undefined): string[];
export function measureShellGeometry(doc?: Document): ShellGeometryProbe;
