import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import {
  getLedgerPeriodJournalEntries,
  getLedgerPeriodPnlSummary,
  getLedgerBooks,
  getLedgerPeriods,
  getLedgerPeriodTrialBalance
} from "@/lib/ledger-reports-api";
import { describeApiError, isApiError, type ApiErrorDisplay } from "@/lib/api-errors";
import type {
  AccountingBasisKind,
  LedgerBook,
  LedgerDimensionSet,
  LedgerJournalLine,
  LedgerPeriod,
  LedgerPeriodPnlSummary,
  LedgerPeriodTrialBalanceLine,
  LedgerPostedJournalEntry,
  LedgerTrialBalanceLine
} from "@/types";
import {
  DEFAULT_ACCOUNTING_BASIS,
  resolveAvailableAccountingBasis
} from "./accounting-screen.view-model.shared";
import { accountingBasisDisplayName } from "./accounting-screen.basis-bridge.view-model";
import {
  buildAccountingTrialBalanceViewState,
  type AccountingTrialBalanceRowViewModel,
  type AccountingTrialBalanceViewState
} from "./accounting-screen.view-model";
import type { AccountingWorkstream } from "./accounting-screen.task-mode-view-model";
import { formatCount, formatCurrencyAmount, VALUE_STATE_LABELS } from "@/lib/format";
import { currencyMinorUnits, exactDecimalText, parseExactDecimal, subtractExactDecimals, sumExactDecimals } from "@/lib/exact-financial-value";

/**
 * View model for the Accounting workstream's posted-journal ledger panel.
 *
 * This panel reads the governed book — `/api/ledger/periods/{periodId}/trial-balance`
 * and `/api/ledger/periods/{periodId}/pnl-summary` over the immutable posted journal —
 * scoped by ledger period. It is deliberately distinct from the strategy-run ledger
 * explorer, which reads a simulation run's ledger and remains a strategy artifact.
 */

export interface AccountingPostedLedgerServices {
  getBooks: () => Promise<LedgerBook[]>;
  getPeriods: (query?: { ledgerBookId?: string | null }) => Promise<LedgerPeriod[]>;
  getTrialBalance: (periodId: string) => Promise<LedgerPeriodTrialBalanceLine[]>;
  getPnlSummary: (periodId: string) => Promise<LedgerPeriodPnlSummary>;
  getJournalEntries: (periodId: string) => Promise<LedgerPostedJournalEntry[]>;
}

const defaultAccountingPostedLedgerServices: AccountingPostedLedgerServices = {
  getBooks: () => getLedgerBooks(),
  getPeriods: (query) => getLedgerPeriods(query ?? {}),
  getTrialBalance: (periodId) => getLedgerPeriodTrialBalance(periodId),
  getPnlSummary: (periodId) => getLedgerPeriodPnlSummary(periodId),
  getJournalEntries: (periodId) => getLedgerPeriodJournalEntries(periodId)
};

/** Stable key for a dimension set, used only to test two sets for equality. */
function ledgerDimensionSetKey(dimensions: LedgerDimensionSet): string {
  const entries = Object.entries(dimensions as Record<string, unknown>)
    .filter(([, value]) => value !== null && value !== undefined)
    .map(([key, value]) => [
      key,
      typeof value === "object"
        ? JSON.stringify(Object.entries(value as Record<string, string>).sort(([a], [b]) => a.localeCompare(b)))
        : String(value)
    ] as const)
    .sort(([a], [b]) => a.localeCompare(b));
  return JSON.stringify(entries);
}

/**
 * The dimension scope of a journal entry as a whole, which is only meaningful when every one of
 * its lines was posted to the same scope. `LedgerJournalEntryDto` carries no dimensions of its
 * own — they live on `LedgerJournalEntryLineDto` — so an entry that spans scopes has no single
 * one to name, and saying otherwise would attribute a mixed entry to whichever line came first.
 */
export function resolvePostedEntryDimensions(entry: LedgerPostedJournalEntry): LedgerDimensionSet | null {
  const lines = Array.isArray(entry.lines) ? entry.lines : [];
  const scoped = lines.map((line) => line.dimensions ?? null);
  if (scoped.length === 0 || scoped.some((dimensions) => dimensions === null)) {
    return null;
  }

  const first = scoped[0] as LedgerDimensionSet;
  const key = ledgerDimensionSetKey(first);
  return scoped.every((dimensions) => ledgerDimensionSetKey(dimensions as LedgerDimensionSet) === key)
    ? first
    : null;
}

/**
 * Maps a posted journal entry onto the shared ledger-journal evidence row so the
 * posted book can reuse the journal-lineage panels the run-scoped ledger built.
 */
/**
 * The entity every one of an entry's lines was posted to, when they agree on one.
 *
 * Resolved on its own rather than from the whole-set match: a perfectly ordinary entry has a
 * debit and a credit that share an entity but differ in another dimension — an account, most
 * often — so requiring the complete sets to be equal reported "not scoped to one entity" for
 * exactly the entries an operator most expects to see scoped.
 */
export function resolvePostedEntryEntityId(entry: LedgerPostedJournalEntry): string | null {
  const lines = Array.isArray(entry.lines) ? entry.lines : [];
  if (lines.length === 0) {
    return null;
  }

  const first = lines[0].dimensions?.entityId?.trim() || null;
  if (!first) {
    return null;
  }

  return lines.every((line) => (line.dimensions?.entityId?.trim() || null) === first) ? first : null;
}

export interface PostedLedgerJournalLine extends LedgerJournalLine {
  accountingBasis?: LedgerPostedJournalEntry["accountingBasis"];
  isBalanced?: boolean;
  postedLines: LedgerPostedJournalEntry["lines"];
  ledgerBookId: string | null;
  periodId: string;
}

export function toLedgerJournalLine(entry: LedgerPostedJournalEntry): PostedLedgerJournalLine {
  const dimensions = resolvePostedEntryDimensions(entry);
  const entityId = resolvePostedEntryEntityId(entry);
  return {
    journalEntryId: entry.journalEntryId,
    postedLines: entry.lines,
    accountingBasis: entry.accountingBasis,
    isBalanced: entry.isBalanced,
    ledgerBookId: entry.ledgerBookId,
    periodId: entry.periodId,
    timestamp: entry.timestamp,
    description: entry.description,
    totalDebits: entry.totalDebits,
    totalCredits: entry.totalCredits,
    lineCount: Array.isArray(entry.lines) ? entry.lines.length : 0,
    dimensions,
    // Derived, not left null: consumers fall back to "all entities" on a null scope, which is an
    // affirmative claim about an entry that may be scoped to exactly one. Null here means the
    // entry's lines do not agree on an entity, which is not the same as spanning all of them.
    entityScopeId: entityId,
    entityScopeDisplayName: entityId
  };
}

/** One instrument reachable from a posted trial balance, for the related-securities drill-through. */
export interface PostedLedgerRelatedSecurity {
  securityId: string;
  label: string;
}

/**
 * The instruments a posted trial balance touches.
 * <p>
 * `LedgerPeriodTrialBalanceLineDto` carries no security reference — the posted book identifies an
 * instrument through `Dimensions.InstrumentId`, which the posting spine asserts is the Security
 * Master id — so keying strictly on `security.securityId` found nothing on a posted period and the
 * drill-through was permanently empty. Both are read here, in that order.
 * </p>
 */
export function collectPostedLedgerRelatedSecurities(
  rows: readonly Pick<LedgerTrialBalanceLine, "security" | "symbol" | "dimensions">[]
): PostedLedgerRelatedSecurity[] {
  const seen = new Map<string, string>();
  for (const row of rows) {
    const securityId = row.security?.securityId?.trim() || row.dimensions?.instrumentId?.trim();
    if (!securityId || seen.has(securityId)) {
      continue;
    }

    seen.set(securityId, row.security?.displayName?.trim() || row.symbol?.trim() || securityId);
  }

  return Array.from(seen.entries()).map(([securityId, label]) => ({ securityId, label }));
}

export const POSTED_LEDGER_DETAIL_PANEL_ID = "posted-ledger-account-detail";

export interface PostedLedgerPeriodOptionViewModel {
  id: string;
  label: string;
  detail: string;
  statusLabel: string;
  statusTone: "default" | "outline" | "success" | "warning";
  isSelected: boolean;
  ariaLabel: string;
}

export interface PostedLedgerPeriodSelectorViewState {
  label: string;
  options: PostedLedgerPeriodOptionViewModel[];
  loading: boolean;
  loadingText: string | null;
  errorText: string | null;
  errorDetails: string[];
  emptyText: string | null;
}

export interface PostedLedgerPnlItemViewModel {
  id: string;
  label: string;
  value: string;
  tone: "default" | "success" | "warning" | "danger";
}

export interface PostedLedgerPnlViewState {
  title: string;
  description: string;
  state: "ready" | "loading" | "empty" | "error";
  items: PostedLedgerPnlItemViewModel[];
  signoffLabel: string | null;
  signoffTone: "outline" | "success" | "warning" | "danger";
  emptyText: string;
  errorText: string | null;
}

export interface PostedLedgerBookOption {
  id: string;
  label: string;
  baseCurrency: string;
  isSelected: boolean;
}

export interface AccountingPostedLedgerViewState {
  title: string;
  description: string;
  sourceBadgeLabel: string;
  periodSelector: PostedLedgerPeriodSelectorViewState;
  /** Non-error explanation shown when the selected period has no closed summary yet. */
  periodNotice: string | null;
  /** The ledger book these periods belong to, so a multi-book deployment names its subject. */
  selectedBookLabel: string | null;
  bookOptions: PostedLedgerBookOption[];
  /** The selected book's base currency; posted amounts are in book units, not USD. */
  baseCurrency: string | null;
  /**
   * The fund-structure node the selected book is attached to. Dropping it left surfaces labelling
   * an entity-scoped governed balance as an all-entity one.
   */
  bookScopeLabel: string | null;
  /**
   * When the selected period's closed summary completed. Retained on the P&L response, so a
   * surface that claims no as-of timestamp was kept is asserting an evidence gap that is not
   * there.
   */
  periodCompletedAt: string | null;
  trialBalance: AccountingTrialBalanceViewState;
  pnl: PostedLedgerPnlViewState;
}

export interface AccountingPostedLedgerViewModel {
  selectedBook: LedgerBook | null;
  /** Every ledger book the operator can read, so a surface can offer another book of the same entity. */
  books: readonly LedgerBook[];
  selectedPeriod: LedgerPeriod | null;
  view: AccountingPostedLedgerViewState;
  selectBook: (ledgerBookId: string) => void;
  selectPeriod: (periodId: string) => void;
  selectBasis: (basis: AccountingBasisKind) => void;
  updateAccountFilter: (value: string) => void;
  selectTrialBalanceRow: (rowId: string | null) => void;
  /** Posted journal entries for the selected period, in the shared evidence-row shape. */
  journalLines: PostedLedgerJournalLine[];
  journalLoading: boolean;
  journalErrorText: string | null;
  routePeriodUnresolved: boolean;
  retryJournal: () => void;
  selectedPeriodId: string | null;
  selectedPeriodVersion: number | null;
  selectedPeriodLabel: string | null;
  /** True once the selected book's period request has come back successfully. */
  periodsSettled: boolean;
  /** True once the ledger books request has come back successfully. */
  booksSettled: boolean;
  /** True when the operator picked the current period by hand rather than it being held or defaulted. */
  periodChosenByOperator: boolean;
  /** Applies a period the shared route named, without recording it as an operator's choice. */
  applyRoutePeriod: (periodId: string) => void;
}

/** GUID textual form: hex digits and hyphens, and nothing else with a case mapping. */
const GUID_TEXT = /^[0-9a-fA-F-]+$/;

/**
 * Ledger ids travel as GUIDs, whose textual form is case-insensitive: the API and .NET `Guid`
 * treat "AA…" and "aa…" as the same id, so a link written in upper case names the same period.
 *
 * Case-insensitivity is claimed only for text that is actually GUID-shaped, where it is exact
 * rather than approximate: hex digits and hyphens have no case mapping outside `a`-`f`/`A`-`F`,
 * so ASCII folding is the whole of the job. Anything else must match exactly. Folding it with
 * `toUpperCase()` instead would apply full Unicode case mapping, which does not agree with the
 * .NET comparer that decides the same question on the server.
 */
function periodIdsMatch(left: string, right: string): boolean {
  if (left === right) {
    return true;
  }

  return GUID_TEXT.test(left)
    && GUID_TEXT.test(right)
    && left.toLowerCase() === right.toLowerCase();
}

export function sortLedgerPeriodsDescending(periods: LedgerPeriod[]): LedgerPeriod[] {
  return [...periods].sort((left, right) =>
    right.fiscalYear - left.fiscalYear ||
    right.periodNo - left.periodNo ||
    left.periodId.localeCompare(right.periodId));
}

/**
 * The latest closed period is the default subject: the trial balance and P&L read the
 * closed-period summary, so an open period would land on the "not yet closed" notice.
 */
export function resolveDefaultPostedLedgerPeriodId(periods: LedgerPeriod[]): string | null {
  const sorted = sortLedgerPeriodsDescending(periods);
  return (sorted.find((period) => period.status !== "Open") ?? sorted[0])?.periodId ?? null;
}

export function toTrialBalanceLine(line: LedgerPeriodTrialBalanceLine): LedgerTrialBalanceLine {
  return {
    accountName: line.accountName,
    accountType: line.accountType,
    symbol: line.symbol,
    financialAccountId: line.financialAccountId,
    balance: line.balance,
    ...(line.balanceExact !== undefined ? { balanceExact: line.balanceExact } : {}),
    balanceProofSubjectId: line.balanceProofSubjectId,
    balanceProofScope: line.balanceProofScope,
    balanceProofCurrency: line.balanceProofCurrency,
    ...(line.balanceAmountPassport ? { balanceAmountPassport: line.balanceAmountPassport } : {}),
    journalEntryIds: line.journalEntryIds,
    ledgerEntryIds: line.ledgerEntryIds,
    entryCount: line.entryCount,
    security: null,
    dimensions: line.dimensions ?? null,
    accountingBasis: line.accountingBasis,
    ...(line.accountingPolicyId !== undefined ? { accountingPolicyId: line.accountingPolicyId } : {}),
    ...(line.accountingPolicyVersion !== undefined ? { accountingPolicyVersion: line.accountingPolicyVersion } : {}),
    ruleId: line.ruleId ?? null,
    ruleVersion: line.ruleVersion ?? null,
    sourceEventId: line.sourceEventId ?? null,
    sourceJournalEntryId: line.sourceJournalEntryId ?? null
  };
}

export function periodStatusLabel(status: LedgerPeriod["status"]): string {
  switch (status) {
    case "HardClosed":
      return "Hard closed";
    case "SoftClosed":
      return "Soft closed";
    default:
      return "Open";
  }
}

function periodStatusTone(status: LedgerPeriod["status"]): PostedLedgerPeriodOptionViewModel["statusTone"] {
  switch (status) {
    case "HardClosed":
      return "success";
    case "SoftClosed":
      return "default";
    default:
      return "warning";
  }
}

export function buildPostedLedgerPeriodOptions(
  periods: LedgerPeriod[],
  selectedPeriodId: string | null
): PostedLedgerPeriodOptionViewModel[] {
  return sortLedgerPeriodsDescending(periods).map((period) => {
    const label = period.label.trim() || `FY${period.fiscalYear} P${period.periodNo}`;
    const statusLabel = periodStatusLabel(period.status);
    return {
      id: period.periodId,
      label,
      detail: `${period.startDate} to ${period.endDate}`,
      statusLabel,
      statusTone: periodStatusTone(period.status),
      isSelected: period.periodId === selectedPeriodId,
      ariaLabel: `Ledger period ${label}, ${period.startDate} to ${period.endDate}, ${statusLabel}`
    };
  });
}

export function buildPostedLedgerPnlViewState({
  pnl,
  loading,
  error,
  periodLabel,
  selectedBasis = DEFAULT_ACCOUNTING_BASIS,
  baseCurrency = null,
  trialBalanceRows = [],
  availableBasisCount = 1
}: {
  pnl: LedgerPeriodPnlSummary | null;
  loading: boolean;
  error: ApiErrorDisplay | null;
  periodLabel: string | null;
  /**
   * The basis the trial balance beside this panel is showing. The endpoint aggregates revenue and
   * expense across every basis the period holds, so without this a GAAP trial balance sat next to
   * a P&L that double-counted Primary and GAAP together.
   */
  selectedBasis?: AccountingBasisKind;
  /** The book's base currency; posted amounts are in book units, not dollars. */
  baseCurrency?: string | null;
  /**
   * How many accounting bases the selected period holds. The variance below is a period-level
   * figure derived across all of them and cannot be split, so on a mixed period it has to be
   * labelled rather than left to read as the selected basis's own.
   */
  availableBasisCount?: number;
  trialBalanceRows?: readonly Pick<LedgerTrialBalanceLine, "accountingBasis">[];
}): PostedLedgerPnlViewState {
  const description = periodLabel
    ? `Revenue, expense, and net-income totals from the posted journal for ${periodLabel}.`
    : "Revenue, expense, and net-income totals from the posted journal for the selected period.";

  if (error) {
    return {
      title: "P&L summary",
      description,
      state: "error",
      items: [],
      signoffLabel: null,
      signoffTone: "outline",
      emptyText: "P&L summary is unavailable for the selected period.",
      errorText: error.summary
    };
  }

  if (!pnl) {
    return {
      title: "P&L summary",
      description,
      state: loading ? "loading" : "empty",
      items: [],
      signoffLabel: null,
      signoffTone: "outline",
      emptyText: loading
        ? "Loading the posted-journal P&L summary."
        : "The posted-journal P&L summary appears once the selected period has a closed-period summary.",
      errorText: null
    };
  }

  // The period endpoint sums the trial balance lines across all bases. Filter
  // first so the panel agrees with the basis selected in the adjacent table.
  const detail = [...pnl.revenueLines, ...pnl.expenseLines];
  const bases = new Set([...trialBalanceRows, ...detail].map(row => row.accountingBasis ?? DEFAULT_ACCOUNTING_BASIS));
  if (!bases.size && pnl.accountingBasis) bases.add(pnl.accountingBasis);
  const basisCount = Math.max(availableBasisCount, bases.size);
  const hasLineDetail = detail.length > 0;
  const missingBasis = !bases.has(selectedBasis) && (hasLineDetail || (bases.size === 1 && basisCount === 1));
  const currency = baseCurrency?.trim().toUpperCase() || null;
  const places = currencyMinorUnits(currency ?? undefined);
  function legacyValue(value: number) {
    if (!Number.isFinite(value)) return null;
    const parsed = parseExactDecimal(value);
    if (!parsed || parsed.scale > 28) return null;
    // Older lines, aggregate-only responses and variance have no exact field.
    // Do not claim precision if their smallest displayed unit is unsafe.
    const limit = BigInt(Number.MAX_SAFE_INTEGER);
    if (parsed.coefficient > limit || parsed.coefficient < -limit
      || Math.abs(value) > Number.MAX_SAFE_INTEGER / 10 ** places) return null;
    return exactDecimalText(parsed);
  }

  function sumBalances(lines: LedgerPeriodTrialBalanceLine[]) {
    const balances: string[] = [];
    for (const line of lines) {
      if ((line.accountingBasis ?? DEFAULT_ACCOUNTING_BASIS) !== selectedBasis) continue;
      const scope = line.balanceProofScope;
      if (scope && (scope.periodId !== pnl?.periodId || scope.ledgerBookId !== pnl?.ledgerBookId)) return null;
      if (line.balanceProofCurrency && line.balanceProofCurrency.trim().toUpperCase() !== currency) return null;
      const value = line.balanceExact === undefined ? legacyValue(line.balance) : line.balanceExact;
      const parsed = typeof value === "string" ? parseExactDecimal(value) : null;
      // Compare the wire representations for compatibility only. The original
      // decimal digits, including those beyond a JS number, feed the sum.
      if (!parsed || parsed.scale > 28 || !Number.isFinite(line.balance) || Number(value) !== line.balance) return null;
      balances.push(exactDecimalText(parsed));
    }
    return sumExactDecimals(balances);
  }

  // Only an observed basis can have a confirmed zero on an empty side.
  const totalRevenue = missingBasis ? null : hasLineDetail ? sumBalances(pnl.revenueLines) : legacyValue(pnl.totalRevenue);
  const totalExpenses = missingBasis ? null : hasLineDetail ? sumBalances(pnl.expenseLines) : legacyValue(pnl.totalExpenses);
  const netIncome = missingBasis ? null : hasLineDetail ? subtractExactDecimals(totalRevenue, totalExpenses) : legacyValue(pnl.netIncome);
  const net = parseExactDecimal(netIncome);
  const variance = pnl.periodOnPeriodVariance === null ? null : legacyValue(pnl.periodOnPeriodVariance);

  function money(value: string | null, signed = false) {
    if (value === null) return VALUE_STATE_LABELS.unavailable;
    const decimals = Math.max(places, value.split(".")[1]?.length ?? 0);
    const amount = formatCurrencyAmount(value, currency, { signed, decimals });
    return currency ? amount : `${amount} (currency unavailable)`;
  }

  const items: PostedLedgerPnlItemViewModel[] = [
    { id: "revenue", label: "Total revenue", value: money(totalRevenue), tone: "default" },
    { id: "expenses", label: "Total expenses", value: money(totalExpenses), tone: "default" },
    {
      id: "net-income",
      label: "Net income",
      value: money(netIncome, true),
      tone: !net || net.coefficient === 0n ? "default" : net.coefficient < 0n ? "danger" : "success"
    },
    {
      id: "variance",
      label: "Period-on-period variance",
      // Carried through, not recomputed: the endpoint derives it across every basis the period
      // holds. Scoping the totals above without saying so left a basis-scoped net income sitting
      // beside a cross-basis variance as though they were one set of figures.
      value: pnl.periodOnPeriodVariance === null
        ? "No prior period"
        : basisCount > 1
          ? `${money(variance, true)} (all bases)`
          : missingBasis ? `${money(variance, true)} (period total)` : money(variance, true),
      tone: "default"
    },
    {
      id: "open-breaks",
      label: "Open breaks",
      value: formatCount(pnl.openBreakCount),
      tone: pnl.openBreakCount > 0 ? "warning" : "success"
    }
  ];

  // A period whose summary carried no revenue or expense line detail leaves nothing to scope by,
  // so the endpoint's cross-basis totals are all there is. Say so rather than presenting them as
  // the selected basis's own.
  if (missingBasis) {
    items.push({
      id: "basis-scope", label: "Basis scope", tone: "warning",
      value: `No posted balances confirm the ${accountingBasisDisplayName(selectedBasis)} basis for this period.`
    });
  } else if (basisCount > 1 && !hasLineDetail) {
    items.push({
      id: "basis-scope",
      label: "Basis scope",
      value: `Period total across all ${basisCount} bases, not ${accountingBasisDisplayName(selectedBasis)} alone`,
      tone: "warning"
    });
  }

  const signoffLabel = pnl.signoffStatus === "NotRequired" ? "Sign-off not required"
    : pnl.signoffStatus === "Pending" ? "Sign-off pending"
      : pnl.signoffStatus === "SignedOff" ? "Signed off"
        : "Sign-off rejected";
  const signoffTone: PostedLedgerPnlViewState["signoffTone"] =
    pnl.signoffStatus === "SignedOff" ? "success"
      : pnl.signoffStatus === "Pending" ? "warning"
        : pnl.signoffStatus === "Rejected" ? "danger"
          : "outline";

  return {
    title: "P&L summary",
    description,
    state: "ready",
    items,
    signoffLabel,
    signoffTone,
    emptyText: "",
    errorText: null
  };
}

/** Describe the supplied normal-side amount; never infer an asset or payable from its sign. */
function postedMovementLabel(row: AccountingTrialBalanceRowViewModel | undefined): string {
  if (!row) return VALUE_STATE_LABELS.unavailable;
  const amount = parseExactDecimal(row.balanceExact ?? row.balance);
  if (!amount) return VALUE_STATE_LABELS.unavailable;
  if (amount.coefficient === 0n) return "No net movement";
  // The same normal sides used by TrialBalanceTable for the canonical ledger account types.
  const accountType = row.accountType.toLowerCase();
  const debitNormal = accountType === "asset" || accountType === "expense";
  const creditNormal = accountType === "liability" || accountType === "equity" || accountType === "revenue";
  if (!debitNormal && !creditNormal) return "Selected-period movement";
  return (amount.coefficient < 0n ? creditNormal : debitNormal) ? "Net debit movement" : "Net credit movement";
}

export function buildAccountingPostedLedgerViewState({
  periods,
  periodsLoading,
  periodsError,
  booksErrorText,
  booksLoading = false,
  selectedPeriodId,
  periodNotice,
  trialBalanceRows,
  trialBalanceLoading,
  trialBalanceError,
  pnl,
  pnlLoading,
  pnlError,
  selectedRowId,
  selectedBasis,
  accountFilter,
  selectedBookLabel,
  baseCurrency,
  bookScopeLabel = null,
  bookOptions
}: {
  periods: LedgerPeriod[];
  periodsLoading: boolean;
  periodsError: ApiErrorDisplay | null;
  booksErrorText: string | null;
  /** Book discovery gates every request below it, so it reads as loading on the period selector. */
  booksLoading?: boolean;
  selectedPeriodId: string | null;
  periodNotice: string | null;
  trialBalanceRows: LedgerTrialBalanceLine[];
  trialBalanceLoading: boolean;
  trialBalanceError: ApiErrorDisplay | null;
  pnl: LedgerPeriodPnlSummary | null;
  pnlLoading: boolean;
  pnlError: ApiErrorDisplay | null;
  selectedRowId: string | null;
  selectedBasis: AccountingBasisKind;
  accountFilter: string;
  /** Names the book the periods below belong to; null until the books land. */
  selectedBookLabel: string | null;
  baseCurrency: string | null;
  bookOptions: PostedLedgerBookOption[];
  bookScopeLabel?: string | null;
}): AccountingPostedLedgerViewState {
  const selectedPeriod = periods.find((period) => period.periodId === selectedPeriodId) ?? null;
  const periodLabel = selectedPeriod
    ? (selectedPeriod.label.trim() || `FY${selectedPeriod.fiscalYear} P${selectedPeriod.periodNo}`)
    : null;
  const scopeLabel = periodLabel
    ? `the posted journal for period ${periodLabel}`
    : "the posted journal";

  const base = buildAccountingTrialBalanceViewState({
    runId: null,
    rows: trialBalanceRows,
    selectedRowId,
    selectedBasis,
    accountFilter,
    loading: trialBalanceLoading,
    error: trialBalanceError,
    scopeLabel,
    // These rows are a posted book's, so their balances carry the book's base currency.
    currency: baseCurrency,
    // And their journal evidence resolves by period, not by run.
    periodId: selectedPeriodId
  });
  const trialBalance: AccountingTrialBalanceViewState = {
    ...base,
    // Distinct copy and a distinct detail-panel id from the strategy-run explorer's
    // panel so the two surfaces never read as the same book (and both can render
    // on the ledger workstream without colliding aria ids or test queries).
    detailPanelId: POSTED_LEDGER_DETAIL_PANEL_ID,
    rows: base.rows.map((row) => ({ ...row, detailPanelId: POSTED_LEDGER_DETAIL_PANEL_ID })),
    selectedDetail: base.selectedDetail ? {
      ...base.selectedDetail,
      description: `${base.selectedDetail.description} Selected-period movement excludes opening balances. Use Closing balances vs prior close for cumulative balances.`,
      statusLabel: postedMovementLabel(base.rows.find((row) => row.rowId === base.selectedRowId)),
      fields: base.selectedDetail.fields.map((field) => field.label === "Balance"
        ? { ...field, label: "Selected-period movement" } : field)
    } : null,
    emptyTitle: "No posted trial balance lines",
    accountFilterLabel: "Filter posted-journal GL accounts",
    detailEmptyAriaLabel: "No posted-journal trial-balance account selected"
  };

  return {
    title: "Posted-journal trial balance",
    description: "Account balances from the immutable journal — the fund's book of record — scoped by ledger period; strategy-run ledgers are simulations and live in the strategy-run explorer below.",
    sourceBadgeLabel: "Source: posted journal",
    periodSelector: {
      label: "Ledger period",
      options: buildPostedLedgerPeriodOptions(periods, selectedPeriodId),
      loading: periodsLoading || booksLoading,
      loadingText: booksLoading
        ? "Loading ledger books."
        : periodsLoading ? "Loading ledger periods." : null,
      errorText: booksErrorText ?? periodsError?.summary ?? null,
      errorDetails: periodsError?.details ?? [],
      // "Create a ledger book" is an instruction, and it must not appear while the request that
      // would have found one is still in flight or has failed.
      emptyText: periodsLoading || booksLoading || periodsError || booksErrorText || periods.length > 0
        ? null
        : "No ledger periods exist yet. Create a ledger book and period in Accounting → Configure to start the book of record."
    },
    periodNotice,
    selectedBookLabel,
    bookOptions,
    baseCurrency,
    bookScopeLabel,
    periodCompletedAt: pnl?.completedAt ?? null,
    trialBalance,
    pnl: buildPostedLedgerPnlViewState({
      pnl,
      loading: pnlLoading,
      error: pnlError,
      periodLabel,
      selectedBasis,
      baseCurrency,
      trialBalanceRows
    })
  };
}

export function useAccountingPostedLedgerViewModel(
  workstream: AccountingWorkstream,
  services: AccountingPostedLedgerServices = defaultAccountingPostedLedgerServices,
  // Opt-in because the journal is the one request here whose cost scales with the size of the
  // book: a production month's posted entries are returned in full. Only a consumer that renders
  // them should pay for them. AccountingPostedLedgerSection does not, so it does not ask.
  //
  // `enabled` pauses every request while retaining the selection. A consumer that unmounts to stop
  // requesting loses the operator's chosen book and period with it; one that stays mounted and
  // sets this keeps them.
  //
  // `requestedPeriodId` is the period the shared route names, read from the URL by the consumer.
  // Passed in rather than read here so this stays a headless hook, and so the value is available
  // in the same render the hook runs -- a consumer that fed it back from a later hook would be one
  // render behind, which is the whole class of bug this scoping has already produced twice.
  {
    includeJournal = false,
    enabled = true,
    requestedPeriodId = null
  }: { includeJournal?: boolean; enabled?: boolean; requestedPeriodId?: string | null } = {}
): AccountingPostedLedgerViewModel {
  const [books, setBooks] = useState<LedgerBook[]>([]);
  const [selectedBookId, setSelectedBookId] = useState<string | null>(null);
  const [booksErrorText, setBooksErrorText] = useState<string | null>(null);
  // Book discovery gates every request below it, so an untracked one left the period
  // selector reporting "no ledger periods exist yet -- create a ledger book" while the books
  // request was still in flight: an instruction to create accounting data, during a load.
  const [booksLoading, setBooksLoading] = useState(false);
  // Whether a successful books response has landed. Same distinction the period settlement makes,
  // for the same reason: an empty book list left by an outage says nothing about what this
  // deployment holds, and acting on it as though it did destroys the operator's link.
  const [booksSettled, setBooksSettled] = useState(false);
  // Whether the operator has chosen the current period by hand since this surface last had an
  // answer of its own about what the book holds. A retained tab's cached options stay selectable
  // through a failed refresh, so a choice made from them is real -- and has to reach the shared
  // route even though nothing has settled. Distinct from merely still HOLDING a period, which is
  // what must not be published.
  const [periodChosenByOperator, setPeriodChosenByOperator] = useState(false);
  // Which book's period request has finished SUCCESSFULLY. A caller cannot tell "no periods yet"
  // from "no periods at all" by watching the loading flags: between books landing and the period
  // effect setting its own flag there is a render where nothing is loading and the list is still
  // empty. Only a successful response settles the question -- a failure leaves it open, because
  // an empty list from an outage means nothing about what the book holds.
  const [periodsLoadedForBookId, setPeriodsLoadedForBookId] = useState<string | null>(null);
  // A tab that stays mounted while idle keeps its last successful period response. On the way back
  // it refreshes -- and until that response lands, its cached list is not an authority on what the
  // book holds: a sibling tab may have selected a period closed since. Left marked settled, route
  // resolution judged the sibling's period against the stale list, rejected it, and wrote the old
  // one back before the new response arrived.
  //
  // Reset during render rather than in an effect. Route resolution reads `periodsSettled` in the
  // very commit `enabled` flips, and an effect's write lands one render too late to stop it.
  // Which book the periods currently held came from -- deliberately distinct from the settlement
  // marker above. A list can be correctly LABELLED (this book's, from the last good response)
  // without being an AUTHORITY on what the book holds right now. A ref because it is read only
  // inside the request callbacks below: never during render, and never as an effect dependency.
  const periodsBookIdRef = useRef<string | null>(null);
  const [settledWhileEnabled, setSettledWhileEnabled] = useState(enabled);
  if (settledWhileEnabled !== enabled) {
    setSettledWhileEnabled(enabled);
    setPeriodsLoadedForBookId(null);
    // Books need the same reset, and for the same reason one level up: a sibling tab can add or
    // remove a book while this one is idle, so the list this tab still holds is not an authority
    // on what the deployment has until its own refresh lands. Left settled, route resolution
    // judged the sibling's book against the stale list, called it absent, and wrote the old one
    // back into the shared URL before getBooks returned.
    setBooksSettled(false);
    // The choice belonged to the last time this tab was on screen. Coming back it is holding a
    // period again, not choosing one, and holding is not grounds to publish.
    setPeriodChosenByOperator(false);
  }
  const [periods, setPeriods] = useState<LedgerPeriod[]>([]);
  const [periodsLoading, setPeriodsLoading] = useState(false);
  const [periodsError, setPeriodsError] = useState<ApiErrorDisplay | null>(null);
  const [selectedPeriodId, setSelectedPeriodId] = useState<string | null>(null);
  const [periodNotice, setPeriodNotice] = useState<string | null>(null);
  const [trialBalanceRows, setTrialBalanceRows] = useState<LedgerTrialBalanceLine[]>([]);
  const [trialBalanceLoading, setTrialBalanceLoading] = useState(false);
  const [trialBalanceError, setTrialBalanceError] = useState<ApiErrorDisplay | null>(null);
  const [pnl, setPnl] = useState<LedgerPeriodPnlSummary | null>(null);
  const [pnlLoading, setPnlLoading] = useState(false);
  const [pnlError, setPnlError] = useState<ApiErrorDisplay | null>(null);
  const [selectedRowId, setSelectedRowId] = useState<string | null>(null);
  const [selectedBasis, setSelectedBasis] = useState<AccountingBasisKind>(DEFAULT_ACCOUNTING_BASIS);
  const [accountFilter, setAccountFilter] = useState("");
  const [journalLines, setJournalLines] = useState<PostedLedgerJournalLine[]>([]);
  const [journalLoading, setJournalLoading] = useState(false);
  const [journalAttempt, setJournalAttempt] = useState(0);
  const [journalErrorText, setJournalErrorText] = useState<string | null>(null);

  /**
   * Whether a successful response has established what the selected book holds. Only a success
   * settles it: an empty list left by a failure says nothing about the book, and an empty list
   * that HAS settled is the book answering that it holds no periods at all.
   */
  const periodsSettled = periodsLoadedForBookId !== null && periodsLoadedForBookId === selectedBookId;

  /**
   * Drops everything that only means something within one ledger book. The book label and base
   * currency come off the selected book, so figures left behind after it goes render unlabelled
   * and read as belonging to whatever book is chosen next.
   */
  const clearBookScopedState = useCallback(() => {
    setSelectedPeriodId(null);
    // Clearing the id alone was not enough: the periods array still held book A's, so the
    // selection-validation effect immediately re-picked A's default and loaded its figures under
    // B's label and currency -- and left them there indefinitely if B's period request hung.
    setPeriods([]);
    setPeriodNotice(null);
    setTrialBalanceRows([]);
    setPnl(null);
    setJournalLines([]);
    setJournalErrorText(null);
    setSelectedRowId(null);
    setPeriodsLoadedForBookId(null);
    setPeriodChosenByOperator(false);
    periodsBookIdRef.current = null;
  }, []);

  // Everything below the book -- the period selection, the figures, the entries -- means something
  // only within one book, so a change of book has to drop it. That was the job of each path that
  // changes the book, and one path forgot: when discovery finds the selected book gone it falls
  // back to the first available WITHOUT clearing. The report and journal effects key off
  // selectedPeriodId rather than selectedBookId, so the outgoing book's period survived and its
  // figures reloaded under the fallback book's label and base currency.
  //
  // Made an invariant of the change itself rather than a duty of each caller, so the next path to
  // move the book cannot forget. Render-phase for the same reason as the reset above: the report
  // effects would otherwise read the outgoing selection in the commit the book changes.
  const [scopedBookId, setScopedBookId] = useState<string | null>(null);
  if (scopedBookId !== selectedBookId) {
    setScopedBookId(selectedBookId);
    clearBookScopedState();
  }

  useEffect(() => {
    if (workstream !== "ledger" || !enabled) {
      return;
    }

    let cancelled = false;
    setBooksErrorText(null);
    setBooksLoading(true);
    services.getBooks()
      .then((rows) => {
        if (cancelled) return;
        // Served in the canonical order (LedgerBookOrdering) and consumed as sent. Re-sorting
        // here is what made the two workstations disagree: the order is decided by
        // StringComparer.OrdinalIgnoreCase over names and Guid order over ids, and neither can be
        // reproduced in a browser — JavaScript has no simple-uppercase mapping, its case data is a
        // different Unicode version from the runtime's, and Guid orders by .NET's byte groups
        // rather than by the textual form. `rows[0]` is the default book, so a re-sort that
        // disagreed anywhere put the two lanes on different books, periods and figures.
        setBooks(rows);
        setBooksSettled(true);
        if (rows.length === 0) {
          // No book means no scope for anything below, and the period effect will not run to
          // clear it.
          clearBookScopedState();
        }
        // Scope to one book before any period is chosen. Unscoped, the period list spans every
        // book and the default lands on whichever book owns the globally latest closed period —
        // presented under this panel's fixed scope label as though it were the only book.
        setSelectedBookId((current) =>
          current !== null && rows.some((book) => book.ledgerBookId === current)
            ? current
            : rows[0]?.ledgerBookId ?? null);
      })
      .catch((err) => {
        if (cancelled) return;
        setBooks([]);
        // Deliberately not settled, so nothing downstream reads this empty list as an answer.
        setBooksSettled(false);
        setSelectedBookId(null);
        // The previous book's periods, balances and P&L are book-scoped, and the label and base
        // currency that named them come off the selected book -- so leaving them rendered a book's
        // figures with nothing saying whose they were, indefinitely, since the period effect does
        // not run without a selected book. The desktop workstation drops them for the same reason.
        clearBookScopedState();
        // Without this the period effect simply never runs and the screen renders its ordinary
        // "no ledger periods exist yet" empty state, telling operators to create accounting data
        // during what is actually an API outage.
        setBooksErrorText(describeApiError(err, "Ledger books failed to load.").summary);
      })
      .finally(() => {
        if (!cancelled) {
          setBooksLoading(false);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [clearBookScopedState, enabled, services, workstream]);

  useEffect(() => {
    if (workstream !== "ledger" || !enabled || selectedBookId === null) {
      // No book means no period request will run -- and nothing else will ever clear one that was
      // in flight when the book went away, because cancellation suppresses its own `finally`. The
      // selector then sat on its loading card forever, hiding the very book error that caused it.
      // The error goes too: it belonged to a request for a book that is no longer selected.
      setPeriodsLoading(false);
      setPeriodsError(null);
      return;
    }

    let cancelled = false;
    setPeriodsLoading(true);
    setPeriodsError(null);

    services.getPeriods({ ledgerBookId: selectedBookId })
      .then((rows) => {
        if (!cancelled) {
          setPeriods(rows);
          periodsBookIdRef.current = selectedBookId;
          setPeriodsLoadedForBookId(selectedBookId);
        }
      })
      .catch((err) => {
        if (!cancelled) {
          // Emptying the list here was a misstatement during a partial outage. A returning tab
          // whose period request fails while its journal request succeeds still holds a valid
          // selection, so it rendered governed entries under a selector saying no period was
          // available and a scope label naming none — posted entries with nothing saying which
          // period they belong to. This book's last good list is still correctly labelled, so it
          // stays; another book's leftovers would name the wrong scope, so those go.
          if (periodsBookIdRef.current !== selectedBookId) {
            setPeriods([]);
            periodsBookIdRef.current = null;
          }
          // Deliberately not settled — separately from whether the list is retained above. A
          // failed request is not an authoritative "this book has no periods": treating it as one
          // let a deep link's period be judged invalid against an empty list, and the route
          // write-back then dropped periodId from the URL — destroying the operator's bookmark
          // over a transient 500. Left unsettled, the link stays pending and survives to be
          // retried, and route resolution keeps waiting rather than trusting the retained list.
          setPeriodsError(describeApiError(err, "Ledger periods failed to load."));
        }
      })
      .finally(() => {
        if (!cancelled) {
          setPeriodsLoading(false);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [enabled, selectedBookId, services, workstream]);

  useEffect(() => {
    // Nothing to validate a selection against until the periods land. Resetting here would
    // clobber a caller-supplied selection (a deep link's ?periodId=) on the first render and
    // fight whoever re-applies it.
    //
    // A SETTLED empty list is not that case: it is the book answering that it holds no periods at
    // all, so whatever is still selected does not exist. Left selected, a returning tab reloaded
    // that period's figures and wrote it back into the shared route -- showing results for a
    // period its own selector no longer offered, after a sibling had already established it was
    // gone.
    if (periods.length === 0) {
      if (periodsSettled && selectedPeriodId !== null) {
        setSelectedPeriodId(null);
        setSelectedRowId(null);
      }
      return;
    }

    const hasSelection = selectedPeriodId !== null &&
      periods.some((period) => period.periodId === selectedPeriodId);
    if (hasSelection) {
      return;
    }

    setSelectedPeriodId(resolveDefaultPostedLedgerPeriodId(periods));
  }, [periods, periodsSettled, selectedPeriodId]);

  // The shared route names a period this hook holds no answer for, and cannot get one: the list it
  // has is a retained one that no successful response has replaced. Whatever is selected here is
  // then NOT the scope the route asks for, so loading its figures put one period's balances and
  // entries on screen while the URL named another -- a link that does not reproduce what it opens.
  // Periods settling resolves it either way, so this only holds during an actual outage.
  const routePeriodUnresolved = requestedPeriodId !== null
    && selectedPeriodId !== null
    && !periodIdsMatch(requestedPeriodId, selectedPeriodId)
    && !periodsSettled
    // A period the operator picked from the list in front of them is the scope on screen, so its
    // figures load. Left suppressed, choosing a cached period during an outage showed that period
    // in the selector and never loaded anything for it.
    && !periodChosenByOperator;

  useLayoutEffect(() => {
    if (!selectedPeriodId || workstream !== "ledger" || !enabled || routePeriodUnresolved) {
      setTrialBalanceRows([]);
      setTrialBalanceError(null);
      setTrialBalanceLoading(false);
      setPnl(null);
      setPnlError(null);
      setPnlLoading(false);
      setPeriodNotice(null);
      return;
    }

    let cancelled = false;
    // Drop the outgoing period's figures before requesting the new one. The period label and
    // scope re-render from selectedPeriodId immediately, and the trial-balance view state counts
    // retained rows as "ready" even while loading, so keeping them would present one period's
    // balances under another period's name — indefinitely if the request never settles.
    setTrialBalanceRows([]);
    setPnl(null);
    setTrialBalanceLoading(true);
    setTrialBalanceError(null);
    setPnlLoading(true);
    setPnlError(null);
    setPeriodNotice(null);

    // A 404 on either report means the period has no closed-period summary yet —
    // an expected state for open periods, surfaced as a notice rather than a failure.
    const describeMissingSummary = () =>
      "This period has no closed-period summary yet. Trial balance and P&L publish from the posted journal when the period closes.";

    services.getTrialBalance(selectedPeriodId)
      .then((rows) => {
        if (!cancelled) {
          const lines = rows.map(toTrialBalanceLine);
          setTrialBalanceRows(lines);
          // Resolved from the rows themselves. Carrying GAAP or Tax across a period change filters
          // every row out of a period that only holds Primary, and the period reads as having no
          // trial balance even though it loaded successfully.
          setSelectedBasis(resolveAvailableAccountingBasis(lines));
        }
      })
      .catch((err) => {
        if (cancelled) {
          return;
        }

        setTrialBalanceRows([]);
        if (isApiError(err) && err.status === 404) {
          setPeriodNotice(describeMissingSummary());
        } else {
          setTrialBalanceError(describeApiError(err, "Posted-journal trial balance failed to load."));
        }
      })
      .finally(() => {
        if (!cancelled) {
          setTrialBalanceLoading(false);
        }
      });

    services.getPnlSummary(selectedPeriodId)
      .then((summary) => {
        if (cancelled) return;
        if (!selectedBookId || !periodIdsMatch(summary.ledgerBookId, selectedBookId)
          || !periodIdsMatch(summary.periodId, selectedPeriodId)) {
          setPnlError({ summary: "The P&L summary does not match the selected book and period.", details: [] });
          return;
        }
        if (!Array.isArray(summary.revenueLines) || !Array.isArray(summary.expenseLines)) {
          setPnlError({ summary: "The P&L summary is missing its revenue or expense detail.", details: [] });
          return;
        }
        setPnl(summary);
      })
      .catch((err) => {
        if (cancelled) {
          return;
        }

        setPnl(null);
        if (isApiError(err) && err.status === 404) {
          setPeriodNotice(describeMissingSummary());
        } else {
          setPnlError(describeApiError(err, "Posted-journal P&L summary failed to load."));
        }
      })
      .finally(() => {
        if (!cancelled) {
          setPnlLoading(false);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [enabled, routePeriodUnresolved, selectedBookId, selectedPeriodId, services, workstream]);

  useLayoutEffect(() => {
    if (!includeJournal || !selectedBookId || !selectedPeriodId || workstream !== "ledger" || !enabled || routePeriodUnresolved) {
      setJournalLines([]);
      setJournalErrorText(null);
      setJournalLoading(false);
      return;
    }

    let cancelled = false;
    // Same reason as the trial balance above: these entries are the outgoing period's evidence.
    setJournalLines([]);
    setJournalLoading(true);
    setJournalErrorText(null);

    services.getJournalEntries(selectedPeriodId)
      .then((entries) => {
        if (cancelled) return;
        // A partially matching journal would still mislabel links, counts and
        // exports. Reject the entire response before projecting any entry.
        if (!Array.isArray(entries) || entries.some(entry =>
          !entry?.journalEntryId || !entry.ledgerBookId || !periodIdsMatch(entry.ledgerBookId, selectedBookId)
          || !entry.periodId || !periodIdsMatch(entry.periodId, selectedPeriodId)
          || !Array.isArray(entry.lines) || entry.lines.some(line =>
            !line?.journalEntryId || !periodIdsMatch(line.journalEntryId, entry.journalEntryId)))) {
          setJournalErrorText("The returned journal does not match the selected book and period. Entries and downloads are hidden.");
          return;
        }
        setJournalLines(entries.map(toLedgerJournalLine));
      })
      .catch((err) => {
        if (cancelled) {
          return;
        }

        setJournalLines([]);
        // An existing period without postings returns HTTP 200 and an empty
        // array. This endpoint returns 404 when the period itself is missing.
        setJournalErrorText(isApiError(err) && err.status === 404
          ? "The selected ledger period could not be found. Choose another period or retry."
          : describeApiError(err, "Posted journal entries failed to load.").summary);
      })
      .finally(() => {
        if (!cancelled) {
          setJournalLoading(false);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [enabled, routePeriodUnresolved, selectedBookId, selectedPeriodId, services, workstream, includeJournal, journalAttempt]);

  /** The operator picking a period. Records the choice, which is what lets it supersede a route
   * request this surface cannot resolve. */
  const selectPeriod = useCallback((periodId: string) => {
    setSelectedPeriodId(periodId);
    setPeriodChosenByOperator(true);
    setSelectedRowId(null);
  }, []);

  /**
   * The route applying a period it named. Deliberately NOT recorded as a choice: it is the shared
   * scope arriving, not the operator making one. Routed through selectPeriod, a link's own period
   * counted as a pick and could then be published back over a newer period the route had moved to
   * -- the exact overwrite the publish rule exists to prevent.
   */
  const applyRoutePeriod = useCallback((periodId: string) => {
    setSelectedPeriodId(periodId);
    setSelectedRowId(null);
  }, []);

  const selectBasis = useCallback((basis: AccountingBasisKind) => {
    setSelectedBasis(basis);
    setSelectedRowId(null);
  }, []);

  const updateAccountFilter = useCallback((value: string) => {
    setAccountFilter(value);
    setSelectedRowId(null);
  }, []);

  const selectedBook = useMemo(
    () => books.find((candidate) => candidate.ledgerBookId === selectedBookId) ?? null,
    [books, selectedBookId]
  );
  const selectedBookLabel = selectedBook ? (selectedBook.displayName.trim() || selectedBook.ledgerBookId) : null;
  const baseCurrency = selectedBook?.baseCurrency?.trim() || null;
  // The book names the fund-structure node it belongs to. Surfaces that dropped it fell back to
  // "All entities", which is an affirmative claim about a book scoped to exactly one.
  // Named by the node the book is scoped to, not by its fund profile: an entity-scoped book under
  // fund-alpha read as "Entity · fund-alpha", which names the fund while claiming to name the
  // entity -- a wrong identity on the card an operator confirms a governed balance against.
  const bookScopeLabel = selectedBook
    ? [selectedBook.fundStructureNodeKind?.trim(), selectedBook.fundStructureNodeId?.trim()]
      .filter(Boolean).join(" · ") || null
    : null;
  const bookOptions = useMemo<PostedLedgerBookOption[]>(
    () => books.map((book) => ({
      id: book.ledgerBookId,
      label: book.displayName.trim() || book.ledgerBookId,
      baseCurrency: book.baseCurrency,
      isSelected: book.ledgerBookId === selectedBookId
    })),
    [books, selectedBookId]
  );

  const selectBook = useCallback((ledgerBookId: string) => {
    // Re-selecting the book already on screen is not a scope change. setSelectedBookId would be a
    // no-op for an unchanged id, so the period effect would never re-run, while the clearing below
    // had already emptied the ledger -- leaving the panel blank until another book was chosen.
    if (ledgerBookId === selectedBookId) {
      return;
    }

    setSelectedBookId(ledgerBookId);
    // The incoming book's periods are a different set entirely; keeping the outgoing selection
    // would request a period that does not belong to it.
    clearBookScopedState();
  }, [clearBookScopedState, selectedBookId]);

  const view = useMemo(
    () => buildAccountingPostedLedgerViewState({
      periods,
      periodsLoading,
      periodsError,
      booksErrorText,
      booksLoading,
      selectedPeriodId,
      periodNotice,
      trialBalanceRows,
      trialBalanceLoading,
      trialBalanceError,
      pnl,
      pnlLoading,
      pnlError,
      selectedRowId,
      selectedBasis,
      accountFilter,
      selectedBookLabel,
      baseCurrency,
      bookScopeLabel,
      bookOptions
    }),
    [
      accountFilter,
      baseCurrency,
      bookOptions,
      bookScopeLabel,
      booksErrorText,
      booksLoading,
      selectedBookLabel,
      periodNotice,
      periods,
      periodsError,
      periodsLoading,
      pnl,
      pnlError,
      pnlLoading,
      selectedBasis,
      selectedPeriodId,
      selectedRowId,
      trialBalanceError,
      trialBalanceLoading,
      trialBalanceRows
    ]
  );

  const period = periods.find((candidate) => candidate.periodId === selectedPeriodId) ?? null;
  const selectedPeriodLabel = period ? (period.label.trim() || `FY${period.fiscalYear} P${period.periodNo}`) : null;
  const selectedPeriod = periodsSettled ? period : null;

  return {
    view,
    selectBook,
    selectPeriod,
    applyRoutePeriod,
    selectBasis,
    updateAccountFilter,
    selectTrialBalanceRow: setSelectedRowId,
    journalLines,
    journalLoading,
    journalErrorText,
    routePeriodUnresolved,
    retryJournal: () => setJournalAttempt(attempt => attempt + 1),
    selectedPeriodId,
    selectedPeriodLabel,
    selectedPeriodVersion: selectedPeriod?.version ?? null,
    selectedBook,
    books,
    selectedPeriod,
    /**
     * True once the selected book's period request has come back successfully. A deep link cannot
     * tell an empty book from a still-loading one without this, and waiting on the loading flags
     * alone leaves the request unresolved forever on a book that genuinely has no periods. A
     * failed request does not settle it: an empty list from an outage says nothing about the book.
     */
    periodsSettled,
    /**
     * True once the books request has come back successfully. Book discovery gates every scope
     * below it, so a consumer that writes the scope somewhere durable -- the URL -- has to be able
     * to tell "this deployment has no books" from "the books request failed".
     */
    booksSettled,
    /**
     * True when the current period was picked by hand. A surface that publishes the scope to the
     * URL needs to tell an operator's choice from a value this hook is merely still holding: the
     * first must reach the shared route even with nothing settled, the second must not.
     */
    periodChosenByOperator
  };
}
