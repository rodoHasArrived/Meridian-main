import type { ReferenceDataEndpointProbeResult } from "@/lib/api";
import type { ApiErrorDisplay } from "@/lib/api-errors";
import type { SecurityMasterChangeHistoryItem } from "@/lib/api/security-master-workbench.api";
import { formatDateTimeLabel, toDomId } from "./accounting-screen.formatting";
import { normalizeApiErrorDisplay } from "./accounting-screen.view-model.shared";
import type {
  SecurityConflictActionViewModel,
  SecurityConflictResolution,
  SecurityIdentityAliasRowViewModel,
  SecurityIdentityDrillInViewState,
  SecurityIdentityIdentifierRowViewModel,
  ReferenceDataEndpointRowViewModel,
  SecurityScheduleDetailFieldViewModel,
  SecurityScheduleEventType,
  SecuritySchedulePostingStatus,
} from "./accounting-screen.view-model";
import type { SecurityAliasEntry, SecurityIdentifierEntry, SecurityMasterConflict } from "@/types";
import { formatUtcDate, VALUE_STATE_LABELS } from "@/lib/format";

interface ReferenceDataRoutePostureCounts {
  totalCount: number;
  readyCount: number;
  reviewCount: number;
  deferredCount: number;
  blockedCount: number;
  deferredOrBlockedCount: number;
}

export function summarizeReferenceDataRoutes(endpoints: ReferenceDataEndpointProbeResult[]): ReferenceDataRoutePostureCounts {
  return endpoints.reduce<ReferenceDataRoutePostureCounts>((counts, endpoint) => {
    counts.totalCount += 1;
    if (endpoint.status === "Ready") {
      counts.readyCount += 1;
    } else if (endpoint.status === "Deferred") {
      counts.deferredCount += 1;
      counts.deferredOrBlockedCount += 1;
    } else if (endpoint.status === "Blocked") {
      counts.blockedCount += 1;
      counts.deferredOrBlockedCount += 1;
    } else {
      // Empty, Missing, and Error all require operator review. Treat unknown
      // runtime statuses the same way so the visible buckets always reconcile.
      counts.reviewCount += 1;
    }
    return counts;
  }, {
    totalCount: 0,
    readyCount: 0,
    reviewCount: 0,
    deferredCount: 0,
    blockedCount: 0,
    deferredOrBlockedCount: 0
  });
}

export function buildSecurityConflictAction(
  conflict: SecurityMasterConflict,
  resolution: SecurityConflictResolution,
  label: string,
  enabled: boolean,
  variant: "outline" | "ghost",
  disabledReason: string | null
): SecurityConflictActionViewModel {
  const choice =
    resolution === "AcceptA"
      ? `${conflict.providerA} value ${formatSecurityReferenceValue(conflict.valueA)}`
      : resolution === "AcceptB"
        ? `${conflict.providerB} value ${formatSecurityReferenceValue(conflict.valueB)}`
        : "no provider value";
  const baseAriaLabel = resolution === "Dismiss"
    ? `Dismiss identifier conflict ${conflict.conflictId} on ${conflict.fieldPath}`
    : `Resolve identifier conflict ${conflict.conflictId} on ${conflict.fieldPath} with ${choice}`;

  return {
    resolution,
    label,
    ariaLabel: enabled || !disabledReason ? baseAriaLabel : `${baseAriaLabel}. Disabled: ${disabledReason}`,
    variant,
    disabled: !enabled,
    disabledReason: enabled ? null : disabledReason
  };
}

export function buildSecurityIdentityIdentifierRow(
  identifier: SecurityIdentifierEntry
): SecurityIdentityIdentifierRowViewModel {
  const providerLabel = presentSecurityProvider(identifier.provider);
  const primaryLabel = identifier.isPrimary ? "Primary" : "Secondary";
  const validRangeLabel = formatSecurityDateRange(identifier.validFrom, identifier.validTo);

  return {
    ...identifier,
    rowId: `identifier-${toDomId(`${identifier.kind}-${identifier.value}`)}`,
    providerLabel,
    primaryLabel,
    primaryBadgeVariant: identifier.isPrimary ? "success" : "outline",
    validRangeLabel,
    ariaLabel: `${identifier.kind} ${identifier.value}, ${primaryLabel}, provider ${providerLabel}, valid ${validRangeLabel}`
  };
}

export function buildSecurityIdentityAliasRow(alias: SecurityAliasEntry): SecurityIdentityAliasRowViewModel {
  const providerLabel = presentSecurityProvider(alias.provider);
  const enabledLabel = alias.isEnabled ? "Enabled" : "Disabled";
  const validRangeLabel = formatSecurityDateRange(alias.validFrom, alias.validTo);

  return {
    ...alias,
    rowId: `alias-${toDomId(alias.aliasId)}`,
    providerLabel,
    enabledLabel,
    enabledBadgeVariant: alias.isEnabled ? "success" : "warning",
    validRangeLabel,
    createdLabel: formatSecurityDate(alias.createdAt),
    reasonText: alias.reason?.trim() || "No alias reason recorded.",
    ariaLabel: `${alias.aliasKind} ${alias.aliasValue}, ${enabledLabel}, scope ${alias.scope}, provider ${providerLabel}, valid ${validRangeLabel}`
  };
}

export function statusBadgeVariantForSecurityIdentity(
  status: string | null | undefined
): SecurityIdentityDrillInViewState["statusBadgeVariant"] {
  const normalized = status?.trim().toLowerCase();
  if (normalized === "active") {
    return "success";
  }

  if (normalized === "pending" || normalized === "inactive" || normalized === "deactivated") {
    return "warning";
  }

  return "outline";
}

export function formatSecurityReferenceValue(value: string): string {
  return value.length > 8 ? `${value.substring(0, 8)}...` : value;
}

export function formatSecurityDate(value: string | null | undefined): string {
  if (!value) {
    return VALUE_STATE_LABELS.unavailable;
  }

  const date = new Date(value);
  return Number.isNaN(date.getTime())
    ? value
    : formatUtcDate(date);
}

export function formatSecurityDateRange(from: string | null | undefined, to: string | null | undefined): string {
  return `${formatSecurityDate(from)} – ${to ? formatSecurityDate(to) : "active"}`;
}

function presentSecurityProvider(value: string | null | undefined): string {
  const provider = value?.trim();
  if (!provider) {
    return VALUE_STATE_LABELS.unavailable;
  }

  return /fixture|screenshot/i.test(provider) ? "Meridian demo data" : provider;
}

export function formatConflictDate(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime())
    ? value
    : formatUtcDate(date);
}

export function formatSecurityConflictField(value: string): string {
  const segments = value.split(".").filter(Boolean);
  const fieldName = segments.at(-1) ?? value;
  if (segments[0]?.toLowerCase() === "identifiers") {
    return `${fieldName.toUpperCase()} identifier`;
  }

  const words = fieldName
    .replace(/[_-]+/g, " ")
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .trim()
    .toLowerCase();
  return words ? `${words.charAt(0).toUpperCase()}${words.slice(1)}` : "Identifier conflict";
}

export function formatFinanceFacingSourceSummary(summary: string, errorSummary?: string | null): string {
  const source = errorSummary?.trim() || summary.trim();
  const normalized = source
    .replace(/\b(GET|POST|PUT|PATCH|DELETE)\b\s+/gi, "")
    .replace(/\bendpoint\b/gi, "source")
    .replace(/\bpayload\b/gi, "record set")
    .replace(/\bDTO\b/g, "record")
    .replace(/\bbackend\b/gi, "service")
    .replace(/\s+/g, " ")
    .trim();

  return normalized || "Reference data source status is available for review.";
}

export function referenceDataStatusLabel(status: ReferenceDataEndpointProbeResult["status"]): string {
  const labels: Record<ReferenceDataEndpointProbeResult["status"], string> = {
    Ready: "Ready",
    Empty: "Empty",
    Missing: "Missing",
    Blocked: "Blocked",
    Error: "Error",
    Deferred: "Deferred"
  };

  return labels[status];
}

export function referenceDataStatusBadgeVariant(
  status: ReferenceDataEndpointProbeResult["status"]
): ReferenceDataEndpointRowViewModel["statusBadgeVariant"] {
  if (status === "Ready") {
    return "success";
  }

  if (status === "Error" || status === "Blocked") {
    return "danger";
  }

  if (status === "Empty" || status === "Missing") {
    return "warning";
  }

  return "outline";
}

export function referenceDataStatusTone(status: ReferenceDataEndpointProbeResult["status"]): SecurityScheduleDetailFieldViewModel["tone"] {
  if (status === "Ready") {
    return "success";
  }

  if (status === "Error" || status === "Blocked") {
    return "danger";
  }

  if (status === "Empty" || status === "Missing" || status === "Deferred") {
    return "warning";
  }

  return "default";
}

export function formatSecurityScheduleEventType(eventType: SecurityScheduleEventType): string {
  const labels: Record<string, string> = {
    Coupon: "Coupon",
    Principal: "Principal",
    Paydown: "Paydown",
    Maturity: "Maturity",
    Call: "Call",
    Put: "Holder put",
    CallNoticeDeadline: "Issuer call notice deadline",
    PutNoticeDeadline: "Holder put notice deadline",
    Distribution: "Distribution",
    FactorUpdate: "Factor update"
  };

  return labels[eventType] ?? eventType;
}

export function formatSecuritySchedulePostingStatus(status: SecuritySchedulePostingStatus): string {
  const labels: Record<string, string> = {
    Posted: "Posted",
    Pending: "Pending",
    Variance: "Variance review",
    Forecast: "Forecast"
  };

  return labels[status] ?? status;
}

/** How a change-history entry relates to valid time (ADR-034). */
export type SecurityChangeHistoryValidity = "bounded" | "open" | "superseded" | "none";

export interface SecurityChangeHistoryRowViewModel {
  rowId: string;
  changeId: string;
  streamVersion: number;
  changedAtLabel: string;
  eventLabel: string;
  versionLabel: string;
  validFromLabel: string;
  validToLabel: string;
  validity: SecurityChangeHistoryValidity;
  actorLabel: string;
  changedFieldsLabel: string;
  summary: string;
  ariaLabel: string;
}

export interface SecurityChangeHistoryViewState {
  securityId: string;
  title: string;
  description: string;
  tableLabel: string;
  tableCaption: string;
  rows: SecurityChangeHistoryRowViewModel[];
  emptyText: string;
  loadingText: string | null;
  errorText: string | null;
  errorDetails: string[];
  hasRows: boolean;
  statusAnnouncement: string;
}

/**
 * Valid-to text for one change-history entry: "superseded by vN" when a later same-valid-from
 * recording replaced it (it governs no period), the exclusive end as known now, "open" while it
 * still governs, or a dash for entries without valid time (staged edits, lifecycle actions).
 */
export function describeSecurityChangeValidTo(
  item: Pick<SecurityMasterChangeHistoryItem, "validFromUtc" | "validToUtc" | "supersededByStreamVersion" | "assertsTerms">
): { label: string; validity: SecurityChangeHistoryValidity } {
  if (item.supersededByStreamVersion !== null && item.supersededByStreamVersion !== undefined) {
    return { label: `superseded by v${item.supersededByStreamVersion}`, validity: "superseded" };
  }

  if (item.assertsTerms === false) {
    return { label: "identity only", validity: "none" };
  }

  if (item.validToUtc) {
    return { label: formatDateTimeLabel(item.validToUtc), validity: "bounded" };
  }

  return item.validFromUtc ? { label: "open", validity: "open" } : { label: VALUE_STATE_LABELS.unavailable, validity: "none" };
}

export function buildSecurityChangeHistoryRow(item: SecurityMasterChangeHistoryItem): SecurityChangeHistoryRowViewModel {
  const validTo = describeSecurityChangeValidTo(item);
  const validFromLabel = item.validFromUtc ? formatDateTimeLabel(item.validFromUtc) : VALUE_STATE_LABELS.unavailable;
  const changedAtLabel = formatDateTimeLabel(item.changedAtUtc);
  const changedFieldsLabel = item.changedFieldsSummary?.trim()
    || (item.changedFields?.length ? item.changedFields.join(", ") : VALUE_STATE_LABELS.unavailable);
  const actorLabel = item.actor?.trim() || VALUE_STATE_LABELS.unavailable;
  const versionLabel = `v${item.streamVersion}`;

  return {
    rowId: `change-${toDomId(`${item.streamVersion}-${item.changeId}`)}`,
    changeId: item.changeId,
    streamVersion: item.streamVersion,
    changedAtLabel,
    eventLabel: item.eventType,
    versionLabel,
    validFromLabel,
    validToLabel: validTo.label,
    validity: validTo.validity,
    actorLabel,
    changedFieldsLabel,
    summary: item.summary,
    ariaLabel: `${item.eventType} ${versionLabel} recorded ${changedAtLabel} by ${actorLabel}; valid from ${validFromLabel} to ${validTo.label}; changed ${changedFieldsLabel}`
  };
}

/** Newest recording first, matching the WPF History tab ordering. */
export function buildSecurityChangeHistoryRows(
  changeHistory: SecurityMasterChangeHistoryItem[] | null | undefined
): SecurityChangeHistoryRowViewModel[] {
  return [...(changeHistory ?? [])]
    .sort((left, right) => {
      const byTime = Date.parse(right.changedAtUtc) - Date.parse(left.changedAtUtc);
      return Number.isNaN(byTime) || byTime === 0 ? right.streamVersion - left.streamVersion : byTime;
    })
    .map(buildSecurityChangeHistoryRow);
}

export function buildSecurityChangeHistoryViewState({
  securityId,
  changeHistory,
  loading = false,
  error = null
}: {
  securityId: string | null;
  changeHistory: SecurityMasterChangeHistoryItem[] | null | undefined;
  loading?: boolean;
  error?: string | ApiErrorDisplay | null;
}): SecurityChangeHistoryViewState {
  const normalizedError = normalizeApiErrorDisplay(error);
  const errorText = normalizedError?.summary ?? null;
  const displaySecurityId = securityId ?? "selected security";
  const rows = buildSecurityChangeHistoryRows(changeHistory);
  const count = rows.length;

  return {
    securityId: displaySecurityId,
    title: "Change history",
    description: `Recorded changes for ${displaySecurityId}, with the valid-time period each economic event governs.`,
    tableLabel: `Change history for ${displaySecurityId}`,
    tableCaption: `Change history for ${displaySecurityId}, newest recording first; valid to is the period end as known now.`,
    rows,
    emptyText: `No change history is recorded for ${displaySecurityId}.`,
    loadingText: loading ? "Loading change history..." : null,
    errorText,
    errorDetails: normalizedError?.details ?? [],
    hasRows: count > 0,
    statusAnnouncement: errorText
      ? `Change history error: ${errorText}`
      : loading
        ? `Loading change history for ${displaySecurityId}.`
        : count > 0
          ? `${count} change ${count === 1 ? "entry" : "entries"} loaded for ${displaySecurityId}.`
          : ""
  };
}
