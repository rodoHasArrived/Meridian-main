// The optional composition parts of a Strategy Builder definition: groups, components, selections,
// staged trades and parameter rules, and what a selection reports.
import type { StrategyLegSide, StrategyOrderSettings } from "@/types/strategy-builder.types";

/** A set of instruments expressions range over. */
export interface StrategyGroup {
  name: string;
  members: StrategyGroupMember[];
}

export interface StrategyGroupMember {
  instrument: string;
  /** First and last day of membership (yyyy-MM-dd); always when absent. */
  from?: string;
  to?: string;
}

/** A reusable expression called like a function. */
export interface StrategyComponent {
  name: string;
  description: string;
  parameters: string[];
  expression: string;
}

export type StrategySelectionPreference = "Highest" | "Lowest";
export type StrategyUnfilledSlots = "Redistribute" | "Cash";

/** Ranks a group and holds its best members. Every text except the name and group is an expression. */
export interface StrategySelection {
  name: string;
  group: string;
  when: string;
  everyDays: number;
  eligible?: string;
  score: string;
  prefer: StrategySelectionPreference;
  count: string;
  keepWithin?: string;
  shortCount?: string;
  weightBy?: string;
  exposure: string;
  shortExposure?: string;
  maxWeight?: string;
  unfilled: StrategyUnfilledSlots;
  minimumMembers: number;
  tolerance: number;
  order: StrategyOrderSettings;
}

export interface StrategyScaleIn {
  reason: string;
  when: string;
  notional: string;
}

export interface StrategyScaleOut {
  reason: string;
  when: string;
  fraction: string;
}

export interface StrategyParameterSpecification {
  description?: string;
  unit?: string;
  min?: number;
  max?: number;
  wholeNumber?: boolean;
}

export interface StrategyParameterConstraint {
  reason: string;
  require: string;
}

/** One member a selection holds or has just dropped. */
export interface StrategyBuilderSelectionMember {
  instrument: string;
  status: "Added" | "Kept" | "LeftUnranked" | "Dropped";
  side: StrategyLegSide;
  rank: number | null;
  score: number | null;
  weight: number | null;
}
