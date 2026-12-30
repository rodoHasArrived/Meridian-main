import { useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { acceptObservedBalance, loadObservedBalance } from "@/lib/api/observed-balance.api";
import { isApiError } from "@/lib/api-errors";
import { formatUtcTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxAmount as exactAmount, formatTaxDecimal as exactDecimal } from "@/lib/ledger-tax-results-format";
import type { ObservedBalanceReview, ObservedPosition } from "@/types/observed-balance.types";

/** Key by account and observation time, so a review never outlives the read it describes. */
export function ObservedBalance({ accountId }: { accountId: string }) {
  const [review, setReview] = useState<ObservedBalanceReview | null>(null);
  const [busy, setBusy] = useState<"read" | "accept" | null>(null);
  const [failure, setFailure] = useState("");
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  async function request(reviewToken?: string) {
    const controller = new AbortController();
    const signal = controller.signal;
    active.current?.abort();
    active.current = controller;
    setBusy(reviewToken ? "accept" : "read");
    setFailure("");
    try {
      const result = reviewToken ? await acceptObservedBalance(accountId, reviewToken, signal)
        : await loadObservedBalance(accountId, signal);
      if (!signal.aborted) setReview(result);
    } catch (error) {
      if (signal.aborted) return;
      const denied = isApiError(error) && [401, 403, 404].includes(error.status);
      if (denied || !reviewToken) setReview(null);
      setFailure(denied ? "This balance is unavailable in this account scope. Check your account and brokerage access."
        : isApiError(error) && error.status === 409 ? error.message
          : reviewToken ? "The service did not confirm this. Review again before retrying; accepting twice never counts a balance twice."
            : "Could not load the read-only balance. Try again.");
    } finally {
      if (!signal.aborted) setBusy(null);
    }
  }

  const waiting = busy ? "A request is in progress." : null;
  const blocked = waiting ?? (failure ? "Review again to see the latest figures." : null);
  const token = review?.canAccept ? review.reviewToken : null;
  return (
    <section className="min-w-0 space-y-3 text-sm" aria-label="Read-only balance" aria-busy={!!busy}>
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" size="sm" variant="outline" disabled={!!busy} disabledReason={waiting} onClick={() => void request()}>
          {review || failure ? "Review again" : "Review this balance"}
        </Button>
        {token && (
          <Button type="button" size="sm" disabled={!!blocked} disabledReason={blocked} onClick={() => void request(token)}>Accept this balance</Button>
        )}
        <p className="text-muted-foreground">Accepting counts this one read in your totals. Later reads need their own review.</p>
      </div>
      <div role="status" className="text-xs">{busy === "read" ? "Loading the read-only balance…" : busy === "accept" ? "Accepting the balance…" : ""}</div>
      {failure && <StatusBanner role="alert" tone="danger" title="Balance not accepted or loaded" detail={failure} />}
      {review && <BalanceReview review={review} />}
    </section>
  );
}

function BalanceReview({ review }: { review: ObservedBalanceReview }) {
  const amount = (value: string | null | undefined) =>
    value == null ? VALUE_STATE_LABELS.unavailable : exactAmount(value, review.currency);
  const { current } = review;
  // Two contracts can share a symbol, so the symbol alone does not identify a row.
  const rows = review.positions.map((row, index) => ({ ...row, id: `${index}:${row.symbol}` }));
  const columns: DenseDataTableColumn<ObservedPosition & { id: string }>[] = [
    { id: "symbol", label: "Symbol", render: row => row.symbol },
    { id: "quantity", label: "Quantity", numeric: true, render: row => exactDecimal(row.quantity) },
    { id: "value", label: "Market value", numeric: true,
      render: row => row.marketValue == null ? VALUE_STATE_LABELS.unavailable : exactDecimal(row.marketValue, 2) }
  ];
  const facts: [string, string][] = [
    ["Read at", formatUtcTimestamp(new Date(review.observedAtUtc))],
    ["Cash", amount(review.cash)],
    ["Positions", amount(review.securities)],
    ["Total", amount(review.total)],
    ["Balance now", current ? `${exactAmount(current.total, current.currency)} on ${current.asOfDate}` : "None recorded"],
    ...(review.change != null ? [["Change to the balance", amount(review.change)] as [string, string]] : [])
  ];
  return (
    <>
      {review.status === "Refused" && (
        <StatusBanner tone="warning" title="This balance cannot be accepted" detail={<Lines items={review.refusals} />} />
      )}
      {review.status === "Accepted" && (
        <StatusBanner tone="success" title="Accepted"
          detail={[review.acceptedBy && `By ${review.acceptedBy}`, review.acceptedAtUtc && formatUtcTimestamp(new Date(review.acceptedAtUtc))].filter(Boolean).join(" · ")} />
      )}
      {review.cautions.length > 0 && <StatusBanner tone="info" title="Before you rely on it" detail={<Lines items={review.cautions} />} />}
      <dl className="grid gap-x-6 gap-y-1 sm:grid-cols-2">
        {facts.map(([label, value]) => (
          <div key={label} className="flex justify-between gap-3">
            <dt className="text-muted-foreground">{label}</dt>
            <dd className="text-right font-medium tabular-nums">{value}</dd>
          </div>
        ))}
      </dl>
      <DenseDataTable columns={columns} rows={rows} getRowId={row => row.id} ariaLabel="Read-only positions"
        caption={`Positions for ${review.accountName} as ${review.providerId} reported them, in ${review.currency}.`}
        emptyText="The provider listed no positions." />
      <p className="text-xs text-muted-foreground">{review.attestation}</p>
    </>
  );
}

function Lines({ items }: { items: string[] }) {
  return <>{items.map(item => <p key={item}>{item}</p>)}</>;
}
