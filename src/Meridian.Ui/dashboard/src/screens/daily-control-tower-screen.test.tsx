import { accountingPayload } from "@/scenarios/accounting-payload";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { screen, waitFor, within } from "@testing-library/react";
import { useLocation } from "react-router-dom";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { buildAppShellViewState, type AppShellWorkspacePayload } from "@/app-shell.view-model";
import { buildWorkspaceAttentionCounts } from "@/lib/daily-control-tower";
import { TodayPaymentAmount } from "@/components/meridian/today-queue-parts";
import { DailyControlTowerScreen } from "@/screens/daily-control-tower-screen";
import { renderWithRouter } from "@/test/render";
import type { DataWorkspaceResponse, TradingWorkspaceResponse } from "@/types";
import { commandOperatorTriage, getOperatorTriageInbox, type OperatorTriageInbox, type OperatorTriageItem } from "@/lib/operator-inbox-triage";

import { resetSinceLastVisitCache, type SurfaceVisitServices } from "@/lib/since-last-visit";
vi.mock("@/lib/operator-inbox-triage", async (load) => ({ ...await load<typeof import("@/lib/operator-inbox-triage")>(), getOperatorTriageInbox: vi.fn(), commandOperatorTriage: vi.fn(), bulkAssignOperatorTriage: vi.fn() }));
vi.mock("@/lib/table-workbench", async (load) => ({ ...await load<typeof import("@/lib/table-workbench")>(), loadTableViews: vi.fn(async () => []), saveTableView: vi.fn() }));

// The shared host inbox: one blocker and one informational item, neither of which is a
// workspace signal, so the grid interleaves them by severity with the workspace rows.
const inboxBlocker: OperatorTriageItem = { workItemId: "cash-break", label: "Cash break triage", detail: "Cash break needs an owner.", workspace: "accounting", targetRoute: "/accounting/reconciliation", kind: "ReconciliationBreak",
  tone: "Critical", createdAt: "2026-05-14T18:00:00Z", ownerId: null, dueAt: null, version: 2, sourceVersion: 4, acknowledgedAt: null, snoozedUntil: null,
  capabilities: { canAssign: true, canAcknowledge: true, canSnooze: true, canUnsnooze: false, disabledReason: null }, activity: [] };
const inboxInfo: OperatorTriageItem = { ...inboxBlocker, workItemId: "pack-note", label: "Pack reviewer note", detail: "Reviewer left a note.", workspace: "reporting", targetRoute: "/reporting/report-packs", kind: null, tone: "Info", ownerId: "operator-1" };
const inboxResponse: OperatorTriageInbox = { asOf: "2026-05-14T21:30:00Z", actorId: "operator-1", items: [inboxBlocker, inboxInfo], persistenceAvailable: true, unavailableReason: null };

// A payload that produces a multi-row finance queue so row selection is
// observable: two trading work items plus one data-provider warning.
const payload: AppShellWorkspacePayload = {
  session: {
    displayName: "Ops Desk",
    role: "Operator",
    environment: "paper",
    activeWorkspace: "trading",
    commandCount: 7
  },
  overview: null,
  strategy: null,
  trading: {
    readiness: {
      asOf: "2026-05-14T21:30:00Z",
      overallStatus: "Blocked",
      readyForPaperOperation: false,
      acceptanceGates: [],
      activeSession: null,
      sessions: [],
      replay: null,
      controls: { circuitBreakerOpen: false },
      promotion: null,
      trustGate: null,
      brokerageSync: null,
      workItems: [
        {
          workItemId: "brokerage-sync",
          kind: "BrokerageSync",
          label: "Brokerage sync failed",
          detail: "Account sync failed after the last provider heartbeat.",
          tone: "Critical",
          createdAt: "2026-05-14T20:00:00Z",
          runId: null,
          fundAccountId: "fund-1",
          auditReference: "audit-1",
          workspace: "portfolio",
          targetRoute: "/portfolio/brokerage-sync",
          targetPageTag: "BrokerageSync"
        },
        {
          workItemId: "report-pack",
          kind: "ReportPackApproval",
          label: "Report pack approval waiting",
          detail: "Monthly board pack still needs an operator sign-off.",
          tone: "Warning",
          createdAt: "2026-05-14T21:00:00Z",
          runId: "run-1",
          fundAccountId: null,
          auditReference: "audit-2",
          workspace: "reporting",
          targetRoute: "/reporting/report-packs",
          targetPageTag: "ReportPackApproval"
        }
      ],
      warnings: []
    }
  } as unknown as TradingWorkspaceResponse,
  portfolio: null,
  data: {
    providers: [
      {
        provider: "Alpaca",
        status: "Warning",
        capability: "paper",
        latency: "120ms",
        note: "Paper endpoint returned intermittent quote gaps.",
        recommendedAction: "Review paper provider posture."
      }
    ],
    backfills: [],
    exports: []
  } as unknown as DataWorkspaceResponse,
  accounting: null,
  reporting: null,
  workflowSummary: null
};

function renderScreen({
  refreshing = false,
  search = "?symbol=MSFT",
  source = payload,
  visitServices
}: {
  refreshing?: boolean;
  search?: string;
  source?: AppShellWorkspacePayload;
  visitServices?: Partial<SurfaceVisitServices>;
} = {}) {
  const shell = buildAppShellViewState({
    pathname: "/",
    search,
    loading: false,
    error: null,
    workspaceErrors: {},
    payload: source
  });
  return renderWithRouter(
    <DailyControlTowerScreen
      viewModel={shell.workflowContinuity}
      trustStrip={shell.trustStrip}
      attention={shell.attention}
      refreshing={refreshing}
      visitServices={visitServices}
    />
  );
}

function gridRowKeys() {
  const grid = screen.getByRole("treegrid", { name: "Today queue" });
  return [...grid.querySelectorAll<HTMLElement>("tbody tr[data-dense-row-id]")].map((row) => row.dataset.denseRowId);
}

async function renderLoaded(options: Parameters<typeof renderScreen>[0] = {}) {
  const result = renderScreen(options);
  await screen.findByRole("row", { name: "Cash break triage" });
  return result;
}

it("lists the same case once across casework, run summary and inbox, with review severity and retained evidence", async () => {
  const item: OperatorTriageItem = { ...inboxBlocker, tone: "Warning", ownerId: "operator-1",
    runId: "run-42", breakId: "run-42:cash", dueAt: "2026-06-01T18:00:00Z" };
  vi.mocked(getOperatorTriageInbox).mockResolvedValue({ ...inboxResponse, items: [item] });
  const buildShell = (inboxItems: OperatorTriageItem[]) => buildAppShellViewState({
    pathname: "/today", loading: false, error: null, workspaceErrors: {}, inboxItems, dataProvenance: "real",
    payload: {
      ...payload, trading: null,
      data: { ...payload.data!, providers: [{ ...payload.data!.providers[0], status: "Healthy" }] },
      accounting: { ...accountingPayload, cashFlow: { ...accountingPayload.cashFlow!, tone: "success" } }
    }
  });
  expect(buildShell([{ ...item, snoozedUntil: new Date(Date.now() + 60_000).toISOString() }]).attention.clear).toBe(true);
  expect(buildShell([{ ...item, tone: "Critical" }]).attention).toMatchObject({ statusLabel: "Blocked", moreCount: 0 });
  const shell = buildShell([item]);
  expect(shell.attention.items).toHaveLength(1);
  expect(shell.attention).toMatchObject({ title: "Amount difference: Cash variance over tolerance", statusLabel: "Review", moreCount: 0 });
  expect(buildWorkspaceAttentionCounts(shell.workflowContinuity, [item])).toMatchObject({
    total: 1, byWorkspace: { accounting: 1 }, bySource: { workspace: 0, inbox: 1 }
  });
  renderWithRouter(<DailyControlTowerScreen viewModel={shell.workflowContinuity} trustStrip={shell.trustStrip} attention={shell.attention} />);
  await waitFor(() => expect(gridRowKeys()).toEqual(["inbox:cash-break"]));
  const row = screen.getByRole("row", { name: "Amount difference: Cash variance over tolerance" });
  // The amount, its currency and the account come from the case; none of them is guessed.
  expect(within(row).getByTestId("today-break-facts")).toHaveTextContent("+500.00 USD");
  expect(within(row).getByTestId("today-break-facts")).toHaveTextContent("Account not recorded");
  expect(row).toHaveTextContent("Casework · Run summary · Shared inbox");
  expect(row).toHaveTextContent("Review");
  expect(row).not.toHaveTextContent("Blocked");
  expect(row).toHaveTextContent("operator-1");
  expect(within(row).getByRole("link")).toHaveAttribute("href", "/accounting/reconciliation?reconciliationRun=run-42&reconciliationBreak=run-42%3Acash");
  expect(screen.getByText("Case updated 2026-01-01 00:00 UTC")).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Assign" })).toBeEnabled();
});

it("opens each payment another operator started in one click, with no entity ID to type", async () => {
  const payment = (id: string, entityId: string, amount: OperatorTriageItem["amount"]): OperatorTriageItem => ({
    ...inboxBlocker, workItemId: `payment-approval-${id.repeat(32)}`, kind: "PaymentApproval", tone: "Warning", workspace: "Accounting",
    label: `Payment ${id}`, detail: "Started by maker.", targetRoute: `/accounting/approvals?entityId=${entityId}`, amount
  });
  const entities = ["9c2e4b7a-1d3f-4a58-8b6c-0e5f7a9d1c24", "5a3c8e1f-9d2b-4f66-8e4c-3b7d8f0a2c15"];
  vi.mocked(getOperatorTriageInbox).mockResolvedValue({ ...inboxResponse, items: [
    payment("a", entities[0], { value: 2500, valueExact: "2500", currency: "USD" }), payment("b", entities[1], null)
  ] });
  renderScreen();
  for (const [index, name] of ["Payment a", "Payment b"].entries()) {
    const row = await screen.findByRole("row", { name });
    expect(within(row).getByRole("link", { name: `Open ${name} in its workspace` })).toHaveAttribute("href", `/accounting/approvals?entityId=${entities[index]}`);
  }
  const amounts = renderWithRouter(<><TodayPaymentAmount amount={{ value: "2500", currency: "USD" }} /><TodayPaymentAmount amount={null} /></>);
  expect(amounts.container).toHaveTextContent("2,500.00 USDAmount not known");
});

describe("DailyControlTowerScreen new since you last looked", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    resetSinceLastVisitCache();
    window.sessionStorage.clear();
  });

  it("marks inbox items created or changed after the viewer's previous visit", async () => {
    vi.mocked(getOperatorTriageInbox).mockResolvedValue({
      ...inboxResponse,
      items: [
        { ...inboxBlocker, activity: [{ commandId: "c-1", action: "Acknowledge", actorId: "operator-2", reason: "Looking", occurredAt: "2026-05-14T19:30:00Z" }] },
        { ...inboxInfo, createdAt: "2026-05-14T20:30:00Z" }
      ]
    } as OperatorTriageInbox);
    const visit = { surface: "today-queue", visitedAt: "2026-05-14T21:30:00Z", previousVisitAt: "2026-05-14T19:00:00Z" };
    const record = vi.fn(async () => visit);
    renderScreen({ search: "?symbol=MSFT", visitServices: { record, read: record } });
    await screen.findByRole("row", { name: "Cash break triage" });
    expect(record).toHaveBeenCalledWith("today-queue");
    expect(await screen.findByTestId("today-since-last-visit")).toHaveTextContent(/2 new and 1 updated since your last visit \(May 14, 2026, 19:00 UTC\)/);
    const blockerRow = screen.getByRole("row", { name: "Cash break triage" });
    expect(blockerRow.querySelector("[data-since-last-visit='updated']")).not.toBeNull();
    // The workspace signal observed at 20:00 is new as well; one observed earlier is not marked.
    expect(document.querySelectorAll("[data-since-last-visit='new']").length).toBe(2);
  });

  it("offers what changed in the books only when there is an earlier visit, and never counts it", async () => {
    vi.mocked(getOperatorTriageInbox).mockResolvedValue(inboxResponse);
    const first = vi.fn(async () => ({ surface: "today-queue", visitedAt: "2026-05-14T21:30:00Z", previousVisitAt: null }));
    const view = renderScreen({ visitServices: { record: first, read: first } });
    expect(await screen.findByTestId("today-since-last-visit")).toHaveTextContent(/first recorded visit/);
    expect(screen.queryByTestId("today-books-brief")).toBeNull();
    await screen.findByRole("row", { name: "Cash break triage" });
    const count = screen.getByTestId("today-attention-count").textContent;
    view.unmount();

    resetSinceLastVisitCache();
    window.sessionStorage.clear();
    const later = vi.fn(async () => ({ surface: "today-queue", visitedAt: "2026-05-14T21:30:00Z", previousVisitAt: "2026-05-14T19:00:00Z" }));
    renderScreen({ visitServices: { record: later, read: later } });
    const brief = await screen.findByTestId("today-books-brief");
    expect(brief).toHaveTextContent("What changed in your books since May 14, 2026, 19:00 UTC");
    expect(brief).not.toHaveAttribute("open");
    await screen.findByRole("row", { name: "Cash break triage" });
    expect(screen.getByTestId("today-attention-count")).toHaveTextContent(count!);
  });
});

describe("DailyControlTowerScreen", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(getOperatorTriageInbox).mockResolvedValue(inboxResponse);
  });

  it("renders the ranked queue and opens on the first thing to decide", async () => {
    await renderLoaded();

    expect(
      screen.getByRole("heading", { name: "What needs an operator decision now" })
    ).toBeInTheDocument();

    // A decision comes before a failed sync of the same severity, and Today opens on it.
    expect(screen.getByRole("row", { name: "Cash break triage" })).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("region", { name: "Cash break triage triage detail" })).toBeInTheDocument();
    expect(gridRowKeys()).toEqual(["inbox:cash-break", "workspace:work-item:report-pack",
      "workspace:work-item:brokerage-sync", "workspace:provider:Alpaca"]);
    expect([...document.querySelectorAll("[data-row-group]")].map((heading) => heading.textContent))
      .toEqual(["Decide · 1", "Waiting for approval · 1", "Not working · 2"]);
    const confidence = screen.getByLabelText("Daily control tower confidence");
    // One count, with its rule stated once: 3 workspace signals + the inbox blocker; the
    // informational inbox note is not counted.
    expect(screen.getByTestId("today-attention-count")).toHaveTextContent("4 need attention · blocked + action, excluding snoozed and setup not started");
    expect(confidence).not.toHaveTextContent(/workspace signals? in the queue/);
    // No stray evidence line above the queue; the selected item says why it is ranked where it is.
    expect(confidence).not.toHaveTextContent("Selected evidence");
    expect(screen.getByTestId("today-rank-reason")).toHaveTextContent("Ranked 1 of 1 in Decide. Sorted by severity (blocked), then oldest first: the only blocked item.");
    expect(screen.queryByLabelText("Daily control tower decision drivers")).not.toBeInTheDocument();
    expect(screen.queryByLabelText("Daily control tower trust posture")).not.toBeInTheDocument();
  });

  it("offers Assigned to me on every source and says why workspace signals leave the list", async () => {
    await renderLoaded();
    const user = userEvent.setup();
    // "Assigned to me" is the Owner switch's own-items choice.
    await user.selectOptions(screen.getByRole("combobox", { name: "Owner" }), "mine");
    const grid = screen.getByRole("treegrid", { name: "Today queue" });
    expect(grid.querySelectorAll('tbody tr[data-dense-row-id^="workspace:"]')).toHaveLength(0);
    expect(screen.getByText("Workspace signals have no owner, so Assigned to me hides them.")).toBeInTheDocument();
  });

  it("keeps the seeded read-only inbox notice out of the normal view while its actions stay disabled", async () => {
    vi.mocked(getOperatorTriageInbox).mockResolvedValue({
      ...inboxResponse,
      persistenceAvailable: false,
      unavailableReason: "Seeded read-only inbox. Use a configured shared host for durable triage actions."
    });
    await renderLoaded();

    expect(screen.queryByText(/read-only inbox/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole("row", { name: "Cash break triage" }));
    expect(screen.getByRole("button", { name: "Assign" })).toBeDisabled();
    expect(screen.getByRole("treegrid", { name: "Today queue" })).toBeInTheDocument();
  });

  it("interleaves workspace signals and shared-inbox items in one grid with a Source column", async () => {
    const shell = buildAppShellViewState({
      pathname: "/",
      search: "?symbol=MSFT",
      loading: false,
      error: null,
      workspaceErrors: {},
      payload
    });
    const { total } = buildWorkspaceAttentionCounts(shell.workflowContinuity);
    expect(total).toBeGreaterThan(0);
    const { container } = await renderLoaded();

    const user = userEvent.setup();
    // One grid under the one Queue heading; the default view lists exactly the counted items.
    const grid = screen.getByRole("treegrid", { name: "Today queue" });
    expect(screen.getByRole("region", { name: "Queue" })).toContainElement(grid);
    expect(screen.getAllByRole("treegrid")).toHaveLength(1);
    expect(grid.querySelectorAll('tbody tr[data-dense-row-id^="workspace:"]')).toHaveLength(total);
    expect(grid.querySelectorAll('tbody tr[data-dense-row-id^="inbox:"]')).toHaveLength(1);
    expect(within(grid).getByRole("columnheader", { name: "Source" })).toBeInTheDocument();
    expect(screen.getByRole("row", { name: "Brokerage sync failed" })).toHaveTextContent("Workspace signal");
    expect(screen.getByRole("row", { name: "Cash break triage" })).toHaveTextContent("Shared inbox");
    // No row has an owner, so the Owner column says so once instead of on every row.
    expect(within(grid).queryByRole("columnheader", { name: "Owner" })).not.toBeInTheDocument();
    expect(screen.getByText("Owner: no item is assigned")).toBeInTheDocument();

    // Decisions first, then approvals, then what is not working, whichever source each came from.
    const keys = gridRowKeys();
    expect(keys[0]).toBe("inbox:cash-break");
    expect(keys.slice(1, 4).every((key) => key?.startsWith("workspace:"))).toBe(true);
    expect(keys).toHaveLength(total + 1);

    // Source filter counts are views of the one count: they add up to the total, which is the
    // row count on screen and the count the sidebar shows beside Today for the same inbox.
    const source = screen.getByRole("tablist", { name: "Queue source" });
    expect(within(source).getByRole("tab", { name: /Workspace signals/ })).toHaveTextContent(String(total));
    expect(within(source).getByRole("tab", { name: /Shared inbox/ })).toHaveTextContent("1");
    expect(within(source).getByRole("tab", { name: /^All/ })).toHaveTextContent(String(total + 1));
    expect(buildWorkspaceAttentionCounts(shell.workflowContinuity, inboxResponse.items).total).toBe(total + 1);
    expect(screen.queryByText(/sidebar badges count/)).not.toBeInTheDocument();
    expect(container.querySelector("[data-today-inbox-state]")).toHaveAttribute("data-today-inbox-state", "ready");
    expect(screen.getByRole("group", { name: "Inbox filters" })).toHaveTextContent("All authorized accounts");
    expect(screen.getByRole("group", { name: "Inbox filters" })).not.toHaveTextContent(/inbox items/);

    // "All items" adds the informational note after the counted rows; the counts do not move.
    await user.selectOptions(screen.getByRole("combobox", { name: "Show" }), "all");
    expect(gridRowKeys()[1]).toBe("inbox:pack-note");
    expect(within(source).getByRole("tab", { name: /^All/ })).toHaveTextContent(String(total + 1));
    await user.selectOptions(screen.getByRole("combobox", { name: "Show" }), "active");

    const results = await axe(container);
    expect(results.violations).toEqual([]);
  });

  it("filters rows of the one grid by source", async () => {
    const user = userEvent.setup();
    await renderLoaded();
    const source = screen.getByRole("tablist", { name: "Queue source" });

    await user.click(within(source).getByRole("tab", { name: /Shared inbox/ }));
    expect(gridRowKeys()).toEqual(["inbox:cash-break"]);
    expect(screen.getByRole("row", { name: "Cash break triage" })).toHaveAttribute("aria-selected", "true");
    expect(screen.getByRole("region", { name: "Cash break triage triage detail" })).toBeInTheDocument();

    await user.click(within(source).getByRole("tab", { name: /Workspace signals/ }));
    expect(gridRowKeys().every((key) => key?.startsWith("workspace:"))).toBe(true);
    expect(screen.queryByRole("group", { name: "Inbox filters" })).not.toBeInTheDocument();
    expect(screen.getByRole("region", { name: /Report pack approval waiting evidence summary/i })).toBeInTheDocument();

    await user.click(within(source).getByRole("tab", { name: /^All/ }));
    expect(gridRowKeys()).toHaveLength(4);
  });

  it("keeps inbox triage on inbox rows and an unconfirmed command across source filtering", async () => {
    const user = userEvent.setup();
    vi.mocked(commandOperatorTriage).mockRejectedValueOnce(new Error("connection interrupted"))
      .mockResolvedValueOnce({ status: "Applied", workItemId: inboxBlocker.workItemId, replayed: true });
    await renderLoaded({ search: "" });

    await user.click(screen.getByRole("row", { name: "Cash break triage" }));
    const detail = screen.getByRole("region", { name: "Cash break triage triage detail" });
    expect(screen.queryByRole("region", { name: /evidence summary/i })).not.toBeInTheDocument();
    // Blockers are never snoozed; the route stays reachable from the grid and the rail.
    expect(within(detail).getByRole("button", { name: "Snooze" })).toBeDisabled();
    expect(screen.getByRole("link", { name: "Open Cash break triage in its workspace" })).toHaveAttribute("href", "/accounting/reconciliation");

    await user.click(within(detail).getByRole("button", { name: "Acknowledge" }));
    await user.type(screen.getByLabelText("Reason"), "Investigation started");
    await user.click(screen.getByRole("button", { name: "Apply triage action" }));
    expect(await screen.findByRole("button", { name: "Retry same command" })).toBeEnabled();

    // Filtering the inbox rows out of the grid keeps the unconfirmed command and its retry.
    const source = screen.getByRole("tablist", { name: "Queue source" });
    await user.click(within(source).getByRole("tab", { name: /Workspace signals/ }));
    expect(screen.queryByRole("row", { name: "Cash break triage" })).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Retry same command" }));
    await waitFor(() => expect(commandOperatorTriage).toHaveBeenCalledTimes(2));
    expect(vi.mocked(commandOperatorTriage).mock.calls[0][0]).toBe("cash-break");
    expect(vi.mocked(commandOperatorTriage).mock.calls[1][1]).toEqual(vi.mocked(commandOperatorTriage).mock.calls[0][1]);
  });

  it("bulk-assigns checked inbox rows and offers no checkbox on workspace rows", async () => {
    const user = userEvent.setup();
    await renderLoaded();
    expect(within(screen.getByRole("row", { name: "Brokerage sync failed" })).queryByRole("checkbox")).not.toBeInTheDocument();
    await user.click(screen.getByRole("checkbox", { name: "Select Cash break triage for bulk actions" }));
    await user.click(screen.getByRole("button", { name: "Assign 1 selected" }));
    expect(screen.getByRole("dialog")).toHaveAccessibleName("Assign 1 selected items");
  });

  it("assigns the selected inbox row from the keyboard and moves j/k across both sources", async () => {
    const user = userEvent.setup();
    await renderLoaded();
    screen.getByRole("row", { name: "Cash break triage" }).focus();
    await user.keyboard("j");
    // j steps over the group heading to the next row.
    await waitFor(() => expect(screen.getByRole("row", { name: "Report pack approval waiting" })).toHaveFocus());
    // The evidence rail follows a workspace row; the triage rail follows an inbox row.
    expect(screen.getByRole("region", { name: /Report pack approval waiting evidence summary/i })).toBeInTheDocument();
    await user.keyboard("k");
    await waitFor(() => expect(screen.getByRole("row", { name: "Cash break triage" })).toHaveFocus());
    await user.keyboard("a");
    expect(screen.getByRole("dialog")).toHaveAccessibleName("Assign item");
    expect(screen.getByRole("dialog")).toHaveTextContent("Cash break triage");
  });

  it("identifies the selected account alongside shared items in the inbox", async () => {
    const fundAccountId = "10000000-0000-0000-0000-000000000001";
    await renderLoaded({ search: `?fundAccountId=${fundAccountId}` });
    expect(screen.getByRole("group", { name: "Inbox filters" })).toHaveTextContent("Selected account and shared items");
  });

  it("withholds a zero count and all-clear message when the only queue source fails", async () => {
    vi.mocked(getOperatorTriageInbox).mockRejectedValue(new Error("Forbidden"));
    renderScreen({ source: { ...payload, trading: null, data: null } });
    await screen.findByRole("alert");
    expect(screen.getByTestId("today-attention-count")).toHaveTextContent("Queue count incomplete");
    expect(screen.getByText("The shared inbox is unavailable.")).toBeInTheDocument();
    expect(screen.queryByText(/Nothing needs attention|No loaded items need attention|All clear/i)).not.toBeInTheDocument();
  });

  it("keeps workspace signals when the shared inbox fails, and storage-unavailable actions disabled", async () => {
    vi.mocked(getOperatorTriageInbox).mockRejectedValue(new Error("Forbidden"));
    const { container, unmount } = renderScreen();
    const failure = await screen.findByRole("alert");
    expect(failure).toHaveTextContent("Inbox triage is unavailable. Workspace signals in this queue are unaffected");
    expect(gridRowKeys()).toHaveLength(3);
    expect(container.querySelector("[data-today-inbox-state]")).toHaveAttribute("data-today-inbox-state", "unavailable");
    expect(screen.getByTestId("today-attention-count")).toHaveTextContent("3 need attention · blocked + action, excluding snoozed and setup not started · shared inbox unavailable");
    unmount();

    vi.mocked(getOperatorTriageInbox).mockResolvedValue({ ...inboxResponse, persistenceAvailable: false, unavailableReason: "Production triage storage is unavailable." });
    const user = userEvent.setup();
    await renderLoaded();
    expect(screen.getByRole("alert")).toHaveTextContent("Production triage storage is unavailable");
    await user.selectOptions(screen.getByRole("combobox", { name: "Show" }), "all");
    await user.click(screen.getByRole("row", { name: "Pack reviewer note" }));
    expect(screen.getByRole("button", { name: "Acknowledge" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Assign" })).toBeDisabled();
  });

  it("states the workstation status in one line that names only the open issues", () => {
    renderScreen();

    const status = screen.getByRole("region", { name: "Workstation status" });
    const line = within(status).getByTestId("status-row-issues");
    const priority = screen.getByRole("region", { name: "Priority decision" });
    expect(within(priority).getAllByRole("link").filter((link) => !link.closest("details"))).toHaveLength(1);
    expect(priority.querySelectorAll('[data-testid="status-row-issues"]')).toHaveLength(1);
    expect(line).toHaveTextContent("Blocked");
    expect(line).toHaveTextContent("Decisions:");
    expect(line).toHaveTextContent("Brokerage sync failed · 2 more");
    expect(line).toHaveTextContent("Providers:");
    expect(line).toHaveTextContent("1 warning");
    // This shell never confirmed its provenance, which is an issue in its own right.
    expect(line).toHaveTextContent("Provenance:");
    expect(line).toHaveTextContent("UNKNOWN");
    // Ready signals are not listed in the line; they are behind Details.
    expect(line).not.toHaveTextContent("Workspace data");
    expect(status.querySelector("details")).not.toHaveAttribute("open");
    expect(status).toHaveTextContent("Workspace data");
  });

  it("matches the masthead attention state for the same data", () => {
    const shell = buildAppShellViewState({
      pathname: "/",
      search: "?symbol=MSFT",
      loading: false,
      error: null,
      workspaceErrors: {},
      payload
    });
    renderScreen();

    expect(shell.attention.tone).toBe("blocked");
    expect(shell.attention.title).toBe("Brokerage sync failed");
    const headline = screen.getByRole("region", { name: "Priority decision" });
    expect(headline).toHaveTextContent("Brokerage sync failed");
    expect(headline).toHaveTextContent("Blocked");
    expect(screen.getByRole("region", { name: "Workstation status" })).toHaveAttribute("data-status-tone", "blocked");
  });

  it("exposes provider remediation with the status row and leaves scope and refresh to the header", () => {
    renderScreen({ search: "" });

    const status = screen.getByRole("region", { name: "Workstation status" });
    expect(within(status).getByRole("link", { name: "Open provider health" }))
      .toHaveAttribute("href", "/data/providers");

    // Scope is chosen in the header scope bar and refresh is the header's one button.
    expect(screen.queryByRole("button", { name: /operating scope|scope filter/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /refresh/i })).not.toBeInTheDocument();
  });

  it("preserves compatible operating scope in provider recovery", () => {
    renderScreen({ search: "?symbol=MSFT" });

    const status = screen.getByRole("region", { name: "Workstation status" });
    expect(within(status).getByRole("link", { name: "Open provider health" }))
      .toHaveAttribute("href", "/data/providers?symbol=MSFT");
  });

  it("updates the evidence pane in place when another queue row is selected", async () => {
    const user = userEvent.setup();
    renderScreen();

    const reportPackRow = screen.getByRole("row", {
      name: "Report pack approval waiting"
    });
    await user.click(screen.getByRole("row", { name: "Brokerage sync failed" }));
    expect(reportPackRow).not.toHaveAttribute("aria-selected", "true");
    const initial = screen.getByRole("region", { name: /Brokerage sync failed evidence summary/i });
    expect(within(initial).getByRole("status")).toHaveTextContent("2026-05-14 20:00 UTC");
    expect(initial).toHaveTextContent("audit-1");
    expect(initial).not.toHaveTextContent("audit-2");

    await user.click(reportPackRow);

    // Selection moved without navigating away: the evidence region now reflects
    // the clicked row, and the pressed state follows it.
    expect(reportPackRow).toHaveAttribute("aria-selected", "true");
    const report = screen.getByRole("region", { name: /Report pack approval waiting evidence summary/i });
    expect(within(report).getByRole("status")).toHaveTextContent("2026-05-14 21:00 UTC");
    expect(report).toHaveTextContent("audit-2");
    expect(report).not.toHaveTextContent("audit-1");
    expect(report).not.toHaveTextContent("20:00 UTC");
    expect(
      screen.getByRole("row", { name: "Brokerage sync failed" })
    ).not.toHaveAttribute("aria-selected", "true");

    await user.click(screen.getByRole("row", { name: "Alpaca provider warning" }));
    const provider = screen.getByRole("region", { name: /Alpaca provider warning evidence summary/i });
    expect(within(provider).getByRole("status")).toHaveTextContent("No timestamped evidence is linked yet");
    expect(provider).not.toHaveTextContent(/audit-1|audit-2|21:00 UTC/);
    expect(provider).toHaveTextContent("No evidence packet linked");
  });

  it("shows the combined ranked queue without a scope selection", async () => {
    await renderLoaded({ search: "" });
    await userEvent.setup().selectOptions(screen.getByRole("combobox", { name: "Show" }), "all");
    expect(screen.queryByRole("region", { name: "Choose Control Tower scope" })).not.toBeInTheDocument();
    expect(screen.getByRole("treegrid", { name: "Today queue" })).toBeInTheDocument();
    // The header scope bar states the scope; Today does not repeat it.
    expect(screen.getByLabelText("Daily control tower confidence")).not.toHaveTextContent("All authorized scopes");
    expect(screen.getByRole("columnheader", { name: "Workspace" })).toBeInTheDocument();
    // Owner is tracked for inbox rows only; workspace signals say so rather than inventing one.
    expect(screen.getByRole("columnheader", { name: "Owner" })).toBeInTheDocument();
    expect(screen.getByRole("row", { name: "Brokerage sync failed" })).toHaveTextContent("Not tracked");
    expect(screen.getByRole("row", { name: "Pack reviewer note" })).toHaveTextContent("operator-1");
  });

  it("supports keyboard selection and detail focus through the shared dense-row contract", async () => {
    const user = userEvent.setup();
    renderScreen();

    const leadingRow = screen.getByRole("row", { name: "Report pack approval waiting" });
    leadingRow.focus();
    await user.keyboard("{ArrowDown}{ArrowDown}");

    const providerRow = screen.getByRole("row", { name: "Alpaca provider warning" });
    expect(providerRow).toHaveAttribute("aria-selected", "true");
    providerRow.focus();
    await user.keyboard("{Enter}");
    await waitFor(() => {
      expect(screen.getByRole("region", { name: /Alpaca provider warning evidence summary/i })).toHaveFocus();
    });

    await user.keyboard("{Escape}");
    expect(screen.getByRole("row", { name: "Alpaca provider warning" })).toHaveFocus();
  });

  it("reveals secondary proof only when the operator expands more evidence", async () => {
    const user = userEvent.setup();
    renderScreen();

    const disclosure = screen.getByText("More evidence").closest("details");
    expect(disclosure).not.toHaveAttribute("open");

    await user.click(screen.getByText("More evidence"));

    expect(disclosure).toHaveAttribute("open");
    expect(disclosure).toHaveTextContent("Audit Trail");
    expect(disclosure).toHaveTextContent("Evidence Packet");
  });

  it("shows the leading action once outside the ranked queue", () => {
    renderScreen();

    const priorityPanel = screen.getByRole("region", { name: "Priority decision" });
    expect(within(priorityPanel as HTMLElement).getAllByRole("link").filter((link) => !link.closest("details"))).toHaveLength(1);
  });

  it("has no accessibility violations", async () => {
    const { container } = renderScreen();
    const results = await axe(container);
    expect(results.violations).toEqual([]);
  });
});


function TodayLocationProbe() {
  const location = useLocation();
  return <output data-testid="today-location">{location.search}{location.hash}</output>;
}

describe("Today source URL state", () => {
  it("restores the unified Source filter and preserves operating scope and anchor when changing it", async () => {
    const user = userEvent.setup();
    vi.mocked(getOperatorTriageInbox).mockResolvedValue(inboxResponse);
    const shell = buildAppShellViewState({ pathname: "/today", search: "?symbol=MSFT", loading: false, error: null, workspaceErrors: {}, payload });
    renderWithRouter(<><DailyControlTowerScreen viewModel={shell.workflowContinuity} trustStrip={shell.trustStrip} attention={shell.attention} /><TodayLocationProbe /></>, { initialEntries: ["/today?symbol=MSFT&source=inbox#evidence"] });
    const source = screen.getByRole("tablist", { name: "Queue source" });
    expect(within(source).getByRole("tab", { name: /Shared inbox/ })).toHaveAttribute("aria-selected", "true");
    expect(await screen.findByRole("row", { name: "Cash break triage" })).toBeInTheDocument();
    expect(screen.queryByRole("row", { name: "Report pack approval waiting" })).not.toBeInTheDocument();
    await user.click(within(source).getByRole("tab", { name: /Workspace signals/ }));
    expect(screen.getByTestId("today-location")).toHaveTextContent("?symbol=MSFT&source=workspace#evidence");
    expect(screen.queryByRole("row", { name: "Cash break triage" })).not.toBeInTheDocument();
    await user.click(within(source).getByRole("tab", { name: /^All/ }));
    expect(screen.getByTestId("today-location")).toHaveTextContent("?symbol=MSFT#evidence");
  });
});

it("keeps severity counts separate from source totals and navigates within the filtered queue", async () => {
  const user = userEvent.setup();
  await renderLoaded();
  const total = screen.getByTestId("today-attention-count").textContent;
  const filters = within(screen.getByRole("group", { name: "Filter matching items by severity" }));
  await user.click(filters.getByRole("button", { name: /^Blocked / }));
  expect(gridRowKeys().length).toBeGreaterThan(0);
  expect(gridRowKeys().length).toBeLessThan(4);
  expect(screen.getByTestId("today-attention-count").textContent).toBe(total);
  await user.click(filters.getByRole("button", { name: "All severities 4" }));
  const first = document.querySelector("#daily-control-tower-queue [aria-selected=true]");
  expect(first).not.toBeNull();
  await user.click(screen.getByRole("button", { name: "Next item" }));
  expect(first).not.toHaveAttribute("aria-selected", "true");
  expect(document.querySelector("#daily-control-tower-queue [aria-selected=true]")).not.toBeNull();
  await user.click(screen.getByRole("button", { name: "Previous item" }));
  expect(first).toHaveAttribute("aria-selected", "true");
});

it("lists integrations nobody set up in a closed list and never counts them", async () => {
  vi.mocked(getOperatorTriageInbox).mockResolvedValue({ ...inboxResponse, items: [] });
  const providers = [
    { provider: "alpaca", displayName: "Alpaca", status: "Blocked", capability: "", latency: "", note: "Verification failed." },
    ...["NetSuite", "QuickBooks", "Xero"].map((name) => ({ provider: name.toLowerCase(), providerId: name.toLowerCase(), displayName: name,
      status: "Blocked", capability: "", latency: "", note: "", recommendedAction: "Add credentials.", setupNotStarted: true }))
  ];
  const source = { ...payload, trading: null, data: { providers, backfills: [], exports: [] } as unknown as DataWorkspaceResponse };
  const shell = buildAppShellViewState({ pathname: "/", loading: false, error: null, workspaceErrors: {}, payload: source, dataProvenance: "real" });
  // The provider that was set up and then failed stays a problem; the other three are not.
  expect(buildWorkspaceAttentionCounts(shell.workflowContinuity)).toMatchObject({ total: 1, byWorkspace: { data: 1 } });
  expect(shell.attention).toMatchObject({ title: "Alpaca provider blocked", moreCount: 0 });
  expect(shell.trustStrip.items.find((item) => item.id === "providers")).toMatchObject({ value: "1 blocked" });

  renderScreen({ source });
  await waitFor(() => expect(gridRowKeys()).toEqual(["workspace:provider:alpaca"]));
  expect(screen.getByTestId("today-attention-count")).toHaveTextContent("1 needs attention");
  const setup = screen.getByTestId("today-setup");
  expect(setup).not.toHaveAttribute("open");
  expect(within(setup).getByText("Setup you have not started · 3")).toBeInTheDocument();
  expect(within(setup).getByText("NetSuite not set up")).toBeInTheDocument();
});

it("is all clear when the only listed providers were never set up", () => {
  const source = { ...payload, trading: null, data: { backfills: [], exports: [], providers: [
    { provider: "alpaca", status: "Healthy", capability: "", latency: "", note: "" },
    { provider: "xero", status: "Blocked", capability: "", latency: "", note: "", setupNotStarted: true }
  ] } as unknown as DataWorkspaceResponse };
  const shell = buildAppShellViewState({ pathname: "/", loading: false, error: null, workspaceErrors: {}, payload: source, dataProvenance: "real" });
  expect(shell.attention.clear).toBe(true);
  expect(shell.workflowContinuity.leadingOperatorFocusItemId).toBeNull();
});
