import { fireEvent, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getSecurityCashFlowDiff, type SecurityCashFlowReceiptDiff } from "@/lib/api/security-impact-preview.api";
import { SecurityCashFlowDiff } from "./security-cash-flow-diff";

vi.mock("@/lib/api/security-impact-preview.api", () => ({ getSecurityCashFlowDiff: vi.fn() }));
const receiptId = "a".repeat(64);
const period = (paymentDate: string, beforeInterest: number, afterInterest: number, paid = false) => ({
  paymentDate, accrualStart: null, accrualEnd: null, beforeInterest, afterInterest, interestDelta: afterInterest - beforeInterest,
  beforePrincipal: 0, afterPrincipal: 0, principalDelta: 0, change: beforeInterest === afterInterest ? "Unchanged" : "Changed", paid
}) as SecurityCashFlowReceiptDiff["periods"][number];
const available = (): SecurityCashFlowReceiptDiff => ({
  receiptId, status: "Available", asOf: "2026-08-01T00:00:00Z",
  periods: [period("2026-04-01", 12500, 12500, true), period("2026-10-01", 12500, 13125), period("2027-01-01", 12500, 13125)],
  timing: {
    economicDate: "2026-08-01", proposedEffectiveFrom: "2026-09-01T00:00:00Z", currency: "USD", assetClass: "Bond",
    earlier: { changedDates: 0, interestDelta: 0, principalDelta: 0 },
    onDate: { changedDates: 0, interestDelta: 0, principalDelta: 0 },
    later: { changedDates: 2, interestDelta: 1250, principalDelta: 0 },
    peakPrincipalDelta: 0, factorChanges: []
  },
  totalInterestDelta: 1250, totalPrincipalDelta: 0, changedPeriodCount: 2
});
beforeEach(() => vi.resetAllMocks());

describe("SecurityCashFlowDiff", () => {
  it("shows changed payment dates with old and new interest and hides unchanged ones until asked", async () => {
    vi.mocked(getSecurityCashFlowDiff).mockResolvedValue(available());
    render(<SecurityCashFlowDiff receiptId={receiptId} />);
    const table = await screen.findByRole("table", { name: "Cash flows by payment date" });
    expect(screen.getByText(/2 of 3 payment dates change/)).toBeInTheDocument();
    expect(within(table).getByText("2026-10-01")).toBeInTheDocument();
    expect(within(table).getAllByText("13,125.00")).toHaveLength(2);
    expect(within(table).getAllByText("+625.00")).toHaveLength(2);
    expect(within(table).queryByText("2026-04-01")).not.toBeInTheDocument();
    await userEvent.click(screen.getByLabelText(/Show 1 unchanged payment dates/));
    expect(within(table).getByText("2026-04-01")).toBeInTheDocument();
    expect(screen.queryByText(/already paid/)).not.toBeInTheDocument();
    expect(screen.getByText(/Settlement and actual receipts are unverified/)).toBeInTheDocument();
    expect(screen.getByText("After 2026-08-01")).toBeInTheDocument();
    expect(screen.getByText("Interest +1,250.00")).toBeInTheDocument();
  });

  it("times the independent coupon check and counts missing and extra dates", async () => {
    const diff = available();
    for (const row of diff.periods.slice(1)) {
      row.exactInterestDelta = "625.000";
      row.exactPrincipalDelta = "0";
    }
    vi.mocked(getSecurityCashFlowDiff).mockResolvedValue(diff);
    render(<SecurityCashFlowDiff receiptId={receiptId} />);
    const start = await screen.findByText("Start investigation");
    const clock = vi.spyOn(performance, "now").mockReturnValue(1000);
    try {
      fireEvent.click(start);
      const input = screen.getByRole("textbox");
      const finish = screen.getByText("Finish investigation and compare");
      fireEvent.change(input, { target: { value: "2026-10-01,625,0\n2026-10-01,625,0" } });
      fireEvent.click(finish);
      expect(screen.getByRole("alert")).toHaveTextContent("unique");
      fireEvent.change(input, { target: { value: "2026-10-01,+625,-0\n2027-02-01,625,0" } });
      clock.mockReturnValue(13500);
      fireEvent.click(finish);
      expect(screen.getByText(/Investigation time 12.5 s/)).toHaveTextContent("Agreement 1 of 3");
      expect(screen.getByText(/Missing independent amounts/)).toHaveTextContent("2027-01-01");
      expect(screen.getByText(/No corresponding change/)).toHaveTextContent("2027-02-01");
    } finally { clock.mockRestore(); }
  });

  it("shows both sides of a factor paydown and checks exact differences even when principal nets to zero", async () => {
    const diff = available();
    diff.timing!.assetClass = "StructuredCredit";
    diff.periods = [
      { ...period("2026-10-01", 4750, 4750), beforePrincipal: 76000, afterPrincipal: 89000, principalDelta: 13000,
        change: "Changed", exactInterestDelta: "0", exactPrincipalDelta: "13000" },
      { ...period("2027-01-01", 4370, 4305), beforePrincipal: 874000, afterPrincipal: 861000, principalDelta: -13000,
        exactInterestDelta: "-65", exactPrincipalDelta: "-13000" }
    ];
    diff.totalInterestDelta = -65;
    vi.mocked(getSecurityCashFlowDiff).mockResolvedValue(diff);
    render(<SecurityCashFlowDiff receiptId={receiptId} />);
    const table = within(await screen.findByRole("table", { name: "Cash flows by payment date" }));
    expect(table.getByText("76,000.00")).toBeVisible();
    expect(table.getByText("89,000.00")).toBeVisible();
    fireEvent.click(screen.getByText("Start investigation"));
    fireEvent.change(screen.getByRole("textbox"), { target: { value: "2026-10-01,0,13000\n2027-01-01,-65,-13000.000000000000000001" } });
    fireEvent.click(screen.getByText("Finish investigation and compare"));
    expect(screen.getByText(/Agreement 1 of 2/)).toBeVisible();
    expect(screen.getByText(/Check principal/)).toBeVisible();
    fireEvent.click(screen.getByText("Restart investigation"));
    fireEvent.change(screen.getByRole("textbox"), { target: { value: "2026-10-01,0,13000\n2027-01-01,-65,-13000" } });
    fireEvent.click(screen.getByText("Finish investigation and compare"));
    expect(screen.getByText(/Agreement 2 of 2/)).toBeVisible();
  });

  it("isolates unchanged cash and preserves exact earning factors, absent windows and zero interest", async () => {
    const diff = available();
    const corrected = period("2026-07-01", 0, 0);
    corrected.change = "Changed";
    corrected.interestChanges = [{
      window: { start: "2026-01-01", end: "2026-07-01" },
      before: null,
      after: {
        interest: "0", hasUnsegmentedInterest: false,
        segments: [{ start: "2026-01-01", end: "2026-07-01", referencePrincipal: "800",
          unroundedInterestAmount: "0", factor: "0.800000000000000001", factorAfter: "0" }]
      }
    }];
    diff.periods.push(corrected);
    diff.changedPeriodCount++;
    vi.mocked(getSecurityCashFlowDiff).mockResolvedValue(diff);
    render(<SecurityCashFlowDiff receiptId={receiptId} />);
    const table = await screen.findByRole("table", { name: "Cash flows by payment date" });
    await userEvent.click(screen.getByLabelText(/Only show accrual changes/));
    expect(within(table).queryByText("2026-10-01")).not.toBeInTheDocument();
    await userEvent.click(within(table).getByText(/Review interest by window/));
    expect(within(table).getByText(/no matching window/)).toBeVisible();
    expect(within(table).getByText(/scheduled interest 0/)).toBeVisible();
    expect(within(table).getByText(/Factor 0.800000000000000001 → 0/)).toBeVisible();
    await userEvent.click(screen.getByLabelText(/Only show accrual changes/));
    expect(within(table).getByText("2026-10-01")).toBeVisible();
  });

  it("distinguishes zero from missing factors and clears a previous receipt immediately", async () => {
    const diff = available();
    diff.timing = { ...diff.timing!, assetClass: "StructuredCredit", peakDate: "2026-10-01", peakPrincipalDelta: 13000,
      beforeKnownAt: "2026-11-01T00:00:00Z", afterKnownAt: "2026-11-05T00:00:00Z",
      factorChanges: [{ effectiveDate: "2026-10-01", before: null, after: 0 }] };
    vi.mocked(getSecurityCashFlowDiff).mockResolvedValueOnce(diff).mockImplementationOnce(() => new Promise(() => {}));
    const view = render(<SecurityCashFlowDiff receiptId={receiptId} />);
    expect(await screen.findByText(/Largest cumulative principal difference \+13,000.00 USD/)).toBeInTheDocument();
    expect(screen.getByText(/Knowledge cutoffs/)).toHaveTextContent("2026-11-05");
    await userEvent.click(screen.getByText(/Retained factor differences/));
    expect(screen.getByText(/Before no observation · Proposed 0/)).toBeVisible();
    view.rerender(<SecurityCashFlowDiff receiptId={"b".repeat(64)} />);
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.getByRole("status")).toHaveTextContent("Loading");
  });

  it("withholds amounts from an older server without currency evidence", async () => {
    vi.mocked(getSecurityCashFlowDiff).mockResolvedValue({ ...available(), timing: undefined });
    render(<SecurityCashFlowDiff receiptId={receiptId} />);
    expect(await screen.findByText(/updating the server/)).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("states the reason and leaves the impact unknown when the comparison is unavailable", async () => {
    vi.mocked(getSecurityCashFlowDiff).mockResolvedValue({ ...available(), status: "MarketInputsDiffer", reason: "A shared index resolved to different market inputs.", periods: [], changedPeriodCount: 0 });
    render(<SecurityCashFlowDiff receiptId={receiptId} />);
    expect(await screen.findByText(/different market inputs\. The impact is unknown\./)).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("reports a load failure without implying a zero change", async () => {
    vi.mocked(getSecurityCashFlowDiff).mockRejectedValue(new Error("boom"));
    render(<SecurityCashFlowDiff receiptId={receiptId} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("the impact is unknown");
  });
});
