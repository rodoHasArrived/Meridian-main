import { useEffect, useState } from "react";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { getBrokerReportedAccountStates } from "@/lib/api/provider-ownership.api";
import { formatCurrencyWithCode } from "@/lib/format";
import type { BrokerReportedAccountState } from "@/types/provider-ownership.types";

export interface BrokerReportedAccountsProps {
  displayName: string;
  connectionId: string;
  providerFamilyId: string;
  externalAccountId: string | null;
  api?: { load?: typeof getBrokerReportedAccountStates };
}

const notReported = "Not reported";

function yesNo(value: boolean | null, yes: string, no: string): string {
  return value === null ? notReported : value ? yes : no;
}

function money(value: number | null, currency: string | null): string {
  return value === null ? notReported : formatCurrencyWithCode(value, currency);
}

/** Rendered in UTC whatever offset the source stamped. */
function timestamp(value: string): string {
  const parsed = new Date(value);
  if (Number.isNaN(parsed.getTime())) return value;
  const iso = parsed.toISOString();
  return `${iso.slice(0, 10)} ${iso.slice(11, 16)} UTC`;
}

/** A link made before connections were recorded names no connection; it is matched by broker and account. */
export function belongsToConnection(state: BrokerReportedAccountState, props: Pick<BrokerReportedAccountsProps, "connectionId" | "providerFamilyId" | "externalAccountId">): boolean {
  if (state.connectionId) return state.connectionId.toLowerCase() === props.connectionId.toLowerCase();
  return Boolean(props.externalAccountId)
    && state.providerId.toLowerCase() === props.providerFamilyId.toLowerCase()
    && state.externalAccountId.toLowerCase() === props.externalAccountId!.toLowerCase();
}

/**
 * What the broker itself last said about the accounts linked through this connection. This is the
 * broker's statement, shown beside Meridian's configuration and never merged with it.
 */
export function BrokerReportedAccounts({ displayName, connectionId, providerFamilyId, externalAccountId, api = {} }: BrokerReportedAccountsProps) {
  const load = api.load ?? getBrokerReportedAccountStates;
  const [states, setStates] = useState<BrokerReportedAccountState[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    setStates(null);
    setError(null);
    const controller = new AbortController();
    load({ signal: controller.signal })
      .then(all => {
        if (controller.signal.aborted) return;
        setStates(all.filter(state => belongsToConnection(state, { connectionId, providerFamilyId, externalAccountId })));
      })
      .catch((reason: unknown) => {
        if (controller.signal.aborted) return;
        setError(describeApiError(reason, "The broker's account reports were not returned.").summary);
      });
    return () => controller.abort();
  }, [connectionId, providerFamilyId, externalAccountId, load]);

  return (
    <section className="grid gap-2" aria-label={`${displayName} broker-reported account state`}>
      <h4 className="font-medium">What the broker reports for linked accounts</h4>
      <p className="text-muted-foreground">
        The broker's own statement from the last sync. "Not reported" means the broker did not say; it does not mean no or zero.
      </p>
      {error ? <StatusBanner tone="warning" role="status" title="Broker reports unavailable" detail={error} /> : null}
      {!error && states === null ? <p role="status" className="text-muted-foreground">Loading broker reports…</p> : null}
      {states !== null && states.length === 0
        ? <p className="text-muted-foreground">No broker report is available to you for an account linked through this connection. The account may not have synced, or may be outside your access.</p>
        : null}
      {states?.map(state => (
        <div key={state.fundAccountId} className="rounded-md border p-2" role="group" aria-label={`Broker report for account ${state.externalAccountId}`}>
          <p className="font-medium">
            Account {state.externalAccountId}
            <span className="font-normal text-muted-foreground">
              {state.reportedAt ? ` · reported ${timestamp(state.reportedAt)}` : ` · no account report retained (last sync attempt ${timestamp(state.syncedAt)})`}
            </span>
          </p>
          {state.reportedAt ? (
            <dl className="mt-2 grid grid-cols-2 gap-2 md:grid-cols-4">
              <div><dt className="text-muted-foreground">Status</dt><dd>{state.status ?? notReported}</dd></div>
              <div><dt className="text-muted-foreground">Margin type</dt><dd>{state.marginRegime ?? notReported}</dd></div>
              <div><dt className="text-muted-foreground">Trading</dt><dd>{yesNo(state.tradingBlocked, "Blocked", "Not blocked")}</dd></div>
              <div><dt className="text-muted-foreground">Account</dt><dd>{yesNo(state.accountBlocked, "Blocked", "Not blocked")}</dd></div>
              <div><dt className="text-muted-foreground">Transfers</dt><dd>{yesNo(state.transfersBlocked, "Blocked", "Not blocked")}</dd></div>
              <div><dt className="text-muted-foreground">Short selling</dt><dd>{yesNo(state.shortingEnabled, "Enabled", "Not enabled")}</dd></div>
              <div><dt className="text-muted-foreground">Options level</dt><dd>{state.optionsTradingLevel ?? state.optionsApprovedLevel ?? notReported}</dd></div>
              <div><dt className="text-muted-foreground">Cash</dt><dd>{money(state.cash, state.currency)}</dd></div>
              <div><dt className="text-muted-foreground">Buying power</dt><dd>{money(state.buyingPower, state.currency)}</dd></div>
              <div><dt className="text-muted-foreground">Margin debit</dt><dd>{money(state.marginDebit, state.currency)}</dd></div>
              <div><dt className="text-muted-foreground">Maintenance margin</dt><dd>{money(state.maintenanceMargin, state.currency)}</dd></div>
              <div><dt className="text-muted-foreground">Excess liquidity</dt><dd>{money(state.excessLiquidity, state.currency)}</dd></div>
            </dl>
          ) : null}
          {state.reportedAt && !state.isComplete ? (
            <p className="mt-2">The broker did not certify this read as complete.</p>
          ) : null}
          {state.restrictions.length > 0
            ? <p className="mt-2">Restrictions reported: {state.restrictions.join(", ")}</p>
            : null}
          {state.completenessIssues.length > 0 ? (
            <ul className="mt-2 grid gap-1 text-muted-foreground" aria-label={`Gaps in the report for account ${state.externalAccountId}`}>
              {state.completenessIssues.map(issue => <li key={issue}>{issue}</li>)}
            </ul>
          ) : null}
        </div>
      ))}
    </section>
  );
}
