import { equalExactDecimals } from "@/lib/exact-financial-value";
import { getJson } from "@/lib/api/http-client";
import type { SecurityImpactPreviewReceipt } from "./security-impact-preview.api";

interface ChangedTerm {
  termPath: string;
  referenceField: string;
  previousValue: string;
  proposedValue: string | null;
}

interface ResearchTermInput {
  securityId: string;
  streamVersion: number;
  alias: string;
  symbol: string;
  termPath: string;
  referenceField: string;
  sourceValue: string;
  engineValue: number;
}

export interface ResearchTermMatch {
  definitionId: string;
  definitionRevision: string;
  evidenceId: string;
  recordedAt: string;
  inputs: ResearchTermInput[];
}

export interface SecurityResearchLineage {
  receiptId: string;
  securityId: string;
  canonicalVersion: number;
  scannedRecords: number;
  unknownRecords: number;
  truncated: boolean;
  nextCursor?: string | null;
  changedTerms: ChangedTerm[];
  matches: ResearchTermMatch[];
}

export async function getSecurityResearchLineage(receipt: SecurityImpactPreviewReceipt, signal: AbortSignal, cursor: string | null = null) {
  const result = await getJson<SecurityResearchLineage>(
    `/api/security-master/impact-previews/${encodeURIComponent(receipt.contentSha256)}/research-lineage${cursor ? `?cursor=${encodeURIComponent(cursor)}` : ""}`,
    { signal, allowDevelopmentFallback: false }
  );
  if (result?.receiptId !== receipt.contentSha256 || result.securityId?.toLowerCase() !== receipt.securityId.toLowerCase()
    || result.canonicalVersion !== receipt.canonicalVersion || !Array.isArray(result.matches)
    || !Array.isArray(result.changedTerms) || !result.changedTerms.every(term => term?.termPath && term.referenceField &&
      typeof term.previousValue === "string" && (term.proposedValue === null || typeof term.proposedValue === "string"))
    || typeof result.truncated !== "boolean" || (result.nextCursor != null && (typeof result.nextCursor !== "string" || !result.nextCursor || result.nextCursor === cursor))
    || !Number.isSafeInteger(result.scannedRecords) || result.scannedRecords < 0
    || !Number.isSafeInteger(result.unknownRecords) || result.unknownRecords < 0
    || result.unknownRecords > result.scannedRecords)
    throw new Error("Research coverage does not match this impact receipt.");
  for (const match of result.matches) {
    if (!match?.definitionId || !match.definitionRevision || !match.evidenceId || !match.recordedAt
      || !Array.isArray(match.inputs) || !match.inputs.length
      || !match.inputs.every(input => input.securityId?.toLowerCase() === result.securityId.toLowerCase()
        && input.streamVersion === result.canonicalVersion && typeof input.sourceValue === "string"
        && Number.isFinite(input.engineValue) && result.changedTerms.some(term =>
          term.termPath === input.termPath && term.referenceField === input.referenceField && equalExactDecimals(term.previousValue, input.sourceValue))))
      throw new Error("Research input evidence does not identify the selected terms.");
  }
  return result;
}

export interface PublishedImpact {
  revisionId: string;
  receiptId: string;
  canonicalVersion: number;
  fieldPath: string | null;
  publishedAt: string;
}

export async function getPublishedSecurityImpacts(securityId: string, signal: AbortSignal, beforeReceiptId?: string) {
  const rows = await getJson<PublishedImpact[]>(
    `/api/security-master/${encodeURIComponent(securityId)}/published-impacts${beforeReceiptId ? `?beforeReceiptId=${encodeURIComponent(beforeReceiptId)}` : ""}`,
    { signal, allowDevelopmentFallback: false }
  );
  if (!Array.isArray(rows) || !rows.every(row => row?.revisionId && /^[0-9a-f]{64}$/.test(row.receiptId)
    && Number.isSafeInteger(row.canonicalVersion) && row.canonicalVersion > 0))
    throw new Error("Published correction history lacks verified receipt references.");
  return rows;
}
