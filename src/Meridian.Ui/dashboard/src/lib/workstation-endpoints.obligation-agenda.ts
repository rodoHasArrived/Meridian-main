// Obligation agenda route helper, split out of workstation-endpoints.ts to keep it under the
// 2,000-line ratchet. Re-exported from there.
import { UI_API_ROUTES } from "./ui-api-routes.generated";

export interface ObligationAgendaQuery {
  asOf?: string | null;
  horizonDays?: number | null;
  dueSoonDays?: number | null;
  ledgerBookId?: string | null;
}

/** Read-only obligation agenda across owning domains; `asOf` is a bare `YYYY-MM-DD` date. */
export function obligationAgendaEndpoint(query: ObligationAgendaQuery = {}): string {
  const params = new URLSearchParams();
  if (query.asOf) params.set("asOf", query.asOf);
  if (query.horizonDays !== undefined && query.horizonDays !== null) params.set("horizonDays", String(query.horizonDays));
  if (query.dueSoonDays !== undefined && query.dueSoonDays !== null) params.set("dueSoonDays", String(query.dueSoonDays));
  if (query.ledgerBookId) params.set("ledgerBookId", query.ledgerBookId);
  const search = params.toString();
  return search ? `${UI_API_ROUTES.WorkstationObligationAgenda}?${search}` : UI_API_ROUTES.WorkstationObligationAgenda;
}
