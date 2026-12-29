import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { solveFinancialArrangementBreakEven } from "@/lib/api/financial-arrangement-break-even.api";
import type { ArrangementBreakEvenTerm, FinancialArrangementBreakEven } from "@/types/financial-arrangement-break-even.types";
import type { ArrangementRateUnit, FinancialArrangementDefinition } from "@/types/financial-arrangement.types";

export interface FinancialArrangementBreakEvenPanelProps {
  /** Arrangements the analyst added to the comparison; the first is the baseline. */
  alternatives: FinancialArrangementDefinition[];
  discountRate?: string | null;
  rateUnit?: ArrangementRateUnit | null;
  /** Adds the solved hypothetical definition to the comparison when the analyst chooses to. */
  onAddSolved?: (definition: FinancialArrangementDefinition) => void;
}

const TERM_LABELS: Record<ArrangementBreakEvenTerm, string> = {
  FixedRate: "Fixed rate",
  FloatingSpread: "Floating spread",
  UpfrontFee: "Additional upfront fee"
};

/** The terms a solve can vary for one alternative, from its own components. */
export const breakEvenTerms = (alternative: FinancialArrangementDefinition | undefined): ArrangementBreakEvenTerm[] =>
  !alternative ? [] : alternative.floating ? ["FloatingSpread", "UpfrontFee"] : ["FixedRate", "UpfrontFee"];

/**
 * Finds the value of one alternative term at which its discounted payments equal the baseline's.
 * A server calculation over the same previews as the comparison; the result is a hypothetical
 * definition, never an offer, a price or a fair value.
 */
export function FinancialArrangementBreakEvenPanel({ alternatives, discountRate, rateUnit, onAddSolved }: FinancialArrangementBreakEvenPanelProps) {
  const [alternativeIndex, setAlternativeIndex] = useState(1);
  const [term, setTerm] = useState<ArrangementBreakEvenTerm | "">("");
  const [result, setResult] = useState<FinancialArrangementBreakEven | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const inFlight = useRef<AbortController | null>(null);

  const alternative = alternatives[alternativeIndex];
  const terms = breakEvenTerms(alternative);
  const reset = () => { inFlight.current?.abort(); setBusy(false); setResult(null); setError(null); };

  useEffect(() => {
    reset();
    setAlternativeIndex((current) => (current >= 1 && current < alternatives.length ? current : 1));
    setTerm("");
  }, [alternatives]);
  useEffect(() => { reset(); }, [discountRate, rateUnit]);
  useEffect(() => () => inFlight.current?.abort(), []);

  if (alternatives.length < 2) return null;

  async function solve() {
    if (!term) { setError("Choose which term of the alternative to solve; none is assumed."); return; }
    if (!discountRate?.trim()) { setError("Enter the analytical discount rate above; break-even has no default rate."); return; }
    inFlight.current?.abort();
    const controller = new AbortController();
    inFlight.current = controller;
    setBusy(true);
    setError(null);
    setResult(null);
    try {
      const solved = await solveFinancialArrangementBreakEven({
        baseline: alternatives[0], alternative, term, discountRate: discountRate.trim(), discountRateUnit: rateUnit ?? null
      }, { signal: controller.signal });
      if (!controller.signal.aborted) setResult(solved);
    } catch (reason) {
      if (!controller.signal.aborted) setError(describeApiError(reason, "The break-even term could not be solved.").summary);
    } finally {
      if (inFlight.current === controller) setBusy(false);
    }
  }

  return (
    <div className="grid gap-2 border-t border-border/60 pt-3" aria-label="Break-even solver">
      <p className="text-muted-foreground">
        Solve one term of an alternative so its discounted payments equal those of {alternatives[0].name} (the baseline) at the analytical discount rate.
      </p>
      <div className="flex flex-wrap items-end gap-2">
        <label className="grid gap-1 font-medium text-muted-foreground">Alternative
          <Select aria-label="Break-even alternative" value={String(alternativeIndex)} onChange={(e) => { reset(); setAlternativeIndex(Number(e.target.value)); setTerm(""); }}>
            {alternatives.slice(1).map((a, i) => <option key={`${i + 1}:${a.name}`} value={String(i + 1)}>{a.name}</option>)}
          </Select>
        </label>
        <label className="grid gap-1 font-medium text-muted-foreground">Term to solve
          <Select aria-label="Break-even term" value={term} onChange={(e) => { reset(); setTerm(e.target.value as ArrangementBreakEvenTerm | ""); }}>
            <option value="">Choose a term</option>
            {terms.map((t) => <option key={t} value={t}>{TERM_LABELS[t]}</option>)}
          </Select>
        </label>
        <Button type="button" size="sm" variant="outline" disabled={busy} aria-busy={busy} onClick={() => void solve()}>
          {busy ? "Solving…" : "Solve break-even"}
        </Button>
      </div>
      {error ? <p role="alert">{error}</p> : null}
      {result ? (
        <div className="grid gap-1" aria-label="Break-even result">
          {result.diagnostics.map((d) => (
            <p key={`${d.code}:${d.field}`} role="status"><span className="font-mono">{d.severity} {d.code}</span>: {d.message}</p>
          ))}
          {result.isSolved ? (
            <>
              <p className="font-mono" aria-label="Break-even value">
                {TERM_LABELS[result.term]}: {bondDecimalText(result.solvedValue)} {result.unit} (stated {bondDecimalText(result.statedValue)}, change {bondDecimalText(result.changeFromStated)})
              </p>
              <p className="font-mono">
                Discounted payments: baseline {bondDecimalText(result.baselinePresentValue)} · alternative as stated {bondDecimalText(result.alternativePresentValue)} ·
                solved {bondDecimalText(result.achievedPresentValue)} · residual {bondDecimalText(result.residual)} (bound {bondDecimalText(result.tolerance)})
              </p>
              {onAddSolved && result.solvedDefinition && alternatives.length < 10 ? (
                <Button type="button" size="sm" variant="ghost" className="w-fit"
                  onClick={() => onAddSolved({ ...result.solvedDefinition!, name: `${alternative.name} (break-even ${TERM_LABELS[result.term].toLowerCase()})` })}>
                  Add solved terms to comparison
                </Button>
              ) : null}
            </>
          ) : null}
          <p className="text-muted-foreground">{result.methodology} Hypothetical · not fair value · not an offer.</p>
        </div>
      ) : null}
    </div>
  );
}
