/** Body of `POST /api/portfolio/whole-unit-allocation/preview`. The host reads the asset table; see the C# contract for its columns. */
export interface WholeUnitAllocationPreviewRequest {
  currency: string;
  availableCash: number;
  assetTable: string;
  minimumCash: number;
  allowSales: boolean;
  saleProceedsFundPurchases: boolean;
  allowShortPositions: boolean;
  shortMarginRate: number | null;
  maximumGrossExposure: number | null;
  pricesAsOf: string | null;
  priceSource: string | null;
  maximumPriceAgeHours: number | null;
  acceptUncheckedPrices: boolean;
}

export interface WholeUnitAllocationLine {
  assetId: string;
  currentQuantity: number;
  /** Positive to buy, negative to sell. */
  tradeQuantity: number;
  finalQuantity: number;
  targetValue: number;
  finalValue: number;
  targetWeight: number;
  finalWeight: number;
  fee: number;
  spreadCost: number;
  tax: number;
}

export interface WholeUnitAllocationPlan {
  method: string;
  lines: WholeUnitAllocationLine[];
  purchaseCash: number;
  saleCash: number;
  fees: number;
  spreadCost: number;
  taxes: number;
  endingCash: number;
  targetCash: number;
  shortMargin: number;
  grossExposure: number;
  trackingCost: number;
  breaches: string[];
}

export type WholeUnitAllocationStatus =
  | "Optimal" | "Infeasible" | "Unbounded" | "InvalidProblem" | "SolverUnavailable" | "SolverFailed" | "VerificationFailed" | "Cancelled";

export interface WholeUnitAllocationPreviewResult {
  status: WholeUnitAllocationStatus;
  isUsable: boolean;
  currency: string;
  portfolioValue: number;
  evaluatedAt: string;
  plan: WholeUnitAllocationPlan | null;
  comparison: WholeUnitAllocationPlan[];
  diagnostics: string[];
  assumptions: string[];
  modelVersion: string;
  solver: string | null;
}
