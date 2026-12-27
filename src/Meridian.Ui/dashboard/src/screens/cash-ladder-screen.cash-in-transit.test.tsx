import { screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api/cash-transfers.api";
import { CashInTransitPanel } from "@/screens/cash-ladder-screen.cash-in-transit";
import { renderWithRouter } from "@/test/render";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { CashTransferLeg, CashTransferTrace } from "@/types/cash-transfer-trace";

vi.mock("@/lib/api/cash-transfers.api", () => ({ getCashTransferTrace: vi.fn(), raiseCashTransferCases: vi.fn() }));

function leg(accountName: string, bookingDate: string, amount: number, declaredTransfer: boolean): CashTransferLeg {
  return {
    fundAccountId: `account-${accountName}`, accountName, accountType: declaredTransfer ? "Brokerage" : "Bank", institution: null,
    bookingDate, valueDate: null, amount, source: declaredTransfer ? "Statement import evidence" : "Bank statement lines",
    declaredTransfer, typeLabel: null, reference: null, description: null, evidence: `evidence-${accountName}`
  };
}

const trace: CashTransferTrace = {
  generatedAtUtc: "2026-07-10T09:00:00Z",
  asOfDate: "2026-06-30",
  fromDate: "2026-05-01",
  windowDays: 5,
  movementsWithoutCurrency: 2,
  unattributedEvidenceEvents: 0,
  authorityNote: "These are movements institutions reported.",
  nextAction: "Check in-transit and unpaired transfers against the source statements.",
  positions: [
    { fundId: "fund-1", currency: "EUR", inTransit: null, inTransitCount: 0, receivedAhead: null, receivedAheadCount: 0, unpairedOutflows: 40000, unpairedOutflowCount: 1, unpairedInflows: null, unpairedInflowCount: 0, awaitingEvidenceCount: 1, ambiguousCount: 0, completedCount: 0 },
    { fundId: "fund-1", currency: "USD", inTransit: 250000, inTransitCount: 1, receivedAhead: null, receivedAheadCount: 0, unpairedOutflows: null, unpairedOutflowCount: 0, unpairedInflows: null, unpairedInflowCount: 0, awaitingEvidenceCount: 0, ambiguousCount: 1, completedCount: 1 }
  ],
  transfers: [
    { transferKey: "t1", status: "InTransit", fundId: "fund-1", currency: "USD", amount: 250000, outflow: leg("Operating bank", "2026-06-29", -250000, false), inflow: leg("Prime broker", "2026-07-01", 250000, true), daysBetweenLegs: 2, referenceAgrees: null, candidateCount: null, note: "Account balances at 2026-06-30 leave this cash out." },
    { transferKey: "t2", status: "Ambiguous", fundId: "fund-1", currency: "USD", amount: 20000, outflow: null, inflow: leg("Prime broker", "2026-06-10", 20000, true), daysBetweenLegs: null, referenceAgrees: null, candidateCount: 2, note: "2 movements in other accounts fit this transfer." },
    { transferKey: "t3", status: "AwaitingEvidence", fundId: "fund-1", currency: "EUR", amount: 40000, outflow: leg("Prime broker", "2026-06-28", -40000, true), inflow: null, daysBetweenLegs: null, referenceAgrees: null, candidateCount: null, note: "The other leg could appear up to 2026-07-03." },
    { transferKey: "t4", status: "Completed", fundId: "fund-1", currency: "USD", amount: 5000, outflow: leg("Operating bank", "2026-06-08", -5000, false), inflow: leg("Prime broker", "2026-06-09", 5000, true), daysBetweenLegs: 1, referenceAgrees: true, candidateCount: null, note: "Both institutions reported the movement on or before the as-of date." }
  ],
  accounts: [
    { fundAccountId: "a1", fundId: "fund-1", accountName: "Operating bank", accountType: "Bank", institution: "First Bank", observedThrough: "2026-07-02", movementSource: "Bank statement lines", movementCount: 14, declaredTransferCount: 0 },
    { fundAccountId: "a2", fundId: "fund-1", accountName: "Prime broker", accountType: "Brokerage", institution: null, observedThrough: "2026-07-01", movementSource: "Statement import evidence", movementCount: 4, declaredTransferCount: 4 },
    { fundAccountId: "a3", fundId: "fund-1", accountName: "Reserve bank", accountType: "Bank", institution: null, observedThrough: null, movementSource: null, movementCount: 0, declaredTransferCount: 0 }
  ]
};

const bankConflict = {
  fundId: "fund-2", fundAccountId: "reserve-id", accountName: "Secondary reserve",
  statementDate: "2026-06-29", revision: 3, batchIds: ["batch-A", "batch-B"]
};

describe("CashInTransitPanel", () => {
  beforeEach(() => {
    vi.mocked(api.getCashTransferTrace).mockReset();
    vi.mocked(api.getCashTransferTrace).mockResolvedValue(trace);
    vi.mocked(api.raiseCashTransferCases).mockReset();
  });

  it("raises a case for a chosen transfer by key and date, and offers none for a completed one", async () => {
    vi.mocked(api.raiseCashTransferCases).mockResolvedValue({ asOfDate: "2026-06-30", cases: [{ transferKey: "t1", outcome: "Created", breakId: "cash-transfer-1" }] });
    renderWithRouter(<CashInTransitPanel />);
    const transfers = await screen.findByRole("table", { name: "Transfers between accounts" });
    const completed = within(transfers).getAllByRole("row").find((row) => row.textContent?.includes("Both sides reported"));
    expect(completed).toHaveTextContent("Nothing to raise");
    expect(within(completed!).queryByRole("button", { name: /Raise a reconciliation case/ })).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Raise a reconciliation case for the $250,000.00 transfer from Operating bank" }));

    // Only the key, the date and the window are sent; the server reads the amounts itself.
    expect(vi.mocked(api.raiseCashTransferCases)).toHaveBeenCalledWith({ asOfDate: "2026-06-30", transferKeys: ["t1"], windowDays: 5 });
    const inTransit = await waitFor(() => {
      const row = within(screen.getByRole("table", { name: "Transfers between accounts" })).getAllByRole("row").find((candidate) => candidate.textContent?.includes("In transit"));
      expect(row).toHaveTextContent("Case raised");
      return row!;
    });
    expect(within(inTransit).queryByRole("button", { name: /Raise a reconciliation case/ })).not.toBeInTheDocument();
  });

  it("says why a case was not raised, and reports a failed request without marking the transfer", async () => {
    vi.mocked(api.raiseCashTransferCases)
      .mockResolvedValueOnce({ asOfDate: "2026-06-30", cases: [{ transferKey: "t2", outcome: "NotRaised", reason: "The accounting period is hard-closed." }] })
      .mockRejectedValueOnce(new Error("You do not have permission to raise cases."));
    renderWithRouter(<CashInTransitPanel />);
    await screen.findByRole("table", { name: "Transfers between accounts" });

    await userEvent.click(screen.getByRole("button", { name: "Raise a reconciliation case for the $20,000.00 transfer into Prime broker" }));
    expect(await screen.findByText("Not raised: The accounting period is hard-closed.")).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Raise a reconciliation case for the €40,000.00 transfer from Prime broker" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The case was not raised. You do not have permission to raise cases.");
    expect(screen.getByRole("button", { name: "Raise a reconciliation case for the €40,000.00 transfer from Prime broker" })).toBeInTheDocument();
  });

  it("states cash in transit per currency and never adds currencies or one-sided amounts into it", async () => {
    const { container } = renderWithRouter(<CashInTransitPanel />);

    const positions = await screen.findByRole("table", { name: "Cash in transit by currency" });
    const usd = within(positions).getAllByRole("row").find((row) => row.textContent?.includes("USD"));
    const eur = within(positions).getAllByRole("row").find((row) => row.textContent?.includes("EUR"));
    expect(usd).toHaveTextContent("$250,000.00");
    // EUR has a one-sided 40,000 but nothing confirmed in transit: that reads "None", not zero.
    expect(eur).toHaveTextContent("€40,000.00");
    expect(eur).toHaveTextContent("None");
    expect(eur).not.toHaveTextContent("€0.00");
    // 250,000 USD and 40,000 EUR are never one figure.
    expect(container).not.toHaveTextContent("290,000");
    // One fund only, so no fund column.
    expect(within(positions).queryByRole("columnheader", { name: /Fund/ })).not.toBeInTheDocument();

    expect(screen.getByText("Position at 2026-06-30. Transfers listed from 2026-05-01; legs matched when booked within 5 days of each other.")).toBeInTheDocument();
    expect((await axe(container)).violations).toHaveLength(0);
  });

  it("shows which side of a transfer was not seen and why", async () => {
    renderWithRouter(<CashInTransitPanel />);

    const transfers = await screen.findByRole("table", { name: "Transfers between accounts" });
    const rows = within(transfers).getAllByRole("row");
    const inTransit = rows.find((row) => row.textContent?.includes("In transit"));
    expect(inTransit).toHaveTextContent("Operating bank");
    expect(inTransit).toHaveTextContent("2026-06-29");
    expect(inTransit).toHaveTextContent("Prime broker");
    expect(inTransit).toHaveTextContent("2026-07-01");
    expect(inTransit).toHaveTextContent("Not on both sides");

    const awaiting = rows.find((row) => row.textContent?.includes("Waiting for the other statement"));
    expect(awaiting).toHaveTextContent("Not seen");
    expect(awaiting).toHaveTextContent("The other leg could appear up to 2026-07-03.");

    const ambiguous = rows.find((row) => row.textContent?.includes("Several possible matches"));
    expect(ambiguous).toHaveTextContent("2 movements in other accounts fit this transfer.");
    expect(rows.find((row) => row.textContent?.includes("Both sides reported"))).toHaveTextContent("Agree");
  });

  it("names accounts with no cash evidence and movements left out for a missing currency", async () => {
    renderWithRouter(<CashInTransitPanel />);

    expect(await screen.findByText("1 account has no cash evidence")).toBeInTheDocument();
    expect(screen.getByText("2 movements left out: no currency stated")).toBeInTheDocument();
    const coverage = screen.getByRole("table", { name: "Accounts read for transfer tracing" });
    const reserve = within(coverage).getAllByRole("row").find((row) => row.textContent?.includes("Reserve bank"));
    expect(reserve).toHaveTextContent("No cash evidence");
    expect(within(coverage).queryByText("Statement lines")).not.toBeInTheDocument();
  });

  it("shows selected and excluded lines separately from movements, preserving zero and unavailable counts", async () => {
    vi.mocked(api.getCashTransferTrace).mockResolvedValueOnce({
      ...trace, accounts: trace.accounts.map(account => account.fundAccountId === "a1"
        ? { ...account, bankStatementLineCount: 16, bankFeedLineCount: 0, excludedBankLineCount: 7 }
        : account)
    });
    renderWithRouter(<CashInTransitPanel />);

    const coverage = await screen.findByRole("table", { name: "Accounts read for transfer tracing" });
    const bank = within(coverage).getByText("Operating bank").closest("tr")!;
    const broker = within(coverage).getByText("Prime broker").closest("tr")!;
    for (const [column, value] of [["Statement lines", "16"], ["Feed lines", "0"], ["Excluded lines", "7"]]) {
      const index = within(coverage).getAllByRole("columnheader").findIndex(cell => cell.textContent?.includes(column));
      expect(within(bank).getAllByRole("cell")[index]).toHaveTextContent(value);
      expect(within(broker).getAllByRole("cell")[index]).toHaveTextContent(VALUE_STATE_LABELS.unavailable);
    }
    expect(within(bank).getByText("14")).toBeInTheDocument();
  });

  it("identifies competing revisions and keeps unaffected funds visible without offering a complete export", async () => {
    vi.mocked(api.getCashTransferTrace).mockResolvedValueOnce({
      ...trace, bankConflicts: [bankConflict], nextAction: "Verify the batches, import a higher revision and reload."
    });
    renderWithRouter(<CashInTransitPanel />);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Secondary reserve (account reserve-id, fund fund-2)");
    expect(alert).toHaveTextContent("2026-06-29 · revision 3 · batches batch-A, batch-B");
    expect(alert).toHaveTextContent("import a higher revision and reload");
    const tables = screen.getAllByRole("table");
    expect(tables).toHaveLength(3);
    for (const table of tables) {
      expect(table).toHaveTextContent("fund-1");
      expect(table).not.toHaveTextContent("fund-2");
    }
    const exports = screen.getAllByRole("button", { name: "Export CSV" });
    expect(exports).toHaveLength(3);
    for (const button of exports) expect(button).toBeDisabled();
  });

  it("replaces stale transfers and case actions with the conflict when all funds are withheld", async () => {
    vi.mocked(api.getCashTransferTrace).mockResolvedValueOnce(trace).mockResolvedValueOnce({
      ...trace, accounts: [], transfers: [], positions: [], bankConflicts: [{ ...bankConflict, fundId: "fund-1", revision: 0 }],
      nextAction: "This fund is withheld. Import a verified correction."
    });
    renderWithRouter(<CashInTransitPanel />);
    await screen.findByRole("table", { name: "Transfers between accounts" });
    await userEvent.type(screen.getByLabelText("As of"), "2026-06-29");
    await userEvent.click(screen.getByRole("button", { name: "Apply date" }));

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Conflicting bank statements");
    expect(alert).toHaveTextContent("revision 0 (includes unnumbered statements)");
    expect(alert).toHaveTextContent("Import a verified correction.");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Raise a reconciliation case/ })).not.toBeInTheDocument();
    expect(screen.queryByText(/No transfers|Accounts checked/)).not.toBeInTheDocument();
    expect(api.raiseCashTransferCases).not.toHaveBeenCalled();
  });

  it("reloads for the chosen as-of date", async () => {
    renderWithRouter(<CashInTransitPanel />);
    await screen.findByRole("table", { name: "Cash in transit by currency" });
    expect(vi.mocked(api.getCashTransferTrace).mock.calls[0][0]).toEqual({ asOf: undefined });

    await userEvent.type(screen.getByLabelText("As of"), "2026-03-31");
    await userEvent.click(screen.getByRole("button", { name: "Apply date" }));

    await waitFor(() => expect(vi.mocked(api.getCashTransferTrace)).toHaveBeenLastCalledWith({ asOf: "2026-03-31" }, expect.anything()));
  });

  it("refreshes the same date after a correction and prevents raising a case while evidence is being checked", async () => {
    renderWithRouter(<CashInTransitPanel />);
    await screen.findByRole("table", { name: "Transfers between accounts" });
    const apply = screen.getByRole("button", { name: "Apply date" });
    let finish!: (value: CashTransferTrace) => void;
    vi.mocked(api.getCashTransferTrace).mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }));
    await userEvent.click(apply);
    expect(screen.getByRole("button", { name: /Raise a reconciliation case for the \$250/ })).toBeDisabled();
    for (const button of screen.getAllByRole("button", { name: "Export CSV" })) expect(button).toBeDisabled();
    finish({ ...trace, accounts: [], positions: [], transfers: [], bankConflicts: [bankConflict] });
    expect(await screen.findByRole("alert")).toHaveTextContent("Conflicting bank statements");

    await userEvent.click(apply);
    expect(await screen.findByRole("button", { name: /Raise a reconciliation case for the \$250/ })).toBeEnabled();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(api.raiseCashTransferCases).not.toHaveBeenCalled();
  });

  it("keeps the last figures and says so when a refresh fails", async () => {
    renderWithRouter(<CashInTransitPanel />);
    await screen.findByRole("table", { name: "Cash in transit by currency" });
    vi.mocked(api.getCashTransferTrace).mockRejectedValueOnce(new Error("The workstation API is unreachable."));

    await userEvent.type(screen.getByLabelText("As of"), "2026-03-31");
    await userEvent.click(screen.getByRole("button", { name: "Apply date" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("The workstation API is unreachable. The last loaded figures remain visible; the refresh failed.");
    expect(screen.getByRole("table", { name: "Cash in transit by currency" })).toHaveTextContent("$250,000.00");
    expect(screen.getByRole("button", { name: /Raise a reconciliation case for the \$250/ })).toBeDisabled();
    for (const button of screen.getAllByRole("button", { name: "Export CSV" })) expect(button).toBeDisabled();
  });
});
