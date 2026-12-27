import { useEffect, useMemo, useState } from "react";
import { typeLabels } from "./trading-screen.order-rules";
import { describeApiError } from "@/lib/api-errors";
import { getExecutionOrderTerms, type ExecutionOrderTerms, type SessionIntent } from "@/lib/api/execution-workflows.api";

const ORDER_TYPE_LABELS: Record<string, string> = {
  ...typeLabels, MarketOnOpen: "Market on open",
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

/**
 * Terms of the draft order the declaration does not include. Advisory only: the server check on
 * the same declaration decides, and an empty declaration is not treated as a refusal.
 */
export function draftTermsNotAccepted(terms: ExecutionOrderTerms, orderType: string, sessionIntent: SessionIntent): string[] {
  const issues: string[] = [];
  const type = orderType;
  if (terms.orderTypes.length > 0 && !terms.orderTypes.includes(type))
    issues.push(`${terms.brokerName} does not accept ${(ORDER_TYPE_LABELS[type] ?? type).toLowerCase()} orders.`);
  if (sessionIntent === "ExtendedHours" && terms.supportsExtendedHours === false)
    issues.push(`${terms.brokerName} does not accept extended-hours orders through this connection.`);
  return issues;
}

interface TermsResult {
  terms: ExecutionOrderTerms | null;
  error: string | null;
}

/** One declaration supplies the selector, the submission gate and the displayed terms. */
export function useBrokerOrderTerms(load: typeof getExecutionOrderTerms | undefined, scope: string) {
  const key = useMemo(() => ({ load, scope }), [load, scope]);
  const [result, setResult] = useState<(TermsResult & { key: typeof key }) | null>(null);
  useEffect(() => {
    if (!key.load) return;
    const controller = new AbortController();
    key.load({ signal: controller.signal })
      .then(terms => {
        if (controller.signal.aborted) return;
        if (!terms?.gatewayId || !terms.brokerName || !terms.mode
          || ![terms.orderTypes, terms.timeInForce, terms.termsEnforcedAtAdmission].every(
            values => Array.isArray(values) && values.every(value => typeof value === "string")
          )) throw new Error("The broker returned incomplete order terms.");
        setResult({ key, terms, error: null });
      })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted) setResult({ key, terms: null,
          error: describeApiError(reason, "The broker's accepted order terms were not returned.").summary });
      });
    return () => controller.abort();
  }, [key]);
  return result?.key === key ? result : { terms: null, error: null };
}

export function BrokerOrderTermsPanel({ orderType, sessionIntent, api = {}, declaration }: {
  orderType: string; sessionIntent: SessionIntent; api?: { load?: typeof getExecutionOrderTerms };
  declaration?: TermsResult;
}) {
  const standalone = useBrokerOrderTerms(declaration ? undefined : api.load ?? getExecutionOrderTerms, "panel");
  const { terms, error } = declaration ?? standalone;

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
          <dt>Overnight (9 PM–4 AM ET)</dt><dd>{declared(terms.supportsOvernightTrading ?? null, "Accepted", "Not accepted")}</dd>
          <dt>Late session on early-close days (1–5 PM ET)</dt><dd>{declared(terms.supportsEarlyCloseLateSession ?? null, "Accepted", "Not accepted")}</dd>
          <dt>Fractional shares</dt><dd>{declared(terms.supportsFractionalShares, "Accepted", "Not accepted")}</dd>
          <dt>Short sales</dt><dd>{declared(terms.supportsShortSelling, "Accepted", "Not accepted")}</dd>
          <dt>Amending a working order</dt><dd>{terms.supportsOrderModification ? "Accepted" : "Cancel and resubmit"}</dd>
        </dl>
        {issues.length > 0 ? <ul role="alert" className="space-y-1 text-warning">{issues.map(issue => <li key={issue}>{issue}</li>)}</ul> : null}
      </> : null}
    </section>
  );
}
