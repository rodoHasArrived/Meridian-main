// The placebo study: the run's closed trades, each kept as it was but entered on random dates,
// set against the dates the rules actually chose. It answers whether the timing beat chance in
// this sample. Like the other studies it records nothing and grants no authority.
import { useId, useMemo } from "react";
import { ChartCard, Histogram } from "@/components/charts";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Callout } from "@/components/ui/callout";
import { formatCount } from "@/lib/format";
import type { StrategyBuilderPlaceboResponse } from "@/types";
import {
  buildPlaceboHistogram,
  buildPlaceboRows,
  formatPlaceboReturn,
  MAX_PLACEBO_DRAWS,
  MIN_PLACEBO_DRAWS,
  placeboHeadline,
  type PlaceboRow
} from "@/screens/strategy-builder-placebo-study.view-model";
import { PLACEBO_LIMITS, PLACEBO_RUNNING_STATUS, PLACEBO_STALE_DETAIL } from "@/screens/strategy-builder-screen.copy";
import type { StrategyBuilderStudiesState } from "@/screens/strategy-builder-studies.state";
import { LabeledInput, RequestError, StudyForm, StudyRunRow } from "@/screens/strategy-builder-study-form";
import { StudyNotices } from "@/screens/strategy-builder-study-results";

export function PlaceboStudy({ studies }: { studies: StrategyBuilderStudiesState }) {
  const id = useId();
  const running = studies.running === "placebo";
  const { placeboDraws, placeboSeed } = studies;
  const blocker = studies.sharedBlocker
    ?? (placeboDraws.error ? "Fix the number of draws." : null)
    ?? (placeboSeed.error ? "Fix the seed." : null);
  return (
    <div className="space-y-4">
      <p className="text-sm leading-6 text-muted-foreground">
        Runs the backtest once, then asks whether its entry dates mattered: every closed trade keeps its instruments, sides and
        holding length but is entered on a random date instead, many times over. If random dates do as well, the result owes
        more to what was held than to when.
      </p>
      <StudyForm label="Placebo study settings" blocker={blocker} onRun={studies.runPlacebo}>
        <div className="grid max-w-xl grid-cols-1 gap-3 sm:grid-cols-2">
          <LabeledInput id={`${id}-draws`} label="Random draws" value={studies.placeboDrawsText} error={placeboDraws.error}
            hint={`Between ${MIN_PLACEBO_DRAWS} and ${formatCount(MAX_PLACEBO_DRAWS)}. More draws allow a smaller p-value.`}
            onChange={studies.setPlaceboDrawsText} />
          <LabeledInput id={`${id}-seed`} label="Seed" value={studies.placeboSeedText} error={placeboSeed.error}
            hint="The same seed and run give the same figures."
            onChange={studies.setPlaceboSeedText} />
        </div>
        <StudyRunRow label="Run placebo comparison" busyLabel="Running placebo comparison" running={running} blocker={blocker}
          plan={placeboDraws.value === null ? null : `One backtest, then ${formatCount(placeboDraws.value)} random-timing draws`}
          runningStatus={PLACEBO_RUNNING_STATUS} />
      </StudyForm>
      <RequestError title="The placebo comparison could not be run" error={studies.placebo.error} />
      {studies.placebo.result
        ? <PlaceboResults result={studies.placebo.result} stale={studies.placebo.stale} />
        : !running && !studies.placebo.error ? (
          <p className="text-sm text-muted-foreground" data-testid="strategy-builder-placebo-empty">
            No comparison has been run. It needs a run that closes at least 10 trades.
          </p>
        ) : null}
    </div>
  );
}

export function PlaceboResults({ result: response, stale }: { result: StrategyBuilderPlaceboResponse; stale: boolean }) {
  const result = response.result ?? null;
  const headline = useMemo(() => placeboHeadline(response), [response]);
  const rows = useMemo(() => (result ? buildPlaceboRows(result) : []), [result]);
  const chart = useMemo(() => (result ? buildPlaceboHistogram(result) : null), [result]);
  const columns = useMemo<DenseDataTableColumn<PlaceboRow>[]>(() => [
    { id: "figure", label: "Figure", rowHeader: true, render: (row) => <span className="whitespace-normal">{row.label}</span> },
    { id: "value", label: "Value", numeric: true, render: (row) => <span className="whitespace-nowrap">{row.value}</span> },
    { id: "note", label: "What it is", render: (row) => <span className="whitespace-normal">{row.note}</span> }
  ], []);

  return (
    <div className="min-w-0 space-y-4 [contain:inline-size]" data-testid="strategy-builder-placebo-results">
      <StudyNotices subject="placebo comparison" error={response.error} validation={response.validation} completed={result !== null} stale={stale}
        warnings={response.warnings} staleTitle="Comparison inputs have changed" staleDetail={PLACEBO_STALE_DETAIL} />
      {result && headline ? (
        <>
          <div data-testid="strategy-builder-placebo-headline">
            <Callout tone={headline.tone} title={headline.title}><span className="text-foreground">{headline.text}</span></Callout>
          </div>
          <DenseDataTable ariaLabel="Actual timing against random timing" columns={columns} rows={rows} getRowId={(row) => row.id}
            maxVisibleRows={null} emptyText="The comparison returned no figures." />
          {chart ? (
            <ChartCard title="Random-timing draws by mean return per trade"
              subtitle={`${formatCount(result.draws)} draws; the dashed line is their mean and the solid line the actual ${formatPlaceboReturn(result.actualMeanReturn)}`}
              height={240}>
              <Histogram ariaLabel="Random-timing draws by mean return per trade" ariaDescription={chart.description}
                accessibleData={chart.accessibleData} bins={chart.bins} mean={chart.mean} reference={chart.reference} signed={false}
                valueFmt={(value) => formatPlaceboReturn(value)} countFmt={(count) => formatCount(count)} />
            </ChartCard>
          ) : null}
          <p className="text-sm leading-6 text-foreground" data-testid="strategy-builder-placebo-limits">{PLACEBO_LIMITS}</p>
          {response.method && response.method.length > 0 ? (
            <details className="text-xs leading-5 text-muted-foreground">
              <summary className="cursor-pointer font-medium text-foreground">How these figures are worked out</summary>
              <ul className="mt-1 list-disc space-y-0.5 pl-5">
                {response.method.map((line, index) => <li key={`${index}-${line}`}>{line}</li>)}
              </ul>
            </details>
          ) : null}
        </>
      ) : null}
    </div>
  );
}
