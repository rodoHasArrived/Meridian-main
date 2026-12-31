import {
  currencyMinorUnits, equalExactDecimals, exactDecimalText, parseExactDecimal, subtractExactDecimals, sumExactDecimals
} from "@/lib/exact-financial-value";
import { formatCurrencyAmount, VALUE_STATE_LABELS } from "@/lib/format";
import type { PostedLedgerJournalLine } from "./accounting-screen.posted-ledger.view-model";

type Posting = PostedLedgerJournalLine["postedLines"][number];
type Side = "debit" | "credit";
type Amounts = Record<Side, string | null>;
interface LedgerScope {
  basis: PostedLedgerJournalLine["accountingBasis"];
  bookId: string;
  periodId: string | null;
  fundId: string;
  currency: string | null;
}

export interface LedgerRow extends Amounts {
  id: string;
  journal: PostedLedgerJournalLine;
  posting: Posting | null;
}

const unavailable: Amounts = { debit: null, credit: null };

/** Older books have only a JSON number. Do not present a balance when even the
 * smallest reported or currency unit is outside the safe integer range. */
function legacyAmount(value: number, currency: string | null): string | null {
  if (!Number.isFinite(value) || value < 0) return null;
  const parsed = parseExactDecimal(value);
  if (!parsed || parsed.scale > 28) return null;
  const extra = Math.max(0, currencyMinorUnits(currency ?? undefined) - parsed.scale);
  return parsed.coefficient * 10n ** BigInt(extra) <= BigInt(Number.MAX_SAFE_INTEGER)
    ? exactDecimalText(parsed) : null;
}

function currencyCode(value: unknown) {
  return typeof value === "string" && /^[a-z]{3}$/i.test(value.trim()) ? value.trim().toUpperCase() : null;
}

function postingAmounts(line: Posting, journal: PostedLedgerJournalLine, scope: LedgerScope): Amounts {
  const side = line.debit > 0 && line.credit === 0 ? "debit"
    : line.credit > 0 && line.debit === 0 ? "credit" : null;
  if (!side || !Number.isFinite(line[side]) || line.journalEntryId !== journal.journalEntryId) return unavailable;

  // Debit and credit are functional amounts. Transaction amounts may have a different unit.
  const reference = line.amountPassport;
  const currency = currencyCode(scope.currency);
  if (line.currency && (!currency || currencyCode(line.currency.functionalCurrency) !== currency)) return unavailable;
  if (reference) {
    const identity = reference.identity;
    const source = identity?.scope;
    if (identity?.subjectKind !== "ledger-amount" || reference.unit !== "currency" || reference.isZero !== false
      || (reference.origin !== "sourced" && reference.origin !== "calculated")
      || !currency || currencyCode(reference.currency) !== currency
      || typeof identity.revision !== "string" || !identity.revision.trim()
      || !source?.basis || source.basis !== (scope.basis ?? journal.accountingBasis)
      || identity.subjectId !== `${journal.journalEntryId}:${line.entryId}:${side}`
      || source?.ledgerBookId !== scope.bookId || source.periodId !== scope.periodId
      || (scope.fundId && source.fundProfileId !== scope.fundId)) return unavailable;
  }

  const exact = reference?.exactValue;
  let amount: string | null;
  if (exact === undefined) {
    amount = legacyAmount(line[side], scope.currency);
  } else {
    const parsed = typeof exact === "string" ? parseExactDecimal(exact) : null;
    if (!parsed || parsed.coefficient <= 0n || parsed.scale > 28 || Number(exact) !== line[side]) return unavailable;
    amount = exactDecimalText(parsed);
  }
  if (amount === null) return unavailable;
  return side === "debit" ? { debit: amount, credit: "0" } : { debit: "0", credit: amount };
}

function sumSide(rows: Amounts[], side: Side): string | null {
  const values = rows.map(row => row[side]);
  return values.length && values.every(value => value !== null) ? sumExactDecimals(values) : null;
}

// postingAmounts has already validated and normalized each side. Only the
// opposing side is the literal "0", which cannot increase the sum's scale.
function postingTotal(postings: LedgerRow[], side: Side): string | null {
  if (!postings.length) return null;
  const amounts: string[] = [];
  for (const row of postings) {
    const amount = row[side];
    if (amount === null) return null;
    if (amount !== "0") amounts.push(amount);
  }
  return amounts.length > 1 ? sumExactDecimals(amounts) : amounts[0] ?? "0";
}

export function ledgerGroup(journal: PostedLedgerJournalLine, scope: LedgerScope) {
  const matches = !!scope.bookId && !!scope.periodId && journal.ledgerBookId === scope.bookId
    && journal.periodId === scope.periodId && (!journal.accountingBasis || journal.accountingBasis === scope.basis);
  const postings: LedgerRow[] = (journal.postedLines ?? []).map(posting => ({
    id: `posting:${journal.journalEntryId}:${posting.entryId}`, journal, posting,
    ...(matches ? postingAmounts(posting, journal, scope) : unavailable)
  }));
  const debit = postingTotal(postings, "debit");
  const credit = postingTotal(postings, "credit");
  // The journal DTO has only numeric totals. Check compatibility with its wire
  // representation, but always keep the original decimal digits for arithmetic.
  function summary(total: string | null, reported: number) {
    if (!matches || (postings.length && total === null)) return null;
    return total !== null && Number(total) === reported ? total : legacyAmount(reported, scope.currency);
  }
  const header: LedgerRow = {
    id: `journal:${journal.journalEntryId}`, journal, posting: null,
    debit: summary(debit, journal.totalDebits), credit: summary(credit, journal.totalCredits)
  };
  return { ...journal, header, totals: { debit, credit }, rows: [header, ...postings] };
}

type LedgerGroup = ReturnType<typeof ledgerGroup>;

export function sortLedgerAmounts(groups: LedgerGroup[], side: Side, direction: "asc" | "desc") {
  // Headers from ledgerGroup are validated decimal text or unavailable. Align
  // once per entry so comparisons need neither subtraction nor a text round trip.
  const entries = groups.map(group => ({ group, amount: parseExactDecimal(group.header[side]) }));
  const scale = entries.reduce((max, entry) => Math.max(max, entry.amount?.scale ?? 0), 0);
  const keyed = entries.map(({ group, amount }) => ({
    group, key: amount ? amount.coefficient * 10n ** BigInt(scale - amount.scale) : null
  }));
  const order = direction === "asc" ? 1 : -1;
  keyed.sort(({ key: a }, { key: b }) => {
    if (a === b) return 0;
    if (a === null || b === null) return a === null ? 1 : -1;
    return a < b ? -order : order;
  });
  return keyed.map(entry => entry.group);
}

export function filterLedgerGroups(groups: LedgerGroup[], searchText: string, currency: string | null) {
  const needle = searchText.trim().toLowerCase();
  if (!needle) return groups;
  const matches = (value: unknown) => String(value ?? "").toLowerCase().includes(needle);

  return groups.filter(line => {
    // Retained dimensions can differ from the display names.
    if (matches(line.journalEntryId) || matches(line.description) || matches(line.accountScopeDisplayName)
      || matches(line.entityScopeDisplayName) || matches(line.dimensions?.entityId)
      || matches(line.dimensions?.fundId) || matches(line.dimensions?.instrumentId)) return true;

    for (const { posting } of line.rows) {
      if (posting && (matches(posting.accountName) || matches(posting.symbol) || matches(posting.dimensions?.entityId)
        || matches(posting.dimensions?.fundId) || matches(posting.dimensions?.instrumentId)
        || matches(posting.description))) return true;
    }

    // Subtotals, opposing postings and zero sides often repeat. Keep null
    // distinct from zero and preserve G29 text as well as both display forms.
    const amounts = new Set<string | null>();
    for (const row of line.rows) {
      amounts.add(row.debit);
      amounts.add(row.credit);
    }
    for (const value of amounts) {
      if (matches(value)) return true;
      const display = ledgerMoney(value, currency);
      if (matches(display) || matches(display.replaceAll(",", ""))) return true;
    }
    return false;
  });
}

export function ledgerMoney(value: string | null, currency: string | null) {
  if (value === null) return VALUE_STATE_LABELS.unavailable;
  const decimals = Math.max(currencyMinorUnits(currency ?? undefined), value.split(".")[1]?.length ?? 0);
  const display = formatCurrencyAmount(value, currency, { context: "accounting", decimals });
  return currency ? display : `${display} (currency unavailable)`;
}

export function ledgerFooter(groups: LedgerGroup[], currency: string | null) {
  if (!groups.some(group => group.rows.length > 1)) return null;
  const totals = groups.map(group => group.totals);
  const debit = sumSide(totals, "debit");
  const credit = sumSide(totals, "credit");
  const difference = currencyCode(currency) ? subtractExactDecimals(debit, credit) : null;
  function balanceSource() {
    if (difference === null) return "Balance unavailable";
    if (parseExactDecimal(difference)?.coefficient !== 0n) return `Difference ${ledgerMoney(difference, currency)}`;

    // Both sums validated every total. Identical text needs no second parse,
    // but different scales can still represent the same exact amount.
    const matchesTotal = (value: string | null, total: string | null) =>
      total !== null && (value === total || equalExactDecimals(value, total));
    let agrees = true;
    for (const { header, totals, isBalanced } of groups) {
      if (!matchesTotal(totals.debit, totals.credit)) return "Offsetting journal differences";
      agrees = agrees && isBalanced !== false
        && matchesTotal(header.debit, totals.debit) && matchesTotal(header.credit, totals.credit);
    }
    return agrees ? "Balanced" : "Journal totals disagree";
  }
  return {
    debit: { value: debit, display: ledgerMoney(debit, currency) },
    credit: { value: credit, display: ledgerMoney(credit, currency) },
    source: balanceSource()
  };
}

/** The shown spreadsheet uses the book's minor units and retains any finer posted precision. */
export function ledgerNumberFormat(rows: LedgerRow[], currency: string | null) {
  const places = currencyMinorUnits(currency ?? undefined);
  const digits = rows.reduce((max, row) => Math.max(max,
    row.debit?.split(".")[1]?.length ?? 0, row.credit?.split(".")[1]?.length ?? 0), places);
  const fraction = digits ? `.${"0".repeat(places)}${"#".repeat(digits - places)}` : "";
  return `#,##0${fraction};(#,##0${fraction})`;
}
