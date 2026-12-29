import { apiGetJson } from "@/lib/api";
import { queryString } from "@/lib/endpoint-query-string";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export interface TreasuryAccountEvidence {
  accountCode: string;
  structure: string;
  cash?: string | null;
  pendingSettlement?: string | null;
  asOfDate?: string | null;
  snapshotId?: string | null;
  recordedAt?: string | null;
  source?: string | null;
  /** Why the currency totals do not add this account; absent when they do. */
  leftOutReason?: string | null;
}

export interface TreasuryCurrencyEvidence {
  currency: string;
  cash?: string | null;
  pendingSettlement?: string | null;
  cashCount: number;
  settlementCount: number;
  oldestObservationDate?: string | null;
  latestObservationDate?: string | null;
  oldestSettlementDate?: string | null;
  latestSettlementDate?: string | null;
  accounts: TreasuryAccountEvidence[];
}

export interface TreasuryEvidence {
  fundProfileId: string;
  currencies: TreasuryCurrencyEvidence[];
  /** What the totals leave out and why. */
  notes?: string[] | null;
}

/** The accounts the currency totals add. */
export function countedAccounts(row: TreasuryCurrencyEvidence) {
  return row.accounts.filter(account => account.leftOutReason == null);
}

function decimal(value: unknown) {
  return typeof value === "string" && /^-?\d+(\.\d+)?$/.test(value);
}

function validAccount(account: TreasuryAccountEvidence) {
  if (!account?.accountCode || !account.structure) return false;
  if (account.asOfDate == null) return account.cash == null && account.pendingSettlement == null
    && account.snapshotId == null && account.recordedAt == null;
  return /^\d{4}-\d{2}-\d{2}$/.test(account.asOfDate) && !!account.snapshotId && !!account.recordedAt
    && Number.isFinite(Date.parse(account.recordedAt)) && decimal(account.cash)
    && (account.pendingSettlement == null || decimal(account.pendingSettlement));
}

function validCurrency(row: TreasuryCurrencyEvidence) {
  if (!row?.currency || !Array.isArray(row.accounts) || !row.accounts.length || !row.accounts.every(validAccount)) return false;
  const dates = (field: "cash" | "pendingSettlement") =>
    countedAccounts(row).filter(account => account[field] != null).map(account => account.asOfDate).sort();
  const cash = dates("cash");
  const settlement = dates("pendingSettlement");
  const validAmount = (amount: unknown, count: number) =>
    count && row.currency !== "UNSPECIFIED" ? decimal(amount) : amount == null;
  return row.cashCount === cash.length && row.settlementCount === settlement.length
    && validAmount(row.cash, cash.length) && validAmount(row.pendingSettlement, settlement.length)
    && (row.oldestObservationDate ?? undefined) === cash[0] && (row.latestObservationDate ?? undefined) === cash.at(-1)
    && (row.oldestSettlementDate ?? undefined) === settlement[0] && (row.latestSettlementDate ?? undefined) === settlement.at(-1);
}

export async function getTreasuryEvidence(fundProfileId: string, signal: AbortSignal) {
  const answer = await apiGetJson<TreasuryEvidence>(
    UI_API_ROUTES.FundAccountTreasuryEvidence + queryString({ fundProfileId }),
    { signal, allowDevelopmentFallback: false }
  );
  const leavesAccountsOut = answer?.currencies?.some?.(row => row?.accounts?.some?.(account => account?.leftOutReason != null));
  if (answer?.fundProfileId !== fundProfileId || !Array.isArray(answer.currencies)
    || (answer.notes != null && !Array.isArray(answer.notes)) || (leavesAccountsOut && !answer.notes?.length)
    || !answer.currencies.every(validCurrency)
    || new Set(answer.currencies.map(row => row.currency)).size !== answer.currencies.length) {
    throw new Error("Unverified account evidence.");
  }
  return answer;
}
