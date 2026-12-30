import { describe, expect, it } from "vitest";
import { buildShownExport, shownExportCsvRows, shownExportXlsxSheets } from "@/lib/table-export";
import { createAmountPassport, passportIdentity } from "@/test/amount-passport-fixtures";
import type { LedgerPostedJournalEntryLine } from "@/types";
import { toLedgerJournalLine } from "./accounting-screen.posted-ledger.view-model";
import {
  filterLedgerGroups, ledgerFooter, ledgerGroup, ledgerMoney, ledgerNumberFormat, sortLedgerAmounts, type LedgerRow
} from "./ledger-explorer-amounts";

const scope = { bookId: "book-1", periodId: "period-1", fundId: "fund-1", basis: "Primary", currency: "USD" } as const;
const timestamp = "2026-07-31T12:00:00Z";

function journal(debit = "9", credit = debit, currency = "USD", id = "journal") {
  function posting(side: "debit" | "credit", value: string): LedgerPostedJournalEntryLine {
    const identity = passportIdentity({ subjectId: `${id}:${side}:${side}` });
    return {
      journalEntryId: id, entryId: side, timestamp, description: "Settlement", accountName: "Cash", accountType: "Asset",
      amountPassport: { ...createAmountPassport(identity, side, value).reference, currency },
      debit: side === "debit" ? Number(value) : 0, credit: side === "credit" ? Number(value) : 0
    };
  }
  return toLedgerJournalLine({
    ledgerBookId: scope.bookId, periodId: scope.periodId, journalEntryId: id, timestamp, description: "Settlement",
    totalDebits: Number(debit), totalCredits: Number(credit), isBalanced: debit === credit, accountingBasis: "Primary",
    lines: [posting("debit", debit), posting("credit", credit)]
  });
}

describe("posted Ledger explorer", () => {
  it("checks all journals even after a header disagrees and respects different exact scales", () => {
    const entry = ledgerGroup({ ...journal("1.20", "1.2"), isBalanced: true }, scope);
    const groups = Array.from({ length: 5000 }, () => entry);
    const result = ledgerFooter(groups, "USD");
    expect(result?.source).toBe("Balanced");
    expect(result?.debit.value).toBe("6000.00");
    expect(result?.credit.value).toBe("6000.0");

    groups[0] = { ...entry, header: { ...entry.header, debit: "1.200000000000000001" } };
    expect(ledgerFooter(groups, "USD")?.source).toBe("Journal totals disagree");
    groups.push(ledgerGroup(journal("2", "1"), scope), ledgerGroup(journal("1", "2"), scope));
    expect(ledgerFooter(groups, "USD")?.source).toBe("Offsetting journal differences");
    groups.push(ledgerGroup(journal(), { ...scope, periodId: null }));
    expect(ledgerFooter(groups, "USD")?.source).toBe("Balance unavailable");
  });

  it("retains exact split totals and single-side scale, and rejects a later invalid posting", () => {
    const entry = { ...journal("1.200", "1.2020"), isBalanced: true };
    const extra = journal("0.0020").postedLines[0]!;
    extra.entryId = "split";
    extra.amountPassport!.identity.subjectId = "journal:split:debit";
    const split = { ...entry, totalDebits: 1.202, postedLines: [...entry.postedLines, extra] };
    const group = ledgerGroup(split, scope);
    expect(group.totals).toEqual({ debit: "1.2020", credit: "1.2020" });
    expect(group.rows[3]?.posting).toBe(extra);
    expect(ledgerFooter([group], "USD")?.source).toBe("Balanced");

    extra.amountPassport!.identity.revision = "";
    const invalid = ledgerGroup(split, scope);
    expect(invalid.totals).toEqual({ debit: null, credit: null });
    expect(invalid.header.debit).toBeNull();
    expect(invalid.rows[1]?.debit).toBe("1.200");
  });

  it("distinguishes an empty journal from an opposing zero and retains sub-wire digits", () => {
    const entry = journal("1.0000000000000000000000000001");
    expect(ledgerGroup({ ...entry, postedLines: [] }, scope).totals).toEqual({ debit: null, credit: null });
    const single = ledgerGroup({ ...entry, postedLines: entry.postedLines.slice(0, 1), totalCredits: 0 }, scope);
    expect(single.totals).toEqual({ debit: "1.0000000000000000000000000001", credit: "0" });
    expect(single.header.debit).toBe(single.totals.debit);
  });

  it.each([
    ["KWD", "1.001", "1.001", "#,##0.000;(#,##0.000)"],
    ["JPY", "101", "101", "#,##0;(#,##0)"],
    ["USD", "1E-7", "0.0000001", "#,##0.00#####;(#,##0.00#####)"]
  ])("preserves the functional currency's units and finer posted values for %s", (currency, exact, displayed, format) => {
    const book = journal(exact, exact, currency);
    book.postedLines[0]!.currency = {
      transactionCurrency: "EUR", transactionDebit: 10, transactionCredit: 0, fxRateToFunctional: Number(exact) / 10,
      functionalCurrency: currency
    };
    const group = ledgerGroup(book, { ...scope, currency });
    const totals = ledgerFooter([group], currency);
    expect(totals?.source).toBe("Balanced");
    expect(totals?.debit.value).toBe(displayed);
    expect(totals?.debit.display).toContain(displayed);
    expect(ledgerNumberFormat(group.rows, currency)).toBe(format);
    expect(group.rows[1]?.posting?.amountPassport?.exactValue).toBe(exact);
    expect(group.rows[1]?.credit).toBe("0");
  });

  it("distinguishes a sub-cent discrepancy from zero, even when other journals cancel it", () => {
    const a = ledgerGroup(journal("1.002", "1.001"), scope);
    const b = ledgerGroup(journal("1.001", "1.002", "USD", "other"), scope);
    expect(ledgerFooter([a], "USD")?.source).toBe("Difference $0.001");
    expect(ledgerFooter([b], "USD")?.source).toBe("Difference ($0.001)");
    expect(ledgerFooter([a, b], "USD")?.source).toBe("Offsetting journal differences");
  });

  it("does not bless a partial book, missing currency, conflicting journal status or inconsistent subtotal", () => {
    const entry = journal();
    const good = ledgerGroup(entry, scope);
    const empty = ledgerGroup({ ...entry, postedLines: [] }, scope);
    expect(ledgerFooter([empty], "USD")).toBeNull();
    expect(ledgerFooter([good, empty], "USD")?.source).toBe("Balance unavailable");
    expect(ledgerFooter([good], null)?.source).toBe("Balance unavailable");
    expect(ledgerFooter([ledgerGroup({ ...entry, isBalanced: false }, scope)], "USD")?.source).toBe("Journal totals disagree");
    expect(ledgerFooter([ledgerGroup({ ...entry, totalDebits: 11 }, scope)], "USD")?.source).toBe("Journal totals disagree");
  });

  it.each([
    { exactValue: null }, { exactValue: "NaN" }, { exactValue: "5" }, { exactValue: "0" }, { exactValue: "9 USD" },
    { currency: "EUR" }, { currency: null }, { unit: "shares" }, { origin: "unavailable" as const }, { isZero: true },
    { identity: passportIdentity({ subjectId: "journal:debit:credit" }) },
    { identity: passportIdentity({ subjectId: "journal:debit:debit", revision: "" }) }
  ])("withholds invalid evidence %j from the posting and its totals", change => {
    const entry = journal();
    Object.assign(entry.postedLines[0]!.amountPassport!, change);
    const group = ledgerGroup(entry, scope);
    expect(group.rows[1]?.debit).toBeNull();
    expect(group.header.debit).toBeNull();
    expect(ledgerFooter([group], "USD")).toMatchObject({ source: "Balance unavailable", debit: { value: null } });
  });

  it.each([{ basis: "Gaap" }, { periodId: "other" }, { fundProfileId: "other" }, { ledgerBookId: "other" }])(
    "refuses evidence from another scope %j", change => {
      const entry = journal();
      Object.assign(entry.postedLines[0]!.amountPassport!.identity.scope, change);
      expect(ledgerGroup(entry, scope).rows[1]?.debit).toBeNull();
    });

  it("checks the entry basis, functional currency and the wire side independently", () => {
    const entry = journal();
    expect(ledgerGroup({ ...entry, accountingBasis: "Gaap" }, scope).header.debit).toBeNull();
    const line = entry.postedLines[0]!;
    line.currency = { transactionCurrency: "USD", functionalCurrency: "EUR", transactionDebit: 10, transactionCredit: 0, fxRateToFunctional: 0.9 };
    expect(ledgerGroup(entry, scope).rows[1]?.debit).toBeNull();
    line.currency = null;
    for (const debit of [0, -1, Number.NaN, Infinity]) {
      line.debit = debit;
      expect(ledgerGroup(entry, scope).rows[1]?.debit).toBeNull();
    }
  });

  it("keeps legacy numbers only when the minor units can be represented safely", () => {
    const entry = journal("500");
    entry.postedLines = entry.postedLines.slice(0, 1);
    const posting = entry.postedLines[0]!;
    posting.amountPassport = null;
    const euro = { ...scope, currency: "EUR" };
    expect(ledgerFooter([ledgerGroup(entry, euro)], "EUR")?.source).toBe("Difference €500.00");
    posting.debit = 9007199254740992;
    expect(ledgerGroup(entry, euro).rows[1]?.debit).toBeNull();
  });

  it("searches whole journals by posting metadata, exact text and both display forms", () => {
    const entry = journal("1234");
    entry.postedLines[1]!.description = "Clearing leg";
    const group = ledgerGroup(entry, scope);
    const other = ledgerGroup(journal("9"), scope);
    const groups = [other, group];
    expect(filterLedgerGroups(groups, "  ", "USD")).toBe(groups);
    for (const term of [" CLEARING ", "1234", "1,234.00", "1234.00"]) {
      const result = filterLedgerGroups(groups, term, "USD");
      expect(result).toHaveLength(1);
      expect(result[0]).toBe(group);
    }
    expect(filterLedgerGroups(groups, "1234.000", "USD")).toEqual([]);
    expect(filterLedgerGroups(groups, "1234.000", "KWD")).toEqual([group]);
  });

  it("keeps missing amounts searchable separately from the zero side", () => {
    const groups = [ledgerGroup(journal(), { ...scope, bookId: "other" }), ledgerGroup(journal(), scope)];
    expect(filterLedgerGroups(groups, ledgerMoney(null, "USD"), "USD")).toEqual([groups[0]]);
    expect(filterLedgerGroups(groups, "0.00", "USD")).toEqual([groups[1]]);
  });

  it("preserves ties across scales and source order down to the last retained digit", () => {
    const a = ledgerGroup(journal("1.0"), scope);
    const b = ledgerGroup(journal("1.00"), scope);
    const c = ledgerGroup(journal("1.0000000000000000000000000001"), scope);
    const input = [a, c, b];
    expect(sortLedgerAmounts(input, "credit", "asc")).toEqual([a, b, c]);
    expect(sortLedgerAmounts(input, "debit", "desc")).toEqual([c, a, b]);
    expect(input).toEqual([a, c, b]);
  });

  it("sorts entire journals by retained amount, with unknowns last in either direction", () => {
    const a = ledgerGroup(journal("9007199254740993.01"), scope);
    const b = ledgerGroup(journal("9007199254740993.02"), scope);
    const c = ledgerGroup(journal("1.11"), scope);
    const d = ledgerGroup(journal("1.2"), scope);
    const other = ledgerGroup(journal(), { ...scope, bookId: "other" });
    expect(sortLedgerAmounts([other, b, d, c, a], "debit", "asc")).toEqual([c, d, a, b, other]);
    expect(sortLedgerAmounts([other, a, c, b, d], "credit", "desc")).toEqual([b, a, d, c, other]);
  });

  it("keeps long posting and footer amounts as text in CSV and XLSX", () => {
    const group = ledgerGroup(journal("9007199254740993.01"), scope);
    const totals = ledgerFooter([group], "USD")!;
    const model = buildShownExport([
      { id: "account", label: "Account", exportValue: (row: LedgerRow) => row.posting?.accountName },
      { id: "debit", label: "Debit", exportType: "decimal", exportValue: (row: LedgerRow) => row.debit,
        exportDisplay: row => ledgerMoney(row.debit, "USD"), exportNumberFormat: ledgerNumberFormat(group.rows, "USD") }
    ], group.rows, { cells: totals, label: "Ledger totals" });
    const amount = "$9,007,199,254,740,993.01";
    expect(shownExportCsvRows(model).at(-1)).toEqual(["Ledger totals", amount]);
    const [sheet] = shownExportXlsxSheets(model, {}, "Ledger");
    expect(sheet!.data[2]![1]).toMatchObject({ value: amount, type: String });
    expect(sheet!.data.at(-1)![1]).toMatchObject({ value: amount, type: String });
  });
});
