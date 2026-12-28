import { useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { formatMoney } from "@/lib/format";
import { STRATEGY_DESIGNER_API_ENDPOINTS as endpoints } from "@/lib/workstation-endpoints";

interface Cell {
  cellId: string;
  label: string;
  kind: string;
  source: string;
  parameters?: Record<string, string>;
}

interface Design {
  universe: string[];
  cells: Cell[];
}

interface Replay {
  revision: string;
  inputHash: string;
  rows: {
    date: string;
    cash: number;
    equity: number;
    holdings: Record<string, number>;
    orders: { symbol: string; quantity: number; fillPrice: number | null; status: string }[];
    decisions: { symbol: string; cellId: string; outcome: string }[];
  }[];
}

const sample = `2026-01-05,100,50
2026-01-06,100,50
2026-01-07,100,50
2026-01-08,100,50
2026-01-09,100,50
2026-01-12,105,60
2026-01-13,100,55
2026-01-14,100,49
2026-01-15,100,48`;

function observations(text: string, symbols: string[]) {
  return text.trim().split(/\r?\n/).map((line, index) => {
    const [date, ...values] = line.split(",").map(value => value.trim());
    if (!date || values.length !== symbols.length || values.some(v => !/^\d+(\.\d+)?$/.test(v) || !Number.isFinite(Number(v)))) {
      throw new Error(`Row ${index + 1} needs a date and one decimal price per symbol.`);
    }
    return { date, marks: Object.fromEntries(symbols.map((symbol, i) => [symbol, Number(values[i])])) };
  });
}

function usd(value: number) {
  return formatMoney(value, { currency: "USD", decimals: 2 });
}

export function DesignerReplayPanel() {
  const [design, setDesign] = useState<Design>();
  const [prices, setPrices] = useState(sample);
  const [cash, setCash] = useState("10000");
  const [result, setResult] = useState<(Replay & { artifact: string })>();
  const [baseline, setBaseline] = useState<Replay>();
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);

  function invalidate() {
    setResult(undefined);
    setError("");
  }

  async function run() {
    invalidate();
    setBusy(true);
    try {
      if (!design) {
        setDesign(await apiGetJson<Design>(endpoints.replay, { allowDevelopmentFallback: false }));
      } else {
        const request = { document: design, initialCash: Number(cash), sessions: observations(prices, design.universe) };
        const response = await apiPostJson<Replay>(endpoints.replay, request, { allowDevelopmentFallback: false });
        setResult({ ...response, artifact: JSON.stringify(request, null, 2) });
      }
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "Replay unavailable.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <details className="rounded-lg border border-border/70 bg-secondary/15 px-4 py-3">
      <summary className="cursor-pointer font-semibold text-foreground">Historical replay · staged equity rotation</summary>
      <p className="my-3 text-sm text-muted-foreground">
        Explore a separate template with editable synthetic closes. Orders fill at the next supplied mark, cash only, without fees.
        This research-only replay cannot submit orders or produce promotion evidence.
      </p>
      {design && (
        <fieldset disabled={busy} className="mb-3 grid min-w-0 gap-4 text-sm lg:grid-cols-2" onChange={invalidate}>
          <div className="grid gap-2">
            {design.cells.map(cell => {
              const key = cell.kind === "trade" ? "sizingValue" : cell.kind === "universe-builder" ? "includeRules" : null;
              return (
                <label key={cell.cellId}>{cell.label}{cell.kind === "trade" ? " (fraction of AUM)" : ""}
                  <Input className="font-mono" value={key ? cell.parameters?.[key] ?? "" : cell.source}
                    onChange={event => {
                      const value = event.target.value;
                      const edited = key ? { ...cell, parameters: { ...cell.parameters, [key]: value } } : { ...cell, source: value };
                      setDesign({ ...design, cells: design.cells.map(c => c === cell ? edited : c) });
                    }} />
                </label>
              );
            })}
          </div>
          <div className="space-y-3">
            <label className="block">Initial cash (USD)
              <Input type="number" min="0" value={cash} onChange={event => setCash(event.target.value)} />
            </label>
            <label className="block">Session date, {design.universe.join(", ")}
              <TextArea className="block w-full font-mono"
                rows={9} value={prices} onChange={event => setPrices(event.target.value)} />
            </label>
            <p className="text-xs leading-5 text-muted-foreground">
              After five warm-up sessions, HIGH_5D and SMA_5D use the previous five closes. The highest qualifying score wins one slot.
              A holding must pass the hold rule, universe and risk checks, and remain selected.
            </p>
          </div>
        </fieldset>
      )}
      <Button type="button" disabled={busy} onClick={run}>{busy ? "Working…" : design ? "Replay observations" : "Load staged rotation"}</Button>
      {error && <p role="alert" className="mt-2 break-words text-sm text-destructive">{error}</p>}
      {result && (
        <div className="mt-3 space-y-2 text-sm">
          <p role="status">{result.rows.length} sessions · Final equity {usd(result.rows[result.rows.length - 1]!.equity)}</p>
          <div className="flex flex-wrap items-center gap-3">
            <Button type="button" variant="secondary" onClick={() => setBaseline(result)}>Pin as baseline</Button>
            <a className="text-primary underline" download="designer-replay.json"
              href={"data:application/json;charset=utf-8," + encodeURIComponent(result.artifact)}>Download replay inputs</a>
          </div>
          {baseline && (
            <p className="break-all text-xs">
              Baseline equity {usd(baseline.rows[baseline.rows.length - 1]!.equity)} ·
              {baseline.revision === result.revision ? " Same strategy revision" : " Different strategy revision"} ·
              {baseline.inputHash === result.inputHash ? " Identical inputs" : " Inputs changed"} · Baseline hash {baseline.inputHash}
            </p>
          )}
          <div className="max-h-96 overflow-auto">
            <DenseDataTable
              ariaLabel="Historical replay results"
              caption="Historical replay results"
              rows={result.rows}
              getRowId={row => row.date}
              emptyText="No observations."
              columns={[
                { id: "date", label: "Session", render: row => row.date },
                { id: "cash", label: "Cash", render: row => usd(row.cash) },
                { id: "equity", label: "Equity", render: row => usd(row.equity) },
                { id: "shares", label: "Shares", render: row => Object.entries(row.holdings).map(([s, n]) => s + " " + n).join(", ") || "Flat" },
                { id: "orders", label: "Orders", render: row => row.orders.map(o => [o.symbol, o.quantity, o.status, o.fillPrice == null ? null : usd(o.fillPrice)].join(" ")).join(", ") || "No orders" },
                { id: "trace", label: "Decisions", render: row => <details><summary className="cursor-pointer">Trace ({row.decisions.length})</summary>
                  {row.decisions.map((d, i) => <p key={i}>{d.symbol} · {d.cellId} · {d.outcome}</p>)}
                </details> }
              ]}
            />
          </div>
          <p className="break-all font-mono text-xs text-muted-foreground">Revision {result.revision}<br />Inputs {result.inputHash}</p>
        </div>
      )}
    </details>
  );
}
