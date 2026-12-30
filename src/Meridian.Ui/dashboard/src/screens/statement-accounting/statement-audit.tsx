import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { withAttestation } from "@/lib/self-attested";
import type { AccountingSimulation, StatementWorkspace } from "@/lib/api/statement-accounting.api";

export function StatementPreview({ preview }: { preview: AccountingSimulation }) {
  return <section className="space-y-2 border-y border-border py-3" aria-label="Simulation results">
    <h4 className="font-semibold">Read-only preview · {preview.proposable} eligible · {preview.conflicts} conflicts</h4>
    <p>{preview.scanned} scanned · {preview.matches} matched · {preview.changed} changed · Projected {preview.currency}{" "}
      <span className="font-mono tabular-nums">Dr {preview.debits} / Cr {preview.credits}</span></p>
    {preview.promotion && <div className="space-y-1">
      <p>Retained reviews · {preview.promotion.replay.correct} of {preview.promotion.replay.matches} correct ·{" "}
        {preview.promotion.canPromote ? "Replay threshold met" : "Replay threshold unmet"}</p>
      {preview.promotion.reasons.map(reason => <p key={reason}>{reason}</p>)}
    </div>}
    <DenseDataTable rows={preview.rows} getRowId={row => row.economicId} tableId="statement-accounting-preview"
      ariaLabel="Proposed accounting entries" caption="Server-calculated lines. No changes have been made."
      emptyText="No retained activity matches these conditions." maxVisibleRows={10} tableClassName="min-w-[45rem]"
      columns={[
        { id: "event", label: "Activity", rowHeader: true, render: row => <span title={row.economicId}>{row.economicId.slice(0, 12)}</span> },
        { id: "impact", label: "Decision", render: row => row.changed ? row.priorStatus + " → " + row.status : row.status },
        { id: "proof", label: "Explanation", render: row => <span className="block max-w-80 whitespace-normal break-words">{row.explanation}</span> },
        { id: "lines", label: "Chart path and account", render: row => row.lines.map((line, index) =>
          <div key={index} title={line.accountId ?? undefined}>{line.accountPath} · {line.accountId?.slice(0, 8) || "Unscoped"}</div>) },
        { id: "debit", label: "Debit", numeric: true, render: row => row.lines.map((line, index) => <div key={index}>{line.debit}</div>) },
        { id: "credit", label: "Credit", numeric: true, render: row => row.lines.map((line, index) => <div key={index}>{line.credit}</div>) }
      ]} />
  </section>;
}

export function StatementAudit({ workspace }: { workspace: StatementWorkspace }) {
  return <DenseDataTable rows={workspace.audit} getRowId={row => row.commandId} tableId="statement-accounting-audit"
    ariaLabel="Statement decision history" caption="Account rules and period decisions, newest first"
    emptyText="No retained decisions in this scope." maxVisibleRows={20} tableClassName="min-w-[48rem]"
    columns={[
      { id: "at", label: "Recorded at", sortValue: row => row.at, render: row => <time dateTime={row.at}>{row.at}</time> },
      { id: "action", label: "Action", sortValue: row => row.action, render: row => row.action },
      { id: "actor", label: "Actor", sortValue: row => row.actor,
        render: row => <span className="block max-w-60 whitespace-normal">{withAttestation(row.actor, row)}</span> },
      { id: "reason", label: "Rationale", render: row => <span className="block max-w-80 whitespace-normal break-words">{row.rationale}</span> },
      { id: "evidence", label: "Evidence and identities", render: row =>
        <details className="max-w-80 whitespace-normal break-all"><summary className="cursor-pointer">{row.evidenceId}</summary>
          <p>Command {row.commandId}</p>
          {row.economicId && <p>Activity {row.economicId} · Revision {row.revisionId}</p>}
          {row.ruleId && <p>Rule {row.ruleId} v{row.ruleRevision}</p>}
          {row.journalEntryId && <p>Journal {row.journalEntryId}</p>}
        </details> }
    ]} />;
}
