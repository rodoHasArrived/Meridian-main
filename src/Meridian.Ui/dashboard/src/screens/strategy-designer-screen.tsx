import { ChartEvidenceMark, ChartEvidenceView, type ChartEvidence, type ChartInspection, type ChartMarkGeometry } from "@/components/charts/chart-evidence";
import { DesignerReplayPanel } from "./designer-replay-panel";
import { ArrowRightLeft, CircleDot, Database, Eye, FlaskConical, GitBranch, Layers, Network, PlayCircle, Save, Search, ShieldCheck, Sparkles, Workflow } from "lucide-react";
import { StatusBadge } from "@/design-system/status";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { SnapshotMetricTile } from "@/components/meridian/snapshot-metric-tile";
import { EmptyState as ConcreteEmptyState } from "@/components/data/empty-state";
import { GateRail, SeverityBadge } from "@/components/operations";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import { formatTimestamp } from "@/lib/format";
import { cn } from "@/lib/utils";
import { Link, useSearchParams } from "react-router-dom";
import { openStrategy } from "@/features/strategy-workspace/navigation";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { Select } from "@/components/ui/select";
import { evidenceWorkbenchPath } from "@/lib/workspace";
import { requestConfirmation } from "@/lib/request-confirmation";
import { DISCARD_DRAFT_CONFIRMATION, designerHostDefaultPresetLabel, useHostedDesigner, type HostedDesigner } from "@/screens/strategy-designer-hosted";
import { DESIGNER_PROMOTION_NOTICE } from "@/screens/strategy-designer-screen.copy";
import {
  buildDesignerRetainedRunsViewModel,
  useDesignerRetainedRuns,
  type DesignerRetainedRunsViewModel
} from "@/screens/strategy-designer-retained-runs";
import { useEffect, useRef, useState } from "react";
import { presetOptionLabel } from "@/screens/settings-cost-and-fill-presets.form";
import {
  useStrategyDesignerViewModel,
  type ParticipationSliceViewModel,
  type ParticipationViewModel,
  type PayoffChartViewModel,
  type StrategyBuilderCellDetailViewModel,
  type StrategyBuilderCellKind,
  type StrategyBuilderCellViewModel,
  type StrategyBuilderFieldCatalogItem,
  type StrategyBuilderTemplate,
  type StrategyBuilderTransitionViewModel,
  type StrategyBuilderWorkbenchViewModel,
  type StrategyDesignerViewModel,
  type StrategyLegDetailFieldViewModel
} from "@/screens/strategy-designer-screen.view-model";
import { usesTrackedCaps } from "@/design-system/label-case";

const BACKTEST_BLOCKER_ID = "strategy-designer-backtest-blocker";
/** `/strategy/designer?draft=<documentId>` reopens a saved draft; it never runs a backtest. */
export const DESIGNER_DRAFT_QUERY_KEY = "draft";

function cellKindBadgeVariant(kind: StrategyBuilderCellKind): "default" | "outline" | "success" | "warning" | "danger" | "research" {
  switch (kind) {
    case "governance":       return "warning";
    case "code":             return "research";
    case "state":            return "default";
    case "concurrent":       return "success";
    case "universe-builder": return "success";
    case "trade":            return "danger";
    case "options-payoff":   return "warning";
    default:                 return "outline";
  }
}

function CellKindIcon({ kind }: { kind: StrategyBuilderCellKind }) {
  switch (kind) {
    case "state":            return <CircleDot className="h-3 w-3 text-muted-foreground" aria-hidden="true" />;
    case "concurrent":       return <Network className="h-3 w-3 text-muted-foreground" aria-hidden="true" />;
    case "universe-builder": return <Layers className="h-3 w-3 text-muted-foreground" aria-hidden="true" />;
    case "trade":            return <ArrowRightLeft className="h-3 w-3 text-muted-foreground" aria-hidden="true" />;
    default:                 return null;
  }
}

export function StrategyDesignerScreen({ fundAccountId }: { fundAccountId?: string | null } = {}) {
  const vm = useStrategyDesignerViewModel();
  const hosted = useHostedDesigner(vm.workbench.document, vm.applyBuilderDocument, fundAccountId);
  const designDocument = vm.workbench.document;
  const savedDocumentId = designDocument.revision ? designDocument.documentId : null;
  const retainedStrategyId = hosted.drafts.find((draft) => draft.documentId === savedDocumentId)?.retainedStrategyId ?? null;
  const retained = useDesignerRetainedRuns(retainedStrategyId, hosted.run?.runId ?? null, savedDocumentId);
  const [comparisonSelection, setComparisonSelection] = useState<{ documentId: string | null; runIds: string[] }>({ documentId: null, runIds: [] });
  const [showAllRuns, setShowAllRuns] = useState(false);
  // A selection belongs to one design; opening another draft starts empty.
  const selectedRunIds = comparisonSelection.documentId === savedDocumentId ? comparisonSelection.runIds : [];
  const retainedVm = buildDesignerRetainedRunsViewModel(retained.state, {
    latestRunId: hosted.run?.runId ?? null,
    fundAccountId,
    selectedRunIds,
    showAll: showAllRuns
  });
  const toggleComparisonRun = (runId: string) => setComparisonSelection({
    documentId: savedDocumentId,
    runIds: selectedRunIds.includes(runId) ? selectedRunIds.filter((id) => id !== runId) : [...selectedRunIds, runId]
  });
  useDesignerDraftLink(savedDocumentId, hosted.openDraft, hosted.busy !== null);

  return (
    <div className="space-y-6" data-testid="strategy-designer-screen">
      <WorkbenchHero vm={vm.workbench} hosted={hosted} />

      <div
        className="grid gap-4 xl:grid-cols-[280px_minmax(0,1fr)]"
        data-testid="strategy-designer-primary-workbench"
      >
        <FieldCatalogPanel vm={vm.workbench} />
        <CellCanvasPanel vm={vm.workbench} />
        <div className="xl:col-span-2">
          <InspectorPanel vm={vm.workbench} />
        </div>
      </div>

      <DesignerReplayPanel />

      <details open={hosted.supportedTemplate || undefined} className="rounded-lg border border-border/70 bg-secondary/15 px-4 py-3">
        <summary className="cursor-pointer font-semibold text-foreground focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40">
          Templates and backtest proof
        </summary>
        <p className="mt-2 text-sm leading-6 text-muted-foreground">
          Load an approved starting point or inspect validation, trace, and endpoint proof after the active design is ready.
        </p>
        <div className="mt-4 grid gap-4 xl:grid-cols-[minmax(0,0.95fr)_minmax(0,1.05fr)]">
          <TemplateGallery vm={vm.workbench} hosted={hosted} />
          <div className="space-y-4">
            <BacktestProofPanel vm={vm.workbench} hosted={hosted} />
            <RetainedRunsPanel vm={retainedVm} onRefresh={retained.refresh} onToggleRun={toggleComparisonRun}
              onToggleShowAll={() => setShowAllRuns((value) => !value)} />
          </div>
        </div>
      </details>

      <details className="rounded-lg border border-border/70 bg-secondary/15 px-4 py-3">
        <summary className="cursor-pointer font-semibold text-foreground focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40">
          Transition and payoff analysis
        </summary>
        <p className="mt-2 text-sm leading-6 text-muted-foreground">
          Review graph transitions and sampled payoff evidence without crowding the primary cell-authoring canvas.
        </p>
        <div className="mt-4 grid gap-4 xl:grid-cols-[minmax(0,0.9fr)_minmax(0,1.1fr)]">
          <TransitionMap transitions={vm.workbench.transitions} />
          <OptionsPayoffPanel vm={vm} />
        </div>
      </details>
    </div>
  );
}

/**
 * Keeps the open saved draft in the URL so a reload, a bookmark or a link from elsewhere reopens
 * it. Restoring only reads the saved draft; the operator still chooses when to run a backtest.
 */
function useDesignerDraftLink(savedDocumentId: string | null, openDraft: (documentId: string) => boolean | Promise<boolean>, busy: boolean) {
  const [searchParams, setSearchParams] = useSearchParams();
  const requested = searchParams.get(DESIGNER_DRAFT_QUERY_KEY)?.trim() || null;
  const lastRequest = useRef<string | null>(null);
  const opening = useRef<string | null>(null);
  const deciding = useRef(false);
  const [, setDeclined] = useState(0);

  useEffect(() => {
    if (busy || deciding.current) return;
    if (requested !== lastRequest.current) {
      lastRequest.current = requested;
      opening.current = null;
      const opened = requested && requested !== savedDocumentId ? openDraft(requested) : false;
      if (opened) {
        opening.current = requested;
        if (opened !== true) {
          deciding.current = true;
          void opened.then((confirmed) => {
            deciding.current = false;
            if (confirmed) return;
            // Kept the current draft: run this effect again so the URL names it.
            opening.current = null;
            setDeclined((count) => count + 1);
          });
        }
        return;
      }
    }
    // Preserve a failed deep link without navigating away from the open document.
    if (opening.current && !savedDocumentId) return;
    opening.current = null;
    if (requested === savedDocumentId) return;
    lastRequest.current = savedDocumentId;
    setSearchParams((current) => {
      const next = new URLSearchParams(current);
      if (savedDocumentId) next.set(DESIGNER_DRAFT_QUERY_KEY, savedDocumentId);
      else next.delete(DESIGNER_DRAFT_QUERY_KEY);
      return next;
    }, { replace: true });
  }, [busy, openDraft, requested, savedDocumentId, setSearchParams]);
}

function RetainedRunsPanel({ vm, onRefresh, onToggleRun, onToggleShowAll }: {
  vm: DesignerRetainedRunsViewModel;
  onRefresh: () => void;
  onToggleRun: (runId: string) => void;
  onToggleShowAll: () => void;
}) {
  return (
    <Card data-testid="strategy-designer-retained-runs">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-2">
          <div className="min-w-0">
            <CardTitle className="flex items-center gap-2 text-base">
              <Database className="h-4 w-4 text-primary" aria-hidden="true" />
              {vm.heading}
            </CardTitle>
            <CardDescription>{vm.description}</CardDescription>
          </div>
          {vm.canRefresh ? (
            <Button type="button" variant="outline" size="sm" onClick={onRefresh}>Refresh runs</Button>
          ) : null}
        </div>
      </CardHeader>
      <CardContent className="space-y-3">
        {vm.loading ? <p role="status" className="text-sm text-muted-foreground">Loading retained runs</p> : null}
        {vm.alertText ? <p role="alert" className="text-sm text-destructive">{vm.alertText}</p> : null}
        {vm.emptyText ? <p className="text-sm text-muted-foreground">{vm.emptyText}</p> : null}
        {vm.rows.length > 0 ? (
          <ul className="space-y-2" aria-label="Retained runs for this design">
            {vm.rows.map((row) => (
              <li key={row.runId} className={cn("rounded-md border border-border/70 px-3 py-2 text-sm",
                row.selectedForComparison && "border-primary/60 bg-primary/10")}>
                <div className="flex flex-wrap items-center gap-2">
                  {vm.comparison ? (
                    <input type="checkbox" aria-label={row.selectAriaLabel} checked={row.selectedForComparison}
                      disabled={row.selectDisabled} onChange={() => onToggleRun(row.runId)}
                      className="h-4 w-4 rounded border-border bg-background text-primary focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40" />
                  ) : null}
                  <span className="font-medium text-foreground">{row.startedText}</span>
                  <Badge variant={row.statusTone === "default" ? "outline" : row.statusTone}>{row.statusText}</Badge>
                  {row.isLatest ? <Badge variant="outline">This session</Badge> : null}
                  {row.simulated ? <Badge variant="warning">Simulated</Badge> : null}
                  {row.otherAccount ? <Badge variant="warning">Other execution account</Badge> : null}
                </div>
                <dl className="mt-2 grid gap-x-4 gap-y-1 text-xs sm:grid-cols-4">
                  <div><dt className="text-muted-foreground">Total return</dt><dd className="tabular-nums">{row.totalReturnText}</dd></div>
                  <div><dt className="text-muted-foreground">Net P&amp;L</dt><dd className="tabular-nums">{row.netPnlText}</dd></div>
                  <div><dt className="text-muted-foreground">Fills</dt><dd className="tabular-nums">{row.fillCountText}</dd></div>
                  <div>
                    <dt className="text-muted-foreground">Strategy version</dt>
                    <dd className="break-all font-mono" title={row.versionTitle ?? undefined}>{row.versionText}</dd>
                  </div>
                </dl>
                <Link className="mt-2 inline-block text-xs text-primary underline" to={row.evidenceHref}
                  aria-label={`Open run evidence for the run started ${row.startedText}`}>
                  Open run evidence
                </Link>
              </li>
            ))}
          </ul>
        ) : null}
        {vm.overflowText || vm.showAllLabel ? (
          <div className="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
            {vm.overflowText ? <span>{vm.overflowText}</span> : null}
            {vm.showAllLabel ? (
              <Button type="button" variant="outline" size="sm" onClick={onToggleShowAll}>{vm.showAllLabel}</Button>
            ) : null}
          </div>
        ) : null}
        {vm.comparison ? (
          <div className="flex flex-wrap items-center justify-between gap-2 rounded-md border border-border/70 bg-secondary/15 px-3 py-2"
            role="group" aria-label="Compare retained runs">
            <p className="text-xs text-muted-foreground" aria-live="polite">{vm.comparison.summary}</p>
            {vm.comparison.href ? (
              <Button asChild size="sm" variant="secondary">
                <Link to={vm.comparison.href}>Compare {vm.comparison.selectedCount} runs</Link>
              </Button>
            ) : (
              <Button type="button" size="sm" variant="secondary" disabled>Compare runs</Button>
            )}
          </div>
        ) : null}
      </CardContent>
    </Card>
  );
}

function WorkbenchHero({ vm, hosted }: { vm: StrategyBuilderWorkbenchViewModel; hosted: HostedDesigner }) {
  return (
    <section className="space-y-4" aria-labelledby="strategy-builder-title">
      <div className="flex flex-col gap-3 lg:flex-row lg:items-start lg:justify-between">
        <div className="min-w-0">
          <div className="eyebrow-label">Strategy workspace</div>
          <h2 id="strategy-builder-title" className="flex items-center gap-2 text-2xl font-semibold tracking-normal text-foreground">
            <Workflow className="h-6 w-6 text-primary" aria-hidden="true" />
            Strategy Builder Workbench
          </h2>
          <p className="mt-2 max-w-3xl text-sm leading-6 text-muted-foreground">
            {vm.document.name} · {vm.document.datasetReference} · {vm.document.universe.join(", ")}
          </p>
        </div>
        <div className="flex flex-col items-start gap-2">
          <div className="flex flex-wrap items-end gap-2">
            <Button asChild size="sm" variant="outline">
              <Link to={vm.document.revision ? openStrategy({ source: "designer", strategyId: vm.document.documentId, revision: vm.document.revision })
                : routes.strategyLibrary}>{vm.document.revision ? "Open saved design" : "Strategy library"}</Link>
            </Button>
            <Button type="button" variant="outline" aria-label="Save strategy design draft"
              disabled={hosted.busy !== null} onClick={hosted.save}>
              <Save className="h-4 w-4" aria-hidden="true" />
              <span className="ml-1.5">{hosted.busy === "saving" ? "Saving" : "Save draft"}</span>
            </Button>
            <Button type="button" variant="secondary" aria-describedby={BACKTEST_BLOCKER_ID}
              disabled={hosted.busy !== null || hosted.blocker !== null} onClick={hosted.runBacktest}>
              <PlayCircle className="h-4 w-4" aria-hidden="true" />
              <span className="ml-1.5">{hosted.busy === "running" ? "Running backtest" : "Run backtest proof"}</span>
            </Button>
          </div>
          {hosted.drafts.length > 0 ? (
            <div className="flex flex-wrap items-end gap-2">
              <label className="grid gap-1 text-sm">
                Open saved draft
                <Select value={vm.document.revision ? vm.document.documentId : ""}
                  onChange={event => hosted.openDraft(event.target.value)} disabled={hosted.busy !== null}>
                  <option value="">Choose a draft</option>
                  {hosted.drafts.map(draft => (
                    <option key={draft.documentId} value={draft.documentId}>{draft.name} · {draft.updatedAt.slice(0, 10)}</option>
                  ))}
                </Select>
              </label>
              {vm.document.revision ? (
                <Button type="button" variant="outline" disabled={hosted.busy !== null}
                  onClick={() => hosted.openDraft(vm.document.documentId)}>Reload saved draft</Button>
              ) : null}
            </div>
          ) : null}
          {hosted.blocker ? <p id={BACKTEST_BLOCKER_ID} className="text-xs text-muted-foreground">{hosted.blocker}</p> : null}
          {hosted.message ? <p role="status" className="text-xs">{hosted.message}</p> : null}
          {hosted.error ? <p role="alert" className="text-xs text-destructive">{hosted.error}</p> : null}
        </div>
      </div>
      <div className="grid gap-3 sm:grid-cols-2 xl:grid-cols-4">
        {vm.metrics.map((metric) => (
          <SnapshotMetricTile
            key={metric.id}
            id={metric.id}
            label={metric.label}
            value={metric.value}
            delta={metric.detail}
            tone={metric.tone}
          />
        ))}
      </div>
      <div className="sr-only" aria-live="polite">
        {vm.liveRegionMessage}
      </div>
    </section>
  );
}

function FieldCatalogPanel({ vm }: { vm: StrategyBuilderWorkbenchViewModel }) {
  return (
    <Card data-testid="strategy-builder-field-catalog">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <Database className="h-4 w-4 text-primary" aria-hidden="true" />
          Field catalog
        </CardTitle>
        <CardDescription>AMX-style vocabulary mapped to Meridian canonical data.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-3">
        <label className="relative block" htmlFor={vm.fieldSearchState.inputId}>
          <span className="sr-only">{vm.fieldSearchState.label}</span>
          <Search className="pointer-events-none absolute left-3 top-2.5 h-4 w-4 text-muted-foreground" aria-hidden="true" />
          <Input
            id={vm.fieldSearchState.inputId}
            value={vm.fieldSearch}
            onChange={(event) => vm.setFieldSearch(event.target.value)}
            className="pl-9"
            placeholder={vm.fieldSearchState.placeholder}
            aria-label={vm.fieldSearchState.ariaLabel}
            aria-describedby={vm.fieldSearchState.describedBy}
          />
        </label>
        <p id={vm.fieldSearchState.helperId} className="text-xs leading-5 text-muted-foreground">
          {vm.fieldSearchState.helperText}
        </p>
        <p
          id="strategy-builder-field-catalog-search-status"
          role="status"
          aria-live="polite"
          className="text-xs leading-5 text-muted-foreground"
        >
          {vm.fieldSearchState.resultCountText}
        </p>
        <div className="space-y-2" role="list" aria-label={vm.fieldSearchState.resultsLabel}>
          {vm.filteredFields.length > 0 ? vm.filteredFields.map((field) => (
            <FieldCatalogItem key={field.fieldId} field={field} />
          )) : (
            <FieldCatalogEmptyState state={vm.fieldSearchState.emptyState} />
          )}
        </div>
      </CardContent>
    </Card>
  );
}

function FieldCatalogEmptyState({ state }: { state: StrategyBuilderWorkbenchViewModel["fieldSearchState"]["emptyState"] }) {
  if (!state) return null;

  return (
    <ConcreteEmptyState
      role="status"
      ariaLabel={state.ariaLabel}
      icon="search"
      title={state.title}
      detail={state.description}
      compact
      className="rounded-sm border border-dashed border-border/80 bg-secondary/20"
    />
  );
}

function FieldCatalogItem({ field }: { field: StrategyBuilderFieldCatalogItem }) {
  return (
    <div
      role="listitem"
      className={cn(
        "rounded-md border border-border/70 bg-secondary/20 px-3 py-2",
        !field.isEnabled && "border-warning/50 bg-warning/10"
      )}
    >
      <div className="flex items-start gap-2">
        <div className="min-w-0 flex-1">
          <div className="flex flex-wrap items-center gap-2">
            <span className="break-words font-mono text-xs font-semibold text-foreground">{field.fieldId}</span>
            <Badge variant={field.isEnabled ? "success" : "warning"} dot>
              {field.isEnabled ? "Mapped" : "Disabled"}
            </Badge>
          </div>
          <p className="mt-1 text-xs font-medium text-foreground">{field.label}</p>
          <p className="mt-1 text-xs leading-5 text-muted-foreground">{field.source}</p>
          {!field.isEnabled && field.disabledReason ? (
            <p className="mt-1 text-xs leading-5 text-warning" data-testid={`field-disabled-${field.fieldId}`}>
              {field.disabledReason}
            </p>
          ) : null}
        </div>
      </div>
    </div>
  );
}

function CellCanvasPanel({ vm }: { vm: StrategyBuilderWorkbenchViewModel }) {
  const columns: DenseDataTableColumn<StrategyBuilderCellViewModel>[] = [
    {
      id: "cell",
      label: "Cell",
      render: (row) => (
        <div className="min-w-0">
          <div className="font-medium text-foreground">{row.label}</div>
          <div className="mt-1 flex items-center gap-1.5">
            <CellKindIcon kind={row.kind} />
            <Badge variant={cellKindBadgeVariant(row.kind)}>{row.kind}</Badge>
            <span className="font-mono text-xs text-muted-foreground">{row.cellId}</span>
          </div>
        </div>
      )
    },
    {
      id: "purpose",
      label: "Purpose",
      render: (row) => <Badge variant="outline">{row.purpose}</Badge>
    },
    {
      id: "fields",
      label: "Fields",
      render: (row) => (
        <div className="flex flex-wrap gap-1">
          {row.fieldChips.map((field) => (
            <div key={field.fieldId} className="flex flex-col gap-1">
              <Badge variant={field.isEnabled ? "outline" : "warning"}>
                {field.fieldId}
              </Badge>
              {field.disabledReason ? (
                <span className="text-xs leading-4 text-warning">{field.disabledReason}</span>
              ) : null}
            </div>
          ))}
        </div>
      )
    },
    {
      id: "status",
      label: "Status",
      render: (row) => <SeverityBadge status={row.status} label={row.statusLabel} />
    }
  ];

  return (
    <Card data-testid="strategy-builder-canvas">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <FlaskConical className="h-4 w-4 text-primary" aria-hidden="true" />
          Cell canvas
        </CardTitle>
        <CardDescription>{vm.validationSummary}</CardDescription>
      </CardHeader>
      <CardContent>
        <DenseDataTable
          rows={vm.cells}
          columns={columns}
          getRowId={(row) => row.cellId}
          getRowSelectAriaLabel={(row) => row.selectButtonAriaLabel}
          getRowAriaControls={(row) => row.detailPanelId}
          getRowAriaExpanded={(row) => row.isSelected}
          onRowSelect={(row) => vm.selectCell(row.cellId)}
          selectedRowId={vm.selectedCellId}
          emptyText="No cells are in the current strategy design."
          ariaLabel="Strategy Builder cells"
          caption="Strategy Builder cells"
        />
      </CardContent>
    </Card>
  );
}

function InspectorPanel({ vm }: { vm: StrategyBuilderWorkbenchViewModel }) {
  return (
    <Card data-testid="strategy-builder-inspector">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <ShieldCheck className="h-4 w-4 text-primary" aria-hidden="true" />
          Inspector
        </CardTitle>
        <CardDescription>{vm.selectedCellDetail?.title ?? "No cell selected"}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <CellDetail detail={vm.selectedCellDetail} />
        <div>
          <h3 className="text-xs font-semibold uppercase tracking-[0.14em] text-muted-foreground">Validation</h3>
          <div className="mt-2 space-y-2" role="list" aria-label="Strategy Builder validation messages">
            {vm.validationMessages.length === 0 ? (
              <p className="text-sm text-success">Ready for preview and backtest.</p>
            ) : (
              vm.validationMessages.map((message) => (
                <div key={`${message.code}-${message.targetId}`} role="listitem" className="rounded-md border border-border/70 px-3 py-2">
                  <div className="flex items-center gap-2">
                    <SeverityBadge status={message.severity} label={message.severity} />
                    <span className="font-mono text-xs text-muted-foreground">{message.code}</span>
                  </div>
                  <p className="mt-1 text-xs leading-5 text-muted-foreground">{message.message}</p>
                </div>
              ))
            )}
          </div>
        </div>
      </CardContent>
    </Card>
  );
}

function CellDetail({ detail }: { detail: StrategyBuilderCellDetailViewModel | null }) {
  if (!detail) {
    return <p className="text-sm text-muted-foreground">No selected cell.</p>;
  }

  return (
    <section
      id={detail.id}
      className="row-detail-panel"
      role="region"
      aria-label={detail.ariaLabel}
      data-testid="strategy-builder-selected-cell-detail"
    >
      <div className="head">
        <span>{detail.eyebrow}</span>
      </div>
      <div className="body space-y-3">
        <div>
          <h3 className="break-words text-sm font-semibold text-foreground">{detail.title}</h3>
          <p className="mt-1 text-xs leading-5 text-muted-foreground">{detail.description}</p>
        </div>
        <pre className="max-h-28 overflow-auto rounded-md border border-border/70 bg-secondary/25 p-2 text-xs text-muted-foreground">
          {detail.source}
        </pre>
        <dl className="grid gap-2">
          {detail.fields.map((field) => (
            <StrategyDetailField key={field.id} field={field} />
          ))}
        </dl>
      </div>
    </section>
  );
}

function StrategyDetailField({ field }: { field: StrategyLegDetailFieldViewModel }) {
  return (
    <div className="rounded-sm border border-border/60 bg-background/30 px-2.5 py-2">
      <dt className={cn("text-xs text-muted-foreground", usesTrackedCaps(field.label) && "type-label--caps")}>{field.label}</dt>
      <dd className="mt-1 break-words font-mono text-xs text-foreground">{field.value}</dd>
    </div>
  );
}

function TemplateGallery({ vm, hosted }: { vm: StrategyBuilderWorkbenchViewModel; hosted: HostedDesigner }) {
  return (
    <Card data-testid="strategy-builder-template-gallery">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <Sparkles className="h-4 w-4 text-primary" aria-hidden="true" />
          Template gallery
        </CardTitle>
        <CardDescription>Prototype concepts rebuilt as Meridian design templates.</CardDescription>
      </CardHeader>
      <CardContent className="grid grid-cols-[repeat(auto-fit,minmax(min(100%,12rem),1fr))] gap-3">
        {hosted.template ? (
          <div className="space-y-2 rounded-md border border-border/70 p-3">
            <h3 className="text-sm font-semibold">Equity price filter</h3>
            <p className="text-xs text-muted-foreground">Closed expression for a single equity and fixed-share long sizing.</p>
            <Button type="button" variant="outline" className="h-auto whitespace-normal text-left"
              disabled={hosted.busy !== null} onClick={hosted.newEquityDraft}>
              New equity price filter draft
            </Button>
          </div>
        ) : null}
        {hosted.rotation && (
          <div className="space-y-2 rounded-md border border-border/70 p-3">
            <h3 className="text-sm font-semibold">{hosted.rotation.name}</h3>
            <p className="text-xs text-muted-foreground">{hosted.rotation.description}</p>
            <Button type="button" variant="outline" disabled={hosted.busy !== null} onClick={hosted.newRotationDraft}>
              New trend rotation draft
            </Button>
          </div>
        )}
        {vm.templates.map((template) => (
          <TemplateCard key={template.templateId} template={template} disabled={hosted.busy !== null}
            onLoad={templateId => {
              if (!vm.document.dirty) vm.loadTemplate(templateId);
              else void requestConfirmation(DISCARD_DRAFT_CONFIRMATION).then(confirmed => { if (confirmed) vm.loadTemplate(templateId); });
            }} />
        ))}
      </CardContent>
    </Card>
  );
}

function TemplateCard({ template, disabled, onLoad }: {
  template: StrategyBuilderTemplate;
  disabled: boolean;
  onLoad: (templateId: string) => void;
}) {
  return (
    <article className="rounded-md border border-border/70 bg-secondary/20 p-3">
      <div className="flex items-start justify-between gap-2">
        <div className="min-w-0">
          <h3 className="break-words text-sm font-semibold text-foreground">{template.name}</h3>
          <p className="mt-1 text-xs text-muted-foreground">{template.category}</p>
        </div>
        <Button
          type="button"
          variant="outline"
          size="sm"
          disabled={disabled}
          onClick={() => onLoad(template.templateId)}
          aria-label={template.loadCommand.ariaLabel}
        >
          {template.loadCommand.label}
        </Button>
      </div>
      <p className="mt-2 text-xs leading-5 text-muted-foreground">{template.description}</p>
      <div className="mt-3 flex flex-wrap gap-1">
        {template.tags.map((tag) => (
          <Badge key={tag} variant="outline">
            {tag}
          </Badge>
        ))}
      </div>
    </article>
  );
}

function BacktestProofPanel({ vm, hosted }: { vm: StrategyBuilderWorkbenchViewModel; hosted: HostedDesigner }) {
  const run = hosted.run?.strategyId === vm.document.documentId ? hosted.run : null;
  const trace = hosted.supportedTemplate ? vm.trace.filter(step => step.stepId !== "quant-script") : vm.trace;
  return (
    <Card data-testid="strategy-builder-backtest-proof">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <PlayCircle className="h-4 w-4 text-primary" aria-hidden="true" />
          Backtest proof
        </CardTitle>
        <CardDescription>{run ? "Retained native replay" : hosted.blocker ?? "Ready to run"}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <Callout tone="info" title="Runs made here cannot be promoted to paper today">{DESIGNER_PROMOTION_NOTICE}</Callout>
        {hosted.supportedTemplate ? (
          <fieldset disabled={hosted.busy !== null} className="grid gap-3 sm:grid-cols-2">
            {hosted.rules ? <RulesFields vm={vm} hosted={hosted} /> : (
              <>
                <label className="grid gap-1 text-sm">
                  Equity ticker
                  <Input value={vm.document.universe[0] ?? ""} onChange={event => hosted.edit("symbol", event.target.value)} />
                </label>
                <label className="grid gap-1 text-sm">
                  Entry expression
                  <Input value={hosted.priceFilter?.source ?? ""} onChange={event => hosted.edit("condition", event.target.value)} />
                </label>
                <label className="grid gap-1 text-sm">
                  Share quantity
                  <Input inputMode="numeric" value={hosted.fixedShares?.parameters?.sizingValue ?? ""}
                    onChange={event => hosted.edit("shares", event.target.value)} />
                </label>
              </>
            )}
            <div className="grid content-start gap-1 text-sm">
              Execution account
              <span className="break-all text-xs text-muted-foreground">{hosted.account ?? "Choose a workspace account"}</span>
            </div>
            <label className="grid gap-1 text-sm">
              From date
              <Input type="date" value={hosted.from} onChange={event => hosted.setFrom(event.target.value)} />
            </label>
            <label className="grid gap-1 text-sm">
              To date
              <Input type="date" value={hosted.to} onChange={event => hosted.setTo(event.target.value)} />
            </label>
            <label className="grid gap-1 text-sm sm:col-span-2">
              Cost and fill preset
              <Select value={hosted.costPresetId} onChange={event => hosted.setCostPresetId(event.target.value)}>
                <option value="">{designerHostDefaultPresetLabel(hosted.costPresets)}</option>
                {hosted.costPresets?.presets.map(preset => (
                  <option key={preset.presetId} value={preset.presetId}>{presetOptionLabel(preset)}</option>
                ))}
              </Select>
              <span className="text-xs text-muted-foreground">The run records the preset version it used.</span>
            </label>
            <label className="grid gap-1 text-sm sm:col-span-2">
              Acceptance criterion
              <Input value={hosted.criteria} onChange={event => hosted.setCriteria(event.target.value)} />
            </label>
            <label className="grid gap-1 text-sm sm:col-span-2">
              Evidence Vault reference
              <Input list="designer-vault-manifests" value={hosted.vaultReference}
                onChange={event => hosted.setVaultReference(event.target.value)} />
              <datalist id="designer-vault-manifests">
                {Array.from(new Map(hosted.evidence.map(item => [item.vaultId, item])).values()).map(item => (
                  <option key={item.vaultId} value={"evidence://evidence-vault/" + item.vaultId}>
                    {item.document.fileName}
                  </option>
                ))}
              </datalist>
            </label>
          </fieldset>
        ) : null}
        {run?.runId ? (
          <section aria-label="Retained Designer run" className="space-y-2 rounded-md border border-border/70 p-3">
            {run.dataProvenanceToken === "simulated" ? <Badge variant="warning">Simulated</Badge> : null}
            <dl className="grid gap-2 text-sm">
              <div><dt>Strategy version</dt><dd className="break-all font-mono text-xs">{run.strategyVersionSha256 ?? "Version unrecorded"}</dd></div>
              <div><dt>Replay snapshot</dt><dd className="break-all font-mono text-xs">{run.dataSnapshotSha256}</dd></div>
              {Object.entries(run.metrics).map(([label, value]) => (
                <div key={label}><dt>{label}</dt><dd className="tabular-nums">{value}</dd></div>
              ))}
            </dl>
            {hosted.rules && (
              <details>
                <summary className="cursor-pointer">Recent order submissions and executable JSON</summary>
                {run.trace.filter(row => row.status === "submitted").map(row => (
                  <p key={row.stepId}>
                    {row.occurredAt && Number.isFinite(Date.parse(row.occurredAt))
                      ? <time dateTime={row.occurredAt}>{formatTimestamp(row.occurredAt, { precision: "millisecond" })}</time>
                      : "Submission time unavailable"} · {row.label} · {row.detail}
                  </p>
                ))}
                <pre className="max-h-64 overflow-auto whitespace-pre-wrap break-all text-xs">{run.compiled.source}</pre>
              </details>
            )}
            <Link className="text-sm text-primary underline" to={evidenceWorkbenchPath("strategy-run", run.runId)}>
              Open run evidence
            </Link>
          </section>
        ) : null}
        {trace.length > 0 ? (
          <div className="rounded-md border border-border/70 bg-secondary/15 px-3 py-3">
            <div className="eyebrow-label mb-3">Review gates</div>
            <GateRail
              gates={trace.map((step) => ({
                key: step.stepId,
                label: step.label,
                status: step.status
              }))}
            />
          </div>
        ) : null}
        <div className="grid gap-3 sm:grid-cols-2">
          <div className="rounded-md border border-border/70 p-3">
            <div className="text-xs uppercase tracking-[0.14em] text-muted-foreground">Dataset fingerprint</div>
            <div className="mt-1 break-words font-mono text-xs text-foreground">{vm.backtest.datasetFingerprint}</div>
          </div>
          <div className="rounded-md border border-border/70 p-3">
            <div className="text-xs uppercase tracking-[0.14em] text-muted-foreground">Execution mode</div>
            <div className="mt-1 text-sm font-medium text-foreground">{hosted.supportedTemplate ? "Closed-expression replay" : "Preview"}</div>
          </div>
        </div>
        <div className="flex flex-wrap gap-2">
          {vm.backtest.routeActions.map((action) => action.isBrowserNavigable ? (
            <a
              key={action.id}
              href={action.href}
              aria-label={action.ariaLabel}
              className="inline-flex items-center gap-1 rounded-md border border-border/70 px-2.5 py-1.5 text-xs text-muted-foreground hover:text-foreground focus:outline-hidden focus:ring-2 focus:ring-primary/40"
            >
              <Eye className="h-3.5 w-3.5" aria-hidden="true" />
              <span>{action.method}</span>
              <span>{action.label}</span>
              <StatusBadge status="info" dot={false} label={action.interactionLabel} />
            </a>
          ) : (
            <div
              key={action.id}
              role="group"
              aria-label={action.ariaLabel}
              className="inline-flex items-center gap-1 rounded-md border border-border/70 bg-secondary/20 px-2.5 py-1.5 text-xs text-muted-foreground"
            >
              <Eye className="h-3.5 w-3.5" aria-hidden="true" />
              <span>{action.method}</span>
              <span>{action.label}</span>
              <StatusBadge status="info" dot={false} label={action.interactionLabel} />
            </div>
          ))}
        </div>
        <div className="space-y-2" role="list" aria-label="Strategy Builder run trace">
          {trace.map((step) => (
            <div
              key={step.stepId}
              role="listitem"
              className={cn(
                "rounded-md border border-border/70 px-3 py-2",
                step.isSelectedCell && "border-primary/60 bg-primary/10"
              )}
            >
              <div className="flex items-center gap-2">
                <SeverityBadge status={step.status} label={step.status} />
                <span className="text-sm font-medium text-foreground">{step.label}</span>
              </div>
              <p className="mt-1 text-xs leading-5 text-muted-foreground">{step.detail}</p>
            </div>
          ))}
        </div>
      </CardContent>
    </Card>
  );
}

function TransitionMap({ transitions }: { transitions: StrategyBuilderTransitionViewModel[] }) {
  return (
    <Card data-testid="strategy-builder-transition-map">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <GitBranch className="h-4 w-4 text-primary" aria-hidden="true" />
          Transition map
        </CardTitle>
        <CardDescription>{transitions.length} transition{transitions.length === 1 ? "" : "s"}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-2">
        {transitions.map((transition) => (
          <div key={transition.transitionId} className="rounded-md border border-border/70 px-3 py-2">
            <div className="flex flex-wrap items-center gap-2">
              <SeverityBadge status={transition.status} label={transition.statusLabel} />
              <span className="break-words text-sm font-medium text-foreground">{transition.label}</span>
            </div>
            <p className="mt-1 text-xs leading-5 text-muted-foreground">{transition.detail}</p>
          </div>
        ))}
      </CardContent>
    </Card>
  );
}

const payoffInputsId = "strategy-payoff-leg-inputs";

function OptionsPayoffPanel({ vm }: { vm: StrategyDesignerViewModel }) {
  return (
    <Card data-testid="strategy-designer-options-payoff-panel">
      <CardHeader>
        <CardTitle className="text-base">Options payoff template</CardTitle>
        <CardDescription>{vm.payoff.caption}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <div className="flex flex-wrap items-center gap-2">
          <Button type="button" variant="outline" onClick={vm.loadSample} aria-label={vm.loadSampleCommand.ariaLabel}>
            <Sparkles className="h-4 w-4" aria-hidden="true" />
            <span className="ml-1.5">{vm.loadSampleCommand.label}</span>
          </Button>
          <Button
            type="button"
            variant={vm.clearCanvasCommand.confirmationPending ? "secondary" : "outline"}
            onClick={vm.clearCanvas}
            disabled={vm.clearCanvasCommand.disabled}
            disabledReason={vm.clearCanvasCommand.disabledReason}
            aria-label={vm.clearCanvasCommand.ariaLabel}
          >
            {vm.clearCanvasCommand.label}
          </Button>
          <div className="ml-auto grid min-w-[11rem] gap-1">
            <label
              htmlFor={vm.spotPriceField.id}
              className={cn("text-xs text-muted-foreground", usesTrackedCaps(vm.spotPriceField.label) && "type-label--caps")}
            >
              {vm.spotPriceField.label}
            </label>
            <Input
              id={vm.spotPriceField.id}
              type="number"
              step={vm.spotPriceField.step}
              min={vm.spotPriceField.min}
              inputMode={vm.spotPriceField.inputMode}
              value={vm.spotPriceField.value}
              error={vm.spotPriceField.invalid}
              onChange={(event) => vm.updateSpotPriceDraft(event.target.value)}
              onBlur={(event) => vm.commitSpotPriceDraft(event.target.value)}
              className="w-full"
              aria-label={vm.spotPriceField.ariaLabel}
              aria-describedby={vm.spotPriceField.describedBy}
              aria-errormessage={vm.spotPriceField.feedbackMessage ? vm.spotPriceField.feedbackId : undefined}
            />
            <p id={vm.spotPriceField.helperId} className="text-xs normal-case leading-5 tracking-normal text-muted-foreground">
              {vm.spotPriceField.helperText}
            </p>
            {vm.spotPriceField.feedbackMessage ? (
              <p
                id={vm.spotPriceField.feedbackId}
                role="status"
                className="text-xs normal-case leading-5 tracking-normal text-warning"
              >
                {vm.spotPriceField.feedbackMessage}
              </p>
            ) : null}
          </div>
        </div>
        <div className="grid gap-4 lg:grid-cols-2">
          <PayoffCard payoff={vm.payoff} legCount={vm.legs.length} spotInputId={vm.spotPriceField.id} />
          <ParticipationCard participation={vm.participation} />
        </div>
      </CardContent>
    </Card>
  );
}

function PayoffCard({ payoff, legCount, spotInputId }: { payoff: PayoffChartViewModel; legCount: number; spotInputId: string }) {
  const proof = { href: `#${payoffInputsId}`, label: "Open payoff leg inputs" };
  const observations: ChartEvidence[] = payoff.points.map(({ price, pnl }, index) => ({
    id: `payoff-${index}`, label: `Expiration scenario ${index + 1}`,
    asOf: "Hypothetical expiration · date unspecified",
    values: [
      { series: "Underlying price", value: price, unit: "Model currency per unit", basis: "Sampled underlying price at expiration." },
      { series: "Portfolio payoff", value: pnl, unit: "Model currency units", basis: "Sum of signed leg payoffs. Options use intrinsic value less premium, multiplied by quantity. Stock uses price less entry, multiplied by quantity." }
    ],
    proof
  }));
  const references: { geometry: ChartMarkGeometry; evidence: ChartEvidence }[] = [];
  if (payoff.spotLineX !== null) {
    references.push({
      geometry: { x: payoff.spotLineX - 4, y: payoff.paddingTop, width: 8, height: payoff.height - payoff.paddingTop - payoff.paddingBottom },
      evidence: {
        id: "spot-marker", label: "Spot input marker", asOf: "Current draft",
        values: [{ series: "Reference spot", value: payoff.spotPrice, unit: "Model currency per unit", basis: "Operator-entered spot used to frame the scenario range." }],
        proof: { href: `#${spotInputId}`, label: "Open spot input" }
      }
    });
  }
  if (payoff.zeroLineY !== null) {
    references.push({
      geometry: { x: payoff.paddingLeft, y: payoff.zeroLineY - 4, width: payoff.width - payoff.paddingLeft - payoff.paddingRight, height: 8 },
      evidence: {
        id: "zero-marker", label: "Zero payoff reference", asOf: "Fixed reference",
        values: [{ series: "Portfolio payoff", value: 0, unit: "Model currency units", basis: "Zero net P&L reference." }],
        proof
      }
    });
  }
  return (
    <div data-testid="strategy-designer-payoff">
      {payoff.isEmpty ? (
        <div className="flex h-[220px] items-center justify-center rounded-md border border-dashed border-border/70 text-sm text-muted-foreground">
          Add a leg to render the payoff curve.
        </div>
      ) : (
        <ChartEvidenceView label="Strategy payoff" evidence={[...observations, ...references.map(({ evidence }) => evidence)]}>
          {(inspection) => (
            <svg viewBox={`0 0 ${payoff.width} ${payoff.height}`} role="group" aria-label={payoff.ariaLabel} aria-describedby={inspection.hintId} className="w-full max-w-full">
              <rect
                x={payoff.paddingLeft}
                y={payoff.paddingTop}
                width={payoff.width - payoff.paddingLeft - payoff.paddingRight}
                height={payoff.height - payoff.paddingTop - payoff.paddingBottom}
                fill="transparent"
                stroke="hsl(var(--border))"
                strokeOpacity={0.4}
              />
              {payoff.zeroLineY !== null && (
                <line
                  x1={payoff.paddingLeft}
                  x2={payoff.width - payoff.paddingRight}
                  y1={payoff.zeroLineY}
                  y2={payoff.zeroLineY}
                  stroke="hsl(var(--muted-foreground))"
                  strokeDasharray="4 4"
                  strokeOpacity={0.6}
                />
              )}
              {payoff.spotLineX !== null && (
                <line
                  x1={payoff.spotLineX}
                  x2={payoff.spotLineX}
                  y1={payoff.paddingTop}
                  y2={payoff.height - payoff.paddingBottom}
                  stroke="hsl(var(--primary))"
                  strokeDasharray="2 4"
                  strokeOpacity={0.6}
                />
              )}
              <polyline
                points={payoff.points.map((p) => `${p.x},${p.y}`).join(" ")}
                fill="none"
                stroke="hsl(var(--primary))"
                strokeWidth={1.75}
                strokeLinecap="round"
                strokeLinejoin="round"
                data-testid="strategy-designer-payoff-polyline"
              />
              {references.map(({ geometry, evidence }, index) => (
                <ChartEvidenceMark key={evidence.id} inspection={inspection} index={payoff.points.length + index} geometry={geometry} />
              ))}
              {payoff.points.map((point, index) => (
                <ChartEvidenceMark key={observations[index].id} inspection={inspection} index={index} geometry={point} />
              ))}
            </svg>
          )}
        </ChartEvidenceView>
      )}
      <p className="mt-2 text-xs text-muted-foreground" data-testid="strategy-designer-payoff-legcount">
        Sampled across {legCount} leg{legCount === 1 ? "" : "s"}.
      </p>
    </div>
  );
}

function ParticipationCard({ participation }: { participation: ParticipationViewModel }) {
  return (
    <div data-testid="strategy-designer-participation">
      {participation.isEmpty ? (
        <div className="flex h-[180px] items-center justify-center rounded-md border border-dashed border-border/70 text-sm text-muted-foreground">
          Awaiting first leg.
        </div>
      ) : (
        <ChartEvidenceView label="Strategy leg participation" evidence={participation.slices.map((slice) => ({
          id: slice.legId, label: slice.label, asOf: "Current draft",
          values: [{
            series: "Share of gross notional", value: slice.share * 100, unit: "%",
            basis: `Absolute leg quantity × ${slice.instrument === "Stock" ? "draft spot" : "strike"}, divided by total gross notional × 100.`
          }],
          proof: { href: `#${payoffInputsId}-${slice.legId}`, label: "Open leg inputs" }
        }))}>
          {(inspection) => (
            <ul id={payoffInputsId} tabIndex={-1} aria-label="Payoff leg inputs" aria-describedby={inspection.hintId} className="space-y-2" data-testid="strategy-designer-participation-list">
              {participation.slices.map((slice, index) => (
                <ParticipationRow key={slice.legId} slice={slice} markProps={inspection.markProps(index)} />
              ))}
            </ul>
          )}
        </ChartEvidenceView>
      )}
    </div>
  );
}

function ParticipationRow({ slice, markProps }: { slice: ParticipationSliceViewModel; markProps: ReturnType<ChartInspection["markProps"]> }) {
  return (
    <li className="space-y-1">
      <div className="flex items-center justify-between gap-2 text-sm">
        <div className="flex items-center gap-2">
          <Badge variant={slice.tone === "long" ? "success" : "warning"} dot>
            {slice.direction}
          </Badge>
          <span className="font-medium text-foreground">{slice.label}</span>
        </div>
        <span className="font-mono text-xs text-muted-foreground">{slice.sharePercent}</span>
      </div>
      <button type="button" className="decision-chart-bar block h-3 w-full overflow-hidden rounded-full bg-secondary/40 aria-current:ring-1 aria-current:ring-primary" {...markProps}>
        <span
          className={cn("block h-full rounded-full", slice.tone === "long" ? "bg-success" : "bg-warning")}
          style={{ width: slice.barWidth }}
          data-testid={`participation-bar-${slice.legId}`}
        />
      </button>
      <div id={`${payoffInputsId}-${slice.legId}`} tabIndex={-1} className="text-xs text-muted-foreground">{slice.detail}</div>
    </li>
  );
}

function RulesFields({ vm, hosted }: { vm: StrategyBuilderWorkbenchViewModel; hosted: HostedDesigner }) {
  const document = vm.document;
  function change(id: string, value: string, parameter?: string) {
    hosted.editRules({ cells: document.cells.map(cell => {
      if (cell.cellId !== id) return cell;
      if (parameter) return { ...cell, parameters: { ...cell.parameters, [parameter]: value } };
      return { ...cell, source: value, fieldRefs: [] };
    }) });
  }

  return (
    <>
      <p className="text-xs text-muted-foreground sm:col-span-2">
        Historical replay only. Use active USD equities and a next-bar preset. Include five completed sessions for the trend average.
      </p>
      <label className="grid gap-1 text-sm">Strategy name
        <Input value={document.name} onChange={e => hosted.editRules({ name: e.target.value })} />
      </label>
      <label className="grid gap-1 text-sm">Equity tickers in tie-break order
        <Input value={document.universe.join(",")} onChange={e => hosted.editRules({ universe: e.target.value.split(",") })} />
      </label>
      {document.cells.map(cell => (
        <fieldset className="grid gap-2 sm:col-span-2" key={cell.cellId}>
          <legend className="text-sm font-medium">{cell.label}</legend>
          {cell.parameters && Object.keys(cell.parameters).length ? (
            <div className="grid gap-2 sm:grid-cols-2">
              {Object.entries(cell.parameters).map(([key, value]) => (
                <label key={key} className="grid gap-1 text-xs">{key}
                  {key === "sizingMethod" ? (
                    <Select value={value} onChange={e => change(cell.cellId, e.target.value, key)}>
                      {["FixedShares", "FixedNotional", "PercentAUM", "VolatilityBudget"].map(method =>
                        <option key={method}>{method}</option>)}
                    </Select>
                  ) : <Input value={value} onChange={e => change(cell.cellId, e.target.value, key)} />}
                </label>
              ))}
            </div>
          ) : <TextArea aria-label={cell.label} rows={2} className="font-mono"
            value={cell.source} onChange={e => change(cell.cellId, e.target.value)} />}
        </fieldset>
      ))}
      <label className="grid gap-1 text-sm">Initial cash (USD)
        <Input inputMode="decimal" value={hosted.initialCash} onChange={e => hosted.setInitialCash(e.target.value)} />
      </label>
      {document.revision && !document.dirty && (
        <Button type="button" variant="outline" onClick={hosted.saveVariant}>New variant from saved rules</Button>
      )}
    </>
  );
}
