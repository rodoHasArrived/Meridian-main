import { useEffect, useMemo, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { apiGetJson } from "@/lib/api";
import { describeApiError, isApiError } from "@/lib/api-errors";
import { executionSessionTcaEndpoint } from "@/lib/workstation-endpoints";
import { buildPaperSessionTcaView, type SessionTcaReport, type TcaSymbolRow, type TcaValueRow } from "./trading-screen.paper-session-tca.view-model";

const SYMBOL_COLUMNS: DenseDataTableColumn<TcaSymbolRow>[] = [
  { id: "symbol", label: "Symbol", rowHeader: true, render: (row) => <span className="font-mono font-semibold">{row.symbol}</span> },
  { id: "fills", label: "Fills", numeric: true, render: (row) => row.fills },
  { id: "buyNotional", label: "Buy notional", numeric: true, render: (row) => row.buyNotional },
  { id: "sellNotional", label: "Sell notional", numeric: true, render: (row) => row.sellNotional },
  { id: "avgBuy", label: "Avg buy", numeric: true, render: (row) => row.avgBuyPrice },
  { id: "avgSell", label: "Avg sell", numeric: true, render: (row) => row.avgSellPrice },
  { id: "commission", label: "Commission", numeric: true, render: (row) => row.commission },
  { id: "rate", label: "Rate", numeric: true, render: (row) => row.rate }
];

type LoadTca = (sessionId: string, signal: AbortSignal) => Promise<SessionTcaReport>;

const defaultLoadTca: LoadTca = (sessionId, signal) =>
  apiGetJson<SessionTcaReport>(executionSessionTcaEndpoint(sessionId), { signal, allowDevelopmentFallback: false });

/**
 * Transaction cost analysis for one paper session, read on demand from the server-computed
 * `SessionTcaReporter` result. Reading it changes nothing; a refused or missing report is stated
 * rather than rendered as zero cost.
 */
export function PaperSessionTcaPanel({ sessionId, loadTca = defaultLoadTca }: { sessionId: string; loadTca?: LoadTca }) {
  const controller = useRef<AbortController | null>(null);
  const [status, setStatus] = useState<"idle" | "loading" | "missing" | "available">("idle");
  const [report, setReport] = useState<SessionTcaReport | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => () => controller.current?.abort(), []);
  const view = useMemo(() => (report ? buildPaperSessionTcaView(report) : null), [report]);

  const load = async () => {
    if (controller.current) return;
    const request = new AbortController();
    controller.current = request;
    setStatus("loading");
    setError(null);
    try {
      const result = await loadTca(sessionId, request.signal);
      if (result?.sessionId !== sessionId) throw new Error("The transaction cost report belongs to another paper session.");
      if (!request.signal.aborted) {
        setReport(result);
        setStatus("available");
      }
    } catch (failure) {
      if (request.signal.aborted) return;
      setReport(null);
      if (isApiError(failure) && failure.status === 404) setStatus("missing");
      else {
        setStatus("idle");
        setError(describeApiError(failure, "The transaction cost analysis could not be read.").summary);
      }
    } finally {
      if (controller.current === request) controller.current = null;
    }
  };

  return <section className="space-y-3 border-t border-border pt-3" aria-label="Paper session transaction costs">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <p className="text-xs font-semibold uppercase tracking-[0.14em] text-muted-foreground">Transaction costs</p>
      <Button variant="outline" size="sm" disabled={status === "loading"} onClick={() => void load()}>
        {status === "loading" ? "Analysing transaction costs…" : view ? "Refresh transaction costs" : "Review transaction costs"}
      </Button>
    </div>
    {status === "missing"
      ? <p role="status" className="text-sm text-muted-foreground">This session is not available to you or no longer exists, so its costs cannot be analysed.</p>
      : null}
    {error ? <StatusBanner tone="danger" role="alert" title="Transaction costs unavailable" detail={error} /> : null}
    {view ? (view.isEmpty
      ? <p role="status" className="text-sm text-muted-foreground">{view.emptyText}</p>
      : <>
        <StatusBanner tone={view.coverageTone} title={view.coverageTitle} detail={view.coverageDetail} />
        <TcaRows label="Session costs" rows={view.costRows} />
        <TcaRows label="Execution quality" rows={view.qualityRows} />
        <DenseDataTable columns={SYMBOL_COLUMNS} rows={view.symbolRows} getRowId={(row) => row.symbol} ariaLabel="Costs by symbol" emptyText="No symbol costs." />
        <div className="space-y-1">
          <p className="text-sm text-foreground">{view.outlierText}</p>
          {view.outlierRows.length > 0
            ? <ul className="space-y-1 text-xs font-mono" aria-label="Commission outliers">
              {view.outlierRows.map((row) => <li key={row.key}>
                {row.symbol} · order {row.orderId} · {row.rate} · commission {row.commission} on {row.notional} · {row.filledAtLabel}
              </li>)}
            </ul>
            : null}
        </div>
        <p className="text-xs text-muted-foreground">{view.provenanceText}</p>
        <p className="text-xs text-muted-foreground">{view.scopeText}</p>
      </>) : null}
  </section>;
}

function TcaRows({ label, rows }: { label: string; rows: TcaValueRow[] }) {
  return <dl className="grid gap-2 text-sm sm:grid-cols-2" aria-label={label}>
    {rows.map((row) => <div key={row.label} className="data-grid-surface px-3 py-2">
      <dt className="text-xs font-semibold text-muted-foreground">{row.label}</dt>
      <dd className="mt-1 font-mono text-foreground">{row.value}</dd>
      {row.detail ? <dd className="mt-0.5 text-xs text-muted-foreground">{row.detail}</dd> : null}
    </div>)}
  </dl>;
}
