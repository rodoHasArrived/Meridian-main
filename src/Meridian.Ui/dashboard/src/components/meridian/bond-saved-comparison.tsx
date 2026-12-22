import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { FormGrid, FormRow } from "@/components/ui/form";
import { StatusBanner } from "@/components/ui/status-banner";
import { loadBondComparison, saveBondComparison } from "@/lib/api/bond-workflow.api";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import type { BondComparisonResult, BondScreeningQuery, BondWorkflowRequest } from "@/types/bond-workflow.types";
import { TimeText } from "@/components/ui/time-text";
import { AsOfText } from "@/components/ui/as-of-text";

export function BondSavedComparison({ requests, screeningCriteria, pricingScope }: {
  requests: BondWorkflowRequest[];
  screeningCriteria?: BondScreeningQuery;
  pricingScope?: { accountId: string; bookId: string };
}) {
  const id = useId(); const [book, setBook] = useState(""); const [account, setAccount] = useState(""); const [runId, setRunId] = useState("");
  const [origin, setOrigin] = useState<{ criteria: BondScreeningQuery; securityIds: string[] } | null>(null);
  const [result, setResult] = useState<BondComparisonResult | null>(null); const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null); const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  function edit(change: () => void) { active.current?.abort(); setPending(false); setResult(null); setOrigin(null); setError(null); change(); }
  async function run(saving: boolean) {
    active.current?.abort(); const controller = new AbortController(); active.current = controller; setResult(null); setOrigin(null); setError(null);
    if (!book.trim() || !account.trim() || (!saving && !runId.trim())) { setError("Enter the account, book and retained comparison ID when reopening."); return; }
    if (saving && pricingScope && (book.trim().toLowerCase() !== pricingScope.bookId.toLowerCase()
      || account.trim().toLowerCase() !== pricingScope.accountId.toLowerCase())) {
      setError("Use the same account and book used for calculation, or recalculate in the intended scope.");
      return;
    }
    setPending(true);
    try {
      const options = { signal: controller.signal, allowDevelopmentFallback: false };
      if (saving && requests.length) {
        const identity = runId.trim() || crypto.randomUUID();
        setRunId(identity);
        const saved = await saveBondComparison(book.trim(), account.trim(),
          { runId: identity, context: requests[0].context, bonds: requests, screeningCriteria }, options);
        if (!controller.signal.aborted) {
          setResult(saved);
          if (screeningCriteria) setOrigin({ criteria: screeningCriteria, securityIds: requests.map((bond) => bond.securityId) });
        }
      } else {
        const saved = await loadBondComparison(book.trim(), account.trim(), runId.trim(), options);
        if (!controller.signal.aborted) {
          setResult(saved.result);
          if (saved.request.screeningCriteria) {
            setOrigin({ criteria: saved.request.screeningCriteria, securityIds: saved.request.bonds.map((bond) => bond.securityId) });
          }
        }
      }
    } catch (failure) { if (!controller.signal.aborted) setError(describeApiError(failure, "Retained comparison unavailable.").summary); }
    finally { if (!controller.signal.aborted) setPending(false); }
  }
  return <details className="rounded border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Save or reopen an account comparison</summary><div className="mt-3 space-y-3">
    {screeningCriteria ? <p className="text-xs text-muted-foreground">Saving calculates the selected inputs in the entered account and book. Values may differ from an unscoped preview.</p> : null}
    <FormGrid columns={3}>
    <FormRow label="Comparison account ID" labelFor={`${id}-account`}><Input id={`${id}-account`} value={account} onChange={(e) => edit(() => setAccount(e.target.value))} /></FormRow>
    <FormRow label="Comparison book ID" labelFor={`${id}-book`}><Input id={`${id}-book`} value={book} onChange={(e) => edit(() => setBook(e.target.value))} /></FormRow>
    <FormRow label="Retained comparison ID" labelFor={`${id}-run`} hint="A new ID is generated when saving with this blank."><Input id={`${id}-run`} value={runId} onChange={(e) => edit(() => setRunId(e.target.value))} /></FormRow>
  </FormGrid><div className="flex flex-wrap gap-2"><Button type="button" variant="outline" disabled={pending || !requests.length} onClick={() => void run(true)}>Retain calculated comparison</Button><Button type="button" variant="outline" disabled={pending} onClick={() => void run(false)}>Reopen retained comparison</Button></div>
    {error ? <StatusBanner role="alert" tone="danger" title="Comparison unavailable" detail={error} /> : null}
    {origin ? <details>
      <summary className="cursor-pointer text-sm">Retained selection criteria and membership</summary>
      <dl className="grid gap-1 break-words pt-2 text-xs">
        <div><dt>Economic date and knowledge cutoff</dt><dd><AsOfText value={origin.criteria.asOf} /> · <TimeText value={origin.criteria.knownAtUtc} precision="second" /></dd></div>
        <div><dt>Maturity window</dt><dd>{origin.criteria.maturityFrom} through {origin.criteria.maturityTo}</dd></div>
        <div><dt>Issuer, currency and coupon</dt><dd>{origin.criteria.issuer || "Any"} · {origin.criteria.currency || "Any"} · {origin.criteria.couponKind || "Any"}</dd></div>
        <div><dt>Call protection through</dt><dd>{origin.criteria.callProtectedThrough || "Any"}</dd></div>
        <div><dt>Rating agency and accepted codes</dt><dd>{origin.criteria.ratingAgency || "Any"} · {origin.criteria.acceptedRatings?.join(", ") || "Any"}</dd></div>
        <div><dt>Selected security IDs</dt><dd><ul>{origin.securityIds.map((securityId) => <li key={securityId} className="break-all font-mono">{securityId}</li>)}</ul></dd></div>
      </dl>
      <p className="pt-2 text-xs text-muted-foreground">Researcher-supplied selection context. Reference terms are screened by economic date. The reference query cannot verify when those terms were recorded.</p>
    </details> : null}
    {result ? <section aria-label="Retained bond comparison" className="space-y-2"><p className="break-all text-xs">Retained ID {result.runId} · {result.modelVersion} · settlement {result.context.settlementDate} · {result.isComplete ? "Complete coverage" : "Partial coverage"}</p>{result.issues.map((issue, index) => <p className="text-xs text-warning" key={index}>{issue}</p>)}<ul className="space-y-2 text-xs">{result.bonds.map((bond, index) => <li key={`${bond.securityId}-${index}`} className="break-all">{bond.securityId} · {bond.currency} · purchase cash {bondDecimalText(bond.totalCash)} · projected-flow yield {bondDecimalText(bond.yield)} · YTW {bondDecimalText(bond.yieldToWorst)}{bond.issues.map((issue, issueIndex) => <p key={issueIndex}>{issue.code}: {issue.reason}</p>)}</li>)}</ul></section> : null}
  </div></details>;
}
