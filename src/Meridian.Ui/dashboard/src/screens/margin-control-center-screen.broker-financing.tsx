import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { PanelReload } from "@/components/ui/panel-reload";
import { getBrokerFinancingCapacity } from "@/lib/api/provider-ownership.api";
import { describeApiError } from "@/lib/api-errors";
import { brokerageAmount } from "@/lib/brokerage-household-totals";
import { formatCountOfTotal, formatRatioAsPercent } from "@/lib/format";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import type { BrokerFinancingAccount, BrokerFinancingCapacity, BrokerFinancingCurrency } from "@/types/provider-ownership.types";
import { useCallback, useEffect, useRef, useState } from "react";

const notReported = "Not reported";

function money(value: number | null, currency: string | null): string {
  return value == null ? notReported : brokerageAmount(value, currency);
}

/** A sum over the accounts that reported the figure, with how many did. */
function partial(value: number | null, missing: number, total: BrokerFinancingCurrency): string {
  if (value == null) return notReported;
  const amount = brokerageAmount(value, total.currency);
  return missing > 0 ? `${amount} · ${formatCountOfTotal(total.accountCount - missing, total.accountCount, "account")}` : amount;
}

function share(value: number | null): string {
  return value == null ? notReported : formatRatioAsPercent(value, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
}

const freshnessLabel: Record<BrokerFinancingAccount["freshness"], string> = {
  Current: "Current",
  Stale: "Stale",
  NotReported: "No report"
};

const basisLabel: Record<BrokerFinancingAccount["headroomBasis"], string> = {
  ExcessLiquidityFromSync: "excess liquidity from the account sync",
  EquityLessMaintenanceMargin: "equity less maintenance, calculated here",
  NotAvailable: ""
};

const totalColumns: TableWorkbenchColumn<BrokerFinancingCurrency>[] = [
  { id: "environment", label: "Environment", exportValue: total => total.environment, render: total => <>{total.environment}</> },
  { id: "currency", label: "Currency", exportValue: total => total.currency, render: total => <>{total.currency}</> },
  { id: "accounts", label: "Accounts", exportValue: total => total.accountCount, render: total => (
    <>{total.accountCount}{total.staleAccountCount > 0 ? ` · ${total.staleAccountCount} stale` : ""}</>
  ) },
  { id: "borrowed", label: "Borrowed", exportType: "decimal", exportValue: total => total.borrowed,
    render: total => <strong>{partial(total.borrowed, total.accountsWithoutBorrowed, total)}</strong> },
  { id: "equity", label: "Equity", exportType: "decimal", exportValue: total => total.equity,
    render: total => <>{partial(total.equity, total.accountsWithoutEquity, total)}</> },
  { id: "settled-cash", label: "Settled cash", exportType: "decimal", exportValue: total => total.settledCash,
    render: total => <>{partial(total.settledCash, total.accountsWithoutSettledCash, total)}</> },
  { id: "smallest-headroom", label: "Smallest headroom", exportType: "decimal", exportValue: total => total.smallestMaintenanceHeadroom,
    render: total => <>{partial(total.smallestMaintenanceHeadroom, total.accountsWithoutHeadroom, total)}</> },
  { id: "below", label: "Below maintenance", exportValue: total => total.accountsBelowMaintenance, render: total => (
    total.accountsBelowMaintenance > 0 ? <Badge variant="warning">{total.accountsBelowMaintenance}</Badge> : <>0</>
  ) }
];

const accountColumns: TableWorkbenchColumn<BrokerFinancingAccount>[] = [
  { id: "account", label: "Account", exportValue: account => `${account.providerId} ${account.externalAccountId}`,
    render: account => <>{account.providerId} · {account.externalAccountId}</> },
  { id: "environment", label: "Environment", exportValue: account => account.environment, render: account => <>{account.environment}</> },
  { id: "reported", label: "Reported", exportValue: account => account.reportedAt, render: account => (
    <>
      {account.reportedAt ? formatDateTimeLabel(account.reportedAt) : "Never"}{" "}
      <Badge variant={account.freshness === "Current" ? "outline" : "warning"}>{freshnessLabel[account.freshness]}</Badge>
    </>
  ) },
  { id: "borrowed", label: "Borrowed", exportType: "decimal", exportValue: account => account.borrowed,
    render: account => <strong>{money(account.borrowed, account.currency)}</strong> },
  { id: "borrowed-share", label: "Borrowed ÷ equity", exportType: "decimal", exportValue: account => account.borrowedShareOfEquity,
    render: account => <>{share(account.borrowedShareOfEquity)}</> },
  { id: "equity", label: "Equity", exportType: "decimal", exportValue: account => account.equity,
    render: account => <>{money(account.equity, account.currency)}</> },
  { id: "maintenance", label: "Maintenance margin", exportType: "decimal", exportValue: account => account.maintenanceMargin,
    render: account => <>{money(account.maintenanceMargin, account.currency)}</> },
  { id: "headroom", label: "Headroom", exportType: "decimal", exportValue: account => account.maintenanceHeadroom, render: account => (
    <>
      {money(account.maintenanceHeadroom, account.currency)}
      {account.maintenanceHeadroom != null ? <span className="block text-muted-foreground">{basisLabel[account.headroomBasis]}</span> : null}
    </>
  ) },
  { id: "headroom-share", label: "Headroom ÷ equity", exportType: "decimal", exportValue: account => account.headroomShareOfEquity,
    render: account => <>{share(account.headroomShareOfEquity)}</> },
  { id: "initial", label: "Initial margin", exportType: "decimal", exportValue: account => account.initialMargin,
    render: account => <>{money(account.initialMargin, account.currency)}</> },
  { id: "cash", label: "Cash", exportType: "decimal", exportValue: account => account.cash,
    render: account => <>{money(account.cash, account.currency)}</> },
  { id: "settled", label: "Settled cash", exportType: "decimal", exportValue: account => account.settledCash,
    render: account => <>{money(account.settledCash, account.currency)}</> },
  { id: "buying-power", label: "Buying power (not cash)", exportType: "decimal", exportValue: account => account.buyingPower,
    render: account => <>{money(account.buyingPower, account.currency)}</> },
  { id: "notes", label: "Notes", exportValue: account => account.notes.join(" "), render: account => (
    account.notes.length > 0
      ? <ul className="grid gap-1">{account.notes.map(note => <li key={note}>{note}</li>)}</ul>
      : <></>
  ) }
];

export interface BrokerFinancingPanelProps {
  api?: { load?: typeof getBrokerFinancingCapacity };
}

/**
 * What each linked broker last reported as borrowed, beside the margin room it reported, across
 * every account the operator may see. Each figure is the broker's own at its own time: nothing is
 * converted, paper and live are never added together, and an unreported figure is never zero.
 * Buying power is shown as capacity and enters no total. Nothing here places or blocks an order.
 */
export function BrokerFinancingPanel({ api = {} }: BrokerFinancingPanelProps) {
  const read = api.load ?? getBrokerFinancingCapacity;
  const [data, setData] = useState<BrokerFinancingCapacity | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const pendingRead = useRef<AbortController | null>(null);

  const load = useCallback(async () => {
    pendingRead.current?.abort();
    const controller = new AbortController();
    pendingRead.current = controller;
    setLoading(true);
    setError(null);
    try {
      const response = await read({ signal: controller.signal });
      if (!controller.signal.aborted && pendingRead.current === controller) setData(response);
    } catch (reason) {
      if (!controller.signal.aborted && pendingRead.current === controller)
        setError(describeApiError(reason, "Broker borrowing and margin room were not returned.").summary);
    } finally {
      if (!controller.signal.aborted && pendingRead.current === controller) setLoading(false);
    }
  }, [read]);

  useEffect(() => {
    void load();
    return () => pendingRead.current?.abort();
  }, [load]);

  return (
    <Card role="region" aria-label="Broker borrowing and margin room">
      <CardHeader className="border-b border-border p-4">
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>Borrowing and margin room by broker account</CardTitle>
            <CardDescription>
              What each linked broker last reported as borrowed, beside its reported equity and maintenance requirement.
              Amounts stay in the broker’s currency. Paper and live accounts are totalled separately. Buying power is
              capacity, not cash and not a debt.
            </CardDescription>
          </div>
          <PanelReload reload={() => load()} failed={error !== null} busy={loading} what="broker borrowing" />
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-4 p-4">
        {loading && !data ? <p role="status" className="text-sm">Loading broker reports…</p> : null}
        {error ? (
          <div className="rounded-[2px] border border-destructive/40 bg-destructive/5 p-3 text-xs text-destructive" role="alert">
            {error}
            {data ? " The last loaded figures remain visible; the refresh failed." : ""}
          </div>
        ) : null}
        {data ? (
          <>
            <p className="text-xs text-muted-foreground">
              Read from retained account syncs at {formatDateTimeLabel(data.generatedAt)}. A report older than{" "}
              {data.staleAfterMinutes} minutes, or dated in the future, is marked stale; sync the account for present figures.
            </p>
            {data.notes.length > 0 ? (
              <ul className="grid gap-1 rounded-[2px] border border-amber-300/70 bg-amber-50 p-3 text-xs leading-5 text-amber-950" aria-label="What to know about these figures">
                {data.notes.map(note => <li key={note}>{note}</li>)}
              </ul>
            ) : null}
            <div className="overflow-x-auto">
              <TableWorkbench<BrokerFinancingCurrency>
                workbenchId="broker-financing-currency-totals"
                sourceKey={JSON.stringify(data.currencies)}
                rows={data.currencies}
                columns={totalColumns}
                getRowId={total => `${total.environment}:${total.currency}`}
                getSearchText={total => `${total.environment} ${total.currency}`}
                completePopulation
                sourceDescription="Broker-reported borrowing across linked accounts, one row per environment and currency. Accounts with no report are in no row."
                ariaLabel="Broker borrowing by environment and currency"
                emptyText="No linked broker account has a retained report with a currency."
              />
            </div>
            <div className="overflow-x-auto">
              <TableWorkbench<BrokerFinancingAccount>
                workbenchId="broker-financing-accounts"
                sourceKey={JSON.stringify(data.accounts)}
                rows={data.accounts}
                columns={accountColumns}
                getRowId={account => account.fundAccountId}
                getSearchText={account => `${account.providerId} ${account.externalAccountId} ${account.environment} ${account.currency ?? ""}`}
                completePopulation
                sourceDescription="Each linked broker account's last reported borrowing and margin room."
                ariaLabel="Broker borrowing and margin room by account"
                emptyText="No broker account is linked, or none is within your access."
              />
            </div>
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}
