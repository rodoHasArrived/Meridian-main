import { apiGetJson } from "@/lib/api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { routeWithParam } from "@/lib/workstation-endpoints";
import type { LedgerYearTaxRecord } from "@/types/ledger-year-tax-record";

export interface LedgerYearTaxRecordScope {
  ledgerBookId: string;
  year: number;
}

/** Reads one book's tax record for a calendar year; it never posts or changes a tax result. */
export async function getLedgerYearTaxRecord(scope: LedgerYearTaxRecordScope, signal?: AbortSignal) {
  const route = routeWithParam(routeWithParam(UI_API_ROUTES.LedgerYearTaxRecord, "ledgerBookId", scope.ledgerBookId), "year", String(scope.year));
  const record = await apiGetJson<LedgerYearTaxRecord>(route, { signal, allowDevelopmentFallback: false });
  if (record?.ledgerBookId?.toLowerCase() !== scope.ledgerBookId.toLowerCase() || record.year !== scope.year) {
    throw new Error("The tax record does not match the selected book and year.");
  }
  return record;
}
