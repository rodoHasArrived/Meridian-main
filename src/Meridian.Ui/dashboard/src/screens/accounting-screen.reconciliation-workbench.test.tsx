import { useState, type ComponentProps } from "react";
import { MemoryRouter } from "react-router-dom";
import { act, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { backToBreakQueue, expectNarrowWorkbenchViewport, inspectReconciliationBreak as inspectSelectedBreak } from "@/test/narrow-workbench";
import { resetSinceLastVisitCache, type RecordSurfaceVisit, type SurfaceVisitServices } from "@/lib/since-last-visit";
import { getCommandPaletteActionsSnapshot } from "@/components/meridian/command-palette.actions";
import { ReconciliationWorkbench } from "./accounting-screen.reconciliation-workbench";
import { downloadCsv } from "@/lib/csv";
import { openCaseHandoffCsv } from "./reconciliation-handoff-export";
import { buildReconciliationBreakQueueState, useReconciliationResolveDialogViewModel } from "./accounting-screen.view-model";
import type { BulkTriageServices } from "./reconciliation-bulk-triage-bar";
import type { ReconciliationBreakQueueItem, ReconciliationBulkCaseworkRequest, ReconciliationBulkCaseworkResult } from "@/types";

type WorkbenchProps = ComponentProps<typeof ReconciliationWorkbench>;
vi.mock("@/lib/csv", async importOriginal => ({ ...await importOriginal<typeof import("@/lib/csv")>(), downloadCsv: vi.fn(() => true) }));
const breaks: ReconciliationBreakQueueItem[] = [
  { breakId: "cash-1", runId: "run-1", strategyName: "Cash review", category: "AmountMismatch", status: "Open", variance: 500, reason: "Cash variance over tolerance.", assignedTo: null, detectedAt: "2026-10-01T00:00:00Z", lastUpdatedAt: "2026-10-01T00:00:00Z", reviewedBy: null, reviewedAt: null, resolvedBy: null, resolvedAt: null, resolutionNote: null, version: 1 },
  { breakId: "fees-2", runId: "run-1", strategyName: "Fee review", category: "FeeMismatch", status: "Open", variance: 20, reason: "Review fee difference.", assignedTo: "ops", detectedAt: "2026-10-02T00:00:00Z", lastUpdatedAt: "2026-10-02T00:00:00Z", reviewedBy: null, reviewedAt: null, resolvedBy: null, resolvedAt: null, resolutionNote: null, version: 2 }
];

function bulkResult(request: ReconciliationBulkCaseworkRequest, wouldSucceed: (breakId: string) => boolean): ReconciliationBulkCaseworkResult {
  const results = request.breakIds.map((breakId) => {
    const passes = wouldSucceed(breakId);
    const item = breaks.find((candidate) => candidate.breakId === breakId)!;
    return {
      breakId,
      succeeded: !request.dryRun && passes,
      wouldSucceed: passes,
      error: passes ? null : "Cannot resolve case from Open.",
      item: !request.dryRun && passes ? { ...item, assignedTo: "ops-user" } : item
    };
  });
  return {
    bulkActionId: request.commandId,
    idempotencyKey: request.idempotencyKey,
    dryRun: request.dryRun,
    reviewProtocol: request.dryRun ? 1 : null,
    requestedCount: results.length,
    succeededCount: results.filter((entry) => request.dryRun ? entry.wouldSucceed : entry.succeeded).length,
    failedCount: results.filter((entry) => !entry.wouldSucceed).length,
    results,
    inputHashSha256: "hash",
    outcome: {} as ReconciliationBulkCaseworkResult["outcome"]
  };
}

function fakeBulkServices(wouldSucceed: (breakId: string) => boolean = () => true) {
  const dryRun = vi.fn((request: ReconciliationBulkCaseworkRequest) => Promise.resolve(bulkResult(request, wouldSucceed)));
  const execute = vi.fn((request: ReconciliationBulkCaseworkRequest) => Promise.resolve(bulkResult(request, wouldSucceed)));
  const getTaxonomy = vi.fn().mockResolvedValue({
    version: 1,
    rootCauses: [{ code: "LedgerClassification", displayName: "Ledger classification", version: 1, isActive: true }],
    resolutionCodes: [{ code: "LedgerAdjusted", displayName: "Ledger adjusted", version: 1, isActive: true }]
  });
  return { dryRun, execute, getTaxonomy } satisfies BulkTriageServices;
}

const offline: RecordSurfaceVisit = () => Promise.reject(new Error("offline"));
const offlineVisits: Partial<SurfaceVisitServices> = { record: offline, read: offline };

function renderWorkbench(
  runSelector?: WorkbenchProps["runSelector"],
  bulkServices: BulkTriageServices = fakeBulkServices(),
  visitServices: Partial<SurfaceVisitServices> = offlineVisits,
  extra: { sourceRows?: ReconciliationBreakQueueItem[]; props?: Partial<WorkbenchProps> } = {}
) {
  const assignBreak = vi.fn().mockResolvedValue(undefined);
  const resolveBreak = vi.fn().mockResolvedValue(undefined);
  const applyBreakQueueItems = vi.fn();
  function Harness() {
    const [selectedBreakId, selectBreak] = useState("cash-1");
    const [queueSearch, setQueueSearch] = useState("");
    const [queueStatus, setQueueStatus] = useState("all");
    const [queueSort, setQueueSort] = useState("default");
    const state = buildReconciliationBreakQueueState({ breakQueue: extra.sourceRows ?? breaks, selectedBreakId, loading: false, loadError: null, action: null, actionError: null });
    const reconciliation = { ...state, selectBreak, assignBreak, beginBreakQueueUpdate: () => applyBreakQueueItems, detailActions: null, sourceRows: extra.sourceRows } as unknown as WorkbenchProps["reconciliation"];
    const dialog = useReconciliationResolveDialogViewModel(resolveBreak);
    return <ReconciliationWorkbench reconciliation={reconciliation} resolveDialog={dialog} runSelector={runSelector} bulkServices={bulkServices} visitServices={visitServices} {...extra.props} controls={{ queueSearch, queueStatus, queueSort, setQueueSearch, setQueueStatus, setQueueSort, clearQueueFilters: () => { setQueueSearch(""); setQueueStatus("all"); } }} />;
  }
  const { unmount } = render(<MemoryRouter><Harness /></MemoryRouter>);
  return { assignBreak, resolveBreak, applyBreakQueueItems, unmount };
}

function breakTable() { return screen.getByRole("treegrid", { name: "Reconciliation break queue" }); }
function inspector() { return screen.getByRole("region", { name: /^Reconciliation break detail for / }); }
function bulkBar() { return screen.getByRole("region", { name: "Bulk break actions" }); }
function queueRows() { return within(breakTable()).getAllByRole("row").slice(1); }

it("exports only my active cases with service-projected age, SLA and both deadlines", async () => {
  const user = userEvent.setup();
  const sourceRows: ReconciliationBreakQueueItem[] = [breaks[0], {
    ...breaks[1], status: "InReview", ageBand: "8-24h", slaState: "Breached", slaDueAt: "2026-10-02T13:00:00Z",
    team: "Trading Ops", followUpDueDate: "2026-10-03", varianceExact: "-1.00000000000000001"
  }, { ...breaks[1], breakId: "resolved", status: "Resolved" }];
  renderWorkbench(undefined, undefined, undefined, { sourceRows, props: { operatorId: "ops" } });
  await user.selectOptions(screen.getByRole("combobox", { name: "Case status" }), "Mine");
  expect(queueRows()).toHaveLength(1);
  expect(screen.getByLabelText("Filtered handoff summary")).toHaveTextContent("1 open or in review · 0 unassigned · 1 SLA breached");
  await user.click(screen.getByLabelText("Reconciliation break queue table options"));
  await user.click(screen.getByRole("button", { name: "Export CSV" }));
  const csv = vi.mocked(downloadCsv).mock.lastCall?.[1] ?? "";
  expect(csv.split("\n")).toHaveLength(2);
  for (const value of ["SLA age band", "SLA due", "Follow-up due (UTC)", "fees-2", "Trading Ops", "8-24h", "Breached",
    "2026-10-02T13:00:00Z", "2026-10-03", "-1.00000000000000001"]) expect(csv).toContain(value);
  expect(csv).not.toContain("cash-1");
  expect(csv).not.toContain("resolved");
  await user.click(screen.getByRole("checkbox", { name: "SLA due" }));
  await user.click(screen.getByRole("button", { name: "Export handoff CSV" }));
  const csvHandoff = vi.mocked(downloadCsv).mock.lastCall?.[1] ?? "";
  expect(csvHandoff.split("\n")).toHaveLength(2);
  expect(csvHandoff).toContain("Elapsed age (hours)");
  expect(csvHandoff).toContain("2026-10-02T13:00:00Z");
  expect(csvHandoff).not.toContain("cash-1");
});

it("reads one typed residual once and distinguishes missing, zero and multiple handoff values", () => {
  const zero = {
    kind: "Value" as const, unit: " USD ", actual: null, expected: null, variance: null, tolerance: null,
    actualExact: "123456789012345678.9000", expectedExact: "123456789012345678.9000", varianceExact: "0.0000"
  };
  let reads = 0;
  const measure = { ...zero, expectedExact: "123456789012345678.9001",
    get varianceExact() { reads++; return "-0.0001"; } };
  const rows = [[measure], [zero], [{ ...zero, actualExact: null, actual: 0 }],
    [{ ...zero, expectedExact: "0." + "1".repeat(29) }], [measure, zero]];
  const csv = openCaseHandoffCsv(rows.map((measures, i) => ({ ...breaks[0], breakId: String(i), measures })),
    new Date("2026-10-02T05:30:00Z"));
  expect(reads).toBe(1);
  expect(csv.split("\n").slice(1).map(line => line.split(",").slice(14, 17))).toEqual([
    ["-0.0001", "USD", "−0.0001 USD"], ["0.0000", "USD", "0.0000 USD"],
    ["", "", "Not available"], ["", "", "Not available"], ["", "", "Multiple"]
  ]);
});

it("uses elapsed hours for open case handoff without treating absent SLA data as zero", () => {
  const csv = openCaseHandoffCsv([
    { ...breaks[0], team: "=Untrusted" },
    { ...breaks[1], status: "Dismissed" }
  ], new Date("2026-10-02T05:30:00Z"));
  expect(csv).toContain("'=Untrusted,2026-10-01T00:00:00Z,29.5,,,,,500");
  expect(csv).not.toContain("fees-2");
});

it("keeps handoff export disabled when only some rows have authorized source records", () => {
  renderWorkbench();
  expect(screen.getByRole("button", { name: "Export CSV" })).toBeDisabled();
  expect(screen.queryByLabelText("Filtered handoff summary")).not.toBeInTheDocument();
});

// The test viewport is the constrained layout (see @/test/narrow-workbench): the break queue
// and the inspector are shown one at a time.

beforeEach(() => {
  expectNarrowWorkbenchViewport();
  resetSinceLastVisitCache();
  window.sessionStorage.clear();
});

describe("Reconciliation workbench", () => {
  it("keeps selected evidence visible when filtering the selected break out of the queue", async () => {
    const user = userEvent.setup();
    renderWorkbench();
    await user.type(screen.getByRole("textbox", { name: "Search breaks" }), "Fee review");
    expect(within(breakTable()).queryByText("Cash review")).not.toBeInTheDocument();
    expect(within(breakTable()).getByText("Fee review")).toBeInTheDocument();
    expect(screen.getByText("The selected break is outside these filters. Its evidence remains in the inspector.")).toBeInTheDocument();
    expect(screen.getByText("1 of 2 loaded breaks")).toBeInTheDocument();
    expect(within(await inspectSelectedBreak(user)).getByRole("heading", { name: /Cash review/ })).toBeInTheDocument();
  });

  it("keeps controls available for no matches and clears filters without losing the sort", async () => {
    const user = userEvent.setup();
    renderWorkbench();
    await user.selectOptions(screen.getByRole("combobox", { name: "Sort breaks" }), "newest");
    await user.selectOptions(screen.getByRole("combobox", { name: "Case status" }), "Resolved");
    await user.type(screen.getByRole("textbox", { name: "Search breaks" }), "unmatched");
    expect(screen.getByText("No breaks match these filters. Clear filters to review all loaded breaks.")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Clear filters" }));
    expect(screen.getByRole("textbox", { name: "Search breaks" })).toHaveValue("");
    expect(screen.getByRole("combobox", { name: "Case status" })).toHaveValue("all");
    expect(screen.getByRole("combobox", { name: "Sort breaks" })).toHaveValue("newest");
    const rows = within(breakTable()).getAllByRole("row");
    expect(rows[1]).toHaveTextContent("Fee review");
    expect(rows[2]).toHaveTextContent("Cash review");
  });

  it("places commands in the inspector and invokes them only for the selected break", async () => {
    const user = userEvent.setup();
    const { assignBreak } = renderWorkbench();
    expect(within(breakTable()).queryByRole("button", { name: /assign/i })).not.toBeInTheDocument();
    await user.click(within(await inspectSelectedBreak(user)).getByRole("button", { name: /assign/i }));
    expect(assignBreak).toHaveBeenCalledExactlyOnceWith("cash-1");
  });

  it("hands keyboard focus into the inspector and restores it to the selected queue row", async () => {
    const user = userEvent.setup();
    renderWorkbench();
    const row = within(breakTable()).getAllByRole("row")[1];
    row.focus();
    await user.keyboard("{Enter}");
    await waitFor(() => expect(inspector()).toHaveFocus());
    await user.keyboard("{Escape}");
    await waitFor(() => expect(row).toHaveFocus());
  });

  it("supports j/k row navigation and opens governed dismissal review without executing it", async () => {
    const user = userEvent.setup();
    const { resolveBreak } = renderWorkbench();
    const rows = within(breakTable()).getAllByRole("row");
    rows[1].focus();
    await user.keyboard("j");
    await waitFor(() => expect(rows[2]).toHaveFocus());
    await user.keyboard("k");
    await waitFor(() => expect(rows[1]).toHaveFocus());
    await user.keyboard("d");
    await screen.findByRole("textbox", { name: "Dismiss rationale" });
    expect(resolveBreak).not.toHaveBeenCalled();
  });

  it("moves between filtered cases from the inspector and returns focus to the queue", async () => {
    const user = userEvent.setup();
    renderWorkbench();
    queueRows()[0].focus();
    await user.keyboard("{Enter}");
    await waitFor(() => expect(inspector()).toHaveFocus());
    await user.keyboard("j");
    expect(within(inspector()).getByRole("heading", { name: /Fee review/ })).toBeInTheDocument();
    expect(within(inspector()).getByRole("button", { name: "Next case" })).toBeDisabled();
    await user.keyboard("{Escape}");
    await waitFor(() => expect(queueRows()[1]).toHaveFocus());
  });

  it("checks the retained batch receipt after an uncertain execute without dispatching again", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    services.execute.mockRejectedValueOnce(new Error("Connection interrupted"));
    const readResult = vi.fn(async () => bulkResult(services.execute.mock.calls[0][0], () => true));
    const scoped = { sourceRows: breaks.map((item) => ({ ...item, tenantId: "tenant", companyId: "company" })), props: { operatorId: "ops" } };
    const { unmount } = renderWorkbench(undefined, { ...services, readResult }, offlineVisits, scoped);
    await user.click(within(queueRows()[0]).getByRole("checkbox"));
    await user.click(within(bulkBar()).getByRole("button", { name: "Assign to me" }));
    await user.click(await within(bulkBar()).findByRole("button", { name: "Assign 1 break" }));
    await within(bulkBar()).findByText("Batch outcome unconfirmed");
    unmount();
    renderWorkbench(undefined, { ...services, readResult }, offlineVisits, scoped);
    await user.click(within(bulkBar()).getByRole("button", { name: "Check batch outcome" }));
    expect(await within(bulkBar()).findByRole("region", { name: "Retained batch queue result" })).toBeVisible();
    expect(within(bulkBar()).getByRole("list", { name: "Per-case batch results" })).toHaveTextContent("cash-1 · Recorded · Open");
    expect(readResult).toHaveBeenCalledExactlyOnceWith(services.execute.mock.calls[0][0].commandId);
    expect(services.execute).toHaveBeenCalledOnce();
    expect(services.execute.mock.calls[0][0].previewBulkActionId).toBe(services.dryRun.mock.calls[1][0].commandId);
  });

  it("requires a server version-bound preview before offering a batch confirmation", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    services.dryRun.mockImplementationOnce(async (request) => ({ ...bulkResult(request, () => true), reviewProtocol: null }));
    renderWorkbench(undefined, services);
    await user.click(within(queueRows()[0]).getByRole("checkbox"));
    await user.click(within(bulkBar()).getByRole("button", { name: "Assign to me" }));
    await within(bulkBar()).findByText("The server did not retain a version-bound bulk preview.");
    expect(within(bulkBar()).queryByRole("button", { name: "Assign 1 break" })).not.toBeInTheDocument();
    expect(services.execute).not.toHaveBeenCalled();
  });

  it("keeps the queue-only batch effect distinct and resumes the exact reviewed request", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    services.execute.mockRejectedValueOnce(new Error("Statement handoff interrupted"));
    const readResult = vi.fn(async (): Promise<ReconciliationBulkCaseworkResult> => {
      const result = bulkResult(services.execute.mock.calls[0][0], () => true);
      return { ...result, results: result.results.map((entry) => {
        if (!entry.item) throw new Error(`The bulk fixture has no retained queue item for ${entry.breakId}.`);
        return { ...entry,
          item: { ...entry.item, sourceType: "statement", evidenceLinks: ["urn:meridian:statement-casework-handoff:pending:fixture"] }
        };
      }) };
    });
    renderWorkbench(undefined, { ...services, readResult });
    await user.click(within(queueRows()[0]).getByRole("checkbox"));
    await user.click(within(bulkBar()).getByRole("button", { name: "Resolve with reason" }));
    await user.type(within(bulkBar()).getByRole("textbox", { name: "Reason" }), "Retained journal resolves the difference.");
    await user.selectOptions(within(bulkBar()).getByLabelText("Root cause"), "LedgerClassification");
    await user.selectOptions(within(bulkBar()).getByLabelText("Resolution"), "LedgerAdjusted");
    await user.click(within(bulkBar()).getByRole("button", { name: "Check 1 break" }));
    await user.click(await within(bulkBar()).findByRole("button", { name: "Resolve 1 break" }));
    await user.click(await within(bulkBar()).findByRole("button", { name: "Check batch outcome" }));
    await within(bulkBar()).findByText("The queue result is retained. Statement handoff is still unconfirmed.");
    await user.click(within(bulkBar()).getByRole("button", { name: "Resume same batch" }));
    expect(services.execute.mock.calls[1][0]).toEqual(services.execute.mock.calls[0][0]);
  });

  it("keeps accounting shortcuts out of the broker cash investigation table", async () => {
    const user = userEvent.setup();
    const { assignBreak, resolveBreak } = renderWorkbench(
      <table><tbody><tr data-dense-row-id="fee-1"><td><button>Claim investigation</button></td></tr></tbody></table>
    );
    screen.getByRole("button", { name: "Claim investigation" }).focus();
    await user.keyboard("a");
    expect(assignBreak).not.toHaveBeenCalled();
    expect(resolveBreak).not.toHaveBeenCalled();

    queueRows()[0]!.focus();
    await user.keyboard("a");
    expect(assignBreak).toHaveBeenCalledExactlyOnceWith("cash-1");
  });

  it("keeps the break queue visible when activating a statement-run selector row", async () => {
    const user = userEvent.setup();
    renderWorkbench(<table><tbody><tr tabIndex={0} data-dense-row-id="statement-run" aria-label="Select statement run"><td>Statement run</td></tr></tbody></table>);
    screen.getByRole("row", { name: "Select statement run" }).focus();
    await user.keyboard("{Enter}");
    expect(screen.getByRole("region", { name: "Reconciliation workbench" })).not.toHaveClass("reconciliation-workbench--detail-open");
  });

  it("discards an open rationale when selection moves to another break", async () => {
    const user = userEvent.setup();
    renderWorkbench();
    await user.click(within(await inspectSelectedBreak(user)).getByRole("button", { name: /resolve/i }));
    await user.type(screen.getByRole("textbox", { name: "Resolve rationale" }), "Review in progress");
    await backToBreakQueue(user);
    // Activating another row opens the inspector on that break.
    await user.click(within(breakTable()).getAllByRole("row")[2]);
    await waitFor(() => expect(screen.queryByRole("textbox", { name: "Resolve rationale" })).not.toBeInTheDocument());
    await user.click(within(inspector()).getByRole("button", { name: /resolve/i }));
    expect(screen.getByRole("textbox", { name: "Resolve rationale" })).toHaveValue("");
  });

  it("reviews all checked breaks across filters and removes hidden cases from both action paths", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    renderWorkbench(undefined, services);
    await user.click(within(bulkBar()).getByText("Select all 2"));
    const bar = within(bulkBar());
    await user.type(screen.getByRole("textbox", { name: "Search breaks" }), "Fee");
    await user.click(bar.getByText("Review selected"));
    expect(bar.getByText("Visible · Fee review")).toBeVisible();
    expect(bar.getByText("Hidden · Cash review")).toBeVisible();
    await user.click(bar.getByText("Assign to me"));
    expect(await bar.findByText("Assign 2 breaks")).toBeEnabled();
    expect(services.dryRun.mock.calls[0][0].breakIds).toEqual(["cash-1", "fees-2"]);
    await user.click(bar.getByText("Remove all hidden"));
    expect(bar.queryByText("Assign 2 breaks")).toBeNull();
    expect(screen.getByRole("textbox", { name: "Search breaks" })).toHaveValue("Fee");
    const assign = getCommandPaletteActionsSnapshot().find(action => action.id === "reconciliation.assign-selected")!;
    await act(async () => { await assign.run(); });
    await user.click(await bar.findByText("Assign 1 break"));
    expect(services.dryRun.mock.calls.slice(1).map(([request]) => request.breakIds)).toEqual([["fees-2"], ["fees-2"]]);
    expect(services.execute.mock.calls[0][0].breakIds).toEqual(["fees-2"]);
    await user.click(screen.getByText("Clear filters"));
    expect(bar.getByLabelText("Per-case batch results")).toHaveTextContent("fees-2");
  });

  it("requires fresh confirmation when the second check changes eligibility", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    renderWorkbench(undefined, services);
    await user.click(within(bulkBar()).getByText("Select all 2"));
    const bar = within(bulkBar());
    await user.click(bar.getByText("Assign to me"));
    services.dryRun.mockImplementationOnce(async request => bulkResult(request, id => id === "cash-1"));
    await user.click(await bar.findByText("Assign 2 breaks"));
    expect(services.execute).not.toHaveBeenCalled();
    expect(await bar.findByText("Assign 1 break")).toBeVisible();
    expect(bar.getByLabelText("Selected breaks")).toHaveTextContent("Excluded · Cannot resolve case from Open.");
    await user.click(bar.getByLabelText("Remove fees-2 from selection"));
    expect(bar.queryByText("Assign 1 break")).toBeNull();
    await user.click(bar.getByText("Clear selection"));
    expect(within(bulkBar()).getByText("No breaks selected")).toBeVisible();
  });

  it("checks a bulk assign with a dry run, then assigns only the passed breaks with one confirm (C2)", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    const { applyBreakQueueItems } = renderWorkbench(undefined, services);
    await user.click(screen.getByRole("checkbox", { name: /Add Cash review .* to the bulk selection/ }));
    await user.click(screen.getByRole("checkbox", { name: /Add Fee review .* to the bulk selection/ }));
    expect(within(bulkBar()).getByText("2 breaks selected")).toBeInTheDocument();

    await user.click(within(bulkBar()).getByRole("button", { name: "Assign to me" }));
    await waitFor(() => expect(within(bulkBar()).getByText("All 2 breaks can be assigned.")).toBeInTheDocument());
    const dryRun = services.dryRun.mock.calls[0]![0];
    expect(dryRun).toMatchObject({ breakIds: ["cash-1", "fees-2"], action: "Assign", dryRun: true, allowPartialSuccess: true, assignToCurrentOperator: true });
    expect(services.execute).not.toHaveBeenCalled();

    await user.click(within(bulkBar()).getByRole("button", { name: "Assign 2 breaks" }));
    await waitFor(() => expect(applyBreakQueueItems).toHaveBeenCalledOnce());
    const executed = services.execute.mock.calls[0]![0];
    expect(executed).toMatchObject({ breakIds: ["cash-1", "fees-2"], dryRun: false, allowPartialSuccess: false, correlationId: services.dryRun.mock.calls[1][0].correlationId });
    expect(executed.idempotencyKey).not.toBe(dryRun.idempotencyKey);
    expect(within(bulkBar()).getByText("2 breaks assigned. Each break keeps its own audit entry.")).toBeInTheDocument();
    expect(within(bulkBar()).getByText("No breaks selected")).toBeInTheDocument();
  });

  it("shows bulk actions only once breaks are selected, instead of rendering them disabled", async () => {
    const user = userEvent.setup();
    renderWorkbench(undefined, fakeBulkServices());
    expect(within(bulkBar()).getByText("No breaks selected")).toBeInTheDocument();
    for (const name of ["Clear selection", /assign/i, /resolve/i]) {
      expect(within(bulkBar()).queryByRole("button", { name })).not.toBeInTheDocument();
    }
    await user.click(within(bulkBar()).getByRole("button", { name: "Select all 2" }));
    expect(within(bulkBar()).getByRole("button", { name: "Clear selection" })).toBeEnabled();
    expect(within(bulkBar()).getByRole("button", { name: "Resolve with reason" })).toBeEnabled();
  });

  it("resolves with a reason only the breaks the dry run passed and lists the rest (C2)", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices((breakId) => breakId === "fees-2");
    renderWorkbench(undefined, services);
    await user.click(within(bulkBar()).getByRole("button", { name: "Select all 2" }));
    await user.click(within(bulkBar()).getByRole("button", { name: "Resolve with reason" }));
    expect(within(bulkBar()).getByRole("button", { name: "Check 2 breaks" })).toBeDisabled();

    await user.type(within(bulkBar()).getByRole("textbox", { name: "Reason" }), "Journal posted for the fee accrual.");
    await waitFor(() => expect(within(bulkBar()).getByRole("option", { name: "Ledger classification" })).toBeInTheDocument());
    await user.selectOptions(within(bulkBar()).getByRole("combobox", { name: "Root cause" }), "LedgerClassification");
    await user.selectOptions(within(bulkBar()).getByRole("combobox", { name: "Resolution" }), "LedgerAdjusted");
    await user.type(within(bulkBar()).getByRole("textbox", { name: "Evidence reference (optional)" }), "journal:je-7");
    await user.click(within(bulkBar()).getByRole("button", { name: "Check 2 breaks" }));

    await waitFor(() => expect(within(bulkBar()).getByText("1 of 2 breaks can be resolved. The others stay as they are.")).toBeInTheDocument());
    expect(within(bulkBar()).getByRole("list", { name: "Breaks the check blocked" })).toHaveTextContent("cash-1: Cannot resolve case from Open.");
    await user.click(within(bulkBar()).getByRole("button", { name: "Resolve 1 break" }));
    await waitFor(() => expect(services.execute).toHaveBeenCalledOnce());
    expect(services.execute.mock.calls[0]![0]).toMatchObject({
      breakIds: ["fees-2"],
      action: "Resolve",
      reason: "Journal posted for the fee accrual.",
      rootCauseCode: "LedgerClassification",
      resolutionCode: "LedgerAdjusted",
      evidenceLinks: ["journal:je-7"]
    });
  });

  it("freezes the draft during a check and drops a dry run whose draft was abandoned (C2)", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    let release!: () => void;
    services.dryRun.mockImplementationOnce((request) => new Promise((resolve) => {
      release = () => resolve(bulkResult(request, () => true));
    }));
    renderWorkbench(undefined, services);
    await user.click(screen.getByRole("checkbox", { name: /Add Cash review/ }));
    await user.click(within(bulkBar()).getByRole("button", { name: "Route to owner" }));
    await user.type(within(bulkBar()).getByRole("textbox", { name: "Owner" }), "desk-a");
    await user.click(within(bulkBar()).getByRole("button", { name: "Check 1 break" }));
    expect(within(bulkBar()).getByRole("textbox", { name: "Owner" })).toBeDisabled();

    // The operator abandons the check and starts again for another owner before it returns.
    await user.click(within(bulkBar()).getByRole("button", { name: "Cancel" }));
    await user.click(within(bulkBar()).getByRole("button", { name: "Route to owner" }));
    await user.type(within(bulkBar()).getByRole("textbox", { name: "Owner" }), "desk-b");
    await act(async () => release());

    expect(within(bulkBar()).queryByText(/can be routed/)).not.toBeInTheDocument();
    expect(within(bulkBar()).queryByRole("button", { name: "Route 1 break" })).not.toBeInTheDocument();
    expect(within(bulkBar()).getByRole("button", { name: "Check 1 break" })).toBeEnabled();
    expect(services.execute).not.toHaveBeenCalled();
  });

  it("ignores the assign shortcut while a bulk execute is running (C2)", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    let release!: () => void;
    services.execute.mockImplementationOnce((request) => new Promise((resolve) => {
      release = () => resolve(bulkResult(request, () => true));
    }));
    renderWorkbench(undefined, services);
    await user.click(screen.getByRole("checkbox", { name: /Add Cash review/ }));
    await user.click(within(bulkBar()).getByRole("button", { name: "Assign to me" }));
    await user.click(await within(bulkBar()).findByRole("button", { name: "Assign 1 break" }));
    expect(within(bulkBar()).getByRole("button", { name: "Applying…" })).toBeDisabled();

    queueRows()[0]!.focus();
    await user.keyboard("a");
    expect(services.dryRun).toHaveBeenCalledTimes(2);
    expect(within(bulkBar()).getByRole("button", { name: "Applying…" })).toBeInTheDocument();

    await act(async () => release());
    expect(within(bulkBar()).getByText("1 break assigned. Each break keeps its own audit entry.")).toBeInTheDocument();
    expect(services.execute).toHaveBeenCalledOnce();
  });

  it("routes the selection to a named owner (C2)", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    renderWorkbench(undefined, services);
    await user.click(screen.getByRole("checkbox", { name: /Add Cash review/ }));
    await user.click(within(bulkBar()).getByRole("button", { name: "Route to owner" }));
    await user.type(within(bulkBar()).getByRole("textbox", { name: "Owner" }), "custody-desk");
    await user.click(within(bulkBar()).getByRole("button", { name: "Check 1 break" }));
    await waitFor(() => expect(services.dryRun).toHaveBeenCalledOnce());
    expect(services.dryRun.mock.calls[0]![0]).toMatchObject({ action: "Assign", assignee: "custody-desk" });
    expect(services.dryRun.mock.calls[0]![0].assignToCurrentOperator).toBeUndefined();
  });

  it("drives the queue from the keyboard map without the row type-ahead taking the keys (C2)", async () => {
    const user = userEvent.setup();
    const services = fakeBulkServices();
    const { assignBreak } = renderWorkbench(undefined, services);
    queueRows()[0]!.focus();

    await user.keyboard("j");
    await waitFor(() => expect(queueRows()[1]).toHaveAttribute("aria-selected", "true"));
    await waitFor(() => expect(queueRows()[1]).toHaveFocus());
    await user.keyboard("k");
    await waitFor(() => expect(queueRows()[0]).toHaveAttribute("aria-selected", "true"));

    await user.keyboard("a");
    expect(assignBreak).toHaveBeenCalledExactlyOnceWith("cash-1");

    await user.keyboard("x");
    expect(within(bulkBar()).getByText("1 break selected")).toBeInTheDocument();
    await user.keyboard("a");
    await waitFor(() => expect(services.dryRun).toHaveBeenCalledOnce());
    expect(assignBreak).toHaveBeenCalledOnce();

    await user.keyboard("e");
    expect(screen.getByRole("region", { name: "Reconciliation workbench" })).toHaveClass("reconciliation-workbench--detail-open");
  });

  it("opens the shortcut sheet with ? and lists every key in the map (C2)", async () => {
    const user = userEvent.setup();
    renderWorkbench();
    queueRows()[0]!.focus();
    await user.keyboard("?");
    const sheet = await screen.findByRole("dialog", { name: "Break queue shortcuts" });
    for (const description of ["Move to the next break", "Move to the previous break", "Open the evidence drawer for the current break", "Show these shortcuts"]) {
      expect(within(sheet).getByText(description)).toBeInTheDocument();
    }
    await user.click(within(sheet).getByRole("button", { name: "Close keyboard shortcuts" }));
    expect(screen.queryByRole("dialog", { name: "Break queue shortcuts" })).not.toBeInTheDocument();
  });

  it("leaves queue keys alone while typing in a field", async () => {
    const user = userEvent.setup();
    renderWorkbench();
    await user.type(screen.getByRole("textbox", { name: "Search breaks" }), "jak");
    expect(screen.getByRole("textbox", { name: "Search breaks" })).toHaveValue("jak");
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("marks breaks that are new since the operator's last visit (C3)", async () => {
    const visitRecorder = vi.fn<RecordSurfaceVisit>().mockResolvedValue({
      surface: "reconciliation-breaks",
      previousVisitAt: "2026-10-01T12:00:00Z",
      visitedAt: "2026-10-03T09:00:00Z"
    });
    renderWorkbench(undefined, fakeBulkServices(), { record: visitRecorder, read: offline });
    expect(await screen.findByText("1 new since your last visit (Oct 1, 2026, 12:00 UTC).")).toBeInTheDocument();
    expect(visitRecorder).toHaveBeenCalledExactlyOnceWith("reconciliation-breaks");
    const [cashRow, feeRow] = queueRows();
    expect(within(feeRow!).getByText("New")).toBeInTheDocument();
    expect(feeRow).toHaveAccessibleName(/, new since your last visit$/);
    expect(within(cashRow!).queryByText("New")).not.toBeInTheDocument();
  });

  it("shows no markers when the visit cannot be recorded (C3)", async () => {
    renderWorkbench();
    await waitFor(() => expect(within(breakTable()).getAllByRole("row")).toHaveLength(3));
    expect(screen.queryByText(/since your last visit/)).not.toBeInTheDocument();
  });
});

describe("ReconciliationWorkbench lifecycle (Phase 1)", () => {
  it("shows lifecycle decisions and activity for a break that carries a lifecycle state", async () => {
    const taxonomy = vi.fn().mockResolvedValue({ version: 1, rootCauses: [], resolutionCodes: [] });
    const lifecycleServices = {
      read: vi.fn(), taxonomy, setRootCause: vi.fn(), setResolution: vi.fn(), waive: vi.fn(), signOff: vi.fn(), reopen: vi.fn()
    };
    const auditLoader = vi.fn().mockResolvedValue([]);
    renderWorkbench(undefined, fakeBulkServices(), offlineVisits, {
      sourceRows: breaks.map((item) => ({ ...item, version: 3, lifecycleState: "Investigating" as const })),
      props: { lifecycleServices, auditLoader }
    });
    const user = userEvent.setup();
    const rail = await inspectSelectedBreak(user);
    const lifecycle = within(rail).getByRole("region", { name: "Break lifecycle" });
    expect(lifecycle).toHaveTextContent("State: Investigating");
    expect(within(lifecycle).getByRole("button", { name: "Waive" })).toBeEnabled();
    expect(within(lifecycle).getByRole("button", { name: "Sign off" })).toBeDisabled();
    await waitFor(() => expect(taxonomy).toHaveBeenCalled());
    await userEvent.click(within(rail).getByText("Activity"));
    expect(await within(rail).findByText("No history recorded yet.")).toBeInTheDocument();
    expect(auditLoader).toHaveBeenCalledWith("cash-1");
  });

  it("offers no lifecycle decisions when the queue payload has no lifecycle state", async () => {
    renderWorkbench(undefined, fakeBulkServices(), offlineVisits, { sourceRows: breaks });
    const rail = await inspectSelectedBreak(userEvent.setup());
    expect(within(rail).queryByRole("region", { name: "Break lifecycle" })).not.toBeInTheDocument();
  });
});

it("counts only active exceptions in each shortcut and respects search, teams and service order", async () => {
  const user = userEvent.setup();
  const sourceRows: ReconciliationBreakQueueItem[] = [
    { ...breaks[0]!, status: "InReview", priority: "Critical", team: "Controllers", slaState: "Breached" },
    { ...breaks[1]!, assignedTo: null },
    { ...breaks[0]!, breakId: "closed", status: "Resolved", priority: "High", slaState: "Breached" }
  ];
  renderWorkbench(undefined, undefined, undefined, { sourceRows });
  const counts = within(screen.getByRole("group", { name: "Case counts within search" }));
  await user.click(counts.getByRole("button", { name: "Unassigned 1" }));
  expect(queueRows()).toHaveLength(1);
  expect(queueRows()[0]).toHaveTextContent("Fee review");
  await user.click(counts.getByRole("button", { name: "High or critical 1" }));
  expect(queueRows()[0]).toHaveTextContent("Cash review");
  expect(counts.getByRole("button", { name: "SLA breached 1" })).toBeVisible();
  await user.type(screen.getByRole("textbox", { name: "Search breaks" }), "Fee review");
  expect(counts.getByRole("button", { name: "SLA breached 0" })).toBeVisible();
  expect(screen.getByText(/No breaks match these filters/)).toBeVisible();
});
