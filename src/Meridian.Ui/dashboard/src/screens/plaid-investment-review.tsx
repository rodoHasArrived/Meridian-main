import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { confirmInvestmentAction, listInvestmentReviews, type InvestmentReview } from "@/lib/api/plaid-investments.api";

type Action = "capture" | "forget";

function ObservationTable({ review }: { review: InvestmentReview }) {
  if (!review.readAt) return null;
  return <>
    <div className="grid gap-1 text-xs sm:grid-cols-2">
      <div className="grid gap-1">
        <strong>Plaid · {formatTimestamp(review.readAt)}</strong>
        <span className="break-all">Request {review.requestId ?? "not reported"}</span>
      </div>
      <div className="grid gap-1">
        <strong>{review.broker ?? "Direct broker"} · {review.brokerReadAt ? formatTimestamp(review.brokerReadAt) : "Read time unknown"}</strong>
        <span>{review.brokerStatus}</span>
      </div>
    </div>
    <p className="text-xs text-muted-foreground">The times show when each source was read. The holdings may reflect different dates.
      Symbol-only matches need verification. This comparison adds nothing to portfolio totals.</p>
    {review.rows.length ? <div className="max-h-80 overflow-auto">
      <DenseDataTable ariaLabel={review.accountName + " holdings comparison"}
        rows={review.rows.map((row, index) => ({ ...row, index }))} getRowId={row => String(row.index)}
        emptyText="No holdings reported." maxVisibleRows={null} columns={[
          { id: "plaid", label: "Plaid security", rowHeader: true, className: "max-w-60 break-words",
            render: row => row.plaid ? <>{row.plaid.symbol || row.plaid.name || "Unresolved"}<br />
              <span className="break-all text-muted-foreground">{row.plaid.isin ?? row.plaid.cusip ?? row.plaid.securityId}</span></> : "Not observed" },
          { id: "plaidQuantity", label: "Plaid quantity", numeric: true,
            render: row => row.plaid ? <><span>{row.plaid.quantity}</span><br />{row.plaid.currency ?? "Currency unknown"}</> : VALUE_STATE_LABELS.unavailable },
          { id: "broker", label: "Broker security", className: "max-w-52 break-words",
            render: row => <>{row.brokerSymbol ?? "Not observed"}
              {row.brokerSecurityId && <span className="block break-all text-muted-foreground">{row.brokerSecurityId}</span>}</> },
          { id: "brokerQuantity", label: "Broker quantity", numeric: true, render: row => row.brokerQuantity != null
            ? <><span>{row.brokerQuantity}</span><br />{row.brokerCurrency ?? "Currency unknown"}</> : VALUE_STATE_LABELS.unavailable },
          { id: "comparison", label: "Comparison", render: row => row.classification }
        ]} />
    </div> : <p>No holdings were reported in the available observations.</p>}
  </>;
}

function InvestmentAccount({ review, busy, onApply }: {
  review: InvestmentReview;
  busy: boolean;
  onApply: (review: InvestmentReview, action: Action) => Promise<void>;
}) {
  const [action, setAction] = useState<Action>();
  const [confirmed, setConfirmed] = useState(false);
  return <article aria-label={review.accountName + " investment mapping"} className="grid min-w-0 gap-3 rounded border border-border p-3 text-sm">
    <h4 className="font-medium">{review.institution} · {review.accountName}</h4>
    <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 break-all text-xs">
      <dt>Connection</dt><dd>{review.connectionId} · {review.itemId}</dd>
      <dt>Plaid account</dt><dd>{review.plaidAccountId}</dd>
      <dt>Meridian account</dt><dd>{review.fundAccountId}</dd>
      <dt>Consent ends</dt><dd>{review.consentExpiresAt ? formatTimestamp(review.consentExpiresAt) : "Not reported"}</dd>
    </dl>
    {!review.canRead && <p role="status">Access unavailable. Check consent and the host investment settings.</p>}
    <ObservationTable review={review} />
    {!action ? <div className="flex flex-wrap gap-2">
      {review.canRead && <Button size="sm" disabled={busy} onClick={() => setAction("capture")}>
        {review.hasCapture ? "Replace observation" : "Review access"}</Button>}
      {review.hasCapture && <Button size="sm" disabled={busy} variant="outline" onClick={() => setAction("forget")}>
        Clear investment mapping</Button>}
    </div> : <fieldset disabled={busy} className="grid gap-2 rounded border border-border p-3">
      <legend className="font-medium">{action === "capture" ? "Read one account" : "Remove the retained comparison"}</legend>
      <Checkbox checked={confirmed} disabled={busy} onCheckedChange={setConfirmed}
        label={action === "capture"
          ? "I confirm this mapping and consent to one holdings read. Keep only the latest Plaid observation for comparison."
          : "Clear the local observation and mapping. The token stays pending until I remove it from Pending bank links."} />
      <div className="flex flex-wrap gap-2">
        <Button size="sm" variant="outline" onClick={() => { setConfirmed(false); setAction(undefined); }}>Cancel</Button>
        <Button size="sm" variant={action === "forget" ? "destructive" : "default"} disabled={!confirmed}
          onClick={() => void onApply(review, action)}>{action === "forget" ? "Clear mapping" : "Read and retain holdings"}</Button>
      </div>
    </fieldset>}
  </article>;
}

export function PlaidInvestmentReviews({ onChange }: { onChange: () => Promise<void> }) {
  const [data, setData] = useState<InvestmentReview[]>();
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const [notice, setNotice] = useState("");
  const current = useRef<AbortController | null>(null);
  useEffect(() => () => current.current?.abort(), []);

  async function load() {
    current.current?.abort();
    const controller = new AbortController();
    current.current = controller;
    setBusy(true);
    setFailed(false);
    setData(undefined);
    try {
      const result = await listInvestmentReviews(controller.signal);
      if (!controller.signal.aborted) setData(result);
    } catch {
      if (!controller.signal.aborted) setFailed(true);
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  async function apply(review: InvestmentReview, action: Action) {
    const controller = current.current;
    if (busy || !controller || controller.signal.aborted) return;
    setBusy(true);
    setNotice("");
    try {
      await confirmInvestmentAction(review, action);
      if (!controller.signal.aborted) setNotice(action === "forget"
        ? "Mapping cleared. Review pending links to revoke Plaid access." : "Holdings observation retained.");
    } catch {
      if (!controller.signal.aborted) setNotice("Action unconfirmed. Verify the latest observation before continuing.");
    } finally {
      if (!controller.signal.aborted) await Promise.all([load(), onChange()]);
    }
  }

  return <section aria-label="Investment reviews" className="grid min-w-0 gap-2">
    <div className="flex flex-wrap items-center gap-3">
      <Button size="sm" variant="outline" disabled={busy} onClick={() => void load()}>
        {data ? "Refresh investment reviews" : "Review investment holdings"}
      </Button>
      {busy && <span role="status">Checking investment reviews…</span>}
    </div>
    {notice && <p role="status" className="text-sm">{notice}</p>}
    {failed && <p role="alert" className="text-sm">Could not load investment reviews. Check your company and account access.</p>}
    {data && !data.length && <p className="text-sm">No investment mappings available. Link one investment account and ask the host administrator to map it.</p>}
    {data?.map(review => <InvestmentAccount key={review.version} review={review} busy={busy} onApply={apply} />)}
  </section>;
}
