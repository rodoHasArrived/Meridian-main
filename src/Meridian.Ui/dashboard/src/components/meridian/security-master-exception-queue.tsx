import { useCallback, useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { ShieldAlert } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { SegmentedControl } from "@/components/ui/segmented-control";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { formatRevisionAge } from "@/components/meridian/security-master-review-inbox";
import {
  assignSecurityMasterExceptionCase,
  describeExceptionSla,
  describeReviewQueueFailure,
  getSignedInUsername,
  listSecurityMasterExceptionCases,
  runSecurityMasterQualityScan,
  readSecurityChangeBacklog,
  reviewSecurityMasterRestatement,
  type SecurityChangeBacklog,
  syncSecurityMasterExceptionCases,
  type SecurityMasterExceptionCaseQueueItem,
  type SecurityMasterExceptionCaseStatus,
  type SecurityMasterExceptionSyncResult,
  type SecurityMasterQualityScanSummary
} from "@/lib/api/security-master-review-queues.api";
import type { SecurityMasterQueueOutstandingProps } from "./security-master-queue-outstanding";
import { findingPassportHref, passportFieldHref } from "./security-master-finding-links";
import type { SecurityMasterQualityViolation } from "@/types";

/**
 * The deployment-global Security Master exception queue (review D2): conflicts, identifier ambiguities and
 * data-quality violations with SLA due dates and assignment. Sync asks the server to reconcile open cases
 * with current conditions. The SLA verdict and age are the server's and are never recomputed here.
 */
export interface SecurityMasterExceptionQueuePanelProps extends SecurityMasterQueueOutstandingProps {
  load?: (status: SecurityMasterExceptionCaseStatus) => Promise<SecurityMasterExceptionCaseQueueItem[]>;
  sync?: () => Promise<SecurityMasterExceptionSyncResult>;
  /** Runs the quality scan over every active security. */
  scan?: () => Promise<SecurityMasterQualityScanSummary>;
  assign?: (caseId: string, assignee: string) => Promise<unknown>;
  review?: (caseId: string, reason: string) => Promise<void>;
  delivery?: () => Promise<SecurityChangeBacklog>;
  onOpenSecurity?: (securityId: string) => void;
  /** Pre-fills the assignee. When omitted, the signed-in operator's username is loaded instead. */
  defaultAssignee?: string;
  /** Injectable loader for the signed-in operator; defaults to `/api/auth/me`. */
  loadSignedInUser?: (signal: AbortSignal) => Promise<string | null>;
}

type PanelState =
  | { status: "loading" }
  | { status: "ready"; rows: SecurityMasterExceptionCaseQueueItem[] }
  | { status: "error"; message: string };

const STATUSES: SecurityMasterExceptionCaseStatus[] = ["Open", "Closed"];

const defaultLoad = (status: SecurityMasterExceptionCaseStatus) => listSecurityMasterExceptionCases(status);

export function SecurityMasterExceptionQueuePanel({
  load,
  sync,
  scan,
  assign,
  review = reviewSecurityMasterRestatement,
  delivery = readSecurityChangeBacklog,
  onOpenSecurity,
  defaultAssignee,
  loadSignedInUser,
  onOutstandingChange
}: SecurityMasterExceptionQueuePanelProps) {
  const [reason, setReason] = useState("");
  const [backlog, setBacklog] = useState<SecurityChangeBacklog | null>(null);
  const [filter, setFilter] = useState<SecurityMasterExceptionCaseStatus>("Open");
  const [state, setState] = useState<PanelState>({ status: "loading" });
  const [reloadCount, setReloadCount] = useState(0);
  const [notice, setNotice] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [suggestions, setSuggestions] = useState<SecurityMasterQualityViolation[]>([]);
  const [selectedCaseId, setSelectedCaseId] = useState<string | null>(null);
  const [assignee, setAssignee] = useState(defaultAssignee?.trim() ?? "");

  // Like the desktop, which pre-fills the session actor: fill the signed-in operator once, and never
  // overwrite a name the operator has already typed. Without a named session the field stays empty.
  useEffect(() => {
    if (defaultAssignee?.trim()) return;
    const controller = new AbortController();
    (loadSignedInUser ?? getSignedInUsername)(controller.signal)
      .then((username) => {
        if (!controller.signal.aborted && username) setAssignee((current) => (current.trim() ? current : username));
      })
      .catch(() => {
        // The assignee stays editable; a failed identity read is not a queue failure.
      });
    return () => controller.abort();
  }, [defaultAssignee, loadSignedInUser]);

  useEffect(() => {
    let cancelled = false;
    setState({ status: "loading" });
    (load ?? defaultLoad)(filter)
      .then((rows) => {
        if (cancelled) return;
        setState({ status: "ready", rows });
        if (filter === "Open") {
          const breached = rows.filter((item) => item.slaBreached).length;
          onOutstandingChange?.({ status: "ready", count: rows.length, detail: rows.length === 0 ? "No open cases." : `${breached} past SLA.` });
        }
      })
      .catch((error: unknown) => {
        if (cancelled) return;
        setState({ status: "error", message: describeReviewQueueFailure(error, "view the Security Master exception queue") });
        if (filter === "Open") onOutstandingChange?.({ status: "unavailable" });
      });
    return () => {
      cancelled = true;
    };
  }, [load, filter, onOutstandingChange, reloadCount]);

  const rows = state.status === "ready" ? state.rows : [];
  const selected = rows.find((item) => item.row.caseId === selectedCaseId) ?? null;
  const breached = rows.filter((item) => item.slaBreached).length;
  const canAssign = !busy && selected !== null && selected.row.status === "Open" && assignee.trim().length > 0;

  const assignBlocker = busy
    ? "Wait for the current action to finish."
    : selected === null
      ? "Select a case to assign."
      : selected.row.status !== "Open"
        ? "Only an open case can be assigned."
        : assignee.trim().length === 0
          ? "Enter who to assign the case to."
          : undefined;

  const onSync = useCallback(async () => {
    setBusy(true);
    setNotice(null);
    setActionError(null);
    try {
      const result = await (sync ?? syncSecurityMasterExceptionCases)();
      setNotice(`Sync opened ${result.opened}, refreshed ${result.refreshed} and closed ${result.closed} case(s).`);
      setReloadCount((count) => count + 1);
    } catch (error: unknown) {
      setActionError(describeReviewQueueFailure(error, "sync the Security Master exception queue"));
    } finally {
      setBusy(false);
    }
  }, [sync]);

  const onScan = useCallback(async () => {
    setBusy(true);
    setNotice(null);
    setActionError(null);
    try {
      const report = await (scan ?? runSecurityMasterQualityScan)();
      setSuggestions((report.violations ?? []).filter((violation) => violation.severity === "Info"));
      setNotice(`Scan checked ${report.securitiesScanned} active securities and found ${report.violationCount} violation(s). Sync cases to update the queue.`);
    } catch (error: unknown) {
      setActionError(describeReviewQueueFailure(error, "run the Security Master quality scan"));
    } finally {
      setBusy(false);
    }
  }, [scan]);

  const onAssign = useCallback(async () => {
    if (!selected || selected.row.status !== "Open" || !assignee.trim()) return;
    const name = assignee.trim();
    setBusy(true);
    setNotice(null);
    setActionError(null);
    try {
      await (assign ?? assignSecurityMasterExceptionCase)(selected.row.caseId, name);
      setNotice(`Assigned "${selected.row.title}" to ${name}.`);
    } catch (error: unknown) {
      setActionError(describeReviewQueueFailure(error, "assign Security Master exception cases"));
    } finally {
      setBusy(false);
      // A 409 means the case closed meanwhile; reload so the queue shows it.
      setReloadCount((count) => count + 1);
    }
  }, [assign, assignee, selected]);

  async function checkDelivery() {
    setBusy(true);
    setActionError(null);
    setBacklog(null);
    try {
      setBacklog(await delivery());
    } catch (error) {
      setActionError(describeReviewQueueFailure(error, "check Security Master change delivery"));
    } finally {
      setBusy(false);
    }
  }

  async function recordReview() {
    if (busy || !selected || selected.row.status !== "Open" || !reason.trim()) return;
    setBusy(true);
    setActionError(null);
    setNotice(null);
    try {
      await review(selected.row.caseId, reason.trim());
      setNotice("Review recorded. The accounting period and its postings are unchanged.");
      setReason("");
      setSelectedCaseId(null);
    } catch (error) {
      setActionError(describeReviewQueueFailure(error, "record this restatement review"));
    } finally {
      setBusy(false);
      setReloadCount(count => count + 1);
    }
  }

  const noun = filter.toLowerCase();

  return (
    <Card className="panel-surface" aria-label="Security Master exception queue">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <ShieldAlert className="h-4 w-4 text-primary" aria-hidden="true" />
          Exception queue
        </CardTitle>
        <CardDescription className="mt-2">
          Conflicts, identifier ambiguities and data-quality violations across every security, with SLA due dates and assignment.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        <div className="flex flex-wrap items-end gap-3">
          <SegmentedControl
            size="sm"
            options={STATUSES}
            value={filter}
            onChange={(value) => {
              setNotice(null);
              setActionError(null);
              setSelectedCaseId(null);
              setReason("");
              setFilter(value as SecurityMasterExceptionCaseStatus);
            }}
            aria-label="Exception case status"
          />
          <Button
            size="sm"
            variant="outline"
            disabled={busy}
            onClick={() => void onScan()}
            title="Check every active security against the data-quality rules now."
          >
            Run quality scan
          </Button>
          <Button
            size="sm"
            variant="outline"
            disabled={busy}
            onClick={() => void onSync()}
            title="Open, refresh and close cases to match current conflicts, ambiguities and violations."
          >
            Sync cases
          </Button>
          <Button size="sm" variant="outline" disabled={busy} onClick={() => void checkDelivery()}>
            Check change delivery
          </Button>
          <div className="space-y-1">
            <Label htmlFor="sm-exception-assignee">Assign selected case to</Label>
            <Input id="sm-exception-assignee" value={assignee} onChange={(event) => setAssignee(event.target.value)} />
          </div>
          <Button size="sm" disabled={!canAssign} disabledReason={assignBlocker} onClick={() => void onAssign()}>
            Assign
          </Button>
        </div>
        {backlog && <p role="status" className="text-sm tabular-nums">
          {backlog.unprocessed} undelivered · {backlog.pendingPublication} awaiting publication · {backlog.undecided} awaiting a decision
          {backlog.undecided > 0 && (typeof backlog.oldestUndecidedAgeSeconds === "number" && Number.isFinite(backlog.oldestUndecidedAgeSeconds)
            ? <span className={backlog.oldestUndecidedAgeSeconds >= 86400 ? "text-danger" : undefined}> · oldest {formatRevisionAge(backlog.oldestUndecidedAgeSeconds / 3600)}</span>
            : " · oldest age unavailable")}
        </p>}
        {selected?.row.status === "Open" && selected.row.category === "TermRestatement"
          && selected.row.ruleCode === "SM_RESTATEMENT_REQUIRED" && (
          <div className="space-y-2">
            <Label htmlFor="sm-restatement-review">Review outcome for {selected.row.title}</Label>
            <div className="flex flex-wrap items-center gap-2">
              <Input id="sm-restatement-review" className="min-w-48 flex-1" value={reason} disabled={busy}
                onChange={event => setReason(event.target.value)} placeholder="Impact assessment or reference to the accounting review" />
              <Button size="sm" disabled={busy || !reason.trim()} disabledReason="Record the outcome first."
                onClick={() => void recordReview()}>Record review and close</Button>
            </div>
            <p className="text-xs text-muted-foreground">This closes only the prompt. Any change to a closed period requires a separate accounting approval.</p>
          </div>
        )}
        {notice && (
          <p role="status" className="text-sm text-muted-foreground">
            {notice}
          </p>
        )}
        {suggestions.length > 0 && (
          <section className="space-y-2 text-sm" aria-label="Worth a look">
            <h3 className="font-semibold">Worth a look ({suggestions.length})</h3>
            <p className="text-muted-foreground">
              These values may be correct. They open no case and block nothing.
            </p>
            <ul className="list-disc space-y-1 pl-5">
              {suggestions.map((finding) => {
                const href = passportFieldHref(finding.securityId, finding.fieldPath);
                return (
                  <li key={`${finding.ruleId}:${finding.securityId}`}>
                    {finding.message}{" "}
                    {href ? <Link className="text-primary underline" to={href} aria-label={`Check ${finding.ruleName} in the passport editor`}>Check in passport</Link> : null}
                  </li>
                );
              })}
            </ul>
          </section>
        )}
        {actionError && (
          <div role="alert" className="rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-sm text-danger">
            {actionError}
          </div>
        )}
        {state.status === "loading" && (
          <p role="status" className="text-sm text-muted-foreground">
            Loading exception cases…
          </p>
        )}
        {state.status === "error" && (
          <div role="alert" className="rounded-lg border border-danger/30 bg-danger/10 px-4 py-3 text-sm text-danger">
            {state.message}
          </div>
        )}
        {state.status === "ready" && rows.length === 0 && <p className="text-sm text-muted-foreground">No {noun} cases.</p>}
        {state.status === "ready" && rows.length > 0 && (
          <>
            <p className="text-sm text-muted-foreground">
              {rows.length} {noun} case(s); {breached} past SLA.
            </p>
            <DenseDataTable
              ariaLabel="Exception case rows"
              emptyText={`No ${noun} cases`}
              maxVisibleRows={null}
              rows={rows}
              getRowId={(item) => item.row.caseId}
              columns={[
                {
                  id: "select", label: "", srLabel: "Select", render: (item) => (
                    <input
                      type="radio"
                      name="sm-exception-case"
                      aria-label={`Select ${item.row.title}`}
                      checked={selectedCaseId === item.row.caseId}
                      disabled={busy}
                      onChange={() => { setSelectedCaseId(item.row.caseId); setReason(""); }}
                    />
                  )
                },
                { id: "severity", label: "Severity", render: (item) => item.row.severity },
                { id: "category", label: "Category", render: (item) => item.row.category },
                {
                  id: "case", label: "Case", render: (item) => (
                    <>
                      <div>{item.row.title}</div>
                      <div className="text-xs text-muted-foreground">{item.row.detail}</div>
                      {item.row.closedReason && <div className="text-xs break-words">{item.row.closedReason}</div>}
                    </>
                  )
                },
                { id: "assignee", label: "Assignee", render: (item) => item.row.assignee || "Unassigned" },
                { id: "sla", label: "SLA", render: (item) => <span className={item.slaBreached ? "text-danger" : undefined}>{describeExceptionSla(item)}</span> },
                { id: "age", label: "Age", render: (item) => formatRevisionAge(item.ageHours) },
                {
                  id: "actions", label: "", srLabel: "Actions", render: (item) => (
                    <>
                      {onOpenSecurity && item.row.securityId && (
                        <Button size="sm" variant="outline" onClick={() => onOpenSecurity(item.row.securityId as string)}>
                          Open security
                        </Button>
                      )}
                      {item.row.securityId && findingPassportHref(item.row.securityId, item.row.ruleCode) ? (
                        <Link
                          className="ml-2 text-sm underline"
                          to={findingPassportHref(item.row.securityId, item.row.ruleCode) as string}
                          aria-label={`Fix ${item.row.ruleCode} in the passport editor`}
                        >
                          Fix in passport
                        </Link>
                      ) : null}
                    </>
                  )
                }
              ]}
            />
          </>
        )}
      </CardContent>
    </Card>
  );
}
