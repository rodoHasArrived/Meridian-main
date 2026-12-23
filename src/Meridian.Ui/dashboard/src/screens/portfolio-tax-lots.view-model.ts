/**
 * Pure presentation for Portfolio → Tax lots. Every figure comes from a retained stage or from the server's
 * own comparison; a cost or date the source did not state renders as "Unknown", never as zero or today.
 */
import { isApiError } from "@/lib/api-errors";
import { formatAmountWithCode, formatCount, formatQuantity, pluralizeCount } from "@/lib/format";
import type { HoldingsStageSummary, RollForwardLineStatus } from "@/lib/api/account-activity.api";
import type { ExchangeIdentityBasis, HoldingsReconciliationStatus } from "@/lib/api/holdings-migration.api";
import type { LotComparisonReport, LotExchangeProfile, LotExchangeStage, LotMatchBasis, LotStageSummary, LotTieOutReport } from "@/lib/api/lot-exchange.api";
import {
  buildIdentityRows, formatAsOfDate, instrumentLineLabel, UNKNOWN_LABEL, type HoldingsMigrationErrorView
} from "@/screens/portfolio-holdings-migration.view-model";

/** Maps a failed call to an explicit state. The server's problem detail is shown verbatim. */
export function describeLotError(error: unknown, action: string): HoldingsMigrationErrorView {
  const title = `Could not ${action}`;
  if (!isApiError(error)) {
    return { kind: "unavailable", title, detail: error instanceof Error && error.message ? error.message : "The service did not respond. Try again.", tone: "danger" };
  }
  const detail = error.detail ?? error.message;
  if (error.status === 401 || error.status === 403) {
    return {
      kind: "forbidden", title: "Permission required", tone: "danger",
      detail: `You cannot ${action}. Tax lots require the Admin maintenance or Manage fund structure permission and a resolved tenant and company scope.`
    };
  }
  if (error.status === 404) return { kind: "notFound", title, detail: "There is no retained record with that id in this scope, or this host does not offer the feature.", tone: "warning" };
  if (error.status === 409) return { kind: "conflict", title, detail, tone: "warning" };
  if (error.status === 400 || error.status === 413 || error.status === 422) return { kind: "validation", title, detail, tone: "danger" };
  return { kind: "unavailable", title, detail, tone: "danger" };
}

// ---------------------------------------------------------------------------------------------
// URL state: identifiers and read parameters only. Restoring re-reads; it stages nothing.

export interface LotUrlState {
  profileId: string | null;
  stageId: string | null;
  holdingsStageId: string | null;
  compareStageId: string | null;
  matchBasis: LotMatchBasis | null;
  identityBasis: ExchangeIdentityBasis | null;
}

export function readLotUrlState(search: URLSearchParams): LotUrlState {
  const read = (key: string) => search.get(key)?.trim() || null;
  const match = read("matchBasis");
  const identity = read("identityBasis");
  return {
    profileId: read("profileId"),
    stageId: read("stageId"),
    holdingsStageId: read("holdingsStageId"),
    compareStageId: read("compareStageId"),
    matchBasis: match === "LotId" || match === "AcquisitionDate" ? match : null,
    identityBasis: identity === "SecurityMasterAsOf" || identity === "SecurityMasterAsOfOrCurrent" ? identity : null
  };
}

export function writeLotUrlState(search: URLSearchParams, state: Partial<LotUrlState>): URLSearchParams {
  const next = new URLSearchParams(search);
  for (const [key, value] of Object.entries(state)) {
    if (value) next.set(key, value); else next.delete(key);
  }
  return next;
}

// ---------------------------------------------------------------------------------------------
// Mapping profile editor

export interface LotFieldDefinition {
  field: string;
  label: string;
  required?: boolean;
  constant?: boolean;
}

/** Contract fields a profile may map, in canonical column order. The server validates every mapping. */
export const LOT_FIELDS: readonly LotFieldDefinition[] = [
  { field: "account_id", label: "Account", required: true, constant: true },
  { field: "as_of_date", label: "As-of date", required: true, constant: true },
  { field: "instrument_id_type", label: "Instrument identifier type", required: true, constant: true },
  { field: "instrument_id", label: "Instrument identifier", required: true },
  { field: "lot_id", label: "Lot id" },
  { field: "acquisition_date", label: "Acquisition date", required: true },
  { field: "holding_period_start", label: "Holding-period start" },
  { field: "quantity", label: "Open quantity", required: true },
  { field: "cost_per_unit", label: "Cost per unit" },
  { field: "cost_total", label: "Cost of the whole lot" },
  { field: "currency", label: "Currency", required: true, constant: true }
];

export const EMPTY_LOT_PROFILE: LotExchangeProfile = {
  profileId: "", sourceSystem: "", columns: {}, dateFormat: "yyyy-MM-dd", decimalConvention: "Point", constants: {}, delimiter: ","
};

/** The profile as sent: blank mappings are dropped, so the server reports them as missing. */
export function cleanLotProfile(profile: LotExchangeProfile): LotExchangeProfile {
  const filled = (values: Record<string, string> | null | undefined) =>
    Object.fromEntries(Object.entries(values ?? {}).map(([key, value]) => [key, value.trim()]).filter(([, value]) => value));
  return { ...profile, profileId: profile.profileId.trim(), sourceSystem: profile.sourceSystem.trim(), columns: filled(profile.columns), constants: filled(profile.constants) };
}

// ---------------------------------------------------------------------------------------------
// Views

// Lines are compared without tolerance, so a tiny difference must stay visible instead of rounding to zero.
function amount(value: number | null, currency: string | null, signed = false): string {
  return value === null ? UNKNOWN_LABEL : formatAmountWithCode(value, currency ?? "", { maximumFractionDigits: 18, signed, fallback: UNKNOWN_LABEL });
}
const units = (value: number | null, signed = false) => value === null ? UNKNOWN_LABEL : formatQuantity(value, { maxDecimals: 18, signed });
/** Instrument keys end in the currency: `TICKER:AAPL:USD`. */
const currencyOf = (key: string) => key.slice(key.lastIndexOf(":") + 1);

export function buildLotStageView(stage: LotExchangeStage) {
  const excluded = stage.rows.filter((row) => row.disposition !== "Accepted").length;
  return {
    ready: stage.status === "Ready",
    accountLabel: stage.accountId ?? UNKNOWN_LABEL,
    asOfLabel: formatAsOfDate(stage.asOfDate),
    excluded,
    diagnostics: stage.diagnostics.map((d, index) => ({
      id: `${index}:${d.code}`, rowLabel: d.rowNumber === null ? "File" : `Row ${d.rowNumber}`, code: d.code, severity: d.severity,
      severityStatus: d.severity === "Blocking" ? "blocked" as const : "action" as const, message: d.message
    })),
    instruments: stage.controlTotals.instruments.map((i) => ({
      id: i.instrumentKey,
      lotsLabel: formatCount(i.lots),
      quantityLabel: units(i.quantity),
      costLabel: [
        i.knownShortCost === 0 || i.knownLongCost !== 0 ? amount(i.knownLongCost, currencyOf(i.instrumentKey)) : null,
        i.knownShortCost !== 0 ? `${amount(i.knownShortCost, currencyOf(i.instrumentKey))} short` : null,
        i.unknownCostLots > 0 ? `${pluralizeCount(i.unknownCostLots, "lot")} unknown` : null
      ].filter(Boolean).join("; "),
      acquiredLabel: [
        i.earliestAcquisition ? i.earliestAcquisition === i.latestAcquisition ? formatAsOfDate(i.earliestAcquisition)
          : `${formatAsOfDate(i.earliestAcquisition)} to ${formatAsOfDate(i.latestAcquisition)}` : null,
        i.unknownDateLots > 0 ? `${pluralizeCount(i.unknownDateLots, "lot")} unknown` : null
      ].filter(Boolean).join("; ")
    })),
    rows: stage.rows.map((row) => ({
      id: String(row.rowNumber),
      rowNumber: row.rowNumber,
      resultLabel: row.disposition === "Accepted" ? "Read" : row.disposition,
      instrumentLabel: row.instrumentId ? [row.instrumentIdType, row.instrumentId].filter(Boolean).join(" ") : UNKNOWN_LABEL,
      lotLabel: row.lotId ?? "Not stated",
      acquiredLabel: formatAsOfDate(row.acquisitionDate),
      holdingLabel: row.holdingPeriodStart ? formatAsOfDate(row.holdingPeriodStart) : "At acquisition",
      quantityLabel: units(row.quantity),
      unitCostLabel: row.costPerUnit === null ? "Not stated" : amount(row.costPerUnit, row.currency),
      totalCostLabel: row.costTotal === null ? "Not stated" : amount(row.costTotal, row.currency)
    }))
  };
}

const LINE_STATUS: Record<RollForwardLineStatus, { label: string; severity: "ready" | "action" | "info" }> = {
  Matched: { label: "Matched", severity: "ready" },
  Break: { label: "Break", severity: "action" },
  NotComparable: { label: "Not comparable", severity: "info" }
};

const REPORT_STATUS: Record<HoldingsReconciliationStatus, { label: string; severity: "ready" | "action" | "info" }> = {
  Reconciled: { label: "Reconciled", severity: "ready" },
  Breaks: { label: "Breaks found", severity: "action" },
  NotComparable: { label: "Not comparable", severity: "info" }
};

const difference = (value: number | null, render: (value: number) => string) => value === null ? "Not computed" : render(value);

export function buildTieOutView(report: LotTieOutReport) {
  const breaks = report.lines.filter((line) => line.quantityStatus === "Break" || line.costStatus === "Break").length;
  return {
    status: REPORT_STATUS[report.status],
    summary: report.status === "Reconciled" ? "The open lots add up to every position and its cost."
      : breaks > 0 ? `${pluralizeCount(breaks, "instrument")} where the lots and the position disagree.`
        : report.lines.every((line) => line.quantityStatus === "Matched") ? "Units agree, but some costs cannot be compared."
          : "Some instruments cannot be compared.",
    identities: buildIdentityRows(report.identities),
    lines: report.lines.map((line) => {
      const currency = currencyOf(line.instrumentKey);
      return {
        id: line.instrumentKey,
        label: instrumentLineLabel(line),
        lotsLabel: formatCount(line.lots),
        lotQuantityLabel: units(line.lotQuantity),
        holdingQuantityLabel: units(line.holdingQuantity),
        quantityDifferenceLabel: difference(line.quantityDifference, (value) => units(value, true)),
        quantityStatus: LINE_STATUS[line.quantityStatus],
        lotCostLabel: line.lotCost === null ? "Not compared" : amount(line.lotCost, currency),
        holdingCostLabel: line.holdingCost === null ? "Not compared" : amount(line.holdingCost, currency),
        costDifferenceLabel: difference(line.costDifference, (value) => amount(value, currency, true)),
        costStatus: LINE_STATUS[line.costStatus],
        note: line.note ?? ""
      };
    })
  };
}

export function buildComparisonView(report: LotComparisonReport) {
  const open = report.lines.length - report.matchedLines;
  return {
    status: REPORT_STATUS[report.status],
    summary: report.status === "Reconciled" ? "Both files hold the same open lots."
      : `${open} of ${pluralizeCount(report.lines.length, "line")} could not be shown to match.`,
    identities: buildIdentityRows(report.identities),
    lines: report.lines.map((line) => {
      const currency = currencyOf(line.instrumentKey);
      const side = (lots: number, value: string) => lots === 0 ? "None" : value;
      return {
        id: `${line.instrumentKey}|${line.lot}`,
        label: instrumentLineLabel(line),
        lotLabel: report.matchBasis === "LotId" || !/^\d/.test(line.lot) ? line.lot : `${formatAsOfDate(line.lot.slice(0, 10))}${line.lot.slice(10)}`,
        countLabel: `${line.sourceLots} / ${line.destinationLots}`,
        sourceQuantityLabel: side(line.sourceLots, units(line.sourceQuantity)),
        destinationQuantityLabel: side(line.destinationLots, units(line.destinationQuantity)),
        sourceCostLabel: side(line.sourceLots, amount(line.sourceCost, currency)),
        destinationCostLabel: side(line.destinationLots, amount(line.destinationCost, currency)),
        status: LINE_STATUS[line.status],
        note: line.note ?? ""
      };
    })
  };
}

/** Ready files of the same account and date: the only populations a tie-out accepts. */
export function snapshotsForLots(snapshots: readonly HoldingsStageSummary[], stage: LotExchangeStage): HoldingsStageSummary[] {
  return snapshots.filter((s) => s.status === "Ready" && s.asOfDate === stage.asOfDate && s.accountId === stage.accountId);
}

/** Other ready lot files of the same date. The account may be numbered differently in the other system. */
export function lotFilesToCompare(stages: readonly LotStageSummary[], stage: LotExchangeStage): LotStageSummary[] {
  return stages.filter((s) => s.status === "Ready" && s.asOfDate === stage.asOfDate && s.stageId !== stage.stageId);
}
