import { fireEvent, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { DecisionStudies } from "./trading-screen.decision-studies";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

const post = vi.hoisted(() => vi.fn());
vi.mock("@/lib/api", () => ({ postJson: post }));
const account = "11111111-1111-1111-1111-111111111111";
const time = new Date(Date.now() + 60_000).toISOString();
const preview = {
  portfolio: {
    scope: { scopeId: account, currency: "USD", validThrough: time, latestKnowledge: time, evidenceVersion: "e1" },
    reconciled: true, provider: "alpaca", cash: 1000, equity: 500, grossExposure: 500, netExposure: -500,
    holdings: [{ symbol: "ABC", mark: 100, quantity: -5, marketValue: -500 }],
    annualRate: 0.24, rateSource: "Operator assumption",
    result: { short: { remainingNet: -5, breakEvenAnnualRate: 0.2, breakEvenCoverPrice: 93 } }
  },
  review: { id: "r1", environment: "paper", symbol: "ABC", quantity: 5, evidenceVersion: "e1", expires: time }
};

function edit(label: string, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}

async function review() {
  const user = userEvent.setup();
  post.mockResolvedValueOnce(preview);
  render(<DecisionStudies account={account} onAction={vi.fn()} />);
  await user.selectOptions(screen.getByRole("combobox"), "short");
  edit("Short symbol", "ABC");
  edit("Target price", "94");
  edit("Remaining days", "90");
  edit("Day basis (360 or 365)", "360");
  edit("Dividends per share", "1");
  edit("Extra exit costs", "0");
  edit("Fallback annual rate (%)", "24");
  await user.click(screen.getByText("Refresh and evaluate"));
  return user;
}

describe("Decision studies", () => {
  beforeEach(() => post.mockReset());
  it("requires confirmation and retains the parked outcome without retrying", async () => {
    const user = await review();
    expect(post).toHaveBeenCalledExactlyOnceWith(UI_API_ROUTES.WorkstationDecisionStudy, {
      fundAccountId: account, refresh: true, assumptions: { short: {
        symbol: "ABC", days: 90, basis: 360, target: 94, dividendPerShare: 1, incrementalExitCost: 0, assumedAnnualRate: 0.24
      } }
    });
    expect(screen.getByText(/Operator assumption/)).toBeInTheDocument();
    const submit = screen.getByRole("button", { name: /Submit market buy/ });
    expect(submit).toBeDisabled();
    await user.click(screen.getByRole("checkbox"));
    post.mockResolvedValueOnce({ status: "PendingApproval", message: "Do not resubmit." });
    await user.click(submit);
    expect(post).toHaveBeenLastCalledWith(UI_API_ROUTES.WorkstationDecisionStudyConfirm, {
      fundAccountId: account, reviewId: "r1", evidenceVersion: "e1", confirmMarketBuy: true
    });
    expect(screen.getByRole("status")).toHaveTextContent("PendingApproval");
    expect(screen.queryByRole("checkbox")).toBeNull();
  });
  it("discards the review on any edit", async () => {
    await review();
    edit("Target price", "95");
    expect(screen.queryByRole("checkbox")).toBeNull();
    expect(post).toHaveBeenCalledTimes(1);
  });
  it("never renders another account's holdings", async () => {
    post.mockResolvedValueOnce(preview);
    render(<DecisionStudies account="other" onAction={vi.fn()} />);
    await userEvent.click(screen.getByText("Use reconciled snapshot"));
    expect(screen.getByRole("status")).toHaveTextContent("Account changed");
    expect(screen.queryByText(/ABC/)).toBeNull();
  });
});

describe("Connected economic comparisons", () => {
  beforeEach(() => post.mockReset());
  const receiptId = "22222222-2222-2222-2222-222222222222";
  const comparison = {
    portfolio: { ...preview.portfolio, result: null, economics: {
      model: "linked-usd-v1", assumptions: {}, providerExcessLiquidity: 100,
      allocations: [{ world: "Base", size: 1, net: 19, incremental: -9, interest: 0, displaced: ["Incumbent"], rejected: ["Incumbent:margin"] }]
    } },
    receiptId, historical: false
  };
  it("sends only assumptions, reports displacement and clears the receipt on edits", async () => {
    const user = userEvent.setup();
    post.mockResolvedValueOnce(comparison);
    render(<DecisionStudies account={account} onAction={vi.fn()} />);
    await user.selectOptions(screen.getByRole("combobox"), "capital");
    for (const field of screen.getAllByRole("spinbutton")) fireEvent.change(field, { target: { value: "5" } });
    await user.click(screen.getByText("Refresh and evaluate"));
    expect(post).toHaveBeenCalledWith(UI_API_ROUTES.WorkstationDecisionStudy, {
      fundAccountId: account, refresh: true, assumptions: { economics: {
        assumedSettledCash: 5, capital: { incumbentCash: 5, incumbentMargin: 5, incumbentProfit: 5, incumbentCost: 5,
          candidateCash: 5, candidateMargin: 5, candidateProfit: 5, candidateCost: 5, borrowLimit: 5, annualRate: 0.05, marginBudget: 5, days: 5 }
      } }
    }, { allowDevelopmentFallback: false });
    expect(await screen.findByText(/Displaced Incumbent/)).toBeVisible();
    expect(screen.getByText(new RegExp(receiptId))).toBeVisible();
    edit("Holding days", "10");
    expect(screen.queryByText(/Displaced Incumbent/)).toBeNull();
  });
  it("opens historical evidence without a broker refresh or actionable review", async () => {
    const user = userEvent.setup();
    post.mockResolvedValueOnce({ ...comparison, historical: true, review: preview.review });
    render(<DecisionStudies account={account} onAction={vi.fn()} />);
    await user.selectOptions(screen.getByRole("combobox"), "receipt");
    expect(screen.queryByText("Refresh and evaluate")).toBeNull();
    edit("Receipt ID", receiptId);
    await user.click(screen.getByText("Open receipt"));
    expect(await screen.findByText(/Historical comparison/)).toBeVisible();
    expect(post.mock.calls[0][1]).toEqual({ fundAccountId: account, refresh: false, assumptions: { receiptId } });
    expect(screen.queryByRole("checkbox")).toBeNull();
  });
});
