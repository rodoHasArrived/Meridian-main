import { FinancialValue } from "@/components/meridian/financial-value";
import { z } from "zod";
import { useState, type FormEvent } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { TimeText } from "@/components/ui/time-text";
import { apiGetJson } from "@/lib/api";
import { STRATEGY_API_ENDPOINTS } from "@/lib/workstation-endpoints";

const replayResult = z.object({
  rules: z.object({
    symbol: z.string(), latency: z.string(), displayedFraction: z.number().min(0).max(1),
    commissionPerShare: z.number(), slippageBps: z.number(), tick: z.number(), lot: z.number()
  }),
  netPnl: z.number(), position: z.number(), executedShares: z.number(),
  spreadCost: z.number(), explicitCosts: z.number(),
  decisions: z.array(z.object({
    reason: z.string(), averagePrice: z.number().nullish(),
    execution: z.object({
      timestamp: z.iso.datetime({ offset: true }), orderId: z.string(),
      filledQuantity: z.number(), orderQuantity: z.number()
    })
  })),
  evidence: z.array(z.string())
});

const comparison = z.object({
  scenario: z.string(), mark: z.number().positive(), pnlDifference: z.number(),
  idealized: replayResult, constrained: replayResult
}).refine(r => r.idealized.rules.symbol === r.constrained.rules.symbol);
// ExecutionComparison.Run uses caller reference prices and the opposite difference
// convention (ideal minus simulated). Display the supplied figures without recomputation.
const bookComparison = z.object({
  scenario: z.object({ symbol: z.string(), mark: z.number().positive(), reserved: z.number() }),
  assumptions: z.object({ latency: z.string(), participation: z.number(), queueAhead: z.number(), levels: z.number() }),
  idealProfit: z.number(), simulatedProfit: z.number(), shortfall: z.number(),
  endingShares: z.number(), availableCash: z.number(), unsettled: z.number(),
  decisions: z.array(z.object({
    signedFill: z.number(), fees: z.number(), tradingCost: z.number(), missedProfit: z.number(),
    decision: z.object({ shares: z.number(), reference: z.number() })
  }))
});
const sdkReport = z.union([comparison, bookComparison]);
type ReplayComparison = z.infer<typeof sdkReport>;

const scenarios = {
  depth: "Buy 100 shares. The ask rises from $101 for 40 shares at 100 ms to $103 for 20 at 1,000 ms.",
  spread: "Buy and sell 100 shares at an unchanged $99 bid and $101 ask. Each leg cancels any unfilled balance.",
  outage: "Buy 100 shares and add 100 during an outage. The $101 ask moves to $107 before service returns."
};

function ReplayAmount({ value }: { value: number }) {
  return <FinancialValue value={value} currency="USD" decimals={2} condition="estimated" basis="Offline replay assumptions" />;
}

export function StrategyPaperReplay() {
  const [scenario, setScenario] = useState<keyof typeof scenarios>("depth");
  const [report, setReport] = useState<ReplayComparison>();
  const [source, setSource] = useState<"synthetic" | "file">("synthetic");
  const [pending, setPending] = useState(false);
  const [failed, setFailed] = useState(false);

  async function loadReport(file: File) {
    setPending(true);
    setFailed(false);
    setReport(undefined);
    try {
      if (file.size > 5_000_000) throw new Error("Report too large");
      setReport(sdkReport.parse(JSON.parse(await file.text())));
    } catch {
      setFailed(true);
    } finally {
      setPending(false);
    }
  }

  async function compare(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const query = new URLSearchParams();
    new FormData(event.currentTarget).forEach((value, key) => query.set(key, String(value)));
    setReport(undefined);
    setFailed(false);
    setPending(true);
    try {
      setReport(comparison.parse(await apiGetJson<unknown>(`${STRATEGY_API_ENDPOINTS.paperReplay}?${query}`)));
    } catch {
      setFailed(true);
    } finally {
      setPending(false);
    }
  }

  return (
    <Card>
      <CardHeader>
        <div className="eyebrow-label">Backtest Studio · Offline replay</div>
        <CardTitle>Paper execution comparison</CardTitle>
        <CardDescription>Compare midpoint fills with broker constraints using a synthetic scenario or your own SDK report.</CardDescription>
      </CardHeader>
      <CardContent className="space-y-4 text-sm">
        <div className="flex flex-wrap gap-2">
          {(["synthetic", "file"] as const).map(id => (
            <Button key={id} type="button" size="sm" variant={source === id ? "default" : "outline"}
              aria-pressed={source === id} disabled={pending}
              onClick={() => { setSource(id); setReport(undefined); setFailed(false); }}>
              {id === "synthetic" ? "Synthetic quotes" : "SDK report"}
            </Button>
          ))}
        </div>
        {source === "file" ? (
          <label className="block space-y-2">Open a USD paper comparison (JSON, up to 5 MB). The file stays in this browser.
            <Input type="file" accept=".json" disabled={pending} onChange={event => {
              const file = event.target.files?.[0];
              event.target.value = "";
              if (file) void loadReport(file);
            }} />
          </label>
        ) : (
          <>
            <form onSubmit={compare} onChange={() => { setReport(undefined); setFailed(false); }}>
              <fieldset disabled={pending} className="flex flex-wrap items-end gap-3">
                <label className="min-w-48 flex-1 space-y-1">Scenario
                  <Select name="scenario" value={scenario} onChange={e => setScenario(e.target.value as keyof typeof scenarios)}>
                    <option value="depth">Limited depth</option>
                    <option value="spread">Wide spread</option>
                    <option value="outage">Broker outage</option>
                  </Select>
                </label>
                <label className="w-36 space-y-1">Latency (ms)
                  <Input required type="number" name="latencyMs" min={0} max={1000} defaultValue={0} />
                </label>
                <label className="w-44 space-y-1">Usable quote size (%)
                  <Input required type="number" name="participationPercent" min={1} max={100} defaultValue={100} />
                </label>
                <Button type="submit">{pending ? "Replaying…" : "Compare execution"}</Button>
              </fieldset>
            </form>
            <p className="text-muted-foreground">{scenarios[scenario]}</p>
          </>
        )}
        {failed && <p role="alert">{source === "file" ? "Cannot read this report. Choose a valid SDK comparison under 5 MB." : "Replay unavailable. Check the workstation connection and retry."}</p>}
        {source === "file" && report && (
          <p className="text-xs text-muted-foreground">Imported values come from the selected file. Their source and calculations are unverified.</p>
        )}
        {report && "shortfall" in report && (
          <div className="space-y-3">
            <p role="status">Order book · {report.scenario.symbol} · Shortfall <ReplayAmount value={report.shortfall} /> at a <ReplayAmount value={report.scenario.mark} /> mark</p>
            <p>Ideal reference profit <ReplayAmount value={report.idealProfit} /> · Simulated profit <ReplayAmount value={report.simulatedProfit} /> · Ending shares {report.endingShares}</p>
            <p>Available <ReplayAmount value={report.availableCash} /> · Reserved <ReplayAmount value={report.scenario.reserved} /> · Unsettled <ReplayAmount value={report.unsettled} /></p>
            <p className="text-xs text-muted-foreground">
              Latency {report.assumptions.latency} · Participation fraction {report.assumptions.participation} ·
              Queue ahead fraction {report.assumptions.queueAhead} · Depth levels {report.assumptions.levels}
            </p>
            <details>
              <summary className="cursor-pointer">Order book decisions</summary>
              <ol className="space-y-1 text-xs">
                {report.decisions.map((row, index) => (
                  <li key={index}>
                    {row.signedFill}/{row.decision.shares} shares · Reference <ReplayAmount value={row.decision.reference} /> ·
                    Trading cost <ReplayAmount value={row.tradingCost} /> · Fees <ReplayAmount value={row.fees} /> · Missed profit <ReplayAmount value={row.missedProfit} />
                  </li>
                ))}
              </ol>
            </details>
          </div>
        )}
        {report && "constrained" in report && (
          <div className="space-y-3">
            {source === "file" && <p className="break-words">
              {report.scenario} · {report.constrained.rules.symbol} · Latency {report.constrained.rules.latency} ·
              Displayed fraction {report.constrained.rules.displayedFraction} · Slippage {report.constrained.rules.slippageBps} bps ·
              Commission {report.constrained.rules.commissionPerShare} USD/share
            </p>}
            <p role="status" className="font-medium">Net P&amp;L difference <span className="font-mono"><ReplayAmount value={report.pnlDifference} /></span> at a <ReplayAmount value={report.mark} /> mark</p>
            <DenseDataTable
              ariaLabel="Execution outcomes in USD"
              emptyText="No execution outcomes"
              rows={[{ name: "Idealized", ...report.idealized }, { name: "Constrained", ...report.constrained }]}
              getRowId={row => row.name}
              columns={[
                { id: "name", label: "Model", render: row => row.name },
                { id: "shares", label: "Shares traded", align: "right", render: row => row.executedShares },
                { id: "open", label: "Open shares", align: "right", render: row => row.position },
                { id: "spread", label: "Spread paid", align: "right", render: row => <ReplayAmount value={row.spreadCost} /> },
                { id: "costs", label: "Explicit costs", align: "right", render: row => <ReplayAmount value={row.explicitCosts} /> },
                { id: "pnl", label: "Net P&L", align: "right", render: row => <ReplayAmount value={row.netPnl} /> }
              ]}
            />
            <details>
              <summary className="cursor-pointer">Constrained order history and evidence</summary>
              <ol className="mt-2 space-y-1 text-xs">
                {report.constrained.decisions.map(({ execution: e, reason, averagePrice }, index) => (
                  <li key={index}><span className="font-mono"><TimeText value={e.timestamp} precision="millisecond" /> · {e.orderId} · {e.filledQuantity}/{e.orderQuantity}</span> {reason}
                    {averagePrice != null && <> · Average <ReplayAmount value={averagePrice} /></>}</li>
                ))}
              </ol>
              {report.constrained.evidence.map((line, index) => <p className="break-words text-xs text-muted-foreground" key={index}>{line}</p>)}
            </details>
          </div>
        )}
        {(!report || "constrained" in report) && <p className="text-xs leading-5 text-muted-foreground">
          Idealized fills use unlimited size at the next midpoint. Constrained fills cross the spread. {source === "synthetic" && "Synthetic commission is $0.01 per share."}
          Each quote refreshes displayed size. Actual queue position, deeper liquidity and market impact are unknown.
        </p>}
      </CardContent>
    </Card>
  );
}
