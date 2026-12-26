import { getSignedInOperator } from "@/lib/api/auth.api";
import { isApiError } from "@/lib/api-errors";
import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { BrokerageAccountKind, ProviderRoutingConnection, WorkstationBrokerageSyncStatus } from "@/types";

/** A broker account the host can see. `environment` comes from its connection when the list omits it. */
export interface LinkableBrokerAccount {
  providerId: string;
  accountId: string;
  /** The name the connection holds for this account when the host knows it. A broker can name one account twice. */
  configuredAccountId?: string | null;
  /** Every name the broker gave for this account, when it gave more than one. */
  accountIds?: string[] | null;
  displayName: string;
  status: string;
  currency: string;
  retrievedAt: string;
  accountKind?: BrokerageAccountKind;
  connectionId?: string | null;
  environment?: string | null;
}

/** The name to link with: a sync refuses a link under any other name for the same account. */
export const linkedAccountId = (account: LinkableBrokerAccount) => account.configuredAccountId ?? account.accountId;

export interface LinkableFundAccount {
  accountId: string;
  accountCode: string;
  displayName: string;
  baseCurrency: string;
  isActive: boolean;
}

export interface BrokerageAccountLink {
  fundAccountId: string;
  providerId: string;
  externalAccountId: string;
  displayName: string;
  linkId?: string | null;
  connectionId?: string | null;
  environment?: string | null;
}

export interface BrokerageLinkOptions {
  brokerAccounts: LinkableBrokerAccount[];
  fundAccounts: LinkableFundAccount[];
  /** Current link status by fund account. An account missing here could not be checked. */
  statuses: Record<string, WorkstationBrokerageSyncStatus>;
  /** False when the operator lacks AdminMaintenance; null when the host did not say. */
  seesUnlinkedAccounts: boolean | null;
  /** Null when the operator may link, or the host did not report permissions. */
  missingPermission: string | null;
}

const exact = { allowDevelopmentFallback: false } as const;
const accountRoute = (template: string, fundAccountId: string) => template.replace("{accountId}", encodeURIComponent(fundAccountId));
const STATUS_READ_BATCH = 6;

export function getBrokerageSyncStatus(fundAccountId: string, signal?: AbortSignal) {
  return apiGetJson<WorkstationBrokerageSyncStatus>(
    accountRoute(UI_API_ROUTES.FundAccountBrokerageSyncStatus, fundAccountId), { ...exact, signal });
}

function describeMissingPermission(permissions: readonly string[] | null | undefined): string | null {
  if (!permissions) return null;
  const has = (name: string) => permissions.includes(name);
  const missing = [
    has("ViewTrades") ? null : "ViewTrades",
    has("ExecuteTrades") || has("ManageOrders") ? null : "ExecuteTrades or ManageOrders",
    has("AdminMaintenance") || has("ManageDirectLending") ? null : "AdminMaintenance or ManageDirectLending"
  ].filter(name => name !== null);
  return missing.length ? missing.join(", and ") : null;
}

async function readStatuses(fundAccounts: LinkableFundAccount[], signal: AbortSignal) {
  const statuses: BrokerageLinkOptions["statuses"] = {};
  for (let start = 0; start < fundAccounts.length; start += STATUS_READ_BATCH) {
    const batch = fundAccounts.slice(start, start + STATUS_READ_BATCH);
    const results = await Promise.allSettled(batch.map(account => getBrokerageSyncStatus(account.accountId, signal)));
    signal.throwIfAborted();
    results.forEach((result, index) => {
      if (result.status === "fulfilled") statuses[batch[index].accountId] = result.value;
    });
  }
  return statuses;
}

/** Contacts every broker the operator may list, so call it only when asked. */
export async function loadBrokerageLinkOptions(signal: AbortSignal): Promise<BrokerageLinkOptions> {
  const options = { ...exact, signal };
  const operator = await getSignedInOperator(options).catch(() => null);
  signal.throwIfAborted();
  const permissions = operator?.permissionNames;
  const missingPermission = describeMissingPermission(permissions);
  const seesUnlinkedAccounts = permissions ? permissions.includes("AdminMaintenance") : null;
  if (missingPermission) {
    return { brokerAccounts: [], fundAccounts: [], statuses: {}, seesUnlinkedAccounts, missingPermission };
  }
  const [brokerAccounts, fundAccounts, connections] = await Promise.all([
    apiGetJson<LinkableBrokerAccount[]>(UI_API_ROUTES.FundAccountBrokerageSyncAccounts, options),
    apiGetJson<LinkableFundAccount[]>("/api/fund-accounts", options),
    // Needs credential administration. Without it the environment stays unknown, never guessed.
    apiGetJson<ProviderRoutingConnection[]>(UI_API_ROUTES.ProviderRoutingConnections, options).catch(() => [])
  ]);
  const active = fundAccounts.filter(account => account.isActive);
  return {
    brokerAccounts: brokerAccounts.map(account => ({
      ...account,
      environment: account.environment ?? (account.connectionId
        ? connections.find(connection => connection.connectionId === account.connectionId)?.credentialEnvironment ?? null
        : null)
    })),
    fundAccounts: active,
    statuses: await readStatuses(active, signal),
    seesUnlinkedAccounts,
    missingPermission: null
  };
}

/**
 * Saves the link once. It is never retried and cannot be cancelled: a repeat would start another
 * activity history. The route is not in `UiApiRoutes`, so it is written out here.
 */
export function linkBrokerageAccount(fundAccountId: string, account: LinkableBrokerAccount) {
  return apiPostJson<BrokerageAccountLink>(`/api/fund-accounts/${encodeURIComponent(fundAccountId)}/brokerage-sync/link`, {
    providerId: account.providerId,
    externalAccountId: linkedAccountId(account),
    accountKind: account.accountKind ?? "Unknown",
    connectionId: account.connectionId ?? null,
    environment: account.environment ?? null
  }, exact);
}

/** Syncs the retained link. The answer is 200 even when the broker read failed: read `health` and `warnings`. */
export function runBrokerageSync(fundAccountId: string) {
  return apiPostJson<WorkstationBrokerageSyncStatus>(accountRoute(UI_API_ROUTES.FundAccountBrokerageSyncRun, fundAccountId), {}, exact);
}

/** A 4xx (or 501) answer means nothing was saved. Anything else leaves the outcome unknown. */
export function isDefiniteRefusal(error: unknown): boolean {
  return isApiError(error) && (error.status === 501 || (error.status >= 400 && error.status < 500 && error.status !== 408));
}
