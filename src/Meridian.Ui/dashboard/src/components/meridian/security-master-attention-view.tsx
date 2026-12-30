import { useState, type ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { SecurityMasterExceptionQueuePanel } from "./security-master-exception-queue";
import { SecurityMasterHeldAmendmentsPanel } from "./security-master-held-amendments";
import { SecurityMasterReviewInboxPanel } from "./security-master-review-inbox";
import type { SecurityMasterQueueOutstanding } from "./security-master-queue-outstanding";

export interface SecurityMasterAttentionViewProps {
  /** False when the Security master feature switch is off; only identifier conflicts are then shown. */
  reviewEnabled: boolean;
  conflicts: { value: string; detail: string };
  renderConflicts: (onDraftStaged: () => void) => ReactNode;
  onPublished: () => void;
  onOpenSecurity: (securityId: string) => void;
}

/**
 * The Security Master landing view: what is outstanding across every security. Each count is the one its
 * queue below last loaded, so a tile and its queue cannot disagree, and a failed read is never shown as zero.
 */
export function SecurityMasterAttentionView({ reviewEnabled, conflicts, renderConflicts, onPublished, onOpenSecurity }: SecurityMasterAttentionViewProps) {
  const [draftSequence, setDraftSequence] = useState(0);
  const [inbox, setInbox] = useState<SecurityMasterQueueOutstanding | null>(null);
  const [exceptions, setExceptions] = useState<SecurityMasterQueueOutstanding | null>(null);
  const [held, setHeld] = useState<SecurityMasterQueueOutstanding | null>(null);

  return (
    <div className="space-y-4">
      <div role="group" aria-label="Security Master outstanding work" className="grid gap-3 sm:grid-cols-2 xl:grid-cols-4">
        {reviewEnabled ? (
          <>
            <QueueTile label="Changes in review" target="security-master-review-inbox" {...describe(inbox)} />
            <QueueTile label="Open exceptions" target="security-master-exceptions" {...describe(exceptions)} />
            <QueueTile label="Held amendments" target="security-master-held-amendments" {...describe(held)} />
          </>
        ) : null}
        <QueueTile label="Identifier conflicts" target="security-master-conflicts" {...conflicts} />
      </div>
      {reviewEnabled ? (
        <>
          <QueueSection id="security-master-review-inbox">
            <SecurityMasterReviewInboxPanel onOpenSecurity={onOpenSecurity} onOutstandingChange={setInbox}
              draftSequence={draftSequence} onPublished={onPublished} />
          </QueueSection>
          <QueueSection id="security-master-exceptions">
            <SecurityMasterExceptionQueuePanel onOpenSecurity={onOpenSecurity} onOutstandingChange={setExceptions} />
          </QueueSection>
        </>
      ) : (
        <p className="rounded-md border border-border p-3 text-xs leading-5 text-muted-foreground" role="note" data-testid="security-master-review-switched-off">
          Security Master review queues are switched off. Turn on the Security master feature capability in Settings to review them here.
        </p>
      )}
      <QueueSection id="security-master-conflicts">
        {renderConflicts(() => setDraftSequence(current => current + 1))}
      </QueueSection>
      {reviewEnabled ? (
        <QueueSection id="security-master-held-amendments">
          <SecurityMasterHeldAmendmentsPanel onOpenSecurity={onOpenSecurity} onOutstandingChange={setHeld} />
        </QueueSection>
      ) : null}
    </div>
  );
}

function describe(outstanding: SecurityMasterQueueOutstanding | null): { value: string; detail: string } {
  if (outstanding === null) return { value: "Loading", detail: "Reading the queue." };
  return outstanding.status === "ready"
    ? { value: String(outstanding.count), detail: outstanding.detail }
    : { value: VALUE_STATE_LABELS.unavailable, detail: "The queue could not be read." };
}

function QueueSection({ id, children }: { id: string; children: ReactNode }) {
  return (
    <div id={id} tabIndex={-1} className="scroll-mt-6 focus-visible:outline focus-visible:outline-2 focus-visible:outline-primary">
      {children}
    </div>
  );
}

function QueueTile({ label, value, detail, target }: { label: string; value: string; detail: string; target: string }) {
  return (
    <Button
      type="button"
      variant="outline"
      className="h-auto w-full flex-col items-start justify-start gap-1 whitespace-normal p-3 text-left"
      onClick={() => {
        const section = document.getElementById(target);
        section?.focus({ preventScroll: true });
        section?.scrollIntoView?.({ block: "start" });
      }}
    >
      <span className="text-xs font-semibold text-muted-foreground">{label}</span>{" "}
      <span className="font-mono text-lg font-semibold tabular-nums text-foreground">{value}</span>{" "}
      <span className="text-xs font-normal text-muted-foreground">{detail}</span>
    </Button>
  );
}
