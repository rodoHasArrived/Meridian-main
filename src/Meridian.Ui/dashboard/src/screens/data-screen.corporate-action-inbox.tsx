import { exportTableQuery } from "@/lib/table-workbench";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { Search, ShieldAlert } from "lucide-react";
import { useCallback, useMemo, useState } from "react";
import { CorporateActionCalendarPanel } from "@/screens/corporate-action-calendar";
import { ToolbarStrip } from "@/components/meridian/ui-kit-primitives";
import { DenseRowDetailPanel } from "@/components/meridian/dense-row-detail-accessibility";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { PanelReload } from "@/components/ui/panel-reload";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { CorporateActionImpactSection } from "@/screens/data-screen.corporate-action-impact";
import { CorporateActionEventCalendar } from "@/screens/corporate-action-event-calendar";
import { CashDividendAttestationPanel } from "@/components/meridian/cash-dividend-attestation-panel";
import type {
  CorporateActionAcceptanceReceipt,
  CorporateActionInboxFilters,
  CorporateActionInboxRowModel,
  CorporateActionInboxViewModel
} from "@/screens/data-screen.corporate-action-inbox.view-model";
import type {
  CorporateActionBasisComparison,
  CorporateActionJournalPreview,
  CorporateActionLotPreview,
  CorporateActionReconciliationPreview
} from "@/types";

import { VALUE_STATE_LABELS, isUnavailableLabel } from "@/lib/format";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { TimeText } from "@/components/ui/time-text";
export const CORPORATE_ACTION_CASE_WORKSPACE_ID = "corporate-action-case-workspace";
const EMPTY_CORPORATE_ACTION_ROWS: CorporateActionInboxRowModel[] = [];

const queueColumns: TableWorkbenchColumn<CorporateActionInboxRowModel>[] = [
  {
    id: "event",
    exportValue: (row) => `${row.actionType} ${row.ticker}`,
    label: "Event",
    render: (row) => (
      <span className="block min-w-0">
        <span className="flex flex-wrap items-center gap-1.5">
          <Badge variant={row.tone === "warning" ? "warning" : "outline"}>{row.actionType}</Badge>
          <span className="font-mono font-semibold text-foreground">{row.ticker}</span>
        </span>
        <span className="mt-1 block break-all font-mono text-xs text-muted-foreground">{row.securityId}</span>
      </span>
    )
  },
  {
    id: "deadline",
    exportValue: (row) => row.exDateLabel,
    label: "Ex-date",
    render: (row) => (
      <span className="block">
        <CalendarDateLabel className="block font-mono text-foreground" label={row.exDateLabel} />
        <span className={row.daysUntilEx !== null && row.daysUntilEx < 0 ? "text-xs text-danger" : "text-xs text-muted-foreground"}>{row.countdownLabel}</span>
      </span>
    )
  },
  {
    id: "case",
    exportValue: (row) => row.statusLabel,
    label: "Case / status",
    render: (row) => (
      <span className="block">
        <span className="block text-foreground">{row.statusLabel}</span>
        <span className="block max-w-48 truncate font-mono text-xs text-muted-foreground" title={row.caseIdLabel}>
          {row.caseIdLabel}
        </span>
      </span>
    )
  },
  {
    id: "assignment",
    exportValue: (row) => row.assignmentLabel,
    label: "Assignment",
    render: (row) => (
      <span className="block">
        <span className="block text-foreground">{row.assignmentLabel}</span>
        <span className="text-xs text-muted-foreground">{row.permissionLabel}</span>
      </span>
    )
  },
  {
    id: "control",
    exportValue: (row) => row.versionLabel,
    label: "Conflict / version",
    render: (row) => (
      <span className="block">
        <Badge variant={row.tone === "warning" ? "warning" : "outline"}>{row.conflictLabel}</Badge>
        <span className="mt-1 block font-mono text-xs text-muted-foreground">{row.versionLabel}</span>
      </span>
    )
  },
  {
    id: "value",
    exportValue: (row) => row.valueLabel,
    label: "Terms",
    align: "right",
    render: (row) => (
      <span className="block">
        <span className="block font-mono tabular-nums text-foreground">{row.valueLabel}</span>
        <span className="text-xs text-muted-foreground">{row.consensusLabel}</span>
      </span>
    )
  }
];

/**
 * An ex-date, record date or payable date label from the inbox model. A real calendar date becomes
 * a `<time>`; a label the server did not supply as one (VALUE_STATE_LABELS.unavailable) is printed as it was.
 */
function CalendarDateLabel({ label, className }: { label: string; className?: string }) {
  return <LocalDateText className={className} value={label} fallback={label} />;
}

const INBOX_ROW_DATE_FACT_FIELDS: ReadonlySet<string> = new Set(["Ex-date", "Record date", "Payable date"]);

function uniqueOptions(rows: CorporateActionInboxRowModel[], field: "statusLabel" | "assignmentLabel" | "conflictLabel") {
  return [...new Set(rows.map((row) => row[field]))].sort((left, right) => left.localeCompare(right));
}

function QueueFilters({
  filters,
  rows,
  onChange
}: {
  filters: CorporateActionInboxFilters;
  rows: CorporateActionInboxRowModel[];
  onChange: (filters: CorporateActionInboxFilters) => void;
}) {
  const statusOptions = useMemo(() => uniqueOptions(rows, "statusLabel"), [rows]);
  const assignmentOptions = useMemo(() => uniqueOptions(rows, "assignmentLabel"), [rows]);
  const conflictOptions = useMemo(() => uniqueOptions(rows, "conflictLabel"), [rows]);

  return (
    <fieldset className="grid gap-2 rounded-[2px] border border-border bg-secondary/10 p-3 md:grid-cols-4">
      <legend className="px-1 text-xs font-semibold uppercase tracking-wide text-muted-foreground">Queue filters</legend>
      <label className="grid gap-1 text-xs font-medium text-muted-foreground">
        Search cases
        <Input
          value={filters.search}
          onChange={(event) => onChange({ ...filters, search: event.target.value })}
          leadingIcon={<Search className="h-4 w-4" />}
          placeholder="Ticker, security, case, source"
          aria-label="Search corporate action cases"
        />
      </label>
      <label className="grid gap-1 text-xs font-medium text-muted-foreground">
        Status
        <Select value={filters.status} onChange={(event) => onChange({ ...filters, status: event.target.value })}>
          <option value="All">All statuses</option>
          {statusOptions.map((option) => <option key={option} value={option}>{option}</option>)}
        </Select>
      </label>
      <label className="grid gap-1 text-xs font-medium text-muted-foreground">
        Assignment
        <Select value={filters.assignment} onChange={(event) => onChange({ ...filters, assignment: event.target.value })}>
          <option value="All">All assignments</option>
          {assignmentOptions.map((option) => <option key={option} value={option}>{option}</option>)}
        </Select>
      </label>
      <label className="grid gap-1 text-xs font-medium text-muted-foreground">
        Conflict
        <Select value={filters.conflict} onChange={(event) => onChange({ ...filters, conflict: event.target.value })}>
          <option value="All">All conflict states</option>
          {conflictOptions.map((option) => <option key={option} value={option}>{option}</option>)}
        </Select>
      </label>
    </fieldset>
  );
}

function UnavailableState({ title, reason }: { title: string; reason: string }) {
  return (
    <div className="rounded-[2px] border border-dashed border-border bg-secondary/10 px-3 py-2.5">
      <div className="flex items-center gap-2 text-sm font-semibold text-foreground">
        <ShieldAlert className="h-4 w-4 text-muted-foreground" aria-hidden="true" />
        {title}
      </div>
      <p className="mt-1 text-xs leading-5 text-muted-foreground">{reason}</p>
    </div>
  );
}

function WorkspaceSection({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <section className="rounded-[2px] border border-border bg-background p-3" aria-labelledby={`corporate-action-${title.toLowerCase().replaceAll(" ", "-")}`}>
      <h4 id={`corporate-action-${title.toLowerCase().replaceAll(" ", "-")}`} className="text-sm font-semibold text-foreground">{title}</h4>
      <div className="mt-2">{children}</div>
    </section>
  );
}

function SourceFacts({ row }: { row: CorporateActionInboxRowModel }) {
  const suppliedFacts = row.durableCase?.sourceFacts ?? [];
  // Only the facts this screen derives from the inbox row are known to be calendar dates; a
  // server-supplied fact is printed as supplied, whatever its field is called.
  const derivedFromInboxRow = suppliedFacts.length === 0;
  const facts = derivedFromInboxRow ? [
    { field: "Action type", value: row.actionType, source: row.winningSource, agreesWithWinner: true, evidenceId: row.sourceEvidenceReference },
    { field: "Ex-date", value: row.exDateLabel, source: row.winningSource, agreesWithWinner: true, evidenceId: row.sourceEvidenceReference },
    { field: "Record date", value: row.recordDateLabel, source: row.winningSource, agreesWithWinner: true, evidenceId: row.sourceEvidenceReference },
    { field: "Payable date", value: row.payableDateLabel, source: row.winningSource, agreesWithWinner: true, evidenceId: row.sourceEvidenceReference },
    { field: "Terms", value: row.valueLabel, source: row.winningSource, agreesWithWinner: true, evidenceId: row.sourceEvidenceReference }
  ] : suppliedFacts;
  return (
    <div className="overflow-x-auto">
      <TableWorkbench workbenchId="data-corporate-action-source-facts" sourceKey={row.rowId}
        sourceDescription="Source facts retained for the selected corporate action case; fallback summaries do not establish complete source evidence."
        completePopulation={suppliedFacts.length > 0} rows={facts.map((fact, index) => ({ ...fact, id: `${fact.field}:${index}` }))}
        getRowId={(fact) => fact.id} getSearchText={(fact) => `${fact.field} ${fact.value} ${fact.source} ${fact.evidenceId ?? ""}`}
        ariaLabel="Corporate action source facts and provenance" emptyText="No retained source facts."
        columns={[{ id: "field", label: "Field", render: (fact) => fact.field, exportValue: (fact) => fact.field },
          { id: "value", label: "Winning value", render: (fact) => derivedFromInboxRow && INBOX_ROW_DATE_FACT_FIELDS.has(fact.field) ? <CalendarDateLabel label={fact.value} /> : fact.value, exportValue: (fact) => fact.value },
          { id: "source", label: "Source", render: (fact) => fact.source, exportValue: (fact) => fact.source },
          { id: "evidence", label: "Evidence", render: (fact) => fact.evidenceId ?? VALUE_STATE_LABELS.unavailable, exportValue: (fact) => fact.evidenceId }]} />
      <p className="mt-2 text-xs text-muted-foreground">
        Agreeing sources: {row.agreeingSources.join(", ") || "none"} · Dissenting sources: {row.dissentingSources.join(", ") || "none"}
      </p>
    </div>
  );
}

function BasisComparison({ rows }: { rows: CorporateActionBasisComparison[] }) {
  if (rows.length === 0) {
    return <UnavailableState title="Basis treatment not supplied" reason="GAAP, STAT, tax, and management treatment must come from the server-owned policy and preview service." />;
  }
  return (
    <DenseDataTable
      ariaLabel="Accounting basis comparison"
      emptyText="Basis treatment not supplied"
      maxVisibleRows={null}
      rows={rows}
      getRowId={item => item.basis}
      columns={[
        { id: "basis", label: "Basis", rowHeader: true, render: item => item.basis },
        { id: "treatment", label: "Treatment", render: item => item.treatment },
        { id: "taxability", label: "Taxability", render: item => item.taxability },
        { id: "bookValue", label: "Book value", render: item => item.bookValueEffect },
        { id: "gainLoss", label: "Gain / loss", render: item => item.gainLossRecognition },
        { id: "holdingPeriod", label: "Holding period", render: item => item.holdingPeriodTreatment },
        { id: "status", label: "Status", render: item => item.status }
      ]}
    />
  );
}

function LotPreview({ rows }: { rows: CorporateActionLotPreview[] }) {
  if (rows.length === 0) {
    return <UnavailableState title="Lot preview unavailable" reason="No versioned lot-mutation preview was supplied. Accepting the canonical fact does not change lots." />;
  }
  return (
    <ul className="grid gap-1.5 text-xs" aria-label="Lot mutation preview">
      {rows.map((lot) => (
        <li key={`${lot.basis}-${lot.lotId}`} className="rounded-[2px] border border-border px-2.5 py-2">
          <span className="font-mono font-semibold">{lot.lotId}</span> · {lot.basis} · {lot.operation}
          <span className="block text-muted-foreground">Quantity {lot.quantityBefore} → {lot.quantityAfter} · Book value {lot.bookValueBefore} → {lot.bookValueAfter}</span>
        </li>
      ))}
    </ul>
  );
}

function JournalPreview({ rows }: { rows: CorporateActionJournalPreview[] }) {
  if (rows.length === 0) {
    return <UnavailableState title="Journal preview unavailable" reason="No balanced, versioned journal preview was supplied. Accepting the canonical fact does not post accounting." />;
  }
  return (
    <DenseDataTable
      ariaLabel="Journal preview"
      emptyText="Journal preview unavailable"
      maxVisibleRows={null}
      rows={rows}
      getRowId={line => line.lineId}
      columns={[
        { id: "basis", label: "Basis", render: line => line.basis },
        { id: "account", label: "Account", rowHeader: true, render: line => line.account },
        { id: "debit", label: "Debit", className: "text-right font-mono tabular-nums", render: line => line.debit },
        { id: "credit", label: "Credit", className: "text-right font-mono tabular-nums", render: line => line.credit },
        { id: "currency", label: "Currency", render: line => line.currency }
      ]}
    />
  );
}

function Reconciliation({ rows }: { rows: CorporateActionReconciliationPreview[] }) {
  if (rows.length === 0) {
    return <UnavailableState title="Reconciliation not available" reason="Cash, security movement, lot, journal, and reporting controls are available only after the server creates them." />;
  }
  return (
    <dl className="grid gap-2 sm:grid-cols-2">
      {rows.map((control) => (
        <div key={control.control} className="rounded-[2px] border border-border px-2.5 py-2 text-xs">
          <dt className="font-semibold">{control.control} · {control.status}</dt>
          <dd className="mt-1 text-muted-foreground">Expected {control.expected} · Actual {control.actual} · Variance {control.variance}</dd>
        </div>
      ))}
    </dl>
  );
}

function CaseWorkspace({ row, panel }: { row: CorporateActionInboxRowModel; panel: CorporateActionInboxViewModel }) {
  const durableCase = row.durableCase;
  const acceptDisabledReason = row.acceptCanonicalFactDisabledReason;
  const nativeCaseId = durableCase?.caseId ?? row.compactCase?.caseId;
  const nativeScope = durableCase?.scope ?? row.compactCase?.scope;
  const boundCashDividendCase = nativeCaseId && nativeScope?.ledgerBookId
    && /^[a-f0-9-]{36}$/i.test(nativeCaseId) && /^[a-f0-9-]{36}$/i.test(nativeScope.ledgerBookId);

  return (
    <DenseRowDetailPanel
      id={CORPORATE_ACTION_CASE_WORKSPACE_ID}
      ariaLabel={`Corporate action case workspace for ${row.actionType} on ${row.ticker}`}
      selectedSourceLabel="Selected from corporate action case queue"
      className="row-detail-panel h-fit min-w-0 space-y-3"
    >
      <div className="head">
        <div className="min-w-0">
          <div className="eyebrow-label eyebrow-label--sentence">Corporate action case</div>
          <h3 className="mt-1 text-base font-semibold text-foreground">{row.actionType} · {row.ticker}</h3>
          <p className="mt-1 break-all font-mono text-xs text-muted-foreground">{row.caseIdLabel}</p>
        </div>
        <Badge variant={row.tone === "warning" ? "warning" : "outline"}>{row.statusLabel}</Badge>
      </div>
      <dl className="grid gap-2 text-xs sm:grid-cols-2 xl:grid-cols-4">
        {([
          ["Proposal", row.proposalIdLabel],
          ["Version", row.versionLabel],
          ["Assignment", row.assignmentLabel],
          ["Conflict", row.conflictLabel],
          ["Permission", row.permissionLabel],
          ["Tenant / company", row.acceptanceScope ? `${row.acceptanceScope.tenantId} / ${row.acceptanceScope.companyId}` : VALUE_STATE_LABELS.unavailable],
          ["Book / basis", row.acceptanceScope ? `${row.acceptanceScope.ledgerBookId ?? VALUE_STATE_LABELS.unavailable} / ${row.acceptanceScope.accountingBasis ?? VALUE_STATE_LABELS.unavailable}` : VALUE_STATE_LABELS.unavailable],
          ["Source event", row.sourceEventLabel],
          ["Source observed", row.sourceObservedAtLabel],
          ["Source evidence", row.sourceEvidenceReference ?? VALUE_STATE_LABELS.unavailable],
          ["Ex-date", <><CalendarDateLabel label={row.exDateLabel} /> ({row.countdownLabel})</>],
          ["Record date", <CalendarDateLabel label={row.recordDateLabel} />],
          ["Payable date", <CalendarDateLabel label={row.payableDateLabel} />]
        ] satisfies Array<[string, React.ReactNode]>).map(([label, value]) => (
          <div key={label} className="rounded-[2px] border border-border bg-secondary/10 px-2.5 py-2">
            <dt className="text-muted-foreground">{label}</dt>
            <dd className="mt-0.5 font-medium text-foreground">{value}</dd>
          </div>
        ))}
      </dl>
      <div className="flex flex-wrap gap-2 border-y border-border py-3" aria-label="Corporate action case actions">
        <Button
          type="button"
          size="sm"
          onClick={() => panel.requestAcceptance(row)}
          disabled={!row.canAcceptCanonicalFact || panel.acceptingKey !== null}
          disabledReason={acceptDisabledReason}
        >
          {panel.pendingAcceptance && panel.acceptingKey === row.rowId ? "Accepting canonical fact…" : "Accept canonical fact"}
        </Button>
        {row.canRejectProposal ? (
          <Button type="button" variant="outline" size="sm" disabled={panel.acceptingKey !== null}
            onClick={() => panel.requestRejection(row)}>
            Reject proposal
          </Button>
        ) : null}
        <p className="self-center text-xs text-muted-foreground">
          {boundCashDividendCase
            ? "Source acceptance grants no accounting authority. The bounded cash-dividend attestation controls below use their own book policy and permissions."
            : "Election submission, treatment approval, and accounting posting remain outside this foundation workflow."}
        </p>
      </div>
      {panel.acceptErrors[row.rowId] ? <StatusBanner role="alert" tone="danger" title="Canonical fact not accepted" detail={panel.acceptErrors[row.rowId]} /> : null}
      {boundCashDividendCase && nativeScope ? <CashDividendAttestationPanel caseId={nativeCaseId} scope={nativeScope}
        onCommitted={() => void panel.refresh()} /> : null}
      <WorkspaceSection title="Source facts and provenance"><SourceFacts row={row} /></WorkspaceSection>
      <WorkspaceSection title="Entitlement and election">
        <h4 className="text-xs font-semibold">Actual election cutoffs</h4>
        {row.electionCalendar?.evidenceState === "Available" && row.electionCalendar.cutoffs.length > 0 ? (
          <ul className="mb-3 mt-2 space-y-2 text-xs">{row.electionCalendar.cutoffs.map((cutoff) => (
            <li key={cutoff.id} className="break-words rounded-sm border border-border p-2">
              <strong>{cutoff.label}</strong> · <span className="font-mono">{cutoff.deadlineAt}</span> (source offset)
              <span className="mt-1 block text-muted-foreground">{cutoff.source} · {cutoff.evidenceReference}</span>
            </li>
          ))}</ul>
        ) : <p className="mb-3 mt-1 text-xs text-muted-foreground">{row.electionCalendar?.evidenceState === "Available" ? "The source retained no actual election cutoffs." : "Actual election cutoff evidence is unavailable. Ex-date and offer expiry do not establish an election deadline."}</p>}
        {durableCase?.entitlement ? (
          <dl className="grid gap-2 text-xs sm:grid-cols-2">
            {Object.entries(durableCase.entitlement).map(([label, value]) => (
              <div key={label}><dt className="text-muted-foreground">{label}</dt><dd className="font-medium">{value}</dd></div>
            ))}
          </dl>
        ) : (
          <UnavailableState title="Entitlement not supplied" reason="Record-date positions, scope, election options, and custody evidence must be calculated and retained by the server." />
        )}
        {durableCase && durableCase.elections.length > 0 ? (
          <ul className="mt-2 grid gap-1 text-xs">{durableCase.elections.map((election, index) => (
            <li key={election.electionId ?? `${election.optionLabel}-${index}`} className="rounded-[2px] border border-border px-2.5 py-2">
              {election.optionLabel} · {election.quantity} · {election.status}
            </li>
          ))}</ul>
        ) : null}
      </WorkspaceSection>
      <WorkspaceSection title="Basis comparison"><BasisComparison rows={durableCase?.basisComparisons ?? []} /></WorkspaceSection>
      <WorkspaceSection title="Lot preview"><LotPreview rows={durableCase?.lotPreview ?? []} /></WorkspaceSection>
      <WorkspaceSection title="Journal preview"><JournalPreview rows={durableCase?.journalPreview ?? []} /></WorkspaceSection>
      <WorkspaceSection title="Reconciliation"><Reconciliation rows={durableCase?.reconciliation ?? []} /></WorkspaceSection>
      <WorkspaceSection title="History and proof">
        {durableCase && (durableCase.history.length > 0 || durableCase.proofReferences.length > 0) ? (
          <div className="grid gap-2 text-xs">
            <ol className="grid gap-1">
              {durableCase.history.map((entry) => (
                <li key={entry.eventId} className="rounded-[2px] border border-border px-2.5 py-2">
                  <span className="font-mono"><TimeText value={entry.atUtc} precision="second" /></span> · {entry.actor} · {entry.action}
                  {entry.evidenceId ? <span className="block font-mono text-muted-foreground">Evidence {entry.evidenceId}</span> : null}
                </li>
              ))}
            </ol>
            <p className="font-mono text-muted-foreground">Proof: {durableCase.proofReferences.join(", ") || VALUE_STATE_LABELS.unavailable}</p>
          </div>
        ) : (
          <UnavailableState title="Case history and proof not supplied" reason="The current inbox contract supplies provider staging facts only. Durable transitions, evidence IDs, and proof hashes remain unavailable." />
        )}
      </WorkspaceSection>
    </DenseRowDetailPanel>
  );
}

function AcceptanceReceipt({ receipt, onClose }: { receipt: CorporateActionAcceptanceReceipt; onClose: () => void }) {
  const restatement = receipt.result.restatement;
  const sourceConflict = receipt.result.sourceConflict;
  const restatementPending = restatement?.evaluationStatus === "PendingPeriodValidation";
  const warningTitle = receipt.queueRefreshWarning
    ? "Canonical fact accepted; queue refresh incomplete"
    : sourceConflict
      ? "Canonical fact accepted; source conflict requires resolution"
      : restatementPending
        ? "Canonical fact accepted; period validation pending"
        : "Canonical fact accepted";
  return (
    <div className="space-y-2" role="status" aria-live="polite">
      <StatusBanner
        tone={receipt.queueRefreshWarning || sourceConflict || restatementPending ? "warning" : "success"}
        title={warningTitle}
        detail={`Corporate action ${receipt.result.corporateAction.corpActId} · audit ${receipt.result.audit.auditId} · actor ${receipt.result.audit.actor} · recorded ${receipt.result.audit.recordedAtUtc}${receipt.result.replayed ? " · idempotent replay" : ""}`}
      />
      {receipt.queueRefreshWarning ? <p className="text-xs text-warning">{receipt.queueRefreshWarning}</p> : null}
      {sourceConflict ? (
        <div className="rounded-[2px] border border-warning/50 bg-warning/5 px-3 py-2.5 text-xs">
          <div className="font-semibold">Open source conflict · {sourceConflict.field}</div>
          <p className="mt-1 text-muted-foreground">{sourceConflict.description}</p>
          <p className="mt-1 font-mono text-muted-foreground">
            Conflict {sourceConflict.conflictId} · {sourceConflict.candidates.map((candidate) => candidate.source).join(", ")}
          </p>
        </div>
      ) : null}
      {restatement ? (
        <div className="rounded-[2px] border border-border px-3 py-2.5 text-xs">
          <div className="font-semibold">
            {restatementPending
              ? `Period validation pending · ${restatement.candidates.length} candidate${restatement.candidates.length === 1 ? "" : "s"}`
              : restatement.restatementRequired
              ? `Restatement review required · ${restatement.candidates.length} candidate${restatement.candidates.length === 1 ? "" : "s"}`
              : "No restatement required"}
          </div>
          {restatement.candidates.length > 0 ? (
            <ul className="mt-1 grid gap-1 text-muted-foreground">
              {restatement.candidates.map((candidate) => (
                <li key={candidate.reportId}><span className="font-mono">{candidate.periodLabel}</span> · {candidate.summary} · {candidate.changedLines.length} changed line(s)</li>
              ))}
            </ul>
          ) : null}
        </div>
      ) : (
        <p className="text-xs text-muted-foreground">Restatement impact was not returned for this append.</p>
      )}
      <Button type="button" size="sm" variant="ghost" onClick={onClose}>Dismiss receipt</Button>
    </div>
  );
}

function RejectProposalDialog({ panel, row }: { panel: CorporateActionInboxViewModel; row: CorporateActionInboxRowModel }) {
  const [reason, setReason] = useState("");
  const busy = panel.acceptingKey !== null;
  return (
    <Dialog open onOpenChange={(open) => { if (!open) panel.cancelRejection(); }}>
      <DialogContent className="max-w-lg" aria-labelledby="reject-proposal-title" aria-describedby="reject-proposal-description">
        <DialogHeader>
          <DialogTitle id="reject-proposal-title">Reject {row.actionType} for {row.ticker}?</DialogTitle>
          <DialogDescription id="reject-proposal-description">
            This removes the proposal from every affected inbox. The review history keeps your reason.
          </DialogDescription>
        </DialogHeader>
        <p className="text-sm">{row.winningSource} · {row.valueLabel} · Ex-date <CalendarDateLabel label={row.exDateLabel} /> · {row.versionLabel}</p>
        <label className="grid gap-1 text-sm">
          Reason for rejection
          <Input required value={reason} disabled={busy} onChange={(event) => setReason(event.target.value)} />
        </label>
        {panel.rejectionError ? <StatusBanner role="alert" tone="danger" title="Rejection failed" detail={panel.rejectionError} /> : null}
        <div className="flex flex-wrap justify-end gap-2">
          <Button type="button" variant="outline" disabled={busy} onClick={panel.cancelRejection}>Cancel</Button>
          <Button type="button" disabled={!reason.trim() || busy} busy={busy} busyLabel="Rejecting proposal"
            onClick={() => void panel.confirmRejection(reason)}>Confirm rejection</Button>
        </div>
      </DialogContent>
    </Dialog>
  );
}

function AcceptCanonicalFactDialog({ panel }: { panel: CorporateActionInboxViewModel }) {
  const row = panel.pendingAcceptance;
  const titleId = "accept-canonical-fact-title";
  const descriptionId = "accept-canonical-fact-description";
  return (
    <Dialog open={Boolean(row)} onOpenChange={(open) => { if (!open) panel.cancelAcceptance(); }}>
      {row ? (
        <DialogContent className="max-w-3xl" aria-labelledby={titleId} aria-describedby={descriptionId}>
          <DialogHeader>
            <DialogTitle id={titleId}>Accept {row.actionType} as a canonical fact?</DialogTitle>
            <DialogDescription id={descriptionId}>
              This appends the selected provider proposal for {row.ticker} to Security Master. It does not confirm entitlement,
              submit an election, approve GAAP, STAT, tax, or management treatment, change lots, or post journals. Server policy
              and concurrency are checked on submit.
            </DialogDescription>
          </DialogHeader>
          <dl className="grid gap-2 rounded-[2px] border border-border bg-secondary/10 p-3 text-xs sm:grid-cols-2">
            <div><dt className="text-muted-foreground">Winning source</dt><dd className="font-medium">{row.winningSource}</dd></div>
            <div><dt className="text-muted-foreground">Terms</dt><dd className="font-mono">{row.valueLabel}</dd></div>
            <div><dt className="text-muted-foreground">Ex-date</dt><dd className="font-mono"><CalendarDateLabel label={row.exDateLabel} /></dd></div>
            <div><dt className="text-muted-foreground">Version</dt><dd className="font-mono">{row.versionLabel}</dd></div>
            <div><dt className="text-muted-foreground">Scope</dt><dd className="font-mono">{row.acceptanceScope ? `${row.acceptanceScope.tenantId} / ${row.acceptanceScope.companyId}` : VALUE_STATE_LABELS.unavailable}</dd></div>
            <div><dt className="text-muted-foreground">Idempotency key</dt><dd className="break-all font-mono">{panel.pendingAcceptanceRequest?.idempotencyKey ?? VALUE_STATE_LABELS.unavailable}</dd></div>
          </dl>
          {panel.pendingAcceptanceRequest ? (
            <CorporateActionImpactSection
              key={`${panel.pendingAcceptanceRequest.proposalId}:${panel.pendingAcceptanceRequest.expectedVersion}`}
              proposalId={panel.pendingAcceptanceRequest.proposalId}
              proposalVersion={panel.pendingAcceptanceRequest.expectedVersion}
            />
          ) : null}
          {panel.acceptErrors[row.rowId] ? <StatusBanner role="alert" tone="danger" title="Canonical fact not accepted" detail={panel.acceptErrors[row.rowId]} /> : null}
          <div className="flex flex-wrap justify-end gap-2">
            <Button type="button" variant="outline" onClick={panel.cancelAcceptance} disabled={panel.acceptingKey !== null}>Cancel</Button>
            <Button
              type="button"
              onClick={() => void panel.confirmAcceptance()}
              busy={panel.acceptingKey === row.rowId}
              busyLabel="Accepting canonical fact"
              aria-label={`Accept ${row.actionType} for ${row.ticker} as a canonical Security Master fact`}
            >
              Accept canonical fact
            </Button>
          </div>
        </DialogContent>
      ) : null}
    </Dialog>
  );
}

export function CorporateActionInboxRegion({ panel }: { panel: CorporateActionInboxViewModel }) {
  const allRows = panel.model?.rows ?? EMPTY_CORPORATE_ACTION_ROWS;
  const conflictCount = allRows.filter((row) => row.conflictLabel !== "None" && !isUnavailableLabel(row.conflictLabel)).length;
  const unassignedCount = allRows.filter((row) => row.assignmentLabel === "Unassigned").length;
  const durableCaseCount = allRows.filter((row) => row.durableCase !== null || row.compactCase !== null).length;
  const calendarScope = [...new Set(allRows.map((row) => `${row.acceptanceScope?.tenantId ?? "unknown"}:${row.acceptanceScope?.companyId ?? "unknown"}`))].sort().join("|");
  const selectQueueRow = panel.selectRow;
  const selectCalendarCase = useCallback((caseId: string, proposalId: string) => {
    const row = allRows.find((candidate) => candidate.compactCase?.caseId === caseId || candidate.durableCase?.caseId === caseId || candidate.proposalIdLabel === proposalId);
    if (row) selectQueueRow(row.rowId);
  }, [allRows, selectQueueRow]);

  return (
    <section aria-labelledby="corporate-action-inbox-title" className="workspace-region corporate-action-inbox-region">
      <Card className="panel-surface">
        <CardHeader className="gap-3">
          <div className="flex flex-wrap items-start justify-between gap-3">
            <div>
              <CardTitle id="corporate-action-inbox-title">
                Corporate action case queue
                {panel.model && panel.model.stagedCount > 0 ? ` (${panel.model.stagedCount})` : null}
              </CardTitle>
              <CardDescription>
                Review provider facts separately from entitlement, election, basis treatment, lot mutation, journal posting, and reconciliation.
                {panel.model ? ` ${panel.model.summary} Last ingest: ${panel.model.lastIngestLabel}.` : null}
              </CardDescription>
            </div>
            <div className="flex flex-wrap gap-2">
              <Button type="button" variant="outline" size="sm" disabled disabledReason={panel.bulkAcceptDisabledReason}>Bulk accept</Button>
              <PanelReload reload={() => panel.pendingAcceptance || panel.pendingRejection || panel.acceptingKey ? undefined : panel.refresh()} failed={Boolean(panel.error)} busy={panel.loading} what="corporate action case queue" />
            </div>
          </div>
          <ToolbarStrip
            ariaLabel="Corporate action queue summary"
            items={[
              { id: "staged", label: "Staged", value: String(panel.model?.stagedCount ?? 0) },
              { id: "conflicts", label: "Conflicts", value: String(conflictCount) },
              { id: "unassigned", label: "Unassigned", value: String(unassignedCount) },
              { id: "durable", label: "Durable cases", value: String(durableCaseCount) }
            ]}
          />
        </CardHeader>
        <CardContent className="space-y-4">
          {panel.rejectionReceipt ? <StatusBanner role="status" tone="success" title="Proposal rejected" detail={panel.rejectionReceipt} /> : null}
          <CorporateActionCalendarPanel scopeKey={calendarScope} selectedCaseId={panel.selectedRow?.compactCase?.caseId ?? panel.selectedRow?.durableCase?.caseId} onCaseSelected={selectCalendarCase} onChanged={() => void panel.refresh()} />
          {panel.acceptanceReceipt ? <AcceptanceReceipt receipt={panel.acceptanceReceipt} onClose={panel.clearAcceptanceReceipt} /> : null}
          {panel.error && !panel.model ? (
            <StatusBanner role="alert" tone="danger" title="Corporate action case queue unavailable" detail={panel.error} />
          ) : panel.error ? (
            <StatusBanner role="alert" tone="warning" title="Showing retained queue data" detail={panel.error} />
          ) : null}
          {panel.model?.hasPartialProviderFailure ? (
            <StatusBanner
              role="status"
              tone="warning"
              title="Provider ingest partially succeeded"
              detail={`${panel.model.errors.length} provider error${panel.model.errors.length === 1 ? "" : "s"} occurred; available proposals remain reviewable.`}
            />
          ) : null}
          {panel.loading && !panel.model ? (
            <p className="text-sm text-muted-foreground" role="status">Loading corporate action case queue…</p>
          ) : panel.model ? (
            <>
              <QueueFilters filters={panel.filters} rows={allRows} onChange={panel.setFilters} />
              <details className="rounded-sm border border-border p-3">
                <summary className="cursor-pointer text-sm font-semibold focus-visible:outline focus-visible:outline-2 focus-visible:outline-primary">Monthly dates in filtered queue</summary>
                <div className="mt-3"><CorporateActionEventCalendar rows={panel.rows} selectedRowId={panel.selectedRowKey} onSelectRow={panel.selectRow} workspaceId={CORPORATE_ACTION_CASE_WORKSPACE_ID} /></div>
              </details>
              <div className="grid gap-4 2xl:grid-cols-[minmax(0,1.35fr)_minmax(24rem,0.85fr)]">
                <TableWorkbench workbenchId="data-corporate-action-queue" sourceKey={allRows.map((row) => `${row.acceptanceScope?.tenantId ?? "unknown"}:${row.acceptanceScope?.companyId ?? "unknown"}`).sort().join("|")}
                  sourceDescription="CSV includes all authorized shared economic reference proposals and exact tenant/company cases, with per-row evidence namespaces."
                  filterState={{ ...panel.filters }} onRestoreFilters={(filters) => panel.setFilters({ search: filters.search ?? "", status: filters.status ?? "All", assignment: filters.assignment ?? "All", conflict: filters.conflict ?? "All" })}
                  onExportAll={(columns, search, sort, signal) => exportTableQuery("data-corporate-action-queue", columns, search, sort?.columnId, sort?.direction, signal, { ...panel.filters })}
                  getSearchText={(row) => `${row.ticker} ${row.actionType} ${row.statusLabel} ${row.assignmentLabel}`}
                  columns={queueColumns}
                  rows={panel.rows}
                  getRowId={(row) => row.rowId}
                  getRowAriaLabel={(row) => `${row.actionType} for ${row.ticker}, ex-date ${row.exDateLabel}, status ${row.statusLabel}, assignment ${row.assignmentLabel}, conflict ${row.conflictLabel}, version ${row.versionLabel}`}
                  getRowSelectAriaLabel={(row) => `Inspect corporate action case for ${row.actionType} on ${row.ticker}`}
                  getRowAriaControls={() => CORPORATE_ACTION_CASE_WORKSPACE_ID}
                  getRowAriaExpanded={(row) => panel.selectedRowKey === row.rowId}
                  getRowTypeaheadText={(row) => `${row.ticker} ${row.actionType} ${row.caseIdLabel}`}
                  onRowSelect={(row) => panel.selectRow(row.rowId)}
                  selectedRowId={panel.selectedRowKey}
                  emptyText={allRows.length === 0 ? panel.model.summary : "No corporate action cases match the current filters."}
                  ariaLabel="Corporate action case queue"
                  tableId="corporate-action-case-queue"
                  caption="Corporate action proposals and durable processing cases; use keyboard row navigation to inspect the case workspace."
                />
                {panel.selectedRow ? (
                  <CaseWorkspace row={panel.selectedRow} panel={panel} />
                ) : (
                  <DenseRowDetailPanel
                    id={CORPORATE_ACTION_CASE_WORKSPACE_ID}
                    ariaLabel="No corporate action case selected"
                    selectedSourceLabel="No selected corporate action case"
                    className="row-detail-panel h-fit min-w-0"
                  >
                    <div className="eyebrow-label eyebrow-label--sentence">Corporate action case</div>
                    <h3 className="mt-2 text-sm font-semibold text-foreground">No case selected</h3>
                    <p className="mt-2 text-sm text-muted-foreground">Adjust the filters or select a queue row to inspect source facts and processing evidence.</p>
                  </DenseRowDetailPanel>
                )}
              </div>
            </>
          ) : null}
          {panel.model && panel.model.errors.length > 0 ? (
            <details className="rounded-[2px] border border-border px-3 py-2">
              <summary className="cursor-pointer text-sm font-semibold">Provider errors last run ({panel.model.errors.length})</summary>
              <ul className="mt-2 grid gap-1">
                {panel.model.errors.map((message, index) => (
                  <li key={`${message}-${index}`} className="font-mono text-xs text-muted-foreground">{message}</li>
                ))}
              </ul>
            </details>
          ) : null}
        </CardContent>
      </Card>
      <AcceptCanonicalFactDialog panel={panel} />
      {panel.pendingRejection ? <RejectProposalDialog key={panel.pendingRejection.rowId} row={panel.pendingRejection} panel={panel} /> : null}
    </section>
  );
}
