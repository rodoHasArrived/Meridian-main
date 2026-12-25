import { getPromotionEvidenceReferenceKey, parsePromotionEvidenceReferences } from "./trading-screen.promotion-evidence";

const DRAFT_KEY = "DEPLOYMENT_DRAFT";

/** The deployment draft an evidence text cites, or null. */
export function citedDraftReference(evidenceText: string): string | null {
  return parsePromotionEvidenceReferences(evidenceText).find((reference) => getPromotionEvidenceReferenceKey(reference) === DRAFT_KEY) ?? null;
}

/**
 * The evidence text citing exactly `reference`, or no draft when it is null. An approval may
 * cite one draft, so an earlier citation is replaced; every other line is kept as it was typed.
 */
export function withDraftCitation(evidenceText: string, reference: string | null): string {
  const cited = citedDraftReference(evidenceText);
  const kept = cited === null
    ? evidenceText.trimEnd()
    : parsePromotionEvidenceReferences(evidenceText).filter((item) => getPromotionEvidenceReferenceKey(item) !== DRAFT_KEY).join("\n");
  return reference === null ? kept : [kept, reference].filter(Boolean).join("\n");
}
