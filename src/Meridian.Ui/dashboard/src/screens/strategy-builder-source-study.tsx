// The source comparison study: the backtest rerun on each stored data source's bars alone, and
// each pair of runs set against each other. It answers whether the result depends on which
// provider's history was read. Like the other studies it records nothing.
import { SourceImpact, DatasetScope } from "@/screens/strategy-builder-source-impact";
import { useId, useMemo } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Callout } from "@/components/ui/callout";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatCount, formatDecimal } from "@/lib/format";
import type {
  StrategyBuilderProviderComparison,
  StrategyBuilderProviderEntryDifference,
  StrategyBuilderProviderPriceDifference,
  StrategyBuilderProviderRun,
  StrategyBuilderProviderSensitivityResponse
} from "@/types";
import { formatAmount, formatShare, NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import { LabeledInput, RequestError, StudyForm, StudyRunRow } from "@/screens/strategy-builder-study-form";
import { StudyNotices } from "@/screens/strategy-builder-study-results";
import type { StrategyBuilderStudiesState } from "@/screens/strategy-builder-studies.state";
import { formatBasisPoints } from "@/screens/strategy-builder-studies.view-model";
import {
  agreementSummary,
  CAUSE_LABELS,
  describeRunStatus,
  MAX_PRICE_TOLERANCE_BASIS_POINTS,
  sourceStudyHeadline
} from "@/screens/strategy-builder-source-study.view-model";

const signed = (value: number | null | undefined) => formatDecimal(value ?? null, 2, { signed: true });

export function SourceComparisonStudy({ studies }: { studies: StrategyBuilderStudiesState }) {
  const id = useId();
  const running = studies.running === "providerSensitivity";
  const { tolerancePlan } = studies;
  const blocker = studies.sharedBlocker ?? (tolerancePlan.error ? "Fix the price tolerance." : null);
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Reruns the backtest once on each data source's stored bars alone, then compares the runs: the days the sources' closes
        differ, the trades only one run made, and whether the result changes sign. A source that holds no bars for one of the
        instruments is not run, and no other source's bars are put in its place.
      </p>
      <StudyForm label="Source comparison settings" blocker={blocker} onRun={studies.runProviderSensitivity}>
        <div className="max-w-xl">
          <LabeledInput id={`${id}-tolerance`} label="Price tolerance (bps)" value={studies.toleranceText} error={tolerancePlan.error}
            hint={`Two closes for the same day count as disputed when they differ by more than this. Between 0 and ${MAX_PRICE_TOLERANCE_BASIS_POINTS}.`}
            onChange={studies.setToleranceText} />
        </div>
        <StudyRunRow label="Compare sources" busyLabel="Comparing sources" running={running} blocker={blocker}
          plan="One run on every stored bar, then one per source" />
      </StudyForm>
      <RequestError title="The source comparison could not be run" error={studies.providerSensitivity.error} />
      {studies.providerSensitivity.result
        ? <SourceComparisonResults result={studies.providerSensitivity.result} stale={studies.providerSensitivity.stale} />
        : null}
    </div>
  );
}

export function SourceComparisonResults({ result, stale }: { result: StrategyBuilderProviderSensitivityResponse; stale: boolean }) {
  const runs = result.runs ?? null;
  const comparisons = result.comparisons ?? [];
  const completed = Array.isArray(runs);
  const headline = useMemo(() => sourceStudyHeadline(result), [result]);

  const runColumns = useMemo<DenseDataTableColumn<StrategyBuilderProviderRun>[]>(() => [
    { id: "source", label: "Source", rowHeader: true, sortValue: (row) => row.source, render: (row) => row.source },
    { id: "status", label: "Run", render: (row) => <span className="whitespace-normal">{describeRunStatus(row)}</span> },
    { id: "bars", label: "Bars held", render: (row) => row.coverage.length > 0 ? row.coverage.map((item) => `${item.symbol} ${formatCount(item.bars)}`).join(", ") : "None" },
    { id: "netPnl", label: "Net P&L", numeric: true, sortValue: (row) => row.summary?.netPnl, render: (row) => row.summary ? signed(row.summary.netPnl) : NOT_AVAILABLE },
    { id: "return", label: "Total return", numeric: true, sortValue: (row) => row.summary?.totalReturn, render: (row) => row.summary ? formatShare(row.summary.totalReturn) : NOT_AVAILABLE },
    { id: "contribution", label: "Rule contribution", numeric: true, sortValue: (row) => row.ruleContribution, render: (row) => row.ruleContribution == null ? NOT_AVAILABLE : signed(row.ruleContribution) },
    { id: "entries", label: "Trades entered", numeric: true, sortValue: (row) => row.entries, render: (row) => row.entries == null ? NOT_AVAILABLE : formatCount(row.entries) }
  ], []);

  return (
    <div className="min-w-0 space-y-4" data-testid="strategy-builder-source-results">
      <StudyNotices subject="source comparison" error={result.error} validation={result.validation} completed={completed} stale={stale}
        warnings={result.warnings} />
      {completed ? (
        <>
          <div data-testid="strategy-builder-source-headline">
            <Callout tone={headline.tone} title={headline.title}>{headline.detail}</Callout>
          </div>
          {result.asStored ? (
            <p className="text-sm leading-6 text-muted-foreground" data-testid="strategy-builder-source-as-stored">
              On every stored bar, whatever its source, the run's net P&amp;L is {formatAmount(result.asStored.netPnl)}. That is what an
              ordinary backtest of this definition returns.
            </p>
          ) : null}
          <DenseDataTable ariaLabel="Result by data source" columns={runColumns} rows={runs} getRowId={(row) => row.source}
            emptyText="The stored bars carry no record of their source." />
          {comparisons.length > 0 ? <DatasetScope identity={result.datasetIdentity} /> : null}
          {comparisons.map((comparison) => (
            <ComparisonSection key={`${comparison.first}|${comparison.second}`} comparison={comparison} tolerance={result.priceToleranceBasisPoints} />
          ))}
        </>
      ) : null}
    </div>
  );
}

function ComparisonSection({ comparison, tolerance }: { comparison: StrategyBuilderProviderComparison; tolerance: number }) {
  const { first, second } = comparison;
  const summary = agreementSummary(comparison);
  const priceColumns = useMemo<DenseDataTableColumn<StrategyBuilderProviderPriceDifference>[]>(() => [
    { id: "instrument", label: "Instrument", rowHeader: true, sortValue: (row) => row.symbol, render: (row) => `${row.symbol} (${row.alias})` },
    { id: "shared", label: "Days both have", numeric: true, sortValue: (row) => row.sharedDays, render: (row) => formatCount(row.sharedDays) },
    { id: "disputed", label: "Disputed days", numeric: true, sortValue: (row) => row.disputedDays, render: (row) => formatCount(row.disputedDays) },
    { id: "onlyFirst", label: `Only ${first}`, numeric: true, sortValue: (row) => row.onlyInFirst, render: (row) => formatCount(row.onlyInFirst) },
    { id: "onlySecond", label: `Only ${second}`, numeric: true, sortValue: (row) => row.onlyInSecond, render: (row) => formatCount(row.onlyInSecond) },
    { id: "widest", label: "Widest difference", numeric: true, sortValue: (row) => row.largestDifferenceBasisPoints, render: (row) => row.largestDifferenceBasisPoints == null ? NOT_AVAILABLE : formatBasisPoints(row.largestDifferenceBasisPoints) },
    {
      id: "widestDay", label: "On", sortValue: (row) => row.largestDifferenceDate,
      render: (row) => row.largestDifferenceDate
        ? <span className="whitespace-normal"><LocalDateText value={row.largestDifferenceDate} />: {formatAmount(row.firstClose)} against {formatAmount(row.secondClose)}</span>
        : NOT_AVAILABLE
    }
  ], [first, second]);
  const entryColumns = useMemo<DenseDataTableColumn<StrategyBuilderProviderEntryDifference>[]>(() => [
    { id: "date", label: "Entry decided", rowHeader: true, sortValue: (row) => row.entryDate, render: (row) => <LocalDateText value={row.entryDate} /> },
    { id: "rule", label: "Rule", sortValue: (row) => row.rule, render: (row) => row.rule },
    { id: "takenBy", label: "Entered only on", sortValue: (row) => row.takenBy, render: (row) => row.takenBy },
    { id: "cause", label: "The sources that day", render: (row) => <span className="whitespace-normal">{CAUSE_LABELS[row.cause]}</span> },
    { id: "pnl", label: "Trade result", numeric: true, sortValue: (row) => row.relativePnl, render: (row) => row.relativePnl == null ? NOT_AVAILABLE : signed(row.relativePnl) }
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
      <SourceImpact pair={comparison} />
      <DenseDataTable ariaLabel={`Closes compared, ${first} against ${second}, at a tolerance of ${formatBasisPoints(tolerance)}`}
        columns={priceColumns} rows={comparison.prices} getRowId={(row) => row.alias} emptyText="No instrument to compare." />
      {oneSided > 0 ? (
        <>
          <DenseDataTable ariaLabel={`Trades only one of ${first} and ${second} entered`} columns={entryColumns} rows={comparison.entryDifferences}
            getRowId={(row) => `${row.takenBy}|${row.rule}|${row.entryDate}`} emptyText="None." />
          {listed < oneSided ? (
            <p className="text-xs leading-5 text-muted-foreground">The first {formatCount(listed)} of {formatCount(oneSided)} are listed.</p>
          ) : null}
          <p className="text-xs leading-5 text-muted-foreground">
            The last column states what the two sources' bars show on the entry day. It does not prove why the rule fired on one and not the other.
          </p>
        </>
      ) : null}
    </section>
  );
}
