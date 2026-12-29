import { useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { previewFacility } from "@/lib/api/direct-lending.api";
import { formatCurrencyWithCode, formatUtcDate } from "@/lib/format";
import type { FacilityDraft, FacilityPreview } from "@/types/direct-lending.types";

export function FacilityEditor({ loanId }: { loanId: string }) {
  const [asOf, setAsOf] = useState(() => new Date().toISOString().slice(0, 10));
  const [base, setBase] = useState<FacilityPreview["reference"]>();
  const [result, setResult] = useState<FacilityPreview>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");

  async function run(draft?: FacilityDraft) {
    setBusy(true);
    setError("");
    setResult(undefined);
    try {
      const preview = await previewFacility(loanId, asOf, draft);
      if (!draft) setBase(preview.reference);
      setResult(preview);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : "Facility preview unavailable.");
    } finally {
      setBusy(false);
    }
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!base) return;
    const data = new FormData(event.currentTarget);
    void run({
      expectedVersion: base.version,
      expectedTermsHash: base.termsHash,
      committedLimit: Number(data.get("limit")),
      availableFrom: String(data.get("from")),
      availableThrough: String(data.get("through")),
      annualUnusedFeeRate: Number(data.get("rate")),
      reason: String(data.get("reason")).trim()
    });
  }

  return (
    <section aria-label="Revolving facility preview" className="grid gap-3 rounded-md border border-border p-3 text-xs">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h3 className="text-sm font-semibold">Revolving facility preview</h3>
          <p className="text-muted-foreground">Replay servicing under one terms version. No changes are saved or posted.</p>
        </div>
        <div className="flex items-end gap-2">
          <label>As of<Input type="date" value={asOf} disabled={busy} onChange={(event) => {
            setAsOf(event.target.value);
            setResult(undefined);
          }} /></label>
          <Button type="button" disabled={busy || !asOf} onClick={() => {
            setBase(undefined);
            void run();
          }}>{base ? "Reload terms" : "Load facility"}</Button>
        </div>
      </div>
      {base && (
        <form onSubmit={submit} onChange={() => setResult(undefined)}>
          <fieldset disabled={busy} className="grid grid-cols-3 items-end gap-2 xl:grid-cols-6">
            <legend className="mb-2 font-medium">
              {base.borrower.borrowerName} · {base.currency} · Version {base.version} · Unused fee ACT/{base.feeDayBasis}
              {base.securityId && <span className="ml-2 text-muted-foreground">Security {base.securityId}</span>}
            </legend>
            <label>Committed limit<Input name="limit" type="number" required min="0" step="any" defaultValue={base.committedLimit} /></label>
            <label>Available from<Input name="from" type="date" required defaultValue={base.availableFrom} /></label>
            <label>Through (inclusive)<Input name="through" type="date" required defaultValue={base.availableThrough} /></label>
            <label>Annual rate (0.01 = 1%)<Input name="rate" type="number" min="0" max="1" step="any" required defaultValue={base.annualUnusedFeeRate} /></label>
            <label>Edit reason<Input name="reason" required pattern=".*\S.*" /></label>
            <Button type="submit" disabled={!asOf}>Preview draft</Button>
          </fieldset>
        </form>
      )}
      {busy && <p role="status">Calculating facility…</p>}
      {error && <p role="alert" className="text-danger">{error}</p>}
      {result && (
        <div role="status" className="grid gap-2 border-t border-border pt-2">
          <p className="text-muted-foreground">
            {result.draftReason ? `Draft · ${result.draftReason}` : "Recorded terms"} · {formatUtcDate(new Date(result.asOf))} · {result.sourceEventIds.length} servicing events
          </p>
          <dl className="grid grid-cols-5 gap-2">
            {Object.entries({
              "Funded principal": result.fundedPrincipal,
              "Unused commitment": result.unusedCommitment,
              "Cancelled limit": result.cancelled,
              "Available to draw": result.availableToDraw,
              "Daily unused fee": result.dailyCommitmentFee
            }).map(([label, amount]) => (
              <div key={label}>
                <dt className="text-muted-foreground">{label}</dt>
                <dd className="font-semibold tabular-nums">{formatCurrencyWithCode(amount, result.reference.currency)}</dd>
              </div>
            ))}
          </dl>
        </div>
      )}
    </section>
  );
}
