import { VALUE_STATE_LABELS } from "@/lib/format";
/**
 * Data quality watch for Data → Storage assurance.
 *
 * The Data screen already renders the quality dashboard, gap list, and anomaly
 * feed. What none of them answered is the operational question underneath:
 * which symbols are unhealthy, slow, error-prone, incomplete, or silent right
 * now. Nine rollup routes answer exactly that and had no caller.
 */

import { useLayoutEffect, useMemo, useRef, useState } from "react";
import { usePageRefreshPhase } from "@/lib/page-trust-context";
import { DeclarativeConnectorQuality } from "./data-quality-watch.declarative";
import { QualityGapInspector } from "./data-quality-watch.gap-inspector";
import { Button } from "@/components/ui/button";
import { Activity } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { PanelReload } from "@/components/ui/panel-reload";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBanner } from "@/components/ui/status-banner";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { cn } from "@/lib/utils";
import { CrossProviderTolerancePanel } from "./data-quality-watch.cross-provider-policy";
import {
  HIGH_LATENCY_THRESHOLD_MS,
  TOP_ERROR_SYMBOL_COUNT,
  UNACKNOWLEDGED_ANOMALY_COUNT,
  useQualityWatch,
  type QualityRead
} from "./quality-watch.query";
import {
  buildCompletenessOverview,
  buildHighLatencyRow,
  buildLatencyOverview,
  buildLowCompletenessRow,
  buildQualityHeadline,
  buildStaleSymbolsViewModel,
  buildTopErrorRow,
  buildUnacknowledgedAnomalyRow,
  buildUnhealthySymbolRow,
  type LowCompletenessRowViewModel,
  type QualityTone,
  type SymbolCountRowViewModel,
  type UnacknowledgedAnomalyRowViewModel,
  type UnhealthySymbolRowViewModel
} from "./data-quality-watch.view-model";
import { usesTrackedCaps } from "@/design-system/label-case";
import { TimeText } from "@/components/ui/time-text";

export function DataQualityWatch() {
  const gapTrigger = useRef<HTMLButtonElement | null>(null);
  const watchHeading = useRef<HTMLHeadingElement | null>(null);
  const [gapSelection, setGapSelection] = useState<LowCompletenessRowViewModel | null>(null);
  const watch = useQualityWatch();
  // The inspector pins a historical score during a refresh, but cannot keep
  // showing it after the server revokes access to the underlying collection.
  const accessRevoked = watch.lowCompleteness.status === "denied";
  useLayoutEffect(() => {
    if (accessRevoked && gapSelection) {
      setGapSelection(null);
      watchHeading.current?.focus();
    }
  }, [accessRevoked, gapSelection]);

  const reads = Object.values(watch);
  const pending = reads.filter(read => read.status === "loading");
  const errors = reads.filter(read => read.reason !== null);
  const allUnavailable = errors.length === reads.length;
  const loading = pending.length > 0;
  usePageRefreshPhase(allUnavailable ? "failed" : errors.length ? "partial" : loading ? "refreshing" : null);

  const [retryLabel, setRetryLabel] = useState<string | null>(null);
  const retried = reads.find(read => read.label === retryLabel);
  const refresh = () => {
    setRetryLabel(null);
    for (const read of reads) void read.reload();
  };

  const {
    health: { data: health }, unhealthy: { data: unhealthy }, latency: { data: latency },
    slowSymbols: { data: slowSymbols }, errorSymbols: { data: errorSymbols },
    completeness: { data: completeness }, lowCompleteness: { data: lowCompleteness },
    anomalies: { data: anomalies }, staleSymbols: { data: staleSymbols }
  } = watch;
  // Large outages get one list of affected sources and their individual recovery actions.
  const tables = [watch.unhealthy, watch.slowSymbols, watch.errorSymbols, watch.lowCompleteness, watch.anomalies];
  const omitUnavailableTables = tables.filter(table => table.reason !== null).length > 2;
  const headline = useMemo(() => buildQualityHeadline(health), [health]);
  const unhealthyRows = useMemo(() => unhealthy?.map(buildUnhealthySymbolRow), [unhealthy]);
  const latencyView = useMemo(() => buildLatencyOverview(latency), [latency]);
  const slowRows = useMemo(
    () => slowSymbols?.map((entry) => buildHighLatencyRow(entry, HIGH_LATENCY_THRESHOLD_MS)),
    [slowSymbols]
  );
  const errorRows = useMemo(() => errorSymbols?.map(buildTopErrorRow), [errorSymbols]);
  const completenessView = useMemo(() => buildCompletenessOverview(completeness), [completeness]);
  const lowCompletenessRows = useMemo(
    () => lowCompleteness?.map(buildLowCompletenessRow),
    [lowCompleteness]
  );
  const anomalyRows = useMemo(
    () => anomalies?.map(buildUnacknowledgedAnomalyRow),
    [anomalies]
  );
  const staleView = useMemo(() => buildStaleSymbolsViewModel(staleSymbols), [staleSymbols]);

  return (
    <Card className="panel-surface">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <div className="eyebrow-label">Data quality</div>
            <CardTitle ref={watchHeading} tabIndex={-1} className="flex items-center gap-2">
              <Activity className="h-5 w-5 text-primary" />
              Quality watch
            </CardTitle>
            <CardDescription>
              Which symbols are unhealthy, slow, error-prone, incomplete, or silent right now.
            </CardDescription>
          </div>
          <PanelReload reload={refresh} failed={errors.length > 0} busy={loading} what="the quality watch" />
        </div>
      </CardHeader>
      <CardContent className="space-y-4">
        <p role="status" className="empty:hidden text-xs text-muted-foreground">
          {loading
            ? pending.length === reads.length ? "Loading quality evidence…" : `Loading quality evidence for ${pending.map(read => read.label).join(", ")}…`
            : retried?.status === "available" ? `${retried.label} loaded.` : null}
        </p>
        <dl className="flex flex-wrap items-baseline gap-x-6 gap-y-1.5 text-xs">
          <Stat label="Health sample" value={readLabel(watch.health, headline.statusLabel)} tone={headline.statusTone} />
          <Stat label="Score" value={headline.scoreLabel} />
          <Stat label="Active symbols" value={headline.activeSymbolsLabel} />
          <Stat label="Symbols with issues in sample" value={headline.symbolsWithIssuesLabel} />
          <Stat label="Latency" value={readLabel(watch.latency, latencyView.headlineLabel)} />
          <Stat label="Events vs expected" value={readLabel(watch.completeness, completenessView.coverageLabel)} />
          <Stat label="Stale" value={readLabel(watch.staleSymbols, staleView.label)} />
        </dl>
        {health && <p className="text-xs text-muted-foreground">
          {headline.recentActivityLabel} · health as of {headline.asOfLabel}
          {health.activeSymbols > 50 && " · Health and issue counts cover up to 50 active symbols."}
        </p>}

        {errors.length > 0 ? (
          <StatusBanner
            role={loading ? "status" : "alert"}
            tone={allUnavailable ? "danger" : "warning"}
            title={allUnavailable ? "Quality watch unavailable" : loading ? "Some quality evidence is unavailable" : "Quality watch loaded with gaps"}
            detail={(
              <ul className="mt-2 list-disc pl-5">
                {errors.map(read => (
                  <li key={read.label}>
                    {read.label}: {read.reason}{" "}
                    {read.status !== "denied" && (
                      <Button
                        type="button"
                        size="sm"
                        variant="outline"
                        aria-label={`Retry loading ${read.label}`}
                        onClick={() => {
                          // The retry control disappears when its read restarts.
                          watchHeading.current?.focus();
                          setRetryLabel(read.label);
                          void read.reload();
                        }}
                      >
                        Retry
                      </Button>
                    )}
                  </li>
                ))}
              </ul>
            )}
          />
        ) : null}
        {staleView.notice ? (
          <StatusBanner role="status" tone="warning" title="Symbols have stopped reporting" detail={staleView.notice} />
        ) : null}

        <DeclarativeConnectorQuality />

        <Section title="Unhealthy symbols" read={watch.unhealthy} omitUnavailable={omitUnavailableTables}>
          {unhealthyRows && <DenseDataTable
            columns={unhealthyColumns}
            rows={unhealthyRows}
            getRowId={(row) => row.symbol}
            getRowAriaLabel={(row) => row.ariaLabel}
            emptyText="No unhealthy symbols returned."
            ariaLabel="Unhealthy symbols"
            caption="Symbols the quality service scores below healthy, with the issues it attributes to each."
          />}
        </Section>

        <div className="grid gap-4 lg:grid-cols-2">
          <Section
            title={`Slowest symbols (p99 over ${HIGH_LATENCY_THRESHOLD_MS}ms)`}
            read={watch.slowSymbols} omitUnavailable={omitUnavailableTables}
            note={latency && latency.totalSamples > 0 ? `${latencyView.spreadLabel} · ${latencyView.sampleLabel}` : undefined}
          >
            {slowRows && <DenseDataTable
              columns={symbolCountColumns("p99 latency")}
              rows={slowRows}
              getRowId={(row) => row.symbol}
              emptyText="No symbols returned above the latency threshold."
              ariaLabel="Symbols above the latency threshold"
              caption={latency ? latencyView.extremesLabel : "Symbols above the latency threshold."}
            />}
          </Section>

          <Section title="Noisiest symbols" read={watch.errorSymbols} omitUnavailable={omitUnavailableTables}>
            {errorRows && <DenseDataTable
              columns={symbolCountColumns("Sequence errors")}
              rows={errorRows}
              getRowId={(row) => row.symbol}
              emptyText="No symbols returned with sequence errors."
              ariaLabel="Symbols with the most sequence errors"
              caption={`Top ${TOP_ERROR_SYMBOL_COUNT} symbols by retained sequence-error count.`}
            />}
          </Section>
        </div>

        <Section
          title="Lowest completeness"
          read={watch.lowCompleteness} omitUnavailable={omitUnavailableTables}
          note={completeness && completeness.totalSymbolDates > 0
            ? `Average ${completenessView.averageScoreLabel} across ${completenessView.trackedLabel} · grades ${completenessView.gradeLabel}`
            : undefined}
        >
          {lowCompletenessRows && <DenseDataTable
            columns={[...completenessColumns, {
              id: "evidence",
              label: "Detector evidence",
              render: row => <Button type="button" size="sm" variant="outline" aria-haspopup="dialog"
                aria-label={`Inspect gaps for ${row.symbol} on ${row.date}`} onClick={event => {
                  gapTrigger.current = event.currentTarget;
                  setGapSelection(row);
                }}>
                Inspect gaps
              </Button>
            }]}
            rows={lowCompletenessRows}
            getRowId={(row) => `${row.symbol}:${row.date}`}
            getRowAriaLabel={(row) => row.ariaLabel}
            emptyText="No symbol-dates returned below the completeness threshold."
            ariaLabel="Symbols below the completeness threshold"
            caption={completeness ? `Score range across tracked symbol-dates: ${completenessView.spreadLabel}.` : "Symbol-dates below the completeness threshold."}
          />}
        </Section>

        <Section title="Unacknowledged anomalies" read={watch.anomalies} omitUnavailable={omitUnavailableTables}>
          {anomalyRows && <DenseDataTable
            columns={anomalyColumns}
            rows={anomalyRows}
            getRowId={(row) => row.id}
            getRowAriaLabel={(row) => row.ariaLabel}
            emptyText="No unacknowledged anomalies returned."
            ariaLabel="Unacknowledged quality anomalies"
            caption={`The ${UNACKNOWLEDGED_ANOMALY_COUNT} most recent anomalies awaiting acknowledgement.`}
          />}
        </Section>

        {gapSelection && !accessRevoked && <QualityGapInspector key={JSON.stringify([gapSelection.symbol, gapSelection.date])}
          row={gapSelection} onClose={() => {
            setGapSelection(null);
            if (!gapTrigger.current?.isConnected) watchHeading.current?.focus();
          }} />}
        <CrossProviderTolerancePanel />
      </CardContent>
    </Card>
  );
}

function readLabel(read: QualityRead<unknown>, value: string) {
  switch (read.status) {
    case "available": return value;
    case "loading": return "Loading…";
    case "denied": return "Access unavailable";
    default: return VALUE_STATE_LABELS.unavailable;
  }
}

function Stat({ label, value, tone }: { label: string; value: string; tone?: QualityTone }) {
  return (
    <div className="flex min-w-0 items-baseline gap-2">
      <dt className={cn("whitespace-nowrap text-muted-foreground", usesTrackedCaps(label) && "type-label--caps")}>{label}</dt>
      <dd className={cn("whitespace-nowrap font-mono text-sm font-semibold", toneClass(tone ?? "default"))}>{value}</dd>
    </div>
  );
}

function Section({
  title,
  read,
  omitUnavailable,
  note,
  children
}: {
  title: string;
  read: QualityRead<unknown[]>;
  omitUnavailable: boolean;
  note?: string;
  children: React.ReactNode;
}) {
  if (read.reason !== null && omitUnavailable) return null;
  return (
    <section aria-label={title} className="space-y-2">
      <div className="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
        <span className="font-medium text-foreground">{title}</span>
        {read.status === "available" && <Badge variant="outline">{read.data.length}</Badge>}
        {note ? <span>{note}</span> : null}
      </div>
      {read.status === "available" ? children : (
        <p className="text-xs text-muted-foreground">
          {read.status === "loading" ? "Loading evidence…" : read.status === "denied" ? "Access unavailable." : "Evidence unavailable."}
        </p>
      )}
    </section>
  );
}

const unhealthyColumns: DenseDataTableColumn<UnhealthySymbolRowViewModel>[] = [
  {
    id: "symbol",
    label: "Symbol",
    render: (row) => <span className="font-mono text-foreground">{row.symbol}</span>
  },
  {
    id: "state",
    label: "State",
    render: (row) => <span className={cn("font-mono", toneClass(row.stateTone))}>{row.stateLabel}</span>
  },
  {
    id: "score",
    label: "Score",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums text-foreground">{row.scoreLabel}</span>
  },
  {
    id: "silence",
    label: "Since last event",
    render: (row) => <span className="font-mono text-muted-foreground">{row.silenceLabel}</span>
  },
  {
    id: "issues",
    label: "Active issues",
    render: (row) => <span className="text-muted-foreground">{row.issues}</span>
  }
];

function symbolCountColumns(valueLabel: string): DenseDataTableColumn<SymbolCountRowViewModel>[] {
  return [
    {
      id: "symbol",
      label: "Symbol",
      render: (row) => <span className="font-mono text-foreground">{row.symbol}</span>
    },
    {
      id: "value",
      label: valueLabel,
      align: "right",
      render: (row) => <span className={cn("font-mono tabular-nums", toneClass(row.tone))}>{row.valueLabel}</span>
    }
  ];
}

const completenessColumns: DenseDataTableColumn<LowCompletenessRowViewModel>[] = [
  {
    id: "symbol",
    label: "Symbol",
    render: (row) => (
      <div className="space-y-1">
        <div className="font-mono text-foreground">{row.symbol}</div>
        <div className="font-mono text-xs text-muted-foreground">{row.date}</div>
      </div>
    )
  },
  {
    id: "score",
    label: "Completeness",
    align: "right",
    render: (row) => (
      <div className="space-y-1">
        <div className={cn("font-mono tabular-nums", toneClass(row.tone))}>{row.scoreLabel}</div>
        <div className="font-mono text-xs text-muted-foreground">grade {row.grade}</div>
      </div>
    )
  },
  {
    id: "missing",
    label: "Shortfall vs. expected events",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums text-muted-foreground">{row.shortfallLabel}</span>
  },
  {
    id: "coverage",
    label: "Time covered",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums text-muted-foreground">{row.coverageLabel}</span>
  }
];

const anomalyColumns: DenseDataTableColumn<UnacknowledgedAnomalyRowViewModel>[] = [
  {
    id: "symbol",
    label: "Symbol",
    render: (row) => <span className="font-mono text-foreground">{row.symbol}</span>
  },
  {
    id: "type",
    label: "Anomaly",
    render: (row) => (
      <div className="space-y-1">
        <div className="text-foreground">{row.typeLabel}</div>
        <div className="text-xs text-muted-foreground">{row.description}</div>
      </div>
    )
  },
  {
    id: "severity",
    label: "Severity",
    render: (row) => <span className={cn("font-mono", toneClass(row.severityTone))}>{row.severityLabel}</span>
  },
  {
    id: "deviation",
    label: "Deviation",
    align: "right",
    render: (row) => <span className="font-mono tabular-nums text-muted-foreground">{row.deviationLabel}</span>
  },
  {
    id: "detected",
    label: "Detected",
    render: (row) => <span className="font-mono text-muted-foreground"><TimeText value={row.detectedAt} precision="second" /></span>
  }
];

function toneClass(tone: QualityTone): string {
  if (tone === "danger") {
    return "text-destructive";
  }

  if (tone === "warning") {
    return "text-warning";
  }

  return tone === "success" ? "text-success" : "text-foreground";
}
