// Scans for the definition in the editor: a universe scan that backtests it on many candidates,
// a signal scan that says where each candidate stands on a date, pair statistics, and the scans
// saved on the server. Scans replay stored bars and record no run; a saved scan keeps only the
// signals of its last run, to say what changed.
import { useId, useMemo, useState } from "react";
import { Play, Save, Trash2 } from "lucide-react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { RadioGroup } from "@/components/ui/radio-group";
import { TabPanel, Tabs } from "@/components/ui/tabs";
import { TextArea } from "@/components/ui/text-area";
import { formatCount, formatTimestamp, pluralizeCount } from "@/lib/format";
import type { StrategyBuilderSavedScan, StrategyDefinition } from "@/types";
import { AddButton, RowActions } from "@/screens/strategy-builder-fields";
import {
  PairStatisticsResults,
  SavedScanRunResult,
  SignalScanResults,
  UniverseScanResults
} from "@/screens/strategy-builder-scan-results";
import type { ScanKind, ScanNotice, StoredSymbolsNote, StrategyBuilderScansState } from "@/screens/strategy-builder-scans.state";
import {
  buildSavedScanRows,
  MAX_PAIR_WINDOW,
  MAX_SCAN_CANDIDATES,
  MAX_SIGNAL_LOOKBACK_DAYS,
  MIN_PAIR_WINDOW,
  pairAsInstrumentSymbols,
  pairUseBlocker,
  type SavedScanRow
} from "@/screens/strategy-builder-scans.view-model";
import { RESEARCH_SCANS_NOTICE, SAVED_SCANS_NOTE, SCAN_RUNNING_STATUS } from "@/screens/strategy-builder-screen.copy";
import { NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import { ObjectiveField } from "@/screens/strategy-builder-studies";
import { RequestError, StudyForm, StudyRunRow } from "@/screens/strategy-builder-study-form";

const TABS: Array<{ id: ScanKind; label: string }> = [
  { id: "universe", label: "Universe scan" },
  { id: "signals", label: "Signals now" },
  { id: "pairs", label: "Pair statistics" }
];

const SYMBOLS_PLACEHOLDER = "AAA, BBB, CCC";

function Field({ id, label, hint, error, value, onChange, type = "text", numeric = false, placeholder }: {
  id: string;
  label: string;
  hint?: string;
  error?: string | null;
  value: string;
  onChange: (value: string) => void;
  type?: "text" | "date";
  numeric?: boolean;
  placeholder?: string;
}) {
  return (
    <div className="min-w-0">
      <label htmlFor={id} className="mb-1 block text-xs font-medium text-muted-foreground">{label}</label>
      <Input id={id} type={type} inputMode={numeric ? "numeric" : undefined} className={type === "text" ? "font-mono" : undefined}
        value={value} error={Boolean(error)} autoComplete="off" spellCheck={false} placeholder={placeholder}
        aria-describedby={[hint ? `${id}-hint` : null, error ? `${id}-error` : null].filter(Boolean).join(" ") || undefined}
        onChange={(event) => onChange(event.target.value)} />
      {hint ? <p id={`${id}-hint`} className="mt-1 text-xs leading-5 text-muted-foreground">{hint}</p> : null}
      {error ? <p id={`${id}-error`} className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
    </div>
  );
}

function Notice({ notice }: { notice: ScanNotice | StoredSymbolsNote | null }) {
  return (
    <div aria-live="polite">
      {notice ? (
        <p role={notice.tone === "danger" ? "alert" : "status"} className={notice.tone === "danger" ? "text-sm text-danger" : "text-sm text-muted-foreground"}>
          {notice.text}
        </p>
      ) : null}
    </div>
  );
}

/** A symbol list with the button that fills it from the store, and what the store answered. */
function SymbolListField({ id, label, value, onChange, window, windowHint, loading, note, onFill }: {
  id: string;
  label: string;
  value: string;
  onChange: (value: string) => void;
  /** The days stored bars are looked for; null while those days are not entered. */
  window: { from: string; to: string } | null;
  /** Says which days those are, or what to enter first. */
  windowHint: string;
  loading: boolean;
  note: StoredSymbolsNote | null;
  onFill: () => void;
}) {
  const blocker = window ? null : windowHint;
  return (
    <div className="min-w-0 space-y-2">
      <label htmlFor={id} className="block text-xs font-medium text-muted-foreground">{label}</label>
      <TextArea id={id} rows={3} className="font-mono" spellCheck={false} value={value} placeholder={SYMBOLS_PLACEHOLDER}
        aria-describedby={`${id}-hint`} onChange={(event) => onChange(event.target.value)} />
      <p id={`${id}-hint`} className="text-xs leading-5 text-muted-foreground">Separate symbols with commas, spaces or new lines. Repeats are counted once.</p>
      <div className="flex flex-wrap items-center gap-3">
        <Button type="button" size="sm" variant="outline" busy={loading} busyLabel="Loading stored symbols" disabled={blocker !== null}
          disabledReason={blocker} onClick={onFill}>
          Use every symbol with stored bars
        </Button>
        <span className="text-xs text-muted-foreground">
          {window ? <>Looks for daily bars between <LocalDateText value={window.from} /> and <LocalDateText value={window.to} />, and replaces the list.</> : windowHint}
        </span>
      </div>
      <Notice notice={note} />
    </div>
  );
}

/** The instruments a universe or signal scan tries the definition on; one editor shared by both tabs. */
function UniverseEditor({ scans, window, windowHint }: {
  scans: StrategyBuilderScansState;
  window: { from: string; to: string } | null;
  windowHint: string;
}) {
  const id = useId();
  const { aliases, universeDraft: draft, universePlan: plan } = scans;
  return (
    <fieldset className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3" data-testid="strategy-builder-scan-universe">
      <legend className="px-1 text-sm font-semibold text-foreground">Universe</legend>
      <p className="text-xs leading-5 text-muted-foreground">
        What to try the definition on. The universe scan and the signal scan share this list. A scan runs at most {MAX_SCAN_CANDIDATES} candidates.
      </p>
      <RadioGroup
        aria-label="How the universe is given"
        orientation="horizontal"
        value={draft.mode}
        options={[
          { value: "symbols", label: "Symbol list", hint: "One candidate per symbol for one instrument; every pair for two." },
          { value: "candidates", label: "Explicit candidates", hint: "A symbol for each instrument, row by row. Needed beyond two instruments." }
        ]}
        onChange={(value) => { if (value === "symbols" || value === "candidates") scans.updateUniverse({ mode: value }); }}
      />
      {draft.mode === "symbols" ? (
        <SymbolListField id={`${id}-symbols`} label="Symbols to scan" value={draft.symbolsText}
          onChange={(symbolsText) => scans.updateUniverse({ symbolsText })} window={window} windowHint={windowHint}
          loading={scans.loadingSymbols === "universe"} note={scans.symbolsNote?.target === "universe" ? scans.symbolsNote : null}
          onFill={() => scans.fillStoredSymbols("universe", window)} />
      ) : (
        <div className="space-y-2">
          {aliases.length === 0 ? <p className="text-sm text-muted-foreground">Declare an instrument in the definition to list candidates for it.</p> : null}
          {aliases.length > 0 ? draft.candidates.map((row, index) => {
            const subject = `Candidate ${index + 1}`;
            const error = plan.rowErrors[index];
            return (
              <div key={`${index}/${draft.candidates.length}`} className="rounded-[var(--radius-card)] border border-border/70 bg-secondary/15 p-3">
                <div className="flex items-start gap-2">
                  <div className="grid min-w-0 flex-1 grid-cols-1 gap-2 sm:[grid-template-columns:repeat(auto-fit,minmax(9rem,1fr))]">
                    <Input aria-label={`${subject} label`} placeholder="Label (optional)" value={row.label} autoComplete="off"
                      onChange={(event) => scans.updateCandidate(index, { label: event.target.value })} />
                    {aliases.map((alias) => (
                      <Input key={alias} aria-label={`${subject} symbol for ${alias}`} placeholder={`Symbol for ${alias}`} className="font-mono"
                        value={row.symbols[alias] ?? ""} autoComplete="off" spellCheck={false} error={Boolean(error) && !(row.symbols[alias] ?? "").trim()}
                        onChange={(event) => scans.updateCandidate(index, { symbol: { alias, value: event.target.value } })} />
                    ))}
                  </div>
                  <RowActions subject={subject.toLowerCase()} onRemove={() => scans.removeCandidate(index)} />
                </div>
                {error ? <p className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
              </div>
            );
          }) : null}
          {aliases.length > 0 ? <AddButton label="Add candidate" onClick={scans.addCandidate} /> : null}
        </div>
      )}
      <p className={plan.count > MAX_SCAN_CANDIDATES ? "text-sm text-danger" : "text-sm text-foreground"} data-testid="strategy-builder-scan-universe-count">
        {plan.text}{plan.count > MAX_SCAN_CANDIDATES && plan.blocker ? ` ${plan.blocker}` : ""}
      </p>
    </fieldset>
  );
}

function UniverseScan({ scans, onUseInstruments }: { scans: StrategyBuilderScansState; onUseInstruments: (symbols: Record<string, string>) => void }) {
  const id = useId();
  const running = scans.running === "universe";
  const blocker = scans.sharedBlocker ?? scans.universePlan.blocker;
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Backtests the definition once on every candidate, with the window, cash, costs and cash events from the backtest settings above, and
        ranks the candidates. Only the instruments' symbols change from one candidate to the next.
      </p>
      <StudyForm label="Universe scan settings" blocker={blocker} onRun={scans.runUniverseScan}>
        <UniverseEditor scans={scans} window={scans.backtestWindow} windowHint="Enter the backtest window above first." />
        <ObjectiveField id={`${id}-objective`} label="Rank candidates by" value={scans.objective} onChange={scans.setObjective} />
        <StudyRunRow label="Run universe scan" busyLabel="Running universe scan" running={running} blocker={blocker} runningStatus={SCAN_RUNNING_STATUS}
          plan={scans.universePlan.blocker ? null : `${pluralizeCount(scans.universePlan.count, "candidate")} of at most ${MAX_SCAN_CANDIDATES}`} />
      </StudyForm>
      <RequestError title="The universe scan could not be run" error={scans.universe.error} />
      {scans.universe.result
        ? <UniverseScanResults result={scans.universe.result} stale={scans.universe.stale} busy={scans.waiting !== null} onUse={onUseInstruments} />
        : null}
    </div>
  );
}

function SignalScan({ scans }: { scans: StrategyBuilderScansState }) {
  const id = useId();
  const running = scans.running === "signals";
  const plan = scans.signalPlan;
  const blocker = scans.sharedBlocker ?? scans.universePlan.blocker ?? (plan.settings ? null : "Fix the settings marked above.");
  const saving = scans.activity === "saving";
  const saveBlocker = scans.waiting ?? (scans.canSaveScan ? null : "Run the scan first.");
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Replays the definition over the lookback for every candidate and reports where each rule stands on the latest stored bar on or
        before the date: entered, blocked by a filter or limit, already in a trade, or quiet. It uses the service's default cash and costs,
        not the backtest settings.
      </p>
      <StudyForm label="Signal scan settings" blocker={blocker} onRun={scans.runSignalScan}>
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <Field id={`${id}-asOf`} label="As of" type="date" value={scans.signalForm.asOf} error={plan.errors.asOf}
            onChange={(asOf) => scans.updateSignalForm({ asOf })} />
          <Field id={`${id}-lookback`} label="Lookback (days)" numeric value={scans.signalForm.lookbackDays} error={plan.errors.lookbackDays}
            hint={`Calendar days replayed before the date so rolling series are warm; 1 to ${formatCount(MAX_SIGNAL_LOOKBACK_DAYS)}.`}
            onChange={(lookbackDays) => scans.updateSignalForm({ lookbackDays })} />
        </div>
        <UniverseEditor scans={scans} window={plan.window} windowHint="Enter the date and the lookback first." />
        <StudyRunRow label="Scan for signals" busyLabel="Scanning for signals" running={running} blocker={blocker} runningStatus={SCAN_RUNNING_STATUS}
          plan={scans.universePlan.blocker ? null : `${pluralizeCount(scans.universePlan.count, "candidate")} of at most ${MAX_SCAN_CANDIDATES}`} />
      </StudyForm>
      <RequestError title="The signal scan could not be run" error={scans.signals.error} />
      {scans.signals.result ? <SignalScanResults result={scans.signals.result} stale={scans.signals.stale} declaredSeries={scans.seriesNames} /> : null}
      {scans.canSaveScan ? (
        <form className="space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3" aria-label="Save this scan" noValidate
          onSubmit={(event) => {
            event.preventDefault();
            if (!saveBlocker) scans.saveScan();
          }}>
          <h4 className="text-sm font-semibold text-foreground">Save this scan</h4>
          <p className="text-xs leading-5 text-muted-foreground">
            Keeps the definition, the universe and the lookback this result came from, not the date: a saved scan is run as of a date
            chosen each time.
          </p>
          <div className="flex flex-wrap items-end gap-3">
            <div className="min-w-0 flex-1 sm:max-w-sm">
              <label htmlFor={`${id}-save-name`} className="mb-1 block text-xs font-medium text-muted-foreground">Name (optional)</label>
              <Input id={`${id}-save-name`} value={scans.saveName} maxLength={120} autoComplete="off" placeholder="Named after the definition when blank"
                onChange={(event) => scans.setSaveName(event.target.value)} />
            </div>
            <Button type="submit" variant="outline" busy={saving} busyLabel="Saving scan" disabled={saveBlocker !== null} disabledReason={saveBlocker}>
              <Save className="h-4 w-4" aria-hidden="true" />
              <span className="ml-1.5">Save this scan</span>
            </Button>
          </div>
          <Notice notice={scans.saveNotice} />
        </form>
      ) : null}
    </div>
  );
}

function PairStatistics({ scans, definition, onUseInstruments }: {
  scans: StrategyBuilderScansState;
  definition: Pick<StrategyDefinition, "instruments">;
  onUseInstruments: (symbols: Record<string, string>) => void;
}) {
  const id = useId();
  const running = scans.running === "pairs";
  const { pairForm: form, pairsDraft: draft, pairPlan: plan } = scans;
  const blocker = scans.waiting ?? plan.blocker;
  const usingBacktestWindow = form.from.trim() === "" && form.to.trim() === "";
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Describes how pairs of instruments have moved against each other over a window ending on each pair's last day: the spread, how far
        it is from its mean, how quickly it has reverted, how the two instruments' returns correlate and how much they trade. It does not use the definition.
      </p>
      <StudyForm label="Pair statistics settings" blocker={blocker} onRun={scans.runPairStatistics}>
        <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <Field id={`${id}-from`} label="From date" type="date" value={plan.from} error={plan.errors.from} onChange={(from) => scans.updatePairForm({ from })}
            hint={usingBacktestWindow ? "Follows the backtest window until changed." : undefined} />
          <Field id={`${id}-to`} label="To date" type="date" value={plan.to} error={plan.errors.to} onChange={(to) => scans.updatePairForm({ to })} />
          <Field id={`${id}-window`} label="Lookback window (trading days)" numeric value={form.window} error={plan.errors.window}
            hint={`${MIN_PAIR_WINDOW} to ${formatCount(MAX_PAIR_WINDOW)}.`} onChange={(window) => scans.updatePairForm({ window })} />
        </div>
        <div className="max-w-xl">
          <Field id={`${id}-spread`} label="Spread expression" value={form.spreadExpression} error={plan.errors.spreadExpression}
            hint="Written with the two instruments as A and B." onChange={(spreadExpression) => scans.updatePairForm({ spreadExpression })} />
        </div>
        <Checkbox checked={form.requireFreshPrices} label="Only days both traded"
          hint="Leaves out days either instrument printed no bar. Off, a carried-forward price stands in, which makes thinly traded pairs look more stable than they are."
          onCheckedChange={(requireFreshPrices) => scans.updatePairForm({ requireFreshPrices })} />
        <fieldset className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3">
          <legend className="px-1 text-sm font-semibold text-foreground">Pairs</legend>
          <RadioGroup
            aria-label="How the pairs are given"
            orientation="horizontal"
            value={draft.mode}
            options={[
              { value: "symbols", label: "Symbol list", hint: "Every unordered pair of the symbols." },
              { value: "pairs", label: "Explicit pairs", hint: "A and B, row by row." }
            ]}
            onChange={(value) => { if (value === "symbols" || value === "pairs") scans.updatePairs({ mode: value }); }}
          />
          {draft.mode === "symbols" ? (
            <SymbolListField id={`${id}-symbols`} label="Symbols to pair up" value={draft.symbolsText}
              onChange={(symbolsText) => scans.updatePairs({ symbolsText })} window={scans.pairWindow} windowHint="Enter the window first."
              loading={scans.loadingSymbols === "pairs"} note={scans.symbolsNote?.target === "pairs" ? scans.symbolsNote : null}
              onFill={() => scans.fillStoredSymbols("pairs", scans.pairWindow)} />
          ) : (
            <div className="space-y-2">
              {draft.pairs.map((row, index) => {
                const subject = `Pair ${index + 1}`;
                const error = plan.rowErrors[index];
                return (
                  <div key={`${index}/${draft.pairs.length}`} className="rounded-[var(--radius-card)] border border-border/70 bg-secondary/15 p-3">
                    <div className="flex items-start gap-2">
                      <div className="grid min-w-0 flex-1 grid-cols-1 gap-2 sm:grid-cols-2">
                        <Input aria-label={`${subject} symbol A`} placeholder="Symbol A" className="font-mono" value={row.a} autoComplete="off" spellCheck={false}
                          error={Boolean(error)} onChange={(event) => scans.updatePairRow(index, { a: event.target.value })} />
                        <Input aria-label={`${subject} symbol B`} placeholder="Symbol B" className="font-mono" value={row.b} autoComplete="off" spellCheck={false}
                          error={Boolean(error)} onChange={(event) => scans.updatePairRow(index, { b: event.target.value })} />
                      </div>
                      <RowActions subject={subject.toLowerCase()} onRemove={() => scans.removePairRow(index)} />
                    </div>
                    {error ? <p className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
                  </div>
                );
              })}
              <AddButton label="Add pair" onClick={scans.addPairRow} />
            </div>
          )}
          <p className={plan.count > MAX_SCAN_CANDIDATES ? "text-sm text-danger" : "text-sm text-foreground"} data-testid="strategy-builder-scan-pairs-count">
            {plan.text}{plan.count > MAX_SCAN_CANDIDATES && plan.blocker ? ` ${plan.blocker}` : ""}
          </p>
        </fieldset>
        <StudyRunRow label="Compute pair statistics" busyLabel="Computing pair statistics" running={running} blocker={blocker} runningStatus={SCAN_RUNNING_STATUS}
          plan={plan.blocker ? null : `${pluralizeCount(plan.count, "pair")} of at most ${MAX_SCAN_CANDIDATES}`} />
      </StudyForm>
      <RequestError title="The pair statistics could not be computed" error={scans.pairs.error} />
      {scans.pairs.result ? (
        <PairStatisticsResults result={scans.pairs.result} busy={scans.waiting !== null} useBlocker={pairUseBlocker(definition)}
          onUse={(pair) => {
            const symbols = pairAsInstrumentSymbols(definition, pair);
            if (symbols) onUseInstruments(symbols);
          }} />
      ) : null}
    </div>
  );
}

function SavedScans({ scans }: { scans: StrategyBuilderScansState }) {
  const id = useId();
  const rows = useMemo(() => buildSavedScanRows(scans.saved), [scans.saved]);
  const byId = useMemo(() => new Map((scans.saved ?? []).map((scan): [string, StrategyBuilderSavedScan] => [scan.scanId, scan])), [scans.saved]);
  const { waiting, runAsOfError, runSavedScan, removeSavedScan } = scans;
  const runBlocker = waiting ?? runAsOfError;
  const columns = useMemo<DenseDataTableColumn<SavedScanRow>[]>(() => [
    { id: "name", label: "Name", rowHeader: true, sortValue: (row) => row.name, render: (row) => <span className="font-medium text-foreground">{row.name}</span> },
    { id: "definition", label: "Definition", hideable: true, sortValue: (row) => row.definitionName, render: (row) => row.definitionName || NOT_AVAILABLE },
    { id: "universe", label: "Universe", hideable: true, render: (row) => row.universeText },
    { id: "lookback", label: "Lookback (days)", numeric: true, hideable: true, sortValue: (row) => row.lookbackDays, render: (row) => formatCount(row.lookbackDays) },
    { id: "savedBy", label: "Saved by", sortValue: (row) => row.savedBy, render: (row) => row.savedBy },
    { id: "savedAt", label: "Saved", sortValue: (row) => row.savedAt, render: (row) => formatTimestamp(row.savedAt) },
    { id: "lastRun", label: "Last run as of", sortValue: (row) => row.lastRunAsOf, render: (row) => <LocalDateText value={row.lastRunAsOf} fallback="Never run" /> },
    {
      id: "signals", label: "Signals at last run", numeric: true, sortValue: (row) => row.lastRunSignals,
      render: (row) => (row.lastRunSignals === null ? NOT_AVAILABLE : formatCount(row.lastRunSignals))
    },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => {
        const scan = byId.get(row.id);
        if (!scan) return null;
        return (
          <span className="inline-flex items-center gap-1">
            <Button type="button" size="sm" variant="outline" aria-label={`Run ${row.name}`} disabled={runBlocker !== null} disabledReason={runBlocker}
              onClick={() => runSavedScan(scan)}>
              <Play className="h-3.5 w-3.5" aria-hidden="true" />
              <span className="ml-1.5">Run</span>
            </Button>
            <Button type="button" size="sm" variant="destructive" aria-label={`Delete ${row.name}`} disabled={waiting !== null} disabledReason={waiting}
              onClick={() => removeSavedScan(scan)}>
              <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
              <span className="ml-1.5">Delete</span>
            </Button>
          </span>
        );
      }
    }
  ], [byId, removeSavedScan, runBlocker, runSavedScan, waiting]);

  return (
    <section aria-label="Saved scans" className="min-w-0 space-y-3 border-t border-border pt-4" data-testid="strategy-builder-saved-scans">
      <div>
        <h3 className="text-base font-semibold text-foreground">Saved scans</h3>
        <p className="mt-1 text-xs leading-5 text-muted-foreground">{SAVED_SCANS_NOTE}</p>
      </div>
      {scans.savedError ? <p role="alert" className="text-sm text-danger">{scans.savedError}</p> : null}
      {!scans.saved && !scans.savedError ? <p className="text-sm text-muted-foreground">Loading saved scans.</p> : null}
      {scans.saved ? (
        <>
          <div className="max-w-xs">
            <Field id={`${id}-run-as-of`} label="Run as of" type="date" value={scans.runAsOf} error={scans.runAsOfError}
              hint="The day Run evaluates a saved scan on." onChange={scans.setRunAsOf} />
          </div>
          <DenseDataTable ariaLabel="Saved scans" columns={columns} rows={rows} getRowId={(row) => row.id}
            emptyText="No scans have been saved yet. Run a signal scan under Signals now, then save it." />
        </>
      ) : null}
      <div aria-live="polite">
        {scans.activity === "savedRun" ? <p role="status" className="text-sm text-muted-foreground">{SCAN_RUNNING_STATUS}</p> : null}
      </div>
      <Notice notice={scans.savedNotice} />
      {scans.savedRun ? <SavedScanRunResult outcome={scans.savedRun} onDismiss={scans.dismissSavedRun} /> : null}
    </section>
  );
}

export function StrategyBuilderScansPanel({ scans, definition, onUseInstruments }: {
  scans: StrategyBuilderScansState;
  definition: Pick<StrategyDefinition, "instruments">;
  /** Writes symbols, by instrument alias, into the definition being edited. It does not save. */
  onUseInstruments: (symbols: Record<string, string>) => void;
}) {
  const [tab, setTab] = useState<ScanKind>("universe");
  // While a scan runs its tab stays in view, so the progress line and the result are not lost behind another tab.
  const active = scans.running ?? tab;
  return (
    <Card role="region" aria-label="Scans" className="min-w-0" data-testid="strategy-builder-scans">
      <CardHeader>
        <CardTitle>Scans</CardTitle>
        <CardDescription>{RESEARCH_SCANS_NOTICE}</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4 p-4">
        <Tabs
          value={active}
          tabs={TABS.map((item) => ({ ...item, disabled: scans.running !== null && scans.running !== item.id }))}
          onValueChange={(value) => {
            const chosen = TABS.find((item) => item.id === value);
            if (chosen) setTab(chosen.id);
          }}
        >
          <TabPanel>{active === "universe" ? <UniverseScan scans={scans} onUseInstruments={onUseInstruments} /> : null}</TabPanel>
          <TabPanel>{active === "signals" ? <SignalScan scans={scans} /> : null}</TabPanel>
          <TabPanel>{active === "pairs" ? <PairStatistics scans={scans} definition={definition} onUseInstruments={onUseInstruments} /> : null}</TabPanel>
        </Tabs>
        <SavedScans scans={scans} />
      </CardContent>
    </Card>
  );
}
