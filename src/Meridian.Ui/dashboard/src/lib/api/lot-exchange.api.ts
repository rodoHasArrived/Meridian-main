// Client for the open-lot exchange (/api/portfolio/lot-exchange). Profiles and stages are retained
// evidence, so reads never fall back to development fixtures. Nothing here changes a lot of record.
import type { HoldingsStageSummary, RetainedStageList, RollForwardLineStatus } from "@/lib/api/account-activity.api";
import type { ExchangeIdentityBasis, ExchangeIdentityLine, HoldingsDiagnostic, HoldingsReconciliationStatus } from "@/lib/api/holdings-migration.api";
import { apiGetBlob, apiGetJson, apiPostFileBody, apiPutJson, type ApiRequestOptions } from "@/lib/api/http-client";
import { isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import {
  lotExchangeComparisonEndpoint,
  lotExchangeProfileEndpoint,
  lotExchangeProfilesEndpoint,
  lotExchangeStageEndpoint,
  lotExchangeStageExportEndpoint,
  lotExchangeStagesEndpoint,
  lotExchangeStageUploadEndpoint,
  lotExchangeTieOutEndpoint,
  type LotMatchBasis,
  type LotStageExport
} from "@/lib/workstation-endpoints";

export type { LotMatchBasis, LotStageExport };

/** The canonical v1 profile the server always provides; it reads files already in Meridian's lot format. */
export const CANONICAL_LOT_PROFILE_ID = "meridian-open-lots-v1";

export interface LotExchangeProfile {
  profileId: string;
  sourceSystem: string;
  columns: Record<string, string>;
  dateFormat: string;
  decimalConvention: "Point" | "Comma";
  constants?: Record<string, string> | null;
  delimiter: string;
}

export interface LotExchangeProfileRecord {
  profile: LotExchangeProfile;
  revision: number;
  profileHash: string;
  savedBy: string;
  savedAtUtc: string;
}

export interface LotProfileList {
  profiles: LotExchangeProfileRecord[];
  unreadable: number;
}

/** Exact decimal tokens from the service. A browser without JSON source access can only supply a rounded number. */
export type LotDecimal = string | number;

export interface StagedLot {
  rowNumber: number;
  disposition: "Accepted" | "Rejected" | "Duplicate";
  accountId: string | null;
  asOfDate: string | null;
  instrumentIdType: string | null;
  instrumentId: string | null;
  lotId: string | null;
  acquisitionDate: string | null;
  holdingPeriodStart: string | null;
  quantity: LotDecimal | null;
  costPerUnit: LotDecimal | null;
  costTotal: LotDecimal | null;
  currency: string | null;
}

/** The same header shape as a staged holdings file. */
export type LotStageSummary = HoldingsStageSummary;

export interface LotExchangeStage extends LotStageSummary {
  stageHash: string;
  unmappedColumns: string[];
  rows: StagedLot[];
  diagnostics: HoldingsDiagnostic[];
  controlTotals: {
    lots: number;
    instruments: {
      instrumentKey: string; lots: number; quantity: LotDecimal; knownLongCost: LotDecimal; knownShortCost: LotDecimal; unknownCostLots: number; unknownDateLots: number;
      earliestAcquisition: string | null; latestAcquisition: string | null;
    }[];
    currencies: { currency: string; lots: number; knownLongCost: LotDecimal; knownShortCost: LotDecimal; unknownCostLots: number }[];
  };
}

export interface LotTieOutReport {
  lotStageId: string;
  holdingsStageId: string;
  identityBasis: ExchangeIdentityBasis;
  lotsLabel: string;
  holdingsLabel: string;
  accountId: string;
  asOfDate: string;
  status: HoldingsReconciliationStatus;
  lines: {
    instrumentKey: string; lots: number; lotQuantity: LotDecimal; holdingQuantity: LotDecimal; quantityDifference: LotDecimal | null; quantityStatus: RollForwardLineStatus;
    lotCost: LotDecimal | null; holdingCost: LotDecimal | null; costDifference: LotDecimal | null; costStatus: RollForwardLineStatus;
    unknownDateLots: number; note: string | null; sourceKeys?: string[];
  }[];
  notes: string[];
  identities: ExchangeIdentityLine[];
}

export interface LotComparisonReport {
  sourceStageId: string;
  destinationStageId: string;
  identityBasis: ExchangeIdentityBasis;
  sourceLabel: string;
  destinationLabel: string;
  asOfDate: string;
  matchBasis: LotMatchBasis;
  status: HoldingsReconciliationStatus;
  matchedLines: number;
  lines: {
    instrumentKey: string; lot: string; sourceLots: number; destinationLots: number;
    sourceQuantity: LotDecimal | null; destinationQuantity: LotDecimal | null; quantityDifference: LotDecimal | null;
    sourceCost: LotDecimal | null; destinationCost: LotDecimal | null; costDifference: LotDecimal | null;
    status: RollForwardLineStatus; note: string | null; sourceKeys?: string[];
  }[];
  notes: string[];
  identities: ExchangeIdentityLine[];
}

const evidenceRead = { allowDevelopmentFallback: false, requireCompleteResponse: true } as const;

// Read decimal source text before JS number conversion can make distinct holdings look identical.
// Row numbers, revisions and control counts deliberately retain their numeric types.
const decimalFields = new Set([
  "quantity", "costPerUnit", "costTotal", "knownLongCost", "knownShortCost",
  "lotQuantity", "holdingQuantity", "lotCost", "holdingCost", "quantityDifference", "costDifference",
  "sourceQuantity", "destinationQuantity", "sourceCost", "destinationCost"
]);

function decodeLots<T>(body: string): T {
  return JSON.parse(body, (key: string, value: unknown, context?: { source?: string }) => {
    if (value === null || !decimalFields.has(key)) return value;
    if (typeof value === "number" && isTaxDecimalText(context?.source)) return context.source;
    if (isTaxDecimalText(value) || Number.isFinite(value)) return value;
    throw new Error("Invalid lot quantity or cost.");
  });
}

export function listLotProfiles(options: ApiRequestOptions = {}) {
  return apiGetJson<LotProfileList>(lotExchangeProfilesEndpoint(), { ...options, ...evidenceRead });
}

export function saveLotProfile(profile: LotExchangeProfile, options: ApiRequestOptions = {}) {
  return apiPutJson<LotExchangeProfileRecord>(lotExchangeProfileEndpoint(profile.profileId), profile, options);
}

export function listLotStages(limit?: number, options: ApiRequestOptions = {}) {
  return apiGetJson<RetainedStageList<LotStageSummary>>(lotExchangeStagesEndpoint(limit), { ...options, ...evidenceRead });
}

export function stageLotFile(profileId: string, file: File, options: ApiRequestOptions = {}) {
  return apiPostFileBody<LotExchangeStage>(lotExchangeStageUploadEndpoint(profileId, file.name), file, { ...options, ...evidenceRead, decodeJson: decodeLots });
}

export function getLotStage(stageId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<LotExchangeStage>(lotExchangeStageEndpoint(stageId), { ...options, ...evidenceRead, decodeJson: decodeLots });
}

export async function downloadLotStage(stageId: string, kind: LotStageExport, options: ApiRequestOptions = {}) {
  const blob = await apiGetBlob(lotExchangeStageExportEndpoint(stageId, kind), { ...options, requireCompleteResponse: true });
  const expected = kind === "xlsx" ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" : "text/csv";
  if (!blob.size || blob.type.split(";")[0] !== expected) {
    throw new Error("The service did not return the requested lot file. Check the file and try again.");
  }
  return blob;
}

export function tieOutLots(query: { lotStageId: string; holdingsStageId: string; identityBasis: ExchangeIdentityBasis }, options: ApiRequestOptions = {}) {
  return apiGetJson<LotTieOutReport>(lotExchangeTieOutEndpoint(query), { ...options, ...evidenceRead, decodeJson: decodeLots });
}

export function compareLots(
  query: { sourceStageId: string; destinationStageId: string; matchBasis: LotMatchBasis; identityBasis: ExchangeIdentityBasis }, options: ApiRequestOptions = {}
) {
  return apiGetJson<LotComparisonReport>(lotExchangeComparisonEndpoint(query), { ...options, ...evidenceRead, decodeJson: decodeLots });
}
