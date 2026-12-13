// Research readiness of a frozen population: before backtesting, show whether each member's stored
// history supports the backtest window (identity, price basis and source, coverage of both ends,
// warm-up and gaps), and offer to backtest only the members that are not blocked. Reads only; the
// population is never changed and nothing here creates an order.
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { LocalDateText } from "@/components/ui/local-date-text";
import { formatPercent } from "@/lib/format";
import type {
  StrategyBuilderPopulationMemberReadiness,
  StrategyBuilderPopulationReadinessResponse,
  StrategyBuilderReadinessVerdict
} from "@/types";

export const READINESS_VERDICT_LABELS: Record<StrategyBuilderReadinessVerdict, string> = {
  Ready: "Ready",
  Limited: "Limited",
  NotReady: "Not ready"
};

/** Parses the warm-up field: blank is none; otherwise a whole number of bars from 0 to 1,260. */
export interface WarmupPlan {
  ok: boolean;
  bars: number;
  error: string | null;
}

export function planWarmupBars(text: string): WarmupPlan {
  const trimmed = text.trim();
  if (trimmed === "") return { ok: true, bars: 0, error: null };
  if (!/^\d+$/.test(trimmed)) return { ok: false, bars: 0, error: "Warm-up must be a whole number of bars." };
  const bars = Number(trimmed);
  return bars > 1260 ? { ok: false, bars: 0, error: "Warm-up may be at most 1,260 bars." } : { ok: true, bars, error: null };
}

/** One line saying how many members can be backtested over the window. */
export function summariseReadiness(response: StrategyBuilderPopulationReadinessResponse): string {
  const total = response.members?.length ?? 0;
  const window = `${response.request.from} to ${response.request.to}`;
  const parts = [`${response.ready} ready`, `${response.limited} limited`, `${response.notReady} not ready`];
  return `${parts.join(", ")} of ${total} members for ${window}${response.complete ? "." : " — incomplete: some members could not be read."}`;
}

function share(value: number | null | undefined): string {
  return value === null || value === undefined
    ? "Not judged"
    : formatPercent(value * 100, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
}

const VERDICT_TONE: Record<StrategyBuilderReadinessVerdict, string | undefined> = {
  Ready: undefined,
  Limited: "font-semibold text-warning",
  NotReady: "font-semibold text-danger"
};

const COLUMNS: DenseDataTableColumn<StrategyBuilderPopulationMemberReadiness>[] = [
  { id: "member", label: "Member", rowHeader: true, render: (row) => <span className="font-mono font-semibold">{row.symbol}</span> },
  { id: "verdict", label: "Readiness", render: (row) => <span className={VERDICT_TONE[row.verdict]}>{READINESS_VERDICT_LABELS[row.verdict]}</span> },
  {
    id: "history", label: "Bars in window",
    render: (row) => row.firstBar && row.lastBar
      ? <span className="text-xs">{row.barsInWindow} from <LocalDateText value={row.firstBar} /> to <LocalDateText value={row.lastBar} /> · {row.warmupBarsAvailable} before</span>
      : <span className="text-xs text-muted-foreground">None</span>
  },
  { id: "coverage", label: "Session coverage", align: "right", render: (row) => <span className="font-mono text-xs">{share(row.sessionCoverage)}</span> },
  {
    id: "findings", label: "Why",
    render: (row) => row.findings.length === 0
      ? <span className="text-xs text-muted-foreground">Nothing found</span>
      : (
        <ul className="list-disc pl-4 text-xs">
          {row.findings.map((finding) => (
            <li key={`${finding.code}-${finding.detail}`}>
              <span className="font-mono">{finding.code}</span>: {finding.detail}
            </li>
          ))}
        </ul>
      )
  }
];

export function PopulationReadinessPanel({ response, busy, onBacktestReady }: {
  response: StrategyBuilderPopulationReadinessResponse;
  busy: boolean;
  onBacktestReady: () => void;
}) {
  const runnable = response.ready + response.limited;
  return (
    <div className="space-y-2 rounded-[var(--radius-card)] border border-border/70 p-3 text-sm" data-testid="discovery-population-readiness">
      <p role="status">{summariseReadiness(response)}</p>
      <p className="text-xs text-muted-foreground">
        Judged on {response.request.priceBasis === "Adjusted" ? "adjusted" : "as-traded"} bars{response.request.barSource ? ` from ${response.request.barSource}` : ""} against
        {" "}{response.referenceSessions} sessions on which any member has a bar · content hash <span className="font-mono">{response.contentHash.slice(0, 12)}…</span>
      </p>
      {(response.warnings ?? []).map((warning) => <p key={warning} className="text-xs text-warning">{warning}</p>)}
      <DenseDataTable ariaLabel="Member readiness" columns={COLUMNS} rows={response.members ?? []} getRowId={(row) => row.identityKey}
        getRowAriaLabel={(row) => row.symbol} tableClassName="min-w-[640px]" maxVisibleRows={null} emptyText="No members were checked." />
      <ul className="list-disc pl-4 text-xs text-muted-foreground">
        {(response.limitations ?? []).map((limitation) => <li key={limitation}>{limitation}</li>)}
      </ul>
      <Button type="button" size="sm" variant="outline" busy={busy} busyLabel="Backtesting" disabled={busy || runnable === 0 || !response.complete}
        onClick={onBacktestReady}>
        Backtest the {runnable} members that are not blocked
      </Button>
    </div>
  );
}
