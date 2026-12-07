import { formatNumber, formatPercent as formatSharedPercent, VALUE_STATE_LABELS } from "@/lib/format";
import type { SecurityIdentityDrillIn, SecurityMasterEntry } from "@/types";
import type { SourceAgreementDisagreement, SourceAgreementEventType, SourceAgreementResponse, SourceAgreementStatus } from "@/types/source-agreement.types";

export const SOURCE_AGREEMENT_EVENT_TYPES: readonly SourceAgreementEventType[] = ["Trade", "Quote"];

export function readSourceAgreementEventType(value: string | null): SourceAgreementEventType {
  return value === "Quote" ? "Quote" : "Trade";
}

/** Today's calendar date in UTC: the comparison monitor buckets observations by UTC date. */
export function utcToday(now: Date = new Date()): string {
  return now.toISOString().slice(0, 10);
}

export function readSourceAgreementDate(value: string | null, now: Date = new Date()): string {
  return value && /^\d{4}-\d{2}-\d{2}$/.test(value) && !Number.isNaN(Date.parse(`${value}T00:00:00Z`)) ? value : utcToday(now);
}

export interface MarketDataTicker {
  value: string;
  provenance: string;
}

/**
 * Market-data observations are keyed by ticker text, not by Security Master identity. Only tickers
 * the Security Master records for this instrument, and that are in force on `asOf`, are offered.
 */
export function marketDataTickers(identity: SecurityIdentityDrillIn | null, entry: SecurityMasterEntry, asOf: Date = new Date()): MarketDataTicker[] {
  const tickers = new Map<string, MarketDataTicker>();
  const day = asOf.toISOString().slice(0, 10);
  for (const identifier of identity?.identifiers ?? []) {
    if (identifier.kind !== "Ticker" || !identifier.value?.trim()) continue;
    const from = identifier.validFrom?.slice(0, 10);
    const to = identifier.validTo?.slice(0, 10);
    if ((from && from > day) || (to && to < day)) continue;
    const value = identifier.value.trim().toUpperCase();
    if (!tickers.has(value)) {
      tickers.set(value, { value, provenance: `Security Master ticker${identifier.isPrimary ? " (primary)" : ""}${identifier.provider ? ` · ${identifier.provider}` : ""}` });
    }
  }
  const primaryKind = entry.classification.primaryIdentifierKind;
  const primaryValue = entry.classification.primaryIdentifierValue?.trim().toUpperCase();
  if (tickers.size === 0 && primaryKind === "Ticker" && primaryValue) {
    tickers.set(primaryValue, { value: primaryValue, provenance: "Security Master primary identifier (ticker)" });
  }
  return [...tickers.values()];
}

export interface SourceAgreementStatusPresentation {
  label: string;
  badge: "success" | "warning" | "danger" | "outline";
  /** What the operator can conclude, stated without implying correctness. */
  meaning: string;
}

const STATUS_PRESENTATION: Record<SourceAgreementStatus, SourceAgreementStatusPresentation> = {
  "no-observations": { label: "No observations", badge: "outline", meaning: "Nothing was recorded to compare." },
  "single-source": { label: "Single source", badge: "outline", meaning: "One source cannot corroborate itself." },
  "no-concurrent-observations": { label: "Not compared", badge: "warning", meaning: "No pair of observations was compared, so agreement is unknown." },
  "within-tolerance": { label: "Within tolerance", badge: "success", meaning: "Sources agreed whenever they were compared. Agreement is not proof of correctness." },
  "disagreement-recorded": { label: "Disagreement recorded", badge: "danger", meaning: "Sources differed by more than tolerance. Values from this period need review before use." }
};

export function sourceAgreementStatus(status: SourceAgreementStatus): SourceAgreementStatusPresentation {
  return STATUS_PRESENTATION[status];
}

/** Ratio of the recorded relative difference to the tolerance it was judged against; null when either is missing. */
export function toleranceMultiple(row: SourceAgreementDisagreement): number | null {
  if (row.relativeDifferencePercent == null || row.tolerancePercent == null || row.tolerancePercent <= 0) return null;
  return row.relativeDifferencePercent / row.tolerancePercent;
}

/** Percent figures arrive already in percent units (5 means 5%); missing stays "Not available". */
export function formatPercent(value: number | null | undefined, digits = 4): string {
  return formatSharedPercent(value, { maximumFractionDigits: digits, fallback: VALUE_STATE_LABELS.unavailable });
}

export function formatToleranceMultiple(multiple: number | null): string {
  return multiple == null ? VALUE_STATE_LABELS.unavailable : `${formatNumber(multiple, { minimumFractionDigits: 1, maximumFractionDigits: 1 })}×`;
}

export function fieldLabel(field: string): string {
  return field === "BidPrice" ? "Bid" : field === "AskPrice" ? "Ask" : field;
}

/** Truncation is disclosed so a partial list is never mistaken for every recorded difference. */
export function disagreementCoverage(response: SourceAgreementResponse): string | null {
  const recorded = response.alertingDisagreementCount + response.informationalDifferenceCount;
  return response.disagreementsReturned < recorded
    ? `Showing ${response.disagreementsReturned} of ${recorded} recorded differences, alerts first and newest first.`
    : null;
}

export function utcTime(value: string): string {
  const parsed = Date.parse(value);
  return Number.isNaN(parsed) ? "Time not recorded" : `${new Date(parsed).toISOString().slice(11, 19)} UTC`;
}
