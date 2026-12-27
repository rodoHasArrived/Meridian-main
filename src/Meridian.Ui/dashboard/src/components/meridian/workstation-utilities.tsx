import { usePersonalDesk } from "./personal-workstation";
import { useEffect, useRef, useState, type FocusEvent } from "react";
import { History, ListChecks, MonitorUp, SlidersHorizontal } from "lucide-react";
import { Popover } from "@/components/ui/popover";
import { GettingStartedSheet, useActivationProgress } from "@/features/first-run/activation-progress";
import type { FirstRunStatus } from "@/features/first-run/types";
import { apiPostJson } from "@/lib/api";
import { useActivityLog } from "@/lib/activity-log/store";
import { WORKSTATION_API_ENDPOINTS } from "@/lib/workstation-endpoints";
import type { SessionInfo } from "@/types";

export interface WorkstationUtilitiesProps {
  firstRunStatus?: FirstRunStatus | null;
  session: SessionInfo | null;
  signedInUsername?: string | null;
  /** Opens the activity drawer; the entry is only shown on constrained (narrow) layouts. */
  onOpenActivity?: () => void;
  /** Desktop page the launch request opens. */
  desktopPage?: string;
}

type DesktopLaunchState =
  | { kind: "idle" }
  | { kind: "pending" }
  | { kind: "requested" }
  | { kind: "failed"; message: string };

const ITEM_CLASS =
  "flex w-full items-center gap-2 rounded-[var(--radius-button)] px-2 py-1.5 text-left text-sm text-foreground transition-colors hover:bg-secondary/60 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[color:var(--interaction-focus)] aria-disabled:opacity-60";

/**
 * The first enabled button the operator can actually reach. Entries hidden by layout CSS (the
 * constrained-only activity entry on wide screens) cannot take focus, so they are skipped.
 */
function firstVisibleButton(panel: HTMLElement | null): HTMLElement | null {
  if (!panel) return null;
  const buttons = Array.from(panel.querySelectorAll<HTMLButtonElement>("button"));
  return (
    buttons.find((button) => {
      if (button.disabled) return false;
      const constrained = button.closest<HTMLElement>(".workstation-utilities__constrained-only");
      return !constrained || window.getComputedStyle(constrained).display !== "none";
    }) ?? null
  );
}

/**
 * Masthead Utilities disclosure: the secondary items that do not need to sit in the primary
 * masthead row. Environment, trust summary, the critical decision pill and notifications stay
 * in the primary masthead; this holds the completed getting-started checklist, the desktop
 * workstation launch, activity history on constrained layouts and the operator session details.
 *
 * Opening the disclosure is inert: the desktop launch request is only sent from its own
 * explicit action. Escape closes the disclosure and returns focus to its trigger.
 */
export function WorkstationUtilities({
  firstRunStatus,
  session,
  signedInUsername = null,
  onOpenActivity,
  desktopPage = "Portfolio"
}: WorkstationUtilitiesProps) {
  const desk = usePersonalDesk();
  const triggerRef = useRef<HTMLButtonElement>(null);
  const panelRef = useRef<HTMLDivElement>(null);
  const [open, setOpen] = useState(false);
  const [checklistOpen, setChecklistOpen] = useState(false);
  const [launch, setLaunch] = useState<DesktopLaunchState>({ kind: "idle" });
  const { liveStatus, model } = useActivationProgress(firstRunStatus);
  const activityLog = useActivityLog();
  const showChecklistEntry = Boolean(liveStatus) && model.visible && model.finished;

  useEffect(() => {
    if (!open) return;
    firstVisibleButton(panelRef.current)?.focus();
  }, [open]);

  const close = () => {
    setOpen(false);
    triggerRef.current?.focus();
  };

  const toggle = () => {
    if (open) {
      close();
      return;
    }
    setLaunch((current) => (current.kind === "pending" ? current : { kind: "idle" }));
    setOpen(true);
  };

  // Tabbing past the last item leaves the disclosure: close it without pulling focus back.
  const handlePanelBlur = (event: FocusEvent<HTMLDivElement>) => {
    const next = event.relatedTarget;
    if (!(next instanceof Node)) return;
    if (panelRef.current?.contains(next) || triggerRef.current?.contains(next)) return;
    setOpen(false);
  };

  const openChecklist = () => {
    close();
    setChecklistOpen(true);
  };

  const openActivity = () => {
    close();
    activityLog.markAllSeen();
    onOpenActivity?.();
  };

  const launchDesktop = async () => {
    if (launch.kind === "pending") return;
    setLaunch({ kind: "pending" });
    try {
      await apiPostJson(WORKSTATION_API_ENDPOINTS.desktopLaunch, { page: desktopPage });
      setLaunch({ kind: "requested" });
    } catch (error) {
      setLaunch({
        kind: "failed",
        message: error instanceof Error && error.message ? error.message : "The desktop launch request failed."
      });
    }
  };

  const activityLabel = activityLog.unseenCount > 0
    ? `Activity history — ${activityLog.unseenCount} new`
    : "Activity history";

  return (
    <>
      <button
        ref={triggerRef}
        type="button"
        title="Workstation utilities"
        aria-haspopup="dialog"
        aria-expanded={open}
        onClick={toggle}
        className="workstation-utilities-trigger relative inline-flex h-9 w-9 items-center justify-center rounded-[var(--radius-button)] border border-border/60 bg-transparent text-muted-foreground transition-colors hover:bg-secondary/60 hover:text-foreground focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[color:var(--interaction-focus)]"
      >
        <SlidersHorizontal className="h-4 w-4" aria-hidden="true" />
        <span className="sr-only">Workstation utilities</span>
        {activityLog.unseenCount > 0 ? (
          // The standalone activity trigger (and its badge) is hidden on constrained layouts, so
          // the utilities trigger carries the unseen-activity signal there instead.
          <span className="workstation-utilities__constrained-only" data-testid="workstation-utilities-unseen">
            <span className="sr-only">, {activityLog.unseenCount} new activity</span>
            <span
              aria-hidden="true"
              className="absolute -right-1 -top-1 inline-flex h-4 min-w-4 items-center justify-center rounded-full border border-background bg-primary px-1 font-mono text-xs font-semibold leading-none text-background"
            >
              {activityLog.unseenCount > 99 ? "99+" : activityLog.unseenCount}
            </span>
          </span>
        ) : null}
      </button>

      <Popover
        open={open}
        onClose={close}
        anchorEl={triggerRef.current}
        position="bottom"
        ariaLabel="Workstation utilities"
        className="max-w-[300px]"
      >
        <div ref={panelRef} className="space-y-3" onBlur={handlePanelBlur}>
          <section aria-label="Operator session" className="space-y-1">
            <h3 className="text-xs font-semibold uppercase tracking-[0.1em] text-muted-foreground">Operator session</h3>
            {session ? (
              <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-0.5 text-xs">
                <dt className="text-muted-foreground">Operator</dt>
                <dd className="truncate">{signedInUsername ?? "Not loaded yet"}</dd>
                <dt className="text-muted-foreground">Role</dt>
                <dd className="truncate">{session.role}</dd>
                <dt className="text-muted-foreground">Desk</dt>
                <dd className="truncate">{session.displayName}</dd>
                <dt className="text-muted-foreground">Environment</dt>
                <dd className="truncate uppercase">{session.environment}</dd>
              </dl>
            ) : (
              <p className="text-xs text-muted-foreground">Loading session...</p>
            )}
          </section>

          <ul className="space-y-0.5" aria-label="Utilities">
            {onOpenActivity ? (
              <li className="workstation-utilities__constrained-only">
                <button type="button" className={ITEM_CLASS} onClick={openActivity}>
                  <History className="h-4 w-4 shrink-0" aria-hidden="true" />
                  {activityLabel}
                </button>
              </li>
            ) : null}
            {showChecklistEntry ? (
              <li>
                <button type="button" className={ITEM_CLASS} onClick={openChecklist}>
                  <ListChecks className="h-4 w-4 shrink-0" aria-hidden="true" />
                  Getting started checklist
                </button>
              </li>
            ) : null}
            <li>
              <button
                type="button"
                className={ITEM_CLASS}
                onClick={() => void launchDesktop()}
                aria-disabled={launch.kind === "pending"}
                aria-busy={launch.kind === "pending"}
              >
                <MonitorUp className="h-4 w-4 shrink-0" aria-hidden="true" />
                {launch.kind === "pending" ? "Opening desktop workstation…" : "Open desktop workstation"}
              </button>
              {launch.kind === "requested" ? (
                <p role="status" className="px-2 pt-1 text-xs text-muted-foreground">
                  Desktop launch requested.
                </p>
              ) : null}
              {launch.kind === "failed" ? (
                <p role="alert" className="px-2 pt-1 text-xs text-danger">
                  Could not open the desktop workstation: {launch.message}
                </p>
              ) : null}
            </li>
            {desk && <li>
              <button type="button" className={ITEM_CLASS} onClick={() => { close(); desk.setPanel("arrange"); }}>
                <SlidersHorizontal className="size-4" aria-hidden="true" />
                Personalize workstation
              </button>
            </li>}
          </ul>
        </div>
      </Popover>

      {liveStatus && showChecklistEntry ? (
        <GettingStartedSheet open={checklistOpen} onOpenChange={setChecklistOpen} status={liveStatus} model={model} />
      ) : null}
    </>
  );
}
