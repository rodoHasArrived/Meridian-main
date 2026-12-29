import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { describeStatementCheck, FamilyOfficeStatementCheck } from "@/screens/family-office-statement-check";
import type { FamilyAccountCoverage } from "@/types/family-office.types";
import type { StatementTieOut } from "@/types/statement-tie-out.types";

const fetchMock = vi.fn<typeof fetch>();
const account = (accountId: string, displayName: string, state = "Included"): FamilyAccountCoverage =>
  ({ accountId, displayName, state, isInTotal: true, isStale: false, reconciliationStatus: "NotReconciled" });
const accounts = [account("a-1", "Synthetic custody"), account("a-2", "Paper account", "Paper")];

function check(change: Partial<StatementTieOut> = {}): StatementTieOut {
  return {
    fundAccountId: "a-1", accountName: "Synthetic custody", currency: "USD", statementDate: "2026-11-30", status: "Differences",
    summary: "1 of 2 comparison(s) differ from the statement.",
    rows: [
      { id: "Statement:Cash", name: "Cash", recorded: "721034985779000.11", stated: "721034985779000.11", difference: "0.00", result: "Matches", reason: "Cash compared." },
      { id: "Statement:Position:XYZ", name: "XYZ", recorded: "10", stated: "12", difference: "-2", result: "Differs", reason: "Quantity compared." }
    ],
    notes: ["The broker was read at 2026-11-30 21:30 UTC."],
    statementDates: [{ date: "2026-11-30", hasSeparateBalance: true }, { date: "2026-10-31", hasSeparateBalance: false }],
    lastRecorded: null, canRecord: true, ...change
  };
}
const response = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

beforeEach(() => { fetchMock.mockReset(); vi.stubGlobal("fetch", fetchMock); });
afterEach(() => vi.unstubAllGlobals());

async function open(onRecorded = vi.fn()) {
  const view = render(<FamilyOfficeStatementCheck accounts={accounts} onRecorded={onRecorded} />);
  expect(fetchMock).not.toHaveBeenCalled();
  await userEvent.selectOptions(screen.getByLabelText("Account"), "a-1");
  return view;
}

describe("FamilyOfficeStatementCheck", () => {
  it("compares first and records only when asked", async () => {
    const onRecorded = vi.fn();
    fetchMock.mockResolvedValueOnce(response(check())).mockResolvedValueOnce(response(check({
      lastRecorded: { statementDate: "2026-11-30", status: "Differences", recordedAtUtc: "2026-12-05T10:00:00Z", recordedBy: "owner" }
    })));
    const { container } = await open(onRecorded);

    const table = await screen.findByRole("table", { name: "Statement comparison" });
    expect(within(table).getAllByText("721,034,985,779,000.11")).toHaveLength(2);
    expect(within(table).getByText("-2")).toBeInTheDocument();
    expect(screen.queryByRole("option", { name: "Paper account" })).not.toBeInTheDocument();
    expect(screen.getByText(/2026-10-31 \(no separate balance\)/)).toBeInTheDocument();
    expect(fetchMock.mock.calls[0][0]).toBe("/api/fund-accounts/a-1/statement-tie-out");
    expect(onRecorded).not.toHaveBeenCalled();
    expect((await axe(container)).violations).toEqual([]);

    await userEvent.click(screen.getByRole("button", { name: "Record this check" }));
    expect(await screen.findByText(/Last recorded check: Differs for 2026-11-30, by owner/)).toBeInTheDocument();
    expect(JSON.parse(String(fetchMock.mock.calls[1][1]?.body))).toEqual({ statementDate: "2026-11-30" });
    expect(onRecorded).toHaveBeenCalledOnce();
  });

  it("never shows a statement alone as a match", async () => {
    fetchMock.mockResolvedValueOnce(response(check({ status: "NothingToCompare", summary: "The statement is the only record.", rows: [], canRecord: false })));
    await open();
    expect(await screen.findByText(/^Nothing separate to compare: Synthetic custody/)).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Record this check" })).not.toBeInTheDocument();
  });

  it("refuses a result for another account and shows the server's reason for a refusal", async () => {
    fetchMock.mockResolvedValueOnce(response(check({ fundAccountId: "a-9" })));
    await open();
    expect(await screen.findByRole("alert")).toHaveTextContent("could not be compared");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    fetchMock.mockResolvedValueOnce(response({}, 403));
    await userEvent.click(screen.getByRole("button", { name: "Compare" }));
    expect(await screen.findByText("You do not have access to check this account.")).toBeInTheDocument();
  });

  it("describes the last recorded check with its date", () => {
    expect(describeStatementCheck(accounts[0])).toBe("Not checked");
    expect(describeStatementCheck({ ...accounts[0], statementCheckDate: "2026-11-30", statementCheckStatus: "Matches" })).toBe("Matches (2026-11-30)");
  });
});
