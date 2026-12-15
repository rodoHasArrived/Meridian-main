import { useEffect, useState } from "react";
import { useNavigate } from "react-router-dom";
import { ArrowRight, Check, Circle, FlaskConical, ListChecks } from "lucide-react";
import {
  primeActivationProgress,
  subscribeToActivationProgress
} from "@/lib/first-run/activation";
import {
  Sheet,
  SheetBody,
  SheetCloseButton,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle
} from "@/components/ui/sheet";
import { formatRelativeAge } from "@/lib/time";
import { cn } from "@/lib/utils";
import {
  buildGettingStartedViewModel,
  type GettingStartedStep,
  type GettingStartedViewModel
} from "./getting-started.view-model";
import type { FirstRunStatus } from "./types";

/**
 * Tracks the host-owned first-run snapshot for the masthead: seeded from the status AppRoot
 * fetched once, then updated in place when a surface reports an outcome later in the session.
 * It never issues its own fetch, so every masthead consumer renders from one consistent snapshot.
 */
export function useActivationProgress(status?: FirstRunStatus | null): {
  liveStatus: FirstRunStatus | null;
  model: GettingStartedViewModel;
} {
  const [liveStatus, setLiveStatus] = useState<FirstRunStatus | null>(status ?? null);

  useEffect(() => {
    setLiveStatus(status ?? null);
    primeActivationProgress(status ?? null);
  }, [status]);

  useEffect(() => subscribeToActivationProgress(setLiveStatus), []);

  return { liveStatus, model: buildGettingStartedViewModel(liveStatus) };
}

/**
 * Masthead chip summarizing first-run activation progress while steps are still outstanding,
 * plus the checklist behind it.
 *
 * The count alone was a dead end: it named a denominator without ever saying which steps
 * were left or where to do them. The host already publishes a label, an action label and a
 * route per outcome, so the chip opens a drawer that walks the user to the next one.
 *
 * Incomplete onboarding stays visible here. Once every step is done the chip leaves the
 * primary masthead and the checklist is reached from the Workstation utilities disclosure.
 * Desktop launch also lives there, so it no longer depends on first-run status.
 *
 * The sample-workspace label is not repeated here: the masthead environment badge is the one
 * persistent place that says the data is sample data.
 */
export function ActivationHeaderProgress({ status }: { status?: FirstRunStatus | null }) {
  const [open, setOpen] = useState(false);
  const { liveStatus, model } = useActivationProgress(status);

  // Kept mounted while the sheet is open so finishing the last step mid-sheet does not
  // pull the drawer's trigger out from under it; it leaves on the next close.
  if (!model.visible || !liveStatus || !(model.triggerVisible || open)) {
    return null;
  }

  return (
    <div className="flex items-center gap-2">
      <button
        type="button"
        aria-label={model.triggerAriaLabel}
        title={model.triggerTitle}
        onClick={() => setOpen(true)}
        className={cn(
          "inline-flex items-center gap-1.5 rounded-[var(--radius-chip)] px-2.5 py-1 text-xs transition-colors",
          "focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[color:var(--interaction-focus)]",
          model.finished
            ? "bg-[var(--state-healthy-bg)] text-[var(--chrome-ok)] hover:bg-[var(--topbar-field-bg)]"
            : "bg-[var(--topbar-field-bg)] text-[var(--topbar-text)] hover:bg-[var(--topbar-field-border)] hover:text-[var(--topbar-text)]"
        )}
      >
        {model.finished ? <Check size={13} aria-hidden="true" /> : <ListChecks size={13} aria-hidden="true" />}
        {model.triggerLabel}
      </button>

      <GettingStartedSheet open={open} onOpenChange={setOpen} status={liveStatus} model={model} />
    </div>
  );
}

/** The getting-started checklist drawer, shared by the masthead chip and the utilities entry. */
export function GettingStartedSheet({
  open,
  onOpenChange,
  status,
  model
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  status: FirstRunStatus;
  model: GettingStartedViewModel;
}) {
  const navigate = useNavigate();

  const openStep = (route: string) => {
    onOpenChange(false);
    navigate(route);
  };

  return (
    <Sheet open={open} onOpenChange={onOpenChange}>
      <SheetContent aria-labelledby="getting-started-title" aria-describedby="getting-started-summary" side="right">
        <SheetHeader>
          <div className="flex items-start justify-between gap-3">
            <div className="min-w-0">
              <SheetTitle id="getting-started-title">{model.headline}</SheetTitle>
              <SheetDescription id="getting-started-summary">{model.summary}</SheetDescription>
            </div>
            <SheetCloseButton onClick={() => onOpenChange(false)} />
          </div>
        </SheetHeader>
        <SheetBody>
          {status.workspace.isSample ? (
            <section aria-label="Workspace safety context" className="mb-4 space-y-2 border border-border p-3">
              <h3 className="flex items-center gap-2 text-sm font-semibold"><FlaskConical size={14} aria-hidden="true" />{status.workspace.badge}</h3>
              <p className="text-sm text-muted-foreground">{status.workspace.safetyMessage}</p>
            </section>
          ) : null}
          <ol className="space-y-2">
            {model.steps.map((step) => (
              <li key={step.key}>
                <GettingStartedRow step={step} onOpen={openStep} />
              </li>
            ))}
          </ol>
        </SheetBody>
      </SheetContent>
    </Sheet>
  );
}

function GettingStartedRow({
  step,
  onOpen
}: {
  step: GettingStartedStep;
  onOpen: (route: string) => void;
}) {
  return (
    <div
      className={cn(
        "rounded-[var(--radius-card)] border p-3",
        step.isNext ? "border-primary/50 bg-primary/5" : "border-border/60 bg-transparent"
      )}
    >
      <div className="flex items-start gap-2.5">
        <span
          className={cn("mt-0.5 shrink-0", step.isComplete ? "text-success" : "text-muted-foreground")}
          aria-hidden="true"
        >
          {step.isComplete ? <Check className="h-4 w-4" /> : <Circle className="h-4 w-4" />}
        </span>
        <div className="min-w-0 flex-1">
          <p className={cn("text-sm", step.isComplete ? "text-muted-foreground line-through" : "text-foreground")}>
            {step.label}
          </p>
          <p className="mt-0.5 text-xs text-muted-foreground">
            {step.isComplete ? formatDoneLabel(step.completedAtUtc) : step.isNext ? "Next step" : "Not done yet"}
          </p>
        </div>
        <button
          type="button"
          onClick={() => onOpen(step.route)}
          className="inline-flex shrink-0 items-center gap-1 rounded-[var(--radius-button)] border border-border/60 px-2 py-1 text-xs text-foreground transition-colors hover:bg-secondary/60 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[color:var(--interaction-focus)]"
        >
          {step.isComplete ? "Revisit" : step.actionLabel}
          <ArrowRight className="h-3 w-3" aria-hidden="true" />
        </button>
      </div>
    </div>
  );
}

/** "Done 5h ago" or, past the relative-age window, "Done since May 8, 2026" with the month kept capitalised. */
function formatDoneLabel(completedAtUtc: string | null): string {
  const age = formatRelativeAge(completedAtUtc);
  return age.startsWith("since ") ? `Done ${age}` : `Done ${age.toLowerCase()}`;
}
