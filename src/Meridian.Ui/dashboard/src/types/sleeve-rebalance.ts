/**
 * Sleeve rebalance plan (`POST /api/fund-structure/sleeves/rebalance/preview`). Mirrors
 * `SleeveRebalancePlanRequest` and `SleeveRebalancePlan` in `Meridian.Contracts.FundStructure`.
 * The plan is a proposal: the host creates no order and reserves nothing.
 */

export type SleeveRebalanceSide = "Buy" | "Sell";

export interface SleeveTargetBook {
  sleeveId: string;
  capital: number;
  targets: { symbol: string; weight: number }[];
}

export interface SleeveRebalancePolicy {
  maximumSymbolWeight?: number | null;
  minimumTradeNotional?: number | null;
  costBasisPoints?: number | null;
  turnoverBudget?: number | null;
  allowShort?: boolean;
  countSaleProceeds?: boolean;
  untargetedHoldings?: "Leave" | "Sell";
  maximumPriceAgeSeconds?: number | null;
}

export interface SleeveRebalancePlanRequest {
  parentScopeId: string;
  currency: string;
  settledCash: number | null;
  buyingPower: number | null;
  asOf?: string | null;
  sleeves: SleeveTargetBook[];
  holdings: { symbol: string; quantity: number }[];
  prices: { symbol: string; price: number; observedAt?: string | null }[];
  workingOrders: { orderId: string; symbol: string; side: SleeveRebalanceSide; remainingQuantity: number; limitPrice?: number | null }[];
  policy: SleeveRebalancePolicy;
}

export type SleeveRebalanceLineStatus = "Proposed" | "NoChange" | "BelowMinimum" | "Unpriced" | "StalePrice" | "OutsideTargets";

export interface SleeveRebalanceContribution {
  sleeveId: string;
  weight: number;
  desiredNotional: number;
  desiredQuantity: number | null;
}

export interface SleeveRebalanceLine {
  symbol: string;
  status: SleeveRebalanceLineStatus;
  price: number | null;
  heldQuantity: number;
  workingBuyQuantity: number;
  workingSellQuantity: number;
  targetQuantity: number | null;
  offsetQuantity: number | null;
  side: SleeveRebalanceSide | null;
  proposedQuantity: number | null;
  proposedNotional: number | null;
  fundedQuantity: number | null;
  estimatedCost: number | null;
  targetWeightOfCapital: number | null;
  sleevesOppose: boolean;
  contributions: SleeveRebalanceContribution[];
  explanation: string;
}

export type SleeveRebalanceFundingStatus = "Funded" | "Shortfall" | "NotEvaluated" | "NothingToFund";

export interface SleeveRebalanceFunding {
  status: SleeveRebalanceFundingStatus;
  settledCash: number | null;
  workingBuyReserve: number | null;
  availableCash: number | null;
  buyNotional: number;
  sellNotional: number;
  estimatedCost: number;
  cashRequired: number;
  shortfall: number | null;
  fundedBuyNotional: number | null;
  buyingPower: number | null;
}

export interface SleeveRebalancePlan {
  parentScopeId: string;
  currency: string;
  policy: string;
  isComplete: boolean;
  totalCapital: number;
  tradedNotional: number;
  turnover: number | null;
  offsetNotional: number;
  lines: SleeveRebalanceLine[];
  sleeves: { sleeveId: string; capital: number; targetedWeight: number; targetedNotional: number; untargetedCapital: number }[];
  funding: SleeveRebalanceFunding;
  diagnostics: { code: string; message: string; symbol?: string | null }[];
}
