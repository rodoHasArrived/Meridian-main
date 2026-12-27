import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";

/** A longer reason lists every missing part of the host's setup, which belongs in the disclosure. */
const SHORT_REASON_LENGTH = 200;

export interface WorkspaceReadFailureProps {
  /** Workspace name as the navigation shows it. */
  workspace: string;
  /** The host's own reason, when it gave one. */
  reason?: string;
  onRetry: () => void;
}

/** Shown in place of a workspace whose read failed, so it does not keep saying that it is loading. */
export function WorkspaceReadFailure({ workspace, reason, onRetry }: WorkspaceReadFailureProps) {
  const long = reason !== undefined && reason.length > SHORT_REASON_LENGTH;
  const summary = long ? "The host's full reason is below." : reason ?? "Meridian did not give a reason.";
  return (
    <section className="grid gap-3" aria-label={`${workspace} unavailable`}>
      <StatusBanner
        tone="warning"
        role="alert"
        title={`${workspace} could not be loaded`}
        detail={`${summary} Other pages in this workspace may still open.`}
      />
      {long ? <TechnicalDetails label="Full reason"><p className="text-sm">{reason}</p></TechnicalDetails> : null}
      <Button type="button" variant="outline" size="sm" className="justify-self-start" onClick={onRetry}>{`Retry ${workspace}`}</Button>
    </section>
  );
}
