import { apiGetJson, apiPostJson } from "@/lib/api";
import { fromISO } from "@/lib/local-date";
import { decodeImpactReceipt, matchesImpactInstant } from "@/lib/security-impact-evidence";

export interface SecurityImpactIssue { code: string; reason: string }
export interface SecurityImpactProjection {
  modelVersion: string;
  contentSha256?: string;
  security?: SecurityImpactTerms;
  projection: {
    securityId?: string;
    schedule: Array<Record<string, unknown>>;
    isNormalizedPer100?: boolean;
    blockedReason?: string | null;
    blocker?: { code: string; reason?: string; message?: string } | null;
  };
}
/** Fields carried by each retained SecurityDetailDto. Older receipts can lack the two snapshots. */
export interface SecurityImpactTerms {
  securityId?: string;
  version?: number;
  displayName?: string;
  currency?: string;
  effectiveFrom?: string;
  effectiveTo?: string | null;
  assetSpecificTerms: Record<string, unknown>;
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
  previousTerms?: SecurityImpactTerms;
  proposedTerms?: SecurityImpactTerms;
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
    if (!matchesImpactInstant(receipt.asOf, asOf)) throw new Error("Impact evidence does not match the requested economic date.");
    return receipt;
  });
}
export function getSecurityImpactPreview(receiptId: string, signal?: AbortSignal): Promise<SecurityImpactPreviewReceipt> {
  if (!/^[0-9a-f]{64}$/.test(receiptId)) return Promise.reject(new Error("Invalid impact receipt identity."));
  return apiGetJson<SecurityImpactPreviewReceipt>(`/api/security-master/impact-previews/${encodeURIComponent(receiptId)}`,
    { signal, allowDevelopmentFallback: false, requireCompleteResponse: true, decodeJson: decodeImpactReceipt }).then(receipt => {
    assertReceipt(receipt);
    if (receipt.contentSha256 !== receiptId) throw new Error("Impact receipt identity does not match the requested evidence.");
    assertReviewEvidence(receipt);
    return receipt;
  });
}

/** A partial coverage finding is valid evidence. An unreadable response must never count as inspected. */
function assertReviewEvidence(receipt: SecurityImpactPreviewReceipt) {
  const { books, periods, reports, securityId, canonicalVersion } = receipt;
  const text = (value: unknown): value is string => typeof value === "string" && value.trim().length > 0;
  const coverage = (value: string) => ["Complete", "Partial", "Unavailable"].includes(value);
  const issues = (values: SecurityImpactIssue[]) => Array.isArray(values) && values.every(item => text(item?.code) && text(item.reason));
  if (!text(securityId) || !text(receipt.revisionId) || !text(receipt.asOf) || !text(receipt.capturedAt)
    || !coverage(books.completeness) || !coverage(reports.completeness) || !text(books.basis)
    || !Array.isArray(books.bookIds) || !books.bookIds.every(text) || !Array.isArray(reports.runIds) || !reports.runIds.every(text)
    || !issues(books.issues) || !issues(reports.issues) || !issues(receipt.issues)
    || !periods.every(period => text(period?.periodId) && books.bookIds.includes(period.bookId)
      && (period.status == null || typeof period.status === "string")
      && Number.isSafeInteger(period.version) && fromISO(period.startDate) && fromISO(period.endDate) && period.startDate <= period.endDate)
    || [receipt.before, receipt.after].some(side => side != null && (!text(side.modelVersion) || !Array.isArray(side.projection?.schedule)
      || (side.projection.securityId != null && side.projection.securityId.toLowerCase() !== securityId.toLowerCase())))) {
    throw new Error("The retained impact coverage is incomplete or inconsistent.");
  }
  for (const terms of [receipt.previousTerms, receipt.proposedTerms, receipt.before?.security, receipt.after?.security]) {
    if (terms && ((terms.securityId != null && terms.securityId.toLowerCase() !== securityId.toLowerCase())
      || (terms.version != null && terms.version !== canonicalVersion))) {
      throw new Error("The retained terms belong to another instrument or canonical version.");
    }
  }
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
  return apiGetJson<SecurityCashFlowReceiptDiff>(`/api/security-master/impact-previews/${encodeURIComponent(receiptId)}/cash-flow-diff`,
    { signal, allowDevelopmentFallback: false, requireCompleteResponse: true }).then(diff => {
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
