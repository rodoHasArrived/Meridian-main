import { Checkbox } from "@/components/ui/checkbox";
import { Button } from "@/components/ui/button";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import {
  CompareSheet,
  CompareTray,
  SelectionCompareProvider,
  useSelectionCompare,
  type CompareSheetColumn
} from "@/components/charts/SelectionCompare";
import { StrategyRunPortfolioStudyPanel } from "@/screens/strategy-screen.portfolio-study";
import { useStrategyEquityPathCompare } from "@/screens/strategy-screen.equity-paths.view-model";
import type { StrategyRunRecord } from "@/types";

/** Drops a run from the equity-path set when the run library no longer lists it. */
function EquityPathCompareRowSync({ runIds }: { runIds: readonly string[] }) {
  const { items, remove } = useSelectionCompare();
  useEffect(() => {
    for (const item of items) {
      if (!runIds.includes(item.id)) {
        remove(item.id);
      }
    }
  }, [items, remove, runIds]);
  return null;
}

/**
 * Equity paths on one scale for the Strategy run library: the design-system SelectionCompare
 * tray and inline sheet, wired the way the package's strategy-runs template wires them. The set
 * (up to six runs) stays independent until the operator transfers candidates.
 */
export function StrategyRunEquityPathCompare({ runs, children, onCompare, blocked }: {
  runs: StrategyRunRecord[];
  children: ReactNode;
  onCompare?: (ids: string[]) => void;
  blocked?: boolean;
}) {
  const equityPaths = useStrategyEquityPathCompare(runs);
  const runIds = useMemo(() => runs.map((run) => run.id), [runs]);
  const { viewFor } = equityPaths;
  const tableColumns = useMemo<CompareSheetColumn[]>(() => [
    { id: "curve-dates", label: "Curve dates", render: (item) => viewFor(item.id).curveDatesText },
    { id: "curve-points", label: "Curve points", numeric: true, render: (item) => viewFor(item.id).curvePointsText },
    { id: "initial-equity", label: "Initial equity (reported)", numeric: true, render: (item) => viewFor(item.id).initialEquityText },
    { id: "final-equity", label: "Final equity (reported)", numeric: true, render: (item) => viewFor(item.id).finalEquityText }
  ], [viewFor]);

  return (
    <SelectionCompareProvider
      max={equityPaths.maxRuns}
      categories={equityPaths.categories}
      format={equityPaths.formatIndex}
      onChange={equityPaths.onCompareSetChange}
      onOpenChange={equityPaths.onSheetOpenChange}
    >
      <EquityPathCompareRowSync runIds={runIds} />
      <CompareTray
        label="runs to compare"
        emptyLabel={`Tick ▢ Chart on two or more runs to compare their equity paths on one scale (up to ${equityPaths.maxRuns}). Choose two to four candidates to compare, exactly two to inspect differences, or one completed backtest for paper review.`}
        regionLabel="Equity path comparison set"
        compareLabel={(count) => count >= 2 ? `Chart ${count} equity paths` : "Chart equity paths"}
        compareDisabledReason="Tick ▢ Chart on at least two runs to chart their equity paths."
        removeLabel={(item) => `Remove ${item.title} from the equity path set`}
        fullLabel={(max) => `Set is full (${max}). Remove a run to chart another.`}
      />
      {onCompare && <ChartTransfer onCompare={onCompare} blocked={blocked} />}
      <CompareSheet
        mode="inline"
        title="Equity paths on one scale"
        footerLabel="Total return"
        footerValue={equityPaths.totalReturnFor}
        seriesFor={equityPaths.seriesFor}
        categoryLabels={equityPaths.categoryLabels}
        tableColumns={tableColumns}
        itemColumnLabel="Run"
        closeLabel="Close equity path chart"
        basis={(
          <ul className="list-disc space-y-1 pl-5">
            <li>{equityPaths.basisText.value}</li>
            <li>{equityPaths.basisText.category}</li>
            <li>{equityPaths.basisText.footer}</li>
            <li>{equityPaths.basisText.asOf}</li>
          </ul>
        )}
      />
      <StrategyRunPortfolioStudyPanel />
      {children}
    </SelectionCompareProvider>
  );
}

function ChartTransfer({ onCompare, blocked }: { onCompare: (ids: string[]) => void; blocked?: boolean }) {
  const { items } = useSelectionCompare();
  const [picks, setPicks] = useState<string[] | null>(null);
  if (items.length < 2) return null;
  const choose = items.length > 4;
  const selected = items.filter(item => !choose || picks?.includes(item.id)).map(item => item.id);
  const reason = blocked ? "Wait for the current command to finish."
    : selected.length < 2 ? "Choose two to four runs." : null;
  return <section aria-label="Compare charted runs" className="space-y-2 text-xs">
    {choose && !picks ? <Button size="sm" onClick={() => setPicks([])}>Choose comparison candidates</Button> : <>
      {choose && <fieldset className="grid gap-2 sm:grid-cols-2">
        <legend className="mb-1">Choose two to four runs · {selected.length} selected{selected.length === 4 && " · Remove one to choose another"}</legend>
        {items.map(item => <Checkbox
          key={item.id}
          label={`${item.title} · ${item.id.slice(-8)}`}
          checked={selected.includes(item.id)}
          disabled={selected.length === 4 && !selected.includes(item.id)}
          onCheckedChange={checked => setPicks(checked ? [...selected, item.id] : selected.filter(id => id !== item.id))}
        />)}
      </fieldset>}
      <div className="flex flex-wrap items-center gap-2">
        <Button size="sm" disabled={!!reason} disabledReason={reason} onClick={() => {
          onCompare(selected);
          setPicks(null);
        }}>Compare these runs</Button>
        <span>{reason ?? "Replaces the analytical selection and clears any paper review. Chart membership stays unchanged."}</span>
      </div>
    </>}
  </section>;
}
