/**
 * The promotion modes as the server's RunType names them. The promotion routes write them by
 * name, but older hosts wrote the enum ordinal (Backtest = 0, Paper = 1, Live = 2), so read
 * either and never assume the value is text.
 */
export type PromotionRunMode = "backtest" | "paper" | "live";

const ORDINAL_MODES: readonly PromotionRunMode[] = ["backtest", "paper", "live"];

export function promotionRunMode(value: unknown): PromotionRunMode | null {
  if (typeof value === "number") {
    return Number.isInteger(value) ? ORDINAL_MODES[value] ?? null : null;
  }
  if (typeof value !== "string") return null;
  const normalized = value.trim().toLowerCase();
  return (ORDINAL_MODES as readonly string[]).includes(normalized) ? normalized as PromotionRunMode : null;
}

export function isLivePromotionMode(value: unknown): boolean {
  return promotionRunMode(value) === "live";
}
