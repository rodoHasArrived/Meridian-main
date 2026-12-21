// Types for design-system-ratchets.mjs, so the contract test type-checks under strict mode.

export interface DesignSystemRatchet {
  description: string;
  screensOnly?: boolean;
  visualOnly?: boolean;
  count(source: string): number;
}

export type RatchetCounts = Record<string, Record<string, number>>;

export interface RatchetComparison {
  regressions: string[];
  improvements: string[];
}

export const BASELINE_PATH: string;
export const RATCHETS: Record<"adHocStatusBadges" | "directIntlFormatting" | "rawTables" | "handRolledNumberFormatting" | "localMoneyFormatters" | "pascalCaseRenderedText" | "isoTimestampsInJsx" | "monospaceCapsLabels" | "rawSelects" | "rawScreenInputs" | "rawScreenTextareas" | "rawScreenButtons" | "rawScreenTables" | "hardCodedColorLiterals" | "hardCodedRadii" | "directFontFamilies" | "nonRoleFocusStyles" | "nonRoleSelectionStyles" | "localTabRoles" | "localTableRoles" | "prefixedCurrency" | "assumedMoneyDefaults" | "literalDecisionRationale" | "placeholderVocabulary", DesignSystemRatchet>;
export function isAdHocBadgeClass(value: string): boolean;
export function countPascalCaseRenderedText(source: string): number;
export function countIsoTimestampsInJsx(source: string): number;
export function scanRatchets(dashboardRoot?: string): RatchetCounts;
export function readBaseline(baselinePath?: string): RatchetCounts;
export function writeReducedBaseline(current?: RatchetCounts, baselinePath?: string): boolean;
export function initializeVisualBaseline(current?: RatchetCounts, baselinePath?: string): void;
export function compareWithBaseline(current?: RatchetCounts, baseline?: RatchetCounts): RatchetComparison;
