/**
 * View model for retrieving an archived market-data partition back to its original location.
 *
 * Retrieval is two steps: a read-only preview that re-hashes the archive and names where the copy
 * would go, then an authorized retrieval bound to the receipt the operator reviewed. The host never
 * overwrites an existing file and never removes the archive.
 */

import type {
  MarketDataArchiveIntegrityItem,
  MarketDataArchiveRetrievalPreview,
  MarketDataArchiveRetrievalRequest,
  MarketDataArchiveRetrievalResult
} from "@/types/market-data-lifecycle.types";

export type ArchiveRetrievalTone = "info" | "success" | "warning" | "danger";

export interface ArchiveRetrievalMessage {
  tone: ArchiveRetrievalTone;
  title: string;
  detail: string;
}

/**
 * Offer retrieval only where it can help: the archive verified and the original is gone. Anything
 * else is either already available or cannot be shown to be the archived data.
 */
export function canOfferArchiveRetrieval(item: MarketDataArchiveIntegrityItem): boolean {
  return item.status === "Verified" && !item.sourceStillPresent;
}

export function archiveRetrievalReadinessLabel(readiness: string): string {
  switch (readiness) {
    case "Retrievable":
      return "Can be retrieved";
    case "AlreadyAvailable":
      return "Already in place";
    case "NoArchiveRecorded":
      return "No archive recorded";
    case "ArchiveMissing":
      return "Archived copy missing";
    case "ArchiveAltered":
      return "Archive changed since archived";
    case "ArchiveUnreadable":
      return "Archive cannot be read";
    case "ArchiveUnverifiable":
      return "Archive was not verified";
    case "DestinationNotPermitted":
      return "Original location not permitted";
    case "UnsupportedRepresentation":
      return "Original format not supported";
    default:
      return readiness;
  }
}

/** The request can be sent only for a retrievable preview with a receipt and a non-empty reason. */
export function buildArchiveRetrievalRequest(
  preview: MarketDataArchiveRetrievalPreview,
  reason: string
): MarketDataArchiveRetrievalRequest | null {
  const trimmed = reason.trim();
  if (!preview.canRetrieve || !preview.receiptId || trimmed.length === 0) {
    return null;
  }
  return { logicalPath: preview.logicalPath, expectedReceiptId: preview.receiptId, reason: trimmed };
}

export function describeArchiveRetrievalResult(result: MarketDataArchiveRetrievalResult): ArchiveRetrievalMessage {
  switch (result.status) {
    case "Retrieved":
      return {
        tone: "success",
        title: `Retrieved to ${result.destinationRelativePath ?? "its original location"}`,
        detail: `${result.explanation} Receipt ${result.retrievalId ?? "recorded"}.`
      };
    case "StalePreview":
      return {
        tone: "warning",
        title: "The archive record changed; nothing was retrieved",
        detail: "Review the new preview before retrieving."
      };
    case "Refused":
      return { tone: "warning", title: "Retrieval was refused; nothing was written", detail: result.explanation };
    default:
      return { tone: "danger", title: "Retrieval did not complete", detail: result.explanation };
  }
}
