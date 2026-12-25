import type { BrokerageActivityCoverage } from "./workstation-3";

export type BrokerageValueBridgeLineKind =
  "DepositsLessWithdrawals" | "DividendsAndInterest" | "FeesAndInterestCharged" | "OtherCash" | "Remainder"
  | "CapitalGainDistributions" | "ReturnOfCapital" | "WithholdingTax";

/** Amounts are exact decimal strings; never pass them through a JavaScript number. */
export interface BrokerageValueBridgeEntry {
  transactionId: string;
  transactionType: string;
  category: string;
  /** Null for a trade fill the broker sent without a cash amount. */
  amount: string | null;
  postedAt: string;
  symbol: string | null;
  description: string | null;
}

export interface BrokerageValueBridgeLine {
  kind: BrokerageValueBridgeLineKind;
  label: string;
  amount: string;
  entries: BrokerageValueBridgeEntry[];
}

/** Why an account's value changed between two recorded balances. Opening plus the lines equals closing. */
export interface BrokerageValueBridge {
  fundAccountId: string;
  providerId: string | null;
  externalAccountId: string | null;
  linkId?: string | null;
  syncedAt: string | null;
  from: string | null;
  to: string | null;
  isAvailable: boolean;
  openingDate: string | null;
  closingDate: string | null;
  currency: string | null;
  openingValue: string | null;
  closingValue: string | null;
  lines: BrokerageValueBridgeLine[];
  reasons: string[];
  notes: string[];
  nearestOpeningDates: string[];
  nearestClosingDates: string[];
  coverage?: BrokerageActivityCoverage | null;
}
