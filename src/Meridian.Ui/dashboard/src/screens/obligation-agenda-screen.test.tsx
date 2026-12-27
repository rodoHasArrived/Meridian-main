import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";

import * as agendaApi from "@/lib/api/obligation-agenda.api";
import * as ledgerApi from "@/lib/ledger-reports-api";
import { obligationAgendaEndpoint } from "@/lib/workstation-endpoints";
import { ObligationAgendaScreen } from "@/screens/obligation-agenda-screen";
import { buildObligationAgendaViewModel } from "@/screens/obligation-agenda.view-model";
import type { ObligationAgenda, ObligationAgendaItem, ObligationAgendaSource } from "@/types/obligation-agenda.types";

vi.mock("@/lib/api/obligation-agenda.api", () => ({ getObligationAgenda: vi.fn() }));
vi.mock("@/lib/ledger-reports-api", () => ({ getLedgerBooks: vi.fn() }));

const api = vi.mocked(agendaApi);
const ledger = vi.mocked(ledgerApi);
const BOOK = "941d8a91-c293-4408-910d-d030447edbbb";

afterEach(() => vi.resetAllMocks());

function source(id: string, label: string, status: string, itemCount = 0): ObligationAgendaSource {
  return { source: id, label, status, detail: `${label} detail.`, itemCount, observedAsOf: null, authority: "synthetic" };
}

function item(overrides: Partial<ObligationAgendaItem>): ObligationAgendaItem {
  return {
    itemId: "receipt:book:coupon-1",
    source: "BondIncome",
    category: "Income",
    eventKind: "Coupon",
    subject: "Synthetic 5% 2030",
    subjectId: "sec-1",
    dueDate: "2026-09-30",
    dateKind: "DueDate",
    direction: "Receivable",
    currency: "USD",
    expectedAmount: 100,
    settledAmount: 60,
    outstandingAmount: 40,
    amountBasis: "Holding-sized expectation.",
    sourceStatus: "PartiallyReceived",
    attention: "PastDue",
    detail: "PartiallyReceived in run as of 2026-10-15.",
    drillThrough: `/accounting/reconciliation?ledgerBookId=${BOOK}`,
    ...overrides
  };
}

function agenda(overrides: Partial<ObligationAgenda> = {}): ObligationAgenda {
  return {
    asOf: "2026-10-15",
    horizonDays: 90,
    dueSoonDays: 7,
    ledgerBookId: BOOK,
    status: "Partial",
    statusDetail: "4 item(s) from 3 of 5 source(s); 1 past due.",
    sources: [
      source("Loans", "Loan debt service", "Included", 1),
      source("BondIncome", "Bond coupon and principal income", "Included", 1),
      source("Dividends", "Cash dividends", "Included", 2),
      source("Settlements", "Unsettled trades", "NoAuthority"),
      source("Intercompany", "Intercompany deadlines", "NotAuthorized")
    ],
    items: [
      item({}),
      item({ itemId: "dividend:pay-past", source: "Dividends", eventKind: "Dividend PaymentDate", subject: "SYN", dueDate: "2026-10-01", currency: null, expectedAmount: null, settledAmount: null, outstandingAmount: null, attention: "Elapsed", sourceStatus: "Accepted", detail: "Proposal Accepted.", drillThrough: "/data" }),
      item({ itemId: "loan:a:1", source: "Loans", category: "DebtService", eventKind: "Interest", subject: "Alpha facility", dueDate: "2026-10-20", currency: "EUR", expectedAmount: 60, settledAmount: 0, outstandingAmount: 60, attention: "DueSoon", sourceStatus: "Unfulfilled", drillThrough: "/portfolio/loan-book?loanFacility=a" }),
      item({ itemId: "dividend:ex-soon", source: "Dividends", eventKind: "Dividend ExDate", subject: "SYN", dueDate: "2026-12-01", currency: null, expectedAmount: null, settledAmount: null, outstandingAmount: null, attention: "Scheduled", sourceStatus: "Accepted", drillThrough: "/data" })
    ],
    totals: [
      { category: "DebtService", currency: "EUR", itemCount: 1, expectedAmount: 60, settledAmount: 0, outstandingAmount: 60, pastDueOutstandingAmount: 0 },
      { category: "Income", currency: "USD", itemCount: 1, expectedAmount: 100, settledAmount: 60, outstandingAmount: 40, pastDueOutstandingAmount: 40 }
    ],
    warnings: ["Not on this agenda: Unsettled trades (NoAuthority); Intercompany deadlines (NotAuthorized). Missing sources are not zero."],
    generatedAt: "2026-10-15T12:00:00Z",
    ...overrides
  };
}

describe("buildObligationAgendaViewModel", () => {
  it("shows a missing amount as not established, never as zero", () => {
    const view = buildObligationAgendaViewModel(agenda(), "all");
    const dividend = view.rows.find((row) => row.id === "dividend:pay-past")!;
    expect(dividend.expectedLabel).toBe("Not established");
    expect(dividend.outstandingLabel).toBe("Not established");
    expect(dividend.attentionLabel).toBe("Date passed, outcome not tracked here");
  });

  it("keeps currencies apart and reports sources that could not be read", () => {
    const view = buildObligationAgendaViewModel(agenda());
    expect(view.totals.map((total) => `${total.label} ${total.outstandingLabel}`)).toEqual(["Debt Service (EUR) €60.00", "Income (USD) $40.00"]);
    expect(view.sources.find((row) => row.id === "Settlements")).toMatchObject({ statusLabel: "No source record in Meridian", countLabel: "Not on this agenda" });
    expect(view.statusTitle).toBe("1 past due and 0 needing review");
  });

  it("filters by attention, open and source without counting elapsed dates as open", () => {
    expect(buildObligationAgendaViewModel(agenda()).counts).toEqual({ attention: 2, open: 3, all: 4 });
    expect(buildObligationAgendaViewModel(agenda(), "all", "Dividends").rows.map((row) => row.id)).toEqual(["dividend:pay-past", "dividend:ex-soon"]);
  });

  it("shows capital-call funding in its own total and an unissued call without an amount", () => {
    const view = buildObligationAgendaViewModel(agenda({
      sources: [source("CapitalCalls", "Investor capital-call funding", "Included", 2)],
      items: [
        item({ itemId: "capital-call:book:call-1:a", source: "CapitalCalls", category: "CapitalCall", eventKind: "CapitalCallFunding", subject: "Call call-1 · investor inv-a", dueDate: "2026-10-10", expectedAmount: 100, settledAmount: 60, outstandingAmount: 40, sourceStatus: "PartiallyFunded", attention: "PastDue", drillThrough: `/accounting/capital-calls?ledgerBookId=${BOOK}` }),
        item({ itemId: "capital-call:book:call-2:b", source: "CapitalCalls", category: "CapitalCall", eventKind: "CapitalCallFunding", subject: "Call call-2 · investor inv-b", dueDate: "2026-10-01", expectedAmount: null, settledAmount: null, outstandingAmount: null, sourceStatus: "NotIssued", attention: "NeedsReview", drillThrough: `/accounting/capital-calls?ledgerBookId=${BOOK}` })
      ],
      totals: [{ category: "CapitalCall", currency: "USD", itemCount: 1, expectedAmount: 100, settledAmount: 60, outstandingAmount: 40, pastDueOutstandingAmount: 40 }],
      warnings: []
    }), "attention");
    expect(view.rows.map((row) => row.id).sort()).toEqual(["capital-call:book:call-1:a", "capital-call:book:call-2:b"]);
    expect(view.rows.find((row) => row.id === "capital-call:book:call-2:b")!.expectedLabel).toBe("Not established");
    expect(view.rows.find((row) => row.id === "capital-call:book:call-1:a")!.outstandingLabel).toBe("$40.00");
    expect(view.totals.map((total) => `${total.label} ${total.outstandingLabel}`)).toEqual(["Capital Call (USD) $40.00"]);
  });

  it("builds the route with only the supplied parameters", () => {
    expect(obligationAgendaEndpoint()).toBe("/api/workstation/obligation-agenda");
    expect(obligationAgendaEndpoint({ asOf: "2026-10-15", ledgerBookId: BOOK })).toBe(`/api/workstation/obligation-agenda?asOf=2026-10-15&ledgerBookId=${BOOK}`);
  });
});

describe("ObligationAgendaScreen", () => {
  it("lists what needs attention across sources and links each row to its owning screen", async () => {
    api.getObligationAgenda.mockResolvedValue(agenda());
    ledger.getLedgerBooks.mockResolvedValue([]);
    const user = userEvent.setup();

    render(<MemoryRouter initialEntries={[`/portfolio/obligations?ledgerBookId=${BOOK}`]}><ObligationAgendaScreen /></MemoryRouter>);

    const table = await screen.findByRole("table", { name: "Obligation agenda" });
    const income = within(table).getByRole("row", { name: /Synthetic 5% 2030, Coupon on 2026-09-30/ });
    expect(income).toHaveTextContent("$100.00");
    expect(income).toHaveTextContent("$60.00");
    expect(income).toHaveTextContent("$40.00");
    expect(within(income).getByRole("link", { name: /Open Synthetic 5% 2030/ })).toHaveAttribute("href", `/accounting/reconciliation?ledgerBookId=${BOOK}`);
    expect(within(table).getByRole("row", { name: /Alpha facility, Interest on 2026-10-20/ })).toHaveTextContent("€60.00");
    expect(within(table).queryByRole("row", { name: /Dividend Payment Date/ })).not.toBeInTheDocument();
    expect(api.getObligationAgenda).toHaveBeenCalledWith(
      { asOf: expect.stringMatching(/^\d{4}-\d{2}-\d{2}$/), horizonDays: 90, ledgerBookId: BOOK }, expect.anything());

    const sources = screen.getByRole("list", { name: "Agenda sources" });
    expect(within(sources).getByText("Unsettled trades").closest("li")).toHaveTextContent("No source record in Meridian");
    expect(screen.getByText(/Missing sources are not zero/)).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "All in window (4)" }));
    expect(within(table).getByRole("row", { name: /SYN, Dividend Payment Date on 2026-10-01/ })).toHaveTextContent("Not established");
  });

  it("shows a failed read as an error, not as an empty agenda", async () => {
    api.getObligationAgenda.mockRejectedValue(new Error("Service unavailable"));
    ledger.getLedgerBooks.mockResolvedValue([]);

    render(<MemoryRouter><ObligationAgendaScreen /></MemoryRouter>);

    expect(await screen.findByRole("alert")).toHaveTextContent("Obligation agenda could not be loaded");
    expect(screen.queryByRole("table", { name: "Obligation agenda" })).not.toBeInTheDocument();
  });
});
