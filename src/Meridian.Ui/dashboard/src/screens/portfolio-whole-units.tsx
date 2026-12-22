import { useState, type FormEvent } from "react";
import { Layers } from "lucide-react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import { getExecutionAccountSnapshot, getExecutionBlotter } from "@/lib/api/execution-blotter.api";
import { previewWholeUnitAllocation } from "@/lib/api/whole-unit-allocation.api";
import { formatNumber } from "@/lib/format";
import { EMPTY_WHOLE_UNITS_FORM, assetTableFromBlotter, parseWholeUnitsForm, type WholeUnitsForm } from "@/screens/portfolio-whole-units.form";
import type { WholeUnitAllocationLine, WholeUnitAllocationPlan, WholeUnitAllocationPreviewResult, WholeUnitAllocationStatus } from "@/types/whole-unit-allocation";

export const PORTFOLIO_WHOLE_UNITS_SECTION_ID = "portfolio-whole-units";

const money = (value: number) => formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const units = (value: number) => formatNumber(value, { maximumFractionDigits: 8 });
const percent = (value: number) => `${formatNumber(value * 100, { maximumFractionDigits: 2 })}%`;

const OUTCOME: Record<WholeUnitAllocationStatus, string> = {
  Optimal: "Quantities found",
  Infeasible: "The limits cannot all hold",
  Unbounded: "No limit bounds the answer",
  InvalidProblem: "Fix the inputs",
  SolverUnavailable: "The solver is not available on this host",
  SolverFailed: "No proven answer in time",
  VerificationFailed: "The answer failed its check and is withheld",
  Cancelled: "Cancelled"
};

const METHOD: Record<string, string> = { Optimized: "Optimized", RoundDown: "Round down", Greedy: "Round down, then fill" };

function trade(line: WholeUnitAllocationLine): string {
  if (line.tradeQuantity === 0) return "No trade";
  return `${line.tradeQuantity > 0 ? "Buy" : "Sell"} ${units(Math.abs(line.tradeQuantity))}`;
}

/**
 * Sizes target weights into whole quantities the account can pay for. The host reads the table, checks price age and
 * solves; this panel creates no order and offers no submit action.
 */
export function PortfolioWholeUnitsPanel() {
  const [form, setForm] = useState<WholeUnitsForm>(EMPTY_WHOLE_UNITS_FORM);
  const [busy, setBusy] = useState(false);
  const [problems, setProblems] = useState<string[]>([]);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const [result, setResult] = useState<WholeUnitAllocationPreviewResult | null>(null);

  const setText = (key: keyof WholeUnitsForm) => (event: { target: { value: string } }) => {
    setForm(current => ({ ...current, [key]: event.target.value }));
    setResult(null);
  };
  const setFlag = (key: keyof WholeUnitsForm) => (checked: boolean) => {
    setForm(current => ({ ...current, [key]: checked }));
    setResult(null);
  };

  function loadAccount() {
    setBusy(true);
    setError("");
    setNotice("");
    Promise.all([getExecutionAccountSnapshot({ allowDevelopmentFallback: false }), getExecutionBlotter({ allowDevelopmentFallback: false })])
      .then(([account, blotter]) => {
        const loaded = assetTableFromBlotter(blotter);
        setForm(current => ({ ...current, assetTable: loaded.text, availableCash: String(account.cash), priceSource: blotter.source }));
        setResult(null);
        setNotice(`Loaded ${loaded.taken} equity position${loaded.taken === 1 ? "" : "s"} and cash of ${money(account.cash)}`
          + `${blotter.isBrokerBacked ? " (broker reported)" : " (simulated book)"}.`
          + (loaded.skipped > 0 ? ` ${loaded.skipped} other position${loaded.skipped === 1 ? " was" : "s were"} left out.` : "")
          + " Add a weight to every line and the time the prices were observed. Lower the cash to the settled amount if some is unsettled.");
      })
      .catch(cause => setError(cause instanceof Error && cause.message
        ? `The execution account could not be read: ${cause.message}`
        : "The execution account could not be read. Enter the table and cash by hand."))
      .finally(() => setBusy(false));
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setError("");
    setNotice("");
    setResult(null);
    const parsed = parseWholeUnitsForm(form);
    if (parsed.ok === false) {
      setProblems(parsed.problems);
      return;
    }
    setProblems([]);
    setBusy(true);
    previewWholeUnitAllocation(parsed.request)
      .then(setResult)
      .catch(cause => setError(cause instanceof Error && cause.message ? cause.message : "The quantities could not be calculated."))
      .finally(() => setBusy(false));
  }

  const plan = result?.plan ?? null;
  const methods: WholeUnitAllocationPlan[] = result ? [...(plan ? [plan] : []), ...result.comparison] : [];

  return (
    <Card id={PORTFOLIO_WHOLE_UNITS_SECTION_ID} className="panel-surface scroll-mt-6">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle className="flex items-center gap-2 text-base">
              <Layers className="h-4 w-4 text-primary" aria-hidden="true" />
              Whole quantities for target weights
            </CardTitle>
            <CardDescription>
              Find the whole quantities closest to one set of target weights that cash can pay for, after fees, spread and tax.
              To combine several strategies&apos; targets first, use the rebalance plan. This is a proposal only: no order is created.
            </CardDescription>
          </div>
          <Button type="button" variant="outline" size="sm" disabled={busy} onClick={loadAccount}>
            Start from the execution account
          </Button>
        </div>
      </CardHeader>
      <CardContent className="space-y-4">
        <form aria-label="Whole quantity inputs" onSubmit={submit} className="space-y-3">
          <div className="grid gap-3 md:grid-cols-3">
            <label className="grid gap-1 text-sm">
              Allocation currency
              <Input value={form.currency} onChange={setText("currency")} disabled={busy} maxLength={3} />
            </label>
            <label className="grid gap-1 text-sm">
              Settled cash to use
              <Input value={form.availableCash} onChange={setText("availableCash")} disabled={busy} inputMode="decimal" />
            </label>
            <label className="grid gap-1 text-sm">
              Cash to keep
              <Input value={form.minimumCash} onChange={setText("minimumCash")} disabled={busy} inputMode="decimal" />
            </label>
          </div>
          <label className="grid gap-1 text-sm">
            Asset table: a header line, then one line per asset
            <TextArea value={form.assetTable} onChange={setText("assetTable")} disabled={busy} rows={5}
              placeholder={"asset, weight, price, held, bid, ask\nAAPL, 40%, 201.50, 0, 201.48, 201.52\nMSFT, 30%, 415.10, 5, 415.05, 415.15"} />
          </label>
          <details className="text-sm">
            <summary className="cursor-pointer">Columns you can use</summary>
            <p className="mt-2 text-muted-foreground">
              Required: asset, weight (40% or 0.4), price. Optional: held, bid, ask, increment, multiplier, min, max, accrued, fee per unit,
              fee rate, minimum fee, order fee, purchase tax, gain tax, cost, settles (YYYY-MM-DD), price time (with an offset, such as
              2026-12-22T21:00:00Z). Leave an optional cell empty for its default.
            </p>
          </details>
          <div className="grid gap-3 md:grid-cols-3">
            <label className="grid gap-1 text-sm">
              Prices observed at (UTC)
              <Input type="datetime-local" value={form.pricesAsOf} onChange={setText("pricesAsOf")} disabled={busy} />
            </label>
            <label className="grid gap-1 text-sm">
              Price source
              <Input value={form.priceSource} onChange={setText("priceSource")} disabled={busy} maxLength={120} />
            </label>
            <label className="grid gap-1 text-sm">
              Oldest price accepted (hours)
              <Input value={form.maximumPriceAgeHours} onChange={setText("maximumPriceAgeHours")} disabled={busy || form.acceptUncheckedPrices} inputMode="decimal" />
            </label>
          </div>
          <div className="flex flex-wrap gap-x-6 gap-y-2">
            <Checkbox checked={form.acceptUncheckedPrices} onCheckedChange={setFlag("acceptUncheckedPrices")} disabled={busy} label="Do not check how old the prices are" />
            <Checkbox checked={form.allowSales} onCheckedChange={setFlag("allowSales")} disabled={busy} label="Holdings may be sold" />
            <Checkbox checked={form.allowSales && form.saleProceedsFundPurchases} onCheckedChange={setFlag("saleProceedsFundPurchases")}
              disabled={busy || !form.allowSales} label="Sale proceeds may pay for purchases" />
            <Checkbox checked={form.allowSales && form.allowShortPositions} onCheckedChange={setFlag("allowShortPositions")}
              disabled={busy || !form.allowSales} label="Short positions allowed (negative weights)" />
          </div>
          {form.allowSales && form.allowShortPositions ? (
            <div className="grid gap-3 md:grid-cols-3">
              <label className="grid gap-1 text-sm">
                Cash held against shorts (% of their value)
                <Input value={form.shortMarginPercent} onChange={setText("shortMarginPercent")} disabled={busy} inputMode="decimal" />
              </label>
              <label className="grid gap-1 text-sm">
                Largest gross exposure (% of portfolio)
                <Input value={form.grossExposurePercent} onChange={setText("grossExposurePercent")} disabled={busy} inputMode="decimal" />
              </label>
            </div>
          ) : null}
          <Button type="submit" size="sm" disabled={busy}>Find quantities</Button>
        </form>

        {notice ? <p role="status" className="text-sm">{notice}</p> : null}
        {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before finding quantities" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}

        {result ? (
          <section aria-label="Whole quantities" className="space-y-3">
            <div role={plan ? "status" : "alert"} className="space-y-1 rounded-md border p-3 text-sm">
              <p className="flex flex-wrap items-center gap-2">
                <Badge variant={plan ? "success" : "warning"}>{OUTCOME[result.status]}</Badge>
                {plan ? (
                  <span>
                    {money(plan.endingCash)} {result.currency} is left. Purchases take {money(plan.purchaseCash)} and sales bring in {money(plan.saleCash)}, including
                    fees of {money(plan.fees)}, spread of {money(plan.spreadCost)} and tax of {money(plan.taxes)}.
                  </span>
                ) : <span>No quantities are proposed.</span>}
              </p>
              {plan && plan.shortMargin > 0 ? (
                <p>{money(plan.shortMargin)} of that cash is held against short positions. Gross exposure is {percent(plan.grossExposure)}.</p>
              ) : null}
              {result.diagnostics.length > 0 ? (
                <ul aria-label="Why no quantities are proposed" className="list-disc space-y-1 pl-5">
                  {result.diagnostics.map(item => <li key={item}>{item}</li>)}
                </ul>
              ) : null}
            </div>

            {plan ? (
              <DenseDataTable<WholeUnitAllocationLine>
                ariaLabel="Proposed quantities by asset" rows={plan.lines} getRowId={line => line.assetId} emptyText="No asset was supplied."
                columns={[
                  { id: "asset", label: "Asset", rowHeader: true, render: line => line.assetId },
                  { id: "trade", label: "Trade", render: trade },
                  { id: "held", label: "Held now", numeric: true, render: line => units(line.currentQuantity) },
                  { id: "after", label: "Held after", numeric: true, render: line => units(line.finalQuantity) },
                  { id: "value", label: "Value after", numeric: true, render: line => money(line.finalValue) },
                  { id: "target", label: "Target", numeric: true, render: line => percent(line.targetWeight) },
                  { id: "final", label: "Reached", numeric: true, render: line => percent(line.finalWeight) },
                  { id: "costs", label: "Fee, spread, tax", numeric: true, render: line => money(line.fee + line.spreadCost + line.tax) }
                ]}
              />
            ) : null}

            {methods.length > 0 ? (
              <DenseDataTable<WholeUnitAllocationPlan>
                ariaLabel="Methods compared" rows={methods} getRowId={item => item.method} emptyText="No method was compared."
                caption="Distance from target is the total gap across every asset and cash, plus costs. Lower is closer."
                columns={[
                  { id: "method", label: "Method", rowHeader: true, render: item => METHOD[item.method] ?? item.method },
                  { id: "tracking", label: "Distance from target", numeric: true, render: item => money(item.trackingCost) },
                  { id: "cash", label: "Cash left", numeric: true, render: item => money(item.endingCash) },
                  { id: "limits", label: "Limits", render: item => item.breaches.length === 0 ? "All met" : item.breaches.join(" ") }
                ]}
              />
            ) : null}

            {result.assumptions.length > 0 ? (
              <details className="text-sm">
                <summary className="cursor-pointer">What this assumes</summary>
                <ul className="mt-2 list-disc space-y-1 pl-5">{result.assumptions.map(item => <li key={item}>{item}</li>)}</ul>
                <p className="mt-2 text-xs text-muted-foreground">Method {result.modelVersion}{result.solver ? ` · ${result.solver}` : ""}</p>
              </details>
            ) : null}
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}
