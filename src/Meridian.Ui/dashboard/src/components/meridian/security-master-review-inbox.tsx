import { useCallback, useEffect, useState } from "react";
import { Inbox } from "lucide-react";
import { Input } from "@/components/ui/input";
import { Button } from "@/components/ui/button";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import {
  classifyWorkbenchWriteError,
  discardSecurityMasterRevision,
  listPendingSecurityMasterRevisions,
  type SecurityMasterPendingRevision
} from "@/lib/api/security-master-workbench.api";

import { useOnGlobalRefresh } from "@/lib/global-refresh";
import type { SecurityMasterQueueOutstandingProps } from "./security-master-queue-outstanding";
import { canRequestIdentityWithdrawal, isIdentityReview, isRestoreReview } from "./security-identity-review";
import { isCreationRevision, SecurityRevisionReview, type SecurityRevisionReviewService } from "./security-revision-review";

/**
 * Review inbox (Security Master review P5/D1): governed revisions awaiting action across every security,
 * oldest first. Under the Institutional profile the approver must differ from the drafter, so a reviewer
 * needs to find a colleague's submitted draft without opening each passport. Opening a row reviews that
 * revision here, from submission to publication; its security opens separately, so reading the record does
 * not interrupt the review. Discarding withdraws an abandoned revision.
 */
export interface SecurityMasterReviewInboxPanelProps extends SecurityMasterQueueOutstandingProps {
  load?: () => Promise<SecurityMasterPendingRevision[]>;
  discard?: (row: SecurityMasterPendingRevision, reason: string) => Promise<unknown>;
  /** Injectable client for the opened revision's review. */
  reviewService?: Partial<SecurityRevisionReviewService>;
  draftSequence?: number;
  onPublished?: () => void;
  onOpenSecurity?: (securityId: string) => void;
}

type InboxState =
  | { status: "loading" }
  | { status: "ready"; rows: SecurityMasterPendingRevision[] }
  | { status: "error"; message: string };

const defaultLoad = () => listPendingSecurityMasterRevisions(["Draft", "Submitted", "Approved"]);
const defaultDiscard = (row: SecurityMasterPendingRevision, reason: string) =>
  discardSecurityMasterRevision(row.securityId, { revisionId: row.revisionId, reason });

export function formatRevisionAge(ageHours: number): string {
  if (ageHours < 1) return "under 1h";
  if (ageHours < 48) return `${Math.round(ageHours)}h`;
  return `${Math.round(ageHours / 24)}d`;
}

export function SecurityMasterReviewInboxPanel({
  load, discard, reviewService, draftSequence, onPublished, onOpenSecurity, onOutstandingChange
}: SecurityMasterReviewInboxPanelProps) {
  const [state, setState] = useState<InboxState>({ status: "loading" });
  const [reloadCount, setReloadCount] = useState(0);
  useOnGlobalRefresh(() => setReloadCount(count => count + 1));
  const [notice, setNotice] = useState<string | null>(null);
  const [opened, setOpened] = useState<SecurityMasterPendingRevision | null>(null);
  const [withdrawing, setWithdrawing] = useState<SecurityMasterPendingRevision | null>(null);
  const [withdrawalReason, setWithdrawalReason] = useState("");
  const [busyRevisionId, setBusyRevisionId] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    // A re-read keeps the current rows, so the open review is not interrupted.
    setState((current) => (current.status === "ready" ? current : { status: "loading" }));
    (load ?? defaultLoad)()
      .then((rows) => {
        if (cancelled) return;
        setState({ status: "ready", rows });
        onOutstandingChange?.({
          status: "ready",
          count: rows.length,
          detail: rows.length === 0 ? "Nothing is awaiting action." : `Oldest waiting ${formatRevisionAge(Math.max(...rows.map((row) => row.ageHours)))}.`
        });
        // A published revision leaves the inbox; its review stays open to show the outcome.
        setOpened((current) => rows.find((row) => row.revisionId === current?.revisionId) ?? current);
      })
      .catch((error: unknown) => {
        if (!cancelled) {
          setState({ status: "error", message: error instanceof Error ? error.message : "The review inbox could not be loaded." });
          onOutstandingChange?.({ status: "unavailable" });
        }
      });
    return () => {
      cancelled = true;
    };
  }, [load, onOutstandingChange, reloadCount, draftSequence]);

  const onDiscard = useCallback(
    async (row: SecurityMasterPendingRevision, reason = "Discarded from the review inbox.") => {
      setBusyRevisionId(row.revisionId);
      setNotice(null);
      try {
        await (discard ?? defaultDiscard)(row, reason);
        setWithdrawing(null);
        setWithdrawalReason("");
        setNotice(`Discarded revision on ${row.fieldPath ?? "the security"}.`);
        setOpened((current) => (current?.revisionId === row.revisionId ? null : current));
        setReloadCount((count) => count + 1);
      } catch (error: unknown) {
        const classified = classifyWorkbenchWriteError(error);
        setNotice("message" in classified && classified.message ? classified.message : "The revision could not be discarded.");
      } finally {
        setBusyRevisionId(null);
      }
    },
    [discard]
  );

  return (
    <Card className="panel-surface" aria-label="Security Master review inbox">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <Inbox className="h-4 w-4 text-primary" aria-hidden="true" />
          Review inbox
        </CardTitle>
        <CardDescription className="mt-2">
          Revisions awaiting submission, approval or publication across every security, oldest first.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        {notice && (
          <p role="status" className="text-sm text-muted-foreground">
            {notice}
          </p>
        )}
        {state.status === "loading" && (
          <p role="status" className="text-sm text-muted-foreground">
            Loading pending revisions…
          </p>
        )}
        {state.status === "error" && (
          <div role="alert" className="rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-sm text-danger">
            {state.message}
          </div>
        )}
        {state.status === "ready" && state.rows.length === 0 && (
          <p className="text-sm text-muted-foreground">No revisions are awaiting action.</p>
        )}
        {state.status === "ready" && state.rows.length > 0 && (
          <DenseDataTable
            ariaLabel="Pending Security Master revisions"
            emptyText="No revisions are awaiting action."
            maxVisibleRows={null}
            rows={state.rows}
            getRowId={row => row.revisionId}
            columns={[
              { id: "field", label: "Field", className: "font-mono text-xs", render: row => isCreationRevision(row) ? "New security" : isIdentityReview(row) ? "Identity" : row.fieldPath ?? "—" },
              { id: "value", label: "Proposed value", render: row => row.proposedSummary ?? (isIdentityReview(row) ? "Review identity proposal" : isCreationRevision(row) ? null : row.fieldValue) ?? "—" },
              { id: "actor", label: "Drafted by", render: row => row.draftedBy ?? row.actor },
              { id: "state", label: "State", render: row => row.state },
              { id: "waiting", label: "Waiting", render: row => formatRevisionAge(row.ageHours) },
              {
                id: "actions", label: "", srLabel: "Actions", render: row => (
                  <div className="flex gap-2">
                    <Button size="sm" variant="outline" onClick={() => setOpened(row)}>
                      Open
                    </Button>
                    {/* A proposed security has no record to open yet. */}
                    {onOpenSecurity && !isCreationRevision(row) && (
                      <Button size="sm" variant="outline" onClick={() => onOpenSecurity(row.securityId)}>
                        Open security
                      </Button>
                    )}
                    {(row.state === "Approved" || row.state === "Submitted") && canRequestIdentityWithdrawal(row) && (
                      <Button size="sm" variant="ghost" disabled={busyRevisionId !== null}
                        onClick={() => { setWithdrawing(row); setWithdrawalReason(""); setNotice(null); }}>
                        {row.state === "Submitted" ? "Withdraw change" : "Withdraw blocked change"}
                      </Button>
                    )}
                    {(row.state === "Draft" || (row.state === "Submitted" && !canRequestIdentityWithdrawal(row))) && (
                      <Button
                        size="sm"
                        variant="ghost"
                        disabled={busyRevisionId === row.revisionId}
                        onClick={() => void onDiscard(row)}
                      >
                        Discard
                      </Button>
                    )}
                  </div>
                )
              }
            ]}
          />
        )}
        {withdrawing && (
          <fieldset disabled={busyRevisionId !== null} className="grid gap-2 rounded-md border border-border p-3 text-sm">
            <legend>{isRestoreReview(withdrawing) ? "Withdraw a restore proposal" : "Withdraw an identifier change"}</legend>
            <p className="break-words">{withdrawing.proposedSummary ?? withdrawing.fieldPath} · {withdrawing.securityId}</p>
            {withdrawing.state === "Submitted" && <p>A pending submission will be rejected by its assigned reviewer.</p>}
            <p>After approval, only the approving reviewer can withdraw this change, and only if{" "}
              {isRestoreReview(withdrawing)
                ? "another active security claims an identifier or alias this restore would reactivate."
                : "the security was retired or another security claimed the replacement."}{" "}
              If the change already took effect, retry publication.</p>
            <label>Reason for withdrawal
              <Input value={withdrawalReason} onChange={event => setWithdrawalReason(event.target.value)} />
            </label>
            <div className="flex gap-2">
              <Button size="sm" variant="destructive" disabled={!withdrawalReason.trim()}
                onClick={() => void onDiscard(withdrawing, withdrawalReason.trim())}>Confirm withdrawal</Button>
              <Button size="sm" variant="outline" onClick={() => setWithdrawing(null)}>Cancel</Button>
            </div>
          </fieldset>
        )}
        {opened && (
          <SecurityRevisionReview
            revision={opened}
            service={reviewService}
            onPublished={onPublished}
            onChanged={() => setReloadCount((count) => count + 1)}
            onClose={() => setOpened(null)}
          />
        )}
      </CardContent>
    </Card>
  );
}
