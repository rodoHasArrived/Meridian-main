import type { LedgerDisposalTaxResult } from "@/types/ledger-tax-results";

/** Server-owned year-to-date tax record. Amounts and quantities are exact plain decimal text. */
export interface LedgerYearTaxRecord {
  ledgerBookId: string;
  bookName: string;
  functionalCurrency: string;
  year: number;
  from: string;
  through: string;
  evaluatedAt: string;
  purpose: string;
  gains: LedgerYearTaxGain[];
  tieOut: LedgerYearTaxTieOut;
  sales: LedgerYearTaxSale[];
  income: LedgerYearTaxAmount[];
  expenses: LedgerYearTaxAmount[];
  /** Null when open lots could not be established; never an implied zero. */
  openLots: LedgerYearTaxOpenLot[] | null;
  gaps: LedgerYearTaxGap[];
  limits: string[];
}

export interface LedgerYearTaxGain {
  character: "ShortTerm" | "LongTerm";
  proceeds: string;
  costBasis: string;
  economicGainOrLoss: string;
  deferredLoss: string;
  recognizedGainOrLoss: string;
}

export interface LedgerYearTaxTieOut {
  recordRecognized: string;
  ledgerRealized: string;
  difference: string;
  differences: LedgerYearTaxDifference[];
}

export interface LedgerYearTaxDifference {
  posting: LedgerYearTaxPosting;
  recordRecognized: string;
  ledgerRealized: string;
  reason: string;
}

export interface LedgerYearTaxSale {
  posting: LedgerYearTaxPosting;
  inTotals: boolean;
  result: LedgerDisposalTaxResult;
}

export interface LedgerYearTaxAmount {
  type: string;
  accountName: string;
  amount: string;
  postings: LedgerYearTaxPosting[];
}

export interface LedgerYearTaxPosting {
  journalEntryId: string;
  periodId: string;
  effectiveDate: string;
  description: string;
  amount: string | null;
  selfAttested: boolean;
  documents: LedgerYearTaxDocument[];
}

export interface LedgerYearTaxDocument {
  evidenceId: string;
  kind: string;
  label: string;
}

export interface LedgerYearTaxOpenLot {
  lotId: string;
  accountName: string;
  symbol: string | null;
  acquiredDate: string;
  holdingPeriodStart: string;
  quantity: string;
  costBasis: string;
  characterIfSold: "ShortTerm" | "LongTerm" | null;
}

export interface LedgerYearTaxGap {
  code: string;
  message: string;
  count: number;
}
