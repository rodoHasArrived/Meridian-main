import type { StatementRecovery } from "@/types/statement-import.types";
import { getJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export interface StatementInboxView {
  items: Array<{
    id: string;
    name: string;
    channel: string;
    profileId: string;
    receivedAt: string;
    owner: string;
    sourceId: string;
    runId?: string | null;
    recovery?: StatementRecovery | null;
  }>;
  schedules: Array<{ schedule: string; checkedAt: string; owner: string; outcome: string }>;
}

export function listStatementInbox(account: string, signal: AbortSignal) {
  return getJson<StatementInboxView>(routeWithParam(UI_API_ROUTES.ReconciliationStatementInbox, "accountId", account), {
    signal, requireCompleteResponse: true, allowDevelopmentFallback: false
  });
}
