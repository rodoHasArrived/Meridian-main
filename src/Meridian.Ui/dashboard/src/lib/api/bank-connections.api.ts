import { apiGetJson, apiPostJson, createPlaidLinkToken, type ApiRequestOptions } from "@/lib/api";
import { routeWithParam } from "@/lib/endpoint-route";
import { openPlaidLink } from "@/lib/plaid-link";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { BankConnectionAccount, BankConnectionItem } from "@/types";

/** Bank logins the signed-in operator may see. Retained status only; no bank is contacted. */
export function getBankConnections(options: ApiRequestOptions = {}) {
  return apiGetJson<BankConnectionItem[]>(UI_API_ROUTES.PlaidItems, { ...options, allowDevelopmentFallback: false });
}

export function getBankConnectionAccounts(options: ApiRequestOptions = {}) {
  return apiGetJson<BankConnectionAccount[]>(UI_API_ROUTES.PlaidAccounts, { ...options, allowDevelopmentFallback: false });
}

/** Asks the host to check the bank's access with Plaid. It succeeds only when Plaid says access works. */
export function confirmBankAccess(itemId: string) {
  return apiPostJson<BankConnectionItem>(routeWithParam(UI_API_ROUTES.PlaidItemRestoreAccess, "itemId", itemId), {});
}

/** Signs in again to a bank that is already linked. The public token Link returns is not needed: the bank keeps its access. */
export async function renewBankAccess(itemId: string) {
  const { linkToken } = await createPlaidLinkToken({ updateItemId: itemId });
  await openPlaidLink(linkToken);
  return confirmBankAccess(itemId);
}
