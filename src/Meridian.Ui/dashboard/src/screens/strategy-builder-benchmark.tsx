// Benchmark-relative figures for a Strategy Builder backtest that named a benchmark symbol.
import { useMemo } from "react";
import { MetricTile } from "@/components/data/metric-tile";
import { Callout } from "@/components/ui/callout";
import type { BenchmarkRelativeMetrics } from "@/types";
import { buildBenchmarkReading } from "@/screens/strategy-builder-benchmark.view-model";

export function BenchmarkComparison({ metrics }: { metrics: BenchmarkRelativeMetrics | null | undefined }) {
  const reading = useMemo(() => buildBenchmarkReading(metrics), [metrics]);
  if (!reading) return null;

  if (!reading.available) {
    return (
      <section aria-label="Benchmark comparison" className="min-w-0" data-testid="strategy-builder-benchmark">
        <Callout tone="warning" title={reading.title}>
          <span className="text-foreground">{reading.unavailableReason}</span>{" "}
          <span className="text-muted-foreground">No benchmark figure is shown in its place. {reading.basis}</span>
        </Callout>
      </section>
    );
  }

  return (
    <section aria-label="Benchmark comparison" className="min-w-0 space-y-2" data-testid="strategy-builder-benchmark">
      <h4 className="text-sm font-semibold text-foreground">{reading.title}</h4>
      <div className="grid gap-3 [grid-template-columns:repeat(auto-fit,minmax(11rem,1fr))]">
        {reading.tiles.map((tile) => (
          <MetricTile key={tile.id} label={tile.label} value={tile.value} tone={tile.tone}
            ariaLabel={`${tile.label}: ${tile.value}`} />
        ))}
      </div>
      <p className="text-xs leading-5 text-muted-foreground">
        {reading.basis} The benchmark is read from the same stored data as the run and is never traded. Returns are fractions of value
        over the shared dates; alpha, tracking error and the information ratio are annualized.
      </p>
    </section>
  );
}
