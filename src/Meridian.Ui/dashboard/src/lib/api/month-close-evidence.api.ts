import { apiGetJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import { isIsoDate } from "@/lib/reporting-periods";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { LedgerMonthClosePeriod } from "@/types/ledger-month-close";

interface LockedLine {
  entryId: string;
  account: string;
  accountType: string;
  financialAccountId?: string | null;
  securityId?: string | null;
  instrumentId?: string | null;
  symbol?: string | null;
  debit: string;
  credit: string;
  currency?: {
    functionalCurrency: string;
    transactionCurrency: string;
    transactionDebit: string;
    transactionCredit: string;
    fxRateToFunctional: string;
  } | null;
}

export interface LockedJournal {
  journalEntryId: string;
  periodId: string;
  accountingDate: string;
  recordedAt: string;
  description: string;
  accountingBasis: string;
  accountingPolicyId: string;
  accountingPolicyVersion: string;
  postingKind: string;
  securityId?: string | null;
  sourceEventId?: string | null;
  sourceJournalEntryId?: string | null;
  lines: LockedLine[];
}

export interface CloseEvidence {
  ledgerBookId: string;
  periodId: string;
  periodVersion: string;
  startDate: string;
  endDate: string;
  closeEventId: string;
  closedAt: string;
  closedBy: string;
  contentHashSha256: string;
  periodCount: number;
  historyCount: number;
  history: boolean;
  referenceId?: string | null;
  matchingCount: number;
  offset: number;
  pageSize: number;
  journals: LockedJournal[];
}

export interface EvidenceQuery {
  history: boolean;
  referenceId: string;
  offset: number;
}

/** The API binds a positive Int64. Keep the original digits, including beyond JS safe integers. */
export const validLockVersion = (value: unknown): value is string =>
  typeof value === "string" && /^[1-9]\d{0,18}$/.test(value) && BigInt(value) <= 9_223_372_036_854_775_807n;

const text = (value: unknown): value is string => typeof value === "string" && !!value.trim();
const optional = (value: unknown) => value == null || typeof value === "string";
const guid = (value: unknown) => text(value) && normalizeFundAccountGuid(value) === value && value !== "00000000-0000-0000-0000-000000000000";
const optionalId = (value: unknown) => value == null || guid(value);
const timestamp = (value: unknown) => text(value) && isIsoDate(value.slice(0, 10)) && value[10] === "T"
  && /(?:Z|[+-]\d\d:\d\d)$/.test(value) && Number.isFinite(Date.parse(value));
const currencyCode = (value: unknown) => text(value) && /^[A-Z]{3}$/.test(value);
const zero = (value: string) => /^0(?:\.0+)?$/.test(value);
const unsigned = (value: string) => isTaxDecimalText(value) && !value.startsWith("-");
const unique = (ids: string[]) => new Set(ids.map(id => id.toLowerCase())).size === ids.length;
const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();
const count = (value: number) => Number.isSafeInteger(value) && value >= 0;

function validLine(line: LockedLine) {
  const fx = line.currency;
  return guid(line.entryId) && text(line.account) && text(line.accountType)
    && [line.financialAccountId, line.symbol].every(optional) && [line.securityId, line.instrumentId].every(optionalId)
    && unsigned(line.debit) && unsigned(line.credit) && zero(line.debit) !== zero(line.credit)
    && (fx == null || (currencyCode(fx.functionalCurrency) && currencyCode(fx.transactionCurrency)
      && [fx.transactionDebit, fx.transactionCredit, fx.fxRateToFunctional].every(unsigned)
      && !zero(fx.fxRateToFunctional) && zero(fx.transactionDebit) === zero(line.debit)
      && zero(fx.transactionCredit) === zero(line.credit)));
}

function validJournal(journal: LockedJournal, periodId: string, query: EvidenceQuery) {
  if (!guid(journal.journalEntryId) || !guid(journal.periodId) || same(journal.periodId, periodId) === query.history ||
      !text(journal.description) || !text(journal.accountingBasis) || !text(journal.postingKind)
      || !text(journal.accountingDate) || !isIsoDate(journal.accountingDate) || !timestamp(journal.recordedAt)
      || !text(journal.accountingPolicyId) || !text(journal.accountingPolicyVersion)
      || ![journal.sourceJournalEntryId, journal.sourceEventId, journal.securityId].every(optionalId) ||
      !Array.isArray(journal.lines) || journal.lines.length < 2 || !journal.lines.every(validLine)
      || !unique(journal.lines.map(line => line.entryId))) return false;
  const ids = [journal.journalEntryId, journal.securityId, journal.sourceEventId, journal.sourceJournalEntryId,
    ...journal.lines.flatMap(line => [line.entryId, line.securityId, line.instrumentId])];
  return !query.referenceId || ids.some(id => id && same(id, query.referenceId));
}

/** No live-ledger or development fallback can stand in for the selected close. */
export async function readCloseEvidence(book: string, period: LedgerMonthClosePeriod, query: EvidenceQuery, signal: AbortSignal) {
  if (!validLockVersion(period.version) || period.status !== "HardClosed") throw new Error("A locked month is required.");
  const path = routeWithParam(routeWithParam(UI_API_ROUTES.LedgerMonthCloseEvidence, "ledgerBookId", book), "periodId", period.periodId);
  const params = new URLSearchParams({ periodVersion: period.version, history: String(query.history), offset: String(query.offset) });
  if (query.referenceId) params.set("referenceId", query.referenceId);
  const page = await apiGetJson<CloseEvidence>(path + "?" + params, { signal, allowDevelopmentFallback: false, requireCompleteResponse: true });
  const population = query.history ? page.historyCount : page.periodCount;
  if (!same(page.ledgerBookId, book) || !same(page.periodId, period.periodId) || page.periodVersion !== period.version
    || page.startDate !== period.startDate || page.endDate !== period.endDate || !guid(page.closeEventId)
    || !timestamp(page.closedAt) || !optional(page.closedBy) || !text(page.contentHashSha256) || !/^[0-9a-f]{64}$/i.test(page.contentHashSha256)
    || page.offset !== query.offset || page.history !== query.history || !same(page.referenceId ?? "", query.referenceId)
    || ![page.periodCount, page.historyCount, page.matchingCount].every(count)
    || (query.referenceId ? page.matchingCount > population : page.matchingCount !== population)
    || !count(page.pageSize) || !page.pageSize || !Array.isArray(page.journals)
    || page.journals.length !== Math.min(page.pageSize, page.matchingCount - page.offset)
    || (!page.journals.length && page.matchingCount > 0)
    || !page.journals.every(journal => validJournal(journal, period.periodId, query))
    || !unique(page.journals.map(row => row.journalEntryId))) {
    throw new Error("Incomplete or mismatched lock evidence.");
  }
  return page;
}
