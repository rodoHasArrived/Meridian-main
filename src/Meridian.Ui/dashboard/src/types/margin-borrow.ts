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
