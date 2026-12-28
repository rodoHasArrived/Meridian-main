import { getJson, putJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export const orderIntents = {
  equity: "Equity purchase", short: "Equity short sale", "open-option": "Buy to open",
  "close-option": "Close an option", spread: "Option spread"
} as const;
export type OrderIntent = keyof typeof orderIntents;
export interface BrokerageSchedule {
  revision?: string | null;
  utcTime?: string | null;
  matchesLink: boolean;
  owner?: string | null;
  nextAt?: string | null;
  attemptedAt?: string | null;
  outcome?: string | null;
}
export interface BrokerageReview {
  accountId: string;
  name: string;
  linkId: string;
  providerId: string;
  connectionId?: string | null;
  environment?: string | null;
  externalAccountSuffix: string;
  canSchedule: boolean;
  canDisable: boolean;
  schedule: BrokerageSchedule;
  dependencies: string[];
  order: {
    intent: OrderIntent;
    state: string;
    declared?: string | null;
    configured?: string | null;
    reported?: string | null;
    reportedAt?: string | null;
    reasons: string[];
  };
}

export function reviewBrokerLinks(intent: OrderIntent, signal: AbortSignal) {
  return getJson<BrokerageReview[]>(UI_API_ROUTES.FundAccountBrokerageReview + "?" + new URLSearchParams({ intent }),
    { signal, requireCompleteResponse: true, allowDevelopmentFallback: false });
}

export function changeBrokerRefresh(link: BrokerageReview, utcTime: string | null) {
  const path = routeWithParam(UI_API_ROUTES.FundAccountBrokerageRefresh, "accountId", link.accountId);
  return putJson<BrokerageSchedule>(path, {
    linkId: link.linkId, expectedRevision: link.schedule.revision ?? null, utcTime
  });
}
