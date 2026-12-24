import { useEffect, useState } from "react";
import { AlertTriangle, LoaderCircle } from "lucide-react";
import { Button } from "@/components/ui/button";
import { PanelSurface } from "@/components/ui/panel-surface";
import { isApiError } from "@/lib/api-errors";
import { isHostUnreachable } from "@/lib/host-reachability";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";

export type ActivationFailure =
  | { kind: "sign-in" }
  | { kind: "too-many-requests"; retryAfterSeconds: number }
  | { kind: "host-unreachable" }
  | { kind: "unknown" };

/** Used when the host says "too many requests" without saying how long to wait. Its window is one minute. */
const DEFAULT_RETRY_AFTER_SECONDS = 60;
const MAX_RETRY_AFTER_SECONDS = 600;

/** What went wrong with the activation check, from the host's own answer. */
export function describeActivationFailure(error: unknown): ActivationFailure {
  if (isApiError(error) && error.status === 401) return { kind: "sign-in" };
  if (isApiError(error) && error.status === 429) {
    return { kind: "too-many-requests", retryAfterSeconds: readRetryAfterSeconds(error.responseBody) };
  }
  return { kind: isHostUnreachable(error) ? "host-unreachable" : "unknown" };
}

/** The host repeats its Retry-After header in the body as `retryAfterSeconds`. */
function readRetryAfterSeconds(body: string | null): number {
  try {
    const seconds = Number((JSON.parse(body ?? "") as { retryAfterSeconds?: unknown } | null)?.retryAfterSeconds);
    if (Number.isFinite(seconds) && seconds > 0) return Math.min(Math.ceil(seconds), MAX_RETRY_AFTER_SECONDS);
  } catch {
    // A proxy's plain-text answer carries no wait.
  }
  return DEFAULT_RETRY_AFTER_SECONDS;
}

const COPY: Record<ActivationFailure["kind"], { title: string; detail: string; hint: string }> = {
  "sign-in": {
    title: "Sign in to open Meridian",
    detail: "You are signed out, or your session has ended. Nothing in your workspace has changed.",
    hint: "You will come back to this page after signing in."
  },
  "too-many-requests": {
    title: "Too many requests",
    detail: "Meridian is running, but this browser asked for too much in a short time. You do not need to sign in again.",
    hint: ""
  },
  "host-unreachable": {
    title: "The Meridian host cannot be reached",
    detail: "This browser got no answer from Meridian, so the workspace has not been opened.",
    hint: "Check that Meridian is running on its host, then try again."
  },
  unknown: {
    title: "Activation status unavailable",
    detail: "Activation state is unknown. Meridian has not opened the workstation or assumed setup is complete.",
    hint: "Meridian answered, but not with a usable setup status. Try again. If it keeps happening, check the host's log."
  }
};

export interface ActivationStatusGateProps {
  phase: "loading" | "failed";
  error?: unknown;
  onRetry?: () => void;
}

/** Stands in for the workspace until the host has said whether setup is complete. */
export function ActivationStatusGate({ phase, error, onRetry }: ActivationStatusGateProps) {
  const loading = phase === "loading";
  const failure = loading ? null : describeActivationFailure(error);
  const copy = failure ? COPY[failure.kind] : null;
  return (
    <main
      className="flex min-h-screen items-center justify-center bg-background px-5 py-10 text-foreground"
      aria-labelledby="activation-status-title"
    >
      <PanelSurface className="w-full max-w-xl p-6" elevated>
        <div
          className="flex items-start gap-3"
          role={loading ? "status" : "alert"}
          aria-label={loading ? "Activation status check" : undefined}
          aria-live={loading ? "polite" : "assertive"}
        >
          {loading
            ? <LoaderCircle className="mt-0.5 size-5 animate-spin text-primary" aria-hidden="true" />
            : <AlertTriangle className="mt-0.5 size-5 text-danger" aria-hidden="true" />}
          <div>
            <p className="text-xs font-semibold uppercase tracking-[0.16em] text-muted-foreground">
              Meridian workstation
            </p>
            <h1 id="activation-status-title" className="mt-2 text-xl font-semibold">
              {copy?.title ?? "Checking activation status"}
            </h1>
            <p className="mt-2 text-sm leading-6 text-muted-foreground">
              {copy?.detail ?? "Meridian is confirming whether this workstation is ready or still needs first-run setup."}
            </p>
          </div>
        </div>
        {failure && copy ? (
          <div className="mt-5 flex flex-wrap items-center gap-3 border-t border-border pt-4">
            {failure.kind === "too-many-requests" ? (
              <RetryCountdown seconds={failure.retryAfterSeconds} onRetry={onRetry} />
            ) : (
              <>
                {failure.kind === "sign-in" ? (
                  <Button asChild><a href={signInHref()}>Sign in</a></Button>
                ) : (
                  <Button type="button" onClick={onRetry}>Retry activation check</Button>
                )}
                <span className="text-xs text-muted-foreground">{copy.hint}</span>
              </>
            )}
          </div>
        ) : null}
      </PanelSurface>
    </main>
  );
}

/** The sign-in page is served by the host outside this app, so it is a full navigation that returns here. */
function signInHref(): string {
  const { pathname, search, hash } = window.location;
  return `${UI_API_ROUTES.AuthLoginPage}?returnUrl=${encodeURIComponent(`${pathname}${search}${hash}`)}`;
}

/** Counts down the wait the host asked for, then checks again by itself. Asking earlier would only be refused. */
function RetryCountdown({ seconds, onRetry }: { seconds: number; onRetry?: () => void }) {
  const [deadline] = useState(() => Date.now() + seconds * 1000);
  const [remaining, setRemaining] = useState(seconds);
  const due = remaining <= 0;
  useEffect(() => {
    const timer = window.setInterval(() => setRemaining(Math.max(0, Math.ceil((deadline - Date.now()) / 1000))), 1000);
    return () => window.clearInterval(timer);
  }, [deadline]);
  useEffect(() => {
    if (due) onRetry?.();
    // Fires once when the wait ends; `onRetry` is a new function on every render of the shell.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [due]);
  return (
    <>
      <Button type="button" onClick={onRetry} disabled={!due}>Retry activation check</Button>
      <span className="text-xs text-muted-foreground" role="timer">
        {due ? "Checking again now." : `Meridian checks again in ${remaining} second${remaining === 1 ? "" : "s"}.`}
      </span>
    </>
  );
}
