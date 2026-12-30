// Each source's equity curve on one axis, a marker on every day one source's run entered a trade
// the other's did not, and the closes behind a marker once it is chosen. Shaped in
// `strategy-builder-source-overlay.view-model.ts`.
import { useMemo, useState } from "react";
import { TimeSeriesChart } from "@/components/charts";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { formatDecimal } from "@/lib/format";
import type { StrategyBuilderProviderSensitivityResponse } from "@/types";
import { formatAmount, NOT_AVAILABLE } from "@/screens/strategy-builder-screen.view-model";
import { CAUSE_LABELS } from "@/screens/strategy-builder-source-study.view-model";
import {
  buildDayCloseRows,
  buildSourceOverlay,
  type DayCloseRow,
  type SourceDivergence
} from "@/screens/strategy-builder-source-overlay.view-model";

function Swatch({ color }: { color: string }) {
  return <span aria-hidden="true" className="inline-block w-3.5" style={{ borderTop: `2px solid ${color}` }} />;
}

export function SourceEquityOverlay({ result }: { result: StrategyBuilderProviderSensitivityResponse }) {
  const [pair, setPair] = useState<string | null>(null);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  // A new result may compare other sources: its first pair is marked and no day is chosen.
  const [shownResult, setShownResult] = useState(result);
  if (shownResult !== result) {
    setShownResult(result);
    setPair(null);
    setSelectedId(null);
  }
  const model = useMemo(() => buildSourceOverlay(result, pair), [result, pair]);
  if (!model) return null;

  const selected = model.divergences.find((divergence) => divergence.id === selectedId) ?? null;
  return (
    <section aria-label="Equity by source" className="min-w-0 space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3"
      data-testid="strategy-builder-source-overlay">
      <h4 className="text-sm font-semibold text-foreground">Equity by source, with the days their signals diverge</h4>
      <div className="flex flex-wrap gap-x-4 gap-y-1 text-xs">
        {model.lines.map((line) => (
          <span key={line.label} className="inline-flex items-center gap-1.5"><Swatch color={line.color} /><code className="font-mono">{line.label}</code></span>
        ))}
      </div>
      <div style={{ height: 260 }}>
        <TimeSeriesChart ariaLabel="Equity by source" ariaDescription={model.description} accessibleData={model.accessibleData}
          labels={model.labels} series={model.lines} markers={model.markers} valueFmt={formatAmount}
          crosshairIndex={selected?.index ?? null} onMarkerActivate={(id) => setSelectedId((current) => (current === id ? null : id))} />
      </div>
      {model.sampledSources.length > 0 ? (
        <p className="text-xs leading-5 text-muted-foreground">
          The curves of {model.sampledSources.join(", ")} are drawn from evenly spaced days of the run.{" "}
          {model.shiftedMarkers === 0
            ? "Every marker sits on its entry day."
            : `${model.shiftedMarkers} marker(s) sit on the nearest earlier drawn day of the source that entered, because the entry day was not drawn; each listed day below is the entry day itself.`}
        </p>
      ) : null}
      {model.pairs.length > 1 ? (
        <label className="block max-w-md text-sm">Mark divergences between
          <Select value={model.selectedPair ?? model.pairs[0].key} onChange={(event) => { setPair(event.target.value); setSelectedId(null); }}>
            {model.pairs.map((option) => <option key={option.key} value={option.key}>{option.label}</option>)}
          </Select>
        </label>
      ) : null}
      {model.divergences.length === 0 ? (
        <p className="text-sm text-muted-foreground">Both runs entered the same trades on the same days, so no day is marked.</p>
      ) : (
        <div className="space-y-2">
          <p className="text-xs text-muted-foreground">Choose a marker on the chart, or a day below, to see both sources' closes on it.</p>
          <ul aria-label="Days the sources' signals diverge" className="flex max-h-36 flex-wrap gap-2 overflow-y-auto p-1">
            {model.divergences.map((divergence) => (
              <li key={divergence.id}>
                <Button type="button" size="sm" variant={divergence.id === selectedId ? "secondary" : "outline"}
                  aria-pressed={divergence.id === selectedId}
                  onClick={() => setSelectedId(divergence.id === selectedId ? null : divergence.id)}>
                  {divergence.date} · {divergence.rule} · {divergence.takenBy} only
                </Button>
              </li>
            ))}
          </ul>
          {selected ? <DivergenceDetail divergence={selected} /> : null}
        </div>
      )}
    </section>
  );
}

function DivergenceDetail({ divergence }: { divergence: SourceDivergence }) {
  const rows = useMemo(() => buildDayCloseRows(divergence), [divergence]);
  const columns = useMemo<DenseDataTableColumn<DayCloseRow>[]>(() => [
    { id: "instrument", label: "Instrument", rowHeader: true, render: (row) => row.instrument },
    { id: "first", label: `${divergence.first} close`, numeric: true, render: (row) => row.firstClose },
    { id: "second", label: `${divergence.second} close`, numeric: true, render: (row) => row.secondClose },
    { id: "difference", label: "Difference", numeric: true, render: (row) => row.difference },
    { id: "disputed", label: "Beyond tolerance", render: (row) => <Badge variant={row.disputed ? "warning" : "outline"}>{row.disputed ? "Disputed" : "Within"}</Badge> }
  ], [divergence.first, divergence.second]);
  return (
    <div role="region" aria-label={`Closes on ${divergence.date}`} className="space-y-2 text-sm" data-testid="strategy-builder-source-divergence">
      <p>
        On <LocalDateText value={divergence.date} />, <code className="font-mono">{divergence.rule}</code> entered on {divergence.takenBy} and
        not on {divergence.other}. {CAUSE_LABELS[divergence.cause]}. Trade result{" "}
        {divergence.relativePnl == null ? NOT_AVAILABLE : formatDecimal(divergence.relativePnl, 2, { signed: true })}.
      </p>
      {divergence.closes ? (
        <DenseDataTable ariaLabel={`Closes on ${divergence.date}, ${divergence.first} against ${divergence.second}`} columns={columns}
          rows={rows} getRowId={(row) => row.id} emptyText="No instrument to compare." />
      ) : (
        <p className="text-muted-foreground">This study did not retain the closes for this day. Run it again to see them.</p>
      )}
      <p className="text-xs leading-5 text-muted-foreground">The closes show what each source held that day. They do not prove why the rule fired on one and not the other.</p>
    </div>
  );
}
