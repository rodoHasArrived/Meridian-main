/** Provider-reported securities-borrow state; null totals mean "not reported", never zero. */
export interface MarginBorrowFinancing {
  currency: string | null;
  borrowPositionCount: number;
  reportedDailyBorrowCost: number | null;
  reportedBorrowCollateral: number | null;
  unpricedBorrowCount: number;
  shortSymbolsWithoutBorrow: string[];
  recallsAndUnavailable: MarginBorrowRecall[];
  providerReportsBorrows: boolean;
}

export interface MarginBorrowRecall {
  symbol: string;
  quantity: number;
  status: string;
  recallDate: string | null;
  urgency: "Due" | "Upcoming" | "Unavailable" | string;
}

/** Provider-stated daily borrow cost beside the fee charged on the latest fee date; a diagnostic, never a ledger break. */
export interface FinancingBorrowFeeCheck {
  symbol: string;
  currency: string | null;
  status: "Matched" | "Differs" | "NoFeeCharged" | "FeeWithoutBorrow" | "CostNotReported" | "DatesTooFarApart" | string;
  reportedDailyCost: number | null;
  snapshotDate: string | null;
  latestDailyFee: number | null;
  latestFeeDate: string | null;
  chargedFeeDays: number;
  variance: number | null;
  tolerance: number;
}
