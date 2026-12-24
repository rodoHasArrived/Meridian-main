import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it, vi } from "vitest";
import type { SecurityContractNoticeList } from "@/lib/api/security-contract-notices.api";
import { SecurityContractNoticesPanel } from "./security-contract-notices-panel";

const list: SecurityContractNoticeList = {
  asOf: "2026-12-24", through: "2027-01-23", days: 30, accountId: null, holdingsAsOf: null, unidentifiedHoldings: 0, securitiesRead: 812,
  notices: [
    { securityId: "sec-zn", displayName: "ZN Mar 2027", assetClass: "Future", primaryIdentifier: "ZNH7", kind: "FirstNotice", noticeDate: "2026-12-31", contractDate: "2026-12-31", daysAway: 7, deadlineElapsed: false, fieldPath: "assetSpecificTerms.firstNoticeDt" },
    { securityId: "sec-call", displayName: "Acme 5% 2031", assetClass: "Bond", primaryIdentifier: null, kind: "Call", noticeDate: "2027-01-15", contractDate: "2027-01-15", daysAway: 22, deadlineElapsed: true, fieldPath: "assetSpecificTerms.callSchedule" }
  ],
  unresolved: [{ securityId: "sec-frn", displayName: "Acme FRN 2029", assetClass: "Bond", reason: "The coupon structure is not supported." }],
  covered: ["Futures first notice, last trade and expiry"],
  notCovered: ["Maturities, coupons and other cash dates (see the cash calendar)"]
};

describe("SecurityContractNoticesPanel", () => {
  it("reads only when opened, and says what it covers, what it does not, and what it could not read", async () => {
    const load = vi.fn().mockResolvedValue(list);
    render(<MemoryRouter><SecurityContractNoticesPanel load={load} /></MemoryRouter>);
    expect(load).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole("button", { name: "Open contract notices" }));

    expect(await screen.findByTestId("contract-notice-summary")).toHaveTextContent("2 dates from 2026-12-24 to 2027-01-23, across active securities");
    const table = within(screen.getByRole("table", { name: "Contract notices by date" }));
    expect(table.getByText("First notice")).toBeInTheDocument();
    expect(table.getByText("Notice deadline passed")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Not covered" })).toHaveTextContent("Maturities, coupons");
    expect(screen.getByRole("region", { name: "Schedules that could not be read" })).toHaveTextContent("Acme FRN 2029");
    expect(load).toHaveBeenCalledWith({ days: 30, accountId: null }, expect.any(AbortSignal));
  });

  it("widens the window and limits the list to the account's holdings", async () => {
    const load = vi.fn().mockResolvedValue({ ...list, accountId: "acct", holdingsAsOf: "2026-12-23", unidentifiedHoldings: 2 });
    render(<MemoryRouter><SecurityContractNoticesPanel load={load} accountId="acct" /></MemoryRouter>);
    fireEvent.click(screen.getByRole("button", { name: "Open contract notices" }));
    fireEvent.change(screen.getByLabelText("Notice window"), { target: { value: "180" } });
    fireEvent.change(screen.getByLabelText("Securities"), { target: { value: "held" } });

    await waitFor(() => expect(load).toHaveBeenLastCalledWith({ days: 180, accountId: "acct" }, expect.any(AbortSignal)));
    const summary = await screen.findByTestId("contract-notice-summary");
    expect(summary).toHaveTextContent("position statement of 2026-12-23");
    expect(summary).toHaveTextContent("2 held positions could not be matched");
  });

  it("reads nothing when the account is cleared while Held is selected", async () => {
    const load = vi.fn().mockResolvedValue({ ...list, accountId: "acct" });
    const { rerender } = render(<MemoryRouter><SecurityContractNoticesPanel load={load} accountId="acct" /></MemoryRouter>);
    fireEvent.click(screen.getByRole("button", { name: "Open contract notices" }));
    fireEvent.change(screen.getByLabelText("Securities"), { target: { value: "held" } });
    await screen.findByText(/across held securities/);
    const reads = load.mock.calls.length;

    rerender(<MemoryRouter><SecurityContractNoticesPanel load={load} accountId={null} /></MemoryRouter>);

    expect(await screen.findByText("Choose an account to list the securities it holds.")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(load).toHaveBeenCalledTimes(reads);
  });

  it("links a schedule notice to the asset, because the passport editor cannot select a schedule", async () => {
    render(<MemoryRouter><SecurityContractNoticesPanel load={() => Promise.resolve(list)} /></MemoryRouter>);
    fireEvent.click(screen.getByRole("button", { name: "Open contract notices" }));
    expect(await screen.findByRole("link", { name: "Acme 5% 2031" })).toHaveAttribute("href", "/portfolio/asset-detail?securityId=sec-call");
    expect(screen.getByRole("link", { name: "ZN Mar 2027" }).getAttribute("href")).toContain("tab=passport");
    expect(screen.getByTestId("contract-notice-summary")).toHaveTextContent("Missed notice deadlines stay listed until their contract date.");
  });

  it("never presents a failed read as an empty list", async () => {
    render(<MemoryRouter><SecurityContractNoticesPanel load={() => Promise.reject(new Error("The store is offline."))} /></MemoryRouter>);
    fireEvent.click(screen.getByRole("button", { name: "Open contract notices" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The store is offline.");
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });
});
