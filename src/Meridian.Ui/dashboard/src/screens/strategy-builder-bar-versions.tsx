// Which stored data a research backtest reads when bars were downloaded more than once: a data
// cutoff for the run, the cutoff a finished run recorded, and revised daily bars.
// The host picks the version of each bar; nothing here re-derives that choice.
import { useEffect, useId, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { getStrategyBuilderBarVersions } from "@/lib/api/strategy-builder.api";
import { formatCount, formatQuantity, formatTimestamp, pluralizeCount } from "@/lib/format";
import { formatPrice, isRealDate, type BacktestForm } from "@/screens/strategy-builder-screen.view-model";
import type { StrategyBuilderBarVersion, StrategyBuilderBarVersions, StrategyBuilderChangedBar } from "@/types";

type FormChange = (update: (form: BacktestForm) => BacktestForm) => void;

/** `datetime-local` text, read as UTC, as the instant the host expects. */
export function cutoffFromInput(value: string): string {
  if (!value) return "";
  return `${value.length === 16 ? `${value}:00` : value}Z`;
}

const describe = (instant: string) => formatTimestamp(new Date(instant), { precision: "second" });

export function DataCutoffField({ form, error, onFormChange }: { form: BacktestForm; error?: string; onFormChange: FormChange }) {
  const id = useId();
  const cutoff = form.dataReceivedThrough;
  return (
    <div className="min-w-0">
      <label htmlFor={id} className="mb-1 block text-xs font-medium text-muted-foreground">Use data received up to (UTC)</label>
      <div className="flex flex-wrap items-center gap-2">
        <Input id={id} type="datetime-local" step={1} className="max-w-64" value={cutoff.slice(0, 19)} error={Boolean(error)}
          aria-describedby={[`${id}-hint`, error ? `${id}-error` : null].filter(Boolean).join(" ")}
          onChange={(event) => onFormChange((current) => ({ ...current, dataReceivedThrough: cutoffFromInput(event.target.value) }))} />
        {cutoff ? (
          <Button type="button" size="sm" variant="outline"
            onClick={() => onFormChange((current) => ({ ...current, dataReceivedThrough: "" }))}>
            Use all stored data
          </Button>
        ) : null}
      </div>
      <p id={`${id}-hint`} className="mt-1 text-xs leading-5 text-muted-foreground">
        Leave blank to read everything stored. Set it to repeat an earlier run: prices downloaded later are ignored. It does not cover
        Security Master records, so corporate actions recorded since can still change the result.
      </p>
      {error ? <p id={`${id}-error`} className="mt-1 text-xs leading-5 text-danger">{error}</p> : null}
    </div>
  );
}

/** The cutoff a finished run recorded, with a way to repeat the run on the same data. */
export function RunDataCutoff({ receivedThrough, current, onFormChange }: {
  receivedThrough: string | null | undefined;
  /** Cutoff in the form now. */
  current: string;
  onFormChange: FormChange;
}) {
  if (!receivedThrough) return null;
  return (
    <div className="flex flex-wrap items-center gap-2 text-xs leading-5 text-muted-foreground" data-testid="strategy-builder-run-cutoff">
      <span>This run read data received up to {describe(receivedThrough)}.</span>
      {current === receivedThrough ? <span>The next run uses the same data.</span> : (
        <Button type="button" size="sm" variant="outline"
          onClick={() => onFormChange((form) => ({ ...form, dataReceivedThrough: receivedThrough }))}>
          Use this data for the next run
        </Button>
      )}
    </div>
  );
}

type ListState =
  | { kind: "idle" }
  | { kind: "loading" }
  | { kind: "ready"; listing: StrategyBuilderBarVersions }
  | { kind: "failed"; message: string };

const COLUMNS: DenseDataTableColumn<StrategyBuilderChangedBar>[] = [
  { id: "session", label: "Session", rowHeader: true, sortValue: (row) => row.session, render: (row) => <LocalDateText value={row.session} fallback="Unknown" /> },
  { id: "symbol", label: "Instrument", sortValue: (row) => row.symbol, render: (row) => <code className="font-mono">{row.symbol}</code> },
  { id: "source", label: "Source", sortValue: sourceLabel, render: (row) => <span className="whitespace-nowrap">{sourceLabel(row)}</span> },
  { id: "basis", label: "Price basis", sortValue: (row) => row.priceBasis, render: (row) =>
    row.priceBasis === "Unknown" && row.isAdjusted != null
      ? (row.isAdjusted ? "Not declared (legacy adjusted flag)" : "Not declared (legacy unadjusted flag)")
      : PRICE_BASIS_LABELS[row.priceBasis] ?? row.priceBasis },
  { id: "versions", label: "Versions, oldest first", render: (row) => (
    <>
      {row.projectionProblem ? <p className="border-l-2 border-warning pl-2 text-xs font-medium leading-5 text-foreground">{row.projectionProblem}</p> : null}
      <Versions versions={row.versions} />
    </>
  ) }
];

const PRICE_BASIS_LABELS: Record<string, string> = {
  Raw: "As traded", SplitAdjusted: "Split adjusted", FullyAdjusted: "Fully adjusted", Unknown: "Not declared"
};

function sourceLabel(row: StrategyBuilderChangedBar) {
  const feed = row.versions[0]?.aggregateWindow?.feed;
  return feed ? `${row.source} · ${feed.toUpperCase()}` : row.source;
}

function sessionLabel(value?: string | null) {
  if (value === "regular") return " (regular session)";
  if (value === "full") return " (full session)";
  return value ? ` (${value})` : "";
}

function Versions({ versions }: { versions: StrategyBuilderBarVersion[] }) {
  return (
    <ul className="min-w-72 space-y-2 py-1">
      {versions.map((version, index) => (
        <li key={`${version.receivedAtUtc ?? "undated"}:${index}`} className="flex flex-wrap items-center gap-x-2 text-xs leading-5">
          <span className="font-mono tabular-nums">
            Close {formatPrice(version.close)}{sessionLabel(version.aggregateWindow?.priceSession)}
          </span>
          {version.used ? <Badge variant="success">Used</Badge> : null}
          {version.selectedWithinSeries ? <Badge variant="outline">Selected within series</Badge> : null}
          {version.afterCutoff ? <Badge variant="outline">After the cutoff</Badge> : null}
          {version.aggregateWindow?.delayed ? <Badge variant="outline">Delayed</Badge> : null}
          <span className="text-muted-foreground">
            {version.receivedAtUtc ? `Received ${describe(version.receivedAtUtc)}` : "Receipt time not recorded"}
          </span>
          <div className="flex w-full flex-wrap gap-x-3 font-mono tabular-nums">
            <span className="text-muted-foreground">Open {formatPrice(version.open)}, high {formatPrice(version.high)}, low {formatPrice(version.low)}</span>
            <span>Volume {version.volumeStatus === "Unavailable" ? "unavailable"
              : version.volumeStatus === "NotApplicable" ? "not applicable" : version.exactVolume ?? formatQuantity(version.volume)}{sessionLabel(version.aggregateWindow?.volumeSession)}</span>
            {version.aggregateWindow?.tradeCount != null ? <span>Trades {formatCount(version.aggregateWindow.tradeCount)}</span> : null}
            {version.vwapText != null ? <span>VWAP {version.vwapText}{sessionLabel(version.aggregateWindow?.vwapSession)}</span> : null}
          </div>
        </li>
      ))}
    </ul>
  );
}

/** Lists revised bars, including changes to volume, VWAP or count alone. */
export function ChangedBarsPanel({ form, symbols }: { form: BacktestForm; symbols: readonly string[] }) {
  const [state, setState] = useState<ListState>({ kind: "idle" });
  const request = useRef<AbortController | null>(null);
  const from = form.from.trim();
  const to = form.to.trim();
  const names = [...new Set(symbols.map((symbol) => symbol.trim()).filter(Boolean))];
  const scope = JSON.stringify([names, from, to, form.dataReceivedThrough]);
  const blocker = names.length === 0 ? "Add an instrument first."
    : !isRealDate(from) || !isRealDate(to) || from > to ? "Choose the run's dates first." : null;

  // A list for other instruments, dates or cutoff would mark the wrong versions as used.
  useEffect(() => {
    setState({ kind: "idle" });
    return () => request.current?.abort();
  }, [scope]);

  const load = () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    setState({ kind: "loading" });
    getStrategyBuilderBarVersions(names, from, to, form.dataReceivedThrough || undefined, { signal: controller.signal })
      .then((listing) => {
        if (!controller.signal.aborted) setState(listing.error ? { kind: "failed", message: listing.error } : { kind: "ready", listing });
      })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted) setState({ kind: "failed", message: reason instanceof Error ? reason.message : "Unknown error" });
      });
  };

  return (
    <section aria-label="Revised daily bars" className="min-w-0 space-y-2" data-testid="strategy-builder-bar-versions">
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" size="sm" variant="outline" busy={state.kind === "loading"} busyLabel="Checking stored bars"
          disabled={blocker !== null} disabledReason={blocker} onClick={load}>
          Check for revised bars
        </Button>
        <span className="text-xs leading-5 text-muted-foreground">
          {blocker ?? "Compare changes to prices, volume, trade count or VWAP and see which version a run would use."}
        </span>
      </div>
      <div aria-live="polite" className="space-y-2">
        {state.kind === "failed" ? <p className="text-xs leading-5 text-danger">Revised bars could not be listed. {state.message}</p> : null}
        {state.kind === "ready" && state.listing.changedSessions === 0 ? (
          <p className="text-xs leading-5 text-muted-foreground">No stored bars changed for these instruments and dates.</p>
        ) : null}
        {state.kind === "ready" && state.listing.changedSessions > 0 ? (
          <>
            <p className="text-xs leading-5 text-foreground">
              {pluralizeCount(state.listing.changedSessions, "daily bar")} changed.
              {state.listing.bars.length < state.listing.changedSessions ? ` The latest ${formatCount(state.listing.bars.length)} are listed.` : ""}
            </p>
            <DenseDataTable ariaLabel="Revised daily bars" columns={COLUMNS} rows={state.listing.bars}
              getRowId={(row) => JSON.stringify([row.symbol, row.source, row.priceBasis, row.isAdjusted, row.session, row.versions[0]?.aggregateWindow?.feed])}
              emptyText="No revised bars." />
          </>
        ) : null}
      </div>
    </section>
  );
}
