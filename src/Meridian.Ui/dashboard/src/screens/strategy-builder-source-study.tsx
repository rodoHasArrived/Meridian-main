// The source comparison study: the backtest rerun on each stored data source's bars alone, and
// each pair of runs set against each other. It answers whether the result depends on which
// provider's history was read. Like the other studies it records nothing.
import { SourceImpact, DatasetScope, SourceScope } from "@/screens/strategy-builder-source-impact";
import { SourceEquityOverlay } from "@/screens/strategy-builder-source-overlay";
import { DisputedDays, type DisputedDaysStudy } from "@/screens/strategy-builder-decisive-days";
import { useId, useMemo, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Select } from "@/components/ui/select";
import { Button } from "@/components/ui/button";
import { TextArea } from "@/components/ui/text-area";
import { Badge } from "@/components/ui/badge";
import { Callout } from "@/components/ui/callout";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatCount } from "@/lib/format";
import type {
  StrategyBuilderProviderComparison,
  StrategyBuilderProviderCloseObservation,
  StrategyBuilderProviderEntryDifference,
  StrategyBuilderProviderPriceDifference,
  StrategyBuilderProviderRun,
  StrategyBuilderProviderSensitivityResponse
} from "@/types";
import { formatAmount, formatShare, NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import { LabeledInput, RequestError, StudyForm, StudyRunRow } from "@/screens/strategy-builder-study-form";
import { StudyNotices } from "@/screens/strategy-builder-study-results";
import type { StrategyBuilderStudiesState } from "@/screens/strategy-builder-studies.state";
import {
  agreementSummary,
  CAUSE_LABELS,
  describeRunStatus,
  MAX_PRICE_TOLERANCE_BASIS_POINTS,
  priceFindings,
  signedExact,
  sourceStudyHeadline
} from "@/screens/strategy-builder-source-study.view-model";

function SourceSelection({ studies }: { studies: StrategyBuilderStudiesState }) {
  const id = useId();
  const { sourceText, setSourceText, sourcePlan, providerSensitivity } = studies;
  const found = providerSensitivity.result?.storedSources ?? [];
  const names = (sourceText ?? "").split("\n").map(name => name.trim()).filter(Boolean);
  return <fieldset className="min-w-0 space-y-2 text-sm">
    <legend className="font-semibold">Sources to replay</legend>
    <label className="flex items-center gap-2">
      <input type="checkbox" checked={sourceText !== null} onChange={event => setSourceText(event.target.checked ? "" : null)} />
      Choose a subset
    </label>
    <p id={id} className="text-xs leading-5 text-muted-foreground">
      The baseline always uses every stored bar. Compare up to six sources. UNKNOWN means the source was unrecorded.
      {sourceText !== null ? " Enter one name per line or select names from the last request." : " Run once to discover the stored names."}
    </p>
    {sourceText !== null ? <>
      <TextArea id={id + "-names"} label="Source names" rows={3} value={sourceText} spellCheck={false}
        aria-describedby={sourcePlan.error ? id + " " + id + "-error" : id} aria-invalid={!!sourcePlan.error}
        onChange={event => setSourceText(event.target.value)} />
      {sourcePlan.error && <p id={id + "-error"} role="status" className="text-xs text-danger">{sourcePlan.error}</p>}
    </> : null}
    {found.length > 0 && <div className="space-y-1">
      <p className="text-xs text-muted-foreground">Stored sources from the last request · rechecked on every run</p>
      <div className="flex max-h-36 flex-wrap gap-2 overflow-y-auto p-1">
        {found.map(name => {
          const selected = names.some(item => item.toUpperCase() === name);
          return <Button key={name} className="max-w-full whitespace-normal break-all" type="button" size="sm" variant={selected ? "secondary" : "outline"}
            aria-pressed={selected} onClick={() => setSourceText((selected
              ? names.filter(item => item.toUpperCase() !== name) : [...names, name]).join("\n"))}>
            {selected && <span aria-hidden="true">✓ </span>}{name}
          </Button>;
        })}
      </div>
    </div>}
  </fieldset>;
}

export function SourceComparisonStudy({ studies }: { studies: StrategyBuilderStudiesState }) {
  const id = useId();
  const running = studies.running === "providerSensitivity";
  const { tolerancePlan } = studies;
  const blocker = studies.sharedBlocker ?? studies.sourcePlan.error ?? (tolerancePlan.error ? "Fix the price tolerance." : null);
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Reruns the backtest once on each data source's stored bars alone, then compares the runs: the days the sources' closes
        differ, the trades only one run made, and whether the result changes sign. A source that holds no bars for one of the
        instruments is not run, and no other source's bars are put in its place.
      </p>
      <StudyForm label="Source comparison settings" blocker={blocker} onRun={studies.runProviderSensitivity}>
        <SourceSelection studies={studies} />
        <div className="max-w-xl">
          <LabeledInput id={`${id}-tolerance`} label="Price tolerance (bps)" value={studies.toleranceText} error={tolerancePlan.error}
            hint={`Two closes for the same day count as disputed when they differ by more than this. Between 0 and ${MAX_PRICE_TOLERANCE_BASIS_POINTS}.`}
            onChange={studies.setToleranceText} />
        </div>
        <StudyRunRow label="Compare sources" busyLabel="Comparing sources" running={running} blocker={blocker}
          plan={studies.sourceText === null ? "All stored sources" : "Selected sources only, plus the unrestricted baseline"} />
      </StudyForm>
      <RequestError title="The source comparison could not be run" error={studies.providerSensitivity.error} />
      {studies.providerSensitivity.result
        ? <SourceComparisonResults result={studies.providerSensitivity.result} stale={studies.providerSensitivity.stale} studies={studies} />
        : null}
    </div>
  );
}

export function SourceComparisonResults({ result, stale, studies }: {
  result: StrategyBuilderProviderSensitivityResponse;
  stale: boolean;
  /** Lets each pair test its disputed days; left out where the result is only being read. */
  studies?: DisputedDaysStudy;
}) {
  const runs = result.runs ?? null;
  const comparisons = result.comparisons ?? [];
  const completed = Array.isArray(runs);
  const headline = useMemo(() => sourceStudyHeadline(result), [result]);

  const runColumns = useMemo<DenseDataTableColumn<StrategyBuilderProviderRun>[]>(() => [
    { id: "source", label: "Source", rowHeader: true, sortValue: (row) => row.source, render: (row) => row.source },
    { id: "status", label: "Run", render: (row) => <span className="whitespace-normal">{describeRunStatus(row)}</span> },
    { id: "bars", label: "Bars held", render: (row) => row.coverage.length > 0 ? row.coverage.map((item) => `${item.symbol} ${formatCount(item.bars)}`).join(", ") : "None" },
    { id: "netPnl", label: "Net P&L", numeric: true, sortValue: (row) => row.summary?.netPnl, render: (row) => row.summary ? signedExact(row.summary.netPnl) : NOT_AVAILABLE },
    { id: "return", label: "Total return", numeric: true, sortValue: (row) => row.summary?.totalReturn, render: (row) => row.summary ? formatShare(row.summary.totalReturn) : NOT_AVAILABLE },
    { id: "contribution", label: "Rule contribution", numeric: true, sortValue: (row) => row.ruleContribution, render: (row) => row.ruleContribution == null ? NOT_AVAILABLE : signedExact(row.ruleContribution) },
    { id: "entries", label: "Trades entered", numeric: true, sortValue: (row) => row.entries, render: (row) => row.entries == null ? NOT_AVAILABLE : formatCount(row.entries) }
  ], []);

  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-source-results">
      <StudyNotices subject="source comparison" error={result.error} validation={result.validation} completed={completed} stale={stale}
        staleTitle="Comparison inputs have changed"
        staleDetail="Run again to apply the current sources, tolerance, backtest settings and definition."
        warnings={result.warnings} />
      {completed ? (
        <>
          <div data-testid="strategy-builder-source-headline">
            <Callout tone={headline.tone} title={headline.title}><span className="text-foreground">{headline.detail}</span></Callout>
          </div>
          <SourceScope stored={result.storedSources} selected={runs.map(run => run.source)} tolerance={result.priceToleranceBasisPoints} />
          {result.asStored ? (
            <p className="text-sm leading-6 text-muted-foreground" data-testid="strategy-builder-source-as-stored">
              On every stored bar, whatever its source, the run's net P&amp;L is {formatAmount(result.asStored.netPnl)}. That is what an
              ordinary backtest of this definition returns.
            </p>
          ) : null}
          <DenseDataTable ariaLabel="Result by data source" columns={runColumns} rows={runs} getRowId={(row) => row.source}
            emptyText="The stored bars carry no record of their source." />
          <SourceEquityOverlay result={result} />
          <DatasetScope identity={result.datasetIdentity} />
          {comparisons.length > 0 && <PairInvestigation comparisons={comparisons} tolerance={result.priceToleranceBasisPoints} stale={stale} studies={studies} />}
        </>
      ) : null}
    </div>
  );
}

interface PairContext {
  tolerance: number;
  stale: boolean;
  studies?: DisputedDaysStudy;
}

function PairInvestigation({ comparisons, ...context }: PairContext & { comparisons: StrategyBuilderProviderComparison[] }) {
  const [filter, setFilter] = useState("all");
  const matches = comparisons.filter(pair => {
    if (filter === "disputed") return priceFindings(pair).disputed;
    if (filter === "coverage") return priceFindings(pair).coverageGap;
    if (filter === "sign") return pair.netPnlSignDiffers || pair.ruleContributionSignDiffers;
    if (filter === "trades") return pair.agreement === "DifferentTrades";
    return true;
  });
  return <div className="space-y-3">
    <label className="block max-w-md text-sm">Show pairs
      <Select value={filter} onChange={event => setFilter(event.target.value)}>
        <option value="all">All compared pairs</option>
        <option value="disputed">Disputed closes</option>
        <option value="coverage">Missing or one-sided dates</option>
        <option value="sign">P&amp;L or rule contribution changes sign</option>
        <option value="trades">Different entry or exit decisions</option>
      </Select>
    </label>
    <p role="status" className="text-xs text-muted-foreground">
      Showing {matches.length} of {comparisons.length} pairs. Filters affect detail only.
      A dispute requires a gap above tolerance relative to the absolute midpoint of both closes. The engine reports zero gap for a zero midpoint.
    </p>
    {matches.map(pair => <ComparisonSection key={JSON.stringify([pair.first, pair.second])} comparison={pair} {...context} />)}
  </div>;
}

// A legacy number pair can round distinct decimal closes to the same browser value.
// Reuse the exact observation only for the very same instrument and session.
function widestCloses(row: StrategyBuilderProviderPriceDifference, example?: StrategyBuilderProviderCloseObservation | null) {
  if (example && example.alias === row.alias && example.symbol === row.symbol && example.date === row.largestDifferenceDate
    && example.firstClose != null && example.secondClose != null) {
    return `${example.firstClose} against ${example.secondClose}`;
  }
  if (row.disputedDays > 0 && row.firstClose === row.secondClose) return "Exact closes unavailable at this precision";
  return `${row.firstClose ?? NOT_AVAILABLE} against ${row.secondClose ?? NOT_AVAILABLE}`;
}

function ComparisonSection({ comparison, tolerance, stale, studies }: PairContext & { comparison: StrategyBuilderProviderComparison }) {
  const { first, second } = comparison;
  const disputedClose = comparison.impact?.firstDisputedClose;
  const summary = agreementSummary(comparison);
  const priceColumns = useMemo<DenseDataTableColumn<StrategyBuilderProviderPriceDifference>[]>(() => [
    { id: "instrument", label: "Instrument", rowHeader: true, sortValue: (row) => row.symbol, render: (row) => `${row.symbol} (${row.alias})` },
    { id: "shared", label: "Days both have", numeric: true, sortValue: (row) => row.sharedDays, render: (row) => formatCount(row.sharedDays) },
    { id: "disputed", label: "Disputed days", numeric: true, sortValue: (row) => row.disputedDays, render: (row) => formatCount(row.disputedDays) },
    { id: "onlyFirst", label: `Only ${first}`, numeric: true, sortValue: (row) => row.onlyInFirst, render: (row) => formatCount(row.onlyInFirst) },
    { id: "onlySecond", label: `Only ${second}`, numeric: true, sortValue: (row) => row.onlyInSecond, render: (row) => formatCount(row.onlyInSecond) },
    {
      id: "widest", label: "Widest difference", numeric: true, sortValue: (row) => row.largestDifferenceBasisPoints,
      render: (row) => row.largestDifferenceBasisPoints == null ? NOT_AVAILABLE
        : row.disputedDays > 0 && row.largestDifferenceBasisPoints === 0 ? "<0.01 bp" : `${row.largestDifferenceBasisPoints} bp`
    },
    {
      id: "widestDay", label: "On", sortValue: (row) => row.largestDifferenceDate,
      render: (row) => row.largestDifferenceDate
        ? <span className="whitespace-normal"><LocalDateText value={row.largestDifferenceDate} /> · {widestCloses(row, disputedClose)}</span>
        : NOT_AVAILABLE
    }
  ], [first, second, disputedClose]);
  const entryColumns = useMemo<DenseDataTableColumn<StrategyBuilderProviderEntryDifference>[]>(() => [
    { id: "date", label: "Entry decided", rowHeader: true, sortValue: (row) => row.entryDate, render: (row) => <LocalDateText value={row.entryDate} /> },
    { id: "rule", label: "Rule", sortValue: (row) => row.rule, render: (row) => row.rule },
    { id: "takenBy", label: "Entered only on", sortValue: (row) => row.takenBy, render: (row) => row.takenBy },
    { id: "cause", label: "The sources that day", render: (row) => <span className="whitespace-normal">{CAUSE_LABELS[row.cause]}</span> },
    { id: "pnl", label: "Trade result", numeric: true, sortValue: (row) => row.relativePnl, render: (row) => row.relativePnl == null ? NOT_AVAILABLE : signedExact(row.relativePnl) }
  ], []);
  const listed = comparison.entryDifferences.length;
  const oneSided = comparison.onlyInFirst + comparison.onlyInSecond;

  return (
    <section aria-label={`${first} against ${second}`} className="min-w-0 space-y-3 rounded-[var(--radius-card)] border border-border/70 p-3"
      data-testid={`strategy-builder-source-comparison-${first}-${second}`}>
      <div className="flex flex-wrap items-center gap-2">
        <h4 className="text-sm font-semibold text-foreground">{first} against {second}</h4>
        <Badge variant={summary.tone}>{summary.label}</Badge>
      </div>
      <p className="text-sm leading-6 text-foreground">{summary.detail}</p>
      <p className="text-sm"><strong>Price evidence</strong> · {priceFindings(comparison).label}</p>
      <SourceImpact pair={comparison} />
      <DenseDataTable ariaLabel={`Closes compared, ${first} against ${second}, at a tolerance of ${tolerance} bp`}
        columns={priceColumns} rows={comparison.prices} getRowId={(row) => row.alias} emptyText="No instrument to compare." />
      {studies && priceFindings(comparison).disputed
        ? <DisputedDays first={first} second={second} comparisonStale={stale} study={studies} />
        : null}
      {oneSided > 0 ? (
        <>
          <DenseDataTable ariaLabel={`Trades only one of ${first} and ${second} entered`} columns={entryColumns} rows={comparison.entryDifferences}
            getRowId={(row) => `${row.takenBy}|${row.rule}|${row.entryDate}`} emptyText="None." />
          {listed < oneSided ? (
            <p className="text-xs leading-5 text-muted-foreground">The first {formatCount(listed)} of {formatCount(oneSided)} are listed.</p>
          ) : null}
          <p className="text-xs leading-5 text-muted-foreground">
            The source evidence column states what the two sources' bars show on the entry day. It does not prove why the rule fired on one and not the other.
          </p>
        </>
      ) : null}
    </section>
  );
}
