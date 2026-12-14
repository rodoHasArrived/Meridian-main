/**
 * View model for the storage-use-by-class section of Data → Storage assurance.
 *
 * The host lists file sizes under the storage root and its tiers and groups them by what the files
 * hold. Financial and operational records are reported apart from market data because market-data
 * retention never deletes them. A partition in more than one tier is one logical partition; its
 * other copies are reported, not asserted equal.
 */

import { formatCount, formatPercent } from "@/lib/format";
import { formatBytes } from "@/screens/data-operations-maintenance.view-model";
import type { StorageUsageClass, StorageUsageReport } from "@/types/market-data-lifecycle.types";

export interface StorageUsageClassRow {
  key: string;
  label: string;
  description: string;
  bytesLabel: string;
  share: string;
  filesLabel: string;
  contributors: string;
}

export interface StorageUsageSummary {
  headline: string;
  detail: string;
}

export function storageClassLabel(informationClass: string): string {
  switch (informationClass) {
    case "MarketData":
      return "Market data";
    case "FinancialAndOperationalRecords":
      return "Financial and operational records";
    case "LifecycleEvidence":
      return "Lifecycle evidence";
    case "WriteAheadLog":
      return "Write-ahead logs";
    case "SystemState":
      return "System state";
    case "Unclassified":
      return "Other files in the market-data area";
    default:
      return informationClass;
  }
}

export function summarizeStorageUsage(report: StorageUsageReport): StorageUsageSummary {
  const market = report.marketData;
  const copies = market.multiTierPartitions > 0
    ? ` ${market.multiTierPartitions} partition${market.multiTierPartitions === 1 ? " is" : "s are"} stored in more than one tier (${formatBytes(market.additionalCopyBytes)} in additional copies).`
    : "";
  return {
    headline: `${formatBytes(report.totalBytes)} in ${formatCount(report.totalFiles)} files${report.truncated ? " (measurement stopped early; totals are lower bounds)" : ""}`,
    detail: `${formatCount(market.logicalPartitions)} market-data partition${market.logicalPartitions === 1 ? "" : "s"}.${copies}`
  };
}

/** Classes with stored files, largest first, with their share of the total. */
export function storageUsageRows(report: StorageUsageReport): StorageUsageClassRow[] {
  return report.classes
    .filter((usage) => usage.files > 0)
    .map((usage) => toRow(usage, report.totalBytes));
}

function toRow(usage: StorageUsageClass, total: number): StorageUsageClassRow {
  return {
    key: usage.informationClass,
    label: storageClassLabel(usage.informationClass),
    description: usage.description,
    bytesLabel: formatBytes(usage.bytes),
    share: formatPercent(total > 0 ? (usage.bytes / total) * 100 : 0, { minimumFractionDigits: 1, maximumFractionDigits: 1 }),
    filesLabel: `${formatCount(usage.files)} file${usage.files === 1 ? "" : "s"}`,
    contributors: usage.contributors.slice(0, 5).map((bucket) => `${bucket.name} ${formatBytes(bucket.bytes)}`).join(" · ")
  };
}
