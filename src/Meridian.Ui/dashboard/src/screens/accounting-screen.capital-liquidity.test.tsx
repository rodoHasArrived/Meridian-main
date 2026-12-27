import { fireEvent, render, screen, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiPostJson } from "@/lib/api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { parseCapitalActivityCsv, parseNavMarksCsv, parseSettledCashCsv } from "@/lib/api/fund-capital.api";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import { CapitalLiquidityPanel } from "./accounting-screen.capital-liquidity";

vi.mock("@/lib/api", () => ({ apiPostJson: vi.fn() }));

const cash = "currency,amount,source\nUSD,50000,synthetic-bank";
const activity = [
  "kind,id,investorId,reference,currency,date,amount",
  "commitment,commit-a,investor-a,,USD,,500000",
  "call,call-1,,commit-a,USD,2027-01-15,100000",
  "receipt,rcpt-1,,call-1,USD,2026-12-10,80000",
  "redemption-dealt,red-1,investor-c,,USD,2027-01-10,110000",
  "redemption-requested,red-2,investor-b,,USD,2027-02-15,",
  "pending-subscription,sub-1,investor-b,,USD,2027-01-05,200000",
  "distribution,dist-1,,,USD,2026-12-31,12000"
].join("\n");

function ladder(status: "Complete" | "Blocked") {
  const known = status === "Complete";
  return {
    fundId: "synthetic-fund", asOf: "2026-12-14", horizonEnd: "2027-03-31", method: "capital-activity-liquidity-ladder-v1",
    inputDigest: "c".repeat(64),
    currencies: [{
      currency: "USD", status, settledCash: known ? 50000 : null, settledCashSource: "synthetic-bank",
      totalCommitment: 500000, called: 100000, funded: 80000, uncalled: 400000, calledUnpaid: 20000, unfunded: 420000,
      commitments: [],
      flows: [{ sourceKind: "capital-call", sourceId: "call-1", investorId: "investor-a", scheduledDate: "2027-01-15", ladderDate: "2027-01-15",
        certainty: "Contractual", amount: 20000, overdue: false, withinHorizon: true, note: "Called and not yet received." }],
      rows: [
        { date: "2026-12-14", contractualInflows: 0, contractualOutflows: 0, anticipatedInflows: 0, anticipatedOutflows: 0,
          confirmedOnlyBalance: known ? 50000 : null, contractualBalance: known ? 50000 : null, anticipatedBalance: known ? 50000 : null },
        { date: "2027-01-10", contractualInflows: 0, contractualOutflows: 110000, anticipatedInflows: 0, anticipatedOutflows: 0,
          confirmedOnlyBalance: known ? -60000 : null, contractualBalance: known ? -60000 : null, anticipatedBalance: known ? -60000 : null }
      ],
      gaps: known ? [{ measure: "contractual", firstShortfallDate: "2027-01-10", deepestShortfallDate: "2027-01-10", shortfall: 60000 }] : [],
      diagnostics: known ? [] : [{ code: "fund.liquidity.settled-cash-unavailable", message: "The settled USD cash balance is unavailable." }]
    }]
  };
}

function fill(label: string, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}

describe("Capital liquidity and class return", () => {
  beforeEach(() => vi.resetAllMocks());

  it("parses capital activity into the ladder request and keeps blanks as unavailable", () => {
    const parsed = parseCapitalActivityCsv(activity);
    expect(parsed.commitments).toEqual([{ commitmentId: "commit-a", investorId: "investor-a", currency: "USD", totalCommitment: 500000 }]);
    expect(parsed.receipts).toEqual([{ receiptId: "rcpt-1", callId: "call-1", receivedDate: "2026-12-10", amount: 80000 }]);
    expect(parsed.redemptions).toEqual([
      { obligationId: "red-1", investorId: "investor-c", currency: "USD", status: "Dealt", paymentDueDate: "2027-01-10", amount: 110000 },
      { obligationId: "red-2", investorId: "investor-b", currency: "USD", status: "Requested", paymentDueDate: "2027-02-15", amount: null }
    ]);
    expect(parseSettledCashCsv("currency,amount,source\nUSD,,stale-feed")).toEqual([{ currency: "USD", amount: null, source: "stale-feed" }]);
    expect(parseNavMarksCsv("date,navPerUnit,source\n2026-09-30,,pending")[0].navPerUnit).toBeNull();
    expect(() => parseCapitalActivityCsv(activity.replace("redemption-dealt,red-1,investor-c,,USD,2027-01-10,110000", "redemption-dealt,red-1,investor-c,,USD,2027-01-10,"))).toThrow(/Row 5 amount/);
    expect(() => parseCapitalActivityCsv(activity.replace("call,call-1", "transfer,call-1"))).toThrow(/Row 3 kind/);
    expect(() => parseCapitalActivityCsv("kind,id\ncall,x")).toThrow(/first row must be/);
  });

  it("previews a ladder and names the contractual shortfall without counting uncalled commitment", async () => {
    vi.mocked(apiPostJson).mockResolvedValueOnce(ladder("Complete"));
    render(<MemoryRouter><CapitalLiquidityPanel /></MemoryRouter>);
    fireEvent.click(screen.getByRole("button", { name: "Plan capital liquidity" }));
    fill("Fund ID", "synthetic-fund");
    fill("As of (settled cash close)", "2026-12-14");
    fill("Horizon end", "2027-03-31");
    fill("Settled cash by currency (CSV)", cash);
    fill("Capital activity (CSV)", activity);
    fireEvent.click(screen.getByRole("button", { name: "Preview liquidity ladder" }));

    await screen.findByText(/USD ladder complete · contractual shortfall of 60,000 USD from 2027-01-10/);
    const [route, body] = vi.mocked(apiPostJson).mock.calls[0];
    expect(route).toBe(UI_API_ROUTES.FundCapitalLiquidityLadderPreview);
    expect(body).toMatchObject({ fundId: "synthetic-fund", settledCash: [{ currency: "USD", amount: 50000 }], calls: [{ callId: "call-1", commitmentId: "commit-a" }] });
    expect(screen.getByText("Uncalled (contingent, not cash)").nextSibling).toHaveTextContent("400,000 USD");
    const row = within(screen.getByRole("table", { name: "USD liquidity ladder rows" })).getByText("2027-01-10").closest("tr")!;
    expect(within(row).getAllByText("-60,000").length).toBe(3);
  });

  it("shows a blocked ladder as unavailable rather than zero", async () => {
    vi.mocked(apiPostJson).mockResolvedValueOnce(ladder("Blocked"));
    render(<MemoryRouter><CapitalLiquidityPanel /></MemoryRouter>);
    fireEvent.click(screen.getByRole("button", { name: "Plan capital liquidity" }));
    fill("Fund ID", "synthetic-fund");
    fill("As of (settled cash close)", "2026-12-14");
    fill("Horizon end", "2027-03-31");
    fill("Settled cash by currency (CSV)", "currency,amount,source\nUSD,,stale-feed");
    fireEvent.click(screen.getByRole("button", { name: "Preview liquidity ladder" }));

    await screen.findByText("USD ladder blocked: settled cash unavailable");
    expect(screen.getByText("The settled USD cash balance is unavailable.")).toBeInTheDocument();
    const row = within(screen.getByRole("table", { name: "USD liquidity ladder rows" })).getByText("2027-01-10").closest("tr")!;
    expect(within(row).getAllByText(VALUE_STATE_LABELS.unavailable).length).toBe(3);
  });

  it("links a class return from NAV marks", async () => {
    vi.mocked(apiPostJson).mockResolvedValueOnce({
      fundId: "synthetic-fund", shareClassId: "class-a", currency: "USD", start: "2026-06-30", end: "2026-12-15",
      method: "nav-per-unit-chain-linked-twr-v1", status: "Complete", cumulativeReturn: 0.1,
      periods: [
        { start: "2026-06-30", end: "2026-09-30", startNavPerUnit: 10, endNavPerUnit: 11, distributionsPerUnit: 0, return: 0.1 },
        { start: "2026-09-30", end: "2026-12-15", startNavPerUnit: 11, endNavPerUnit: 10.9, distributionsPerUnit: 0.1, return: 0 }
      ],
      diagnostics: [], inputDigest: "d".repeat(64)
    });
    render(<MemoryRouter><CapitalLiquidityPanel /></MemoryRouter>);
    fireEvent.click(screen.getByRole("button", { name: "Plan capital liquidity" }));
    fill("Return fund ID", "synthetic-fund");
    fill("Return share class ID", "class-a");
    fill("NAV per unit marks (CSV, blank price = unavailable)", "date,navPerUnit,source\n2026-06-30,10,approved\n2026-09-30,11,approved\n2026-12-15,10.9,approved");
    fill("Distributions per unit (CSV, optional)", "distributionId,exDate,amountPerUnit\ndist-1,2026-12-15,0.1");
    fireEvent.click(screen.getByRole("button", { name: "Preview class return" }));

    await screen.findByText("Class return 10.0000%");
    const [route, body] = vi.mocked(apiPostJson).mock.calls[0];
    expect(route).toBe(UI_API_ROUTES.FundCapitalClassReturnPreview);
    expect(body).toMatchObject({ marks: [{ date: "2026-06-30", navPerUnit: 10 }, {}, { navPerUnit: 10.9 }], distributions: [{ distributionId: "dist-1", amountPerUnit: 0.1 }] });
  });
});
