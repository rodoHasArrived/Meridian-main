// Expression semantics version of a Strategy Builder definition. Kept apart from
// strategy-builder.types.ts, which is at the file-size limit.

/**
 * Which rules a definition's expressions are evaluated under. `builder-v1` is the original
 * builder language and what an absent version means; `aligned-v2` evaluates every construct the
 * Strategy Designer shares the way the Designer does (decimal arithmetic, conditions typed apart
 * from numbers, left-to-right `&&` / `||`). The version is part of the definition's revision.
 */
export type StrategyExpressionSemantics = "builder-v1" | "aligned-v2";

export type StrategyBuilderJournalAction =
  | "EstablishBase"
  | "Blocked"
  | "Enter"
  | "Exit"
  | "Rebalance"
  | "Halt"
  | "Resume"
  /** aligned-v2 only: a halt, exit or rebalance gate had no value, so it did not act. */
  | "Unavailable"
  | "Select"
  | "ScaleIn"
  | "ScaleOut";
