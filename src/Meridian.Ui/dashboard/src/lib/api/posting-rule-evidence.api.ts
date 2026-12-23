import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type {
  AccountingConfigurationImpact,
  AccountingConfigurationRevisionSummary,
  PostedJournalRuleLineage
} from "@/types/posting-rule-evidence";

/** Accounting evidence is never replaced by a development fixture. */
const live = (options: ApiRequestOptions): ApiRequestOptions => ({ ...options, allowDevelopmentFallback: false });
const sameId = (left: string | null | undefined, right: string) => left?.toLowerCase() === right.toLowerCase();

export async function getPostedJournalRule(
  scope: { ledgerBookId: string; periodId: string; journalEntryId: string },
  options: ApiRequestOptions = {}
): Promise<PostedJournalRuleLineage> {
  const result = await apiGetJson<PostedJournalRuleLineage>(
    UI_API_ROUTES.LedgerJournalEntryPostingRule
      .replace("{periodId:guid}", encodeURIComponent(scope.periodId))
      .replace("{journalEntryId:guid}", encodeURIComponent(scope.journalEntryId)),
    live(options)
  );
  if (!sameId(result.journalEntryId, scope.journalEntryId) || !sameId(result.periodId, scope.periodId) || !sameId(result.ledgerBookId, scope.ledgerBookId)) {
    throw new Error("The posting rule returned belongs to another journal entry.");
  }
  return result;
}

export interface AccountingConfigurationScope {
  fundProfileId: string;
  ledgerBookId: string | null;
}

export function listActivatedConfigurations(
  scope: AccountingConfigurationScope, options: ApiRequestOptions = {}
): Promise<AccountingConfigurationRevisionSummary[]> {
  const query = new URLSearchParams({ fundProfileId: scope.fundProfileId });
  if (scope.ledgerBookId) query.set("ledgerBookId", scope.ledgerBookId);
  return apiGetJson(`${UI_API_ROUTES.LedgerAccountingConfigurationRevisions}?${query}`, live(options));
}

/** Compares the saved configuration with an activated one. The server resolves the actor; nothing is changed. */
export function compareWithActivatedConfiguration(
  scope: AccountingConfigurationScope, baselineConfigurationVersion: string | null, options: ApiRequestOptions = {}
): Promise<AccountingConfigurationImpact> {
  return apiPostJson(UI_API_ROUTES.LedgerAccountingConfigurationImpact,
    { fundProfileId: scope.fundProfileId, ledgerBookId: scope.ledgerBookId, actor: "workstation", baselineConfigurationVersion }, live(options));
}
