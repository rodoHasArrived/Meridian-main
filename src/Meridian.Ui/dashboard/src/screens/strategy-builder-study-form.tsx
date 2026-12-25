// Form pieces every research study shares: a labelled input, the run row, the form wrapper and
// the box for a request that failed before the service answered.
import type { FormEvent, ReactNode } from "react";
import { PlayCircle } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { STUDY_RUNNING_STATUS } from "@/screens/strategy-builder-screen.copy";

export function LabeledInput({ id, label, hint, error, value, onChange, placeholder }: {
  id: string;
  label: string;
  hint?: string;
  error?: string | null;
  value: string;
  onChange: (value: string) => void;
  placeholder?: string;
}) {
  return (
    <div className="min-w-0">
      <label htmlFor={id} className="mb-1 block text-xs font-medium text-muted-foreground">{label}</label>
      <Input id={id} inputMode="decimal" className="font-mono" value={value} error={Boolean(error)} autoComplete="off" placeholder={placeholder}
        aria-describedby={[hint ? `${id}-hint` : null, error ? `${id}-error` : null].filter(Boolean).join(" ") || undefined}
        onChange={(event) => onChange(event.target.value)} />
      {hint ? <p id={`${id}-hint`} className="mt-1 text-xs leading-5 text-muted-foreground">{hint}</p> : null}
      {error ? <p id={`${id}-error`} className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
    </div>
  );
}

/** The run button with what the study will run and, when it cannot start, why. */
export function StudyRunRow({ label, busyLabel, running, blocker, plan, runningStatus = STUDY_RUNNING_STATUS, secondary }: {
  label: string;
  busyLabel: string;
  running: boolean;
  blocker: string | null;
  /** What the study will run, e.g. "12 of at most 200 combinations". */
  plan: string | null;
  /** Announced while it runs. */
  runningStatus?: string;
  /** Another way to run the same study, beside the main button. */
  secondary?: ReactNode;
}) {
  return (
    <div className="space-y-1">
      {plan ? <p className="text-sm text-foreground" data-testid="study-plan">{plan}</p> : null}
      <div className="flex flex-wrap items-center gap-3">
        <Button type="submit" busy={running} busyLabel={busyLabel} disabled={blocker !== null} disabledReason={blocker}>
          <PlayCircle className="h-4 w-4" aria-hidden="true" />
          <span className="ml-1.5">{label}</span>
        </Button>
        {secondary}
        {blocker && !running ? <span className="text-xs text-muted-foreground">{blocker}</span> : null}
      </div>
      <div aria-live="polite">
        {running ? <p role="status" className="text-sm text-muted-foreground">{runningStatus}</p> : null}
      </div>
    </div>
  );
}

export function StudyForm({ label, blocker, onRun, children }: { label: string; blocker: string | null; onRun: () => void; children: ReactNode }) {
  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (!blocker) onRun();
  };
  return <form className="space-y-4" aria-label={label} noValidate onSubmit={submit}>{children}</form>;
}

export function RequestError({ title, error }: { title: string; error: string | null }) {
  return (
    <div aria-live="polite">
      {error ? (
        <div role="alert" className="rounded-[2px] border border-danger/60 border-l-[3px] bg-danger/10 px-3.5 py-3">
          <p className="font-semibold text-foreground">{title}</p>
          <p className="mt-0.5 text-sm leading-5 text-foreground">{error}</p>
        </div>
      ) : null}
    </div>
  );
}
