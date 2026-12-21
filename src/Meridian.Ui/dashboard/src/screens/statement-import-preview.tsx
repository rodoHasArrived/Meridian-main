import { formatNumber, VALUE_STATE_LABELS } from "@/lib/format";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { cn } from "@/lib/utils";
import {
  STATEMENT_FORMAT_DRIFT_ISSUE_CODE,
  statementColumnConfidenceBadgeVariant,
  statementIssueBadgeVariant
} from "@/screens/statement-import-panel.view-model";
import type { StatementImportPreview } from "@/types";
import { usesTrackedCaps } from "@/design-system/label-case";
import { formatMoney } from "@/lib/format";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { FinancialValue } from "@/components/meridian/financial-value";

export interface StatementImportPreviewDetailsProps {
  onSelectKind: (kind: string) => void;
  preview: StatementImportPreview;
  selectedKind: string | null;
}

export function StatementImportPreviewDetails({
  onSelectKind,
  preview,
  selectedKind
}: StatementImportPreviewDetailsProps) {
  const selectedKindSummary = preview.kindSummaries.find((summary) => summary.kind === selectedKind)
    ?? preview.kindSummaries[0]
    ?? null;

  return (
    <Card>
      <CardHeader>
        <CardTitle>Preview: {preview.fileName}</CardTitle>
        <CardDescription>
          {preview.connectorDisplayName} parsed {preview.recordCount} records. {preview.nextAction}
        </CardDescription>
        <div className="mt-1">
          <Badge variant={preview.status === "ReadyToImport" ? "success" : "warning"}>
            {preview.status}
          </Badge>
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-5">
        {preview.bankStatement && <BankPreview summary={preview.bankStatement} />}
        <StatementEvidenceSummary preview={preview} />
        <StatementColumnMappingTable preview={preview} />
        <StatementKindSummarySection
          preview={preview}
          selectedKind={selectedKindSummary?.kind ?? null}
          onSelectKind={onSelectKind}
        />
        {!preview.rows?.length && selectedKindSummary?.sampleRecords.map((record, index) =>
          <StatementJournalPreview key={index} record={record} />)}
        <StatementIssueList preview={preview} />
      </CardContent>
    </Card>
  );
}

export function StatementJournalPreview({ record }: {
  record: StatementImportPreview["kindSummaries"][number]["sampleRecords"][number];
}) {
  const draft = record.journalPreview;
  if (!draft) return null;
  const cash = draft.cash;
  const rows = [...draft.components, cash].map(part => ({
    part,
    line: draft.journalLines.find(item => (item.economicComponentId ?? "cash") === part.componentId)
  }));
  return (
    <section aria-label="Journal preview" className="space-y-2 rounded-md border p-3 text-sm">
      <h3 className="font-semibold">{record.account} · {cash.sourceTransactionId} · Revision {cash.sourceRevision}</h3>
      <p>{record.tradeDate} · {record.symbol} · {record.activityType} · Proposed {draft.classification} · {draft.ruleId}</p>
      {draft.reviewReason && <p role="alert">Review required · {draft.reviewReason}</p>}
      <DenseDataTable
        ariaLabel="Source measurements and proposed journal lines"
        caption="Source measurements and proposed journal lines"
        emptyText="No source measurements"
        maxVisibleRows={null}
        rows={rows}
        getRowId={row => row.part.componentId}
        columns={[
          { id: "sourceField", label: "Source field", rowHeader: true, className: "font-mono", render: ({ part }) => part.sourceField },
          { id: "component", label: "Component", render: ({ part }) => part.componentId.replace("component.", "") },
          { id: "sourceAmount", label: "Source amount", render: ({ part }) => part.amount == null ? "Missing" : `${part.amount} ${part.currency ?? ""}` },
          { id: "account", label: "Account", render: ({ line }) => line?.accountPath },
          { id: "debit", label: "Debit", render: ({ line }) => line?.side === "Debit" && line.amount },
          { id: "credit", label: "Credit", render: ({ line }) => line?.side === "Credit" && line.amount }
        ]}
      />
      <p>Remaining cash difference · {draft.remainingCashDifference == null
        ? VALUE_STATE_LABELS.unavailable : `${draft.remainingCashDifference} ${cash.currency}`}</p>
    </section>
  );
}

function BankPreview({ summary: s }: { summary: NonNullable<StatementImportPreview["bankStatement"]> }) {
  const amounts = [["Inflows", s.inflows], ["Outflows", s.outflows], ["Closing balance", s.closingBalance]] as const;
  return <section aria-label="Bank statement totals" className="space-y-2 rounded-md border p-3 tabular-nums">
    <h3 className="font-semibold">Bank statement · {s.statementDate ?? VALUE_STATE_LABELS.unavailable} · Revision {s.revision}</h3>
    <p className="text-sm">{s.profileId} · Mapping version {s.profileVersion}</p>
    <p className="text-sm">Received {s.received} · Accepted {s.accepted} · Duplicate {s.duplicates} · Rejected {s.rejected}</p>
    <dl className="grid gap-3 md:grid-cols-3">
      {amounts.map(([title, amount]) => <div key={title}>
        <dt className="text-sm text-muted-foreground">{title}</dt>
        <dd>{amount == null ? VALUE_STATE_LABELS.unavailable : <FinancialValue value={amount} currency={s.currency ?? undefined}
          condition="provisional" reason="Totals cover unique, valid bank rows before review." decimals={6} inspectionLabel={title} />}</dd>
      </div>)}
    </dl>
    {s.driftDetected && <p role="alert">The bank changed its columns. Verify each mapping before committing.</p>}
    <details className="text-sm"><summary>Source and mapping evidence</summary>
      <p className="break-all">File · {s.sourceDigest}</p>
      <p className="break-all">Profile · {s.profileDigest}</p>
      <p className="break-all">Normalized rows · {s.normalizedDigest}</p>
    </details>
  </section>;
}

function StatementEvidenceSummary({ preview }: { preview: StatementImportPreview }) {
  const accounts = preview.accountSnapshots ?? [];
  const subtypes = preview.activitySubtypeSummaries ?? [];
  const completeness = preview.activityCompleteness ?? [];
  if (accounts.length === 0 && subtypes.length === 0 && completeness.length === 0 &&
      !preview.taxLotCount && !preview.borrowPositionCount) return null;

  return (
    <div className="flex flex-col gap-3 rounded-[2px] border border-border bg-muted/15 p-3" aria-label="Canonical statement evidence">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <p className="text-xs font-semibold">Canonical provider evidence</p>
        <div className="flex flex-wrap gap-1.5">
          <Badge variant="outline">Tax lots {preview.taxLotCount ?? 0}</Badge>
          <Badge variant="outline">Borrow positions {preview.borrowPositionCount ?? 0}</Badge>
          {completeness.map((cursor, index) => (
            <Badge key={`${cursor.lastEventId ?? "cursor"}-${index}`} variant={cursor.isComplete ? "success" : "danger"}>
              Activity {cursor.isComplete ? "complete" : "incomplete"} · {cursor.sourceRecordCount} records / {cursor.pageCount} pages
            </Badge>
          ))}
        </div>
      </div>
      {accounts.map((account) => (
        <div key={`${account.providerId}:${account.accountId}`} className="grid gap-2 text-xs sm:grid-cols-2 lg:grid-cols-4">
          <EvidenceMetric label="Account" value={`${account.providerId} · ${account.accountId}`} />
          <EvidenceMetric label="Regime" value={account.marginRegime} />
          <EvidenceMetric label="Provider maintenance" value={formatAmount(account.maintenanceMargin, account.currency)} />
          <EvidenceMetric label="Provider excess" value={formatAmount(account.excessLiquidity, account.currency)} />
          {account.restrictions.length ? <p className="text-destructive sm:col-span-2 lg:col-span-4">{account.restrictions.join("; ")}</p> : null}
        </div>
      ))}
      {subtypes.length ? (
        <div className="flex flex-wrap gap-1.5">
          {subtypes.map((item) => <Badge key={`${item.category}:${item.subtype}`} variant="outline">{item.category} · {item.subtype} {item.recordCount}</Badge>)}
        </div>
      ) : null}
    </div>
  );
}

function EvidenceMetric({ label, value }: { label: string; value: string }) {
  return <div><p className={cn("text-xs text-muted-foreground", usesTrackedCaps(label) && "type-label--caps")}>{label}</p><p className="mt-1 font-mono">{value}</p></div>;
}

function formatAmount(value: number | null, currency: string) {
  return formatMoney(value, { currency, fallback: "Not reported" });
}

function StatementColumnMappingTable({ preview }: { preview: StatementImportPreview }) {
  if (preview.columnMappings.length === 0) {
    return null;
  }

  return (
    <div className="overflow-x-auto">
      <DenseDataTable
          columns={[
            { id: "column-1", label: "Source column", className: "px-2 py-1.5 font-mono", render: (mapping) => <>{mapping.sourceColumn}</> },
            { id: "column-2", label: "Canonical field", className: "px-2 py-1.5 font-mono", render: (mapping) => <>{mapping.canonicalField ?? VALUE_STATE_LABELS.unavailable}</> },
            { id: "column-3", label: "Confidence", className: "px-2 py-1.5", render: (mapping) => <>
                <Badge
                  variant={statementColumnConfidenceBadgeVariant(mapping.confidence)}
                  title={`${mapping.rationale} (score ${formatNumber(mapping.score, { minimumFractionDigits: 2, maximumFractionDigits: 2 })})`}
                >
                  {mapping.confidence}
                </Badge>
              </> }
          ]}
          rows={preview.columnMappings}
          getRowId={(mapping) => String(mapping.sourceColumn)}
          getRowClassName={() => "border-b border-border/60"}
          ariaLabel={"Statement column mappings"}
          tableClassName={"w-full border-collapse text-xs"}
          emptyText={"No records."}
          maxVisibleRows={null}
        />
    </div>
  );
}

function StatementKindSummarySection({
  onSelectKind,
  preview,
  selectedKind
}: StatementImportPreviewDetailsProps) {
  if (preview.kindSummaries.length === 0) {
    return null;
  }

  const selected = preview.kindSummaries.find((summary) => summary.kind === selectedKind)
    ?? preview.kindSummaries[0]
    ?? null;

  return (
    <div className="flex flex-col gap-3">
      <div className="flex flex-wrap gap-2" role="group" aria-label="Record kinds">
        {preview.kindSummaries.map((summary) => (
          <button
            key={summary.kind}
            type="button"
            aria-pressed={summary.kind === selected?.kind}
            className={cn(
              "inline-flex items-center gap-1.5 rounded-[2px] border px-2.5 py-1 font-mono text-xs font-semibold uppercase tracking-[0.14em]",
              "focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40",
              summary.kind === selected?.kind
                ? "border-primary bg-primary/15 text-primary"
                : "border-border bg-secondary/35 text-muted-foreground hover:border-[var(--ws-border-hover)]"
            )}
            onClick={() => onSelectKind(summary.kind)}
          >
            {summary.kind}
            <span aria-hidden="true">{summary.recordCount}</span>
            <span className="sr-only">{summary.recordCount} records</span>
          </button>
        ))}
      </div>
      {selected && selected.sampleRecords.length > 0 ? (
        <div className="overflow-x-auto">
          <table className="w-full border-collapse text-xs" aria-label={`Sample ${selected.kind} records`}>
            <caption className="sr-only">Sample records parsed for the {selected.kind} kind</caption>
            <thead>
              <tr className="border-b border-border text-left font-mono text-xs uppercase tracking-[0.14em] text-muted-foreground">
                <th scope="col" className="px-2 py-1.5">Account</th>
                <th scope="col" className="px-2 py-1.5">Symbol</th>
                <th scope="col" className="px-2 py-1.5">Activity</th>
                <th scope="col" className="px-2 py-1.5">Trade date</th>
                <th scope="col" className="px-2 py-1.5 text-right">Quantity</th>
                <th scope="col" className="px-2 py-1.5 text-right">Price</th>
                <th scope="col" className="px-2 py-1.5 text-right">Cash</th>
              </tr>
            </thead>
            <tbody>
              {selected.sampleRecords.map((record, index) => (
                <tr key={`${record.externalTransactionId ?? record.symbol}-${index}`} className="border-b border-border/60">
                  <td className="px-2 py-1.5 font-mono">{record.account}</td>
                  <td className="px-2 py-1.5 font-mono">{record.symbol}</td>
                  <td className="px-2 py-1.5" title={record.providerActivityCode ?? undefined}>
                    {record.activitySubtype ?? record.activityType}
                  </td>
                  <td className="px-2 py-1.5 font-mono">{record.tradeDate}</td>
                  <td className="px-2 py-1.5 text-right font-mono">{record.quantity}</td>
                  <td className="px-2 py-1.5 text-right font-mono">{record.price}</td>
                  <td className="px-2 py-1.5 text-right font-mono">{record.cashAmount}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : null}
    </div>
  );
}

function StatementIssueList({ preview }: { preview: StatementImportPreview }) {
  if (preview.issues.length === 0) {
    return null;
  }

  return (
    <ul className="flex flex-col gap-1.5" aria-label="Statement import issues">
      {preview.issues.map((issue, index) => (
        <li
          key={`${issue.code}-${issue.rowNumber ?? "file"}-${index}`}
          className="flex flex-wrap items-center gap-2 rounded-[2px] border border-border/60 bg-card px-2 py-1.5 text-xs"
        >
          <Badge variant={statementIssueBadgeVariant(issue.severity)}>{issue.severity}</Badge>
          <span className="font-mono text-xs uppercase tracking-[0.12em] text-muted-foreground">
            {issue.code}
            {issue.rowNumber !== null ? ` · row ${issue.rowNumber}` : ""}
            {issue.field ? ` · ${issue.field}` : ""}
          </span>
          <span className="min-w-0 flex-1">
            {issue.message}
            {issue.code === STATEMENT_FORMAT_DRIFT_ISSUE_CODE
              ? " Review the mapping profile before committing — the statement layout drifted from the accepted fingerprint."
              : ""}
          </span>
        </li>
      ))}
    </ul>
  );
}
