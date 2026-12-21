import { brokerageAmount } from "@/lib/brokerage-household-totals";
import type { BrokerReportedAccountState } from "@/types/provider-ownership.types";

const notReported = "Not reported";

function yesNo(value: boolean | null, yes: string, no: string): string {
  return value == null ? notReported : value ? yes : no;
}

function money(value: number | null, currency: string | null): string {
  return value == null ? notReported : brokerageAmount(value, currency);
}

/** Rendered in UTC whatever offset the source stamped. */
function timestamp(value: string): string {
  const parsed = new Date(value);
  if (Number.isNaN(parsed.getTime())) return value;
  const iso = parsed.toISOString();
  return `${iso.slice(0, 10)} ${iso.slice(11, 16)} UTC`;
}

export function BrokerAccountReport({ state }: { state: BrokerReportedAccountState }) {
  return (
    <div className="rounded-md border p-2" role="group" aria-label={`Broker report for account ${state.externalAccountId}`}>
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
          <div><dt className="text-muted-foreground">Options level</dt><dd>{state.optionsTradingLevel ?? notReported}</dd></div>
          <div><dt className="text-muted-foreground">Approved options level</dt><dd>{state.optionsApprovedLevel ?? notReported}</dd></div>
          <div><dt className="text-muted-foreground">Equity</dt><dd>{money(state.equity, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">Cash</dt><dd>{money(state.cash, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">Buying power</dt><dd>{money(state.buyingPower, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">Margin debit</dt><dd>{money(state.marginDebit, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">Maintenance margin</dt><dd>{money(state.maintenanceMargin, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">Excess liquidity</dt><dd>{money(state.excessLiquidity, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">Settled cash</dt><dd>{money(state.settledCash ?? null, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">Unsettled cash</dt><dd>{money(state.unsettledCash ?? null, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">Initial margin</dt><dd>{money(state.initialMargin ?? null, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">Reg T buying power</dt><dd>{money(state.regTBuyingPower ?? null, state.currency)}</dd></div>
          <div><dt className="text-muted-foreground">SMA</dt><dd>{money(state.specialMemorandumAccount ?? null, state.currency)}</dd></div>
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
  );
}
