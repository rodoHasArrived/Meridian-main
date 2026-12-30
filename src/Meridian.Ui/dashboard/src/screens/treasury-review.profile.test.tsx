import { act, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { getJson, postJson } from "@/lib/api/http-client";
import type { PhysicalAccountProfile } from "@/types/physical-account-profile";
import type { TreasuryReviewData } from "@/types/treasury-review";
import { AccountReview } from "./treasury-review.accounts";

vi.mock("@/lib/api/http-client", async original => ({
  ...await original<typeof import("@/lib/api/http-client")>(), getJson: vi.fn(), postJson: vi.fn()
}));

const at = "2026-04-21T15:00:00Z";
const profile: PhysicalAccountProfile = {
  fundProfileId: "test fund", fundId: "fund", accountId: "one", accountCode: "INV", displayName: "Investment",
  baseCurrency: "USD", reviewedAt: at, accountType: "Brokerage", operationalStatus: "Active", isActive: true,
  effectiveFrom: at, notices: ["The last report was incomplete."], openBreaks: 0,
  readiness: { isReady: false, evaluatedAt: at, issues: [{ code: "sync", severity: "Warning", title: "Review sync" }] },
  balance: { read: { cash: "9007199254740993.01", currency: "EUR", snapshotId: "cash-id", source: "statement",
    recordedAt: at, asOf: "2026-04-21", pendingSettlement: "0" }, freshness: "Stale" },
  broker: { linkId: "broker-link", providerId: "Synthetic", environment: "paper", accountKind: "TaxableBrokerage",
    linkedAt: at, report: { reportedAt: at, syncedAt: at, freshness: "Stale", isComplete: false, currency: "USD",
      marginRegime: "RegulationT", tradingBlocked: false, transfersBlocked: true, optionsTradingLevel: 0, marginDebit: "0" } }
};

function table(fundProfileId = profile.fundProfileId) {
  const accounts = Object.entries({ one: "Investment", two: "Bank", three: "Ledger control", four: "Unclassified" })
    .map(([accountId, name], index) => ({
      name, accountId, baseCurrency: "USD", accountCode: "ACC-" + index,
      subjectVersion: "v1", holdings: [], supportsPhysicalProfile: index < 2
    }));
  const data: TreasuryReviewData = {
    fundProfileId, accounts, generatedAt: at, liabilities: { fundProfileId, facilities: [] },
    register: { institutions: [], pledges: [], funding: [] }, outsideTotals: [], facilities: [],
    byInstitution: [], calendar: [], notes: []
  };
  return <AccountReview data={data} save={vi.fn()} />;
}

function field(label: string) {
  return within(screen.getByRole("dialog")).getByText(label, { selector: "dt" }).nextElementSibling;
}

describe("physical account profile", () => {
  beforeEach(() => vi.resetAllMocks());

  it("only offers profiles on classified physical accounts in a mixed table", () => {
    render(table());
    expect(screen.getByText("Ledger control")).toBeVisible();
    expect(screen.getByText("Unclassified")).toBeVisible();
    expect(screen.getAllByRole("button", { name: /View profile/ })).toHaveLength(2);
    expect(screen.queryByRole("button", { name: /Ledger control|Unclassified/ })).toBeNull();
    expect(getJson).not.toHaveBeenCalled();
  });

  it("opens on demand without a table balance, separates missing, zero and blocked, and restores focus", async () => {
    const user = userEvent.setup();
    vi.mocked(getJson).mockResolvedValue(profile);
    render(table());
    expect(getJson).not.toHaveBeenCalled();
    const trigger = screen.getByRole("button", { name: "View profile for Investment" });
    trigger.focus();
    await user.keyboard("{Enter}");
    const dialog = await screen.findByRole("dialog", { name: "Physical account profile" });
    expect(await within(dialog).findByText("Investment · INV")).toBeVisible();
    expect(getJson).toHaveBeenCalledWith("/api/fund-accounts/one/profile?fundProfileId=test+fund",
      expect.objectContaining({ allowDevelopmentFallback: false, requireCompleteResponse: true, signal: expect.any(AbortSignal) }));
    expect(field("Trading")).toHaveTextContent("Not blocked");
    expect(field("Transfers")).toHaveTextContent("Blocked");
    expect(field("Short selling")).toHaveTextContent("Not reported");
    expect(field("Options trading level")).toHaveTextContent("0");
    expect(field("Margin regime")).toHaveTextContent("Regulation T");
    expect(within(dialog).getByText(/Taxable brokerage/)).toBeVisible();
    expect(field("Cash")).toHaveTextContent("9,007,199,254,740,993.01 EUR");
    expect(field("Margin debit")).toHaveTextContent("0.00 USD");
    expect(field("Open reconciliation breaks")).toHaveTextContent("0");
    expect(within(dialog).getByText(/Stale · Partial/)).toBeVisible();
    await user.click(within(dialog).getByText("Account assignments and evidence"));
    expect(field("Balance record")).toHaveTextContent("cash-id");
    expect((await axe(dialog)).violations).toEqual([]);
    await user.keyboard("{Escape}");
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(trigger).toHaveFocus();
    expect(postJson).not.toHaveBeenCalled();
  });

  it("keeps a dated margin call and a transfer block visible when cash is missing", async () => {
    const user = userEvent.setup();
    vi.mocked(getJson).mockResolvedValue({
      ...profile, balance: undefined, readiness: undefined, margin: {
        marginSnapshotId: "margin-record", effectiveAt: at, recordedAt: at, currency: "CAD", marginType: "RegT",
        marginCallStatus: "Active", initialMargin: "120.135", excessLiquidity: "-11.25", loanBalance: "0"
      }
    });
    render(table());
    await user.click(screen.getByRole("button", { name: "View profile for Investment" }));
    expect(await screen.findByText(/No balance was recorded/)).toBeVisible();
    expect(field("Readiness")).toHaveTextContent("Not available");
    expect(field("Transfers")).toHaveTextContent("Blocked");
    expect(field("Margin call")).toHaveTextContent("Active");
    expect(field("Loan balance")).toHaveTextContent("0.00 CAD");
    expect(screen.getByText("120.135 CAD")).toBeVisible();
    expect(screen.getByText(/^[−-]11[.]25 CAD$/)).toBeVisible();
    await user.click(screen.getByText("Account assignments and evidence"));
    expect(field("Margin record")).toHaveTextContent("margin-record");
    expect(postJson).not.toHaveBeenCalled();
  });

  it.each([{ fundProfileId: "wrong" }, { accountId: "wrong" }, { notices: null }, { isActive: undefined },
    { margin: { marginSnapshotId: "undated", marginCallStatus: "None" } },
    { bankLink: { status: "Linked" } },
    { broker: { ...profile.broker, report: { ...profile.broker?.report, transfersBlocked: "false" } } }])(
    "refuses mismatched or incomplete responses and retries the same scope %j", async change => {
      const user = userEvent.setup();
      vi.mocked(getJson).mockResolvedValueOnce({ ...profile, ...change }).mockResolvedValueOnce({
        ...profile, balance: undefined, broker: undefined, accountType: "Bank", maskedBankAccount: "****1234",
        bankLink: { status: "Linked", environment: "Sandbox", linkedAt: at }
      });
      render(table());
      await user.click(screen.getByRole("button", { name: "View profile for Investment" }));
      expect(await screen.findByRole("alert")).toHaveTextContent("profile is incomplete");
      expect(screen.queryByText(/9,007,199,254,740,993/)).toBeNull();
      await user.click(screen.getByRole("button", { name: "Refresh profile" }));
      expect(await screen.findByText("****1234")).toBeVisible();
      expect(field("Plaid mapping")).toHaveTextContent("Linked · Sandbox");
      expect(screen.getByText(/No balance was recorded/)).toBeVisible();
      expect(screen.queryByRole("alert")).toBeNull();
    });

  it("aborts a closed profile and ignores the late response after switching accounts", async () => {
    const user = userEvent.setup();
    let finish!: (result: unknown) => void;
    vi.mocked(getJson).mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }))
      .mockResolvedValueOnce({ ...profile, accountId: "two", displayName: "Bank", accountCode: "CASH", broker: undefined });
    render(table());
    await user.click(screen.getByRole("button", { name: "View profile for Investment" }));
    expect(screen.getByRole("status")).toHaveTextContent("Reading account profile");
    await user.click(screen.getByRole("button", { name: "Close profile" }));
    expect(vi.mocked(getJson).mock.calls[0]?.[1]?.signal?.aborted).toBe(true);
    await user.click(screen.getByRole("button", { name: "View profile for Bank" }));
    await waitFor(() => expect(screen.getByText("Bank · CASH")).toBeVisible());
    await act(async () => finish(profile));
    expect(screen.queryByText("Investment · INV")).toBeNull();
    expect(screen.getByText("Bank · CASH")).toBeVisible();
  });
});
