import { act, render, renderHook, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import {
  buildCellActions,
  useCellActions,
  CellActionConfirmDialog,
  CellActionTrigger,
  ContextMenu,
  type AnomalyCellContext,
  type CellActionApi,
  type CellActionId,
  type CoverageGapCellContext,
  type QualityGapCellContext
} from "./data-screen.cell-actions";
import type { ToastApi } from "@/components/ui/toast";
import { createApiErrorFromResponseBody } from "@/lib/api-errors";
import { ActivityLogProvider, useActivityLog } from "@/lib/activity-log/store";
import { buildDataQualityPanelModel } from "./data-screen.data-quality.view-model";
import type { QualityCompositeGapResponse } from "@/types";

const coverageContext: CoverageGapCellContext = {
  kind: "coverage-gap",
  symbol: "GME",
  sourcesLabel: "configured-streaming"
};

const anomalyContext: AnomalyCellContext = {
  kind: "anomaly",
  symbol: "AMC",
  anomalyId: "anomaly-1",
  timestamp: "2026-07-01T14:00:00Z",
  provider: null,
  anomalyType: "PriceSpike"
};

const qualityGapContext: QualityGapCellContext = {
  kind: "quality-gap",
  eventType: "Quote",
  symbol: "TSLA",
  gapId: "111111111111111111111111",
  dashboardVersion: "quality-v1",
  provider: "polygon",
  from: "2026-07-01T14:00:00Z",
  to: "2026-07-01T14:07:00Z",
  canBackfill: true,
  disabledReason: null
};

function actionIds(context: CoverageGapCellContext | AnomalyCellContext | QualityGapCellContext) {
  return buildCellActions(context, () => undefined)
    .filter((entry) => entry.type !== "divider")
    .map((entry) => entry.id);
}

describe("buildCellActions", () => {
  it("projects coverage-gap actions with a destructive exclude", () => {
    expect(actionIds(coverageContext)).toEqual([
      "backfill",
      "master",
      "open-capability-matrix",
      "exclude"
    ]);
    const exclude = buildCellActions(coverageContext, () => undefined).find((entry) => entry.id === "exclude");
    expect(exclude?.type !== "divider" && exclude?.danger).toBe(true);
  });

  it("projects anomaly actions without a destructive item", () => {
    expect(actionIds(anomalyContext)).toEqual([
      "acknowledge",
      "backfill",
      "compare-providers",
      "open-capability-matrix"
    ]);
    const dangerous = buildCellActions(anomalyContext, () => undefined).some(
      (entry) => entry.type !== "divider" && entry.danger
    );
    expect(dangerous).toBe(false);
  });

  it("projects the server-owned exact-gap remediation action", () => {
    expect(actionIds(qualityGapContext)).toEqual([
      "backfill",
      "compare-providers",
      "open-capability-matrix"
    ]);
    const disabled = buildCellActions(
      { ...qualityGapContext, canBackfill: false, disabledReason: "Invalid range" },
      () => undefined
    ).find((entry) => entry.id === "backfill");
    expect(disabled?.type !== "divider" && disabled?.disabled).toBe(true);
  });

  it("discloses inclusive UTC dates even when both source timestamps share one local day", () => {
    const [backfill] = buildCellActions({
      ...qualityGapContext, from: "2026-07-01T01:00:00+02:00", to: "2026-07-01T02:01:00+02:00"
    }, vi.fn());
    expect(backfill).toMatchObject({ label: "Backfill full UTC days 2026-06-30 through 2026-07-01", disabled: false });
  });

  it("routes every actionable item through the dispatcher", () => {
    const dispatch = vi.fn();
    for (const entry of buildCellActions(coverageContext, dispatch)) {
      if (entry.type !== "divider") {
        entry.onSelect?.();
      }
    }
    expect(dispatch).toHaveBeenCalledWith<[CellActionId]>("backfill");
    expect(dispatch).toHaveBeenCalledWith<[CellActionId]>("exclude");
  });

  it("disables mutating actions while busy but keeps navigation live", () => {
    const entries = buildCellActions(coverageContext, () => undefined, { busy: true });
    const disabledFor = (id: CellActionId) => {
      const entry = entries.find((candidate) => candidate.id === id);
      return entry && entry.type !== "divider" ? entry.disabled : undefined;
    };
    expect(disabledFor("backfill")).toBe(true);
    expect(disabledFor("open-capability-matrix")).toBeFalsy();
  });
});

function stubToast(): ToastApi {
  return {
    dismiss: vi.fn(),
    show: vi.fn(() => ""),
    success: vi.fn(() => ""),
    warning: vi.fn(() => ""),
    danger: vi.fn(() => ""),
    info: vi.fn(() => "")
  };
}

function Harness({
  context,
  toast,
  api,
  onBackfillSymbol,
  onOpenCapabilityMatrix
}: {
  context: CoverageGapCellContext | AnomalyCellContext | QualityGapCellContext;
  toast: ToastApi;
  api?: Partial<CellActionApi>;
  onBackfillSymbol?: (symbol: string, provider?: string | null) => void;
  onOpenCapabilityMatrix?: (symbol: string) => void;
}) {
  const cellActions = useCellActions({ toast, api, onBackfillSymbol, onOpenCapabilityMatrix });
  return (
    <div>
      <CellActionTrigger label="Open actions" onOpen={(event) => cellActions.openFor(event, context)} />
      <ContextMenu
        open={cellActions.menu.open}
        position={cellActions.menu.position}
        items={cellActions.menu.items}
        onClose={cellActions.menu.close}
        label={cellActions.menu.label}
      />
      <CellActionConfirmDialog
        confirm={cellActions.confirm}
        running={cellActions.running}
        onResolve={cellActions.resolveConfirm}
      />
    </div>
  );
}

describe("useCellActions", () => {
  it("remediates the selected opaque gap instead of issuing a symbol-wide request", async () => {
    const user = userEvent.setup();
    const toast = stubToast();
    const remediateQualityGap = vi.fn().mockResolvedValue({
      ...qualityGapContext,
      status: "Completed"
    });

    render(<Harness context={qualityGapContext} toast={toast} api={{ remediateQualityGap }} />);

    await user.click(screen.getByRole("button", { name: "Open actions" }));
    await user.click(await screen.findByRole("menuitem", { name: /Backfill full UTC day 2026-07-01/ }));

    await waitFor(() => expect(remediateQualityGap).toHaveBeenCalledWith("TSLA", {
      gapId: "111111111111111111111111",
      dashboardVersion: "quality-v1"
    }));
    expect(toast.info).toHaveBeenCalledWith(expect.stringMatching(/completed.*verification pending/i),
      expect.stringContaining(qualityGapContext.from));
    expect(toast.success).not.toHaveBeenCalled();
  });

  it.each([coverageContext, { ...anomalyContext, provider: "polygon" }])(
    "opens the backfill preview flow from $kind without submitting",
    async (context) => {
      const user = userEvent.setup();
      const toast = stubToast();
      const onBackfillSymbol = vi.fn();
      render(<Harness context={context} toast={toast} onBackfillSymbol={onBackfillSymbol} />);
      await user.click(screen.getByRole("button", { name: "Open actions" }));
      await user.click(await screen.findByRole("menuitem", { name: /Backfill symbol/ }));
      expect(onBackfillSymbol).toHaveBeenCalledWith(context.symbol, context.kind === "anomaly" ? "polygon" : null);
      expect(toast.success).not.toHaveBeenCalled();
    }
  );

  it("gates exclude behind a confirmation dialog before archiving", async () => {
    const user = userEvent.setup();
    const toast = stubToast();
    const archiveSymbol = vi.fn().mockResolvedValue({ success: true, symbol: "GME" });

    render(<Harness context={coverageContext} toast={toast} api={{ archiveSymbol }} />);

    await user.click(screen.getByRole("button", { name: "Open actions" }));
    await user.click(await screen.findByRole("menuitem", { name: /Exclude symbol/ }));

    // The archive must not fire until the operator confirms.
    expect(archiveSymbol).not.toHaveBeenCalled();
    const dialog = await screen.findByRole("dialog");
    expect(dialog).toHaveTextContent("Exclude GME?");

    await user.click(screen.getByRole("button", { name: "Exclude symbol" }));
    await waitFor(() => expect(archiveSymbol).toHaveBeenCalledWith("GME"));
  });

  it("cancels exclude without archiving", async () => {
    const user = userEvent.setup();
    const archiveSymbol = vi.fn();

    render(<Harness context={coverageContext} toast={stubToast()} api={{ archiveSymbol }} />);

    await user.click(screen.getByRole("button", { name: "Open actions" }));
    await user.click(await screen.findByRole("menuitem", { name: /Exclude symbol/ }));
    await user.click(screen.getByRole("button", { name: "Cancel" }));

    expect(archiveSymbol).not.toHaveBeenCalled();
  });

  it("keeps the confirm dialog open and undismissable while the action is in flight", async () => {
    const user = userEvent.setup();
    let resolveArchive: (() => void) | undefined;
    const archiveSymbol = vi.fn(
      () =>
        new Promise<{ success: boolean; symbol: string }>((resolve) => {
          resolveArchive = () => resolve({ success: true, symbol: "GME" });
        })
    );

    render(<Harness context={coverageContext} toast={stubToast()} api={{ archiveSymbol }} />);

    await user.click(screen.getByRole("button", { name: "Open actions" }));
    await user.click(await screen.findByRole("menuitem", { name: /Exclude symbol/ }));
    await user.click(screen.getByRole("button", { name: "Exclude symbol" }));

    // In flight: the confirm control is disabled and Escape must not dismiss the dialog.
    await waitFor(() => expect(screen.getByRole("button", { name: "Working…" })).toBeDisabled());
    await user.keyboard("{Escape}");
    expect(screen.getByRole("dialog")).toBeInTheDocument();

    resolveArchive?.();
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
  });

  it("acknowledges an anomaly through the endpoint layer", async () => {
    const user = userEvent.setup();
    const acknowledgeAnomaly = vi.fn().mockResolvedValue(undefined);

    render(<Harness context={anomalyContext} toast={stubToast()} api={{ acknowledgeAnomaly }} />);

    await user.click(screen.getByRole("button", { name: "Open actions" }));
    await user.click(await screen.findByRole("menuitem", { name: /Flag as acknowledged/ }));

    await waitFor(() => expect(acknowledgeAnomaly).toHaveBeenCalledWith("anomaly-1"));
  });

  it("keeps the capability matrix available as a separate action", async () => {
    const user = userEvent.setup();
    const onOpenCapabilityMatrix = vi.fn();

    render(
      <Harness context={anomalyContext} toast={stubToast()} onOpenCapabilityMatrix={onOpenCapabilityMatrix} />
    );

    await user.click(screen.getByRole("button", { name: "Open actions" }));
    await user.click(await screen.findByRole("menuitem", { name: /Open provider capability matrix/ }));

    expect(onOpenCapabilityMatrix).toHaveBeenCalledWith("AMC");
  });
});

const openGap: QualityCompositeGapResponse = {
  ...qualityGapContext, status: "Open", estimatedMissingEvents: 12, severity: "Significant"
};
const resolvedGap: QualityCompositeGapResponse = { ...openGap, status: "Resolved" };

function snapshot(revision: number, gaps: QualityCompositeGapResponse[], observedSecond = revision) {
  const timestamp = `2026-07-01T14:08:0${observedSecond}Z`;
  return buildDataQualityPanelModel({
    timestamp, recentAnomalies: [], recentGaps: [],
    composite: {
      version: `quality-v${revision}`, observedAt: timestamp, openGaps: gaps,
      components: [], compositeScore: 90, status: "Amber", isPartial: false, coverageWeight: 1,
      symbols: [], anomalyCount: 0
    }
  });
}

function setupGap(remediateQualityGap: CellActionApi["remediateQualityGap"]) {
  const toast = stubToast();
  const refresh = vi.fn().mockResolvedValue(undefined);
  const storage = { getItem: () => null, setItem: vi.fn(), removeItem: vi.fn() };
  const hook = renderHook((model: ReturnType<typeof snapshot> | null) => ({
    actions: useCellActions({
      toast, api: { remediateQualityGap },
      qualityPanel: { loading: false, model, error: model ? null : "Unavailable", refresh },
      onAfterMutation: refresh
    }),
    history: useActivityLog().entries
  }), {
    initialProps: snapshot(1, [openGap]) as ReturnType<typeof snapshot> | null,
    wrapper: ({ children }) => <ActivityLogProvider storage={storage}>{children}</ActivityLogProvider>
  });
  const run = (target = qualityGapContext) => hook.result.current.actions.run(target, "backfill");
  return { ...hook, toast, refresh, run };
}

describe("quality-gap remediation receipts", () => {
  it.each([
    { status: "None", httpStatus: 202 },
    { status: "None", httpStatus: 200 },
    { status: "Completed", httpStatus: 202 }
  ])("keeps $httpStatus / $status pending across a dashboard refresh", async (outcome) => {
    const submit = vi.fn().mockResolvedValue({ ...qualityGapContext, ...outcome });
    const { result, run, toast, rerender, refresh } = setupGap(submit);
    await act(async () => { run(); run(); });
    expect(submit).toHaveBeenCalledTimes(1);
    expect(refresh).toHaveBeenCalledTimes(1);
    rerender(snapshot(2, [openGap]));
    const receipt = result.current.actions.gapNotice;
    expect(receipt?.title).toMatch(/request accepted.*pending/i);
    for (const value of [openGap.provider, openGap.gapId, openGap.from, openGap.to, "quality-v1"]) {
      expect(receipt?.detail).toContain(value);
    }
    expect(toast.info).toHaveBeenCalledWith(receipt?.title, receipt?.detail);
    expect(toast.success).not.toHaveBeenCalled();
    expect(result.current.history).toMatchObject([{ ...receipt, tone: "default" }]);
  });

  it("matches a normalized provider and records the UTC job dates separately from the gap interval", async () => {
    const submit = vi.fn().mockResolvedValue({
      ...qualityGapContext, provider: " Polygon ", status: "Completed",
      gapStart: openGap.from, gapEnd: openGap.to, from: "2026-07-01", to: "2026-07-01"
    });
    const { result, run } = setupGap(submit);
    await act(async () => run());
    expect(result.current.actions.gapNotice?.title).toMatch(/verification pending/i);
    expect(result.current.actions.gapNotice?.detail).toContain("Backfill dates 2026-07-01 to 2026-07-01 UTC");
    expect(result.current.actions.gapNotice?.detail).toContain(openGap.from);
    expect(result.current.actions.gapNotice?.detail).toContain(openGap.to);
  });

  it("requires explicit newer resolution evidence for the same gap and reconciles the receipt", async () => {
    const submit = vi.fn().mockResolvedValue({ ...qualityGapContext, status: "Completed", httpStatus: 200 });
    const { result, run, toast, rerender, refresh } = setupGap(submit);
    await act(async () => run());
    expect(refresh).toHaveBeenCalledTimes(1);
    for (const model of [
      null, snapshot(1, [resolvedGap], 2), snapshot(2, [resolvedGap], 1),
      snapshot(3, []), snapshot(4, [{ ...resolvedGap, provider: "other" }]),
      snapshot(5, [{ ...resolvedGap, from: openGap.to }])
    ]) {
      rerender(model);
      expect(result.current.actions.gapNotice?.title).toMatch(/verification pending/i);
    }
    rerender(snapshot(6, [openGap]));
    expect(result.current.actions.gapNotice?.title).toMatch(/gap remains open/i);
    expect(toast.warning).toHaveBeenCalledWith(expect.stringMatching(/gap remains open/i), expect.stringContaining("quality-v6"));
    expect(toast.success).not.toHaveBeenCalled();
    expect(result.current.history).toMatchObject([result.current.actions.gapNotice]);
    rerender(snapshot(7, [resolvedGap]));
    expect(result.current.actions.gapNotice?.title).toBe("Verified resolved");
    expect(toast.success).toHaveBeenCalledWith("Verified resolved", expect.stringContaining("quality-v7"));
    expect(result.current.history).toMatchObject([result.current.actions.gapNotice]);
  });

  it.each([
    [403, "Permission denied", "Permission denied"],
    [409, "The data-quality snapshot changed. Refresh before remediating this gap.", "conflict"],
    [409, "A remediation guardrail is active.", "skipped"],
    [502, "The provider did not complete the backfill.", "unsuccessful"]
  ] as const)("preserves the actionable %d refusal for the submitted gap", async (status, message, title) => {
    const error = createApiErrorFromResponseBody("/quality/gaps/TSLA", status, JSON.stringify({ message }));
    const { result, run, toast, refresh } = setupGap(vi.fn().mockRejectedValue(error));
    await act(async () => run());
    const notice = result.current.actions.gapNotice;
    expect(notice?.detail).toContain(message);
    expect(notice?.title).toContain(title);
    expect(result.current.history).toMatchObject([notice]);
    expect(toast.success).not.toHaveBeenCalled();
    expect(refresh).not.toHaveBeenCalled();
  });

  it.each([
    { dashboardVersion: "changed" }, { provider: "other" }, { gapStart: openGap.to }, { gapId: "other" }
  ])("withholds mismatched completion for %j", async (change) => {
    const { result, run, refresh } = setupGap(vi.fn().mockResolvedValue({ ...qualityGapContext, status: "Completed", ...change }));
    await act(async () => run());
    expect(result.current.actions.gapNotice?.title).toMatch(/outcome unknown/i);
    expect(refresh).not.toHaveBeenCalled();
  });

  it.each(["Cancelled", "FailedTransient", "FailedPermanent", "Skipped"])(
    "retains the reason for a %s response without claiming completion",
    async (status) => {
      const submit = vi.fn().mockResolvedValue({ ...qualityGapContext, status, message: "Review the provider" });
      const { result, run, refresh, toast } = setupGap(submit);
      await act(async () => run());
      expect(result.current.actions.gapNotice?.title).toMatch(/unsuccessful|skipped/i);
      expect(result.current.actions.gapNotice?.detail).toContain("Review the provider");
      expect(refresh).not.toHaveBeenCalled();
      expect(toast.success).not.toHaveBeenCalled();
    }
  );

  it("does not use observations received before the POST settled to verify completion", async () => {
    let complete!: () => void;
    const submitted = new Promise<void>((resolve) => { complete = resolve; });
    const submit = vi.fn().mockReturnValue(submitted.then(() => ({ ...qualityGapContext, status: "Completed" })));
    const { run, toast, result, rerender } = setupGap(submit);
    act(() => run());
    rerender(snapshot(2, [resolvedGap]));
    await act(async () => complete());
    expect(result.current.actions.gapNotice?.title).toMatch(/verification pending/i);
    expect(toast.success).not.toHaveBeenCalled();
    rerender(snapshot(3, [openGap]));
    expect(result.current.actions.gapNotice?.title).toMatch(/gap remains open/i);
  });

  it("does not publish a late response after leaving the workspace", async () => {
    const submit = vi.fn().mockResolvedValue({ ...qualityGapContext, status: "Completed" });
    const { run, toast, refresh, unmount } = setupGap(submit);
    await act(async () => { run(); unmount(); });
    expect(submit).toHaveBeenCalledTimes(1);
    expect(refresh).not.toHaveBeenCalled();
    expect(toast.info).not.toHaveBeenCalled();
    expect(toast.success).not.toHaveBeenCalled();
  });

  it("refuses a stale menu target, missing provider or server-disabled gap even through the inline dispatcher", () => {
    const submit = vi.fn();
    const { run, rerender } = setupGap(submit);
    act(() => run({ ...qualityGapContext, canBackfill: false }));
    act(() => run({ ...qualityGapContext, provider: null }));
    act(() => run({ ...qualityGapContext, from: "invalid" }));
    rerender(snapshot(2, [openGap]));
    act(() => run());
    expect(submit).not.toHaveBeenCalled();
  });
});
