/**
 * Data quality watch for Data → Storage assurance.
 *
 * The Data screen already renders the quality dashboard, gap list, and anomaly
 * feed. What none of them answered is the operational question underneath:
 * which symbols are unhealthy, slow, error-prone, incomplete, or silent right
 * now. Nine rollup routes answer exactly that and had no caller.
 */

import { useCallback, useEffect, useMemo, useRef, useState } from "react";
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
  loadQualityWatch,
  type QualityWatchSnapshot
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

export function DataQualityWatch() {
  const gapTrigger = useRef<HTMLButtonElement | null>(null);
  const watchHeading = useRef<HTMLHeadingElement | null>(null);
  const [gapSelection, setGapSelection] = useState<LowCompletenessRowViewModel | null>(null);
  const [snapshot, setSnapshot] = useState<QualityWatchSnapshot | null>(null);
  const [loading, setLoading] = useState(true);

  const activeRead = useRef<AbortController | null>(null);

  const refresh = useCallback(async () => {
    activeRead.current?.abort();
    const controller = new AbortController();
    activeRead.current = controller;
    setLoading(true);
    const result = await loadQualityWatch(controller.signal);
    if (controller.signal.aborted) return;

    setSnapshot(result);
    setLoading(false);
  }, []);

  useEffect(() => {
    void refresh();
    return () => activeRead.current?.abort();
  }, [refresh]);

  const {
    health = null, unhealthy = null, latency = null, slowSymbols = null, errorSymbols = null,
    completeness = null, lowCompleteness = null, anomalies = null, staleSymbols = null,
    errors = [], allUnavailable = false
  } = snapshot ?? {};
  const unavailableText = loading ? "Loading evidence…" : "Evidence unavailable.";
  // The banner already names every read that failed. When several tables have nothing to show,
  // repeating the same line under each heading adds no information, so those tables are left out
  // and the banner says it once. One or two missing tables keep their place and their own line.
  const unavailableTableCount = [unhealthy, slowSymbols, errorSymbols, lowCompleteness, anomalies]
    .filter((rows) => rows === null).length;
  const omitUnavailableTables = !loading && unavailableTableCount > 2;
  const showTable = (rows: unknown[] | null) => rows !== null || !omitUnavailableTables;
  const headline = useMemo(() => buildQualityHeadline(health), [health]);
  const unhealthyRows = useMemo(() => (unhealthy ?? []).map(buildUnhealthySymbolRow), [unhealthy]);
  const latencyView = useMemo(() => buildLatencyOverview(latency), [latency]);
  const slowRows = useMemo(
    () => (slowSymbols ?? []).map((entry) => buildHighLatencyRow(entry, HIGH_LATENCY_THRESHOLD_MS)),
    [slowSymbols]
  );
  const errorRows = useMemo(() => (errorSymbols ?? []).map(buildTopErrorRow), [errorSymbols]);
  const completenessView = useMemo(() => buildCompletenessOverview(completeness), [completeness]);
  const lowCompletenessRows = useMemo(
    () => (lowCompleteness ?? []).map(buildLowCompletenessRow),
    [lowCompleteness]
  );
  const anomalyRows = useMemo(
    () => (anomalies ?? []).map(buildUnacknowledgedAnomalyRow),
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
        {loading && (
          <p role="status" className="text-xs text-muted-foreground">
            Loading quality evidence. Any values shown are from the previous read.
          </p>
        )}
        <dl className="flex flex-wrap items-baseline gap-x-6 gap-y-1.5 text-xs">
          <Stat label="Status" value={headline.statusLabel} tone={headline.statusTone} />
          <Stat label="Score" value={headline.scoreLabel} />
          <Stat label="Active symbols" value={headline.activeSymbolsLabel} />
          <Stat label="Symbols with issues in sample" value={headline.symbolsWithIssuesLabel} />
          <Stat label="Latency" value={latencyView.headlineLabel} />
          <Stat label="Events vs expected" value={completenessView.coverageLabel} />
          <Stat label="Stale" value={staleView.label} />
        </dl>
        <p className="text-xs text-muted-foreground">
          {headline.recentActivityLabel} · health as of {headline.asOfLabel}
          {health && health.activeSymbols > 50 && " · Health and issue counts cover up to 50 active symbols."}
        </p>

        {errors.length > 0 ? (
          <StatusBanner
            role="alert"
            tone={allUnavailable ? "danger" : "warning"}
            title={allUnavailable ? "Quality watch unavailable" : "Quality watch loaded with gaps"}
            detail={(
              <ul className="mt-2 list-disc pl-5">
                {errors.map((error) => <li key={error}>{error}</li>)}
              </ul>
            )}
          />
        ) : null}
        {staleView.notice ? (
          <StatusBanner role="status" tone="warning" title="Symbols have stopped reporting" detail={staleView.notice} />
        ) : null}

        <DeclarativeConnectorQuality />

        {showTable(unhealthy) && <Section title="Unhealthy symbols" count={unhealthy?.length}>
          <DenseDataTable
            columns={unhealthyColumns}
            rows={unhealthyRows}
            getRowId={(row) => row.symbol}
            getRowAriaLabel={(row) => row.ariaLabel}
            emptyText={unhealthy === null ? unavailableText : "No unhealthy symbols returned."}
            ariaLabel="Unhealthy symbols"
            caption="Symbols the quality service scores below healthy, with the issues it attributes to each."
          />
        </Section>}

        <div className="grid gap-4 lg:grid-cols-2">
          {showTable(slowSymbols) && <Section
            title={`Slowest symbols (p99 over ${HIGH_LATENCY_THRESHOLD_MS}ms)`}
            count={slowSymbols?.length}
            note={latency && latency.totalSamples > 0 ? `${latencyView.spreadLabel} · ${latencyView.sampleLabel}` : undefined}
          >
            <DenseDataTable
              columns={symbolCountColumns("p99 latency")}
              rows={slowRows}
              getRowId={(row) => row.symbol}
              emptyText={slowSymbols === null ? unavailableText : "No symbols returned above the latency threshold."}
              ariaLabel="Symbols above the latency threshold"
              caption={latencyView.extremesLabel}
            />
          </Section>}

          {showTable(errorSymbols) && <Section title="Noisiest symbols" count={errorSymbols?.length}>
            <DenseDataTable
              columns={symbolCountColumns("Sequence errors")}
              rows={errorRows}
              getRowId={(row) => row.symbol}
              emptyText={errorSymbols === null ? unavailableText : "No symbols returned with sequence errors."}
              ariaLabel="Symbols with the most sequence errors"
              caption={`Top ${TOP_ERROR_SYMBOL_COUNT} symbols by retained sequence-error count.`}
            />
          </Section>}
        </div>

        {showTable(lowCompleteness) && <Section
          title="Lowest completeness"
          count={lowCompleteness?.length}
          note={completeness && completeness.totalSymbolDates > 0
            ? `Average ${completenessView.averageScoreLabel} across ${completenessView.trackedLabel} · grades ${completenessView.gradeLabel}`
            : undefined}
        >
          <DenseDataTable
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
            emptyText={lowCompleteness === null ? unavailableText : "No symbol-dates returned below the completeness threshold."}
            ariaLabel="Symbols below the completeness threshold"
            caption={`Score range across tracked symbol-dates: ${completenessView.spreadLabel}.`}
          />
        </Section>}

        {showTable(anomalies) && <Section title="Unacknowledged anomalies" count={anomalies?.length}>
          <DenseDataTable
            columns={anomalyColumns}
            rows={anomalyRows}
            getRowId={(row) => row.id}
            getRowAriaLabel={(row) => row.ariaLabel}
            emptyText={anomalies === null ? unavailableText : "No unacknowledged anomalies returned."}
            ariaLabel="Unacknowledged quality anomalies"
            caption={`The ${UNACKNOWLEDGED_ANOMALY_COUNT} most recent anomalies awaiting acknowledgement.`}
          />
        </Section>}

        {gapSelection && <QualityGapInspector key={JSON.stringify([gapSelection.symbol, gapSelection.date])}
          row={gapSelection} onClose={() => {
            setGapSelection(null);
            if (!gapTrigger.current?.isConnected) watchHeading.current?.focus();
          }} />}
        <CrossProviderTolerancePanel />
      </CardContent>
    </Card>
  );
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
  count,
  note,
  children
}: {
  title: string;
  count?: number;
  note?: string;
  children: React.ReactNode;
}) {
  return (
    <div className="space-y-2">
      <div className="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
        <span className="font-medium text-foreground">{title}</span>
        {count !== undefined && <Badge variant="outline">{count}</Badge>}
        {note ? <span>{note}</span> : null}
      </div>
      {children}
    </div>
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
    render: (row) => <span className="font-mono text-muted-foreground">{row.detectedAt}</span>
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
