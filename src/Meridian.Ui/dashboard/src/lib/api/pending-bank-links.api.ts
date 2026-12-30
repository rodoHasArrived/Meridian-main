import { getJson, postJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export interface PendingBankLink {
  itemId: string;
  connectionId: string;
  institution: string;
  linkedAt: string;
  status: string;
  accounts: Array<{ accountId: string; name: string; mask?: string | null; type?: string | null;
    targetId?: string | null; targetName?: string | null }>;
  canApprove: boolean;
  canRecover: boolean;
  canRemove: boolean;
  mappingVersion?: string | null;
}
export interface PendingLinkReview {
  items: PendingBankLink[];
  attempts: Array<{ attemptId: string; connectionId: string; startedAt: string }>;
}

export function listPendingBankLinks(signal: AbortSignal) {
  return getJson<PendingLinkReview>(UI_API_ROUTES.PlaidPendingLinks, {
    signal, requireCompleteResponse: true, allowDevelopmentFallback: false
  });
}

export function approveBankMapping(link: PendingBankLink) {
  if (!link.canApprove || !link.mappingVersion) throw new Error("Review the current account mapping first.");
  const route = routeWithParam(UI_API_ROUTES.PlaidApproveMapping, "itemId", link.itemId);
  return postJson(route + "?" + new URLSearchParams({ mappingVersion: link.mappingVersion }), {});
}

export function recoverBankLink(link: PendingBankLink) {
  return postJson(routeWithParam(UI_API_ROUTES.PlaidRecoverPending, "itemId", link.itemId), {});
}

export function removeBankLink(link: PendingBankLink, confirmItemId: string) {
  return postJson(routeWithParam(UI_API_ROUTES.PlaidRemovePending, "itemId", link.itemId),
    { confirmItemId, linkedAt: link.linkedAt });
}
