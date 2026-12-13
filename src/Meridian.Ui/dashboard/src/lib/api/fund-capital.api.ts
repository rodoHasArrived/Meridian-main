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
  if (rows.length === 0) throw new Error("Paste at least the header row and one dealt movement.");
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
