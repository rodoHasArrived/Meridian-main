import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { apiPostJson } from "@/lib/api";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { BondDecimal } from "@/types/bond-analytics.types";
import type { ArrangementDiagnostic, ArrangementPerspective, FinancialArrangementDefinition } from "@/types/financial-arrangement.types";

interface InterimView {
  date: string;
  currency: string;
  perspective: ArrangementPerspective;
  isCalculated: boolean;
  accruedCashInterest: BondDecimal | null;
  cashInterestDue: BondDecimal | null;
  principalDue: BondDecimal | null;
  feesDue: BondDecimal | null;
  diagnostics: ArrangementDiagnostic[];
  methodology: string;
}

export function ArrangementInterim({ definition }: { definition: FinancialArrangementDefinition }) {
  const [date, setDate] = useState("");
  const [result, setResult] = useState<InterimView | null>(null);
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const pending = useRef<AbortController | null>(null);

  useEffect(() => {
    setDate("");
    setBusy(false);
    setResult(null);
    setError("");
    return () => pending.current?.abort();
  }, [definition]);

  if (definition.floating || definition.capitalizedInterest || definition.delayedDraw)
    return <p className="text-muted-foreground">Interim accrual requires fixed cash interest without delayed draws or capitalization.</p>;

  function edit(value: string) {
    pending.current?.abort();
    setBusy(false);
    setDate(value);
    setResult(null);
    setError("");
  }

  async function calculate() {
    const controller = new AbortController();
    pending.current = controller;
    setBusy(true);
    setError("");
    setResult(null);
    try {
      const data = await apiPostJson<InterimView>(UI_API_ROUTES.FinancialArrangementInterim,
        { request: { definition, asOfDate: date }, date }, { signal: controller.signal, allowDevelopmentFallback: false });
      if (!controller.signal.aborted) setResult(data);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "Accrued interest could not be calculated.").summary);
    } finally {
      if (pending.current === controller) setBusy(false);
    }
  }

  return (
    <section className="grid gap-2 border-t border-border/60 pt-3" aria-label="Interim cash interest">
      <h4 className="text-sm font-semibold">Interim cash interest</h4>
      <p>Interest accrues up to, but excluding, the selected date. Cash due that day appears separately. No payment or journal is recorded.</p>
      <div className="flex flex-wrap items-end gap-2">
        <label className="grid gap-1 font-medium text-muted-foreground">Accrual date
          <Input type="date" min={definition.startDate} max={definition.maturityDate} value={date} onChange={(e) => edit(e.target.value)} />
        </label>
        <Button type="button" variant="outline" size="sm" aria-busy={busy}
          disabled={busy || !date || date < definition.startDate || date > definition.maturityDate} onClick={() => void calculate()}>
          {busy ? "Calculating…" : "Calculate accrued interest"}
        </Button>
      </div>
      {error && <p role="alert">{error}</p>}
      {result?.diagnostics.map((d, index) => <p role="status" key={index}>{d.message}</p>)}
      {result?.isCalculated && (
        <>
          <p role="status" className="font-semibold tabular-nums">
            {result.perspective} · {result.date} · {result.currency} · Accrued interest {bondDecimalText(result.accruedCashInterest)}
          </p>
          <p className="tabular-nums">Due on this date · Interest {bondDecimalText(result.cashInterestDue)} · Principal {bondDecimalText(result.principalDue)} · Fees {bondDecimalText(result.feesDue)}</p>
          <p className="text-muted-foreground">{result.methodology}</p>
        </>
      )}
    </section>
  );
}
