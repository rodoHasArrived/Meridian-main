import { useEffect, useState } from "react";
import { StatusBanner } from "@/components/ui/status-banner";
import { describeApiError } from "@/lib/api-errors";
import { getBrokerReportedAccountStates } from "@/lib/api/provider-ownership.api";
import { BrokerAccountReport } from "@/components/meridian/broker-account-report";
import type { BrokerReportedAccountState } from "@/types/provider-ownership.types";

export interface BrokerReportedAccountsProps {
  displayName: string;
  connectionId: string;
  providerFamilyId: string;
  externalAccountId: string | null;
  api?: { load?: typeof getBrokerReportedAccountStates };
}

/** A link made before connections were recorded names no connection; it is matched by broker and account. */
export function belongsToConnection(state: BrokerReportedAccountState, props: Pick<BrokerReportedAccountsProps, "connectionId" | "providerFamilyId" | "externalAccountId">): boolean {
  if (state.connectionId) return state.connectionId.toLowerCase() === props.connectionId.toLowerCase();
  return Boolean(props.externalAccountId)
    && state.providerId.toLowerCase() === props.providerFamilyId.toLowerCase()
    && state.externalAccountId === props.externalAccountId;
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
        Each report shows the broker’s observation time. “Not reported” means the broker left the field blank.
      </p>
      {error ? <StatusBanner tone="warning" role="status" title="Broker reports unavailable" detail={error} /> : null}
      {!error && states === null ? <p role="status" className="text-muted-foreground">Loading broker reports…</p> : null}
      {states !== null && states.length === 0
        ? <p className="text-muted-foreground">No broker report is available to you for an account linked through this connection. The account may not have synced, or may be outside your access.</p>
        : null}
      {states?.map(state => <BrokerAccountReport key={state.fundAccountId} state={state} />)}
    </section>
  );
}
