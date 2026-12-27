import { Select } from "@/components/ui/select";
import { formatNumber, formatTimestamp } from "@/lib/format";
import type { RunPortfolioDrillInSummary } from "@/types/run-portfolio-drill-in";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { useEffect, useLayoutEffect, useRef, useState, type ComponentType } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { MarkFreshnessCell } from "@/components/meridian/mark-freshness-cell";
import { presentMarkFreshness } from "@/lib/mark-freshness";
import { Input } from "@/components/ui/input";
import { getRunPortfolioDrillIn, getRunReviewPacket } from "@/lib/api";
import { ApiError } from "@/lib/api-errors";
import { researchPath, runContext } from "@/lib/run-context";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import type { EquityCurveSummary, StrategyRunReviewPacket } from "@/types";
import "./run-investigation.css";

const amount = (value?: number | null) => formatNumber(value, { maximumFractionDigits: 8 });
const timestamp = (value: string) => formatTimestamp(value, { timeZone: "UTC", precision: "second" });
const sections = { activity: "Attribution & fills", curve: "Equity & drawdown", cash: "Cash flows", review: "Review evidence" };
type Chart = ComponentType<{ profile: EquityCurveSummary; runTitle: string }>;

export function RunInvestigation({ runId, chart: Chart }: { runId: string; chart: Chart }) {
  const [params, setParams] = useSearchParams();
  const [result, setResult] = useState<RunPortfolioDrillInSummary>();
  const [failure, setFailure] = useState("");
  const [revision, retry] = useState(0);
  const [busy, setBusy] = useState(true);
  useEffect(() => {
    const controller = new AbortController();
    setBusy(true);
    setFailure("");
    getRunPortfolioDrillIn(runId, controller.signal).then(data => {
      if (controller.signal.aborted) return;
      if (data.schemaVersion !== "v1" || data.runId !== runId || data.summary?.runId !== runId ||
          [data.portfolio, data.attribution, data.drawdownProfile, data.cashFlow, data.trades].some(slice => slice && slice.runId !== runId)) {
        throw new Error("Inconsistent evidence");
      }
      setResult(data);
    }).catch(error => {
      if (controller.signal.aborted) return;
      setResult(undefined);
      setFailure(error instanceof ApiError && [401, 403, 404].includes(error.status)
        ? "Run unavailable in this operating scope." : "Could not verify the requested run evidence.");
    }).finally(() => { if (!controller.signal.aborted) setBusy(false); });
    return () => controller.abort();
  }, [runId, revision]);

  const active = params.get("section") ?? "activity";
  const symbol = params.get("symbol");
  const fillId = params.get("fillId");
  const context = runContext(params);
  const update = (changes: Record<string, string | null>) => {
    const next = new URLSearchParams(context);
    for (const [key, value] of Object.entries(changes)) {
      if (value) next.set(key, value);
      else next.delete(key);
    }
    setParams(next);
  };
  const summary = result?.summary;
  const portfolio = result?.portfolio;
  return <section className="run-investigation space-y-4" aria-label="Run investigation">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <Link to={researchPath(params)}>← {params.has("compare") || params.has("comparisonRunId") ? "Return to comparison" : "Return to runs"}</Link>
      <Button size="sm" variant="outline" disabled={busy} onClick={() => retry(revision + 1)}>{busy ? "Loading evidence…" : failure || result?.failedSections?.length ? "Retry evidence" : "Refresh evidence"}</Button>
    </div>
    {failure && <p role="alert">{failure}</p>}
    {busy && <p role="status">Reading retained evidence for {runId}…</p>}
    {result && summary && <>
      <header className="panel-surface space-y-2 p-4">
        <div className="eyebrow-label">{summary.mode} · {summary.status} · {summary.engine}</div>
        <h1 className="text-xl font-semibold">{summary.strategyName}</h1>
        <p>Run {runId} · Portfolio {portfolio?.portfolioId ?? summary.portfolioId ?? "unavailable"} · {summary.datasetReference ?? summary.feedReference ?? "Source unavailable"}</p>
        <p className="text-muted-foreground">Updated {timestamp(result.asOf)} · Run currency unverified</p>
        <dl className="grid grid-cols-2 gap-3 pt-2 lg:grid-cols-5">
          {([["Net P&L", summary.netPnl], ["Realized P&L", result.attribution?.totalRealizedPnl],
             ["Unrealized P&L", result.attribution?.totalUnrealizedPnl], ["Commissions", result.attribution?.totalCommissions],
             ["Financing", portfolio?.financing]] as const).map(([label, value]) =>
            <div key={label}><dt className="text-muted-foreground">{label}</dt><dd className="font-mono text-base">{amount(value)}</dd></div>)}
        </dl>
      </header>
      {!!result.failedSections?.length && <p role="alert">Partial evidence · failed to load {result.failedSections.join(", ")}. Retry evidence above.</p>}
      <nav aria-label="Run evidence" className="flex flex-wrap items-center gap-2">
        {Object.entries(sections).map(([id, label]) => <Button key={id} size="sm" variant={active === id ? "default" : "outline"}
          aria-pressed={active === id} onClick={() => update({ section: id })}>{label}</Button>)}
        <Link to={routes.strategyRunLedger + "?" + context}>Open run ledger →</Link>
      </nav>
      {active === "curve" ? result.drawdownProfile && result.drawdownProfile.points.length >= 2
        ? <Chart profile={result.drawdownProfile} runTitle={summary.strategyName} />
        : <p role="status">Insufficient retained snapshots for an equity curve.</p>
      : active === "cash" ? <CashFlows result={result} />
      : active === "review" ? <Review key={revision} runId={runId} fund={params.get("fundAccountId") ?? undefined} />
      : <Activity key={symbol} result={result} symbol={symbol} fillId={fillId} update={update} />}
    </>}
  </section>;
}

function Activity({ result, symbol, fillId, update }: {
  result: RunPortfolioDrillInSummary; symbol: string | null; fillId: string | null;
  update: (changes: Record<string, string | null>) => void;
}) {
  const [params] = useSearchParams();
  const key = JSON.stringify(["meridian:run-activity", params.get("fundAccountId"), result.runId, symbol]);
  const panel = useRef<HTMLDivElement>(null);
  const [saved] = useState(() => {
    try {
      const value = JSON.parse(sessionStorage.getItem(key) ?? "{}");
      return {
        order: value.order === "asc" || value.order === "desc" ? value.order : "impact",
        filter: typeof value.filter === "string" ? value.filter : "",
        page: Number.isSafeInteger(value.page) && value.page > 0 ? value.page : 0,
        scroll: Number.isFinite(value.scroll) ? value.scroll : 0
      };
    } catch {
      return { order: "impact", filter: "", page: 0, scroll: 0 };
    }
  });
  const [order, setOrder] = useState<"impact" | "asc" | "desc">(saved.order);
  const [filter, setFilter] = useState<string>(saved.filter);
  const [page, setPage] = useState<number>(saved.page);
  useLayoutEffect(() => {
    const scrollHost = panel.current?.closest(".workbench-scroll");
    if (scrollHost && saved.scroll) scrollHost.scrollTop = saved.scroll;
  }, [saved]);
  useLayoutEffect(() => {
    const scrollHost = panel.current?.closest(".workbench-scroll");
    return () => {
      try {
        sessionStorage.setItem(key, JSON.stringify({ order, filter, page, scroll: scrollHost?.scrollTop }));
      } catch {
        // Private browsing can disable storage. Navigation identifiers remain in the URL.
      }
    };
  }, [key, order, filter, page]);
  const rows = [...(result.attribution?.bySymbol ?? [])].sort((a,b) => order === "impact"
    ? Math.abs(b.totalPnl) - Math.abs(a.totalPnl) : order === "asc" ? a.totalPnl - b.totalPnl : b.totalPnl - a.totalPnl);
  const max = rows.reduce((peak, row) => Math.max(peak, Math.abs(row.totalPnl)), 0);
  const positions = result.portfolio?.positions.filter(p => !symbol || p.symbol === symbol);
  const fills = result.trades?.fills.filter(f => !symbol || f.symbol === symbol);
  const matches = (fills ?? []).filter(f => [f.symbol, f.accountId, f.orderId, f.fillId].some(v => v?.toLowerCase().includes(filter.trim().toLowerCase())));
  const selected = fills?.find(f => f.fillId === fillId);
  const last = Math.max(0, Math.ceil(matches.length / 20) - 1);
  const current = Math.min(last, page);
  function choose(value: string | null) {
    update({ symbol: value, fillId: null });
  }
  return <div ref={panel} className="space-y-4">
    <section className="panel-surface p-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2>Instrument contribution</h2>
        <Select aria-label="Order contributions" value={order} onChange={e => setOrder(e.target.value as typeof order)}>
          <option value="impact">Largest absolute P&L</option><option value="asc">Losses first</option><option value="desc">Gains first</option>
        </Select>
      </div>
      <p className="my-2 text-muted-foreground">Total P&L combines realized and unrealized amounts. Costs are shown separately. Select a symbol to narrow positions and fills.</p>
      {rows.length ? <DenseDataTable rows={rows} getRowId={row => row.symbol} selectedRowId={symbol}
        ariaLabel="Symbol attribution" emptyText="No symbol contributions retained."
        columns={[
          { id: "symbol", label: "Symbol", render: row => <Button variant="outline" size="sm" aria-pressed={symbol === row.symbol} onClick={() => choose(row.symbol)}>{row.symbol}</Button> },
          { id: "impact", label: "Contribution", render: row => <div className="impact" aria-hidden="true"><i className={row.totalPnl < 0 ? "loss" : "gain"} style={{width: (max ? Math.abs(row.totalPnl) / max * 50 : 0) + "%"}} /></div> },
          { id: "total", label: "Total P&L", render: row => amount(row.totalPnl) },
          { id: "realized", label: "Realized", render: row => amount(row.realizedPnl) },
          { id: "unrealized", label: "Unrealized", render: row => amount(row.unrealizedPnl) },
          { id: "commission", label: "Commissions", render: row => amount(row.commissions) },
          { id: "interest", label: "Margin interest", render: row => amount(row.marginInterestAllocated) }
        ]} /> : <p role="status">{result.attribution ? "No symbol contributions retained." : "Attribution unavailable."}</p>}
    </section>
    <section className="panel-surface space-y-3 p-4">
      <div className="flex items-center justify-between"><h2 aria-live="polite">{symbol ?? "All symbols"} · Positions and fills</h2>
        {symbol && <Button variant="outline" size="sm" onClick={() => choose(null)}>Clear symbol</Button>}</div>
      {symbol && <p>Matched by symbol within this run. Account and security records remain separate.</p>}
      {result.portfolio && <p>Portfolio as of {timestamp(result.portfolio.asOf)}</p>}
      {positions?.length ? positions.map((p,i) => <div key={i}>{p.symbol} · {p.accountScopeDisplayName ?? p.accountScopeId ?? "Account unavailable"} · Qty {amount(p.quantity)} · Average cost {amount(p.averageCostBasis)} · Unrealized {amount(p.unrealizedPnl)}<MarkFreshnessCell mark={presentMarkFreshness(p.markFreshness)} /></div>)
        : <p>{positions ? "No matching open positions." : "Portfolio snapshot unavailable."}</p>}
      <Input aria-label="Search fills" placeholder="Find symbol, account, order or fill" value={filter} onChange={e => { setFilter(e.target.value); setPage(0); }} />
      {fillId && (selected ? <p role="status">Fill {selected.fillId} · Order {selected.orderId} · Account {selected.accountId ?? "unavailable"} · {timestamp(selected.filledAt)}</p>
        : <p role="alert">Selected fill unavailable for this scope.</p>)}
      {matches.length ? <><DenseDataTable rows={matches.slice(current * 20, current * 20 + 20)}
        getRowId={f => f.fillId} selectedRowId={fillId} ariaLabel="Execution fills" emptyText="No matching fills."
        columns={[
          { id: "time", label: "Filled at", render: f => <Button variant="outline" size="sm" aria-label={"Inspect fill " + f.fillId} onClick={() => update({fillId: f.fillId})}>{timestamp(f.filledAt)}</Button> },
          { id: "symbol", label: "Symbol", render: f => f.symbol },
          { id: "quantity", label: "Quantity", render: f => amount(f.filledQuantity) },
          { id: "price", label: "Price", render: f => amount(f.fillPrice) },
          { id: "commission", label: "Commission", render: f => amount(f.commission) },
          { id: "order", label: "Order", render: f => f.orderId }
        ]} />
      <div className="flex items-center gap-3"><Button variant="outline" size="sm" disabled={!current} onClick={() => setPage(current-1)}>Previous</Button>
        {matches.length} fills · Page {current+1} of {last+1}
        <Button variant="outline" size="sm" disabled={current === last} onClick={() => setPage(current+1)}>Next</Button></div></>
        : <p role="status">{result.trades?.fillRowsRetained === false ? `Fill rows unavailable. Recorded fills: ${amount(result.trades.retainedFillCount)}.` : fills ? "No matching fills." : "Fill evidence unavailable."}</p>}
    </section>
  </div>;
}

function CashFlows({result}: {result: RunPortfolioDrillInSummary}) {
  const cash = result.cashFlow;
  if (!cash) return <p role="status">Cash-flow evidence unavailable.</p>;
  return <section className="panel-surface space-y-2 p-4"><h2>Cash flows · {cash.currency} projection (assumed currency)</h2>
    <p>As of {timestamp(cash.asOf)} · Inflows {amount(cash.totalInflows)} · Outflows {amount(cash.totalOutflows)} · Net {amount(cash.netCashFlow)}</p>
    {cash.entries.length ? cash.entries.map((entry,i) => <p key={i}>{timestamp(entry.timestamp)} · {entry.eventKind} · {entry.symbol} {amount(entry.amount)} {entry.currency}</p>) : <p>No recorded entries in this projection.</p>}
  </section>;
}

function Review({runId, fund}: {runId:string; fund?:string}) {
  const [packet, setPacket] = useState<StrategyRunReviewPacket>();
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    let active = true;
    getRunReviewPacket(runId, fund).then(data => {
      if (data.runId !== runId || data.run.summary.runId !== runId) throw new Error();
      if (active) setPacket(data);
    }).catch(() => { if (active) setFailed(true); });
    return () => { active = false; };
  }, [runId, fund]);
  if (!packet) return <p role="status">{failed ? "Review packet unavailable. Refresh evidence to retry." : "Loading review packet…"}</p>;
  return <section className="panel-surface space-y-2 p-4"><h2>Review evidence</h2>
    <p>Generated {timestamp(packet.generatedAt)} · Open reconciliation breaks {amount(packet.continuity?.continuityStatus.openReconciliationBreaks)}</p>
    {packet.continuity?.continuityStatus.warnings?.map((warning, i) => <p key={i} role="alert">{warning.message}</p>)}
    {packet.warnings.map(w => <p key={w} role="alert">{w}</p>)}
    {packet.run.acceptanceChecklist?.map(item => <p key={item.checklistId}>{item.label} · {item.status}</p>)}
    {!packet.run.acceptanceChecklist?.length && <p>Checklist unavailable.</p>}
  </section>;
}
