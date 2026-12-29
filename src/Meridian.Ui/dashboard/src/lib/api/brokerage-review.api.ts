import { isApiError } from "@/lib/api-errors";
import { apiGetJson } from "@/lib/api/http-client";
import { getBrokerReportedAccountStates } from "@/lib/api/provider-ownership.api";
import { queryString } from "@/lib/endpoint-query-string";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { BrokerageCashFlowSummary, BrokerageHouseholdAccount, BrokerageValueBridge, PerformanceReturnFigure, WorkstationBrokerageSyncStatus } from "@/types";

export interface BrokerageDiscovery {
  providers: {
    providerId: string;
    /** Whose login was read. A provider has one row per connection. */
    connectionId?: string | null;
    status: "Success" | "NoVisibleAccounts" | "Unavailable" | "InvalidResponse" | "NotRegistered" | "Partial";
    accountCount: number;
    portfolioSupported: boolean;
    activitySupported: boolean;
  }[];
  isComplete: boolean;
  unverifiedLinks: number;
}

export function discoverBrokerAccess(signal: AbortSignal) {
  return apiGetJson<BrokerageDiscovery>(UI_API_ROUTES.FundAccountBrokerageSyncDiscovery, { signal, allowDevelopmentFallback: false });
}

type AccountIdentity = Pick<WorkstationBrokerageSyncStatus, "fundAccountId" | "providerId" | "externalAccountId" | "linkId">;

type ActivityPeriod = Pick<BrokerageCashFlowSummary, "from" | "to">;

interface BrokeragePerformance extends AccountIdentity, ActivityPeriod {
  syncedAt?: string | null;
  coverage?: BrokerageCashFlowSummary["coverage"];
  currency: string | null;
  hasSufficientHistory: boolean;
  beginningEquityExact: string | null;
  endingEquityExact: string | null;
  netCashFlowExact: string | null;
  cashAdjustedReturnExact: string | null;
  points: { date: string }[];
  returnFigures?: PerformanceReturnFigure[] | null;
  warnings: string[];
}

function isSameLink(row: AccountIdentity, account: BrokerageHouseholdAccount) {
  return row.fundAccountId === account.fundAccountId && (row.linkId ?? null) === (account.linkId ?? null)
    && row.providerId === account.providerId && row.externalAccountId === account.externalAccountId;
}

/** Why the account's value changed between two recorded balances, computed by the server from retained activity. */
export async function explainBrokerageValueChange(account: BrokerageHouseholdAccount, signal: AbortSignal, period: ActivityPeriod) {
  const path = UI_API_ROUTES.FundAccountValueBridge.replace("{accountId}", encodeURIComponent(account.fundAccountId));
  let bridge: BrokerageValueBridge;
  try {
    bridge = await apiGetJson<BrokerageValueBridge>(`${path}${queryString(period)}`, { signal, allowDevelopmentFallback: false });
  } catch (error) {
    if (isApiError(error) && error.status === 403) throw new Error("Explaining the change requires additional access.", { cause: error });
    throw error;
  }
  if ((bridge.from ?? null) !== period.from || (bridge.to ?? null) !== period.to) {
    throw new Error("The response covers a different date range. Check the dates and retry.");
  }
  // An account with no usable sync names no broker. It can only be withheld, never explained.
  if (bridge.isAvailable && (!isSameLink(bridge, account) || !bridge.syncedAt || bridge.syncedAt !== account.syncedAt)) {
    throw new Error("The account or sync time differs from the selected snapshot. Refresh the portfolio before reviewing this account.");
  }
  return bridge;
}

/** Reads have independent permissions. The broker statement may predate a failed portfolio read. */
export async function reviewBrokerageAccount(account: BrokerageHouseholdAccount, signal: AbortSignal, period: ActivityPeriod) {
  const options = { signal, allowDevelopmentFallback: false };
  const id = encodeURIComponent(account.fundAccountId);
  const query = queryString(period);
  const [status, reports, cash, performance] = await Promise.allSettled([
    apiGetJson<WorkstationBrokerageSyncStatus>(UI_API_ROUTES.FundAccountBrokerageSyncStatus.replace("{accountId}", id), options),
    getBrokerReportedAccountStates(options),
    apiGetJson<BrokerageCashFlowSummary>(`/api/fund-accounts/${id}/cash-flow${query}`, options),
    apiGetJson<BrokeragePerformance>(`/api/fund-accounts/${id}/performance${query}`, options)
  ]);
  const sameLink = (row: AccountIdentity) => isSameLink(row, account);
  const matches = (row: AccountIdentity, syncedAt: string | null | undefined) =>
    sameLink(row) && !!syncedAt && syncedAt === account.syncedAt;
  const accountReports = reports.status === "fulfilled"
    ? reports.value.filter(row => row.fundAccountId === account.fundAccountId) : [];
  const samePeriod = (row: ActivityPeriod) => (row.from ?? null) === period.from && (row.to ?? null) === period.to;
  if ((cash.status === "fulfilled" && !samePeriod(cash.value))
    || (performance.status === "fulfilled" && !samePeriod(performance.value))) {
    throw new Error("The response covers a different date range. Check the dates and retry.");
  }
  if ((status.status === "fulfilled" && (!matches(status.value, status.value.lastAttemptedSyncAt)
    || (account.environment != null && status.value.environment !== account.environment)))
    || accountReports.length > 1 || accountReports.some(row => !sameLink(row))
    || (cash.status === "fulfilled" && !matches(cash.value, cash.value.syncedAt))
    || (performance.status === "fulfilled" && !matches(performance.value, performance.value.syncedAt))) {
    throw new Error("The account, environment or sync time differs from the selected snapshot. Refresh the portfolio before reviewing this account.");
  }
  const report = accountReports[0];
  const carried = report && status.status === "fulfilled" && status.value.isStale && status.value.portfolioReceived === false
    && Date.parse(report.syncedAt) < Date.parse(account.syncedAt);
  return {
    status: status.status === "fulfilled" ? status.value : null,
    report: report && (carried || matches(report, report.syncedAt)) ? report : null,
    carried,
    cash: cash.status === "fulfilled" ? cash.value : null,
    performance: performance.status === "fulfilled" ? performance.value : null,
    problems: [status, reports, cash, performance].flatMap((response, index) => {
      if (response.status === "fulfilled") return [];
      const subject = ["Sync status", "Broker report", "Cash flow", "Performance"][index];
      return [isApiError(response.reason) && response.reason.status === 403
        ? `${subject} requires additional access.`
        : `${subject} could not be loaded. Try the review again.`];
    })
  };
}

interface BrokerageContractReview {
  fundAccountId: string;
  linkId?: string | null;
  providerId: string;
  retrievedAt: string;
  syncedAt: string;
  positionsScanned: number;
  contractsCompared: number;
  contractsSkipped: number;
  differences: {
    securityId: string;
    securityVersion: number;
    symbol: string;
    assetClass: string;
    quantity: string;
    marketPrice: string;
    currency: string;
    marketValue: string;
    storedMultiplier: string;
    impliedMultiplier: string;
  }[];
}

export async function reviewBrokerageContracts(account: BrokerageHouseholdAccount, signal: AbortSignal) {
  const path = UI_API_ROUTES.FundAccountBrokerageContractMultipliers.replace("{accountId}", encodeURIComponent(account.fundAccountId));
  const result = await apiGetJson<BrokerageContractReview>(path, { signal, allowDevelopmentFallback: false });
  if (result.fundAccountId !== account.fundAccountId || result.providerId !== account.providerId
    || (result.linkId ?? null) !== (account.linkId ?? null) || result.syncedAt !== account.syncedAt) {
    throw new Error("The account link or broker snapshot changed. Refresh the portfolio and repeat the comparison.");
  }
  return result;
}
