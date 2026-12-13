/**
 * View model for the archive integrity section of Data → Storage assurance.
 *
 * Tier migration records, for each market-data partition it archives, the hash of the payload it
 * verified. The host re-hashes the archived copies on request; this module turns that report into
 * operator wording. A verified hash shows the archived bytes are what was archived, not that the
 * original observations were correct.
 */

import type {
  MarketDataArchiveIntegrityItem,
  MarketDataArchiveIntegrityReport,
  MarketDataArchiveIntegrityStatus
} from "@/types/market-data-lifecycle.types";

export type ArchiveIntegrityTone = "default" | "success" | "warning" | "danger";

export interface ArchiveIntegritySummary {
  tone: ArchiveIntegrityTone;
  headline: string;
  detail: string;
}

export function archiveIntegrityStatusLabel(status: MarketDataArchiveIntegrityStatus | string): string {
  switch (status) {
    case "Verified":
      return "Matches archived hash";
    case "Missing":
      return "Archived copy missing";
    case "Altered":
      return "Changed since archived";
    case "Unreadable":
      return "Cannot be read";
    case "Unverifiable":
      return "Copied without verification";
    default:
      return status;
  }
}

export function archiveIntegrityStatusTone(status: MarketDataArchiveIntegrityStatus | string): ArchiveIntegrityTone {
  switch (status) {
    case "Verified":
      return "success";
    case "Missing":
    case "Altered":
    case "Unreadable":
      return "danger";
    case "Unverifiable":
      return "warning";
    default:
      return "default";
  }
}

/** One line for the section header: the worst finding first, never "all good" when something failed. */
export function summarizeArchiveIntegrity(report: MarketDataArchiveIntegrityReport): ArchiveIntegritySummary {
  const problems = report.missingCount + report.alteredCount + report.unreadableCount;
  const failed = report.failedTransitions.length;
  const checked = `${report.checkedCount} of ${report.archivedPartitionCount} archived partition${report.archivedPartitionCount === 1 ? "" : "s"} checked`;

  if (report.archivedPartitionCount === 0 && failed === 0) {
    return {
      tone: "default",
      headline: "No archived partitions recorded",
      detail: "Tier migration has not archived any market data on this host since receipts were kept."
    };
  }

  if (problems > 0) {
    const parts = [
      countPhrase(report.missingCount, "missing"),
      countPhrase(report.alteredCount, "changed since archived"),
      countPhrase(report.unreadableCount, "unreadable")
    ].filter((part): part is string => part !== null);
    return {
      tone: "danger",
      headline: `${problems} archived partition${problems === 1 ? "" : "s"} no longer match${problems === 1 ? "es" : ""} what was archived`,
      detail: `${parts.join(", ")}. ${checked}. Restore these from an independent backup before relying on them.`
    };
  }

  if (failed > 0 || report.unverifiableCount > 0) {
    const parts = [
      failed > 0 ? `${failed} migration${failed === 1 ? "" : "s"} did not complete` : null,
      countPhrase(report.unverifiableCount, "copied without verification")
    ].filter((part): part is string => part !== null);
    return {
      tone: "warning",
      headline: `${report.verifiedCount} verified; ${parts.join(", ")}`,
      detail: `${checked}. A failed migration leaves its original in place; nothing it wrote is an archive.`
    };
  }

  return {
    tone: "success",
    headline: `${report.verifiedCount} archived partition${report.verifiedCount === 1 ? "" : "s"} match their archived hash`,
    detail: `${checked}${report.truncated ? "; older archives were not checked" : ""}.`
  };
}

/** Problems first, then unverifiable copies, then verified, each newest first. */
export function orderArchiveIntegrityItems(items: MarketDataArchiveIntegrityItem[]): MarketDataArchiveIntegrityItem[] {
  const rank = (status: string) => (status === "Verified" ? 2 : status === "Unverifiable" ? 1 : 0);
  return [...items].sort((left, right) =>
    rank(left.status) - rank(right.status) || right.archivedAtUtc.localeCompare(left.archivedAtUtc));
}

export function describeArchivedScope(item: MarketDataArchiveIntegrityItem): string {
  const { symbol, eventType, periodStart, periodEnd } = item.scope;
  const what = [symbol ?? "Unidentified symbol", eventType].filter(Boolean).join(" ");
  const period = periodStart && periodEnd
    ? periodStart === periodEnd ? periodStart : `${periodStart} to ${periodEnd}`
    : "period unknown";
  return `${what} · ${period} · ${item.targetTier} tier`;
}

function countPhrase(count: number, label: string): string | null {
  return count > 0 ? `${count} ${label}` : null;
}
