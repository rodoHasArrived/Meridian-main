import { apiGetJson, apiPostJson } from "@/lib/api";

export interface SecurityImpactIssue { code: string; reason: string }
export interface SecurityImpactProjection {
  modelVersion: string;
  projection: { schedule: Array<Record<string, unknown>>; blockedReason?: string | null; blocker?: { code: string; reason?: string; message?: string } | null };
}
export interface SecurityImpactPreviewReceipt {
  contentSha256: string;
  dependencyFingerprint: string;
  capturedAt: string;
  asOf: string;
  securityId: string;
  revisionId: string;
  canonicalVersion: number;
  fundProfileId?: string | null;
  previousTerms?: { assetSpecificTerms: Record<string, unknown> };
  proposedTerms?: { assetSpecificTerms: Record<string, unknown> };
  books: { completeness: string; bookIds: string[]; basis: string; issues: SecurityImpactIssue[] };
  periods: Array<{ bookId: string; periodId: string; version: number; startDate: string; endDate: string; status: string }>;
  reports: { completeness: string; runIds: string[]; issues: SecurityImpactIssue[] };
  before: SecurityImpactProjection | null;
  after: SecurityImpactProjection | null;
  issues: SecurityImpactIssue[];
}
export function createSecurityImpactPreview(securityId: string, revisionId: string, asOf: string, expectedFundProfileId?: string): Promise<SecurityImpactPreviewReceipt> {
  return apiPostJson<SecurityImpactPreviewReceipt>(`/api/security-master/${encodeURIComponent(securityId)}/revisions/${encodeURIComponent(revisionId)}/impact-preview`, { asOf }, { allowDevelopmentFallback: false }).then(receipt => {
    assertReceipt(receipt);
    if (receipt.securityId.toLowerCase() !== securityId.toLowerCase() || receipt.revisionId.toLowerCase() !== revisionId.toLowerCase()) throw new Error("Impact evidence belongs to another proposal.");
    if (expectedFundProfileId && receipt.fundProfileId !== expectedFundProfileId) throw new Error("Impact evidence does not match the draft's retained fund profile.");
    return receipt;
  });
}
export function getSecurityImpactPreview(receiptId: string, signal?: AbortSignal): Promise<SecurityImpactPreviewReceipt> {
  return apiGetJson<SecurityImpactPreviewReceipt>(`/api/security-master/impact-previews/${encodeURIComponent(receiptId)}`, { signal, allowDevelopmentFallback: false }).then(receipt => {
    assertReceipt(receipt);
    if (receipt.contentSha256 !== receiptId) throw new Error("Impact receipt identity does not match the requested evidence.");
    return receipt;
  });
}

function assertReceipt(receipt: SecurityImpactPreviewReceipt): void {
  if (!receipt || !/^[0-9a-f]{64}$/.test(receipt.contentSha256) || !/^[0-9a-f]{64}$/.test(receipt.dependencyFingerprint)
    || !receipt.securityId || !receipt.revisionId || !Number.isSafeInteger(receipt.canonicalVersion)
    || !receipt.books || !receipt.reports || !Array.isArray(receipt.periods) || !Array.isArray(receipt.issues))
    throw new Error("Impact evidence has missing or inconsistent retained authority.");
}

export interface SecurityCashFlowWindow {
  changedDates: number;
  interestDelta: number;
  principalDelta: number;
}
export interface SecurityCashFlowTiming {
  currency: string;
  assetClass: string;
  economicDate: string;
  proposedEffectiveFrom: string;
  earlier: SecurityCashFlowWindow;
  onDate: SecurityCashFlowWindow;
  later: SecurityCashFlowWindow;
  peakPrincipalDelta: number;
  peakDate?: string | null;
  beforeKnownAt?: string | null;
  afterKnownAt?: string | null;
  factorChanges: { effectiveDate: string; before?: number | null; after?: number | null }[];
}
export interface SecurityAccrualWindow { start?: string | null; end?: string | null }

/** Exact decimal strings from the comparison. Never round or sum these in JavaScript. */
export interface SecurityWindowInterest {
  interest: string;
  hasUnsegmentedInterest: boolean;
  segments: {
    start: string;
    end: string;
    referencePrincipal: string;
    unroundedInterestAmount: string;
    factor: string;
    factorAfter: string;
  }[];
}

export interface SecurityInterestChange {
  window: SecurityAccrualWindow;
  before?: SecurityWindowInterest | null;
  after?: SecurityWindowInterest | null;
}

/** One payment date of a bond or pool correction's retained Before/After comparison (Security Master Priority 4, C3). */
export interface SecurityCashFlowPeriodDiff {
  paymentDate: string;
  accrualStart?: string | null;
  accrualEnd?: string | null;
  beforeInterest?: number | null;
  afterInterest?: number | null;
  interestDelta: number;
  beforePrincipal?: number | null;
  afterPrincipal?: number | null;
  principalDelta: number;
  /** Decimal strings from the server. Older comparisons cannot be scored exactly. */
  exactInterestDelta?: string;
  exactPrincipalDelta?: string;
  change: "Unchanged" | "Changed" | "Added" | "Removed";
  /** Legacy schedule cutoff flag. Never use as settlement evidence. */
  paid: boolean;
  interestChanges?: SecurityInterestChange[];
  beforeAccruals?: SecurityAccrualWindow[];
  afterAccruals?: SecurityAccrualWindow[];
  cumulativePrincipalDelta?: number;
}
export interface SecurityCashFlowReceiptDiff {
  receiptId: string;
  status: "Available" | "NotBond" | "Unavailable" | "MarketInputsDiffer";
  reason?: string | null;
  asOf: string;
  periods: SecurityCashFlowPeriodDiff[];
  totalInterestDelta: number;
  totalPrincipalDelta: number;
  changedPeriodCount: number;
  timing?: SecurityCashFlowTiming | null;
}
/** Read-only; derived from the retained receipt on the server, so the receipt's digest is unchanged. */
export function getSecurityCashFlowDiff(receiptId: string, signal?: AbortSignal): Promise<SecurityCashFlowReceiptDiff> {
  return apiGetJson<SecurityCashFlowReceiptDiff>(`/api/security-master/impact-previews/${encodeURIComponent(receiptId)}/cash-flow-diff`, { signal, allowDevelopmentFallback: false }).then(diff => {
    if (!diff || diff.receiptId !== receiptId || !Array.isArray(diff.periods)) throw new Error("Cash-flow comparison does not match the requested evidence.");
    return diff;
  });
}

export interface SecurityImpactReportReferences {
  receiptId: string;
  lines: { reportId: string; period: string; version: number; lineKey: string; evidenceId: string }[];
  unknownImpact: string[];
}

export async function getImpactReportReferences(receiptId: string, signal: AbortSignal) {
  const result = await apiGetJson<SecurityImpactReportReferences>(
    `/api/security-master/impact-previews/${encodeURIComponent(receiptId)}/report-references`,
    { signal, allowDevelopmentFallback: false }
  );
  if (result?.receiptId !== receiptId || !Array.isArray(result.lines) || !Array.isArray(result.unknownImpact)
    || result.lines.some(line => !line?.reportId || !line.lineKey || !line.evidenceId || !line.period || !Number.isSafeInteger(line.version)))
    throw new Error("Invalid report reference evidence.");
  return result;
}
