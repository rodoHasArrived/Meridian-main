// What each scan returned: the ranked candidates of a universe scan, where each candidate's rules
// stand in a signal scan, how pairs have moved against each other, and what a saved scan's run
// changed against the run before it. Each response's error, validation findings and warnings are
// shown the way the single backtest shows them.
import { useMemo, type ReactNode } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatCount, formatDecimal, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderPairStatisticsResponse,
  StrategyBuilderSignalScanResponse,
  StrategyBuilderUniverseScanResponse,
  StrategyBuilderValidation
} from "@/types";
import {
  SAVED_SCAN_FIRST_RUN,
  SCAN_STALE_DETAIL,
  SCAN_STALE_TITLE,
  SECURITY_MASTER_UNAVAILABLE_TITLE
} from "@/screens/strategy-builder-screen.copy";
import { formatAmount, formatSeriesValue, formatShare, formatTradeReturn, NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import type { SavedScanRunOutcome } from "@/screens/strategy-builder-scans.state";
import {
  buildPairStatisticsRows,
  buildSignalScanRows,
  buildUniverseScanRows,
  countSignalStates,
  DEFAULT_SIGNAL_SERIES_COLUMNS,
  describeSavedScanRun,
  SIGNAL_STATE_VARIANTS,
  signalSeriesNames,
  type PairStatisticsRow,
  type ScanSignalLine,
  type SignalScanRow,
  type UniverseScanRow
} from "@/screens/strategy-builder-scans.view-model";
import { formatObjective, objectiveLabel } from "@/screens/strategy-builder-studies.view-model";

const signed = (value: number | null) => formatDecimal(value, 2, { signed: true });
const BUSY_REASON = "Wait for the current request to finish.";

/** The parts every scan response shares: why it did not run, what the service found, and what to weigh. */
function ScanNotices({ subject, error, validation, completed, stale, warnings }: {
  /** Names the scan in headings, e.g. "universe scan". */
  subject: string;
  error: string | null | undefined;
  /** Pair statistics carry none. */
  validation?: StrategyBuilderValidation | null;
  /** The scan produced rows; findings are listed only when it did not. */
  completed: boolean;
  stale: boolean;
  warnings: readonly string[] | null | undefined;
}) {
  const blocking = (validation?.diagnostics ?? []).filter((diagnostic) => diagnostic.severity === "Error");
  return (
    <>
      {error ? (
        <div role="alert" className="rounded-[2px] border border-danger/60 border-l-[3px] bg-danger/10 px-3.5 py-3">
          <p className="font-semibold text-foreground">The {subject} did not complete</p>
          <p className="mt-0.5 text-sm leading-5 text-foreground">{error}</p>
        </div>
      ) : null}
      {!completed && blocking.length > 0 ? (
        <Callout tone="danger" title="The service found errors in the definition">
          {blocking.map((finding) => (finding.path ? `${finding.path}: ${finding.message}` : finding.message)).join(" ")}
        </Callout>
      ) : null}
      {stale ? <Callout tone="warning" title={SCAN_STALE_TITLE}>{SCAN_STALE_DETAIL}</Callout> : null}
      {completed && validation?.securityMasterAvailable === false ? (
        <Callout tone="warning" title={SECURITY_MASTER_UNAVAILABLE_TITLE}>
          This scan did not check instruments against the Security Master and applied no recorded dividends or splits.
        </Callout>
      ) : null}
      {warnings && warnings.length > 0 ? (
        <section aria-label={`Warnings from the ${subject}`} className="rounded-[2px] border border-warning/60 border-l-[3px] border-l-warning bg-warning/10 px-3.5 py-3">
          <h4 className="text-sm font-semibold text-foreground">What to know when reading this result</h4>
          <ul className="mt-1 list-disc space-y-0.5 pl-5 text-sm leading-5 text-foreground">
            {warnings.map((warning, index) => <li key={`${index}-${warning}`}>{warning}</li>)}
          </ul>
        </section>
      ) : null}
    </>
  );
}

function RowError({ children }: { children: ReactNode }) {
  return children ? <span className="whitespace-normal text-danger">{children}</span> : null;
}

// --- Universe scan ---

export function UniverseScanResults({ result, stale, busy, onUse }: {
  result: StrategyBuilderUniverseScanResponse;
  stale: boolean;
  /** Another request is in flight, so nothing may be written into the definition. */
  busy: boolean;
  /** Writes a candidate's symbols into the definition's instruments. */
  onUse: (symbols: Record<string, string>) => void;
}) {
  const rows = useMemo(() => buildUniverseScanRows(result), [result]);
  const objective = result.objective;
  const best = rows.find((row) => row.best) ?? null;
  const failed = rows.filter((row) => row.error !== null).length;

  const columns = useMemo<DenseDataTableColumn<UniverseScanRow>[]>(() => [
    { id: "rank", label: "Rank", numeric: true, sortValue: (row) => row.rank, render: (row) => formatCount(row.rank) },
    {
      id: "label", label: "Candidate", rowHeader: true, sortValue: (row) => row.label,
      render: (row) => (
        <span className="inline-flex items-center gap-2">
          <span className="font-medium text-foreground">{row.label}</span>
          {row.best ? <Badge variant="success">Best</Badge> : null}
        </span>
      )
    },
    { id: "symbols", label: "Symbols", sortValue: (row) => row.symbolsText, render: (row) => <code className="whitespace-nowrap font-mono">{row.symbolsText}</code> },
    { id: "objective", label: `Objective: ${objectiveLabel(objective)}`, numeric: true, sortValue: (row) => row.objective, render: (row) => formatObjective(objective, row.objective) },
    { id: "ruleContribution", label: "Rule contribution", numeric: true, sortValue: (row) => row.ruleContribution, render: (row) => signed(row.ruleContribution) },
    { id: "netPnl", label: "Net P&L", numeric: true, sortValue: (row) => row.netPnl, render: (row) => signed(row.netPnl) },
    { id: "closedTrades", label: "Closed trades", numeric: true, sortValue: (row) => row.closedTrades, render: (row) => formatCount(row.closedTrades) },
    { id: "winRate", label: "Win rate", numeric: true, sortValue: (row) => row.winRate, render: (row) => formatShare(row.winRate) },
    { id: "averageReturn", label: "Average return per trade", numeric: true, sortValue: (row) => row.averageReturn, render: (row) => formatTradeReturn(row.averageReturn) },
    { id: "coverage", label: "Coverage", numeric: true, sortValue: (row) => row.coverage, render: (row) => formatShare(row.coverage) },
    {
      id: "dataWarnings", label: "Data warnings", numeric: true, sortValue: (row) => row.dataWarnings,
      render: (row) => (row.dataWarnings > 0 ? <span className="font-semibold text-warning">{formatCount(row.dataWarnings)}</span> : formatCount(row.dataWarnings))
    },
    { id: "error", label: "Error", render: (row) => <RowError>{row.error}</RowError> },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => (
        <Button type="button" size="sm" variant="outline" className="whitespace-nowrap" aria-label={`Use these instruments: ${row.symbolsText}`}
          disabled={busy} disabledReason={busy ? BUSY_REASON : null} onClick={() => onUse(row.symbols)}>
          Use these instruments
        </Button>
      )
    }
  ], [busy, objective, onUse]);

  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-universe-scan-results">
      <ScanNotices subject="universe scan" error={result.error} validation={result.validation} completed={Array.isArray(result.rows)} stale={stale}
        warnings={result.warnings} />
      {Array.isArray(result.rows) ? (
        <>
          <p className="text-sm leading-5 text-foreground" data-testid="strategy-builder-universe-scan-best">
            {best
              ? <>Best of {pluralizeCount(rows.length, "candidate")}: <strong>{best.label}</strong>, with {objectiveLabel(objective)} of {formatObjective(objective, best.objective)}.</>
              : <>None of the {pluralizeCount(rows.length, "candidate")} produced a figure to rank by.</>}
            {failed > 0 ? <> {pluralizeCount(failed, "candidate")} could not be run; each says why in its row.</> : null}
          </p>
          <DenseDataTable ariaLabel="Universe scan candidates" columns={columns} rows={rows} getRowId={(row) => row.id}
            getRowClassName={(row) => (row.best ? "bg-success/10" : undefined)}
            emptyText="The scan had no candidates." />
          <p className="text-xs leading-5 text-muted-foreground">
            Candidates are ranked by the objective, best first; those that could not be run come last. Coverage is the share of trading days
            the least-covered instrument printed a bar. "Use these instruments" writes a candidate's symbols into the definition's instruments;
            it does not save.
          </p>
        </>
      ) : null}
    </div>
  );
}

// --- Signals ---

/** Where each candidate's rules stand on its latest day. Reused for a live signal scan and for a saved scan's run. */
export function SignalScanTable({ result, declaredSeries, tableId }: {
  result: StrategyBuilderSignalScanResponse;
  /** The definition's series, in declared order, so columns follow it. */
  declaredSeries?: readonly string[];
  /** Keeps this table's column choices apart from another signal table's. */
  tableId: string;
}) {
  const rows = useMemo(() => buildSignalScanRows(result), [result]);
  const counts = useMemo(() => countSignalStates(rows), [rows]);
  const seriesNames = useMemo(() => signalSeriesNames(rows, declaredSeries), [rows, declaredSeries]);
  const behind = rows.filter((row) => row.behind).length;

  const columns = useMemo<DenseDataTableColumn<SignalScanRow>[]>(() => [
    {
      id: "state", label: "State", sortValue: (row) => row.stateRank,
      render: (row) => <Badge variant={SIGNAL_STATE_VARIANTS[row.state]}>{row.stateLabel}</Badge>
    },
    {
      id: "label", label: "Candidate", rowHeader: true, sortValue: (row) => row.label,
      render: (row) => <span className="font-medium text-foreground">{row.label}</span>
    },
    {
      id: "lastBarDate", label: "Last bar", sortValue: (row) => row.lastBarDate,
      render: (row) => (
        <span className="inline-flex items-center gap-2 whitespace-nowrap">
          <LocalDateText value={row.lastBarDate} fallback={NOT_AVAILABLE} />
          {row.behind ? <Badge variant="warning">Before the scan date</Badge> : null}
        </span>
      )
    },
    {
      id: "rules", label: "Rules",
      render: (row) => (row.rules.length === 0 ? <RowError>{row.error}</RowError> : (
        <ul className="space-y-1">
          {row.rules.map((rule) => (
            <li key={rule.rule} className="flex flex-wrap items-center gap-x-2 gap-y-0.5">
              <span className="font-medium text-foreground">{rule.rule}</span>
              <Badge variant={rule.variant}>{rule.label}</Badge>
              {rule.reason ? <span className="text-xs text-muted-foreground">blocked by <code className="font-mono">{rule.reason}</code></span> : null}
              <span className="text-xs text-muted-foreground">
                {rule.lastSignalDate ? <>last signal <LocalDateText value={rule.lastSignalDate} /></> : "no signal in the lookback"}
              </span>
            </li>
          ))}
        </ul>
      ))
    },
    ...seriesNames.map((name, index): DenseDataTableColumn<SignalScanRow> => ({
      id: `series:${name}`,
      label: name,
      numeric: true,
      hideable: true,
      defaultHidden: index >= DEFAULT_SIGNAL_SERIES_COLUMNS,
      sortValue: (row) => row.series[name],
      render: (row) => (row.error ? NOT_AVAILABLE : formatSeriesValue(row.series[name]))
    }))
  ], [seriesNames]);

  return (
    <div className="min-w-0 space-y-2">
      <p className="flex flex-wrap items-center gap-x-3 gap-y-1 text-sm text-foreground" data-testid="strategy-builder-signal-counts">
        <span>
          {pluralizeCount(rows.length, "candidate")} as of <LocalDateText value={result.asOf ?? null} fallback={NOT_AVAILABLE} />:
        </span>
        {counts.map((entry) => (
          <span key={entry.state} className="inline-flex items-center gap-1.5">
            <Badge variant={SIGNAL_STATE_VARIANTS[entry.state]}>{entry.label}</Badge>
            {formatCount(entry.count)}
          </span>
        ))}
      </p>
      {behind > 0 ? (
        <p className="text-sm text-warning">
          {pluralizeCount(behind, "candidate")} {behind === 1 ? "has" : "have"} no bar on the scan date and {behind === 1 ? "was" : "were"} evaluated on an earlier day.
        </p>
      ) : null}
      <DenseDataTable ariaLabel="Signals by candidate" tableId={tableId} columns={columns} rows={rows} getRowId={(row) => row.id}
        emptyText="The scan had no candidates." />
      <p className="text-xs leading-5 text-muted-foreground">
        A candidate's state is its most advanced rule: entered, then blocked, in a trade, quiet. Each series column is its value on the
        candidate's last bar{seriesNames.length > DEFAULT_SIGNAL_SERIES_COLUMNS
          ? `; the first ${DEFAULT_SIGNAL_SERIES_COLUMNS} of ${seriesNames.length} series are shown, and the Columns menu shows or hides the rest`
          : ""}.
      </p>
    </div>
  );
}

export function SignalScanResults({ result, stale, declaredSeries }: {
  result: StrategyBuilderSignalScanResponse;
  stale: boolean;
  declaredSeries?: readonly string[];
}) {
  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-signal-scan-results">
      <ScanNotices subject="signal scan" error={result.error} validation={result.validation} completed={Array.isArray(result.rows)} stale={stale}
        warnings={result.warnings} />
      {Array.isArray(result.rows) ? <SignalScanTable result={result} declaredSeries={declaredSeries} tableId="strategy-builder-signal-scan" /> : null}
    </div>
  );
}

// --- Saved scan run ---

function SignalList({ title, empty, signals, past = false }: {
  title: string;
  empty: string;
  signals: readonly ScanSignalLine[];
  /** The signals are from the previous run and no longer hold: each state is what it was. */
  past?: boolean;
}) {
  return (
    <div className="min-w-0 rounded-[var(--radius-card)] border border-border/70 p-3">
      <h5 className="text-sm font-semibold text-foreground">{title} ({formatCount(signals.length)})</h5>
      {signals.length === 0 ? <p className="mt-1 text-sm text-muted-foreground">{empty}</p> : (
        <ul className="mt-1 space-y-1 text-sm">
          {signals.map((signal) => (
            <li key={signal.id} className="flex flex-wrap items-center gap-x-2 gap-y-0.5">
              <span className="font-medium text-foreground">{signal.label}</span>
              <span className="text-muted-foreground">{signal.rule}</span>
              <Badge variant={past ? "outline" : signal.variant}>{past ? `was ${signal.stateLabel.toLowerCase()}` : signal.stateLabel}</Badge>
              {signal.reason ? <span className="text-xs text-muted-foreground">blocked by <code className="font-mono">{signal.reason}</code></span> : null}
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

/** A saved scan's run: what is new and what ended since the run before, then every candidate. */
export function SavedScanRunResult({ outcome, onDismiss }: { outcome: SavedScanRunOutcome; onDismiss: () => void }) {
  const model = useMemo(() => describeSavedScanRun(outcome.run, outcome.previousAsOf), [outcome]);
  const declaredSeries = useMemo(() => (outcome.run.saved.scan?.definition?.series ?? []).map((series) => series.name), [outcome]);
  return (
    <section aria-label={`Run of ${model.name}`} className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border bg-secondary/10 p-3"
      data-testid="strategy-builder-saved-scan-run">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="min-w-0">
          <h4 className="text-sm font-semibold text-foreground">
            {model.name}, as of <LocalDateText value={model.asOf} fallback={NOT_AVAILABLE} />
          </h4>
          <p className="text-sm text-foreground" data-testid="strategy-builder-saved-scan-headline">{model.headline}</p>
        </div>
        <Button type="button" size="sm" variant="ghost" onClick={onDismiss}>Close</Button>
      </div>
      {model.hadPreviousRun ? (
        <div className="grid gap-3 md:grid-cols-2">
          <SignalList title="New signals" empty="No new signals since the previous run." signals={model.newSignals} />
          <SignalList title="Ended signals" empty="No signal from the previous run has ended." signals={model.endedSignals} past />
        </div>
      ) : (
        <>
          <Callout tone="info" title="First run">{SAVED_SCAN_FIRST_RUN}</Callout>
          <SignalList title="Signals" empty="No rule is signalling for any candidate." signals={model.newSignals} />
        </>
      )}
      <ScanNotices subject="saved scan" error={outcome.run.result.error} validation={outcome.run.result.validation} completed stale={false}
        warnings={outcome.run.result.warnings} />
      <SignalScanTable result={outcome.run.result} declaredSeries={declaredSeries} tableId="strategy-builder-saved-scan-run" />
    </section>
  );
}

// --- Pair statistics ---

export function PairStatisticsResults({ result, busy, useBlocker, onUse }: {
  result: StrategyBuilderPairStatisticsResponse;
  busy: boolean;
  /** Why a pair cannot be written into the definition (it needs exactly two instruments), or null. */
  useBlocker: string | null;
  onUse: (pair: { a: string; b: string }) => void;
}) {
  const rows = useMemo(() => buildPairStatisticsRows(result), [result]);
  const blocked = busy ? BUSY_REASON : useBlocker;
  const columns = useMemo<DenseDataTableColumn<PairStatisticsRow>[]>(() => [
    { id: "a", label: "A", rowHeader: true, sortValue: (row) => row.a, render: (row) => <code className="font-mono">{row.a}</code> },
    { id: "b", label: "B", sortValue: (row) => row.b, render: (row) => <code className="font-mono">{row.b}</code> },
    { id: "lastDate", label: "Last date", sortValue: (row) => row.lastDate, render: (row) => <LocalDateText value={row.lastDate} fallback={NOT_AVAILABLE} /> },
    { id: "observations", label: "Observations", numeric: true, sortValue: (row) => row.observations, render: (row) => formatCount(row.observations) },
    { id: "bothTradedShare", label: "Both traded", numeric: true, sortValue: (row) => row.bothTradedShare, render: (row) => formatShare(row.bothTradedShare) },
    { id: "spread", label: "Spread", numeric: true, sortValue: (row) => row.spread, render: (row) => formatSeriesValue(row.spread) },
    { id: "spreadMean", label: "Mean", numeric: true, sortValue: (row) => row.spreadMean, render: (row) => formatSeriesValue(row.spreadMean) },
    { id: "spreadStdev", label: "Stdev", numeric: true, sortValue: (row) => row.spreadStdev, render: (row) => formatSeriesValue(row.spreadStdev) },
    { id: "spreadZ", label: "z", numeric: true, sortValue: (row) => row.spreadZ, render: (row) => formatDecimal(row.spreadZ, 2, { signed: true }) },
    {
      id: "halfLifeDays", label: "Half-life (days)", numeric: true, sortValue: (row) => row.halfLifeDays,
      render: (row) => (row.halfLifeDays === null && row.error === null ? "Not reverting" : formatDecimal(row.halfLifeDays, 1))
    },
    { id: "returnCorrelation", label: "Return correlation", numeric: true, sortValue: (row) => row.returnCorrelation, render: (row) => formatDecimal(row.returnCorrelation, 2) },
    { id: "medianDollarVolumeA", label: "Median $ volume A", numeric: true, sortValue: (row) => row.medianDollarVolumeA, render: (row) => formatAmount(row.medianDollarVolumeA) },
    { id: "medianDollarVolumeB", label: "Median $ volume B", numeric: true, sortValue: (row) => row.medianDollarVolumeB, render: (row) => formatAmount(row.medianDollarVolumeB) },
    { id: "error", label: "Error", render: (row) => <RowError>{row.error}</RowError> },
    {
      id: "actions", label: "", srLabel: "Actions", align: "right",
      render: (row) => (
        <Button type="button" size="sm" variant="outline" className="whitespace-nowrap" aria-label={`Use this pair: ${row.a} and ${row.b}`}
          disabled={blocked !== null} disabledReason={blocked} onClick={() => onUse({ a: row.a, b: row.b })}>
          Use this pair
        </Button>
      )
    }
  ], [blocked, onUse]);

  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-pair-statistics-results">
      <ScanNotices subject="pair statistics" error={result.error} completed={Array.isArray(result.rows)} stale={false} warnings={result.warnings} />
      {Array.isArray(result.rows) ? (
        <>
          <DenseDataTable ariaLabel="Pair statistics" columns={columns} rows={rows} getRowId={(row) => row.id}
            emptyText="No pairs were evaluated." />
          <p className="text-xs leading-5 text-muted-foreground">
            Pairs with the fastest mean reversion come first; pairs whose spread is not reverting follow, then pairs that could not be
            evaluated. z is the latest spread in standard deviations from its mean over the window. "Use this pair" writes A and B into
            the two instruments of the definition, in order; it does not save.{useBlocker ? ` ${useBlocker}` : ""}
          </p>
        </>
      ) : null}
    </div>
  );
}
