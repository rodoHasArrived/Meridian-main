import { useEffect, useRef, useState } from "react";
import { ArrangementCoverageResults } from "./arrangement-coverage-results";
import { SaveStudy, calculateHistoryCoverage } from "./financial-arrangement-study";
import type { FinancialArrangementRevisionHistoryRequest } from "@/types/financial-arrangement-revisions.types";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { analyzeArrangementCoverage } from "@/lib/api/financial-arrangement-obligations.api";
import { describeApiError } from "@/lib/api-errors";
import type { ArrangementCoverage, ArrangementFunding, FinancialArrangementObligationLadderRequest } from "@/types/financial-arrangement-obligations.types";

export function BorrowerCoverage({ request, currencies, history }: {
  history?: FinancialArrangementRevisionHistoryRequest;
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
      const data = history
        ? await calculateHistoryCoverage(history, funding, controller.signal)
        : await analyzeArrangementCoverage(request, funding, { signal: controller.signal });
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
      {result?.isComplete && <>
        <ArrangementCoverageResults result={result} />
        <SaveStudy request={history ? { history, funding } : { ladder: request, funding }} label="Save funding study" />
      </>}
    </fieldset>
  );
}
