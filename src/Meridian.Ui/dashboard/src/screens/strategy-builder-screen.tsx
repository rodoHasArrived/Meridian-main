// Strategy Builder: a form editor for a strategy described as data, with live validation, a
// vocabulary reference, saved definitions, a research backtest, research studies, scans, retained
// research, discovery screens and research populations, and imported dividend histories. Sibling of the Strategy Designer; state lives in
// `useStrategyBuilder` (with `useStrategyBuilderStudies`, `useStrategyBuilderScans`, `useStrategyBuilderEvidence` and
// `useStrategyBuilderDividends` beside it), decisions in the view-models.
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { BuilderWorkspace } from "@/features/strategy-workspace/builder-workspace";
import { Link, useSearchParams } from "react-router-dom";
import { openStrategy } from "@/features/strategy-workspace/navigation";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { Braces, Workflow } from "lucide-react";
import { StatusBadge } from "@/design-system/status";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { StrategyBuilderEconomicDataPanel } from "@/screens/strategy-builder-economic-data";
import { StrategyBuilderBacktestPanel } from "@/screens/strategy-builder-backtest";
import { StrategyBuilderDiscoveryPanel } from "@/screens/strategy-builder-discovery";
import { useStrategyBuilderDiscovery } from "@/screens/strategy-builder-discovery.state";
import { StrategyBuilderDividendsPanel } from "@/screens/strategy-builder-dividends";
import { useStrategyBuilderDividends } from "@/screens/strategy-builder-dividends.state";
import { StrategyBuilderDraftsPanel } from "@/screens/strategy-builder-drafts";
import { useStrategyBuilderDrafts } from "@/screens/strategy-builder-drafts.state";
import { StrategyBuilderEvidencePanel } from "@/screens/strategy-builder-evidence";
import { useStrategyBuilderEvidence } from "@/screens/strategy-builder-evidence.state";
import { sectionDomId, StrategyBuilderEditor } from "@/screens/strategy-builder-editor";
import { BuilderEditorProvider, type BuilderEditorContextValue } from "@/screens/strategy-builder-fields";
import {
  DefinitionFileActions,
  DefinitionJsonView,
  SaveControls,
  SavedDefinitionsPanel,
  StartFromPanel
} from "@/screens/strategy-builder-library";
import {
  CONFLICT_DETAIL,
  CONFLICT_GONE_DETAIL,
  CONFLICT_TITLE,
  ID_TAKEN_DETAIL,
  ID_TAKEN_TITLE,
  OFFLINE_DRAFTS_NOTICE,
  RESEARCH_BACKTEST_NOTICE
} from "@/screens/strategy-builder-screen.copy";
import { useStrategyBuilder, type StrategyBuilderState } from "@/screens/strategy-builder-screen.state";
import { BUILDER_SECTIONS, countDiagnosticsBySection } from "@/screens/strategy-builder-screen.view-model";
import { StrategyBuilderScansPanel } from "@/screens/strategy-builder-scans";
import { useStrategyBuilderScans } from "@/screens/strategy-builder-scans.state";
import { StrategyBuilderStudiesPanel } from "@/screens/strategy-builder-studies";
import { useStrategyBuilderStudies } from "@/screens/strategy-builder-studies.state";
import { useStrategyBuilderStudyRuns } from "@/screens/strategy-builder-study-runs.state";
import { StrategyBuilderVocabulary } from "@/screens/strategy-builder-vocabulary";
import { pluralizeCount } from "@/lib/format";

/** Opens the saved definition a link names, once per link. */
function useLinkedDefinition(open: (definitionId: string) => void, embedded: boolean) {
  const requested = useSearchParams()[0].get("definitionId");
  const linked = embedded ? "" : requested?.trim() ?? "";
  const latestOpen = useRef(open);
  useEffect(() => { latestOpen.current = open; }, [open]);
  useEffect(() => {
    if (!linked) return undefined;
    const timer = window.setTimeout(() => latestOpen.current(linked), 0);
    return () => window.clearTimeout(timer);
  }, [linked]);
}

function useBuilderEditorValue(builder: StrategyBuilderState): BuilderEditorContextValue {
  return useMemo<BuilderEditorContextValue>(() => ({
    definition: builder.definition,
    diagnostics: builder.diagnostics,
    aliases: builder.aliases,
    setField: builder.setField,
    editStructure: builder.editStructure,
    noteExpressionFocus: builder.noteExpressionFocus,
    insertExpressionText: builder.insertExpressionText,
    instrumentCards: builder.instrumentCards,
    securityMasterUnavailable: builder.securityMasterUnavailable
  }), [
    builder.aliases, builder.definition, builder.diagnostics, builder.editStructure, builder.insertExpressionText,
    builder.instrumentCards, builder.noteExpressionFocus, builder.securityMasterUnavailable, builder.setField
  ]);
}

export function StrategyBuilderScreen({ onRunAdded, workspace }: {
  workspace?: BuilderWorkspace;
  /** Called when a backtest enters strategy history, so the strategy pages read their runs again. */
  onRunAdded?: () => unknown;
} = {}) {
  const builder = useStrategyBuilder({ savedDefinition: workspace?.saved, windowFields: workspace?.window, onWindowChange: workspace?.onWindowChange });
  useLinkedDefinition(builder.openSaved, !!workspace);
  const { dirty, identity } = builder;
  const report = workspace?.report;
  const currentRun = builder.backtestStale || builder.backtestInputsChanged ? null : builder.backtestResult;
  useEffect(() => { report?.(dirty, identity, currentRun); }, [dirty, identity, currentRun, report]);
  const studies = useStrategyBuilderStudies(builder);
  const studyRuns = useStrategyBuilderStudyRuns();
  const scans = useStrategyBuilderScans(builder);
  const { updateUniverse } = scans;
  const listInUniverseScan = useCallback(
    (symbols: string[]) => updateUniverse({ mode: "symbols", symbolsText: symbols.join(", ") }),
    [updateUniverse]
  );
  const discovery = useStrategyBuilderDiscovery({ checkedBacktestRequest: builder.checkedBacktestRequest, listInUniverseScan });
  const seriesNames = useMemo(() => builder.definition.series.map((series) => series.name), [builder.definition.series]);
  const definitionSymbols = useMemo(() => builder.definition.instruments.map((instrument) => instrument.symbol), [builder.definition.instruments]);
  const dividends = useStrategyBuilderDividends(builder.definition);
  const evidence = useStrategyBuilderEvidence(builder, studies);
  const researchChanged = workspace?.onResearchChange;
  const previousResearch = useRef(evidence.file);
  useEffect(() => {
    if (previousResearch.current && evidence.file && previousResearch.current !== evidence.file) researchChanged?.();
    previousResearch.current = evidence.file;
  }, [evidence.file, researchChanged]);
  const [jsonView, setJsonView] = useState(false);
  const counts = useMemo(() => countDiagnosticsBySection(builder.diagnostics), [builder.diagnostics]);
  const drafts = useStrategyBuilderDrafts(builder);
  const editor = useBuilderEditorValue(builder);
  const show = (section: string) => !workspace || workspace.section === section;

  return (
    <div className="min-w-0 space-y-6" data-testid="strategy-builder-screen">
      {show("rules") && <>
      <section className="space-y-3" aria-labelledby="strategy-builder-screen-title">
        {workspace ? <h3 id="strategy-builder-screen-title">Rule editor</h3> : <div className="min-w-0">
          <div className="eyebrow-label">Strategy workspace</div>
          <h2 id="strategy-builder-screen-title" className="flex items-center gap-2 text-2xl font-semibold tracking-normal text-foreground">
            <Workflow className="h-6 w-6 text-primary" aria-hidden="true" />
            Strategy Builder
          </h2>
          <p className="mt-2 max-w-3xl text-sm leading-6 text-muted-foreground">
            Describe a strategy as data: instruments, series, trade rules, rebalances and halts. The definition is checked as you
            type. {builder.origin}.
          </p>
        </div>}
        {!workspace && <div className="flex flex-wrap gap-2">
          <Button asChild size="sm" variant="outline"><Link to={routes.strategyLibrary}>Strategy library</Link></Button>
          {identity && <Button asChild size="sm" variant="outline"><Link to={openStrategy({ source: "builder",
            strategyId: identity.definitionId, revision: identity.revision })}>Open saved revision</Link></Button>}
        </div>}
        {!workspace && <Callout tone="info" title="Research only">{RESEARCH_BACKTEST_NOTICE}</Callout>}
        <SaveControls definition={builder.definition} identity={builder.identity} dirty={builder.dirty} busy={builder.busy} onSave={builder.save} />
        <CommandFeedback builder={builder} />
        {!workspace && <StrategyBuilderDraftsPanel drafts={drafts} saved={builder.saved} busy={builder.busy !== null} />}
        {workspace && builder.dirty && <div className="flex flex-wrap items-center gap-3 text-sm">
          <p role="status">Unsaved rules · {drafts.keepStatus === "kept" ? "Draft kept in this browser" : "Save before leaving"}</p>
          <Button type="button" size="sm" variant="outline" disabled={!!builder.busy}
            onClick={() => void builder.openSaved(identity?.definitionId ?? workspace.saved.definitionId)}>Reload saved rules</Button>
        </div>}
      </section>

      {!workspace && <div className="grid min-w-0 gap-4 xl:grid-cols-2">
        <StartFromPanel examples={builder.examples} error={builder.examplesError} busy={builder.busy}
          onLoadExample={builder.loadExample} onNewBlank={builder.newBlank} />
        <SavedDefinitionsPanel saved={builder.saved} error={builder.savedError} busy={builder.busy} identity={builder.identity}
          onOpen={builder.openSaved} onDelete={builder.removeSaved} />
      </div>}

      <ValidationSummaryPanel builder={builder} counts={counts} listAll={jsonView} />

      <div className="flex flex-wrap items-start justify-between gap-3">
        <Button type="button" variant={jsonView ? "secondary" : "outline"} aria-pressed={jsonView} onClick={() => setJsonView((value) => !value)}>
          <Braces className="h-4 w-4" aria-hidden="true" />
          <span className="ml-1.5">{jsonView ? "Back to the form" : "Edit as JSON"}</span>
        </Button>
        {!workspace && <DefinitionFileActions definition={builder.definition} dirty={builder.dirty} onImport={builder.importDefinition} />}
      </div>

      {jsonView ? (
        <DefinitionJsonView definition={builder.definition} onApply={builder.applyDefinition} />
      ) : (
        <div className="grid min-w-0 gap-4 xl:grid-cols-[minmax(0,1fr)_340px]">
          <BuilderEditorProvider value={editor}>
            <StrategyBuilderEditor counts={counts} />
          </BuilderEditorProvider>
          <div className="min-w-0 xl:sticky xl:top-4 xl:self-start">
            <StrategyBuilderVocabulary catalog={builder.catalog} error={builder.catalogError}
              focusedExpression={builder.focusedExpression} onInsert={builder.insertVocabulary} />
          </div>
        </div>
      )}

      <StrategyBuilderEconomicDataPanel existingNames={seriesNames}
        onAdd={(series) => builder.applyDefinition({ ...builder.definition, series: [...builder.definition.series, series] }, "Bound retained economic input")} />

      </>}
      {show("backtest") && workspace && builder.backtestInputsChanged &&
        <Callout tone="warning" title="Earlier backtest inputs">Run again to refresh results for the selected dates, data and assumptions.</Callout>}
      {show("backtest") && <StrategyBuilderBacktestPanel
        selectedDay={workspace?.selectedDay}
        selectDay={workspace?.selectDay}
        form={builder.backtestForm}
        formErrors={builder.backtestFormErrors}
        summary={builder.summary}
        busy={builder.busy}
        result={builder.backtestResult}
        resultDefinition={builder.backtestDefinition}
        stale={builder.backtestStale}
        error={builder.backtestError}
        onFormChange={builder.updateBacktestForm}
        onRun={builder.runBacktest}
        seriesNames={seriesNames}
        resultRegimeSeries={builder.backtestRegimeSeries}
        definitionSymbols={definitionSymbols}
      />}

      {show("robustness") && <StrategyBuilderStudiesPanel studies={studies} onApplyParameters={builder.applyParameters} background={studyRuns} />}

      {show("explore") && <>
      <StrategyBuilderDiscoveryPanel discovery={discovery} />

      <StrategyBuilderScansPanel scans={scans} definition={builder.definition} onUseInstruments={builder.applyInstrumentSymbols} />
      </>}
      {show("history") && (workspace ? <details className="text-sm">
        <summary className="mb-3 font-semibold">Manage thesis, record evidence or publish a backtest</summary>
        <p className="mb-3">Recording uses the saved definition and your current Backtest and Robustness settings.</p>
        <StrategyBuilderEvidencePanel evidence={evidence} onRunAdded={onRunAdded} />
      </details> : <StrategyBuilderEvidencePanel evidence={evidence} onRunAdded={onRunAdded} />)}

      {show("backtest") && <StrategyBuilderDividendsPanel dividends={dividends} />}
    </div>
  );
}

/**
 * Editing without a host: the operator's own drafts and nothing else. Checking, saving and
 * backtesting need the host, so they are absent rather than failing one by one. It lives in this
 * module because a page the browser has not loaded yet cannot be fetched during an outage.
 */
export function StrategyBuilderOfflineScreen() {
  const builder = useStrategyBuilder({ offline: true });
  const drafts = useStrategyBuilderDrafts(builder, { exchange: false });
  const editor = useBuilderEditorValue(builder);
  const counts = useMemo(() => countDiagnosticsBySection(builder.diagnostics), [builder.diagnostics]);
  const [jsonView, setJsonView] = useState(false);

  return (
    <section className="min-w-0 space-y-6" aria-labelledby="strategy-builder-offline-title" data-testid="strategy-builder-offline">
      <div className="space-y-3">
        <h2 id="strategy-builder-offline-title" className="text-2xl font-semibold tracking-normal text-foreground">Strategy drafts, offline</h2>
        <p className="max-w-3xl text-sm leading-6 text-muted-foreground">
          {builder.origin}. {OFFLINE_DRAFTS_NOTICE}
        </p>
        <CommandFeedback builder={builder} />
        <StrategyBuilderDraftsPanel drafts={drafts} saved={null} />
      </div>
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="flex flex-wrap gap-2">
          <Button type="button" variant="outline" onClick={builder.newBlank}>New blank definition</Button>
          <Button type="button" variant={jsonView ? "secondary" : "outline"} aria-pressed={jsonView} onClick={() => setJsonView((value) => !value)}>
            {jsonView ? "Back to the form" : "Edit as JSON"}
          </Button>
        </div>
        <DefinitionFileActions definition={builder.definition} dirty={builder.dirty} onImport={builder.importDefinition} />
      </div>
      {jsonView ? (
        <DefinitionJsonView definition={builder.definition} onApply={builder.applyDefinition} />
      ) : (
        <BuilderEditorProvider value={editor}>
          <StrategyBuilderEditor counts={counts} symbolSearch={false} />
        </BuilderEditorProvider>
      )}
    </section>
  );
}

function CommandFeedback({ builder }: { builder: StrategyBuilderState }) {
  const { conflict, notice } = builder;
  return (
    <div className="space-y-2">
      <div aria-live="polite">
        {notice ? (
          <p role={notice.tone === "danger" ? "alert" : "status"}
            className={notice.tone === "danger" ? "text-sm text-danger" : notice.tone === "warning" ? "text-sm text-warning" : "text-sm text-muted-foreground"}>
            {notice.text}
          </p>
        ) : null}
      </div>
      {conflict ? (
        <div role="alert" className="space-y-2 rounded-[2px] border border-danger/60 border-l-[3px] bg-danger/10 px-3.5 py-3" data-testid="strategy-builder-conflict">
          <p className="font-semibold text-foreground">{conflict.kind === "taken" ? ID_TAKEN_TITLE : CONFLICT_TITLE}</p>
          <p className="text-sm leading-5 text-foreground">
            {conflict.kind === "taken" ? ID_TAKEN_DETAIL : conflict.currentRevision ? CONFLICT_DETAIL : CONFLICT_GONE_DETAIL}
          </p>
          <div className="flex flex-wrap gap-2">
            {conflict.kind === "changed" && conflict.currentRevision ? (
              <Button type="button" size="sm" variant="secondary" disabled={builder.busy !== null}
                disabledReason={builder.busy ? "Wait for the current request to finish." : null} onClick={builder.reloadLatest}>
                Reload latest and discard my edits
              </Button>
            ) : null}
            <Button type="button" size="sm" variant="ghost" onClick={builder.dismissConflict}>Keep editing</Button>
          </div>
          <p className="text-xs leading-5 text-muted-foreground">To keep your edits, use Save as and give them a new identifier.</p>
        </div>
      ) : null}
    </div>
  );
}

/**
 * The runnable / errors / warnings summary. In the form, findings sit beside their fields and only
 * those with no field are listed here; in the JSON view there are no fields, so all are listed.
 */
function ValidationSummaryPanel({ builder, counts, listAll }: {
  builder: StrategyBuilderState;
  counts: ReturnType<typeof countDiagnosticsBySection>;
  listAll: boolean;
}) {
  const { summary, diagnostics } = builder;
  const flagged = listAll ? [] : BUILDER_SECTIONS.filter((section) => counts[section.id].errors + counts[section.id].warnings > 0);
  const placed = listAll ? Object.values(diagnostics.byPath).flat() : [];
  const listed = [...diagnostics.unmapped, ...placed];
  return (
    <section aria-label="Validation" className="min-w-0 rounded-[var(--radius-card)] border border-border bg-card p-4" data-testid="strategy-builder-validation">
      <div role="status" aria-live="polite" aria-atomic="true" className="flex flex-wrap items-center gap-2">
        <StatusBadge status={summary.status} label={summary.label} />
        <span className="text-sm text-foreground">{summary.detail}</span>
      </div>
      {summary.checking && summary.label !== "Checking" ? (
        <p className="mt-1 text-xs text-muted-foreground" aria-hidden="true">Checking your latest change.</p>
      ) : null}
      {flagged.length > 0 ? (
        <nav aria-label="Sections with findings" className="mt-3 flex flex-wrap gap-x-4 gap-y-1 text-sm">
          {flagged.map((section) => {
            const count = counts[section.id];
            const parts = [
              count.errors > 0 ? pluralizeCount(count.errors, "error") : null,
              count.warnings > 0 ? pluralizeCount(count.warnings, "warning") : null
            ].filter(Boolean).join(", ");
            return (
              <a key={section.id} href={`#${sectionDomId(section.id)}`}
                className="text-[var(--interaction-link)] underline-offset-2 hover:underline focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]">
                {section.title}: {parts}
              </a>
            );
          })}
        </nav>
      ) : null}
      {listed.length > 0 ? (
        <div className="mt-3">
          <h3 className="text-xs font-semibold text-muted-foreground">{listAll ? "Findings" : "Findings about the definition as a whole"}</h3>
          <ul className="mt-1 space-y-0.5 text-sm leading-5">
            {listed.map((finding, index) => (
              <li key={`${index}-${finding.message}`} className={finding.severity === "Error" ? "text-danger" : "text-warning"}>
                <span className="font-semibold">{finding.severity === "Error" ? "Error: " : "Warning: "}</span>
                {finding.path ? <code className="font-mono">{finding.path}: </code> : null}
                {finding.message}
              </li>
            ))}
          </ul>
        </div>
      ) : null}
      {builder.expandedSeries ? (
        <details className="mt-3 text-sm">
          <summary className="cursor-pointer text-muted-foreground">{pluralizeCount(builder.expandedSeries.length, "series", { plural: "series" })} calculated each day</summary>
          <dl className="mt-2 max-h-64 space-y-1 overflow-y-auto text-xs">
            {builder.expandedSeries.map((series) => (
              <div key={series.name} className="min-w-0">
                <dt className="font-mono font-semibold">{series.name}</dt>
                <dd className="break-all font-mono text-muted-foreground">{series.expression}</dd>
              </div>
            ))}
          </dl>
        </details>
      ) : null}
    </section>
  );
}
