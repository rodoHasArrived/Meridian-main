import { apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { queryString } from "@/lib/endpoint-query-string";
import { routeWithParam } from "@/lib/endpoint-route";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { StatementTieOut } from "@/types/statement-tie-out.types";

const optionalAmount = (value: string | null | undefined) => value == null || isExactDecimal(value);

function checked(result: StatementTieOut, accountId: string, date: string | null): StatementTieOut {
  if (result?.fundAccountId !== accountId || (date !== null && result.statementDate !== date) || !result.status || !result.summary ||
      !Array.isArray(result.rows) || !Array.isArray(result.notes) || !Array.isArray(result.statementDates) ||
      !result.rows.every(row => row.id && row.name && [row.recorded, row.stated, row.difference].every(optionalAmount) &&
        (row.result === "NotCompared" || row.difference != null))) {
    throw new Error("Meridian returned an incomplete or mismatched statement check.");
  }
  return result;
}

const path = (accountId: string) => routeWithParam(UI_API_ROUTES.FundAccountStatementTieOut, "accountId", accountId);

/** Compares without recording. A null date means the latest accepted statement. */
export async function compareWithStatement(accountId: string, date: string | null, signal: AbortSignal) {
  return checked(await apiGetJson<StatementTieOut>(`${path(accountId)}${queryString({ date })}`,
    { signal, allowDevelopmentFallback: false }), accountId, date);
}

/** The server compares again before it records, so the kept result reflects its current records. */
export async function recordStatementCheck(accountId: string, statementDate: string, signal: AbortSignal) {
  return checked(await apiPostJson<StatementTieOut>(path(accountId), { statementDate },
    { signal, allowDevelopmentFallback: false }), accountId, statementDate);
}
