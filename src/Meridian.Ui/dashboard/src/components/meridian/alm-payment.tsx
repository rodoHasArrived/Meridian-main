import { useMemo, useState } from "react";
import { Input } from "@/components/ui/input";
import { amount, comparePayment, paymentEvidence } from "@/lib/alm-payment";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import type { AssetLiabilityAnalysisResult } from "@/types/asset-liability.types";
import { DenseDataTable } from "./ui-kit-primitives";

export function PaymentTiming({ run, currency }: { run: AssetLiabilityAnalysisResult; currency: string }) {
  const evidence = useMemo(() => paymentEvidence(run, currency), [run, currency]);
  const [date, setDate] = useState(run.analysisStart);
  const [input, setInput] = useState("");
  if (!evidence) return <p className="text-xs text-muted-foreground">
    {currency} payment timing unavailable. Check holdings and liability evidence. Each base and stress balance must reconcile to the dated flows and funding totals.
  </p>;
  const result = comparePayment(evidence, date, input);
  const money = (value: bigint) => amount(value) + " " + currency;
  return <section aria-label={currency + " payment timing"} className="space-y-3 rounded border border-border bg-card p-3 text-sm">
    <h3 className="font-semibold">When would one extra payment fit the {currency} reserve?</h3>
    <p>Hypothetical · Reserve {money(evidence.reserve)} through {evidence.end} · {evidence.paths.length === 1
      ? "Base only. No stresses retained." : "Base and all retained funding stresses, tested separately."}</p>
    <p className="text-xs text-muted-foreground">Uses this run’s closing balances before top-ups. One outflow after same-day netting.
      No reinvestment, fees, FX or new borrowing. Check restrictions, cutoffs and evidence freshness separately.
      This does not establish available funds or authorize a payment.</p>
    <details className="break-all text-xs">
      <summary>Inspect scenario inputs and checks</summary>
      <p>Each retained closing margin matches the opening balance and signed flows. This checks arithmetic only. Source completeness and settlement remain unverified.</p>
      <p>Run {run.runId} · {run.methodologyVersion} · Generated {formatTimestamp(run.generatedAt, { precision: "millisecond" })}
        {" · "}Known at {run.context.knownAt && Number.isFinite(Date.parse(run.context.knownAt))
          ? formatTimestamp(run.context.knownAt, { precision: "millisecond" }) : VALUE_STATE_LABELS.unavailable}</p>
      <p>Tenant {run.scope.tenantId} · Company {run.scope.companyId} · Book {run.scope.bookId} · Account {run.scope.accountId}</p>
      <p>Holdings {run.holdingsBatchId} · {run.holdingsContentHash}</p>
      <p>Liabilities {run.liabilityProfileId} · {run.liabilityProfileVersion} · {run.liabilityProfileContentSha256}</p>
    </details>
    <div className="flex flex-wrap gap-4">
      <label>Payment amount ({currency})
        <Input inputMode="decimal" maxLength={30} value={input} onChange={e => setInput(e.target.value)} />
      </label>
      <label>Proposed settlement ({currency})
        <Input type="date" min={evidence.start} max={evidence.end} value={date} onChange={e => setDate(e.target.value)} />
      </label>
    </div>
    {evidence.paths.some(p => p.peak > 0n) && <p className="text-warning">An existing reserve breach remains.
      Delaying payment cannot resolve it. Dates below test coverage only from settlement onward.</p>}
    <div aria-live="polite" className="space-y-2 tabular-nums">
      {!result ? <p>Enter a positive amount in whole minor units ({evidence.precision} decimal places)
        and a date from {evidence.start} through {evidence.end}.</p> : <>
        <p className="font-semibold">Maximum on {date} across these paths · {result.limit === null
          ? "Reserve breached even without payment" : money(result.limit)}</p>
        <p>Lowest margin · {result.binding.map(row => row.name + " on " + row.binding).join(", ")}.
          First date on or after proposal covering this payment through horizon · {result.earliest ?? "None within horizon"}.</p>
        {result.remainder !== null && result.limit !== null &&
          <p>Split scenario · {money(result.limit)} on {date} and {money(result.remainder)} on {result.earliest}.</p>}
        <DenseDataTable ariaLabel={currency + " payment comparison"} rows={result.rows} getRowId={row => row.name}
          caption={"Projected " + currency + " above reserve. Negative means below reserve. Funding rounds up to whole minor units."}
          emptyText="No payment comparisons." maxVisibleRows={null} columns={[
            { id: "scenario", label: "Scenario", render: r => r.name },
            { id: "close", label: "Settlement margin after payment", render: r => amount(r.atSettlement) + " · balance from " + r.carriedFrom },
            { id: "low", label: "Lowest margin before → after", render: r => amount(r.low) + " → " + amount(r.margin) + " on " + r.binding },
            { id: "breach", label: "First breach from settlement", render: r => r.breach ?? "None" },
            { id: "date", label: "First covering date", render: r => r.earliest ?? "None" },
            { id: "peak", label: "Full-period top-up before → after", render: r => amount(r.peak) + " → " + amount(r.after) },
            { id: "change", label: "Extra funding", render: r => amount(r.after - r.peak) }
          ]} />
        <p className="text-xs">Check the dated balances in each retained funding table. The lowest margin can occur after settlement.
          Scenarios are alternatives. Do not sum their funding gaps.</p>
      </>}
    </div>
  </section>;
}
