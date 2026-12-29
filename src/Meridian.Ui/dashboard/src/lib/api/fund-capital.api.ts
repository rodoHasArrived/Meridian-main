import { apiPostJson } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

/** Decimal as returned by the host: a JSON number, or decimal text where a converter applies. */
export type DecimalValue = number | string;

export interface FundUnitMovement {
  movementId: string;
  investorId: string;
  dealingDate: string;
  kind: "Subscription" | "Redemption";
  navPerUnit: number;
  cashAmount: number;
  units: number;
}

export interface FundInvestorDistributionEntitlement {
  distributionId: string;
  investorId: string;
  recordDate: string;
  amount: DecimalValue;
}

export interface FundDiagnostic { code: string; message: string }

export interface FundUnitDistributionRequest {
  fundId: string;
  shareClassId: string;
  distributionId: string;
  currency: string;
  recordDate: string;
  paymentDate: string;
  declaredAmount: number;
  movements: FundUnitMovement[];
  netAssetsAtRecordDate?: number | null;
  previouslyDeclaredDistributionIds?: string[];
}

export interface FundUnitDistributionResult {
  distributionId: string;
  currency: string;
  recordDate: string;
  paymentDate: string;
  method: string;
  status: "Allocated" | "Blocked";
  declaredAmount: DecimalValue;
  eligibleUnits: DecimalValue;
  distributionPerUnit: DecimalValue | null;
  allocatedTotal: DecimalValue | null;
  navPerUnitBefore: DecimalValue | null;
  navPerUnitAfter: DecimalValue | null;
  lines: {
    investorId: string;
    eligibleUnits: DecimalValue;
    unitsAtPaymentDate: DecimalValue;
    ownership: DecimalValue;
    amount: DecimalValue;
    residualUnits: number;
  }[];
  diagnostics: FundDiagnostic[];
  inputDigest: string;
}

export interface FundInvestorUnitStatementRequest {
  fundId: string;
  shareClassId: string;
  currency: string;
  periodStart: string;
  periodEnd: string;
  openingNavPerUnit: number | null;
  closingNavPerUnit: number | null;
  movements: FundUnitMovement[];
  distributions?: FundInvestorDistributionEntitlement[];
}

export interface FundInvestorUnitStatementLine {
  investorId: string;
  openingUnits: DecimalValue;
  unitsIssued: DecimalValue;
  unitsCancelled: DecimalValue;
  closingUnits: DecimalValue;
  openingOwnership: DecimalValue;
  closingOwnership: DecimalValue;
  openingValue: DecimalValue | null;
  subscriptions: DecimalValue;
  redemptions: DecimalValue;
  distributions: DecimalValue;
  closingValue: DecimalValue | null;
  investmentResult: DecimalValue | null;
  modifiedDietzReturn: DecimalValue | null;
}

export interface FundInvestorUnitStatement {
  fundId: string;
  shareClassId: string;
  currency: string;
  periodStart: string;
  periodEnd: string;
  method: string;
  status: "Complete" | "Blocked";
  openingUnitsOutstanding: DecimalValue;
  closingUnitsOutstanding: DecimalValue;
  classOpeningValue: DecimalValue | null;
  classClosingValue: DecimalValue | null;
  totalSubscriptions: DecimalValue;
  totalRedemptions: DecimalValue;
  totalDistributions: DecimalValue;
  totalInvestmentResult: DecimalValue | null;
  openingValuationResidual: DecimalValue | null;
  closingValuationResidual: DecimalValue | null;
  lines: FundInvestorUnitStatementLine[];
  diagnostics: FundDiagnostic[];
  inputDigest: string;
}

const movementHeader = ["movementId", "investorId", "dealingDate", "kind", "navPerUnit", "cashAmount", "units"] as const;
const decimalText = /^\d+(\.\d+)?$/;
const isoDate = /^\d{4}-\d{2}-\d{2}$/;

/**
 * Parses dealt unit movements pasted from a register spreadsheet. The first row must be the
 * header `movementId,investorId,dealingDate,kind,navPerUnit,cashAmount,units`. Amounts must be
 * plain decimals of at most 15 significant digits so the JSON number sent is the decimal typed;
 * the host validates the register itself (unique identifiers, price agreement, no over-redemption).
 */
export function parseUnitMovementsCsv(text: string): FundUnitMovement[] {
  const rows = text.split(/\r?\n/).map(row => row.trim()).filter(row => row.length > 0);
  if (rows.length < 2) throw new Error("Paste at least the header row and one dealt movement.");
  const header = rows[0].split(",").map(cell => cell.trim());
  if (header.length !== movementHeader.length || header.some((cell, index) => cell !== movementHeader[index])) {
    throw new Error(`The first row must be: ${movementHeader.join(",")}`);
  }
  return rows.slice(1).map((row, index) => {
    const line = index + 2;
    const cells = row.split(",").map(cell => cell.trim());
    if (cells.length !== movementHeader.length) throw new Error(`Row ${line} needs ${movementHeader.length} values.`);
    const [movementId, investorId, dealingDate, kind, navPerUnit, cashAmount, units] = cells;
    if (!movementId || !investorId) throw new Error(`Row ${line} needs a movement and an investor.`);
    if (!isoDate.test(dealingDate)) throw new Error(`Row ${line} dealing date must be YYYY-MM-DD.`);
    if (kind !== "Subscription" && kind !== "Redemption") throw new Error(`Row ${line} kind must be Subscription or Redemption.`);
    for (const [name, value] of [["navPerUnit", navPerUnit], ["cashAmount", cashAmount], ["units", units]] as const) {
      parseDecimalInput(value, `Row ${line} ${name}`);
    }
    return { movementId, investorId, dealingDate, kind, navPerUnit: Number(navPerUnit), cashAmount: Number(cashAmount), units: Number(units) };
  });
}

/** Parses a plain non-negative decimal that a JSON number carries exactly (≤ 15 significant digits). */
export function parseDecimalInput(value: string, label: string): number {
  const text = value.trim();
  if (!decimalText.test(text) || text.replace(".", "").replace(/^0+/, "").length > 15) {
    throw new Error(`${label} must be a plain positive decimal of at most 15 significant digits.`);
  }
  return Number(text);
}

export function previewFundUnitDistribution(request: FundUnitDistributionRequest, signal?: AbortSignal) {
  return apiPostJson<FundUnitDistributionResult>(UI_API_ROUTES.FundCapitalDistributionPreview, request,
    { signal, allowDevelopmentFallback: false });
}

export async function previewFundInvestorUnitStatement(request: FundInvestorUnitStatementRequest, signal?: AbortSignal) {
  const result = await apiPostJson<FundInvestorUnitStatement>(UI_API_ROUTES.FundCapitalInvestorStatementPreview, request,
    { signal, allowDevelopmentFallback: false });
  if (result?.fundId !== request.fundId.trim() || result.shareClassId !== request.shareClassId.trim() ||
    result.periodStart !== request.periodStart || result.periodEnd !== request.periodEnd) {
    throw new Error("The investor statement does not match the requested fund, class and period.");
  }
  return result;
}

export type FundLiquidityCertainty = "Confirmed" | "Contractual" | "Anticipated" | "Contingent";

export interface FundCapitalLiquidityRequest {
  fundId: string;
  asOf: string;
  horizonEnd: string;
  settledCash: { currency: string; amount: number | null; source: string }[];
  commitments?: { commitmentId: string; investorId: string; currency: string; totalCommitment: number }[];
  calls?: { callId: string; commitmentId: string; dueDate: string; calledAmount: number }[];
  receipts?: { receiptId: string; callId: string; receivedDate: string; amount: number }[];
  pendingSubscriptions?: { orderId: string; investorId: string; currency: string; expectedDate: string; amount: number }[];
  redemptions?: { obligationId: string; investorId: string; currency: string; status: "Requested" | "Dealt"; paymentDueDate: string; amount: number | null }[];
  distributions?: { distributionId: string; currency: string; paymentDate: string; amount: number }[];
}

export interface FundLiquidityFlow {
  sourceKind: string;
  sourceId: string;
  investorId: string | null;
  scheduledDate: string;
  ladderDate: string;
  certainty: FundLiquidityCertainty;
  amount: DecimalValue | null;
  overdue: boolean;
  withinHorizon: boolean;
  note: string;
}

export interface FundLiquidityLadderRow {
  date: string;
  contractualInflows: DecimalValue;
  contractualOutflows: DecimalValue;
  anticipatedInflows: DecimalValue;
  anticipatedOutflows: DecimalValue;
  confirmedOnlyBalance: DecimalValue | null;
  contractualBalance: DecimalValue | null;
  anticipatedBalance: DecimalValue | null;
}

export interface FundCurrencyLiquidityLadder {
  currency: string;
  status: "Complete" | "Incomplete" | "Blocked";
  settledCash: DecimalValue | null;
  settledCashSource: string | null;
  totalCommitment: DecimalValue;
  called: DecimalValue;
  funded: DecimalValue;
  uncalled: DecimalValue;
  calledUnpaid: DecimalValue;
  unfunded: DecimalValue;
  commitments: {
    commitmentId: string; investorId: string; totalCommitment: DecimalValue; called: DecimalValue; funded: DecimalValue;
    uncalled: DecimalValue; calledUnpaid: DecimalValue; overdueCalledUnpaid: DecimalValue; unfunded: DecimalValue;
  }[];
  flows: FundLiquidityFlow[];
  rows: FundLiquidityLadderRow[];
  gaps: { measure: string; firstShortfallDate: string; deepestShortfallDate: string; shortfall: DecimalValue }[];
  diagnostics: FundDiagnostic[];
}

export interface FundCapitalLiquidityLadder {
  fundId: string;
  asOf: string;
  horizonEnd: string;
  method: string;
  currencies: FundCurrencyLiquidityLadder[];
  inputDigest: string;
}

export interface FundClassReturnRequest {
  fundId: string;
  shareClassId: string;
  currency: string;
  marks: { date: string; navPerUnit: number | null; source: string }[];
  distributions?: { distributionId: string; exDate: string; amountPerUnit: number }[];
}

export interface FundClassReturnResult {
  fundId: string;
  shareClassId: string;
  currency: string;
  start: string;
  end: string;
  method: string;
  status: "Complete" | "Blocked";
  cumulativeReturn: DecimalValue | null;
  periods: { start: string; end: string; startNavPerUnit: DecimalValue | null; endNavPerUnit: DecimalValue | null; distributionsPerUnit: DecimalValue; return: DecimalValue | null }[];
  diagnostics: FundDiagnostic[];
  inputDigest: string;
}

function csvRows(text: string, header: readonly string[]): string[][] {
  const rows = text.split(/\r?\n/).map(row => row.trim()).filter(row => row.length > 0);
  if (rows.length === 0) return [];
  const first = rows[0].split(",").map(cell => cell.trim());
  if (first.length !== header.length || first.some((cell, index) => cell !== header[index])) {
    throw new Error(`The first row must be: ${header.join(",")}`);
  }
  return rows.slice(1).map((row, index) => {
    const cells = row.split(",").map(cell => cell.trim());
    if (cells.length !== header.length) throw new Error(`Row ${index + 2} needs ${header.length} values.`);
    return cells;
  });
}

function requireDate(value: string, label: string): string {
  if (!isoDate.test(value)) throw new Error(`${label} must be YYYY-MM-DD.`);
  return value;
}

export const SETTLED_CASH_HEADER = ["currency", "amount", "source"] as const;
export const CAPITAL_ACTIVITY_HEADER = ["kind", "id", "investorId", "reference", "currency", "date", "amount"] as const;
const activityKinds = ["commitment", "call", "receipt", "pending-subscription", "redemption-dealt", "redemption-requested", "distribution"] as const;

/**
 * Parses settled cash by currency. A blank amount means the balance is unavailable, which the host
 * treats as blocking that currency's balances rather than as zero.
 */
export function parseSettledCashCsv(text: string): FundCapitalLiquidityRequest["settledCash"] {
  return csvRows(text, SETTLED_CASH_HEADER).map(([currency, amount, source], index) => {
    if (!/^[A-Za-z]{3}$/.test(currency)) throw new Error(`Row ${index + 2} currency must be a three-letter code.`);
    return { currency: currency.toUpperCase(), amount: amount ? parseDecimalInput(amount, `Row ${index + 2} amount`) : null, source };
  });
}

/**
 * Parses dated capital activity into the ladder request. `reference` is the commitment for a call
 * and the call for a receipt. A requested redemption may leave its amount blank when it cannot yet
 * be priced; every other kind needs an amount.
 */
export function parseCapitalActivityCsv(text: string): Omit<FundCapitalLiquidityRequest, "fundId" | "asOf" | "horizonEnd" | "settledCash"> {
  const result: Required<Omit<FundCapitalLiquidityRequest, "fundId" | "asOf" | "horizonEnd" | "settledCash">> = {
    commitments: [], calls: [], receipts: [], pendingSubscriptions: [], redemptions: [], distributions: []
  };
  csvRows(text, CAPITAL_ACTIVITY_HEADER).forEach(([kind, id, investorId, reference, currency, date, amount], index) => {
    const line = index + 2;
    if (!(activityKinds as readonly string[]).includes(kind)) throw new Error(`Row ${line} kind must be one of ${activityKinds.join(", ")}.`);
    if (!id) throw new Error(`Row ${line} needs an id.`);
    const value = () => parseDecimalInput(amount, `Row ${line} amount`);
    const ccy = currency.toUpperCase();
    switch (kind) {
      case "commitment":
        result.commitments.push({ commitmentId: id, investorId, currency: ccy, totalCommitment: value() });
        break;
      case "call":
        result.calls.push({ callId: id, commitmentId: reference, dueDate: requireDate(date, `Row ${line} date`), calledAmount: value() });
        break;
      case "receipt":
        result.receipts.push({ receiptId: id, callId: reference, receivedDate: requireDate(date, `Row ${line} date`), amount: value() });
        break;
      case "pending-subscription":
        result.pendingSubscriptions.push({ orderId: id, investorId, currency: ccy, expectedDate: requireDate(date, `Row ${line} date`), amount: value() });
        break;
      case "redemption-dealt":
      case "redemption-requested":
        result.redemptions.push({
          obligationId: id, investorId, currency: ccy, status: kind === "redemption-dealt" ? "Dealt" : "Requested",
          paymentDueDate: requireDate(date, `Row ${line} date`), amount: amount || kind === "redemption-dealt" ? value() : null
        });
        break;
      default:
        result.distributions.push({ distributionId: id, currency: ccy, paymentDate: requireDate(date, `Row ${line} date`), amount: value() });
    }
  });
  return result;
}

export const NAV_MARKS_HEADER = ["date", "navPerUnit", "source"] as const;
export const DISTRIBUTION_PER_UNIT_HEADER = ["distributionId", "exDate", "amountPerUnit"] as const;

/** Parses dated NAV per unit marks; a blank price is unavailable, not zero. */
export function parseNavMarksCsv(text: string): FundClassReturnRequest["marks"] {
  return csvRows(text, NAV_MARKS_HEADER).map(([date, nav, source], index) => ({
    date: requireDate(date, `Row ${index + 2} date`),
    navPerUnit: nav ? parseDecimalInput(nav, `Row ${index + 2} navPerUnit`) : null,
    source
  }));
}

export function parseDistributionsPerUnitCsv(text: string): NonNullable<FundClassReturnRequest["distributions"]> {
  return csvRows(text, DISTRIBUTION_PER_UNIT_HEADER).map(([distributionId, exDate, amount], index) => ({
    distributionId,
    exDate: requireDate(exDate, `Row ${index + 2} exDate`),
    amountPerUnit: parseDecimalInput(amount, `Row ${index + 2} amountPerUnit`)
  }));
}

export async function previewFundCapitalLiquidityLadder(request: FundCapitalLiquidityRequest, signal?: AbortSignal) {
  const result = await apiPostJson<FundCapitalLiquidityLadder>(UI_API_ROUTES.FundCapitalLiquidityLadderPreview, request,
    { signal, allowDevelopmentFallback: false });
  if (result?.fundId !== request.fundId.trim() || result.asOf !== request.asOf || result.horizonEnd !== request.horizonEnd) {
    throw new Error("The liquidity ladder does not match the requested fund, as-of date and horizon.");
  }
  return result;
}

export async function previewFundClassReturn(request: FundClassReturnRequest, signal?: AbortSignal) {
  const result = await apiPostJson<FundClassReturnResult>(UI_API_ROUTES.FundCapitalClassReturnPreview, request,
    { signal, allowDevelopmentFallback: false });
  if (result?.fundId !== request.fundId.trim() || result.shareClassId !== request.shareClassId.trim()) {
    throw new Error("The class return does not match the requested fund and class.");
  }
  return result;
}
