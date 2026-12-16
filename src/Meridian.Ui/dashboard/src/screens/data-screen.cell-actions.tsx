import {
  CheckCircle2,
  DatabaseZap,
  MoreHorizontal,
  ShieldCheck,
  Table2,
  Trash2
} from "lucide-react";
import {
  useCallback,
  useEffect,
  useId,
  useMemo,
  useRef,
  useState,
  type KeyboardEvent as ReactKeyboardEvent,
  type MouseEvent as ReactMouseEvent,
  type ReactNode
} from "react";
import {
  ContextMenu,
  useContextMenu,
  type ContextMenuEntry,
  type ContextMenuPosition
} from "@/components/ui/context-menu";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle
} from "@/components/ui/dialog";
import { Button } from "@/components/ui/button";
import { acknowledgeAnomaly, archiveSymbol, getSymbols, remediateQualityGap } from "@/lib/api";
import { marketDataDeskPath } from "@/lib/workspace";
import { useActivityLog } from "@/lib/activity-log/store";
import type { ActivityEntryInput } from "@/lib/activity-log/types";
import { describeApiError, isApiError } from "@/lib/api-errors";
import type { ToastApi } from "@/components/ui/toast";
import { cn } from "@/lib/utils";
import type { DataQualityPanelViewModel } from "./data-screen.data-quality.view-model";
import { gapActionDisabledReason, gapBackfillRange, useGapRemediation, type GapNotice } from "./data-screen.gap-remediation";

/**
 * Contextual actions on the data itself: right-click (or the hover-revealed "⋯" affordance) on a
 * coverage-gap row or an anomaly surfaces the operations that live on that datum — backfill,
 * exclude, master, acknowledge, compare — routed through the workstation endpoint layer rather
 * than a separate jobs screen three clicks away.
 */

/** A red coverage-gap cell: an active symbol with no security-master record. */
export interface CoverageGapCellContext {
  kind: "coverage-gap";
  symbol: string;
  sourcesLabel: string;
}

/** An anomalous tick flagged by the quality monitor. */
export interface AnomalyCellContext {
  kind: "anomaly";
  symbol: string;
  anomalyId: string;
  anomalyType: string;
  timestamp: string;
  provider: string | null;
}

/** A server-resolved open quality gap from the canonical composite dashboard. */
export interface QualityGapCellContext {
  kind: "quality-gap";
  symbol: string;
  gapId: string;
  eventType: string;
  dashboardVersion: string;
  provider: string | null;
  from: string;
  to: string;
  canBackfill: boolean;
  disabledReason: string | null;
}

export type QualityException = AnomalyCellContext | QualityGapCellContext;
export type CellActionContext = CoverageGapCellContext | QualityException;

/** Stable identifiers for every contextual action, shared by the builder, hook, and tests. */
export type CellActionId =
  | "backfill"
  | "master"
  | "exclude"
  | "acknowledge"
  | "compare-providers"
  | "open-capability-matrix";

export interface BuildCellActionsOptions {
  /** Disable mutating actions while another action for the same context is in flight. */
  busy?: boolean;
  backfillDisabled?: boolean;
}

/**
 * Pure projection of a cell context onto its context-menu entries. Every actionable item routes
 * back through {@link onAction}; the hook decides what each id does (direct call vs confirm gate).
 */
export function buildCellActions(
  context: CellActionContext,
  onAction: (actionId: CellActionId) => void,
  options: BuildCellActionsOptions = {}
): ContextMenuEntry[] {
  const busy = options.busy ?? false;
  const backfillDisabled = busy || options.backfillDisabled;
  const item = (
    id: CellActionId,
    label: string,
    icon: ReactNode,
    extra: { danger?: boolean; disabled?: boolean } = {}
  ): ContextMenuEntry => ({
    id,
    type: "item",
    label,
    icon,
    danger: extra.danger,
    disabled: extra.disabled,
    onSelect: () => onAction(id)
  });

  if (context.kind === "coverage-gap") {
    return [
      item("backfill", "Backfill symbol…", <DatabaseZap className="h-4 w-4" aria-hidden="true" />, { disabled: backfillDisabled }),
      item("master", "Master this symbol", <ShieldCheck className="h-4 w-4" aria-hidden="true" />, { disabled: busy }),
      { id: "coverage-divider", type: "divider" },
      item("open-capability-matrix", "Open provider capability matrix", <Table2 className="h-4 w-4" aria-hidden="true" />),
      { id: "coverage-danger-divider", type: "divider" },
      item("exclude", "Stop monitoring…", <Trash2 className="h-4 w-4" aria-hidden="true" />, {
        danger: true, disabled: busy || !hasMonitoringTarget(context.symbol)
      })
    ];
  }

  if (context.kind === "quality-gap") {
    const range = gapBackfillRange(context);
    return [
      item("backfill", range ? `Backfill ${range}` : "Backfill unavailable", <DatabaseZap className="h-4 w-4" aria-hidden="true" />, {
        disabled: backfillDisabled || Boolean(gapActionDisabledReason(context))
      }),
      item("compare-providers", "Compare across providers", <Table2 className="h-4 w-4" aria-hidden="true" />),
      { id: "quality-gap-divider", type: "divider" },
      item("open-capability-matrix", "Open provider capability matrix", <Table2 className="h-4 w-4" aria-hidden="true" />)
    ];
  }

  return [
    item("acknowledge", "Flag as acknowledged", <CheckCircle2 className="h-4 w-4" aria-hidden="true" />, { disabled: busy }),
    item("backfill", "Backfill symbol…", <DatabaseZap className="h-4 w-4" aria-hidden="true" />, { disabled: backfillDisabled }),
    item("compare-providers", "Compare across providers", <Table2 className="h-4 w-4" aria-hidden="true" />),
    { id: "anomaly-divider", type: "divider" },
    item("open-capability-matrix", "Open provider capability matrix", <Table2 className="h-4 w-4" aria-hidden="true" />)
  ];
}

/** A pending destructive action awaiting operator confirmation. */
interface CellActionConfirmState {
  title: string;
  description: string;
  confirmLabel: string;
  run: () => Promise<void>;
}

export interface CellActionApi {
  remediateQualityGap: typeof remediateQualityGap;
  archiveSymbol: typeof archiveSymbol;
  getSymbols: typeof getSymbols;
  acknowledgeAnomaly: typeof acknowledgeAnomaly;
}

const defaultCellActionApi: CellActionApi = {
  remediateQualityGap,
  archiveSymbol,
  getSymbols,
  acknowledgeAnomaly
};

function hasMonitoringTarget(symbol: string) {
  return typeof symbol === "string" && symbol.trim().length > 0 && symbol.trim() !== "?";
}

// RC001 is a retained quality report with multiple sources. Its rows cannot verify monitoring changes.
async function stopMonitoring(api: CellActionApi, symbol: string, signal: AbortSignal) {
  const target = symbol.trim().toUpperCase();
  const recovery = "Check the watchlist before retrying.";
  const receipt = await api.archiveSymbol(symbol).catch((error) => {
    if (isApiError(error) && error.status >= 400 && error.status < 500) throw error;
    throw new Error(`No final archive receipt was received for ${target}. ${recovery}`, { cause: error });
  });
  if (signal.aborted) return;
  if (receipt?.httpStatus !== 200 || typeof receipt.archived !== "string" || receipt.archived.trim().toUpperCase() !== target
    || typeof receipt.message !== "string" || !receipt.message.trim() || ("success" in receipt && receipt.success !== true)) {
    throw new Error(`The archive receipt did not confirm ${target}. ${recovery}`);
  }

  const configured = await api.getSymbols({ signal, allowDevelopmentFallback: false, requireCompleteResponse: true }).catch((error) => {
    throw new Error(`The configured symbol list could not be verified. ${recovery}`, { cause: error });
  });
  if (signal.aborted) return;
  if (!Array.isArray(configured) || configured.some((row) => typeof row?.symbol !== "string" || !row.symbol.trim()
    || (row.status !== "Active" && row.status !== "Monitored"))) {
    throw new Error(`The configured symbol list was invalid. ${recovery}`);
  }
  if (configured.some((row) => row.symbol.trim().toUpperCase() === target)) {
    throw new Error(`${target} is still in the configured symbol list. ${recovery}`);
  }
}

export interface UseCellActionsOptions {
  toast: ToastApi;
  onBackfillSymbol?: (symbol: string, provider?: string | null) => void;
  qualityPanel?: DataQualityPanelViewModel;
  /** Reuse the coverage-gaps draft flow for "Master this symbol". */
  onMasterSymbol?: (symbol: string) => void;
  onCompare?: (context: QualityException) => void;
  onOpenCapabilityMatrix?: (symbol: string) => void;
  /** Re-fetch the owning panel after a successful mutation. */
  onAfterMutation?: () => void;
  /** Injectable endpoint surface for tests. */
  api?: Partial<CellActionApi>;
}

export interface UseCellActionsResult {
  /** Open the context menu for a cell from a right-click or the hover-revealed trigger. */
  openFor: (
    event: ReactMouseEvent<HTMLElement> | ReactKeyboardEvent<HTMLElement>,
    context: CellActionContext
  ) => void;
  /** Menu wiring to spread onto {@link ContextMenu}. */
  menu: {
    open: boolean;
    position: ContextMenuPosition | null;
    items: ContextMenuEntry[];
    close: () => void;
    label: string;
  };
  /** Pending destructive confirmation, or null. */
  confirm: CellActionConfirmState | null;
  resolveConfirm: (accept: boolean) => void;
  /** True while a mutating action is in flight. */
  running: boolean;
  gapNotice: GapNotice | null;
  /** Execute a known action directly for an accessible inline affordance. */
  run: (context: CellActionContext, actionId: CellActionId) => void;
}

/**
 * Shared contextual-action hook for the Data screen. Owns a single context menu whose entries are
 * derived from the currently targeted cell, executes mutating actions through the workstation
 * endpoint layer, gates destructive actions behind a confirm dialog, and reports outcomes on toast.
 */
export function useCellActions(options: UseCellActionsOptions): UseCellActionsResult {
  const { toast, onMasterSymbol, onCompare, onOpenCapabilityMatrix, onAfterMutation, onBackfillSymbol, qualityPanel } = options;
  const optionsApi = options.api;
  const api = useMemo<CellActionApi>(() => ({ ...defaultCellActionApi, ...optionsApi }), [optionsApi]);
  const activityLog = useActivityLog();
  const menu = useContextMenu();
  const opener = useRef<HTMLElement | null>(null);
  const [context, setContext] = useState<CellActionContext | null>(null);
  const [actionRunning, setRunning] = useState(false);
  const { run: remediate, notice: gapNotice, running: remediating } =
    useGapRemediation(toast, api.remediateQualityGap, qualityPanel, onAfterMutation);
  const running = actionRunning || remediating;
  const [confirm, setConfirm] = useState<CellActionConfirmState | null>(null);
  const confirming = useRef(false);
  const scope = useRef<AbortController | null>(null);

  // Leaving this panel cancels readback and local feedback, never an already submitted mutation.
  useEffect(() => {
    const controller = new AbortController();
    scope.current = controller;
    return () => controller.abort();
  }, []);

  const openFor = useCallback(
    (
      event: ReactMouseEvent<HTMLElement> | ReactKeyboardEvent<HTMLElement>,
      target: CellActionContext
    ) => {
      opener.current = event.currentTarget.matches("button")
        ? event.currentTarget : event.currentTarget.querySelector('button[aria-haspopup="menu"]');
      setContext(target);
      if ("clientX" in event && (event.clientX !== 0 || event.clientY !== 0)) {
        menu.onContextMenu(event as ReactMouseEvent<HTMLElement>);
        return;
      }
      // Keyboard / synthetic activation: anchor to the triggering element instead of (0,0).
      event.preventDefault();
      const rect = event.currentTarget.getBoundingClientRect();
      menu.openAt({ x: rect.left, y: rect.bottom + 4 });
    },
    [menu]
  );

  const runAction = useCallback(
    async (
      successTitle: string,
      fallback: string,
      effect: (signal: AbortSignal) => Promise<unknown>,
      activity?: { kind: string; tone?: ActivityEntryInput["tone"]; route?: string; routeLabel?: string; detail?: string }
    ) => {
      const signal = scope.current?.signal;
      if (!signal || signal.aborted) return;
      setRunning(true);
      try {
        await effect(signal);
        if (signal.aborted) return;
        toast.success(successTitle, activity?.detail);
        if (activity) {
          activityLog.record({
            kind: activity.kind,
            title: successTitle,
            detail: activity.detail,
            tone: activity.tone ?? "success",
            route: activity.route,
            routeLabel: activity.routeLabel
          });
        }
        onAfterMutation?.();
      } catch (error) {
        if (!signal.aborted) toast.danger(fallback, describeApiError(error, fallback).summary);
      } finally {
        if (!signal.aborted) setRunning(false);
      }
    },
    [toast, onAfterMutation, activityLog]
  );

  const runFor = useCallback(
    (target: CellActionContext, actionId: CellActionId) => {
      const { symbol } = target;
      switch (actionId) {
        case "backfill":
          if (running) return;
          if (target.kind === "quality-gap") {
            void remediate(target);
            return;
          }
          opener.current?.focus();
          onBackfillSymbol?.(symbol, target.kind === "anomaly" ? target.provider : null);
          return;
        case "master":
          onMasterSymbol?.(symbol);
          return;
        case "acknowledge":
          if (target.kind === "anomaly") {
            const anomalyId = target.anomalyId;
            void runAction(
              `Acknowledged anomaly for ${symbol}`,
              `Could not acknowledge the anomaly for ${symbol}.`,
              () => api.acknowledgeAnomaly(anomalyId),
              { kind: "quality.anomaly.acknowledge", route: "/data", routeLabel: "Data" }
            );
          }
          return;
        case "compare-providers":
          // Give Dialog a persistent restore target before the menu unmounts.
          opener.current?.focus();
          if (target.kind !== "coverage-gap") onCompare?.(target);
          return;
        case "open-capability-matrix":
          onOpenCapabilityMatrix?.(symbol);
          return;
        case "exclude":
          if (target.kind !== "coverage-gap" || running || confirm || !hasMonitoringTarget(symbol)) return;
          opener.current?.focus();
          setConfirm({
            title: `Stop monitoring ${symbol}?`,
            description: `This removes ${symbol} from the configured symbol list. Historical data is preserved. The coverage report may still list ${symbol} if another source tracks it or the report predates this change.`,
            confirmLabel: "Stop monitoring",
            run: () =>
              runAction(
                `Stopped monitoring ${symbol}`,
                `Monitoring change unconfirmed for ${symbol}`,
                (signal) => stopMonitoring(api, symbol, signal),
                {
                  kind: "symbol.exclude",
                  tone: "warning",
                  route: marketDataDeskPath("watchlist"),
                  routeLabel: "Re-add in watchlist",
                  detail: `The coverage report may still list ${symbol}.`
                }
              )
          });
          return;
        default:
          return;
      }
    },
    [api, confirm, runAction, running, remediate, onBackfillSymbol, onMasterSymbol, onCompare, onOpenCapabilityMatrix]
  );

  const dispatch = useCallback(
    (actionId: CellActionId) => {
      if (context) runFor(context, actionId);
    },
    [context, runFor]
  );

  const resolveConfirm = useCallback(
    (accept: boolean) => {
      if (!confirm || confirming.current) {
        return;
      }
      if (!accept) {
        setConfirm(null);
        return;
      }
      // React may batch repeated activation before the buttons become disabled.
      confirming.current = true;
      void confirm.run().finally(() => {
        confirming.current = false;
        if (!scope.current?.signal.aborted) setConfirm(null);
      });
    },
    [confirm]
  );

  const items = context ? buildCellActions(context, dispatch, {
    busy: running,
    backfillDisabled: context.kind === "quality-gap"
      ? Boolean(gapActionDisabledReason(context, qualityPanel))
      : !onBackfillSymbol
  }) : [];

  return {
    openFor,
    menu: {
      open: menu.open,
      position: menu.position,
      items,
      close: menu.closeMenu,
      label: "Cell actions"
    },
    confirm,
    resolveConfirm,
    running,
    gapNotice,
    run: runFor
  };
}

/**
 * The hover/focus-revealed "⋯" affordance that pairs with the invisible right-click gesture. Lives
 * inside a `group` row; stays out of the way until the row is hovered or the trigger is focused.
 */
export function CellActionTrigger({
  onOpen,
  label,
  className
}: {
  onOpen: (event: ReactMouseEvent<HTMLElement> | ReactKeyboardEvent<HTMLElement>) => void;
  label: string;
  className?: string;
}) {
  return (
    <button
      type="button"
      aria-label={label}
      aria-haspopup="menu"
      onClick={onOpen}
      className={cn(
        "inline-flex h-6 w-6 shrink-0 items-center justify-center rounded-[2px] text-muted-foreground transition-opacity",
        "opacity-0 focus-visible:opacity-100 focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40",
        "group-hover:opacity-100 group-focus-within:opacity-100 hover:text-foreground",
        className
      )}
    >
      <MoreHorizontal className="h-4 w-4" aria-hidden="true" />
    </button>
  );
}

/** Confirmation gate for destructive contextual actions (e.g. excluding a symbol). */
export function CellActionConfirmDialog({
  confirm,
  running,
  onResolve
}: {
  confirm: CellActionConfirmState | null;
  running: boolean;
  onResolve: (accept: boolean) => void;
}) {
  const titleId = useId();
  const descriptionId = useId();
  return (
    <Dialog
      open={confirm !== null}
      onOpenChange={(open) => {
        // Ignore backdrop/Escape dismissal while the action is still running.
        if (!open && !running) {
          onResolve(false);
        }
      }}
    >
      {confirm ? (
        <DialogContent className="max-w-md" aria-labelledby={titleId} aria-describedby={descriptionId}>
          <DialogHeader>
            <DialogTitle id={titleId}>{confirm.title}</DialogTitle>
            <DialogDescription id={descriptionId}>{confirm.description}</DialogDescription>
          </DialogHeader>
          <div className="mt-4 flex justify-end gap-2">
            <Button type="button" variant="outline" onClick={() => onResolve(false)} disabled={running}>
              Cancel
            </Button>
            <Button type="button" variant="destructive" onClick={() => onResolve(true)} disabled={running}>
              {running ? "Working…" : confirm.confirmLabel}
            </Button>
          </div>
        </DialogContent>
      ) : null}
    </Dialog>
  );
}

/** Re-export for consumers rendering the menu inline. */
export { ContextMenu };
