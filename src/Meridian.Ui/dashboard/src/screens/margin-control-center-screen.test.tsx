import { act, screen, waitFor, within } from "@testing-library/react";
import { useState } from "react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { describe, expect, it, vi } from "vitest";
import { downloadCsv } from "@/lib/csv";
import { VALUE_STATE_LABELS } from "@/lib/format";
import * as api from "@/lib/api";
import { MarginControlCenterScreen } from "@/screens/margin-control-center-screen";
import { renderWithRouter } from "@/test/render";
import type { MarginControlCenter } from "@/types";
import { MarginComparisonViews } from "@/screens/margin-control-center-screen.visualizations";
import { marginAccountAnchor } from "@/screens/margin-comparison-overview";
import { GlobalRefreshProvider } from "@/lib/global-refresh";

vi.mock("@/lib/csv", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/csv")>(),
  downloadCsv: vi.fn(() => true)
}));

// The broker borrowing panel loads on its own; see margin-control-center-screen.broker-financing.test.tsx.
vi.mock("@/lib/api/provider-ownership.api", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/api/provider-ownership.api")>(),
  getBrokerFinancingCapacity: vi.fn(() => new Promise(() => {})),
  // Likewise the broker change panel; see margin-control-center-screen.broker-changes.test.tsx.
  getBrokerAccountChanges: vi.fn(() => new Promise(() => {}))
}));

// Likewise the recorded loan panel; see margin-control-center-screen.loan-history.test.tsx.
vi.mock("@/lib/api/margin-loan-history.api", () => ({ getMarginLoanHistory: vi.fn(() => new Promise(() => {})) }));

vi.mock("@/lib/api", async () => {
  const actual = await vi.importActual<typeof import("@/lib/api")>("@/lib/api");
  return {
    ...actual,
    getMarginControlCenter: vi.fn(),
    certifyMarginSnapshot: vi.fn(),
    // The financing cost panel on this screen loads on its own; its behavior is covered in
    // margin-control-center-screen.financing-costs.test.tsx.
    getFinancingCosts: vi.fn(() => new Promise(() => {})),
    // Likewise the stress panel; see margin-control-center-screen.stress.test.tsx.
    listMarginStressRuns: vi.fn(() => new Promise(() => {}))
  };
});

const center: MarginControlCenter = {
  generatedAtUtc: "2026-07-18T23:00:00Z",
  providerCount: 2,
  accountCount: 1,
  provisionalAccountCount: 0,
  endOfDayCertificationCandidateCount: 1,
  authorityNote: "Provider-reported figures are authoritative.",
  nextAction: "Review complete end-of-day evidence before certification.",
  primeSummaries: [
    {
      providerId: "ib-flex",
      currency: "USD",
      accountCount: 1,
      totalEquity: 200000,
      providerMaintenanceMargin: 32000,
      providerExcessLiquidity: 168000,
      criticalAccountCount: 0
    },
    {
      providerId: "alpaca",
      currency: null,
      accountCount: 0,
      totalEquity: null,
      providerMaintenanceMargin: null,
      providerExcessLiquidity: null,
      criticalAccountCount: 0
    }
  ],
  alerts: [
    {
      severity: "Warning",
      providerId: "ib-flex",
      accountId: "U12345",
      code: "MARGIN_SHADOW_VARIANCE",
      message: "Provider and shadow maintenance margin differ.",
      suggestedAction: "Review position contributions and provider methodology."
    }
  ],
  accounts: [
    {
      providerId: "ib-flex",
      accountId: "U12345",
      asOf: "2026-07-18T22:00:00Z",
      snapshotPhase: "EndOfDayCandidate",
      certificationState: "AwaitingOperatorCertification",
      currency: "USD",
      marginRegime: "RegT",
      cash: 50000,
      equity: 200000,
      buyingPower: 300000,
      providerInitialMargin: 50000,
      providerMaintenanceMargin: 32000,
      providerExcessLiquidity: 168000,
      providerMarginLoan: 0,
      shadowModelName: "Meridian Reg T diagnostic shadow",
      shadowInitialMargin: 48000,
      shadowMaintenanceMargin: 30000,
      shadowExcessLiquidity: 170000,
      maintenanceVariance: 2000,
      riskLevel: "Warning",
      activityComplete: true,
      restrictions: [],
      optionLifecycleEventCount: 2,
      borrowPositionCount: 1,
      taxLotCount: 3,
      evidencePath: "accounting/statements/ib-flex/U12345/canonical-evidence.json",
      positionContributions: [
        {
          symbol: "AAPL",
          quantity: 100,
          marketValue: 20000,
          shadowInitialMargin: 10000,
          shadowMaintenanceMargin: 5000,
          borrowStatus: "Available",
          borrowRate: 0.5,
          taxLotCount: 3,
          optionLifecycleEventCount: 2,
          securityId: null,
          securityMasterSource: "ProviderStatementSymbolUnresolved"
        }
      ]
    }
  ]
};

function HeaderRefreshHarness() {
  const [sequence, setSequence] = useState(0);
  return <GlobalRefreshProvider sequence={sequence}>
    <button type="button" onClick={() => setSequence(value => value + 1)}>Header refresh</button>
    <MarginControlCenterScreen />
  </GlobalRefreshProvider>;
}

describe("MarginControlCenterScreen", () => {
  it("keeps provider authority visible and certifies an eligible EOD snapshot", async () => {
    vi.mocked(api.getMarginControlCenter).mockResolvedValue(center);
    vi.mocked(api.certifyMarginSnapshot).mockResolvedValue({
      providerId: "ib-flex",
      accountId: "U12345",
      asOf: "2026-07-18T22:00:00Z",
      evidencePath: "accounting/statements/ib-flex/U12345/canonical-evidence.json",
      note: "Reviewed provider statement and position contributions.",
      certifiedBy: "operator-1",
      certifiedAtUtc: "2026-07-18T23:05:00Z",
      status: "Certified"
    });

    renderWithRouter(<MarginControlCenterScreen />);

    expect(await screen.findByRole("heading", { name: "Margin Control Center" })).toBeInTheDocument();
    expect(screen.getByText(/Provider-reported figures are authoritative/)).toBeInTheDocument();
    expect(screen.getByText("Multi-prime rollup")).toBeInTheDocument();
    expect(screen.getByText("MARGIN_SHADOW_VARIANCE")).toBeInTheDocument();
    expect(screen.getByText("Meridian Reg T diagnostic shadow")).toBeInTheDocument();
    expect(screen.getByText("AAPL")).toBeInTheDocument();
    expect(screen.getByText("Unresolved provider symbol")).toBeInTheDocument();

    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: /^ib-flex · U12345/ }));
    expect(document.getElementById(marginAccountAnchor(center.accounts[0]))).toHaveFocus();
    await user.type(screen.getByLabelText("Certification note"), "Reviewed provider statement and position contributions.");
    await user.click(screen.getByRole("button", { name: "Certify EOD snapshot" }));

    await waitFor(() => {
      expect(api.certifyMarginSnapshot).toHaveBeenCalledWith({
        providerId: "ib-flex",
        accountId: "U12345",
        asOf: "2026-07-18T22:00:00Z",
        evidencePath: "accounting/statements/ib-flex/U12345/canonical-evidence.json",
        note: "Reviewed provider statement and position contributions."
      });
      expect(api.getMarginControlCenter).toHaveBeenCalledTimes(2);
    });
  });

  it("shows separate native-currency subtotals for one prime and preserves missing margin", async () => {
    const usd = center.primeSummaries[0];
    vi.mocked(api.getMarginControlCenter).mockResolvedValue({
      ...center,
      accounts: [{ ...center.accounts[0], currency: " " }],
      primeSummaries: [
        usd,
        { ...usd, currency: "EUR", totalEquity: 41000, providerMaintenanceMargin: null, providerExcessLiquidity: 0 },
        { ...usd, currency: "KWD", totalEquity: 200.001 }
      ]
    });

    renderWithRouter(<MarginControlCenterScreen />);
    const table = await screen.findByRole("table", { name: "Provider margin account summaries" });
    const usdRow = within(table).getByRole("row", { name: /ib-flex.*USD/ });
    const eurRow = within(table).getByRole("row", { name: /ib-flex.*EUR/ });
    expect(usdRow).toHaveTextContent("200,000");
    expect(eurRow).toHaveTextContent("41,000");
    expect(eurRow).not.toHaveTextContent("$");
    expect(within(eurRow).getByText(VALUE_STATE_LABELS.unavailable)).toBeInTheDocument();
    expect(within(eurRow).getByText(/€0/)).toBeInTheDocument();
    expect(within(table).getByRole("row", { name: /ib-flex.*KWD/ })).toHaveTextContent("200.001");
    expect(within(screen.getByLabelText("Margin evidence ib-flex U12345")).getAllByText("Currency unavailable").length).toBeGreaterThan(0);

    const user = userEvent.setup();
    const controls = screen.getByRole("region", { name: "Provider margin account summaries controls and results" });
    await user.click(within(controls).getByLabelText("Provider margin account summaries more table actions"));
    await user.click(within(controls).getByRole("button", { name: "Export CSV" }));
    const csv = vi.mocked(downloadCsv).mock.calls.at(-1)?.[1];
    expect(csv).toContain("ib-flex,USD,1,200000,32000,168000,0");
    expect(csv).toContain("ib-flex,EUR,1,41000,,0,0");
  });

  it("offers certification only when the server says it would be accepted and explains a blocked snapshot", async () => {
    const ready = {
      ...center.accounts[0],
      certificationReadiness: { canCertify: true, code: "Ready", reason: "Meets every prerequisite.", nextStep: "Certify with a note." }
    };
    // The deficit account is an EOD snapshot awaiting certification, but the server would refuse it.
    const deficit = {
      ...center.accounts[0],
      accountId: "U99999",
      riskLevel: "Critical",
      providerExcessLiquidity: -1200,
      certificationReadiness: {
        canCertify: false,
        code: "CriticalProviderCondition",
        reason: "Critical provider margin conditions must be resolved before certification.",
        nextStep: "Confirm the broker restriction or margin deficit with the provider."
      }
    };
    vi.mocked(api.getMarginControlCenter).mockResolvedValue({
      ...center,
      accountCount: 2,
      endOfDayCertificationCandidateCount: 2,
      certificationReadyAccountCount: 1,
      accounts: [ready, deficit]
    });
    vi.mocked(api.certifyMarginSnapshot).mockClear();

    renderWithRouter(<MarginControlCenterScreen />);

    const blockedCard = await screen.findByLabelText("Margin evidence ib-flex U99999");
    const blocked = within(blockedCard).getByRole("status", { name: "Certification blocked for U99999" });
    expect(blocked).toHaveTextContent("Not ready to certify · critical provider condition");
    expect(blocked).toHaveTextContent("Critical provider margin conditions must be resolved before certification.");
    expect(blocked).toHaveTextContent("Next: Confirm the broker restriction or margin deficit with the provider.");
    expect(within(blockedCard).queryByRole("button", { name: "Certify EOD snapshot" })).not.toBeInTheDocument();
    expect(within(blockedCard).queryByLabelText("Certification note")).not.toBeInTheDocument();

    const readyCard = screen.getByLabelText("Margin evidence ib-flex U12345");
    expect(within(readyCard).queryByRole("status", { name: /Certification blocked/ })).not.toBeInTheDocument();
    expect(within(readyCard).getByRole("button", { name: "Certify EOD snapshot" })).toBeInTheDocument();

    const summary = screen.getByLabelText("Margin control summary");
    expect(within(summary).getByText("Ready to certify").nextElementSibling).toHaveTextContent("1");
    expect(within(summary).getByText("EOD certification candidates").nextElementSibling).toHaveTextContent("2");
    expect(api.certifyMarginSnapshot).not.toHaveBeenCalled();
    expect((await axe(blockedCard)).violations).toEqual([]);
  });

  it("does not report zero accounts when the first read fails, and keeps a counted zero once read", async () => {
    vi.mocked(api.getMarginControlCenter).mockRejectedValueOnce(new Error("Margin read model offline")).mockResolvedValue(center);
    renderWithRouter(<MarginControlCenterScreen />);
    expect(await screen.findByText("Margin read model offline")).toBeInTheDocument();
    const summary = screen.getByLabelText("Margin control summary");
    expect(within(summary).getAllByText(VALUE_STATE_LABELS.unavailable)).toHaveLength(5);

    await userEvent.click(screen.getByRole("button", { name: /Retry/ }));
    await waitFor(() => expect(within(summary).getByText("Accounts").nextElementSibling).toHaveTextContent(/^1$/));
    expect(within(summary).getByText("Intraday provisional").nextElementSibling).toHaveTextContent(/^0$/);
  });

  it("does not offer certification for an already certified snapshot", async () => {
    vi.mocked(api.getMarginControlCenter).mockResolvedValue({
      ...center,
      accounts: [{
        ...center.accounts[0],
        certificationState: "Certified",
        certifiedBy: "fund-controller",
        certifiedAtUtc: "2026-07-18T23:05:00Z",
        certificationNote: "First review.",
        certificationReadiness: { canCertify: false, code: "AlreadyCertified", reason: "Already certified.", nextStep: "No action is needed." }
      }]
    });

    renderWithRouter(<MarginControlCenterScreen />);

    const card = await screen.findByLabelText("Margin evidence ib-flex U12345");
    expect(within(card).getByText(/Certified by fund-controller/)).toBeInTheDocument();
    expect(within(card).queryByRole("status", { name: /Certification blocked/ })).not.toBeInTheDocument();
    expect(within(card).queryByRole("button", { name: "Certify EOD snapshot" })).not.toBeInTheDocument();
  });

  it("ignores an aborted response when a newer refresh has completed", async () => {
    let resolveOlderRefresh!: (value: MarginControlCenter) => void;
    vi.mocked(api.getMarginControlCenter).mockResolvedValueOnce(center)
      .mockImplementationOnce(() => new Promise((resolve) => { resolveOlderRefresh = resolve; }))
      .mockResolvedValueOnce({ ...center, nextAction: "Current retained snapshot." });
    vi.mocked(api.certifyMarginSnapshot).mockResolvedValue({
      providerId: "ib-flex", accountId: "U12345", asOf: center.accounts[0].asOf,
      evidencePath: center.accounts[0].evidencePath, note: "Reviewed evidence",
      certifiedBy: "operator", certifiedAtUtc: "2026-07-18T23:05:00Z", status: "Certified"
    });
    renderWithRouter(<HeaderRefreshHarness />);
    const user = userEvent.setup();
    await screen.findByText("Multi-prime rollup");
    await user.type(screen.getByLabelText("Certification note"), "Reviewed evidence");
    await user.click(screen.getByRole("button", { name: "Header refresh" }));
    const olderRequest = vi.mocked(api.getMarginControlCenter).mock.calls.at(-1)?.[0];
    await user.click(screen.getByRole("button", { name: "Certify EOD snapshot" }));
    await screen.findByText(/Current retained snapshot/);
    expect(olderRequest?.signal?.aborted).toBe(true);
    await act(async () => { resolveOlderRefresh({ ...center, nextAction: "Obsolete snapshot." }); });
    expect(screen.queryByText(/Obsolete snapshot/)).not.toBeInTheDocument();
    expect(screen.getByText(/Current retained snapshot/)).toBeInTheDocument();
  });
});

describe("MarginComparisonViews", () => {
  it("separates currencies and regimes, ranks deficits first, and keeps missing provider values unknown", () => {
    const base = center.accounts[0];
    renderWithRouter(<MarginComparisonViews accounts={[
      base,
      { ...base, accountId: "DEFICIT", providerExcessLiquidity: -1250.75, providerMaintenanceMargin: 45000 },
      { ...base, accountId: "UNKNOWN", providerExcessLiquidity: null, providerMaintenanceMargin: null },
      { ...base, accountId: "EUR-1", currency: "EUR", providerExcessLiquidity: 25 },
      { ...base, accountId: "PM-1", marginRegime: "PortfolioMargin", providerExcessLiquidity: 100 }
    ]} />);
    const usdRegT = screen.getByRole("region", { name: "USD · RegT margin comparison" });
    const buttons = within(usdRegT).getAllByRole("button", { name: /^ib-flex · / });
    expect(buttons[0]).toHaveTextContent("ib-flex · DEFICIT");
    expect(buttons[1]).toHaveTextContent("ib-flex · U12345");
    expect(buttons[2]).toHaveTextContent("ib-flex · UNKNOWN");
    const deficitRow = buttons[0].closest("tr")!;
    const unknownRow = buttons[2].closest("tr")!;
    expect(within(deficitRow).getByText(/1,250.75.*Deficit/)).toBeInTheDocument();
    expect(deficitRow.querySelector("rect")?.getAttribute("x")).not.toBe("150");
    expect(within(unknownRow).getAllByText(/Not reported/).length).toBeGreaterThan(0);
    expect(usdRegT.querySelectorAll('line[x1="150"][x2="150"]')).toHaveLength(3);
    expect(screen.getByRole("region", { name: "EUR · RegT margin comparison" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "USD · PortfolioMargin margin comparison" })).toBeInTheDocument();
    expect(within(unknownRow).getByText("Broker Not reported")).toBeInTheDocument();
  });

  it("supports keyboard account inspection with exact reported values and an evidence anchor", async () => {
    const user = userEvent.setup();
    renderWithRouter(<MarginComparisonViews accounts={[{ ...center.accounts[0], providerExcessLiquidity: -1250.755, restrictions: ["Reduce only"] }]} />);
    const button = screen.getByRole("button", { name: /^ib-flex · U12345/ });
    button.focus();
    await user.keyboard("{Enter}");
    expect(button).toHaveAttribute("aria-pressed", "true");
    const detail = screen.getByRole("region", { name: "Selected margin account" });
    expect(within(detail).getByText("-1,250.755 USD")).toBeInTheDocument();
    expect(within(detail).getByText("Reduce only")).toBeInTheDocument();
    expect(within(detail).getByRole("link", { name: "Inspect account evidence and position contributions" })).toHaveAttribute("href", expect.stringContaining("#margin-evidence-"));
    const fragment = within(detail).getByRole("link").getAttribute("href")!.slice(1);
    expect(decodeURIComponent(fragment)).toBe(marginAccountAnchor(center.accounts[0]));
  });

  it("has no basic accessibility violations with missing and negative values", async () => {
    const { container } = renderWithRouter(<MarginComparisonViews accounts={[
      { ...center.accounts[0], providerExcessLiquidity: -123 },
      { ...center.accounts[0], accountId: "UNKNOWN", providerMaintenanceMargin: null }
    ]} />);
    expect((await axe(container)).violations).toHaveLength(0);
  });
  it("shows provider-reported borrow cost, due recalls and unborrowed shorts without inventing a total", async () => {
    vi.mocked(api.getMarginControlCenter).mockResolvedValue({
      ...center,
      accounts: [{
        ...center.accounts[0],
        borrowFinancing: {
          currency: "USD",
          borrowPositionCount: 2,
          reportedDailyBorrowCost: null,
          reportedBorrowCollateral: 31500,
          unpricedBorrowCount: 1,
          shortSymbolsWithoutBorrow: ["RIVN"],
          recallsAndUnavailable: [
            { symbol: "TSLA", quantity: 100, status: "Recalled", recallDate: "2026-07-16", urgency: "Due" },
            { symbol: "NVDA", quantity: 40, status: "EasyToBorrow", recallDate: "2026-07-21", urgency: "Upcoming" }
          ],
          providerReportsBorrows: true
        }
      }]
    });

    renderWithRouter(<MarginControlCenterScreen />);

    const panel = await screen.findByRole("region", { name: "Securities borrow" });
    expect(within(panel).getByText("Not fully reported")).toBeInTheDocument();
    expect(within(panel).getByText("RIVN")).toBeInTheDocument();
    expect(within(panel).getByText("Recall due")).toBeInTheDocument();
    expect(within(panel).getByText("Recall scheduled")).toBeInTheDocument();
    expect(within(panel).getByText(/100 TSLA · Recalled · 2026-07-16/)).toBeInTheDocument();
  });
});
