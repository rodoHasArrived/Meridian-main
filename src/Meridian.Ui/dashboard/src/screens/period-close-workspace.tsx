import { Link, useLocation } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import type { CloseReadinessProjection, OperationsContinuityWorkflow } from "@/types";
import { formatDate, formatDateOnly } from "./operations-continuity-screen.date-format";

type Workflow = Pick<OperationsContinuityWorkflow, "workflowId" | "version" | "closeSubject" | "fundAccountId" |
  "ledgerBookId" | "periodId" | "reconciliationState" | "closePackage">;
type Subject = NonNullable<OperationsContinuityWorkflow["closeSubject"]>;
type Blocker = CloseReadinessProjection["blockers"][number];
const fields = ["fundProfileId", "fundAccountId", "entityId", "ledgerBookId", "periodId"] as const;

function subjectParams(workflow: Workflow, subject: Subject) {
  const query = new URLSearchParams({ workflowId: workflow.workflowId, workflowVersion: String(workflow.version),
    recordScope: "1", asOfDate: subject.asOfDate });
  for (const key of fields) query.set(key, subject.scope[key]);
  return query;
}

/** Selecting a different workflow must not carry the previous account's book or publication context. */
export function selectCloseWorkflow(search: string, workflowId: string): string {
  const query = new URLSearchParams(search);
  if (query.get("workflowId") !== workflowId) {
    for (const key of [...fields, "workflowVersion", "asOfDate", "recordScope", "workflowPeriodId", "closeReturn", "closePeriodId"]) query.delete(key);
  }
  query.delete("closeTasks");
  query.delete("reconciliationBreak");
  query.set("workflowId", workflowId);
  return query.toString();
}

function ledgerQuery(context: URLSearchParams, canonicalPeriodId?: string) {
  const query = new URLSearchParams(context);
  query.set("closeReturn", "1");
  if (canonicalPeriodId && canonicalPeriodId !== context.get("periodId")) {
    query.set("workflowPeriodId", context.get("periodId")!);
    query.set("periodId", canonicalPeriodId);
  }
  return query;
}

function actionFor(blocker: Blocker, context: URLSearchParams, canonicalPeriodId?: string) {
  const query = ledgerQuery(context, canonicalPeriodId);
  switch (blocker.contributorId) {
    case "source-coverage":
    case "source-coverage-snapshot":
    case "import-completeness":
    case "statement-continuity":
      return { label: "Review statements", href: routes.accountingStatementImport + "?" + query };
    case "journal-population": {
      const drafts = blocker.recordIds.filter(id => id.startsWith("draft:") && id.length > 6);
      if (drafts.length) {
        // A periodId on the journal screen selects the posted journal, not the draft store.
        query.set("closePeriodId", query.get("periodId")!);
        query.delete("periodId");
        return drafts.map((id, index) => {
          query.set("journalEntryId", id.slice(6));
          return { label: drafts.length === 1 ? "Review journal" : "Review journal " + (index + 1),
            href: routes.accountingJournalEntryDetail + "?" + query };
        });
      }
      return { label: "Check balances", href: routes.accountingLedger + "?" + query };
    }
    case "classification":
      query.set("classification", "1");
      return { label: "Review classifications", href: routes.accountingJournalEntries + "?" + query };
    case "external-gl":
    case "shadow-agreement":
      return { label: "Reconcile GL", href: routes.accountingExternalGlReconciliation + "?" + query };
    case "calendar":
      return { label: "Review calendar", href: routes.accountingCloseCalendar + "?" + query };
    case "book-scope":
    case "subject-scope":
      return { label: "Verify ownership", href: routes.accountingEntitySetup + "?" + query };
    case "close-plan":
    case "close-plan-snapshot":
    case "private-capital":
      return { label: "Review close plan", href: "/accounting/workflow?" + query + "#close-command-center" };
    default:
      return { label: "Review workflow", href: routes.accountingClose + "?" + context + "&closeTab=blockers" };
  }
}

function requirements(readiness: CloseReadinessProjection | null, ids: string[]) {
  if (!readiness) return "Awaiting verification";
  const controls = readiness.contributors.filter(control => ids.includes(control.contributorId));
  const first = controls.find(control => control.status !== "Ready");
  return first?.status ?? (controls.length ? "Ready" : VALUE_STATE_LABELS.unavailable);
}

function closeSelection(workflow: Workflow, search: string) {
  const subject = workflow.closeSubject;
  if (!subject || !fields.every(key => subject.scope[key]?.trim()) ||
    subject.scope.fundAccountId !== workflow.fundAccountId || subject.scope.ledgerBookId !== workflow.ledgerBookId ||
    subject.scope.periodId !== workflow.periodId) {
    return null;
  }
  const query = subjectParams(workflow, subject);
  const selected = new URLSearchParams(search);
  const complete = [...fields, "workflowId", "workflowVersion", "asOfDate"].every(key => selected.getAll(key).length <= 1)
    && fields.every(key => selected.get(key) === subject.scope[key])
    && selected.get("workflowId") === workflow.workflowId;
  const stale = complete && ((selected.has("workflowVersion") && selected.get("workflowVersion") !== String(workflow.version))
    || (selected.has("asOfDate") && selected.get("asOfDate") !== subject.asOfDate));
  return { subject, query, complete, stale };
}

/** Also available before a workflow has been created or selected. */
export function ClosePreparationLinks({ search, workflow }: { search: string; workflow?: Workflow | null }) {
  const selection = workflow && closeSelection(workflow, search);
  const monthSearch = selection?.complete && !selection.stale && selection.subject.canonicalPeriodId
    ? ledgerQuery(selection.query, selection.subject.canonicalPeriodId).toString()
    : search;
  return <>
    <Button asChild variant="outline" size="sm">
      <Link to={{ pathname: "/accounting/workflow", search: monthSearch, hash: "#month-close" }}>Check the month</Link>
    </Button>
    <Button asChild variant="outline" size="sm">
      <Link to={{ pathname: "/accounting/workflow", search, hash: "#close-command-center" }}>Valuation and period operations</Link>
    </Button>
  </>;
}

export function PeriodCloseWorkspace({ workflow, readiness, refresh }: {
  workflow: Workflow;
  readiness: CloseReadinessProjection | null;
  refresh: () => void;
}) {
  const location = useLocation();
  const selection = closeSelection(workflow, location.search);
  if (!selection) return <p role="status" className="text-sm text-muted-foreground">
    Close scope unavailable. Verify the account, entity and ledger period before publication.
  </p>;
  const { subject, query, complete, stale } = selection;
  const current = complete && !stale && readiness &&
    fields.every(key => readiness.scope[key] === subject.scope[key]) ? readiness : null;
  const blockers = [...(current?.blockers ?? [])].sort((a, b) =>
    Number(b.severity === "Critical") - Number(a.severity === "Critical") || b.count - a.count);
  // A shared book prefixes each record with its member account.
  const unverified = current?.contributors.find(control => control.contributorId === "statement-continuity")
    ?.recordIds.filter(id => /(^|:)unverified\//.test(id)).length ?? 0;
  const stages = [
    ["Sources", requirements(current, ["source-coverage", "import-completeness", "statement-continuity"])],
    ["Reconciliation", workflow.reconciliationState],
    ["Journals", requirements(current, ["journal-population", "classification"])],
    ["Validation", current?.status ?? "Awaiting verification"],
    ["Ledger lock", subject.ledgerStatus === "HardClosed" ? "Hard closed" : subject.ledgerStatus === "SoftClosed" ? "Soft closed" : "Open"],
    ["Report certification", subject.certification ?? "Unverified"]
  ] as const;
  return <section aria-label="Period close controls" className="workspace-section-band space-y-2">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="workspace-section-title">{subject.accountName} · {subject.bookName} · {subject.periodLabel}</h3>
      <Link className="text-sm underline" to={routes.accountingClose}>Change account or period</Link>
      <span className="text-xs text-muted-foreground">As of {formatDateOnly(subject.asOfDate)} · Workflow v{workflow.version}</span>
    </div>
    {!complete || stale ? <div className="flex flex-wrap items-center gap-3">
      <span role="status" className="text-sm">{stale ? "This workflow changed after selection. Review the current version." :
        "Confirm the account and period to evaluate close controls."}</span>
      <Button asChild variant="outline" size="sm"><Link to={routes.accountingClose + "?" + query}>Use verified account and period</Link></Button>
    </div> : <>
      <dl className="grid grid-cols-3 border-y border-border xl:grid-cols-6">
        {stages.map(([name, state]) => <div key={name} className="px-2 py-2">
          <dt className="text-xs text-muted-foreground">{name}</dt>
          <dd className="text-sm font-semibold">{state.replace(/([a-z])([A-Z])/g, "$1 $2")}</dd>
        </div>)}
      </dl>
      <div className="flex flex-wrap items-center gap-3 text-xs">
        <Badge variant="outline">{workflow.closePackage ? "Operations package published" : "Operations package pending"}</Badge>
        {subject.ledgerStatus === "HardClosed" && subject.canonicalPeriodId ? (
          <Link className="underline" to={"/accounting/workflow?" + ledgerQuery(query, subject.canonicalPeriodId) + "#month-lock"}>
            Inspect whole-book lock evidence
          </Link>
        ) : null}
        <Link className="underline" to={routes.reportingLibrary + "?" + query + "&closeReturn=1"}>Check report release history</Link>
        <span className="ml-auto text-muted-foreground">{current ? "Evaluated " + formatDate(current.evaluatedAtUtc) : "Close evidence unavailable"}</span>
        <Button size="sm" variant="outline" onClick={refresh}>Refresh controls</Button>
      </div>
      {unverified > 0 && <p role="note" className="text-sm text-muted-foreground">
        Balance continuity was not verified for {unverified} {unverified === 1 ? "statement" : "statements"}. This does not block close.{" "}
        <Link className="underline" to={routes.accountingStatementImport + "?" + query}>Open statement imports</Link>
      </p>}
      {blockers.length > 0 && <details open className="text-sm">
        <summary className="cursor-pointer font-semibold">{blockers.length} close {blockers.length === 1 ? "requirement" : "requirements"} to resolve</summary>
        <ul className="max-h-56 divide-y divide-border overflow-auto" aria-label="Financial close blockers">
          {blockers.map(blocker => {
            const action = actionFor(blocker, query, subject.canonicalPeriodId);
            return <li key={blocker.code} className="grid grid-cols-[minmax(8rem,1fr)_minmax(12rem,4fr)_auto] items-center gap-3 py-2">
              <span><strong>{blocker.severity}</strong> · {blocker.owner}</span>
              <span>{blocker.message}</span>
              <span className="grid gap-1">{(Array.isArray(action) ? action : [action]).map(link =>
                <Link key={link.href} className="underline" to={link.href}>{link.label}</Link>)}</span>
            </li>;
          })}
        </ul>
      </details>}
    </>}
  </section>;
}
