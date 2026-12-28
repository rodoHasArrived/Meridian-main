import type { MarginLoanDay } from "./margin-loan-history.types";

export interface ChargeQuery {
  fundAccountId: string;
  linkId: string;
  chargedOn: string;
}

export interface InterestCharge {
  version: string;
  eventId: string | null;
  signedAmount: string;
  chargedAtUtc: string;
  retainedAtUtc: string;
  evidencePath: string;
}

export interface InterestSelection extends ChargeQuery {
  charges: InterestCharge[];
}

export interface MarginRateRequest extends ChargeQuery {
  chargeVersion: string;
  firstDay: string;
  lastDay: string;
  confirmPeriodAndAct360: boolean;
  confirmLiveStatementAccount: boolean;
}

interface IndexLevel {
  date: string;
  level: string;
  readAt: string;
  sourceNote: string;
}

export interface MarginRateResult {
  fundAccountId: string;
  linkId: string;
  charge: InterestCharge;
  firstDay: string;
  lastDay: string;
  dailyReports: MarginLoanDay[];
  loanDaysUsd: string;
  annualizedChargePercent: string;
  opening: IndexLevel;
  closing: IndexLevel;
  compoundedSofrPercent: string;
  differenceBasisPoints: string;
  notes: string[];
}
