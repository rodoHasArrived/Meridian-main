/**
 * Client for the read-only financial obligation agenda. No development fixture stands in for it,
 * so an unreachable host reads as unavailable rather than as an empty agenda.
 */

import { apiGetJson, type ApiRequestOptions } from "@/lib/api";
import { obligationAgendaEndpoint, type ObligationAgendaQuery } from "@/lib/workstation-endpoints";
import type { ObligationAgenda } from "@/types/obligation-agenda.types";

export function getObligationAgenda(query: ObligationAgendaQuery = {}, options: ApiRequestOptions = {}): Promise<ObligationAgenda> {
  return apiGetJson<ObligationAgenda>(obligationAgendaEndpoint(query), { ...options, allowDevelopmentFallback: false });
}
