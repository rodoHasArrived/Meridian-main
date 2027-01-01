import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { TestMemoryRouter } from "@/test/render";
import type { ReactNode } from "react";
import { describe, expect, it, vi } from "vitest";
import { FundAccountScopeSelectionProvider, ScopePickerOpenerProvider } from "@/lib/operating-scope/scope-picker-context";
import { BrokerageRecoveryPanel } from "./trading-screen.brokerage-recovery";
import type { TradingBrokerageRecovery, TradingOperatorReadiness } from "@/types";

const accountId = "11111111-1111-1111-1111-111111111111";
const recovery: TradingBrokerageRecovery = {
  fundAccountId: accountId, providerId: "alpaca", externalAccountId: "PA-404", status: "Ready",
  detail: "Portfolio and retained orders match broker evidence.", blockingReasons: [], affectedRuns: [],
  portfolio: {
    cash: 1250, buyingPower: 2500, portfolioValue: 6250, currency: "USD", positionCount: 2,
    observedAt: "2026-10-05T15:30:00Z", lastAttemptedAt: "2026-10-05T15:30:01Z", lastSuccessfulAt: "2026-10-05T15:30:02Z",
    isComplete: true, isFresh: true, isConsistent: true, warnings: []
  }
};

function readiness(overrides: Partial<TradingOperatorReadiness> = {}): TradingOperatorReadiness {
  return {
    asOf: "2026-10-05T15:30:03Z", overallStatus: "Blocked", readyForPaperOperation: true, acceptanceGates: [],
    activeSession: null, sessions: [], replay: null, promotion: null, brokerageSync: null, workItems: [], warnings: [],
    controls: { circuitBreakerOpen: false, circuitBreakerReason: null, circuitBreakerChangedBy: null, circuitBreakerChangedAt: null, manualOverrideCount: 0, symbolLimitCount: 0, defaultMaxPositionSize: null },
    trustGate: { gateId: "trust", status: "pending", readyForOperatorReview: false, operatorSignoffRequired: true, operatorSignoffStatus: "pending", operatorSignoff: null, generatedAt: null, packetPath: null, sourceSummary: null, requiredSampleCount: 0, readySampleCount: 0, validatedEvidenceDocumentCount: 0, requiredOwners: [], blockers: [], detail: "Pending" },
    brokerageRecovery: recovery,
    executionReconciliation: { status: "Ready", gatewayId: "alpaca", brokerDisplayName: "Alpaca", brokerHealthy: true, brokerConnected: true, matchedOpenOrderCount: 1, breakCount: 0, reconciledAt: "2026-10-05T15:30:03Z", detail: "Matched", breaks: [] },
    ...overrides
  };
}

// `brokerageEnvironment` defaults to undefined, so every test that does not set it stays on the
// fail-closed path (an unknown environment keeps the recovery block).
function panel(data: TradingOperatorReadiness | null, extra: Partial<Parameters<typeof BrokerageRecoveryPanel>[0]> = {}) {
  return <BrokerageRecoveryPanel readiness={data} fundAccountId={accountId} busy={false} error={null} onRecover={vi.fn().mockResolvedValue(undefined)} {...extra} />;
}

describe("BrokerageRecoveryPanel", () => {
  it("keeps compact execution warnings outside the recovery disclosure", () => {
    const state = readiness({
      warnings: ["Broker snapshot is stale."],
      liveOperationBlockers: ["Live approval outstanding."],
      brokerageRecovery: { ...recovery, status: "Blocked", blockingReasons: ["Reconcile fills."] }
    });
    render(panel(state, { variant: "row", showWarnings: true }));
    const reasons = screen.getByRole("list", { name: "Execution warnings" });
    expect(reasons).toBeVisible();
    expect(reasons).toHaveTextContent("Broker snapshot is stale.");
    expect(reasons).toHaveTextContent("Live approval outstanding.");
    expect(reasons).toHaveTextContent("Reconcile fills.");
  });

  it("shows scoped health, timestamp, amounts and currency without claiming overall live readiness", async () => {
    const { container } = render(panel(readiness()));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Brokerage evidence reconciled");
    expect(screen.getByText("Connected · healthy")).toBeInTheDocument();
    expect(screen.getByText("$1,250.00 (USD)")).toBeInTheDocument();
    expect(screen.getByText("$2,500.00 (USD)")).toBeInTheDocument();
    expect(screen.getByText("Oct 5, 2026, 15:30:02 UTC")).toBeInTheDocument();
    expect(screen.getByText(/Live operation also requires all trading readiness gates/)).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("lists each retained order awaiting broker evidence with its unconfirmed quantity and open question", () => {
    render(panel(readiness({
      brokerageRecovery: {
        ...recovery, status: "Blocked", detail: "Retained orders still require authoritative broker recovery.",
        blockingReasons: ["Retained orders still require authoritative broker recovery."],
        ordersAwaitingBrokerEvidence: [
          { orderId: "ord-lost-response", brokerOrderId: null, symbol: "AAPL", side: "Buy", quantity: 10, filledQuantity: 0, unconfirmedQuantity: 10, lastKnownStatus: "PendingNew", uncertainty: "SubmissionOutcome", detail: "The order was sent and no acknowledgement was retained.", strategyId: "mean-reversion", runId: "run-7", createdAt: "2026-10-05T15:29:00Z", lastUpdatedAt: null },
          { orderId: "ord-partial", brokerOrderId: "brk-88", symbol: "MSFT", side: "Sell", quantity: 250, filledQuantity: 100, unconfirmedQuantity: 150, lastKnownStatus: "PartiallyFilled", uncertainty: "WorkingOrderUnverified", detail: "Fills may have occurred that are not booked here.", strategyId: null, runId: null, createdAt: "2026-10-05T15:20:00Z", lastUpdatedAt: "2026-10-05T15:21:00Z" }
        ]
      }
    })));

    const table = screen.getByRole("table", { name: "Orders awaiting broker evidence" });
    const lost = within(table).getByText("ord-lost-response").closest("tr")!;
    expect(lost).toHaveTextContent("Submission not confirmed");
    expect(lost).toHaveTextContent("No acknowledgement retained");
    expect(lost).toHaveTextContent("10 / 10");
    expect(lost).toHaveTextContent("mean-reversion · run-7");
    const partial = within(table).getByText("ord-partial").closest("tr")!;
    expect(partial).toHaveTextContent("brk-88");
    expect(partial).toHaveTextContent("150 / 250");
    expect(partial).toHaveTextContent("Not verified since retained");
    expect(partial).toHaveTextContent("Manual");
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked");
  });

  it("distinguishes no orders awaiting evidence from an order book that could not be read", () => {
    const { unmount } = render(panel(readiness({ brokerageRecovery: { ...recovery, ordersAwaitingBrokerEvidence: [] } })));
    expect(screen.getByText("No retained order is waiting for broker evidence.")).toBeInTheDocument();
    unmount();

    render(panel(readiness({ brokerageRecovery: { ...recovery, ordersAwaitingBrokerEvidence: null } })));
    expect(screen.getByText("Retained orders could not be read. An empty list does not mean none are waiting.")).toBeInTheDocument();
  });

  it.each(["isComplete", "isFresh", "isConsistent"] as const)("blocks %s evidence even with a Ready server label", (field) => {
    render(panel(readiness({ brokerageRecovery: { ...recovery, portfolio: { ...recovery.portfolio!, [field]: false } } })));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked");
    expect(screen.queryByText("No unresolved order discrepancies.")).not.toBeInTheDocument();
  });

  it("retains local and broker order identities, partial-fill differences and impacted runs while disconnected", () => {
    const state = readiness();
    render(panel({ ...state,
      brokerageRecovery: { ...recovery, status: "Blocked", blockingReasons: ["Fill recovery required"], affectedRuns: [{ runId: "run-7", strategyId: "momentum", status: "Paused", detail: "Exposure changed after reconnect." }] },
      executionReconciliation: { ...state.executionReconciliation!, status: "Blocked", brokerConnected: false, breakCount: 1, breaks: [{ kind: "FillMismatch", description: "Partial fill changed after disconnect", localOrderId: "local-1", brokerOrderId: "broker-1", clientOrderId: "client-1", symbol: "AAPL", localValue: "Filled 2 of 10", brokerValue: "Filled 6 of 10" }] }
    }));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked");
    expect(screen.getByText("Disconnected")).toBeInTheDocument();
    const table = screen.getByRole("table", { name: "Local and broker order discrepancies" });
    for (const value of ["local-1", "broker-1", "client-1", "Filled 2 of 10", "Filled 6 of 10"]) {
      expect(within(table).getByText(value)).toBeInTheDocument();
    }
    expect(within(screen.getByRole("table", { name: "Affected strategy runs" })).getByText("run-7")).toBeInTheDocument();
  });

  it("keeps failed or pending recovery blocked while retaining evidence for investigation", () => {
    const { rerender } = render(panel(readiness(), { error: "Connection lost" }));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Synchronization unavailable: Connection lost");
    expect(screen.getByText("$1,250.00 (USD)")).toBeInTheDocument();
    rerender(panel(readiness(), { busy: true }));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked");
    expect(screen.getByRole("button", { name: "Reconciling…" })).toBeDisabled();
  });

  it("hides prior-account evidence and blocks missing recovery evidence", () => {
    const { rerender } = render(panel(readiness(), { fundAccountId: "22222222-2222-2222-2222-222222222222" }));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Current account recovery evidence is unavailable");
    expect(screen.queryByText("$1,250.00 (USD)")).not.toBeInTheDocument();
    expect(screen.queryByText(/PA-404/)).not.toBeInTheDocument();
    // No evidence for the selected account: no grid of "Unavailable" facts, one next step.
    expect(screen.queryByText("Unavailable")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Synchronize and reconcile" })).toBeEnabled();
    rerender(panel(null, { fundAccountId: undefined }));
    expect(screen.queryByRole("button", { name: "Synchronize and reconcile" })).not.toBeInTheDocument();
    expect(screen.getByText("Choose a fund account")).toBeInTheDocument();
    rerender(panel(readiness({ brokerageRecovery: { ...recovery, fundAccountId: null } })));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Current account recovery evidence is unavailable");
  });

  it("offers choosing an account as the single next step when none is in scope", async () => {
    const openScopePicker = vi.fn();
    const { container } = render(
      <ScopePickerOpenerProvider open={openScopePicker}>{panel(null, { fundAccountId: undefined, brokerageEnvironment: "paper" })}</ScopePickerOpenerProvider>
    );
    // Setup, not a failure: one neutral status that says live trading stays off.
    const status = screen.getByRole("status", { name: "Brokerage recovery readiness" });
    expect(status).toHaveTextContent("Choose a fund account");
    expect(status).toHaveTextContent("Live trading stays off until then.");
    expect(screen.getAllByRole("status", { name: "Brokerage recovery readiness" })).toHaveLength(1);
    expect(screen.queryByText(/recovery required/i)).not.toBeInTheDocument();
    expect(screen.queryByText("Unavailable")).not.toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
    expect(screen.getAllByRole("button")).toHaveLength(1);
    await userEvent.setup().click(screen.getByRole("button", { name: "Choose account" }));
    expect(openScopePicker).toHaveBeenCalledTimes(1);
    expect((await axe(container)).violations).toEqual([]);
  });

  it.each([
    ["live", "live"],
    ["unverified", "unknown"],
    ["unrecognized", "preview"],
    ["simulation", "simulation"],
    ["missing", undefined],
    ["blank", "  "]
  ] as const)("keeps live trading blocked with no account when the environment is %s", (_, brokerageEnvironment) => {
    render(panel(null, { fundAccountId: undefined, brokerageEnvironment }));
    const status = screen.getByRole("status", { name: "Brokerage recovery readiness" });
    expect(status).toHaveTextContent("Live trading blocked");
    expect(screen.getAllByRole("status", { name: "Brokerage recovery readiness" })).toHaveLength(1);
    // The account is still the next step; only the banner above it stays red.
    expect(screen.getByText("Choose a fund account")).toBeInTheDocument();
  });

  it("treats a live environment case-insensitively", () => {
    render(panel(null, { fundAccountId: undefined, brokerageEnvironment: " LIVE " }));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked");
  });

  it("keeps a synchronization error blocked in a paper environment with no account", () => {
    render(panel(null, { fundAccountId: undefined, brokerageEnvironment: "paper", error: "Connection lost" }));
    const status = screen.getByRole("status", { name: "Brokerage recovery readiness" });
    expect(status).toHaveTextContent("Live trading blocked");
    expect(status).toHaveTextContent("Synchronization unavailable: Connection lost");
  });

  it("keeps an account in scope on the recovery path in a paper environment", () => {
    render(panel(readiness({ brokerageRecovery: { ...recovery, status: "Blocked" } }), { brokerageEnvironment: "paper" }));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked");
  });

  it("collapses to a neutral setup row with the account picker as its action", async () => {
    const openScopePicker = vi.fn();
    const { container } = render(
      <TestMemoryRouter>
        <ScopePickerOpenerProvider open={openScopePicker}>
          {panel(null, { fundAccountId: undefined, brokerageEnvironment: "paper", variant: "row", reviewHref: "/trading#brokerage-recovery" })}
        </ScopePickerOpenerProvider>
      </TestMemoryRouter>
    );
    const row = screen.getByRole("region", { name: "Brokerage recovery" });
    expect(row).not.toHaveClass("border-l-danger");
    expect(row).not.toHaveTextContent("Live trading blocked");
    expect(within(row).getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("No fund account in scope");
    expect(within(row).queryByRole("link", { name: "Review brokerage recovery" })).not.toBeInTheDocument();
    await userEvent.setup().click(within(row).getByRole("button", { name: "Choose account" }));
    expect(openScopePicker).toHaveBeenCalledTimes(1);
    expect((await axe(container)).violations).toEqual([]);
  });

  it("keeps the Review link on the neutral setup row when no account picker is available", () => {
    render(
      <TestMemoryRouter>
        {panel(null, { fundAccountId: undefined, brokerageEnvironment: "paper", variant: "row", reviewHref: "/trading#brokerage-recovery" })}
      </TestMemoryRouter>
    );
    const row = screen.getByRole("region", { name: "Brokerage recovery" });
    expect(within(row).getByRole("status", { name: "Brokerage recovery readiness" }))
      .toHaveTextContent("No fund account in scope · brokerage recovery is checked per account; live trading stays off until one is chosen.");
    expect(row).not.toHaveTextContent("Live trading blocked");
    expect(within(row).queryByRole("button")).not.toBeInTheDocument();
    expect(within(row).getByRole("link", { name: "Review brokerage recovery" })).toHaveAttribute("href", "/trading#brokerage-recovery");
  });

  it("keeps the blocked row red for a live environment with no account", () => {
    render(
      <TestMemoryRouter>
        {panel(null, { fundAccountId: undefined, brokerageEnvironment: "live", variant: "row", reviewHref: "/trading#brokerage-recovery" })}
      </TestMemoryRouter>
    );
    const row = screen.getByRole("region", { name: "Brokerage recovery" });
    expect(row).toHaveClass("border-l-danger");
    expect(within(row).getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked — recovery required");
    expect(within(row).getByRole("link", { name: "Review brokerage recovery" })).toBeInTheDocument();
  });

  it("requests recovery once with a keyboard-operable command and clears blockage only after reconciled evidence arrives", async () => {
    const onRecover = vi.fn().mockResolvedValue(undefined);
    const { rerender } = render(panel(readiness({ brokerageRecovery: { ...recovery, status: "Blocked" } }), { onRecover }));
    const user = userEvent.setup();
    await user.tab();
    expect(screen.getByRole("button", { name: "Synchronize and reconcile" })).toHaveFocus();
    await user.keyboard("{Enter}");
    expect(onRecover).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked");
    rerender(panel(readiness(), { onRecover }));
    expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Brokerage evidence reconciled");
  });

  describe("inline account picker", () => {
    function inShell(node: ReactNode, select = vi.fn(), openScopePicker = vi.fn(), options = [{ id: accountId, label: "Main fund" }]) {
      return render(
        <TestMemoryRouter>
          <ScopePickerOpenerProvider open={openScopePicker}>
            <FundAccountScopeSelectionProvider value={{ options, select }}>
              {node}
            </FundAccountScopeSelectionProvider>
          </ScopePickerOpenerProvider>
        </TestMemoryRouter>
      );
    }

    it("replaces the empty state with an account picker in an explicit paper environment", async () => {
      const user = userEvent.setup();
      const select = vi.fn();
      const { container } = inShell(panel(null, { fundAccountId: undefined, brokerageEnvironment: "paper" }), select);

      const status = screen.getByRole("status", { name: "Brokerage recovery readiness" });
      expect(status).toHaveTextContent("Choose a fund account");
      expect(status).toHaveTextContent("Live trading stays off until then.");
      expect(screen.queryByText(/recovery required/i)).not.toBeInTheDocument();
      expect(screen.queryByRole("button", { name: "Choose account" })).not.toBeInTheDocument();

      const useAccount = screen.getByRole("button", { name: "Use account" });
      expect(useAccount).toBeDisabled();
      await user.type(screen.getByLabelText("Fund account"), "Main fund");
      await user.keyboard("{Enter}");
      await user.click(useAccount);
      expect(select).toHaveBeenCalledWith(accountId);
      expect((await axe(container)).violations).toEqual([]);
    });

    it("refuses an id Trading cannot use instead of silently ignoring it", async () => {
      const user = userEvent.setup();
      const select = vi.fn();
      inShell(panel(null, { fundAccountId: undefined, brokerageEnvironment: "paper" }), select, vi.fn(), [{ id: "not-a-guid", label: "Invalid retained account" }]);

      await user.type(screen.getByLabelText("Fund account"), "Invalid retained");
      await user.keyboard("{Enter}");
      await user.click(screen.getByRole("button", { name: "Use account" }));
      expect(select).not.toHaveBeenCalled();
      expect(screen.getByRole("alert")).toHaveTextContent("Not a fund account id.");
      expect(screen.getByLabelText("Fund account")).toHaveAttribute("aria-invalid", "true");
    });

    it("keeps All scope options one step away", async () => {
      const openScopePicker = vi.fn();
      inShell(panel(null, { fundAccountId: undefined, brokerageEnvironment: "paper" }), vi.fn(), openScopePicker);

      await userEvent.setup().click(screen.getByRole("button", { name: "All scope options" }));
      expect(openScopePicker).toHaveBeenCalledTimes(1);
    });

    it("points the setup row at the scope bar's account step on routes like Orders", () => {
      const select = vi.fn();
      inShell(panel(null, { fundAccountId: undefined, brokerageEnvironment: "paper", variant: "row", reviewHref: "/trading#brokerage-recovery" }), select);

      const row = screen.getByRole("region", { name: "Brokerage recovery" });
      expect(within(row).getByRole("status", { name: "Brokerage recovery readiness" }))
        .toHaveTextContent("No fund account in scope · brokerage recovery is checked per account; live trading stays off until one is chosen.");
      expect(row).not.toHaveTextContent("Live trading blocked");
      // The header scope bar carries the one account picker; the row has none of its own.
      expect(row).toHaveTextContent("Choose the account in the scope bar above.");
      expect(within(row).queryByRole("combobox")).not.toBeInTheDocument();
      expect(within(row).queryByRole("button")).not.toBeInTheDocument();
      expect(select).not.toHaveBeenCalled();
    });

    it("keeps a blocked Orders row blocked and never initiates recovery from it", () => {
      const onRecover = vi.fn();
      inShell(panel(null, { fundAccountId: undefined, brokerageEnvironment: "live", variant: "row", onRecover }), vi.fn());
      expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked");
      expect(screen.getByRole("region", { name: "Brokerage recovery" })).toHaveTextContent("Choose the account in the scope bar above.");
      expect(screen.queryByRole("combobox")).not.toBeInTheDocument();
      expect(onRecover).not.toHaveBeenCalled();
    });

    it.each([
      ["live", "live"],
      ["unknown", undefined]
    ] as const)("keeps the %s environment blocking while offering account selection", (_, brokerageEnvironment) => {
      inShell(panel(null, { fundAccountId: undefined, brokerageEnvironment }));

      expect(screen.getByRole("status", { name: "Brokerage recovery readiness" })).toHaveTextContent("Live trading blocked");
      expect(screen.getByRole("combobox", { name: "Fund account" })).toBeInTheDocument();
      expect(screen.getByRole("button", { name: "Use account" })).toBeDisabled();
    });
  });
});
