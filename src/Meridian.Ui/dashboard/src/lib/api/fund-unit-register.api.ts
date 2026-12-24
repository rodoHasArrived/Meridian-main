import { parseDecimalInput, type FundCapitalLiquidityLadder, type FundInvestorUnitStatement, type FundUnitDistributionResult } from "@/lib/api/fund-capital.api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export interface UnitRegisterOrder {
  orderId: string;
  investorId: string;
  kind: "Subscription" | "Redemption";
  cashAmount: number | string | null;
  units: number | string | null;
  cashStatus: "NotConfirmed" | "Confirmed";
  cashReceiptReference: string | null;
}

export interface UnitRegisterDealingInput {
  dealingDate: string;
  valuationDate: string;
  valuation: { lineId: string; kind: "Asset" | "Liability"; amount: number | string | null; source: string }[];
  orders: UnitRegisterOrder[];
  sourceReference: string;
  correctsActivityId: string | null;
}

export interface UnitRegisterDistributionInput {
  distributionId: string;
  recordDate: string;
  paymentDate: string;
  declaredAmount: number | string;
  netAssetsAtRecordDate: number | string | null;
  sourceReference: string;
  correctsActivityId: string | null;
}

export interface UnitDealingStrike {
  dealingDate: string;
  status: "Struck" | "Blocked";
  netAssetsBefore: string | null;
  netAssetsAfter: string | null;
  navPerUnit: string | null;
  unitsIssued: string;
  unitsCancelled: string;
  roundingResidual: string | null;
  orders: { orderId: string; investorId: string; kind: string; outcome: string; unitsIssued: string; unitsCancelled: string; cashAmount: string; reason: string }[];
  diagnostics: { code: string; message: string }[];
  inputDigest: string;
}

export interface UnitRegisterActivity {
  activityId: string;
  status: "Proposed" | "Approved" | "Rejected" | "Superseded";
  effectiveDate: string;
  proposedBy: string;
  proposedAt: string;
  proposalRationale: string;
  decidedBy: string | null;
  decisionRationale: string | null;
  correctsActivityId: string | null;
  dealing: { input: UnitRegisterDealingInput; strike: UnitDealingStrike } | null;
  distribution: { input: UnitRegisterDistributionInput; allocation: FundUnitDistributionResult } | null;
  investmentMovementSincePrior: string | null;
  review: { retainedNavPerUnit: string | null; recomputedNavPerUnit: string | null; reason: string } | null;
  callerMayApprove: boolean | null;
}

export interface UnitRegisterView {
  scope: { ledgerBookId: string; currency: string };
  shareClassId: string;
  revision: number;
  terms: { displayName: string; inceptionNavPerUnit: string; inceptionDate: string };
  asOf: string;
  knownAt: string | null;
  unitsOutstanding: string;
  lastStrikeDate: string | null;
  lastStrikeNavPerUnit: string | null;
  holdings: { investorId: string; units: string; ownership: string; valueAtLastStrike: string | null }[];
  pendingSubscriptions: { orderId: string; investorId: string; cashAmount: string; requestedForDealingDate: string }[];
  activities: UnitRegisterActivity[];
  statements: { statementId: string; periodStart: string; periodEnd: string; retainedBy: string; retainedAt: string; registerRevision: number; matchesCurrentRegister: boolean | null }[];
}

export interface UnitRegisterSummary { shareClassId: string; displayName: string; isReadable: boolean; revision: number; openProposals: number; activitiesNeedingReview: number }

export interface UnitRegisterStatementPreview {
  openingNavSource: string;
  closingNavSource: string;
  statement: FundInvestorUnitStatement;
  retentionBlockers: string[];
}

export interface UnitRegisterStatementComparison {
  retained: { statementId: string; statement: FundInvestorUnitStatement };
  retainedBy: string;
  retainedAt: string;
  restatement: { changes: { investorId: string; closingValueChange: string | null; investmentResultChange: string | null }[] } | null;
  currentUnavailableReason: string | null;
}

export interface UnitLedgerTieRow {
  fundEventId: string;
  investorId: string | null;
  dealingDate: string | null;
  registerAmount: string | null;
  ledgerAmount: string | null;
  status: "Matched" | "NotPosted" | "Differs" | "NotInRegister";
  issue: string | null;
  kind: "Subscription" | "Redemption" | "Distribution" | null;
  activityId: string | null;
  capitalAccountId: string | null;
  paymentDate: string | null;
  paid: string | null;
  outstanding: string | null;
}

export interface UnitLedgerTieOut {
  registerNetCapital: string;
  ledgerNetCapital: string;
  difference: string;
  isTied: boolean;
  outstandingPayables: string;
  rows: UnitLedgerTieRow[];
}

/** A class valuation read from the posted ledger; lines with a null amount block the strike. */
export interface UnitLedgerValuation {
  shareClassId: string;
  valuationDate: string;
  basis: "SingleClassBook" | "ClassAllocation" | "Unavailable";
  bookNetAssets: string | null;
  classNetAssets: string | null;
  lines: UnitRegisterDealingInput["valuation"];
  allocation: { shareClassId: string; priorNetAssets: string; weight: string; allocatedMovement: string; netAssets: string; distributed: string }[];
  reason: string | null;
}

export interface UnitLedgerValuationCheckRow {
  valuationDate: string;
  shareClassIds: string[];
  activityIds: string[];
  struckNetAssets: string;
  ledgerNetAssets: string | null;
  variance: string | null;
  status: "Agrees" | "Differs" | "NotComparable";
  reason: string | null;
}

export interface UnitLedgerValuationCheck {
  tolerance: string;
  agrees: boolean;
  rows: UnitLedgerValuationCheckRow[];
}

export type NavMovementCategory = "Subscriptions" | "Redemptions" | "Distributions" | "OtherCapital" | "RealizedGainLoss"
  | "UnrealizedGainLoss" | "FxGainLoss" | "Income" | "ManagementFees" | "PerformanceFees" | "Expenses";

export interface NavMovementBridge {
  from: string;
  to: string;
  openingNetAssets: string;
  closingNetAssets: string;
  components: { category: NavMovementCategory; amount: string }[];
  accounts: { category: NavMovementCategory; accountName: string; accountType: string; financialAccountId: string | null; amount: string;
    symbol: string | null; securityId: string | null }[];
  capitalMovement: string;
  performance: string;
  residual: string;
  journalCount: number;
}

export interface UnitJournalIntakeResult {
  drafts: { journalEntryId: string; fundEventId: string; investorId: string; amount: string; status: string; alreadyPrepared: boolean; issues: string[] }[];
}

export interface CapitalLiquidityFromRecords {
  ladder: FundCapitalLiquidityLadder;
  postedLedgerCash: string | null;
  commitmentsIncluded: boolean;
  notes: string[];
}

type UnitRegisterRoute = keyof typeof UI_API_ROUTES & `LedgerPrivateCapitalUnitRegister${string}`;

/** Every register route names its ledger book; the server takes fund, entity and currency from that book. */
export function unitRegisterPath(route: UnitRegisterRoute, ledgerBookId: string,
  ids: { shareClassId?: string; activityId?: string; statementId?: string } = {}, query: Record<string, string> = {}) {
  const path = Object.entries(ids).reduce((text, [name, value]) => text.replace(`{${name}}`, encodeURIComponent(value)), UI_API_ROUTES[route] as string);
  return `${path}?${new URLSearchParams({ ledgerBookId, ...Object.fromEntries(Object.entries(query).filter(([, value]) => value)) })}`;
}

function rows(text: string, header: readonly string[], label: string): { line: number; cells: string[] }[] {
  const lines = text.split(/\r?\n/).map(row => row.trim()).filter(Boolean);
  if (lines[0]?.split(",").map(cell => cell.trim()).join(",") !== header.join(",")) throw new Error(`The first ${label} row must be: ${header.join(",")}`);
  return lines.slice(1).map((row, index) => {
    const cells = row.split(",").map(cell => cell.trim());
    if (cells.length !== header.length) throw new Error(`${label} row ${index + 2} needs ${header.length} values.`);
    return { line: index + 2, cells };
  });
}

export const VALUATION_HEADER = ["lineId", "kind", "amount", "source"] as const;
export const ORDER_HEADER = ["orderId", "investorId", "kind", "amount", "cashReceiptReference"] as const;

/** A blank amount means the value is unavailable, and is sent as null so it can never read as zero. */
export function parseValuationCsv(text: string): UnitRegisterDealingInput["valuation"] {
  const parsed = rows(text, VALUATION_HEADER, "Valuation").map(({ line, cells: [lineId, kind, amount, source] }) => {
    if (kind !== "Asset" && kind !== "Liability") throw new Error(`Valuation row ${line} kind must be Asset or Liability.`);
    return { lineId, kind: kind as "Asset" | "Liability", amount: amount ? parseDecimalInput(amount, `Valuation row ${line} amount`) : null, source };
  });
  if (!parsed.length) throw new Error("Enter at least one valuation line.");
  return parsed;
}

/** `amount` is cash for a subscription and units for a redemption. A subscription with no receipt stays unconfirmed. */
export function parseOrdersCsv(text: string): UnitRegisterOrder[] {
  if (!text.trim()) return [];
  return rows(text, ORDER_HEADER, "Order").map(({ line, cells: [orderId, investorId, kind, amount, receipt] }) => {
    if (kind !== "Subscription" && kind !== "Redemption") throw new Error(`Order row ${line} kind must be Subscription or Redemption.`);
    const value = parseDecimalInput(amount, `Order row ${line} amount`);
    const subscription = kind === "Subscription";
    return { orderId, investorId, kind, cashAmount: subscription ? value : null, units: subscription ? null : value,
      cashStatus: receipt ? "Confirmed" : "NotConfirmed", cashReceiptReference: receipt || null };
  });
}

/** Valuation lines as the dealing form's CSV. Commas in a source would split its cell, so they are dropped. */
export function valuationToCsv(lines: UnitRegisterDealingInput["valuation"]): string {
  return [VALUATION_HEADER.join(","), ...lines.map(line => [line.lineId, line.kind, line.amount ?? "", line.source].map(cell => String(cell).replace(/,/g, " ")).join(","))].join("\n");
}

export function dealingToCsv(input: UnitRegisterDealingInput): { valuation: string; orders: string } {
  return {
    valuation: [VALUATION_HEADER.join(","), ...input.valuation.map(line => [line.lineId, line.kind, line.amount ?? "", line.source].join(","))].join("\n"),
    orders: [ORDER_HEADER.join(","), ...input.orders.map(order =>
      [order.orderId, order.investorId, order.kind, order.cashAmount ?? order.units ?? "", order.cashReceiptReference ?? ""].join(","))].join("\n")
  };
}
