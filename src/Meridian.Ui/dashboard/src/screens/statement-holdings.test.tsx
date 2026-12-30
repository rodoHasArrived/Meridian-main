import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { StatementRunDetailTabs } from "./accounting-screen.statement-run-detail";
import type { ReconciliationRunDetailTabViewModel } from "./accounting-screen.view-model";
import type { StatementHoldingPromotion } from "@/types/statement-holdings.types";

vi.mock("@/lib/api/statement-run-detail.api", () => ({
  getStatementRunValidation: async (runId: string) => ({ runId, isBlocked: runId === "blocked", issues: [] }),
  getStatementRunBreaks: async () => []
}));

const tabs: ReconciliationRunDetailTabViewModel[] = (["overview", "positions"] as const).map(id => ({
  id, label: id, ariaLabel: id, badgeLabel: "3", description: id, disabled: false, disabledReason: null
}));
const fetchMock = vi.fn<typeof fetch>();

function holdings(change: Partial<StatementHoldingPromotion> = {}): StatementHoldingPromotion {
  return {
    runId: "run-1", fundAccountId: "account-1", accountName: "Synthetic custody", status: "Ready", currency: "USD",
    asOfDate: "2026-11-30", cash: "100.10", securities: "721034985779000.11", total: "721034985779100.21", statedEquity: null,
    positions: [{ symbol: "XYZ", quantity: "10.5", marketValue: "721034985779000.11" }], refusals: [],
    cautions: ["The statement gives no account value."], current: null, change: "721034985779100.21", becomesCurrent: true,
    attestation: "Self-attested: not independently reviewed.", reviewToken: "token-1", canAccept: true, ...change
  };
}

const response = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

async function open(runId = "run-1") {
  render(<StatementRunDetailTabs panelId="panel" runId={runId} tabs={tabs} />);
  expect(fetchMock).not.toHaveBeenCalled();
  await userEvent.click(screen.getByRole("tab", { name: "positions" }));
  return screen.findByRole("region", { name: "Statement holdings" });
}

beforeEach(() => {
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
});

afterEach(() => vi.unstubAllGlobals());

describe("Statement holdings in the statement run Positions tab", () => {
  it("shows contract size and accrued interest only when the statement has options or bonds", async () => {
    fetchMock.mockResolvedValueOnce(response(holdings({
      accruedInterest: "125.50",
      positions: [
        { symbol: "912828XX1", name: "Synthetic note", assetClass: "Bond", quantity: "10000", marketValue: "9950", accruedInterest: "125.50" },
        { symbol: "XYZ270115C00150000", assetClass: "Option", quantity: "-1", marketValue: "-200", contractMultiplier: "100" }
      ]
    })));
    const region = await open();

    const table = await within(region).findByRole("table", { name: "Statement positions" });
    expect(within(table).getAllByRole("columnheader").map(header => header.textContent))
      .toEqual(["Symbol", "Quantity", "Contract size", "Market value", "Accrued interest"]);
    expect(within(table).getByText("Synthetic note")).toBeInTheDocument();
    expect(within(table).getByText("-200.00")).toBeInTheDocument();
    expect(within(region).getByText("125.50 USD")).toBeInTheDocument();
  });

  it("shows exact figures and accepts the reviewed token", async () => {
    fetchMock.mockResolvedValueOnce(response(holdings()))
      .mockResolvedValueOnce(response(holdings({ status: "Accepted", reviewToken: null, acceptedBy: "owner", acceptedAtUtc: "2026-12-01T10:00:00Z" })));
    const region = await open();

    expect(await within(region).findAllByText("721,034,985,779,100.21 USD")).toHaveLength(2);
    expect(within(region).getByText("Not stated")).toBeInTheDocument();
    expect(within(region).getByText(/Self-attested/)).toBeInTheDocument();
    await userEvent.click(within(region).getByRole("button", { name: "Accept statement holdings" }));

    expect(await within(region).findByText("Accepted")).toBeInTheDocument();
    const [url, init] = fetchMock.mock.calls[1];
    expect(url).toBe("/api/workstation/reconciliation/statement-runs/run-1/holdings");
    expect(JSON.parse(String(init?.body))).toEqual({ reviewToken: "token-1" });
    expect(within(region).queryByRole("button", { name: /accept/i })).not.toBeInTheDocument();
  });

  it("names why a statement is refused and offers no accept", async () => {
    fetchMock.mockResolvedValueOnce(response(holdings({
      status: "Refused", refusals: ["The statement gives no closing cash balance."], cash: null, total: null, change: null, reviewToken: null
    })));
    const region = await open();

    expect(await within(region).findByText("The statement gives no closing cash balance.")).toBeInTheDocument();
    expect(within(region).queryByRole("button", { name: /accept/i })).not.toBeInTheDocument();
  });

  it("offers to finish an accept that stopped half way", async () => {
    fetchMock.mockResolvedValueOnce(response(holdings({ status: "Unfinished" })));
    const region = await open();
    expect(await within(region).findByRole("button", { name: "Finish accepting" })).toBeEnabled();
  });

  it("asks for a reload when the account changed since the review", async () => {
    fetchMock.mockResolvedValueOnce(response(holdings()))
      .mockResolvedValueOnce(response({ title: "Conflict", detail: "The statement or the account balance changed after this review.", status: 409 }, 409));
    const region = await open();
    await userEvent.click(await within(region).findByRole("button", { name: "Accept statement holdings" }));

    expect(await within(region).findByRole("alert")).toHaveTextContent("changed after this review");
    expect(within(region).getByRole("button", { name: "Accept statement holdings" })).toBeDisabled();
  });

  it("keeps a statement that failed validation from being accepted", async () => {
    fetchMock.mockImplementation(async input => response(holdings({ runId: String(input).includes("blocked") ? "blocked" : "run-1" })));
    const region = await open("blocked");
    expect(await within(region).findByRole("button", { name: "Accept statement holdings" })).toBeDisabled();
  });

  it("rejects a response for another run", async () => {
    fetchMock.mockResolvedValueOnce(response(holdings({ runId: "run-2" })));
    const region = await open();
    expect(await within(region).findByRole("alert")).toHaveTextContent("Could not load");
  });
});
