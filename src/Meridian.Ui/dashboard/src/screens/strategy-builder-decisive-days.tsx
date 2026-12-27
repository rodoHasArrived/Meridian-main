// "Which days mattered?" inside one pair of the source comparison: the first source's backtest rerun
// once per disputed day, reading that day from the other source. Records nothing.
import { useId, useMemo, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Callout } from "@/components/ui/callout";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import type { StrategyBuilderDecisiveDay, StrategyBuilderDecisiveDaysResponse } from "@/types";
import {
  daysHeadline,
  describeDayChange,
  describeDayPrices,
  differenceParts,
  MAX_TESTED_DAYS,
  type DifferencePart
} from "@/screens/strategy-builder-decisive-days.view-model";
import { NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import { DatasetScope } from "@/screens/strategy-builder-source-impact";
import { signedExact } from "@/screens/strategy-builder-source-study.view-model";
import type { StrategyBuilderStudiesState } from "@/screens/strategy-builder-studies.state";
import { RequestError, StudyForm, StudyRunRow } from "@/screens/strategy-builder-study-form";
import { StudyNotices } from "@/screens/strategy-builder-study-results";

export type DisputedDaysStudy = Pick<StrategyBuilderStudiesState, "decisiveDays" | "runDecisiveDays" | "running" | "sharedBlocker">;

export function DisputedDays({ first, second, comparisonStale, study }: {
  first: string;
  second: string;
  /** The comparison's inputs changed, so its disputed days may no longer be these. */
  comparisonStale: boolean;
  study: DisputedDaysStudy;
}) {
  const id = useId();
  const [baseSource, setBaseSource] = useState(first);
  const { decisiveDays, running, sharedBlocker } = study;
  // The Builder keeps one result; another pair's result or failure must not appear here.
  const mine = decisiveDays.pair !== null && decisiveDays.pair.includes(first) && decisiveDays.pair.includes(second);
  const blocker = sharedBlocker ?? (comparisonStale ? "Run the source comparison again first." : null);
  return (
    <section aria-labelledby={`${id}-title`} className="min-w-0 space-y-3 border-t border-border/70 pt-3">
      <h5 id={`${id}-title`} className="text-sm font-semibold text-foreground">Which days mattered?</h5>
      <p className="text-sm leading-6 text-muted-foreground">
        Runs the backtest again once per disputed day, with only that day's prices taken from the other source.
      </p>
      <StudyForm label={`Test disputed days, ${first} and ${second}`} blocker={blocker}
        onRun={() => study.runDecisiveDays(baseSource, baseSource === first ? second : first)}>
        <label className="block max-w-md text-sm">Start from
          <Select value={baseSource} onChange={(event) => setBaseSource(event.target.value)}>
            <option value={first}>{first}</option>
            <option value={second}>{second}</option>
          </Select>
        </label>
        <StudyRunRow label="Test each disputed day" busyLabel="Testing days" running={mine && running === "decisiveDays"} blocker={blocker}
          plan={`One backtest per disputed day, at most ${MAX_TESTED_DAYS} days`} />
      </StudyForm>
      {mine ? <>
        <RequestError title="The disputed days could not be tested" error={decisiveDays.error} />
        {decisiveDays.result ? <DisputedDaysResults result={decisiveDays.result} stale={decisiveDays.stale} /> : null}
      </> : null}
    </section>
  );
}

export function DisputedDaysResults({ result, stale }: { result: StrategyBuilderDecisiveDaysResponse; stale: boolean }) {
  const completed = Array.isArray(result.days);
  const days = result.days ?? [];
  const headline = daysHeadline(result);
  const base = result.baseSource ?? NOT_AVAILABLE;
  const other = result.otherSource ?? NOT_AVAILABLE;
  const dayColumns = useMemo<DenseDataTableColumn<StrategyBuilderDecisiveDay>[]>(() => [
    { id: "day", label: "Day", rowHeader: true, sortValue: (row) => row.date, render: (row) => <LocalDateText value={row.date} /> },
    { id: "prices", label: "Prices that day", render: (row) => <span className="whitespace-normal">{describeDayPrices(row, base, other)}</span> },
    { id: "change", label: "What changed", render: (row) => <span className="whitespace-normal">{describeDayChange(row)}</span> },
    { id: "netPnl", label: "Net P&L with that day replaced", numeric: true, sortValue: (row) => row.netPnl, render: (row) => row.netPnl == null ? NOT_AVAILABLE : signedExact(row.netPnl) },
    { id: "effect", label: "Effect", numeric: true, sortValue: (row) => row.effect, render: (row) => row.effect == null ? NOT_AVAILABLE : signedExact(row.effect) },
    { id: "sign", label: "Changes sign", render: (row) => row.netPnlSignDiffers == null ? NOT_AVAILABLE : row.netPnlSignDiffers ? "Yes" : "No" }
  ], [base, other]);
  const partColumns = useMemo<DenseDataTableColumn<DifferencePart>[]>(() => [
    { id: "part", label: "Part of the difference", rowHeader: true, render: (row) => row.label },
    { id: "amount", label: "Net P&L", numeric: true, render: (row) => row.amount == null ? NOT_AVAILABLE : signedExact(row.amount) },
    { id: "detail", label: "What it covers", render: (row) => <span className="whitespace-normal">{row.detail}</span> }
  ], []);

  return (
    <div className="min-w-0 space-y-3" data-testid="strategy-builder-disputed-days-results">
      <StudyNotices subject="disputed-day test" error={result.error} validation={result.validation} completed={completed} stale={stale}
        staleTitle="Comparison inputs have changed" staleDetail="Run the source comparison again, then test the days again."
        warnings={result.warnings} />
      {completed ? <>
        <Callout tone={headline.tone} title={headline.title}>
          <span className="text-foreground">This shows which prices the result depends on. It does not show which source is right.</span>
        </Callout>
        {days.length > 0 ? (
          <DenseDataTable ariaLabel={`Effect of each disputed day, starting from ${base}`} columns={dayColumns} rows={days}
            getRowId={(row) => row.date} emptyText="No disputed days." />
        ) : null}
        <DenseDataTable ariaLabel={`Where the difference between ${base} and ${other} comes from`} columns={partColumns} rows={differenceParts(result)}
          getRowId={(row) => row.id} emptyText="Not available." />
        <DatasetScope identity={result.datasetIdentity} />
      </> : null}
    </div>
  );
}
