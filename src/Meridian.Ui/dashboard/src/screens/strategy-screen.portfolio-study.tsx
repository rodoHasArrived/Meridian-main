import { useEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { ChartCard, EquityCurve } from "@/components/charts";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { useSelectionCompare, type CompareItem } from "@/components/charts/SelectionCompare";
import { Button } from "@/components/ui/button";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { StatusBadge } from "@/design-system/status";
import { apiPostJson } from "@/lib/api";
import { formatCurrencyAmount, formatDecimal, formatRatioAsPercent, VALUE_STATE_LABELS } from "@/lib/format";
import { workstationRunPortfolioStudyEndpoint } from "@/lib/workstation-endpoints.strategy-lifecycle";
import type {
  StrategyRunPortfolioMember,
  StrategyRunPortfolioPair,
  StrategyRunPortfolioReading,
  StrategyRunPortfolioStudy,
  StrategyRunPortfolioStudyRequest
} from "@/types";

const RUN_COLORS = [
  "var(--chart-secondary, #606870)",
  "var(--chart-crosshair, #C56343)",
  "var(--chart-primary, #29323A)",
  "var(--chart-drawdown, #B54B42)",
  "var(--chart-axis, #606870)",
  "var(--chart-border, #AAA49A)"
];

/** Rows kept in the chart's accessible table; a longer series is sampled evenly. */
const MAX_ACCESSIBLE_ROWS = 60;

const READINGS: Record<StrategyRunPortfolioReading, { label: string; severity: "success" | "warning" | "neutral" }> = {
  measured: { label: "Measured", severity: "success" },
  "small-sample": { label: "Small sample", severity: "warning" },
  unavailable: { label: VALUE_STATE_LABELS.unavailable, severity: "neutral" }
};

/** Parses an optional amount field. Blank is "not given"; anything else must be a positive number. */
export function parseOptionalAmount(text: string): { value: number | null; error: string | null } {
  const trimmed = text.trim().replace(/,/g, "");
  if (!trimmed) return { value: null, error: null };
  const value = Number(trimmed);
  return Number.isFinite(value) && value > 0
    ? { value, error: null }
    : { value: null, error: "Enter an amount greater than zero, or leave it blank." };
}

export function formatCorrelation(value: number | null | undefined): string {
  return typeof value === "number" && Number.isFinite(value) ? formatDecimal(value, 2) : VALUE_STATE_LABELS.unavailable;
}

function money(value: number | null | undefined, currency: string | null) {
  return formatCurrencyAmount(value ?? null, currency);
}

function share(value: number | null | undefined) {
  return formatRatioAsPercent(value ?? null, { maximumFractionDigits: 1 });
}

/** The chart model: the combined line first, then each run. Null below two dates. */
export function buildPortfolioStudyChart(study: Pick<StrategyRunPortfolioStudy, "equity" | "runs">, titleFor: (runId: string) => string) {
  const equity = (study.equity ?? []).filter((point) => Number.isFinite(point.combined));
  if (equity.length < 2) return null;
  const labels = (study.runs ?? []).map((run) => titleFor(run.runId));
  const step = Math.max(1, Math.ceil(equity.length / MAX_ACCESSIBLE_ROWS));
  const sampled = equity.filter((_, index) => index % step === 0 || index === equity.length - 1);
  const first = equity[0]!;
  const last = equity[equity.length - 1]!;
  return {
    labels: equity.map((point) => point.date),
    series: [
      { label: "Combined", points: equity.map((point) => point.combined) },
      ...labels.map((label, index) => ({ label, points: equity.map((point) => point.runValues[index] ?? 0) }))
    ],
    description: `Combined value from ${formatDecimal(first.combined, 2)} on ${first.date} to ${formatDecimal(last.combined, 2)} on ${last.date}, with each run's value beneath it.`,
    accessibleData: {
      caption: step > 1 ? `Combined and run values, every ${step} dates` : "Combined and run values by date",
      columns: ["Date", "Combined", ...labels],
      rows: sampled.map((point) => [point.date, formatDecimal(point.combined, 2), ...labels.map((_, index) => formatDecimal(point.runValues[index], 2))])
    }
  };
}

function RunItem({ run, title, currency }: { run: StrategyRunPortfolioMember; title: string; currency: string | null }) {
  return (
    <li aria-label={title} className="space-y-1 rounded border border-border p-2">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <span className="font-medium">{title}</span>
        <span className="text-muted-foreground">{run.runMode}</span>
      </div>
      <dl className="grid grid-cols-2 gap-x-3 gap-y-1 sm:grid-cols-6">
        <div><dt className="text-muted-foreground">Share at start</dt><dd className="tabular-nums">{share(run.startWeight)}</dd></div>
        <div><dt className="text-muted-foreground">Return</dt><dd className="tabular-nums">{formatRatioAsPercent(run.return, { signed: true, maximumFractionDigits: 2 })}</dd></div>
        <div><dt className="text-muted-foreground">Largest fall</dt><dd className="tabular-nums">{money(run.maxDrawdownAmount, currency)}</dd></div>
        <div><dt className="text-muted-foreground">Share of risk</dt><dd className="tabular-nums">{share(run.riskShare)}</dd></div>
        <div><dt className="text-muted-foreground">Most cash drawn</dt><dd className="tabular-nums">{money(run.peakCashDrawn, currency)}</dd></div>
        <div><dt className="text-muted-foreground">Dates carried</dt><dd className="tabular-nums">{run.carriedDates}</dd></div>
      </dl>
      <p>{run.detail}</p>
    </li>
  );
}

function WithoutEachRun({ study, titleFor }: { study: StrategyRunPortfolioStudy; titleFor: (runId: string) => string }) {
  const combined = study.combined;
  const rows = study.runs.filter((run) => run.without);
  if (!combined || rows.length === 0) return null;
  const currency = study.currency;
  const against = (value: number, whole: number) => {
    const change = value - whole;
    return `${money(value, currency)} (${change === 0 ? "no change" : `${money(Math.abs(change), currency)} ${change > 0 ? "more" : "less"}`})`;
  };
  const columns: DenseDataTableColumn<StrategyRunPortfolioMember>[] = [
    { id: "run", label: "Left out", rowHeader: true, render: (run) => titleFor(run.runId) },
    { id: "gain", label: "Gain or loss of the rest", numeric: true, render: (run) => against(run.without!.netChange, combined.netChange) },
    { id: "fall", label: "Largest fall of the rest", numeric: true, render: (run) => against(run.without!.maxDrawdownAmount, combined.maxDrawdownAmount) },
    { id: "cash", label: "Most cash drawn by the rest", numeric: true, render: (run) => money(run.without!.peakCashDrawn, currency) }
  ];
  if (rows.some((run) => run.without!.datesOverSharedCash !== null))
    columns.push({ id: "over", label: "Dates over shared cash", numeric: true, render: (run) => run.without!.datesOverSharedCash ?? VALUE_STATE_LABELS.unavailable });
  return (
    <section aria-label="Without each run" className="min-w-0 space-y-1">
      <h5 className="font-medium">Without each run</h5>
      <DenseDataTable ariaLabel="Result of the other runs when one is left out" columns={columns} rows={rows} getRowId={(run) => run.runId} emptyText="No run to leave out." />
      <p className="text-muted-foreground">Compared with all the runs together. The others are read exactly as they ran: they are not given the capital of the run left out. This describes the past dates only.</p>
    </section>
  );
}

function PairItem({ pair, titleFor }: { pair: StrategyRunPortfolioPair; titleFor: (runId: string) => string }) {
  const reading = READINGS[pair.reading] ?? READINGS.unavailable;
  const names = `${titleFor(pair.firstRunId)} and ${titleFor(pair.secondRunId)}`;
  return (
    <li aria-label={`${names}: correlation ${formatCorrelation(pair.correlation)}, ${reading.label}`} className="flex flex-wrap items-center justify-between gap-2 rounded border border-border p-2">
      <span>{names}</span>
      <span className="flex items-center gap-2">
        <span className="tabular-nums">{formatCorrelation(pair.correlation)}</span>
        <span className="text-muted-foreground">{pair.sharedReturns} shared returns, both fell on {pair.datesBothFell}</span>
        <StatusBadge status={reading.severity} label={reading.label} />
      </span>
    </li>
  );
}

function StudyResult({ study, titleFor }: { study: StrategyRunPortfolioStudy; titleFor: (runId: string) => string }) {
  const chart = useMemo(() => buildPortfolioStudyChart(study, titleFor), [study, titleFor]);
  const currency = study.currency;
  if (study.status !== "studied" || !study.combined) {
    return (
      <>
        <p role="status">{study.summary}</p>
        {study.runs?.some((run) => !run.usable)
          ? <ul aria-label="Runs that could not be added" className="list-disc space-y-1 pl-5">{study.runs.filter((run) => !run.usable).map((run) => <li key={run.runId}>{titleFor(run.runId)}: {run.detail}</li>)}</ul>
          : null}
      </>
    );
  }

  const combined = study.combined;
  return (
    <>
      <p role="status">{study.summary}</p>
      <dl aria-label="Combined result" className="grid grid-cols-2 gap-x-3 gap-y-1 sm:grid-cols-5">
        <div><dt className="text-muted-foreground">Start value</dt><dd className="tabular-nums">{money(combined.startValue, currency)}</dd></div>
        <div><dt className="text-muted-foreground">End value</dt><dd className="tabular-nums">{money(combined.endValue, currency)}</dd></div>
        <div><dt className="text-muted-foreground">Return</dt><dd className="tabular-nums">{formatRatioAsPercent(combined.return, { signed: true, maximumFractionDigits: 2 })}</dd></div>
        <div><dt className="text-muted-foreground">Largest fall together</dt><dd className="tabular-nums">{money(combined.maxDrawdownAmount, currency)} ({share(combined.maxDrawdownFraction)})</dd></div>
        <div><dt className="text-muted-foreground">Sum of each run's largest fall</dt><dd className="tabular-nums">{money(combined.sumOfRunMaxDrawdowns, currency)}</dd></div>
      </dl>
      {study.empiricalTail ? (
        <section aria-label="Empirical interval tail" className="space-y-1">
          <h5 className="font-medium">Empirical fifth percentile of interval changes</h5>
          <p>
            {formatRatioAsPercent(study.empiricalTail.fifthPercentile, { signed: true, maximumFractionDigits: 2 })}
            {" — "}{study.empiricalTail.reading === "small-sample" ? "Small sample" : study.empiricalTail.reading === "measured" ? "Measured" : study.empiricalTail.observationCount < 20 ? "Unavailable (fewer than 20 valid intervals)" : "Unavailable (numerical result)"}
          </p>
          <p>{study.empiricalTail.observationCount} valid intervals; {study.empiricalTail.excludedCount} excluded.
            {study.empiricalTail.currencyExcludedCount != null && study.empiricalTail.currencyExcludedCount > 0
              ? ` ${study.empiricalTail.currencyExcludedCount} lacked consistent reporting-currency evidence.`
              : ""}
            {study.empiricalTail.minIntervalDays != null && study.empiricalTail.maxIntervalDays != null
              ? ` Valid interval lengths: ${study.empiricalTail.minIntervalDays}–${study.empiricalTail.maxIntervalDays} calendar days.`
              : ""}
          </p>
          <p className="text-muted-foreground">Unadjusted observed combined value changes; every run must have its own value and the common reporting currency at both adjacent grid dates and the previous combined value must be positive. No currency conversion is applied. Intervals can be irregular, not daily or annualized. Not cash-flow adjusted, a forecast, VaR, or a risk or trading control.</p>
        </section>
      ) : null}
      {chart ? (
        <ChartCard title="Combined value and each run" subtitle="Runs as retained or as allocated; the combined line is their sum" height={240}>
          <EquityCurve
            ariaLabel="Combined value and each run by date"
            ariaDescription={chart.description}
            accessibleData={chart.accessibleData}
            series={chart.series.map((line, index) => ({
              label: line.label,
              color: index === 0 ? "var(--chart-equity, #2E7655)" : RUN_COLORS[(index - 1) % RUN_COLORS.length]!,
              points: line.points,
              dashed: index > 0,
              area: false
            }))}
            labels={chart.labels}
            valueFmt={(value) => formatDecimal(value, 0)}
            fill={false}
          />
        </ChartCard>
      ) : null}
      <ul aria-label="Each run in the study" className="space-y-2">{study.runs.map((run) => <RunItem key={run.runId} run={run} title={titleFor(run.runId)} currency={currency} />)}</ul>
      <WithoutEachRun study={study} titleFor={titleFor} />
      {study.pairs?.length
        ? <ul aria-label="How the runs moved together" className="space-y-2">{study.pairs.map((pair) => <PairItem key={`${pair.firstRunId}|${pair.secondRunId}`} pair={pair} titleFor={titleFor} />)}</ul>
        : null}
      {study.cash ? (
        <section aria-label="Cash drawn on the same dates" className="space-y-1">
          <h5 className="font-medium">Cash drawn on the same dates</h5>
          <p>{study.cash.detail}</p>
          {study.cash.reading === "measured" && study.cash.sharedCash === null
            ? <p className="text-muted-foreground">Enter shared cash above to count the dates the runs together drew more than it.</p>
            : null}
        </section>
      ) : null}
      <section aria-label="Symbols held by more than one run" className="space-y-1">
        <h5 className="font-medium">Symbols held by more than one run</h5>
        {study.symbolOverlaps?.length ? (
          <>
            <ul className="space-y-1">
              {study.symbolOverlaps.map((overlap) => (
                <li key={overlap.symbol}>
                  <span className="font-medium">{overlap.symbol}</span>: {overlap.runIds.map(titleFor).join(", ")} on {overlap.datesHeldTogether} date(s) from {overlap.firstDate} to {overlap.lastDate}
                  {overlap.datesOpposed > 0 ? `; long in one and short in another on ${overlap.datesOpposed}` : ""}.
                </li>
              ))}
            </ul>
            {study.symbolOverlapCount > study.symbolOverlaps.length
              ? <p className="text-muted-foreground">Showing {study.symbolOverlaps.length} of {study.symbolOverlapCount} symbols, most frequent first.</p>
              : null}
          </>
        ) : <p>No symbol was held by two of these runs on the same date.</p>}
      </section>
      {study.notes?.length ? <ul aria-label="Study notes" className="list-disc space-y-1 pl-5">{study.notes.map((note) => <li key={note}>{note}</li>)}</ul> : null}
      {study.method ? <TechnicalDetails label="How this is measured"><p className="leading-5">{study.method}</p></TechnicalDetails> : null}
    </>
  );
}

/**
 * Reads the runs ticked for the equity-path chart as one portfolio. It must be rendered inside
 * the equity-path SelectionCompareProvider, whose set it reads. Nothing is requested until the
 * operator asks, and a result is dropped as soon as the set or an input changes.
 */
export function StrategyRunPortfolioStudyPanel() {
  const { items } = useSelectionCompare();
  const [sharedCashText, setSharedCashText] = useState("");
  const [capitalText, setCapitalText] = useState<Record<string, string>>({});
  const [study, setStudy] = useState<StrategyRunPortfolioStudy | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const request = useRef<AbortController | null>(null);
  const setKey = items.map((item) => item.id).join("|");

  useEffect(() => {
    request.current?.abort();
    setStudy(null); setError(null); setLoading(false);
  }, [setKey, sharedCashText, capitalText]);
  useEffect(() => () => request.current?.abort(), []);

  const titles = useMemo(() => new Map(items.map((item: CompareItem) => [item.id, item.title])), [items]);
  const titleFor = useMemo(() => (runId: string) => titles.get(runId) ?? runId, [titles]);
  const sharedCash = parseOptionalAmount(sharedCashText);
  const capitals = items.map((item) => ({ id: item.id, title: item.title, parsed: parseOptionalAmount(capitalText[item.id] ?? "") }));
  const inputError = sharedCash.error ?? capitals.find((capital) => capital.parsed.error)?.parsed.error ?? null;

  if (items.length < 2) return null;

  function submit(event: FormEvent) {
    event.preventDefault();
    if (inputError || loading) return;
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    const body: StrategyRunPortfolioStudyRequest = {
      runIds: items.map((item) => item.id),
      allocations: capitals.flatMap((capital) => capital.parsed.value === null ? [] : [{ runId: capital.id, capital: capital.parsed.value }]),
      sharedCash: sharedCash.value
    };
    setLoading(true); setError(null); setStudy(null);
    void apiPostJson<StrategyRunPortfolioStudy>(workstationRunPortfolioStudyEndpoint(), body, { signal: controller.signal, allowDevelopmentFallback: false })
      .then((next) => { if (!controller.signal.aborted) { setStudy(next); setLoading(false); } })
      .catch((failure: unknown) => {
        if (controller.signal.aborted) return;
        const reason = failure instanceof Error && failure.message.trim() ? failure.message.trim().replace(/[.\s]+$/, "") : "the service gave no reason";
        setError(`The runs could not be added together: ${reason}.`);
        setLoading(false);
      });
  }

  return (
    <section className="my-4 space-y-3 rounded border border-border p-3 text-xs" aria-label="Runs read as one portfolio">
      <h4 className="font-semibold">Read the charted runs as one portfolio</h4>
      <p className="text-muted-foreground">
        Adds the daily values the {items.length} runs retained, over the dates they share. Nothing is simulated again, no cash is reserved and no order is created.
      </p>
      <form onSubmit={submit} className="space-y-2" aria-label="Portfolio study inputs">
        <div className="grid gap-2 sm:grid-cols-3">
          <label className="space-y-1">
            <span className="block">Shared cash (optional)</span>
            <input
              className="h-8 w-full rounded border border-border bg-background px-2 tabular-nums"
              inputMode="decimal"
              value={sharedCashText}
              onChange={(event) => setSharedCashText(event.target.value)}
              aria-describedby="portfolio-study-shared-cash-help"
            />
            <span id="portfolio-study-shared-cash-help" className="block text-muted-foreground">Cash the runs would share. Leave blank to see only how much they drew together.</span>
          </label>
          {capitals.map((capital) => (
            <label key={capital.id} className="space-y-1">
              <span className="block">Capital for {capital.title} (optional)</span>
              <input
                className="h-8 w-full rounded border border-border bg-background px-2 tabular-nums"
                inputMode="decimal"
                value={capitalText[capital.id] ?? ""}
                onChange={(event) => setCapitalText((current) => ({ ...current, [capital.id]: event.target.value }))}
                placeholder="As it ran"
              />
            </label>
          ))}
        </div>
        {inputError ? <p role="alert">{inputError}</p> : null}
        <Button type="submit" size="sm" disabled={Boolean(inputError) || loading}>
          {loading ? "Adding the runs…" : `Add ${items.length} runs together`}
        </Button>
      </form>
      {error ? <p role="alert">{error}</p> : null}
      {loading ? <p role="status">Adding the runs together…</p> : null}
      {study ? <StudyResult study={study} titleFor={titleFor} /> : null}
    </section>
  );
}
