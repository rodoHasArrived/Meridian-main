// Discovery: screen the instruments Meridian holds daily bars for on typed criteria as of a date,
// rank the shortlist with every term's contribution shown, compare ticked candidates, keep screens
// to rerun, and freeze a shortlist as a research population to backtest with the definition in
// the editor. Research only: nothing here places, stages or authorises an order.
import { useId, useMemo, useState } from "react";
import { Bell, BellOff, Briefcase, CheckCheck, Compass, Layers, Play, Save, Snowflake, Trash2 } from "lucide-react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { TextArea } from "@/components/ui/text-area";
import { formatCurrencyAmount, formatNumber, formatQuantity, VALUE_STATE_LABELS } from "@/lib/format";
import type {
  EdgarReportingPeriod,
  StrategyBuilderDiscoveryCompareSeries,
  StrategyBuilderDiscoveryComparison,
  StrategyBuilderDiscoveryMembershipChange,
  StrategyBuilderDiscoveryMetric,
  StrategyBuilderDiscoveryPortfolioRow,
  StrategyBuilderDiscoveryResponse,
  StrategyBuilderDiscoveryRow,
  StrategyBuilderDiscoveryStabilityRow,
  StrategyBuilderResearchPopulation
} from "@/types";
import type { StrategyBuilderDiscoveryState } from "@/screens/strategy-builder-discovery.state";
import {
  buildGrowthChart,
  comparable,
  describeRun,
  DISCOVERY_METRICS,
  EARNINGS_PER_SHARE_CONCEPTS,
  factDefaults,
  formatMetricValue,
  formatShare,
  fundamentalKey,
  fundamentalLabel,
  HOLDING_MATCH_LABELS,
  MAX_COMPARED,
  metricLabel,
  metricOption,
  REPORTED_FACT_PRESETS,
  REPORTING_PERIOD_LABELS,
  type ReportedFactDraft,
  runsAwaitingReview,
  STABILITY_LABELS,
  STATUS_LABELS
} from "@/screens/strategy-builder-discovery.view-model";
import { PopulationReadinessPanel } from "@/screens/strategy-builder-population-readiness";

const DISCOVERY_NOTICE =
  "Screens read stored daily bars and the Security Master as of the date you choose. A ranking orders candidates by the metrics you weight; it is not an investment recommendation, and nothing here creates an order.";

// Full colours (not the bare HSL triples of --chart-n), applied through `style` so SVG resolves the variables.
const LINE_COLOURS = [1, 2, 3, 4, 5, 6].map((n) => `var(--chart-series-${n})`);

/** A number with exactly `digits` decimals, through the shared formatter. */
function fixed(value: number, digits: number): string {
  return formatNumber(value, { minimumFractionDigits: digits, maximumFractionDigits: digits, useGrouping: false });
}

function Labelled({ id, label, children }: { id: string; label: string; children: React.ReactNode }) {
  return (
    <div className="min-w-0">
      <label htmlFor={id} className="mb-1 block text-xs font-medium text-muted-foreground">{label}</label>
      {children}
    </div>
  );
}

export function StrategyBuilderDiscoveryPanel({ discovery }: { discovery: StrategyBuilderDiscoveryState }) {
  const id = useId();
  const { form, update, plan, activity, notice, result } = discovery;
  const [name, setName] = useState("");
  return (
    <Card data-testid="strategy-builder-discovery">
      <CardHeader>
        <CardTitle className="flex items-center gap-2"><Compass className="h-5 w-5 text-primary" aria-hidden="true" />Discovery</CardTitle>
        <CardDescription>Find candidates to research: screen stored instruments on criteria you set, compare them, and freeze a shortlist as a research population.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <Callout tone="info" title="Analysis, not advice">{DISCOVERY_NOTICE}</Callout>

        <fieldset className="grid min-w-0 gap-3 rounded-[var(--radius-card)] border border-border/70 p-3 md:grid-cols-2">
          <legend className="px-1 text-sm font-semibold text-foreground">Universe and date</legend>
          <div className="min-w-0 space-y-2 md:col-span-2">
            <label htmlFor={`${id}-symbols`} className="block text-xs font-medium text-muted-foreground">Symbols</label>
            <TextArea id={`${id}-symbols`} rows={2} className="font-mono" spellCheck={false} value={form.symbolsText} disabled={form.allStoredSymbols}
              placeholder="AAA, BBB, CCC" onChange={(event) => update({ symbolsText: event.target.value })} />
            <Checkbox checked={form.allStoredSymbols} onCheckedChange={(checked) => update({ allStoredSymbols: checked })}
              label="Screen every symbol with stored bars in the year to the screen date" />
          </div>
          <Labelled id={`${id}-asof`} label="Screen as of">
            <Input id={`${id}-asof`} type="date" value={form.asOf} onChange={(event) => update({ asOf: event.target.value })} />
          </Labelled>
          <Labelled id={`${id}-basis`} label="Prices">
            <Select id={`${id}-basis`} value={form.priceBasis} onChange={(event) => update({ priceBasis: event.target.value as typeof form.priceBasis })}>
              <option value="AsTraded">As traded (raw bars only)</option>
              <option value="Adjusted">Adjusted (fully adjusted bars only)</option>
            </Select>
          </Labelled>
          <Labelled id={`${id}-source`} label="Bar source (required where an instrument has several)">
            <Input id={`${id}-source`} className="font-mono" value={form.barSource} placeholder="Any single source"
              onChange={(event) => update({ barSource: event.target.value })} />
          </Labelled>
          <Labelled id={`${id}-missing`} label="When a criterion cannot be evaluated">
            <Select id={`${id}-missing`} value={form.missingData} onChange={(event) => update({ missingData: event.target.value as typeof form.missingData })}>
              <option value="Exclude">Leave the candidate off the shortlist</option>
              <option value="KeepAsUnverified">Shortlist it, marked unverified</option>
            </Select>
          </Labelled>
        </fieldset>

        <CriteriaEditor discovery={discovery} />
        <RankingEditor discovery={discovery} />

        <fieldset className="grid min-w-0 gap-3 rounded-[var(--radius-card)] border border-border/70 p-3 md:grid-cols-3">
          <legend className="px-1 text-sm font-semibold text-foreground">Restrictions (flagged, never acted on)</legend>
          <Labelled id={`${id}-ccy`} label="Permitted currencies">
            <Input id={`${id}-ccy`} className="font-mono" value={form.permittedCurrencies} placeholder="USD"
              onChange={(event) => update({ permittedCurrencies: event.target.value })} />
          </Labelled>
          <Labelled id={`${id}-issuers`} label="Excluded issuers (one per line)">
            <TextArea id={`${id}-issuers`} rows={1} value={form.excludedIssuers} onChange={(event) => update({ excludedIssuers: event.target.value })} />
          </Labelled>
          <Labelled id={`${id}-held`} label="Excluded symbols, e.g. already held">
            <Input id={`${id}-held`} className="font-mono" value={form.excludedSymbols} onChange={(event) => update({ excludedSymbols: event.target.value })} />
          </Labelled>
        </fieldset>

        <div className="flex flex-wrap items-center gap-3">
          <Button type="button" busy={activity === "screening"} busyLabel="Screening" disabled={!plan.ok || activity !== null}
            disabledReason={plan.ok === false ? plan.error : activity ? "Wait for the current request to finish." : null} onClick={discovery.screen}>
            <Play className="h-4 w-4" aria-hidden="true" /><span className="ml-1.5">Run screen</span>
          </Button>
          {plan.ok === false ? <span className="text-sm text-warning">{plan.error}</span> : null}
        </div>
        <div aria-live="polite">
          {notice ? <p role={notice.tone === "danger" ? "alert" : "status"} className={notice.tone === "danger" ? "text-sm text-danger" : "text-sm text-muted-foreground"}>{notice.text}</p> : null}
        </div>

        {result ? (
          <>
            <ScreenResult result={result} discovery={discovery} />
            <div className="flex flex-wrap items-end gap-3">
              <Labelled id={`${id}-name`} label="Name">
                <Input id={`${id}-name`} value={name} placeholder="Momentum, large and liquid" onChange={(event) => setName(event.target.value)} />
              </Labelled>
              <Button type="button" variant="outline" busy={activity === "saving"} busyLabel="Saving" disabled={activity !== null} onClick={() => discovery.save(name)}>
                <Save className="h-4 w-4" aria-hidden="true" /><span className="ml-1.5">Save screen to rerun</span>
              </Button>
              <Button type="button" variant="outline" busy={activity === "freezing"} busyLabel="Freezing" disabled={activity !== null || (result.shortlist?.length ?? 0) === 0}
                disabledReason={(result.shortlist?.length ?? 0) === 0 ? "The screen shortlists nothing." : null} onClick={() => discovery.freeze(name)}>
                <Snowflake className="h-4 w-4" aria-hidden="true" /><span className="ml-1.5">Freeze shortlist as a research population</span>
              </Button>
              <Checkbox label="Cross-check each source when freezing" checked={discovery.crossCheckOnFreeze} onCheckedChange={discovery.setCrossCheckOnFreeze} />
            </div>
            {discovery.crossCheckOnFreeze ? (
              <p className="text-xs text-muted-foreground">
                The shortlist is also screened once per stored source{discovery.selectedSources.length >= 2 ? ` (${discovery.selectedSources.join(", ")})` : ""}, and each member's standing is kept with the population. Freezing is refused when there is only one source or a candidate cannot be read under some source. No source is chosen for you.
              </p>
            ) : null}
          </>
        ) : null}

        <SourceStability discovery={discovery} />
        <PortfolioContext discovery={discovery} />
        <Comparison discovery={discovery} />
        <SavedScreens discovery={discovery} />
        <Populations discovery={discovery} />
      </CardContent>
    </Card>
  );
}

function MetricSelect({ id, value, onChange, adjusted }: { id: string; value: StrategyBuilderDiscoveryMetric; onChange: (value: StrategyBuilderDiscoveryMetric) => void; adjusted: boolean }) {
  return (
    <Select id={id} value={value} onChange={(event) => onChange(event.target.value as StrategyBuilderDiscoveryMetric)}>
      {DISCOVERY_METRICS.map((option) => (
        <option key={option.value} value={option.value} disabled={adjusted && option.level}>{option.label}{option.level && adjusted ? " (as-traded only)" : ""}</option>
      ))}
    </Select>
  );
}

const FUNDAMENTAL_HELP: Partial<Record<StrategyBuilderDiscoveryMetric, string>> = {
  ReportedFact: "Read from the issuer's retained EDGAR filings: the latest period filed before the screen date, in the unit reported, with the filing shown beside each value. Not converted, not a valuation multiple.",
  ReportedGrowth: "The latest period filed before the screen date against the one that ended a year earlier, as most recently filed by then. A restated prior year is read as restated and says so. A zero or negative base has no growth.",
  ReportedRatio: "Two reported amounts in one unit for the same period, for example a net margin; or an amount over a balance at the period's end, for example a return on equity. A zero or negative denominator, or a concept the issuer did not report, leaves the ratio unavailable.",
  EarningsYield: "Last fiscal year's reported earnings per share over the latest as-traded close. Unavailable for issuers with several common share classes, other currencies, forms other than 10-K, and where a split or similar action is recorded since the fiscal year ended. Not a forecast."
};

/** Which issuer-reported values a fundamental term reads: concept, unit and period shape, nothing converted. */
function ReportedFactFields({ id, metric, draft, onChange }: { id: string; metric: StrategyBuilderDiscoveryMetric; draft: ReportedFactDraft; onChange: (patch: Partial<ReportedFactDraft>) => void }) {
  const listId = `${id}-concepts`;
  if (metric === "EarningsYield") {
    return (
      <div className="grid min-w-0 gap-2 rounded-[var(--radius-button)] bg-muted/40 p-2 sm:grid-cols-2" data-testid="discovery-reported-fact">
        <Labelled id={`${id}-concept`} label="Earnings per share">
          <Select id={`${id}-concept`} value={draft.concept} onChange={(event) => onChange({ concept: event.target.value })}>
            {EARNINGS_PER_SHARE_CONCEPTS.map((item) => <option key={item.concept} value={item.concept}>{item.label}</option>)}
          </Select>
        </Labelled>
        <Labelled id={`${id}-unit`} label="Reported unit">
          <Input id={`${id}-unit`} className="font-mono" value={draft.unit} onChange={(event) => onChange({ unit: event.target.value })} />
        </Labelled>
        <p className="text-xs leading-5 text-muted-foreground sm:col-span-2">{FUNDAMENTAL_HELP[metric]}</p>
      </div>
    );
  }
  return (
    <div className="grid min-w-0 gap-2 rounded-[var(--radius-button)] bg-muted/40 p-2 sm:grid-cols-3" data-testid="discovery-reported-fact">
      <Labelled id={`${id}-concept`} label="Reported concept (us-gaap)">
        <Input id={`${id}-concept`} className="font-mono" list={listId} value={draft.concept}
          onChange={(event) => {
            const preset = REPORTED_FACT_PRESETS.find((item) => item.concept === event.target.value);
            onChange(preset ? { concept: preset.concept, unit: preset.unit, period: preset.period } : { concept: event.target.value });
          }} />
        <datalist id={listId}>
          {REPORTED_FACT_PRESETS.map((preset) => <option key={preset.concept} value={preset.concept}>{preset.label}</option>)}
        </datalist>
      </Labelled>
      <Labelled id={`${id}-unit`} label="Reported unit">
        <Input id={`${id}-unit`} className="font-mono" value={draft.unit} onChange={(event) => onChange({ unit: event.target.value })} />
      </Labelled>
      <Labelled id={`${id}-period`} label="Period">
        <Select id={`${id}-period`} value={draft.period} onChange={(event) => onChange({ period: event.target.value as EdgarReportingPeriod })}>
          {(Object.keys(REPORTING_PERIOD_LABELS) as EdgarReportingPeriod[]).map((period) => <option key={period} value={period}>{REPORTING_PERIOD_LABELS[period]}</option>)}
        </Select>
      </Labelled>
      {metric === "ReportedRatio" ? (
        <>
          <Labelled id={`${id}-denominator`} label="Divided by (us-gaap)">
            <Input id={`${id}-denominator`} className="font-mono" list={listId} value={draft.denominatorConcept}
              onChange={(event) => {
                const preset = REPORTED_FACT_PRESETS.find((item) => item.concept === event.target.value);
                onChange({ denominatorConcept: event.target.value, ...(preset ? { denominatorIsBalance: preset.period === "Instant" } : {}) });
              }} />
          </Labelled>
          <div className="flex items-end sm:col-span-2">
            <Checkbox checked={draft.denominatorIsBalance} onCheckedChange={(checked) => onChange({ denominatorIsBalance: checked })}
              label="Divide by a balance at the period's end" />
          </div>
        </>
      ) : null}
      <p className="text-xs leading-5 text-muted-foreground sm:col-span-3">{FUNDAMENTAL_HELP[metric]}</p>
    </div>
  );
}

function CriteriaEditor({ discovery }: { discovery: StrategyBuilderDiscoveryState }) {
  const id = useId();
  const { form } = discovery;
  return (
    <fieldset className="min-w-0 space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3" data-testid="discovery-criteria">
      <legend className="px-1 text-sm font-semibold text-foreground">Criteria</legend>
      <p className="text-xs leading-5 text-muted-foreground">Percent metrics take percentages. Windows count stored bars ending on or before the screen date; a candidate with fewer bars is not evaluated on a shorter window.</p>
      {form.criteria.map((row, index) => {
        const option = metricOption(row.metric);
        const rowId = `${id}-${index}`;
        return (
          <div key={rowId} className="min-w-0 space-y-2">
          <div className="grid min-w-0 items-end gap-2 sm:grid-cols-2 lg:grid-cols-[minmax(0,2fr)_minmax(0,1.3fr)_repeat(4,minmax(0,1fr))_auto]">
            <Labelled id={`${rowId}-metric`} label="Metric"><MetricSelect id={`${rowId}-metric`} value={row.metric} adjusted={form.priceBasis === "Adjusted"} onChange={(metric) => discovery.updateCriterion(index, { metric, ...factDefaults(metric) })} /></Labelled>
            <Labelled id={`${rowId}-cmp`} label="Comparison">
              <Select id={`${rowId}-cmp`} value={row.comparison} onChange={(event) => discovery.updateCriterion(index, { comparison: event.target.value as StrategyBuilderDiscoveryComparison })}>
                <option value="AtLeast">At least</option>
                <option value="AtMost">At most</option>
                <option value="Between">Between</option>
              </Select>
            </Labelled>
            <Labelled id={`${rowId}-value`} label={option.fraction ? "Threshold %" : "Threshold"}>
              <Input id={`${rowId}-value`} inputMode="decimal" value={row.value} onChange={(event) => discovery.updateCriterion(index, { value: event.target.value })} />
            </Labelled>
            <Labelled id={`${rowId}-upper`} label="Upper">
              <Input id={`${rowId}-upper`} inputMode="decimal" value={row.upperValue} disabled={row.comparison !== "Between"} onChange={(event) => discovery.updateCriterion(index, { upperValue: event.target.value })} />
            </Labelled>
            <Labelled id={`${rowId}-window`} label="Window (bars)">
              <Input id={`${rowId}-window`} inputMode="numeric" value={row.window} disabled={!option.windowed} onChange={(event) => discovery.updateCriterion(index, { window: event.target.value })} />
            </Labelled>
            <Labelled id={`${rowId}-ccy`} label="Currency">
              <Input id={`${rowId}-ccy`} className="font-mono" value={row.currency} disabled={!option.currency} onChange={(event) => discovery.updateCriterion(index, { currency: event.target.value })} />
            </Labelled>
            <Button type="button" size="sm" variant="ghost" aria-label={`Remove criterion ${index + 1}`} onClick={() => discovery.removeCriterion(index)}>
              <Trash2 className="h-4 w-4" aria-hidden="true" />
            </Button>
          </div>
          {option.reported ? <ReportedFactFields id={`${rowId}-fact`} metric={row.metric} draft={row} onChange={(patch) => discovery.updateCriterion(index, patch)} /> : null}
          </div>
        );
      })}
      <Button type="button" size="sm" variant="outline" onClick={discovery.addCriterion}>Add criterion</Button>
    </fieldset>
  );
}

function RankingEditor({ discovery }: { discovery: StrategyBuilderDiscoveryState }) {
  const id = useId();
  const { form } = discovery;
  return (
    <fieldset className="min-w-0 space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3" data-testid="discovery-ranking">
      <legend className="px-1 text-sm font-semibold text-foreground">Ranking</legend>
      <p className="text-xs leading-5 text-muted-foreground">Each term scores a shortlisted candidate by where its value falls among the others (0 worst to 1 best), times the term's share of the weights. A candidate missing a ranked value stays unranked; it is never scored as zero.</p>
      {form.ranking.map((row, index) => {
        const option = metricOption(row.metric);
        const rowId = `${id}-${index}`;
        return (
          <div key={rowId} className="min-w-0 space-y-2">
          <div className="grid min-w-0 items-end gap-2 sm:grid-cols-2 lg:grid-cols-[minmax(0,2fr)_minmax(0,1.3fr)_repeat(3,minmax(0,1fr))_auto]">
            <Labelled id={`${rowId}-metric`} label="Metric"><MetricSelect id={`${rowId}-metric`} value={row.metric} adjusted={form.priceBasis === "Adjusted"} onChange={(metric) => discovery.updateRank(index, { metric, ...factDefaults(metric) })} /></Labelled>
            <Labelled id={`${rowId}-dir`} label="Prefer">
              <Select id={`${rowId}-dir`} value={row.direction} onChange={(event) => discovery.updateRank(index, { direction: event.target.value as typeof row.direction })}>
                <option value="HigherIsBetter">Higher</option>
                <option value="LowerIsBetter">Lower</option>
              </Select>
            </Labelled>
            <Labelled id={`${rowId}-weight`} label="Weight">
              <Input id={`${rowId}-weight`} inputMode="decimal" value={row.weight} onChange={(event) => discovery.updateRank(index, { weight: event.target.value })} />
            </Labelled>
            <Labelled id={`${rowId}-window`} label="Window (bars)">
              <Input id={`${rowId}-window`} inputMode="numeric" value={row.window} disabled={!option.windowed} onChange={(event) => discovery.updateRank(index, { window: event.target.value })} />
            </Labelled>
            <Labelled id={`${rowId}-ccy`} label="Currency">
              <Input id={`${rowId}-ccy`} className="font-mono" value={row.currency} disabled={!option.currency} onChange={(event) => discovery.updateRank(index, { currency: event.target.value })} />
            </Labelled>
            <Button type="button" size="sm" variant="ghost" aria-label={`Remove ranking term ${index + 1}`} onClick={() => discovery.removeRank(index)}>
              <Trash2 className="h-4 w-4" aria-hidden="true" />
            </Button>
          </div>
          {option.reported ? <ReportedFactFields id={`${rowId}-fact`} metric={row.metric} draft={row} onChange={(patch) => discovery.updateRank(index, patch)} /> : null}
          </div>
        );
      })}
      <Button type="button" size="sm" variant="outline" onClick={discovery.addRank}>Add ranking term</Button>
    </fieldset>
  );
}

function ScreenResult({ result, discovery }: { result: StrategyBuilderDiscoveryResponse; discovery: StrategyBuilderDiscoveryState }) {
  const rows = result.rows ?? [];
  const shortlisted = rows.filter((row) => row.shortlisted).length;
  const columns = useMemo(() => resultColumns(discovery), [discovery]);
  return (
    <section aria-label="Screen result" className="min-w-0 space-y-2" data-testid="discovery-result">
      <p role="status" className="text-sm text-foreground">
        {shortlisted} of {rows.length} candidates shortlisted as of <LocalDateText value={result.asOf} />, on {result.priceBasis === "AsTraded" ? "as-traded" : "adjusted"} prices.
        {result.complete ? "" : " Some candidates could not be read, so the result is incomplete."}
      </p>
      {(result.warnings ?? []).map((warning) => <p key={warning} className="text-xs leading-5 text-warning">{warning}</p>)}
      <DenseDataTable ariaLabel="Screened candidates" columns={columns} rows={rows} getRowId={(row) => row.identityKey}
        getRowAriaLabel={(row) => row.symbol} tableClassName="min-w-[720px]" maxVisibleRows={null} emptyText="No candidates were screened." />
      <details className="text-xs leading-5 text-muted-foreground">
        <summary>What these metrics cannot say</summary>
        <ul className="mt-1 list-disc pl-5">{(result.limitations ?? []).map((limitation) => <li key={limitation}>{limitation}</li>)}</ul>
        <p className="mt-1 font-mono">Criteria hash {result.criteriaHash}</p>
      </details>
    </section>
  );
}

function resultColumns(discovery: StrategyBuilderDiscoveryState): DenseDataTableColumn<StrategyBuilderDiscoveryRow>[] {
  const ticked = (row: StrategyBuilderDiscoveryRow) => discovery.selected.includes(row.symbol);
  return [
    {
      id: "compare", label: "", srLabel: "Compare",
      render: (row) => (
        <Checkbox checked={ticked(row)} disabled={!comparable(row) || (!ticked(row) && discovery.selected.length >= MAX_COMPARED)}
          aria-label={`Compare ${row.symbol}`} onCheckedChange={() => discovery.toggleSelected(row.symbol)} />
      )
    },
    { id: "rank", label: "Rank", numeric: true, render: (row) => row.rank.position ?? VALUE_STATE_LABELS.notApplicable },
    {
      id: "candidate", label: "Candidate", rowHeader: true,
      render: (row) => (
        <>
          <div className="font-mono font-semibold">{row.symbol}</div>
          <div className="text-xs text-muted-foreground">{row.name ?? (row.identity === "Unavailable" ? "Identified by symbol only" : "Not in the Security Master")}</div>
          <div className="text-xs text-muted-foreground">{[row.assetClass, row.currency, row.issuer].filter(Boolean).join(" · ")}</div>
        </>
      )
    },
    {
      id: "standing", label: "Standing",
      render: (row) => (
        <>
          <div className={row.shortlisted ? "font-semibold text-success" : "text-muted-foreground"}>{row.shortlisted ? (row.status === "Incomplete" ? "Shortlisted, unverified" : "Shortlisted") : STATUS_LABELS[row.status]}</div>
          {row.restrictions.map((restriction) => <div key={restriction} className="text-xs text-warning">Restricted: {restriction}</div>)}
        </>
      )
    },
    {
      id: "criteria", label: "Criteria",
      render: (row) => (
        <>
          <ul className="space-y-0.5 text-xs">
            {row.criteria.map((criterion) => (
              <li key={criterion.criterion} className={criterion.outcome === "Met" ? "text-foreground" : criterion.outcome === "NotMet" ? "text-danger" : "text-warning"}>
                {criterion.outcome === "Met" ? "Met" : criterion.outcome === "NotMet" ? "Not met" : "Unknown"}: {criterion.description}
                {criterion.reason ? ` — ${criterion.reason}` : ""}
                {criterion.evidence && criterion.outcome !== "Unknown" ? <div className="text-muted-foreground">Source: {criterion.evidence}</div> : null}
              </li>
            ))}
          </ul>
          <details className="mt-1 text-xs">
            <summary className="text-muted-foreground">Values</summary>
            <ul>{row.metrics.map((metric) => (
              <li key={metric.fact ? fundamentalKey(metric.metric, metric.fact) : `${metric.metric}-${metric.window}-${metric.unit}`} title={metric.basis ?? metric.unavailable ?? undefined}>
                {metricLabel(metric)}: {formatMetricValue(metric)}
                {metric.reported ? <div className="text-muted-foreground">{metric.basis ?? metric.unavailable}</div> : null}
              </li>
            ))}</ul>
          </details>
        </>
      )
    },
    {
      id: "score", label: "Score and why",
      render: (row) => row.rank.score !== null && row.rank.score !== undefined ? (
        <div className="text-xs">
          <div className="tabular-nums font-semibold">{fixed(row.rank.score, 3)}</div>
          <ul>{row.rank.contributions.map((term) => <li key={term.description}>{term.description}: {fixed(term.points, 3)} (percentile {fixed(term.percentile, 2)} × weight {fixed(term.weight, 2)})</li>)}</ul>
        </div>
      ) : <span className="text-xs text-muted-foreground">{row.rank.unranked ?? VALUE_STATE_LABELS.notApplicable}</span>
    },
    ...(discovery.stability ? [{
      id: "sources", label: "Across sources",
      render: (row: StrategyBuilderDiscoveryRow) => {
        const checked = discovery.stability?.rows?.find((item) => item.identityKey === row.identityKey && item.symbol === row.symbol);
        return checked
          ? <span className={checked.stability === "DependsOnSource" ? "text-xs font-semibold text-warning" : "text-xs"}>{STABILITY_LABELS[checked.stability]}</span>
          : <span className="text-xs text-muted-foreground">{VALUE_STATE_LABELS.notApplicable}</span>;
      }
    } satisfies DenseDataTableColumn<StrategyBuilderDiscoveryRow>] : []),
    ...(discovery.portfolio ? [{
      id: "portfolio", label: "Portfolio",
      render: (row: StrategyBuilderDiscoveryRow) => {
        const related = discovery.portfolio?.rows?.find((item) => item.symbol === row.symbol);
        if (!related) return <span className="text-xs text-muted-foreground">{VALUE_STATE_LABELS.notApplicable}</span>;
        return (
          <div className="text-xs">
            <div>{HOLDING_MATCH_LABELS[related.match]}</div>
            {related.flags.map((flag) => <div key={flag} className="text-warning">Flag: {flag}</div>)}
          </div>
        );
      }
    } satisfies DenseDataTableColumn<StrategyBuilderDiscoveryRow>] : []),
    {
      id: "data", label: "Data",
      render: (row) => (
        <div className="text-xs text-muted-foreground">
          <div>{row.quality.bars} bars{row.quality.lastBar ? ` to ${row.quality.lastBar}` : ""}{row.quality.sources.length ? ` · ${row.quality.sources.join(", ")}` : ""}</div>
          {row.quality.findings.map((finding) => <div key={finding} className="text-warning">{finding}</div>)}
        </div>
      )
    }
  ];
}

function Comparison({ discovery }: { discovery: StrategyBuilderDiscoveryState }) {
  const { selected, comparison, activity } = discovery;
  if (!discovery.result) return null;
  const chart = comparison?.series ? buildGrowthChart(comparison.series) : null;
  return (
    <section aria-label="Comparison" className="min-w-0 space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3" data-testid="discovery-comparison">
      <div className="flex flex-wrap items-center gap-3">
        <h3 className="text-sm font-semibold text-foreground">Compare side by side</h3>
        <span className="text-xs text-muted-foreground">{selected.length === 0 ? `Tick 2 to ${MAX_COMPARED} candidates above.` : `Ticked: ${selected.join(", ")}`}</span>
        <Button type="button" size="sm" variant="outline" busy={activity === "comparing"} busyLabel="Comparing" disabled={selected.length < 2 || activity !== null}
          disabledReason={selected.length < 2 ? "Tick at least two candidates." : null} onClick={discovery.compare}>
          Compare ticked candidates
        </Button>
      </div>
      {comparison ? (
        <>
          {(comparison.warnings ?? []).map((warning) => <p key={warning} className="text-xs leading-5 text-warning">{warning}</p>)}
          {chart && comparison.dates ? (
            <figure className="min-w-0">
              <svg viewBox={`-4 -4 ${chart.width + 8} ${chart.height + 8}`} className="h-56 w-full" role="img"
                aria-label={`Growth of 100 from ${comparison.dates[0]} to ${comparison.dates[comparison.dates.length - 1]}: ${chart.lines.map((line) => `${line.symbol} ends at ${fixed(line.last, 1)}`).join(", ")}`}>
                {chart.lines.map((line, index) => <polyline key={line.symbol} points={line.points} fill="none" strokeWidth={2} vectorEffect="non-scaling-stroke" style={{ stroke: LINE_COLOURS[index % LINE_COLOURS.length] }} />)}
              </svg>
              <figcaption className="flex flex-wrap gap-3 text-xs text-muted-foreground">
                {chart.lines.map((line, index) => <span key={line.symbol} style={{ color: LINE_COLOURS[index % LINE_COLOURS.length] }}>■ {line.symbol} {fixed(line.last, 1)}</span>)}
                <span>Growth of 100 over {comparison.dates.length} common dates, {comparison.dates[0]} to {comparison.dates[comparison.dates.length - 1]}; axis {fixed(chart.min, 1)} to {fixed(chart.max, 1)}.</span>
              </figcaption>
            </figure>
          ) : null}
          <DenseDataTable ariaLabel="Compared candidates" columns={COMPARE_COLUMNS} rows={comparison.series ?? []} getRowId={(series) => series.identityKey}
            maxVisibleRows={null} emptyText="Nothing was compared." />
          <FundamentalComparison series={comparison.series ?? []} />
        </>
      ) : null}
    </section>
  );
}

/** The screen's fundamental metrics for each compared candidate, with what each was worked out from. */
function FundamentalComparison({ series }: { series: StrategyBuilderDiscoveryCompareSeries[] }) {
  const terms = series.find((item) => item.fundamentals?.length)?.fundamentals ?? [];
  if (terms.length === 0) return null;
  const columns: DenseDataTableColumn<StrategyBuilderDiscoveryCompareSeries>[] = [
    { id: "candidate", label: "Candidate", rowHeader: true, render: (item) => <span className="font-mono">{item.symbol}{item.currency ? ` (${item.currency})` : ""}</span> },
    ...terms.map((term, index): DenseDataTableColumn<StrategyBuilderDiscoveryCompareSeries> => ({
      id: term.fact ? fundamentalKey(term.metric, term.fact) : `${term.metric}-${index}`,
      label: term.fact ? fundamentalLabel(term.metric, term.fact) : term.metric,
      render: (item) => {
        const value = item.fundamentals?.[index];
        if (!value) return VALUE_STATE_LABELS.unavailable;
        return (
          <div className="min-w-0 text-xs">
            <div className="tabular-nums text-sm font-semibold">{formatMetricValue(value)}</div>
            {value.reported ? <div className="text-muted-foreground">Period to <LocalDateText value={value.reported.periodEnd} /></div> : null}
            {value.unavailable ? <div className="text-warning">{value.unavailable}</div> : null}
            {value.basis ? (
              <details>
                <summary className="text-muted-foreground">How it was obtained</summary>
                <p className="leading-5 text-muted-foreground">{value.basis}</p>
              </details>
            ) : null}
          </div>
        );
      }
    }))
  ];
  return (
    <div className="min-w-0 space-y-1" data-testid="discovery-fundamental-comparison">
      <h4 className="text-xs font-semibold text-foreground">Fundamentals used by the screen</h4>
      <DenseDataTable ariaLabel="Compared fundamentals" columns={columns} rows={series} getRowId={(item) => item.identityKey}
        maxVisibleRows={null} emptyText="No fundamentals were compared." />
    </div>
  );
}

const COMPARE_COLUMNS: DenseDataTableColumn<StrategyBuilderDiscoveryCompareSeries>[] = [
  { id: "candidate", label: "Candidate", rowHeader: true, render: (series) => <span className="font-mono">{series.symbol}{series.currency ? ` (${series.currency})` : ""}</span> },
  ...(["TotalReturn", "AnnualizedVolatility", "MaxDrawdown"] as const).map((metric): DenseDataTableColumn<StrategyBuilderDiscoveryCompareSeries> => ({
    id: metric,
    label: metric === "TotalReturn" ? "Return" : metric === "AnnualizedVolatility" ? "Volatility" : "Max drawdown",
    numeric: true,
    render: (series) => {
      const value = series.metrics.find((item) => item.metric === metric);
      return value ? formatMetricValue(value) : VALUE_STATE_LABELS.unavailable;
    }
  })),
  { id: "note", label: "Note", render: (series) => <span className="text-warning">{series.error ?? ""}</span> }
];

function Changes({ title, changes }: { title: string; changes: StrategyBuilderDiscoveryMembershipChange[] }) {
  if (changes.length === 0) return null;
  return (
    <div>
      <h4 className="text-xs font-semibold text-foreground">{title}</h4>
      <ul className="list-disc pl-5 text-xs leading-5">
        {changes.map((change) => <li key={`${title}-${change.identityKey}`}><span className="font-mono">{change.symbol}</span>: {change.explanation.join(" ")}</li>)}
      </ul>
    </div>
  );
}

function SavedScreens({ discovery }: { discovery: StrategyBuilderDiscoveryState }) {
  const { savedScreens, savedRun, activity } = discovery;
  return (
    <section id="discovery-saved-screens" aria-label="Saved screens" className="min-w-0 space-y-2" data-testid="discovery-saved-screens">
      <h3 className="text-sm font-semibold text-foreground">Saved screens</h3>
      <p className="text-xs text-muted-foreground">
        A rerun screens as of the date above and explains every candidate that joined or left the shortlist since the last run.
        A monitored screen is also rerun once a day as of the previous day; changes and failed runs wait for review here and in the operator inbox. Monitoring never places or stages an order.
      </p>
      {discovery.listError ? <p role="alert" className="text-sm text-danger">{discovery.listError}</p> : null}
      {savedScreens && savedScreens.length === 0 ? <p className="text-sm text-muted-foreground">No saved screens yet.</p> : null}
      <ul className="space-y-2">
        {(savedScreens ?? []).map((saved) => {
          const awaiting = runsAwaitingReview(saved);
          const recent = (saved.history ?? []).slice(0, 5);
          return (
            <li key={saved.screenId} className="space-y-1 text-sm" data-testid={`discovery-saved-screen-${saved.screenId}`}>
              <div className="flex flex-wrap items-center gap-2">
                <span className="font-semibold">{saved.name}</span>
                <span className="text-xs text-muted-foreground">{saved.screen.criteria?.length ?? 0} criteria · last run {saved.lastRun ? `as of ${saved.lastRun.asOf}` : "never"}</span>
                {saved.monitor ? <span className="rounded-full border border-border/70 px-2 text-xs">Monitored daily</span> : null}
                {awaiting.length > 0 ? <span className="rounded-full border border-warning/60 px-2 text-xs text-warning">{awaiting.length} run{awaiting.length === 1 ? "" : "s"} to review</span> : null}
                <Button type="button" size="sm" variant="outline" disabled={activity !== null} onClick={() => discovery.runSaved(saved.screenId)}>Rerun</Button>
                <Button type="button" size="sm" variant="outline" busy={activity === "monitoring"} busyLabel="Saving" disabled={activity !== null}
                  onClick={() => discovery.setMonitored(saved.screenId, !saved.monitor)}>
                  {saved.monitor ? <BellOff className="h-4 w-4" aria-hidden="true" /> : <Bell className="h-4 w-4" aria-hidden="true" />}
                  <span className="ml-1.5">{saved.monitor ? "Stop daily monitoring" : "Monitor daily"}</span>
                </Button>
                <Button type="button" size="sm" variant="ghost" aria-label={`Delete ${saved.name}`} disabled={activity !== null} onClick={() => discovery.removeSaved(saved.screenId)}>
                  <Trash2 className="h-4 w-4" aria-hidden="true" />
                </Button>
              </div>
              {awaiting.length > 0 ? (
                <div className="space-y-1 rounded-[var(--radius-card)] border border-warning/50 p-2" data-testid="discovery-awaiting-review">
                  {awaiting.map((entry) => (
                    <div key={entry.ranAt}>
                      <p className="text-xs font-semibold">{describeRun(entry)}</p>
                      {!entry.firstRun ? <Changes title="Joined the shortlist" changes={entry.entered} /> : null}
                      <Changes title="Left the shortlist" changes={entry.left} />
                      <Changes title="Could not be evaluated (standing kept)" changes={entry.unresolved} />
                    </div>
                  ))}
                  <Button type="button" size="sm" variant="outline" busy={activity === "reviewing"} busyLabel="Saving" disabled={activity !== null}
                    onClick={() => discovery.markReviewed(saved.screenId, awaiting[0].ranAt)}>
                    <CheckCheck className="h-4 w-4" aria-hidden="true" /><span className="ml-1.5">Mark reviewed</span>
                  </Button>
                </div>
              ) : null}
              {recent.length > 0 ? (
                <details className="text-xs text-muted-foreground">
                  <summary>Recent runs</summary>
                  <ul className="pl-4">
                    {recent.map((entry) => <li key={entry.ranAt}>{describeRun(entry)}</li>)}
                  </ul>
                </details>
              ) : null}
            </li>
          );
        })}
      </ul>
      {savedRun ? (
        <div className="space-y-1 rounded-[var(--radius-card)] border border-border/70 p-3" data-testid="discovery-saved-run">
          <p role="status" className="text-sm">
            {savedRun.saved.name} as of <LocalDateText value={savedRun.result.asOf} />: {savedRun.result.shortlist?.length ?? 0} shortlisted
            {savedRun.hadPreviousRun ? `, compared with the run as of ${savedRun.previousAsOf}.` : " (first run)."}
          </p>
          <Changes title="Joined the shortlist" changes={savedRun.entered} />
          <Changes title="Left the shortlist" changes={savedRun.left} />
          <Changes title="Could not be evaluated (standing kept)" changes={savedRun.unresolved} />
          {savedRun.hadPreviousRun && savedRun.entered.length + savedRun.left.length + savedRun.unresolved.length === 0 ? <p className="text-xs text-muted-foreground">No change to the shortlist.</p> : null}
        </div>
      ) : null}
    </section>
  );
}

function Populations({ discovery }: { discovery: StrategyBuilderDiscoveryState }) {
  const { populations, populationScan, activity, readiness, warmupPlan } = discovery;
  const warmupId = useId();
  return (
    <section aria-label="Research populations" className="min-w-0 space-y-2" data-testid="discovery-populations">
      <h3 className="text-sm font-semibold text-foreground">Research populations</h3>
      <p className="text-xs text-muted-foreground">A population never changes once frozen: later data or screens do not alter its members, so research built on it can be repeated. Backtesting uses the definition and backtest settings above.</p>
      {populations && populations.length > 0 ? (
        <div className="max-w-xs">
          <Labelled id={warmupId} label="Warm-up bars needed before the backtest window (readiness)">
            <Input id={warmupId} inputMode="numeric" value={discovery.warmupBars} placeholder="0"
              aria-invalid={!warmupPlan.ok} onChange={(event) => discovery.setWarmupBars(event.target.value)} />
          </Labelled>
          {!warmupPlan.ok ? <p role="alert" className="text-xs text-danger">{warmupPlan.error}</p> : null}
        </div>
      ) : null}
      {populations && populations.length === 0 ? <p className="text-sm text-muted-foreground">No populations frozen yet.</p> : null}
      <ul className="space-y-2">
        {(populations ?? []).map((population) => (
          <li key={population.populationId} className="space-y-1 text-sm">
            <div className="flex flex-wrap items-center gap-2">
              <span className="font-semibold">{population.name}</span>
              <span className="text-xs text-muted-foreground">as of <LocalDateText value={population.screen.asOf} /> · {population.members.length} members: {population.members.map((member) => member.symbol).join(", ")}</span>
            </div>
            <div className="flex flex-wrap gap-2">
              <Button type="button" size="sm" variant="outline" busy={activity === "backtesting"} busyLabel="Backtesting" disabled={activity !== null}
                onClick={() => discovery.backtestPopulation(population.populationId)}>
                Backtest members with this definition
              </Button>
              <Button type="button" size="sm" variant="outline" busy={activity === "checking-readiness"} busyLabel="Checking" disabled={activity !== null}
                onClick={() => discovery.checkReadiness(population.populationId)}>
                Check readiness for the backtest window
              </Button>
              <Button type="button" size="sm" variant="ghost" onClick={() => discovery.sendToUniverseScan(population)}>Use in universe scan</Button>
            </div>
            {population.sourceCheck ? <PopulationSourceCheck population={population} /> : (
              <p className="text-xs text-muted-foreground">Not cross-checked against other sources when frozen.</p>
            )}
            <p className="break-all font-mono text-xs text-muted-foreground">Content hash {population.contentHash}</p>
            {readiness?.populationId === population.populationId ? (
              <PopulationReadinessPanel response={readiness} busy={activity === "backtesting"}
                onBacktestReady={() => discovery.backtestPopulation(population.populationId, true)} />
            ) : null}
          </li>
        ))}
      </ul>
      {populationScan ? (
        <div className="space-y-1 rounded-[var(--radius-card)] border border-border/70 p-3 text-sm" data-testid="discovery-population-scan">
          <p role="status">Backtested population {populationScan.populationId} ({populationScan.contentHash.slice(0, 12)}…), ranked by {populationScan.scan.objective}.</p>
          {populationScan.excluded.map((excluded) => <p key={excluded.identityKey} className="text-xs text-warning">Left out {excluded.symbol}: {excluded.reason}</p>)}
          {(populationScan.scan.warnings ?? []).map((warning) => <p key={warning} className="text-xs text-warning">{warning}</p>)}
          <ol className="list-decimal pl-5 text-xs">
            {(populationScan.scan.rows ?? []).map((row) => (
              <li key={row.label}>
                <span className="font-mono">{row.label}</span>: {row.run.objective !== null && row.run.objective !== undefined ? fixed(row.run.objective, 2) : row.run.error ?? "did not run"}
                {(row.economicInputs ?? []).map(input => (
                  <p key={input.seriesName} className="break-all text-muted-foreground">
                    {input.seriesName}: receipt <code>{input.receiptSha256}</code> · {input.unavailableDays} of {input.tradingDays} sessions unavailable · admission <code>{input.admissionSha256}</code>
                  </p>
                ))}
              </li>
            ))}
          </ol>
        </div>
      ) : null}
    </section>
  );
}

function PopulationSourceCheck({ population }: { population: StrategyBuilderResearchPopulation }) {
  const check = population.sourceCheck!;
  const confirmed = check.members.filter((member) => member.stability === "ShortlistedUnderEverySource");
  const rejected = check.members.filter((member) => member.stability === "ShortlistedUnderNoSource");
  const dependent = check.members.filter((member) => member.stability === "DependsOnSource");
  const unchecked = check.members.filter((member) => member.stability === "OneSourceOnly" || member.stability === "NotCovered");
  return (
    <div className="text-xs" data-testid="discovery-population-source-check">
      <p>
        Cross-checked when frozen against {check.sources.join(", ")}: {confirmed.length} of {check.members.length} members
        shortlisted under every source{dependent.length > 0 ? `, ${dependent.length} ${dependent.length === 1 ? "depends" : "depend"} on the source` : ""}{rejected.length > 0 ? `, ${rejected.length} shortlisted under no source` : ""}{unchecked.length > 0 ? `, ${unchecked.length} not cross-checked` : ""}.
      </p>
      {dependent.length > 0 || rejected.length > 0 || unchecked.length > 0 ? (
        <ul className="list-disc pl-5">
          {[...dependent, ...rejected, ...unchecked].map((member) => (
            <li key={member.identityKey} className={member.stability === "DependsOnSource" ? "text-warning" : undefined}>
              <span className="font-mono">{member.symbol}</span>: {STABILITY_LABELS[member.stability]}{member.differences.length > 0 ? ` — ${member.differences.join(" ")}` : ""}
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}

const STABILITY_COLUMNS: DenseDataTableColumn<StrategyBuilderDiscoveryStabilityRow>[] = [
  { id: "candidate", label: "Candidate", rowHeader: true, render: (row) => <span className="font-mono font-semibold">{row.symbol}</span> },
  {
    id: "stability", label: "Standing across sources",
    render: (row) => <span className={row.stability === "DependsOnSource" ? "font-semibold text-warning" : undefined}>{STABILITY_LABELS[row.stability]}</span>
  },
  {
    id: "standings", label: "Per source",
    render: (row) => (
      <ul className="text-xs">
        {row.standings.map((standing) => (
          <li key={standing.source}>
            <span className="font-mono">{standing.source}</span>: {standing.covered
              ? `${standing.shortlisted ? "shortlisted" : STATUS_LABELS[standing.status].toLowerCase()}${standing.rankPosition ? ` (#${standing.rankPosition})` : ""}`
              : "no stored bars"}
          </li>
        ))}
      </ul>
    )
  },
  {
    id: "differences", label: "What differs",
    render: (row) => row.differences.length === 0
      ? <span className="text-xs text-muted-foreground">Nothing</span>
      : <ul className="list-disc pl-4 text-xs">{row.differences.map((difference) => <li key={difference}>{difference}</li>)}</ul>
  }
];

function SourceStability({ discovery }: { discovery: StrategyBuilderDiscoveryState }) {
  const { result, stability, activity, sourceOptions, selectedSources } = discovery;
  const needsSelection = sourceOptions.length > 0;
  const tooFew = needsSelection && selectedSources.length < 2;
  if (!result) return null;
  return (
    <section aria-label="Source stability" className="min-w-0 space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3" data-testid="discovery-source-stability">
      <div className="flex flex-wrap items-center gap-3">
        <h3 className="flex items-center gap-1.5 text-sm font-semibold text-foreground"><Layers className="h-4 w-4" aria-hidden="true" />Does the shortlist depend on the provider?</h3>
        <Button type="button" size="sm" variant="outline" busy={activity === "checking-sources"} busyLabel="Checking" disabled={activity !== null || tooFew}
          disabledReason={activity ? "Wait for the current request to finish." : tooFew ? "Select at least two sources." : null} onClick={discovery.checkSources}>
          {needsSelection ? "Compare selected sources" : "Screen again with each stored source"}
        </Button>
      </div>
      <p className="text-xs leading-5 text-muted-foreground">Runs this screen once per source that stores the candidates' bars and shows which candidates qualify under some sources but not others, with the values each source gives. Meridian does not choose a source for you.</p>
      {needsSelection ? (
        <fieldset className="flex flex-wrap gap-3">
          <legend className="mb-1 text-sm font-medium">Select two to four sources</legend>
          {sourceOptions.map(source => (
            <Checkbox key={source} label={source} checked={selectedSources.includes(source)}
              disabled={activity !== null || (selectedSources.length >= 4 && !selectedSources.includes(source))}
              onCheckedChange={() => discovery.toggleSource(source)} />
          ))}
        </fieldset>
      ) : null}
      {stability ? (
        <>
          <p role="status" className="text-sm">
            Compared {stability.sources.join(", ")} as of <LocalDateText value={stability.asOf} />: {stability.stableShortlist?.length ?? 0} candidates are shortlisted under every source that stores them.
            {stability.complete ? "" : " Some candidates could not be read under some source, so the check is incomplete."}
          </p>
          {(stability.warnings ?? []).map((warning) => <p key={warning} className="text-xs leading-5 text-warning">{warning}</p>)}
          <DenseDataTable ariaLabel="Candidates across sources" columns={STABILITY_COLUMNS} rows={stability.rows ?? []} getRowId={(row) => `${row.identityKey}-${row.symbol}`}
            getRowAriaLabel={(row) => row.symbol} tableClassName="min-w-[640px]" maxVisibleRows={null} emptyText="No candidates were checked." />
        </>
      ) : null}
    </section>
  );
}

const portfolioColumns = (currency?: string | null): DenseDataTableColumn<StrategyBuilderDiscoveryPortfolioRow>[] => [
  {
    id: "candidate", label: "Candidate", rowHeader: true,
    render: (row) => (
      <>
        <div className="font-mono font-semibold">{row.symbol}</div>
        <div className="text-xs text-muted-foreground">{row.issuer ?? "Issuer not recorded"}</div>
      </>
    )
  },
  {
    id: "held", label: "Held",
    render: (row) => (
      <div className="text-xs">
        <div>{HOLDING_MATCH_LABELS[row.match]}</div>
        {row.match !== "NotHeld" ? <div className="tabular-nums">Net {formatQuantity(row.heldNetQuantity)} · {formatCurrencyAmount(row.heldGrossExposure, currency, { showCode: true })} gross ({formatShare(row.heldShareOfGross)})</div> : null}
      </div>
    )
  },
  {
    id: "issuer", label: "Issuer exposure",
    render: (row) => (
      <div className="text-xs">
        <div className="tabular-nums">{formatCurrencyAmount(row.issuerGrossExposure, currency, { showCode: true })} ({formatShare(row.issuerShareOfGross)})</div>
        {row.issuerHoldings.length ? <div className="text-muted-foreground">Held: {row.issuerHoldings.join(", ")}</div> : null}
      </div>
    )
  },
  {
    id: "flags", label: "Flags and notes",
    render: (row) => (
      <ul className="text-xs">
        {row.flags.map((flag) => <li key={flag} className="text-warning">Flag: {flag}</li>)}
        {row.notes.map((note) => <li key={note} className="text-muted-foreground">{note}</li>)}
        {row.flags.length + row.notes.length === 0 ? <li className="text-muted-foreground">None</li> : null}
      </ul>
    )
  }
];

function PortfolioContext({ discovery }: { discovery: StrategyBuilderDiscoveryState }) {
  const id = useId();
  const { result, portfolio, activity, issuerLimitPlan } = discovery;
  const columns = useMemo(() => portfolioColumns(portfolio?.exposureCurrency), [portfolio?.exposureCurrency]);
  if (!result) return null;
  return (
    <section aria-label="Portfolio context" className="min-w-0 space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3" data-testid="discovery-portfolio-context">
      <h3 className="flex items-center gap-1.5 text-sm font-semibold text-foreground"><Briefcase className="h-4 w-4" aria-hidden="true" />Relate candidates to current holdings</h3>
      <p className="text-xs leading-5 text-muted-foreground">Matches candidates to the current positions you are authorized to see by Security Master identity, and shows existing exposure to each candidate and its issuer. Flags are informational: nothing is ordered, staged or reserved.</p>
      <div className="flex flex-wrap items-end gap-3">
        <Labelled id={`${id}-limit`} label="Flag issuers already at or above (% of gross)">
          <Input id={`${id}-limit`} inputMode="decimal" className="w-32" value={discovery.issuerLimit} placeholder="No limit" onChange={(event) => discovery.setIssuerLimit(event.target.value)} />
        </Labelled>
        <Checkbox checked={discovery.flagHeld} onCheckedChange={(checked) => discovery.setFlagHeld(checked)} label="Flag candidates already held" />
        <Button type="button" size="sm" variant="outline" busy={activity === "relating-holdings"} busyLabel="Reading holdings" disabled={activity !== null || !issuerLimitPlan.ok}
          disabledReason={issuerLimitPlan.ok === false ? issuerLimitPlan.error : activity ? "Wait for the current request to finish." : null} onClick={discovery.relateHoldings}>
          Relate to holdings
        </Button>
        {issuerLimitPlan.ok === false ? <span className="text-sm text-warning">{issuerLimitPlan.error}</span> : null}
      </div>
      {portfolio ? (
        <>
          <p role="status" className="text-sm">
            {portfolio.holdingsRead} holdings read, {portfolio.grossExposure == null ? "gross exposure unavailable" : `${formatCurrencyAmount(portfolio.grossExposure, portfolio.exposureCurrency, { showCode: true })} gross at cost`}; {(portfolio.rows ?? []).filter((row) => row.match !== "NotHeld").length} candidates already held, {(portfolio.rows ?? []).filter((row) => row.flags.length > 0).length} flagged.
          </p>
          <DenseDataTable ariaLabel="Candidates against holdings" columns={columns} rows={portfolio.rows ?? []} getRowId={(row) => `${row.identityKey}-${row.symbol}`}
            getRowAriaLabel={(row) => row.symbol} tableClassName="min-w-[640px]" maxVisibleRows={null} emptyText="No candidates were related." />
          <ul className="list-disc pl-5 text-xs leading-5 text-muted-foreground">{(portfolio.limitations ?? []).map((limitation) => <li key={limitation}>{limitation}</li>)}</ul>
        </>
      ) : null}
    </section>
  );
}
