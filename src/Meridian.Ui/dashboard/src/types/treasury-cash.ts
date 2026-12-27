/** Reported cash for the accounts of one scope that report in one currency. Null amounts are unknown, not zero. */
export interface TreasuryCashPosition {
  currency: string;
  isReportingCurrency: boolean;
  reportedCash: number | null;
  reportedPendingSettlement: number | null;
  accountCount: number;
  accountsWithoutObservation: number;
  accountsWithoutPendingSettlement: number;
  oldestObservationDate: string | null;
  latestObservationDate: string | null;
}
