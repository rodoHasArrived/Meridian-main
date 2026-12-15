// The review-step parts of the Live Quotes quick ticket: the server-computed consequence the
// operator acknowledges, and the receipt kept after the server answers. Split from
// live-quotes-screen.tsx (ADR-017 no-new-god-file ratchet).
import { DetailFields, type DetailField } from "@/components/meridian/detail-pane";
import { Button } from "@/components/ui/button";
import { formatFinancialValue } from "@/lib/financial-value-format";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { cn } from "@/lib/utils";
import type { QuickTicketConsequenceViewModel, QuickTicketReceipt } from "./live-quotes-screen.quick-trade";

function amount(value: string | null | undefined, currency: string | null): string {
  return value == null ? VALUE_STATE_LABELS.unavailable
    : formatFinancialValue({ exactValue: value, currency, availability: "Complete" }, "money");
}

function instant(value: string | null): string {
  return value && !Number.isNaN(Date.parse(value)) ? formatTimestamp(value, { precision: "second" }) : "";
}

const stateTone: Record<QuickTicketConsequenceViewModel["state"], string> = {
  ready: "border-border/70",
  loading: "border-border/70",
  unavailable: "border-border/70",
  blocked: "border-danger/40",
  expired: "border-warning/40",
  failed: "border-danger/40"
};

export function QuickTicketConsequencePanel({
  consequence,
  onRerun
}: {
  consequence: QuickTicketConsequenceViewModel;
  onRerun?: () => void;
}) {
  const fields: DetailField[] = [
    { label: "Fund account", value: consequence.fundAccountId ?? "Not selected", kind: consequence.fundAccountId ? "id" : "text" },
    { label: "Estimated notional", value: amount(consequence.estimatedNotional, consequence.currency), kind: "number" },
    { label: "Estimated fees", value: VALUE_STATE_LABELS.unavailable, kind: "number" },
    {
      label: "Price basis",
      value: consequence.impact?.price
        ? [consequence.impact.priceBasis, amount(consequence.impact.price, consequence.currency),
            consequence.impact.priceBasis === "Limit" ? null : instant(consequence.impact.observedAt ?? null)].filter(Boolean).join(" · ")
        : VALUE_STATE_LABELS.unavailable,
      kind: "text"
    },
    { label: "Approval", value: consequence.state === "ready" || consequence.state === "blocked" ? (consequence.requiresApproval ? "Required" : "Not required") : "", kind: "text" },
    { label: "Preview valid until", value: instant(consequence.expiresAt), kind: "text" }
  ];
  const failedChecks = consequence.checks.filter((check) => !/^pass/i.test(check.status));

  return (
    <section
      aria-label="What this order would do"
      aria-busy={consequence.state === "loading"}
      className={cn("space-y-2 rounded-md border bg-secondary/10 px-3 py-2 text-sm", stateTone[consequence.state])}
      data-testid="quick-ticket-consequence"
    >
      <p className="font-medium" role="status">{consequence.message}</p>
      <DetailFields fields={fields} label="Order preview" columns="auto" />
      {failedChecks.length > 0 ? (
        <ul className="list-disc space-y-1 pl-5 text-xs" aria-label="Checks that did not pass">
          {failedChecks.map((check) => (
            <li key={check.code}>{check.message}</li>
          ))}
        </ul>
      ) : null}
      {consequence.canRerun && onRerun ? (
        <Button type="button" size="sm" variant="outline" onClick={onRerun}>
          Run checks again
        </Button>
      ) : null}
    </section>
  );
}

export function QuickTicketReceiptPanel({ receipt }: { receipt: QuickTicketReceipt }) {
  const fields: DetailField[] = [
    { label: "Outcome", value: receipt.outcome === "accepted" ? "Accepted" : "Parked for approval", kind: "text" },
    { label: "Order", value: receipt.order, kind: "text" },
    { label: "Reason", value: receipt.rationale, kind: "text" },
    { label: "Estimated notional", value: amount(receipt.estimatedNotional, receipt.currency), kind: "number" },
    { label: "Answered", value: instant(receipt.answeredAt), kind: "text" },
    { label: "Fund account", value: receipt.fundAccountId, kind: "id" },
    { label: "Order ID", value: receipt.orderId ?? "", kind: "id" },
    { label: "Escalation ID", value: receipt.escalationId ?? "", kind: "id" },
    { label: "Client order ID", value: receipt.clientOrderId, kind: "id" },
    { label: "Preview fingerprint", value: receipt.previewFingerprint, kind: "id" }
  ];
  return (
    <section aria-label="Order receipt" className="space-y-2 rounded-md border border-border/70 bg-muted/30 px-3 py-2 text-sm" data-testid="quick-ticket-receipt">
      <h3 className="text-sm font-medium">Receipt</h3>
      <DetailFields fields={fields} label="Recorded submission" columns="auto" />
    </section>
  );
}
