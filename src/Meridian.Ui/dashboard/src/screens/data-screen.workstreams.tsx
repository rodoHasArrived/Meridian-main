import { exportTableQuery } from "@/lib/table-workbench";
import { ClipboardCopy, Download, Save, Trash2 } from "lucide-react";
import { Link } from "react-router-dom";
import { DenseRowDetailPanel } from "@/components/meridian/dense-row-detail-accessibility";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { EmptyState as ConcreteEmptyState } from "@/components/data/empty-state";
import { Pagination } from "@/components/data/pagination";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { ProviderProvenancePanel } from "@/components/meridian/provider-provenance-panel";
import { CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBanner } from "@/components/ui/status-banner";
import { BackfillCoverageChart } from "@/components/meridian/backfill-coverage-chart";
import { WorkstationBackfillReceipts } from "@/screens/data-screen.backfill-quota";
import type { DataQueryPanelViewModel } from "@/screens/data-screen.query-panel.view-model";
import {
  DATA_BACKFILL_DETAIL_PANEL_ID,
  DATA_EXPORT_DETAIL_PANEL_ID,
  type DataOperationsBackfillDetailState,
  type DataOperationsBackfillRow,
  type BackfillRemediationQueueRow,
  type DataOperationsDetailField,
  type DataOperationsEmptyState,
  type DataOperationsExportDetailState,
  type DataOperationsExportRow,
  type useDataViewModel
} from "@/screens/data-screen.view-model";
import { cn } from "@/lib/utils";
import { usesTrackedCaps } from "@/design-system/label-case";
import { TextArea } from "@/components/ui/text-area";
import { Select } from "@/components/ui/select";
import { TimeText } from "@/components/ui/time-text";

type DataOperationsVm = ReturnType<typeof useDataViewModel>;

const backfillQueueColumns: TableWorkbenchColumn<DataOperationsBackfillRow>[] = [
  {
    id: "job",
    exportValue: (row) => row.jobId,
    label: "Job",
    render: (backfill) => (
      <span className="block min-w-0">
        <span className="block break-all font-mono font-semibold text-foreground">{backfill.jobId}</span>
        <span className="mt-1 block text-xs text-muted-foreground">{backfill.provider}{backfill.usedFallback ? " · Fallback used" : ""}</span>
      </span>
    )
  },
  {
    id: "scope",
    label: "Scope",
    render: (backfill) => <span className="text-muted-foreground">{backfill.scope}</span>
  },
  {
    id: "status",
    exportValue: (row) => row.status,
    label: "Status",
    render: (backfill) => (
      <Badge
        variant={backfill.status === "Review" || backfill.status === "Failed" ? "warning" : backfill.status === "Running" ? "default" : "outline"}
      >
        {backfill.status}
      </Badge>
    )
  },
  {
    id: "progress",
    exportValue: (row) => row.progress,
    label: "Progress",
    render: (backfill) => (
      <span className="block min-w-[8rem]">
        <span className="mb-1 block font-mono text-xs text-muted-foreground">{backfill.progress}</span>
        <span className="block h-1 rounded-full bg-border/70">
          <span className="block h-1 rounded-full bg-primary transition-all" style={{ width: backfill.progress }} />
        </span>
      </span>
    )
  },
  {
    id: "updated",
    exportValue: (row) => row.updatedAt,
    label: "Updated",
    render: (backfill) => <span className="font-mono text-xs text-muted-foreground"><TimeText value={backfill.updatedAt} precision="second" /></span>
  }
];

const remediationQueueColumns: TableWorkbenchColumn<BackfillRemediationQueueRow>[] = [
  {
    id: "execution",
    exportValue: (row) => row.executionId,
    label: "Execution",
    render: (row) => (
      <span className="block min-w-0">
        <span className="block font-mono font-semibold text-foreground">{row.executionId}</span>
        <span className="mt-1 block text-xs text-muted-foreground">{row.symbols}</span>
      </span>
    )
  },
  {
    id: "provider",
    exportValue: (row) => row.provider,
    label: "Provider",
    render: (row) => <span className="font-mono text-xs">{row.provider}</span>
  },
  {
    id: "tier",
    exportValue: (row) => row.tier,
    label: "SLA tier",
    sortable: true,
    render: (row) => <Badge variant={row.tierSort === 0 ? "warning" : "outline"}>{row.tier}</Badge>
  },
  {
    id: "status",
    exportValue: (row) => row.status,
    label: "Status",
    render: (row) => (
      <Badge variant={row.status === "Overdue" || row.status === "Failed" ? "danger" : row.status === "Completed" ? "success" : "warning"}>
        {row.status}
      </Badge>
    )
  },
  {
    id: "deadline",
    exportValue: (row) => row.deadline,
    label: "Deadline",
    sortable: true,
    render: (row) => <span className="font-mono text-xs">{row.deadline}</span>
  },
  {
    id: "ownership",
    exportValue: (row) => `${row.workflow}; ${row.owner}`,
    label: "Workflow / owner",
    render: (row) => (
      <span className="block min-w-0">
        <span className="block text-sm">{row.workflow}</span>
        <span className="mt-1 block text-xs text-muted-foreground">{row.owner}</span>
      </span>
    )
  },
  {
    id: "outcome",
    exportValue: (row) => `${row.outcome}; ${row.evidence}`,
    label: "Outcome / evidence",
    render: (row) => (
      <span className="block min-w-0">
        <span className="block text-sm">{row.outcome}</span>
        <span className="mt-1 block text-xs text-muted-foreground">{row.evidence}</span>
      </span>
    )
  }
];

const exportColumns: TableWorkbenchColumn<DataOperationsExportRow>[] = [
  {
    id: "profile",
    exportValue: (row) => row.profile,
    label: "Profile",
    render: (item) => (
      <span className="block min-w-0">
        <span className="block font-semibold text-foreground">{item.profile}</span>
        <span className="mt-1 block font-mono text-xs text-muted-foreground">{item.exportId}</span>
      </span>
    )
  },
  {
    id: "target",
    exportValue: (row) => row.target,
    label: "Target",
    render: (item) => <span className="text-muted-foreground">{item.target}</span>
  },
  {
    id: "status",
    exportValue: (row) => row.statusLabel,
    label: "Status",
    render: (item) => <Badge variant={item.statusVariant} dot>{item.statusLabel}</Badge>
  },
  {
    id: "rows",
    exportValue: (row) => row.rows,
    label: "Rows",
    align: "right",
    render: (item) => <span className="font-mono text-xs text-foreground">{item.rows}</span>
  },
  {
    id: "updated",
    exportValue: (row) => row.updatedAt,
    label: "Updated",
    render: (item) => <span className="font-mono text-xs text-muted-foreground"><TimeText value={item.updatedAt} precision="second" /></span>
  }
];

export function DataBackfillWorkstream({ vm, onBackfillCompleted, children }: {
  vm: DataOperationsVm;
  onBackfillCompleted?: () => void;
  children?: React.ReactNode;
}) {
  return (
    <section aria-labelledby="data-backfill-queue-title" className="workspace-region">
      <CardHeader>
        <div className="flex items-center justify-between gap-3">
          <div>
            <CardTitle id="data-backfill-queue-title">Backfill queue</CardTitle>
            <CardDescription>Run or inspect historical repairs that support market-data quality and export readiness.</CardDescription>
          </div>
          <Button size="sm" onClick={vm.openBackfillDialog}>
            Trigger backfill
          </Button>
        </div>
      </CardHeader>
      <CardContent className="space-y-3">
        <div className="grid gap-3 xl:grid-cols-[minmax(0,1fr)_minmax(18rem,0.48fr)]">
          {vm.backfillSection.hasRows ? (
            <TableWorkbench workbenchId="data-backfill-queue" sourceKey={vm.backfillSection.rows.map((row) => row.jobId).join("|")}
              sourceDescription="Current source-backed Data workspace backfill snapshot; execution history is a separate source."
              onExportAll={(columns, search, sort, signal) => exportTableQuery("data-backfill-queue", columns, search, sort?.columnId, sort?.direction, signal)}
              getSearchText={(row) => `${row.jobId} ${row.provider} ${row.scope} ${row.status}`}
              columns={backfillQueueColumns}
              rows={vm.backfillSection.rows}
              getRowId={(backfill) => backfill.rowId}
              getRowAriaLabel={(backfill) => backfill.ariaLabel}
              getRowSelectAriaLabel={(backfill) => backfill.selectAriaLabel}
              getRowAriaControls={(backfill) => backfill.detailPanelId}
              getRowAriaExpanded={(backfill) => backfill.expanded}
              getRowClassName={(backfill) => backfill.rowClassName}
              selectedRowId={vm.selectedBackfillRowId}
              onRowSelect={(backfill) => vm.selectBackfill(backfill.jobId)}
              emptyText={vm.backfillSection.emptyState.description}
              ariaLabel={vm.backfillSection.tableLabel}
              caption={vm.backfillSection.description}
              maxVisibleRows={100}
            />
          ) : (
            <EmptyState state={vm.backfillSection.emptyState} />
          )}
          <BackfillDetailPanel
            detail={vm.selectedBackfillDetail}
            emptyState={vm.backfillDetailEmptyState ?? vm.backfillSection.emptyState}
            receipt={vm.selectedBackfill?.providerProvenance}
            onBackfillCompleted={onBackfillCompleted}
          />
        </div>
        <WorkstationBackfillReceipts rows={vm.queuedBackfills} error={vm.queuedBackfills.length > 0 ? vm.remediationHistoryError : null} />
        {vm.retainedBackfillHistory && !vm.remediationHistoryError && !vm.remediationHistoryLoading ? <BackfillCoverageChart history={vm.retainedBackfillHistory} /> : null}
        {children}
        <section aria-labelledby="backfill-remediation-sla-title" className="mt-5 space-y-3 border-t border-border/70 pt-4">
          <div className="flex flex-wrap items-start justify-between gap-2">
            <div>
              <h3 id="backfill-remediation-sla-title" className="font-semibold text-foreground">Remediation SLA queue</h3>
              <p className="text-xs leading-5 text-muted-foreground">
                Durable auto-remediation evidence, ordered by typed SLA tier or deadline.
              </p>
            </div>
            {vm.remediationQueueState ? (
              <div className="text-right text-xs text-muted-foreground">
                <div>Default provider: <span className="font-mono text-foreground">{vm.remediationQueueState.defaultProvider}</span></div>
                <div>Observed <TimeText value={vm.remediationQueueState.observedAt} precision="second" /></div>
              </div>
            ) : null}
          </div>
          {vm.remediationHistoryError ? (
            <StatusBanner tone="danger" title="Remediation history unavailable" detail={vm.remediationHistoryError} />
          ) : vm.remediationHistoryLoading ? (
            <p role="status" className="text-sm text-muted-foreground">Loading durable remediation history…</p>
          ) : vm.remediationQueueState && vm.remediationQueueState.rows.length > 0 ? (
            <TableWorkbench workbenchId="data-remediation-queue" sourceKey={vm.remediationQueueState.observedAt}
              sourceDescription="Global host backfill history. View is a bounded execution window; CSV filters all retained remediation executions."
              onExportAll={(columns, search, sort, signal) => exportTableQuery("data-remediation-queue", columns, search, sort?.columnId, sort?.direction, signal)}
              getSearchText={(row) => `${row.executionId} ${row.symbols} ${row.provider} ${row.status} ${row.workflow}`}
              columns={remediationQueueColumns}
              rows={vm.remediationQueueState.rows}
              getRowId={(row) => row.executionId}
              getRowAriaLabel={(row) => `${row.symbols}; ${row.tier}; ${row.status}; ${row.deadline}`}
              emptyText="No auto-remediation SLA evidence is retained."
              ariaLabel="Backfill remediation SLA queue"
              caption={vm.remediationQueueState.summary}
              sort={vm.remediationQueueSort}
              onToggleSort={vm.toggleRemediationQueueSort}
              maxVisibleRows={100}
            />
          ) : (
            <EmptyState state={{
              title: "No remediation SLA evidence",
              description: "Auto-remediation executions with typed SLA evidence will appear here after a gap repair runs."
            }} />
          )}
        </section>
      </CardContent>
    </section>
  );
}

export function DataExportWorkstream({ vm }: { vm: DataOperationsVm }) {
  return (
    <section aria-labelledby="data-recent-exports-title" className="workspace-region">
      <CardHeader>
        <CardTitle id="data-recent-exports-title">Recent exports</CardTitle>
        <CardDescription>Latest package and reporting outputs tied to Data workspace evidence.</CardDescription>
      </CardHeader>
      <CardContent>
        <div className="grid gap-3 xl:grid-cols-[minmax(0,1fr)_minmax(18rem,0.48fr)]">
          {vm.exportSection.hasRows ? (
            <TableWorkbench workbenchId="data-export-packages" sourceKey={vm.exportSection.rows.map((row) => row.exportId).join("|")}
              sourceDescription="Complete current Data workspace package snapshot; not the historical report-package catalog."
              onExportAll={(columns, search, sort, signal) => exportTableQuery("data-export-packages", columns, search, sort?.columnId, sort?.direction, signal)}
              getSearchText={(row) => `${row.exportId} ${row.profile} ${row.target} ${row.statusLabel}`}
              columns={exportColumns}
              rows={vm.exportSection.rows}
              getRowId={(item) => item.rowId}
              getRowAriaLabel={(item) => item.ariaLabel}
              getRowSelectAriaLabel={(item) => item.selectAriaLabel}
              getRowAriaControls={(item) => item.detailPanelId}
              getRowAriaExpanded={(item) => item.expanded}
              getRowClassName={(item) => item.rowClassName}
              selectedRowId={vm.exportSection.selectedRowId}
              onRowSelect={(item) => vm.selectExport(item.exportId)}
              emptyText={vm.exportSection.emptyState.description}
              ariaLabel={vm.exportSection.tableLabel}
              caption={vm.exportSection.description}
              maxVisibleRows={100}
            />
          ) : (
            <EmptyState state={vm.exportSection.emptyState} />
          )}
          <ExportDetailPanel
            detail={vm.exportSection.selectedDetail}
            emptyState={vm.exportSection.detailEmptyState ?? vm.exportSection.emptyState}
          />
        </div>
      </CardContent>
    </section>
  );
}

export function DataQueryWorkstream({
  queryPanel,
  savedQueryName,
  setSavedQueryName
}: {
  queryPanel: DataQueryPanelViewModel;
  savedQueryName: string;
  setSavedQueryName: (value: string) => void;
}) {
  return (
    <section aria-labelledby="data-query-title" className="workspace-region">
      <CardHeader>
        <CardTitle id="data-query-title">SQL query</CardTitle>
        <CardDescription>
          Query market data with read-only SQL. Use a path from <code>meridian_files</code> in{" "}
          <code>read_parquet</code> or <code>read_json_auto</code>. Refresh the storage catalog after files change.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <div className="grid gap-3">
          <TextArea
            value={queryPanel.sql}
            onChange={(event) => queryPanel.setSql(event.target.value)}
            rows={5}
            spellCheck={false}
            aria-label="SQL statement"
            className="w-full font-mono text-sm"
          />
          <details className="rounded-md border border-border/70 bg-secondary/15 px-3 py-2">
            <summary className="cursor-pointer text-sm font-semibold text-foreground focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40">
              Query library
            </summary>
            <p className="mt-2 text-xs leading-5 text-muted-foreground">
              Recipes use synthetic data. Selecting one replaces the editor text. Review the inputs and checks before running it.
            </p>
            <div className="mt-3 grid gap-2 lg:grid-cols-[minmax(0,1fr)_minmax(0,1fr)]">
              {queryPanel.recipes.length === 0 ? (
                <Button type="button" variant="outline" size="sm" disabled={queryPanel.busy} onClick={queryPanel.browseRecipes}>
                  Browse decimal recipes
                </Button>
              ) : (
                <Select aria-label="Decimal recipe" disabled={queryPanel.busy} defaultValue="" onChange={(event) => {
                  const recipe = queryPanel.recipes.find((item) => item.name === event.currentTarget.value);
                  if (recipe) queryPanel.loadQuery(recipe.sql);
                  event.currentTarget.value = "";
                }}>
                  <option value="">Choose a decimal recipe</option>
                  {queryPanel.recipes.map(({ name, policy }) => (
                    <option key={name} value={name}>{policy}</option>
                  ))}
                </Select>
              )}
              <label className="grid gap-1 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
                Recent queries
                <Select
                  className="min-h-9 text-sm font-normal normal-case tracking-normal"
                  aria-label="Recent SQL query history"
                  defaultValue=""
                  onChange={(event) => {
                    if (event.currentTarget.value) {
                      queryPanel.loadQuery(event.currentTarget.value);
                      event.currentTarget.value = "";
                    }
                  }}
                >
                  <option value="">Select a recent query</option>
                  {queryPanel.history.map((entry) => (
                    <option key={`${entry.lastUsedAt}-${entry.sql}`} value={entry.sql}>
                      {entry.sql}
                    </option>
                  ))}
                </Select>
              </label>
              <div className="grid gap-1">
                <label
                  htmlFor="data-query-save-name"
                  className="text-xs font-semibold uppercase tracking-wide text-muted-foreground"
                >
                  Save query
                </label>
                <div className="flex flex-col gap-2 sm:flex-row">
                  <input
                    id="data-query-save-name"
                    type="text"
                    value={savedQueryName}
                    onChange={(event) => setSavedQueryName(event.currentTarget.value)}
                    placeholder="Query name"
                    aria-label="Saved SQL query name"
                    className="min-h-9 flex-1 rounded-md border border-border/70 bg-background px-2 py-1 text-sm text-foreground"
                  />
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    onClick={() => {
                      queryPanel.saveCurrentQuery(savedQueryName);
                      setSavedQueryName("");
                    }}
                    disabled={savedQueryName.trim().length === 0 || queryPanel.sql.trim().length === 0}
                  >
                    <Save className="h-3.5 w-3.5" aria-hidden="true" />
                    Save
                  </Button>
                </div>
              </div>
            </div>
            {queryPanel.savedQueries.length > 0 ? (
              <div className="mt-3 flex flex-wrap gap-2" aria-label="Saved SQL queries">
                {queryPanel.savedQueries.map((savedQuery) => (
                  <span
                    key={savedQuery.id}
                    className="inline-flex items-center gap-1 rounded-md border border-border/70 bg-background/40 px-2 py-1"
                  >
                    <Button
                      type="button"
                      variant="ghost"
                      size="sm"
                      onClick={() => queryPanel.loadQuery(savedQuery.sql)}
                      aria-label={`Load saved SQL query ${savedQuery.name}`}
                    >
                      {savedQuery.name}
                    </Button>
                    <Button
                      type="button"
                      variant="ghost"
                      size="icon"
                      onClick={() => queryPanel.deleteSavedQuery(savedQuery.id)}
                      aria-label={`Delete saved SQL query ${savedQuery.name}`}
                      title={`Delete ${savedQuery.name}`}
                    >
                      <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
                    </Button>
                  </span>
                ))}
              </div>
            ) : null}
          </details>
          <div className="flex flex-wrap items-center gap-3">
            <Button type="button" onClick={() => void queryPanel.run()} disabled={queryPanel.busy}>
              {queryPanel.busy ? "Running..." : "Run query"}
            </Button>
            <Button
              type="button"
              variant="outline"
              onClick={() => void queryPanel.copyResults()}
              disabled={!queryPanel.canCopyOrExport}
            >
              <ClipboardCopy className="h-3.5 w-3.5" aria-hidden="true" />
              Copy CSV
            </Button>
            <Button
              type="button"
              variant="outline"
              onClick={() => queryPanel.exportCsv()}
              disabled={!queryPanel.canCopyOrExport}
            >
              <Download className="h-3.5 w-3.5" aria-hidden="true" />
              Export result preview CSV
            </Button>
            {queryPanel.result ? (
              <span className="text-sm text-muted-foreground" role="status">
                {queryPanel.resultStatus}
              </span>
            ) : null}
          </div>
          {queryPanel.copyStatus ? (
            <p className="text-sm text-muted-foreground" role="status">{queryPanel.copyStatus}</p>
          ) : null}
          {queryPanel.truncationMessage ? (
            <StatusBanner tone="warning" title="Result window" detail={queryPanel.truncationMessage} />
          ) : null}
          {queryPanel.error ? (
            <StatusBanner tone="danger" title="Query failed" detail={queryPanel.error} />
          ) : null}
          {queryPanel.result && queryPanel.result.columns.length > 0 ? (
            <div className="overflow-x-auto rounded-md border border-border/70" aria-label="Query results">
              <TableWorkbench workbenchId="data-query-results" sourceKey={queryPanel.result.executionId ?? "unretained-preview"}
                sourceDescription={queryPanel.result.executionId
                  ? `CSV uses the last completed retained execution (${queryPanel.result.retainedRowCount ?? "all"} rows). Run again to apply SQL edits.`
                  : "This result has no retained execution reference. Run the query again to enable complete CSV export; result preview export covers loaded records only."}
                onExportAll={queryPanel.result.executionId ? (columns, search, sort, signal) => exportTableQuery("data-query-results", columns, search, sort?.columnId, sort?.direction, signal, { executionId: queryPanel.result!.executionId! }) : undefined}
                columns={queryPanel.result.columns.map((column, index) => ({ id: `${index}:${column}`, label: column,
                  render: (row: { id: string; values: (string | null)[] }) => row.values[index] ?? "null", exportValue: (row: { id: string; values: (string | null)[] }) => row.values[index] }))}
                rows={queryPanel.visibleRows.map((values, index) => ({ id: String(index), values }))} getRowId={(row) => row.id}
                getSearchText={(row) => row.values.join(" ")} ariaLabel="Query results" emptyText="No query results." />
            </div>
          ) : null}
          {queryPanel.result && queryPanel.resultRowCount > queryPanel.rowsPerPage ? (
            <Pagination
              currentPage={queryPanel.currentPage}
              totalPages={queryPanel.totalPages}
              totalItems={queryPanel.resultRowCount}
              itemsPerPage={queryPanel.rowsPerPage}
              onPageChange={queryPanel.setPage}
            />
          ) : null}
        </div>
      </CardContent>
    </section>
  );
}

function BackfillDetailPanel({
  detail,
  emptyState,
  receipt,
  onBackfillCompleted
}: {
  detail: DataOperationsBackfillDetailState | null;
  emptyState: DataOperationsEmptyState | null;
  receipt?: import("@/types/provider-provenance").ProviderProvenanceReceipt | null;
  onBackfillCompleted?: () => void;
}) {
  if (!detail) {
    return (
      <DenseRowDetailPanel
        id={DATA_BACKFILL_DETAIL_PANEL_ID}
        role="status"
        ariaLabel="Backfill detail empty state"
        className="row-detail-panel h-fit min-w-0"
      >
        <div className="eyebrow-label">Selected Backfill</div>
        <h3 className="mt-2 text-sm font-semibold text-foreground">
          {emptyState?.title ?? "No backfill selected"}
        </h3>
        <p className="mt-2 text-sm leading-6 text-muted-foreground">
          {emptyState?.description ?? "Select a backfill row to inspect repair scope, provider, progress, and update evidence."}
        </p>
      </DenseRowDetailPanel>
    );
  }

  return (
    <DenseRowDetailPanel
      id={detail.id}
      ariaLabel={detail.ariaLabel}
      className="row-detail-panel h-fit min-w-0"
    >
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="min-w-0">
          <div className="eyebrow-label">Selected Backfill</div>
          <h3 className="mt-2 text-sm font-semibold text-foreground">{detail.title}</h3>
          <p className="mt-2 text-sm leading-6 text-muted-foreground">{detail.description}</p>
        </div>
        <Badge variant={detail.statusVariant} dot>
          {detail.statusLabel}
        </Badge>
      </div>
      <div className="mt-3 grid gap-2 sm:grid-cols-2 xl:grid-cols-1">
        {detail.rows.map((field) => (
          <FieldTile key={field.id} field={field} />
        ))}
      </div>
      {receipt || detail.statusLabel === "Completed" || detail.statusLabel === "Failed" ? (
        <ProviderProvenancePanel receipt={receipt} onBackfillCompleted={onBackfillCompleted} />
      ) : null}
    </DenseRowDetailPanel>
  );
}

function ExportDetailPanel({
  detail,
  emptyState
}: {
  detail: DataOperationsExportDetailState | null;
  emptyState: DataOperationsEmptyState | null;
}) {
  if (!detail) {
    return (
      <aside
        id={DATA_EXPORT_DETAIL_PANEL_ID}
        role="status"
        aria-label="Export detail empty state"
        className="row-detail-panel h-fit min-w-0"
      >
        <div className="eyebrow-label">Selected Export</div>
        <h3 className="mt-2 text-sm font-semibold text-foreground">
          {emptyState?.title ?? "No export selected"}
        </h3>
        <p className="mt-2 text-sm leading-6 text-muted-foreground">
          {emptyState?.description ?? "Select an export row to inspect readiness, target, row count, and delivery guidance."}
        </p>
      </aside>
    );
  }

  return (
    <aside
      id={detail.id}
      role="region"
      aria-label={detail.ariaLabel}
      aria-live="polite"
      className="row-detail-panel h-fit min-w-0"
    >
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="min-w-0">
          <div className="eyebrow-label">Selected Export</div>
          <h3 className="mt-2 truncate text-sm font-semibold text-foreground">{detail.title}</h3>
          <p className="mt-1 break-words font-mono text-xs text-muted-foreground">{detail.subtitle}</p>
        </div>
        <Badge variant={detail.statusVariant} dot>
          {detail.statusLabel}
        </Badge>
      </div>
      <p className="mt-3 text-sm leading-6 text-muted-foreground">{detail.description}</p>
      <div className="mt-3 grid gap-2 sm:grid-cols-2 xl:grid-cols-1">
        {detail.fields.map((field) => (
          <FieldTile key={field.id} field={field} />
        ))}
      </div>
      <div className="mt-3 rounded-md border border-border/60 bg-background/45 px-3 py-2">
        <div className="eyebrow-label">Next action</div>
        <p className="mt-1 text-xs leading-5 text-muted-foreground">{detail.actionText}</p>
        <Button asChild variant="outline" size="sm" className="mt-3">
          <Link to={detail.actionHref} aria-label={detail.actionAriaLabel}>{detail.actionLabel}</Link>
        </Button>
      </div>
    </aside>
  );
}

function EmptyState({ state }: { state: DataOperationsEmptyState }) {
  return (
    <ConcreteEmptyState
      role="status"
      icon="table"
      title={state.title}
      detail={state.description}
      compact
      className="rounded-sm border border-dashed border-border/80 bg-secondary/20"
    />
  );
}

function FieldTile({ field }: { field: DataOperationsDetailField }) {
  return (
    <div className="rounded-md border border-border/60 bg-background/45 px-3 py-2">
      <div className={cn("text-xs font-semibold text-muted-foreground", usesTrackedCaps(field.label) && "uppercase tracking-wide")}>{field.label}</div>
      <div className="mt-1 min-w-0 break-words text-sm font-medium text-foreground">{field.value}</div>
    </div>
  );
}
