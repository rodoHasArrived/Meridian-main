import type { PhysicalAccountProfile } from "@/types/physical-account-profile";
import { getJson, postJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES as routes } from "@/lib/ui-api-routes.generated";
import type {
  CashTrace, Entry, FacilityInput, FacilityObservation, FundingDate, InstitutionConfirmation,
  LedgerComparison, LenderPreview, Pledge, PledgeReceipt, TreasuryReviewData
} from "@/types/treasury-review";

function path(route: string, fundProfileId: string, query?: Record<string, string>) {
  return route + "?" + new URLSearchParams({ fundProfileId, ...query });
}
const readOptions = (signal: AbortSignal) => ({ signal, allowDevelopmentFallback: false, requireCompleteResponse: true });

export async function getTreasuryReview(profile: string, signal: AbortSignal) {
  const report = await getJson<TreasuryReviewData>(path(routes.FundAccountTreasuryOverview, profile), readOptions(signal));
  if (report.fundProfileId !== profile || report.liabilities?.fundProfileId !== profile ||
      !Array.isArray(report.accounts) || !Array.isArray(report.liabilities.facilities) ||
      !Array.isArray(report.calendar) || !Array.isArray(report.register?.funding)) {
    throw new Error("The returned review does not match this fund. Refresh the fund profile.");
  }
  return report;
}

export async function readPhysicalAccountProfile(profile: string, accountId: string, signal: AbortSignal) {
  const route = routeWithParam(routes.FundAccountProfile, "accountId", accountId);
  const result = await getJson<PhysicalAccountProfile>(path(route, profile), readOptions(signal));
  const report = result?.broker?.report;
  if (result?.fundProfileId !== profile || result.accountId !== accountId || !Array.isArray(result.notices)
      || !result.fundId || !result.accountType || !result.displayName || !result.accountCode || !result.reviewedAt
      || !result.baseCurrency || !result.operationalStatus || typeof result.isActive !== "boolean"
      || (result.readiness && (!Array.isArray(result.readiness.issues) || typeof result.readiness.isReady !== "boolean"))
      || (result.balance && (!result.balance.read?.snapshotId || !result.balance.read.asOf || !result.balance.freshness))
      || (result.margin && (!result.margin.marginSnapshotId || !result.margin.effectiveAt || !result.margin.recordedAt
        || !result.margin.currency || !result.margin.marginCallStatus || !result.margin.marginType))
      || (result.bankLink && (!result.bankLink.environment || !result.bankLink.status || !result.bankLink.linkedAt))
      || (result.broker && (!result.broker.linkId || !result.broker.providerId || !result.broker.linkedAt))
      || (report && (!report.reportedAt || !report.syncedAt || !report.freshness || typeof report.isComplete !== "boolean"
        || [report.accountBlocked, report.transfersBlocked, report.tradingBlocked, report.shortingEnabled]
          .some(value => value != null && typeof value !== "boolean")))) {
    throw new Error("The profile is incomplete or belongs to another account. Refresh the fund review.");
  }
  return result;
}

export async function readTreasuryCash(profile: string, accountId: string, snapshotId: string, signal: AbortSignal) {
  const route = routeWithParam(routes.FundAccountCashTrace, "accountId", accountId);
  const trace = await getJson<CashTrace>(path(route, profile, { snapshotId }), readOptions(signal));
  if (trace.accountId !== accountId || trace.selectedSnapshotId !== snapshotId ||
      !trace.reads.some(row => row.snapshotId === snapshotId)) throw new Error("Select the current cash read again.");
  return trace;
}

export interface LedgerSelection {
  observationId: string; bookId: string; account: string; financialAccountId?: string;
}

export async function comparePrincipal(profile: string, request: LedgerSelection, signal: AbortSignal) {
  const report = await getJson<LedgerComparison>(
    path(routes.FundAccountTreasuryLedger, profile, { ...request }), readOptions(signal));
  if (report.observationId !== request.observationId || report.ledgerBookId !== request.bookId.toLowerCase())
    throw new Error("The comparison does not match this observation and book. Review the selection.");
  return report;
}

export function previewLenderFile(profile: string, csv: string, signal: AbortSignal) {
  return postJson<LenderPreview>(path(routes.FundAccountLenderStatementPreview, profile), { csv }, readOptions(signal));
}

export function recordLiability(profile: string, input: FacilityInput) {
  return postJson<FacilityObservation>(path(routes.FundAccountExternalLiabilities, profile), input);
}
export function confirmInstitution(profile: string, input: InstitutionConfirmation) {
  return postJson<Entry<InstitutionConfirmation>>(path(routes.FundAccountTreasuryInstitution, profile), input);
}
export function recordPledge(profile: string, input: Pledge) {
  return postJson<PledgeReceipt>(path(routes.FundAccountTreasuryPledge, profile), input);
}
export function recordFundingDate(profile: string, input: FundingDate) {
  return postJson<Entry<FundingDate>>(path(routes.FundAccountTreasuryFunding, profile), input);
}
