import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { BankConnectionAccount, BankConnectionItem } from "@/types";

/** Bank logins the signed-in operator may see. Retained status only; no bank is contacted. */
export function getBankConnections(options: ApiRequestOptions = {}) {
  return apiGetJson<BankConnectionItem[]>(UI_API_ROUTES.PlaidItems, { ...options, allowDevelopmentFallback: false });
}

export function getBankConnectionAccounts(options: ApiRequestOptions = {}) {
  return apiGetJson<BankConnectionAccount[]>(UI_API_ROUTES.PlaidAccounts, { ...options, allowDevelopmentFallback: false });
}
