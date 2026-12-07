import { useEffect, useState } from "react";
import { describeApiError } from "@/lib/api-errors";
import { getExecutionOrderTerms, type ExecutionOrderTerms, type SessionIntent } from "@/lib/api/execution-workflows.api";

const ORDER_TYPE_LABELS: Record<string, string> = {
  Market: "Market", Limit: "Limit", StopMarket: "Stop", StopLimit: "Stop limit", MarketOnOpen: "Market on open",
  MarketOnClose: "Market on close", LimitOnOpen: "Limit on open", LimitOnClose: "Limit on close", TrailingStop: "Trailing stop"
};
const TIME_IN_FORCE_LABELS: Record<string, string> = {
  Day: "Day", GoodTilCancelled: "Good til cancelled", ImmediateOrCancel: "Immediate or cancel", FillOrKill: "Fill or kill"
};

function list(values: string[], labels: Record<string, string>): string {
  return values.length === 0 ? "None declared" : values.map(value => labels[value] ?? value).join(", ");
}

function declared(value: boolean | null, yes: string, no: string): string {
  return value === null ? "Not declared" : value ? yes : no;
}

/** The ticket calls a stop order "Stop"; the gateway declares it as StopMarket. */
export function ticketOrderTypeName(ticketType: string): string {
  return ticketType === "Stop" ? "StopMarket" : ticketType;
}

/**
 * Terms of the draft order the declaration does not include. Advisory only: the server check on
 * the same declaration decides, and an empty declaration is not treated as a refusal.
 */
export function draftTermsNotAccepted(terms: ExecutionOrderTerms, orderType: string, sessionIntent: SessionIntent): string[] {
  const issues: string[] = [];
  const type = ticketOrderTypeName(orderType);
  if (terms.orderTypes.length > 0 && !terms.orderTypes.includes(type))
    issues.push(`${terms.brokerName} does not accept ${(ORDER_TYPE_LABELS[type] ?? type).toLowerCase()} orders.`);
  if (sessionIntent === "ExtendedHours" && terms.supportsExtendedHours === false)
    issues.push(`${terms.brokerName} does not accept extended-hours orders through this connection.`);
  return issues;
}

/**
 * What the gateway orders are routed through declares it accepts, shown before the order is
 * checked. It is the adapter's statement, not the account's permissions and not authority to trade.
 */
export function BrokerOrderTermsPanel({ orderType, sessionIntent, api = {} }: {
  orderType: string; sessionIntent: SessionIntent; api?: { load?: typeof getExecutionOrderTerms };
}) {
  const load = api.load ?? getExecutionOrderTerms;
  const [terms, setTerms] = useState<ExecutionOrderTerms | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    load({ signal: controller.signal })
      .then(result => { if (!controller.signal.aborted) setTerms(result); })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted) setError(describeApiError(reason, "The broker's accepted order terms were not returned.").summary);
      });
    return () => controller.abort();
  }, [load]);

  const issues = terms ? draftTermsNotAccepted(terms, orderType, sessionIntent) : [];
  return (
    <section className="rounded-lg border border-border p-3 text-xs" aria-label="Order terms the broker connection accepts" aria-busy={!terms && !error}>
      <h4 className="font-semibold">What this connection accepts</h4>
      {error ? <p role="status" className="mt-2">{error} The server checks still apply.</p> : null}
      {!terms && !error ? <p role="status" className="mt-2">Loading accepted order terms…</p> : null}
      {terms ? <>
        <p className="mt-1 text-muted-foreground">
          {terms.brokerName} ({terms.mode}). {terms.termsEnforcedAtAdmission.length > 0
            ? "Declared by the broker adapter. An order outside the order type, time in force, extended-hours or fractional-share terms is refused before it is sent. Short sales are shown as declared and left to the account's permissions and the broker."
            : "Declared by the gateway. Session, fractional and short-sale terms are not declared for it."}
          {" "}This is not the account's permissions.
        </p>
        <dl className="my-2 grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
          <dt>Order types</dt><dd>{list(terms.orderTypes, ORDER_TYPE_LABELS)}</dd>
          <dt>Time in force</dt><dd>{list(terms.timeInForce, TIME_IN_FORCE_LABELS)}</dd>
          <dt>Extended hours</dt><dd>{declared(terms.supportsExtendedHours, "Accepted", "Not accepted")}</dd>
          <dt>Fractional shares</dt><dd>{declared(terms.supportsFractionalShares, "Accepted", "Not accepted")}</dd>
          <dt>Short sales</dt><dd>{declared(terms.supportsShortSelling, "Accepted", "Not accepted")}</dd>
          <dt>Amending a working order</dt><dd>{terms.supportsOrderModification ? "Accepted" : "Cancel and resubmit"}</dd>
        </dl>
        {issues.length > 0 ? <ul role="alert" className="space-y-1 text-warning">{issues.map(issue => <li key={issue}>{issue}</li>)}</ul> : null}
      </> : null}
    </section>
  );
}
