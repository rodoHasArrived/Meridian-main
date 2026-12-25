import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { BrokerNoteSource, BrokerOutcomeNote, BrokerOutcomeNotes, OperatorActionReason } from "@/types";

/** Adds a reason to an action already taken. The action itself is not repeated or changed. */
export function recordActionReason(actionId: string, reason: string) {
  return apiPostJson<OperatorActionReason>(UI_API_ROUTES.ExecutionActionReasons, { actionId, reason }, { allowDevelopmentFallback: false });
}

export function getBrokerNotes(accountId: string, options: ApiRequestOptions = {}) {
  return apiGetJson<BrokerOutcomeNotes>(`${UI_API_ROUTES.ExecutionBrokerNotes}?${new URLSearchParams({ accountId })}`,
    { ...options, allowDevelopmentFallback: false });
}

export function recordBrokerNote(note: { accountId: string; orderId: string; source: BrokerNoteSource; observedAt: string; text: string }) {
  return apiPostJson<BrokerOutcomeNote>(UI_API_ROUTES.ExecutionBrokerNotes, note, { allowDevelopmentFallback: false });
}

/** A date-time field's value, read as UTC, as the instant the server expects; null when it is not a time. */
export function utcInputToInstant(value: string): string | null {
  const time = Date.parse(`${value}Z`);
  return Number.isFinite(time) ? new Date(time).toISOString() : null;
}
