import { useEffect, useId, useRef, useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { compareBondHoldings } from "@/lib/api/bond-opportunity.api";
import { bondDecimalText, DECIMAL_LITERAL, shiftDecimalPoint } from "@/lib/bond-decimal-format";
import { formatRatioAsPercent } from "@/lib/format";
import type { BondHoldingsOverlapResult, BondHoldingsOverlapRow, BondOpportunityResult } from "@/types/bond-opportunity.types";

/** Relates every screened bond to one account's accepted holdings, at the screen's own cutoffs. */
export function BondHoldingsOverlapForm({ result, overlap, onOverlap }: {
  result: BondOpportunityResult;
  overlap: BondHoldingsOverlapResult | null;
  onOverlap: (overlap: BondHoldingsOverlapResult | null) => void;
}) {
  const id = useId();
  const [bookId, setBookId] = useState("");
  const [accountId, setAccountId] = useState("");
  const [limit, setLimit] = useState("");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  function edit(change: () => void) {
    active.current?.abort(); setPending(false); setError(null); onOverlap(null); change();
  }

  async function check() {
    if (!bookId.trim() || !accountId.trim()) { setError("Enter the account and its ledger book."); return; }
    if (limit.trim() && !DECIMAL_LITERAL.test(limit.trim())) { setError("Enter the issuer limit as a plain number."); return; }
    active.current?.abort();
    const controller = new AbortController(); active.current = controller;
    setPending(true); setError(null); onOverlap(null);
    try {
      const response = await compareBondHoldings({ bookId: bookId.trim(), accountId: accountId.trim() }, {
        asOf: result.request.terms.asOf, knownAtUtc: result.request.terms.knownAtUtc,
        securityIds: result.rows.map((row) => row.securityId), issuerLimit: limit.trim() ? shiftDecimalPoint(limit, -2) : null
      }, { signal: controller.signal });
      if (!controller.signal.aborted) onOverlap(response);
    } catch (failure) {
      if (!controller.signal.aborted) setError(describeApiError(failure, "The account's holdings could not be compared.").summary);
    } finally { if (!controller.signal.aborted) setPending(false); }
  }

  return <details className="rounded border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Check against an account's holdings</summary>
    <div className="mt-3 space-y-3">
      <FormGrid columns={3}>
        <FormRow label="Holdings account ID" labelFor={`${id}-account`}><Input id={`${id}-account`} value={accountId} onChange={(e) => edit(() => setAccountId(e.target.value))} /></FormRow>
        <FormRow label="Holdings ledger book ID" labelFor={`${id}-book`}><Input id={`${id}-book`} value={bookId} onChange={(e) => edit(() => setBookId(e.target.value))} /></FormRow>
        <FormRow label="Flag issuers at or above (%, optional)" labelFor={`${id}-limit`} hint="Share of the account's bond face in the same currency."><Input id={`${id}-limit`} inputMode="decimal" value={limit} onChange={(e) => edit(() => setLimit(e.target.value))} /></FormRow>
      </FormGrid>
      <Button type="button" variant="outline" size="sm" disabled={pending || !result.rows.length} onClick={() => void check()}>{pending ? "Reading holdings…" : "Compare with holdings"}</Button>
      {error ? <StatusBanner role="alert" tone="danger" title={error} /> : null}
      {overlap ? <div role="status" className="space-y-1 text-xs">
        <p>{overlap.holdingsAsOf ? <>Accepted holdings from <LocalDateText value={overlap.holdingsAsOf} />.</> : "No accepted holdings were found."}</p>
        <ul className="list-disc pl-4 text-muted-foreground">{overlap.notes.map((note) => <li key={note}>{note}</li>)}</ul></div> : null}
    </div></details>;
}

export function BondHoldingsOverlapCell({ row }: { row?: BondHoldingsOverlapRow }) {
  if (!row) return null;
  return <div className="max-w-56 whitespace-normal text-xs">
    {row.reachesIssuerLimit ? <Badge variant="warning">At issuer limit</Badge> : null}
    {row.held ? <span className="block">Holds {bondDecimalText(row.held.currentFace)} {row.held.currency} face</span> : null}
    {row.sameIssuer.map((bond) => <span key={bond.securityId} className="block">Same issuer: {bond.displayName}, {bondDecimalText(bond.currentFace)} {bond.currency}</span>)}
    <span className="block text-muted-foreground">{row.issuerShare != null
      ? `Issuer is ${formatRatioAsPercent(Number(row.issuerShare), { maximumFractionDigits: 1 })} of ${row.currency} bond face`
      : `Issuer share not available: ${row.issuerShareReason}`}</span></div>;
}
