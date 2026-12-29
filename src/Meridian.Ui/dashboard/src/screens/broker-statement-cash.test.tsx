import { act, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { StatementRunDetailTabs } from "./accounting-screen.statement-run-detail";
import type { ReconciliationRunDetailTabViewModel } from "./accounting-screen.view-model";
import type { BrokerStatementCashQueue, BrokerStatementCashReview } from "@/types/broker-statement-cash.types";

vi.mock("@/lib/api/statement-run-detail.api", () => ({
  getStatementRunValidation: async (runId: string) => ({ runId, isBlocked: runId === "blocked", issues: [] }),
  getStatementRunBreaks: async () => []
}));

const tabs: ReconciliationRunDetailTabViewModel[] = (["overview", "cash"] as const).map(id => ({
  id, label: id, ariaLabel: id, badgeLabel: "3", description: id, disabled: false, disabledReason: null
}));
const path = "/api/workstation/reconciliation/statement-runs/run-1/broker-cash";
const fetchMock = vi.fn<typeof fetch>();
const summary = {
  reviewId: "review-now", createdAtUtc: "2026-09-01T12:00:00Z", brokerRetrievedAt: "2026-09-01T11:30:00Z",
  matchedCount: 1, openCount: 3
};
const fee = { transactionId: "fee-1", activityType: "Fee", currency: "CAD", date: "2026-08-26", amount: "-2.01001" };
const transfer = { transactionId: "transfer-1", activityType: "Deposit", currency: "EUR", date: "2026-08-31", amount: "721034985779000.11223" };
const review: BrokerStatementCashReview = {
  summary, providerId: "Synthetic", linkId: "link-2", brokerCapturedAt: "2026-09-01T11:31:00Z",
  statementHash: "statement-hash", brokerHash: "broker-hash", warnings: ["Broker coverage is not verified."],
  rows: [
    { rowId: "fee", classification: "FeeDiscrepancy", matchBasis: "Fee references agree.", nextAction: "Check the commission.",
      statement: { ...fee, sourceRow: 3, feesCommission: "0" }, broker: { ...fee, amount: "-2.01" }, brokerMinusStatement: "0.00001" },
    { rowId: "timing", classification: "TimingDifference", matchBasis: "Posted later.", nextAction: "Check the adjacent period.",
      statement: { ...transfer, sourceRow: 4, settlementDate: "2026-09-01" },
      broker: { ...transfer, date: "2026-09-01", postedAt: "2026-09-01T03:00:00+02:00" }, brokerMinusStatement: "0" },
    { rowId: "missing", classification: "StatementOnly", matchBasis: "One leg.", nextAction: "Verify the missing entry.",
      statement: { ...fee, sourceRow: 5, transactionId: "unpaired" } },
    { rowId: "matched", classification: "Matched", matchBasis: "Reference and amount.", nextAction: "No follow-up.",
      statement: { ...fee, sourceRow: 6 }, broker: fee, brokerMinusStatement: "0" }
  ]
};

function queue(selected: BrokerStatementCashReview | null = review): BrokerStatementCashQueue {
  return {
    runId: "run-1", fundAccountId: "account-1", periodStart: "2026-08-01", periodEnd: "2026-08-31",
    canInvestigate: true, selected, reviews: selected ? [selected.summary] : []
  };
}

function response(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

function detail(runId = "run-1") {
  return <StatementRunDetailTabs panelId="panel" runId={runId} tabs={tabs} />;
}

async function openCash(runId = "run-1") {
  const view = render(detail(runId));
  expect(fetchMock).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole("tab", { name: "cash" }));
  return view;
}

beforeEach(() => {
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
});

afterEach(() => vi.unstubAllGlobals());

describe("Broker cash in the statement run Cash tab", () => {
  it("compares the selected statement and claims an open fee difference without changing its status or posting", async () => {
    const claimed = { ...review, rows: review.rows.map(row => row.rowId === "fee"
      ? { ...row, investigator: "analyst", claimedAtUtc: "2026-09-02T10:00:00Z" } : row) };
    fetchMock.mockResolvedValueOnce(response(queue(null))).mockResolvedValueOnce(response(queue()))
      .mockResolvedValueOnce(response(queue(claimed)));
    await openCash();
    expect(await screen.findByText(/2026-08-01 to 2026-08-31/)).toBeVisible();
    expect(screen.getByText(/Fund account account-1/)).toBeVisible();
    expect(screen.getByText(/No broker comparison/)).toBeVisible();
    await userEvent.click(screen.getByRole("button", { name: "Compare broker cash" }));
    expect(await screen.findByText("Broker coverage is not verified.")).toBeVisible();
    const table = within(screen.getByRole("table", { name: "Broker cash findings" }));
    expect(table.getByText("0.00001 CAD")).toBeVisible();
    expect(table.getByText("Fees 0.00 CAD")).toBeVisible();
    expect(table.getByText("No paired entry")).toBeVisible();
    expect(table.queryByText("Matched")).toBeNull();
    await userEvent.click(table.getByRole("button", { name: "Claim investigation for Fee discrepancy, statement row 3" }));
    expect(await table.findByText(/Investigating · analyst/)).toBeVisible();
    expect(screen.getByText(/The difference remains open/)).toBeVisible();
    expect(screen.getByText("3 open · 1 matched", { selector: "strong" })).toBeVisible();
    expect(table.queryByRole("button", { name: /Claim investigation for Fee/ })).toBeNull();
    expect(fetchMock.mock.calls.map(([url, init]) => [url, init?.method ?? "GET", init?.body])).toEqual([
      [path, "GET", undefined], [path, "POST", "{}"],
      [`${path}/investigate`, "POST", JSON.stringify({ reviewId: "review-now", rowId: "fee" })]
    ]);
  });

  it("creates a case from a finding on request, links to it and reports that no journal was made", async () => {
    const opened = { ...review, rows: review.rows.map(row => row.rowId === "fee" ? { ...row, case: { caseId: "case-9", status: "Open" } } : row) };
    fetchMock.mockResolvedValueOnce(response({ ...queue(), canCreateCase: true }))
      .mockResolvedValueOnce(response({ ...queue(opened), canCreateCase: true }));
    render(<MemoryRouter>{detail()}</MemoryRouter>);
    await userEvent.click(screen.getByRole("tab", { name: "cash" }));
    await userEvent.click(await screen.findByRole("button", { name: "Create case for Fee discrepancy, statement row 3" }));
    const link = await screen.findByRole("link", { name: "Open case · Open" });
    expect(link.getAttribute("href")).toContain("reconciliationBreak=case-9");
    expect(screen.getByText(/No journal was created/)).toBeVisible();
    expect(screen.queryByRole("button", { name: /Create case for Fee/ })).toBeNull();
    expect(fetchMock.mock.calls[1]).toEqual([`${path}/cases`, expect.objectContaining({ method: "POST", body: JSON.stringify({ reviewId: "review-now", rowId: "fee" }) })]);
  });

  it("says when the open case was raised from another reading, and offers no second case", async () => {
    const opened = { ...review, rows: review.rows.map(row => row.rowId === "fee"
      ? { ...row, case: { caseId: "case-9", status: "Open", findingDiffers: true } } : row) };
    fetchMock.mockResolvedValueOnce(response({ ...queue(opened), canCreateCase: true }));
    render(<MemoryRouter>{detail()}</MemoryRouter>);
    await userEvent.click(screen.getByRole("tab", { name: "cash" }));
    expect(await screen.findByText(/keeps the amounts from then/)).toBeVisible();
    expect(screen.queryByRole("button", { name: /Create case for Fee/ })).toBeNull();
  });

  it("offers no case where the host or role does not allow one, and never confirms a case it was not given", async () => {
    fetchMock.mockResolvedValueOnce(response(queue()));
    const view = await openCash();
    await screen.findByRole("button", { name: /Claim investigation for Fee/ });
    expect(screen.queryByRole("button", { name: /Create case/ })).toBeNull();
    view.unmount();
    fetchMock.mockReset();
    fetchMock.mockResolvedValueOnce(response({ ...queue(), canCreateCase: true })).mockResolvedValueOnce(response(queue()));
    await openCash();
    await userEvent.click(await screen.findByRole("button", { name: /Create case for Fee/ }));
    expect(await screen.findByText(/did not confirm/)).toBeVisible();
    expect(screen.queryByText(/Case opened/)).toBeNull();
  });

  it("previews a question for the broker with their references before anything can be saved", async () => {
    fetchMock.mockResolvedValueOnce(response(queue()));
    await openCash();
    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: /Prepare a question .* Fee discrepancy, statement row 3/ }));
    const dialog = within(screen.getByRole("dialog", { name: "Question for the broker or bank" }));
    const preview = dialog.getByLabelText("Text preview");
    expect(preview).toHaveTextContent("fee-1");
    expect(preview).toHaveTextContent("-2.01001 CAD");
    expect(preview).not.toHaveTextContent("account-1");
    expect(dialog.getByText(/Meridian sends nothing/)).toBeVisible();
    await user.click(dialog.getByRole("button", { name: "Copy text" }));
    expect(await navigator.clipboard.readText()).toContain("Your account activity minus your statement: 0.00001 CAD");
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("filters open and matched rows, keeps exact signed amounts, settlement dates and UTC posting evidence", async () => {
    fetchMock.mockResolvedValueOnce(response(queue()));
    await openCash();
    const filter = await screen.findByRole("combobox", { name: "Findings" });
    await userEvent.selectOptions(filter, "TimingDifference");
    const table = within(screen.getByRole("table", { name: "Broker cash findings" }));
    expect(table.queryByText("Fee discrepancy")).toBeNull();
    expect(table.getAllByText("721,034,985,779,000.11223 EUR")).toHaveLength(2);
    expect(table.getByText("Settlement 2026-09-01")).toBeVisible();
    expect(table.getByText(/Posted .*01:00:00 UTC/)).toBeVisible();
    expect(table.getByText("0.00 EUR")).toBeVisible();
    await userEvent.selectOptions(filter, "Matched");
    expect(table.getByText("Matched")).toBeVisible();
    expect(table.queryByRole("button")).toBeNull();
    await userEvent.selectOptions(filter, "open");
    await userEvent.type(screen.getByRole("searchbox", { name: "Search evidence" }), "unpaired");
    expect(table.getByText("Statement only")).toBeVisible();
    expect(table.getByText("-2.01001 CAD")).toBeVisible();
    expect(screen.getByText("1 of 4 shown")).toBeVisible();
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("retains prior reviews, scopes the read by review ID and hides write controls for read-only operators", async () => {
    const prior = { ...review, providerId: "Other snapshot", summary: { ...summary, reviewId: "earlier", createdAtUtc: "2026-08-31T21:11:00Z" } };
    const data = { ...queue(), reviews: [summary, prior.summary], canInvestigate: false };
    fetchMock.mockResolvedValueOnce(response(data)).mockResolvedValueOnce(response({ ...data, selected: prior }));
    await openCash();
    await userEvent.selectOptions(await screen.findByRole("combobox", { name: "Retained review" }), "earlier");
    expect(await screen.findByText(/Other snapshot/)).toBeVisible();
    expect(screen.getByText(/Other retained reviews have open differences/)).toBeVisible();
    expect(screen.getByText(/Read only/)).toBeVisible();
    expect(screen.queryByRole("button", { name: /Claim investigation|Compare broker cash/ })).toBeNull();
    expect(fetchMock.mock.calls[1][0]).toBe(`${path}?reviewId=earlier`);
    expect(fetchMock.mock.calls.every(([, options]) => !options?.method)).toBe(true);
  });

  it("keeps the last loaded differences after a concurrent claim and requires a reload", async () => {
    fetchMock.mockResolvedValueOnce(response(queue())).mockResolvedValueOnce(response({ detail: "Already claimed." }, 409));
    await openCash();
    await userEvent.click(await screen.findByRole("button", { name: /Claim investigation for Fee/ }));
    expect(await screen.findByText("Already claimed.")).toBeVisible();
    expect(screen.getByText("Check the commission.")).toBeVisible();
    expect(screen.getByRole("button", { name: /Claim investigation for Fee/ })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Reload reviews" })).toBeEnabled();
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it("never treats an incomplete claim response as confirmation", async () => {
    fetchMock.mockResolvedValueOnce(response(queue())).mockResolvedValueOnce(response(queue()));
    await openCash();
    await userEvent.click(await screen.findByRole("button", { name: /Claim investigation for Fee/ }));
    expect(await screen.findByText(/did not confirm/)).toBeVisible();
    expect(screen.queryByText(/Investigation claimed/)).toBeNull();
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it("aborts an older request on statement change and discards its late evidence", async () => {
    let finish!: (value: Response) => void;
    fetchMock.mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }))
      .mockResolvedValueOnce(response({ ...queue(null), runId: "run-2", fundAccountId: "account-2" }));
    const { rerender } = await openCash();
    rerender(detail("run-2"));
    expect(await screen.findByText("Fund account account-2")).toBeVisible();
    expect(fetchMock.mock.calls[0][1]?.signal?.aborted).toBe(true);
    await act(async () => finish(response(queue())));
    expect(screen.queryByText(/Fund account account-1/)).toBeNull();
    expect(screen.queryByRole("table")).toBeNull();
  });

  it.each([
    ["a denied read", {}, 403],
    ["the wrong statement", { ...queue(), runId: "run-2" }, 200],
    ["a JSON floating-point amount", { ...queue(), selected: { ...review, rows: review.rows.map(row => ({ ...row, brokerMinusStatement: 0 })) } }, 200]
  ] as const)("rejects %s without enabling a comparison", async (_, data, status) => {
    fetchMock.mockResolvedValueOnce(response(data, status));
    await openCash();
    expect(await screen.findByText("Broker cash review unavailable")).toBeVisible();
    expect(screen.queryByRole("button", { name: "Compare broker cash" })).toBeNull();
    expect(screen.queryByText("No broker comparison has been retained for this statement.")).toBeNull();
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("withholds comparison on blocked validation", async () => {
    fetchMock.mockResolvedValueOnce(response({ ...queue(null), runId: "blocked" }));
    await openCash("blocked");
    await waitFor(() => expect(screen.getByRole("button", { name: "Compare broker cash" })).toBeDisabled());
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});
