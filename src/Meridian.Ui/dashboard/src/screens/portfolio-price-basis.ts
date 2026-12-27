import type { HoldingsLossPriceBasis } from "@/types/holdings-loss-study";

/** What a study of stored closes may accept. */
export const BASIS_CHOICE_LABELS: Record<HoldingsLossPriceBasis, string> = {
  adjusted: "Adjusted for splits",
  "as-traded": "As traded",
  "as-stored": "As stored, adjusted or not"
};

const DECLARED_BASIS_LABELS: Record<string, string> = {
  Unknown: "adjustment not declared",
  Raw: "as traded",
  SplitAdjusted: "split-adjusted",
  DividendAdjusted: "dividend-adjusted",
  FullyAdjusted: "split- and dividend-adjusted"
};

/** What a source says about its own closes, in words. */
export const declaredBasis = (basis: string | null) => basis === null ? "" : DECLARED_BASIS_LABELS[basis] ?? basis;
