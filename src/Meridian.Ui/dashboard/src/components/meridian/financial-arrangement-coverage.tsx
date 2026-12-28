import { useEffect, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { analyzeArrangementCoverage } from "@/lib/api/financial-arrangement-obligations.api";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import type { ArrangementCoverage, ArrangementFunding, FinancialArrangementObligationLadderRequest } from "@/types/financial-arrangement-obligations.types";

export function BorrowerCoverage({ request, currencies }: {
  request: FinancialArrangementObligationLadderRequest;
  currencies: string[];
}) {
  const [funding, setFunding] = useState<ArrangementFunding[]>(() =>
    currencies.map((currency) => ({ currency, date: request.asOfDate, amount: "" })));
  const [result, setResult] = useState<ArrangementCoverage | null>(null);
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);

  function edit(rows: ArrangementFunding[]) {
    pending.current?.abort();
    setBusy(false);
    setResult(null);
    setError("");
    setFunding(rows);
  }

  async function calculate() {
    const controller = new AbortController();
    pending.current = controller;
    setBusy(true);
    setError("");
    setResult(null);
    try {
      const data = await analyzeArrangementCoverage(request, funding, { signal: controller.signal });
      if (!controller.signal.aborted) setResult(data);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "Coverage could not be calculated.").summary);
    } finally {
      if (pending.current === controller) setBusy(false);
    }
  }

  return (
    <fieldset className="grid min-w-0 gap-2 border-t border-border/60 pt-3">
      <legend className="font-medium">Borrower cash coverage</legend>
      <p>{request.arrangements.length > 1 && `All ${request.arrangements.length} arrangements count together. `}Enter opening cash on {request.asOfDate}, including zero.
        Later funding is available before payments on its date. Exclude loan proceeds and expected receipts. No cash is reserved.</p>
      {funding.map((row, index) => {
        const opening = index < currencies.length;
        const label = opening ? row.currency + " opening cash" : row.currency + " funding " + (index - currencies.length + 1);
        const update = (change: Partial<ArrangementFunding>) => edit(funding.map((f, i) => i === index ? { ...f, ...change } : f));
        return (
          <div key={index} className="flex flex-wrap items-end gap-2">
            <label className="grid gap-1">{label}
              <Input inputMode="decimal" value={row.amount} onChange={(e) => update({ amount: e.target.value })} />
            </label>
            {opening ? (
              <Button type="button" variant="outline" size="sm" disabled={funding.length >= 1000}
                onClick={() => edit([...funding, { currency: row.currency, amount: "", date: "" }])}>Add {row.currency} funding</Button>
            ) : (
              <>
                <label className="grid gap-1">Available on
                  <Input type="date" aria-label={label + " date"} value={row.date} onChange={(e) => update({ date: e.target.value })} />
                </label>
                <Button type="button" variant="outline" size="sm" aria-label={"Remove " + label}
                  onClick={() => edit(funding.filter((_, i) => i !== index))}>Remove</Button>
              </>
            )}
          </div>
        );
      })}
      <Button className="justify-self-start" type="button" size="sm" aria-busy={busy}
        disabled={busy || funding.some((f) => !f.date || !f.amount.trim())} onClick={() => void calculate()}>
        {busy ? "Checking…" : "Check coverage"}
      </Button>
      {error && <p role="alert">{error}</p>}
      {result?.diagnostics.map((d) => <p key={d.field} role="alert">{d.field} · {d.message}</p>)}
      {result && !result.ladder.isComplete && result.ladder.sources.flatMap((source) =>
        source.diagnostics.map((d, i) => <p key={source.index + "-" + i}>{source.name} · {d.message}</p>))}
      {result?.currencies.map((c) => (
        <div key={c.currency} className="grid min-w-0 gap-1">
          <p role="status" className="font-semibold tabular-nums">{c.currency} · {c.firstShortfall
            ? `First shortfall ${c.firstShortfall} · Extra opening cash needed ${bondDecimalText(c.additionalOpeningCash)} · Peak gap on ${c.peakShortfallDate}`
            : "All modeled payments covered"}</p>
          {c.days.filter((d) => d.extraCashIfFundingMissed != null).map((d) => (
            <p key={d.date}>Without the {bondDecimalText(d.funding)} contribution on {d.date}, opening cash needs rise by {bondDecimalText(d.extraCashIfFundingMissed)} {c.currency}.</p>
          ))}
          {c.days.some((d) => !/^0(?:\.0+)?$/.test(d.projectedFromCurve) || !/^0(?:\.0+)?$/.test(d.projectedFromAssumedDraws)) &&
            <p>Projected amounts are already included in the payments shown.</p>}
          <DenseDataTable rows={c.days} getRowId={(d) => d.date} caption={null} ariaLabel={c.currency + " cash coverage"}
            emptyText="No payments." columns={[
              { id: "date", label: "Date", render: (d) => d.date },
              { id: "funding", label: "Funding", align: "right", render: (d) => bondDecimalText(d.funding) },
              { id: "interest", label: "Interest", align: "right", render: (d) => bondDecimalText(d.interest) },
              { id: "principal", label: "Principal", align: "right", render: (d) => bondDecimalText(d.principal) },
              { id: "fees", label: "Fees", align: "right", render: (d) => bondDecimalText(d.fees) },
              { id: "curve", label: "From curve", align: "right", render: (d) => bondDecimalText(d.projectedFromCurve) },
              { id: "draws", label: "From assumed draws", align: "right", render: (d) => bondDecimalText(d.projectedFromAssumedDraws) },
              { id: "headroom", label: "Headroom", align: "right", render: (d) => bondDecimalText(d.headroom) }
            ]} />
        </div>
      ))}
      {result && <p className="text-muted-foreground">{result.methodology}</p>}
    </fieldset>
  );
}
