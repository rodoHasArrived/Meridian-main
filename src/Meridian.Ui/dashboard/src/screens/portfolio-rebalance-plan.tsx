import { useState, type FormEvent } from "react";
import { Scale } from "lucide-react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import { getExecutionAccountSnapshot, getExecutionBlotter } from "@/lib/api/execution-blotter.api";
import { getBrokerFinancingCapacity } from "@/lib/api/provider-ownership.api";
import { previewSleeveRebalance, sleeveRebalanceRefusal } from "@/lib/api/sleeve-rebalance.api";
import { formatNumber } from "@/lib/format";
import {
  EMPTY_REBALANCE_PLAN_FORM,
  holdingsFromBlotter,
  parseRebalancePlanForm,
  settledCashFromBroker,
  type RebalancePlanForm
} from "@/screens/portfolio-rebalance-plan.form";
import type { SleeveRebalanceFunding, SleeveRebalanceLine, SleeveRebalancePlan } from "@/types/sleeve-rebalance";

export const PORTFOLIO_REBALANCE_PLAN_SECTION_ID = "portfolio-rebalance-plan";

const quantity = (value: number | null) => value === null ? "Not sized" : formatNumber(value, { maximumFractionDigits: 4 });
const money = (value: number | null, missing = "Not known") => value === null ? missing : formatNumber(value, { minimumFractionDigits: 2, maximumFractionDigits: 2 });

const LINE_STATUS: Record<SleeveRebalanceLine["status"], string> = {
  Proposed: "Proposed",
  NoChange: "At target",
  BelowMinimum: "Under the smallest trade",
  Unpriced: "No price",
  StalePrice: "Stale price",
  OutsideTargets: "No sleeve targets it"
};

function fundingHeadline(funding: SleeveRebalanceFunding, currency: string): { text: string; variant: "success" | "danger" | "warning" | "outline" } {
  switch (funding.status) {
    case "Funded":
      return { variant: "success", text: `Settled cash covers the purchases: ${money(funding.cashRequired)} ${currency} needed, ${money(funding.availableCash)} available.` };
    case "Shortfall":
      return { variant: "danger", text: `Short by ${money(funding.shortfall)} ${currency}: ${money(funding.cashRequired)} needed, ${money(funding.availableCash)} available. Purchases are scaled to ${money(funding.fundedBuyNotional)}.` };
    case "NothingToFund":
      return { variant: "outline", text: "The plan proposes no purchase, so there is nothing to fund." };
    default:
      return { variant: "warning", text: "The cash check was not evaluated because settled cash, or the cash a working buy holds, is not known." };
  }
}

const NO_TRADE = "No trade";

function working(line: SleeveRebalanceLine): string {
  const parts = [
    line.workingBuyQuantity > 0 ? `buy ${quantity(line.workingBuyQuantity)}` : null,
    line.workingSellQuantity > 0 ? `sell ${quantity(line.workingSellQuantity)}` : null
  ].filter((part): part is string => part !== null);
  return parts.length === 0 ? "None" : parts.join(", ");
}

function proposal(line: SleeveRebalanceLine): string {
  if (line.status !== "Proposed" || line.side === null) return NO_TRADE;
  return `${line.side} ${quantity(line.proposedQuantity)}`;
}

function funded(line: SleeveRebalanceLine): string {
  if (line.status !== "Proposed") return NO_TRADE;
  if (line.fundedQuantity === null) return "Not evaluated";
  return quantity(line.fundedQuantity);
}

/**
 * Nets strategy sleeves' targets into proposed trades for the account they share. The host does
 * the arithmetic; this panel creates no order and offers no submit action.
 */
export function PortfolioRebalancePlanPanel() {
  const [form, setForm] = useState<RebalancePlanForm>(EMPTY_REBALANCE_PLAN_FORM);
  const [busy, setBusy] = useState(false);
  const [problems, setProblems] = useState<string[]>([]);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const [plan, setPlan] = useState<SleeveRebalancePlan | null>(null);

  // The broker figure now in "Settled cash": its currency, and when it was reported. Null when it was typed.
  const [settledReport, setSettledReport] = useState<{ currency: string; note: string; isStale: boolean } | null>(null);

  const setText = (key: keyof RebalancePlanForm) => (event: { target: { value: string } }) => {
    setForm(current => ({ ...current, [key]: event.target.value }));
    setPlan(null);
  };
  const setSettledCash = (event: { target: { value: string } }) => {
    setSettledReport(null);
    setText("settledCash")(event);
  };
  const setCurrency = (event: { target: { value: string } }) => {
    const { value } = event.target;
    setText("currency")(event);
    if (settledReport === null || value.trim().toUpperCase() === settledReport.currency) return;
    setForm(current => ({ ...current, settledCash: "" }));
    setSettledReport(null);
    setNotice(`Settled cash was cleared: the broker's figure is in ${settledReport.currency} and the plan currency changed. Load again, or enter it if you know it.`);
  };
  const setFlag = (key: keyof RebalancePlanForm) => (checked: boolean) => {
    setForm(current => ({ ...current, [key]: checked }));
    setPlan(null);
  };

  function loadAccount() {
    setBusy(true);
    setError("");
    setNotice("");
    Promise.all([
      getExecutionAccountSnapshot({ allowDevelopmentFallback: false }), getExecutionBlotter({ allowDevelopmentFallback: false }),
      getBrokerFinancingCapacity().then(capacity => capacity.accounts).catch(() => null)
    ])
      .then(([account, blotter, reports]) => {
        const settled = settledCashFromBroker(blotter, reports, form.currency);
        const loaded = holdingsFromBlotter(blotter);
        setForm(current => ({ ...current, holdings: loaded.text, settledCash: settled.text }));
        setSettledReport(settled.text ? { currency: form.currency.trim().toUpperCase(), note: settled.note, isStale: settled.isStale } : null);
        setPlan(null);
        setNotice(`Loaded ${loaded.taken} equity position${loaded.taken === 1 ? "" : "s"} from ${blotter.source || "the execution account"}`
          + `${blotter.isBrokerBacked ? " (broker reported)" : " (simulated book)"}.`
          + (loaded.skipped > 0 ? ` ${loaded.skipped} position${loaded.skipped === 1 ? " was" : "s were"} left out because quantity times price is not their value.` : "")
          + `${settled.text ? "" : ` ${settled.note}`} The account's total cash is ${money(account.cash)}, which can include trades that have not settled. Working orders are not loaded; add them below.`);
      })
      .catch(cause => setError(cause instanceof Error && cause.message
        ? `The execution account could not be read: ${cause.message}`
        : "The execution account could not be read. Enter holdings and cash by hand."))
      .finally(() => setBusy(false));
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setError("");
    setNotice("");
    const parsed = parseRebalancePlanForm(form);
    if (parsed.ok === false) {
      setProblems(parsed.problems);
      setPlan(null);
      return;
    }
    setProblems([]);
    setBusy(true);
    previewSleeveRebalance(parsed.request)
      .then(setPlan)
      .catch(cause => {
        setPlan(null);
        setError(sleeveRebalanceRefusal(cause) ?? (cause instanceof Error && cause.message ? cause.message : "The plan could not be prepared."));
      })
      .finally(() => setBusy(false));
  }

  const headline = plan ? fundingHeadline(plan.funding, plan.currency) : null;

  return (
    <Card id={PORTFOLIO_REBALANCE_PLAN_SECTION_ID} className="panel-surface scroll-mt-6">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle className="flex items-center gap-2 text-base">
              <Scale className="h-4 w-4 text-primary" aria-hidden="true" />
              Rebalance plan across strategy sleeves
            </CardTitle>
            <CardDescription>
              Add up what each strategy sleeve wants to hold, compare it with what the account holds and is already working,
              and check the purchases against settled cash. This is a proposal only: no order is created and nothing is reserved.
            </CardDescription>
          </div>
          <Button type="button" variant="outline" size="sm" disabled={busy} onClick={loadAccount}>
            Load holdings and cash from the execution account
          </Button>
        </div>
      </CardHeader>
      <CardContent className="space-y-4">
        <form aria-label="Rebalance plan inputs" onSubmit={submit} className="space-y-3">
          <div className="grid gap-3 md:grid-cols-4">
            <label className="grid gap-1 text-sm">
              Account or portfolio
              <Input value={form.account} onChange={setText("account")} disabled={busy} maxLength={80} />
            </label>
            <label className="grid gap-1 text-sm">
              Currency
              <Input value={form.currency} onChange={setCurrency} disabled={busy} maxLength={3} />
            </label>
            <label className="grid gap-1 text-sm">
              Settled cash (empty when not known)
              <Input value={form.settledCash} onChange={setSettledCash} disabled={busy} inputMode="decimal" />
            </label>
            <label className="grid gap-1 text-sm">
              Buying power (shown, never spent)
              <Input value={form.buyingPower} onChange={setText("buyingPower")} disabled={busy} inputMode="decimal" />
            </label>
          </div>
          {settledReport ? <p className={settledReport.isStale ? "text-sm text-warning" : "text-sm text-muted-foreground"}>{settledReport.note}</p> : null}
          <label className="grid gap-1 text-sm">
            Sleeves: one per line as sleeve, capital, SYMBOL weight%, …
            <TextArea value={form.sleeves} onChange={setText("sleeves")} disabled={busy} rows={3}
              placeholder={"momentum, 100000, AAPL 50%, MSFT 30%\nvalue, 50000, AAPL 40%, XOM 20%"} />
          </label>
          <div className="grid gap-3 md:grid-cols-2">
            <label className="grid gap-1 text-sm">
              Holdings and prices: one per line as SYMBOL, quantity, price
              <TextArea value={form.holdings} onChange={setText("holdings")} disabled={busy} rows={4}
                placeholder={"AAPL, 300, 200\nMSFT, 100, 400\nXOM, 0, 100"} />
            </label>
            <label className="grid gap-1 text-sm">
              Working orders: one per line as order id, SYMBOL, buy or sell, remaining, limit
              <TextArea value={form.workingOrders} onChange={setText("workingOrders")} disabled={busy} rows={4}
                placeholder={"ord-1, AAPL, buy, 20, 190"} />
            </label>
          </div>
          <div className="grid gap-3 md:grid-cols-4">
            <label className="grid gap-1 text-sm">
              Largest position (% of sleeve capital)
              <Input value={form.maximumSymbolWeight} onChange={setText("maximumSymbolWeight")} disabled={busy} inputMode="decimal" />
            </label>
            <label className="grid gap-1 text-sm">
              Smallest trade (value)
              <Input value={form.minimumTrade} onChange={setText("minimumTrade")} disabled={busy} inputMode="decimal" />
            </label>
            <label className="grid gap-1 text-sm">
              Trading cost (basis points)
              <Input value={form.costBasisPoints} onChange={setText("costBasisPoints")} disabled={busy} inputMode="decimal" />
            </label>
            <label className="grid gap-1 text-sm">
              Turnover budget (% of sleeve capital)
              <Input value={form.turnoverBudget} onChange={setText("turnoverBudget")} disabled={busy} inputMode="decimal" />
            </label>
          </div>
          <div className="flex flex-wrap gap-x-6 gap-y-2">
            <Checkbox checked={form.allowShort} onCheckedChange={setFlag("allowShort")} disabled={busy} label="Sleeves may target shorts (negative weights)" />
            <Checkbox checked={form.countSaleProceeds} onCheckedChange={setFlag("countSaleProceeds")} disabled={busy} label="Let sale proceeds pay for purchases before they settle" />
            <Checkbox checked={form.sellUntargeted} onCheckedChange={setFlag("sellUntargeted")} disabled={busy} label="Sell holdings no sleeve targets" />
          </div>
          <Button type="submit" size="sm" disabled={busy}>Prepare plan</Button>
        </form>

        {notice ? <p role="status" className="text-sm">{notice}</p> : null}
        {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before preparing the plan" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}

        {plan && headline ? (
          <section aria-label="Rebalance plan" className="space-y-3">
            <div role="status" className="space-y-1 rounded-md border p-3 text-sm">
              <p className="flex flex-wrap items-center gap-2">
                <Badge variant={headline.variant}>{plan.funding.status === "NotEvaluated" ? "Cash not evaluated" : plan.funding.status === "NothingToFund" ? "Nothing to fund" : plan.funding.status}</Badge>
                <span>{headline.text}</span>
              </p>
              <p className="text-xs text-muted-foreground">
                Purchases {money(plan.funding.buyNotional)}, sales {money(plan.funding.sellNotional)}, assumed cost {money(plan.funding.estimatedCost)}.
                Working buys hold {money(plan.funding.workingBuyReserve)}.
                {plan.turnover !== null ? ` Turnover ${formatNumber(plan.turnover * 100, { maximumFractionDigits: 2 })}% of ${money(plan.totalCapital)} sleeve capital.` : ""}
                {plan.offsetNotional > 0 ? ` Sleeves cancel ${money(plan.offsetNotional)} between themselves, which is not traded.` : ""}
                {plan.funding.buyingPower !== null ? ` Reported buying power ${money(plan.funding.buyingPower)} is not used.` : ""}
              </p>
              {!plan.isComplete ? (
                <p className="text-warning">Some symbols could not be sized. Totals and the cash check leave them out.</p>
              ) : null}
            </div>

            {plan.diagnostics.length > 0 ? (
              <ul aria-label="Read before acting" className="list-disc space-y-1 pl-5 text-sm">
                {plan.diagnostics.map(item => <li key={`${item.code}:${item.symbol ?? ""}:${item.message}`}>{item.message}</li>)}
              </ul>
            ) : null}

            <DenseDataTable<SleeveRebalanceLine>
              ariaLabel="Proposed trades by symbol" rows={plan.lines} getRowId={line => line.symbol}
              getRowAriaLabel={line => `${line.symbol}: ${LINE_STATUS[line.status]}`}
              emptyText="No symbol is targeted, held or working."
              columns={[
                { id: "symbol", label: "Symbol", rowHeader: true, render: line => line.symbol },
                { id: "wanted", label: "Sleeves want", render: line => (
                  <>
                    {line.contributions.length === 0 ? "No sleeve" : line.contributions.map(item => `${item.sleeveId} ${quantity(item.desiredQuantity)}`).join(", ")}
                    {line.sleevesOppose ? <Badge variant="warning" className="ml-2">Sleeves disagree</Badge> : null}
                  </>
                ) },
                { id: "target", label: "Net target", numeric: true, render: line => quantity(line.targetQuantity) },
                { id: "held", label: "Held", numeric: true, render: line => quantity(line.heldQuantity) },
                { id: "working", label: "Working", render: working },
                { id: "proposed", label: "Proposed", render: proposal },
                { id: "value", label: "Value", numeric: true, render: line => line.proposedNotional === null ? NO_TRADE : money(line.proposedNotional) },
                { id: "funded", label: "Cash covers", numeric: true, render: funded },
                { id: "status", label: "Status", render: line => LINE_STATUS[line.status] }
              ]}
            />

            <details className="text-sm">
              <summary className="cursor-pointer">How each line was worked out</summary>
              <ul className="mt-2 list-disc space-y-1 pl-5">
                {plan.lines.map(line => <li key={line.symbol}><span className="font-medium">{line.symbol}:</span> {line.explanation}</li>)}
              </ul>
              <p className="mt-2 text-xs text-muted-foreground">
                Method {plan.policy}: whole units, sleeve targets added per symbol, working orders counted as if they fill,
                purchases funded from settled cash. Figures are as entered; the plan reads no account itself.
              </p>
            </details>
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}
