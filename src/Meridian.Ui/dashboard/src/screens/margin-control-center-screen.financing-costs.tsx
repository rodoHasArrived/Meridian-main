import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { PanelReload } from "@/components/ui/panel-reload";
import { isApiError } from "@/lib/api-errors";
import { FinancingEvidenceSheet, type FinancingSelection } from "./margin-control-center-screen.financing-evidence";
import { getFinancingCosts } from "@/lib/api";
import { parseExactDecimal } from "@/lib/exact-decimal";
import { formatMoney, formatNumber, VALUE_STATE_LABELS } from "@/lib/format";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import type { FinancingBorrowFeeCheck, FinancingBorrowPosition, FinancingCostAccount, FinancingCostCenter, FinancingCostCurrency } from "@/types";
import { useCallback, useEffect, useRef, useState } from "react";

/** One account in one currency, or an account with no financing events at all (`row` is null). */
interface FinancingRow {
  account: FinancingCostAccount;
  row: FinancingCostCurrency | null;
}

/** The workbench displays and exports the same unit-safe value, preferring exact server decimals. */
function eventAmountColumn(id: string, label: string, field:
  "chargedNet" | "accruedNotCharged" | "unclassifiedBasis" | "marginInterest" | "borrowFees" | "creditInterest" | "borrowRebates"
): TableWorkbenchColumn<FinancingRow> {
  function value({ row }: FinancingRow) {
    if (!row?.currency) return null;
    if (row.evidence && (field === "chargedNet" || field === "accruedNotCharged" || field === "unclassifiedBasis")) {
      return row.evidence[field] ?? null;
    }
    return row[field] ?? null;
  }
  return {
    id, label, exportType: "decimal", exportValue: value,
    render: item => {
      const text = item.row && !item.row.currency ? "Unit unknown" : money(value(item), item.row?.currency);
      return field === "chargedNet" ? <strong>{text}</strong> : <>{text}</>;
    }
  };
}

interface BorrowRow {
  account: FinancingCostAccount;
  position: FinancingBorrowPosition;
  /** Position of the row within its account; an account can hold two borrow rows for one symbol. */
  index: number;
}

/**
 * Provider-reported financing charges (margin interest, borrow fees, credit interest, rebates)
 * for every retained brokerage account, side by side. Amounts stay in the currency the provider
 * reported and keep the provider's sign; nothing is converted, netted across currencies or
 * turned into a rate.
 */
export function FinancingCostPanel() {
  const [selection, setSelection] = useState<FinancingSelection | null>(null);
  const [data, setData] = useState<FinancingCostCenter | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [applied, setApplied] = useState<{ from: string; to: string }>({ from: "", to: "" });
  const pendingRead = useRef<AbortController | null>(null);

  const load = useCallback(async (range: { from: string; to: string }) => {
    pendingRead.current?.abort();
    const controller = new AbortController();
    pendingRead.current = controller;
    setSelection(null);
    setLoading(true);
    setError(null);
    try {
      const response = await getFinancingCosts(
        { from: range.from || undefined, to: range.to || undefined, includeEvents: true },
        { signal: controller.signal });
      if (!controller.signal.aborted && pendingRead.current === controller) {
        setSelection(null);
        setData(response);
      }
    } catch (reason) {
      if (!controller.signal.aborted && pendingRead.current === controller) {
        if (isApiError(reason) && (reason.status === 401 || reason.status === 403)) {
          setSelection(null);
          setData(null);
        }
        setError(reason instanceof Error ? reason.message : "Financing costs could not be loaded.");
      }
    } finally {
      if (!controller.signal.aborted && pendingRead.current === controller) setLoading(false);
    }
  }, []);

  useEffect(() => {
    void load(applied);
    return () => pendingRead.current?.abort();
  }, [load, applied]);

  const reversed = from !== "" && to !== "" && from > to;
  // The range label below describes the figures on screen, so it reads the range the loaded
  // response reports. After a failed refresh the old figures keep their own dates.
  const rows = (data?.accounts ?? []).flatMap<FinancingRow>((account) =>
    account.currencies.length === 0
      ? [{ account, row: null }]
      : account.currencies.map((row) => ({ account, row })));
  // An unstated unit is a grouping for investigation, never a common currency for a sum.
  const totals = (data?.currencyTotals ?? []).filter(total => total.currency);
  const borrowRows: BorrowRow[] = (data?.accounts ?? []).flatMap((account) =>
    account.borrowPositions.map((position, index) => ({ account, position, index })));
  const feeChecks = (data?.accounts ?? []).flatMap((account) =>
    (account.borrowFeeChecks ?? []).map((check) => ({ account, check })));
  const notes = (data?.accounts ?? []).flatMap((account) =>
    account.notes.map((note) => ({ key: `${account.providerId}:${account.accountId}:${note}`, label: `${account.providerId} · ${account.accountId}`, note })));

  return (
    <Card aria-label="Financing costs">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>Financing costs by account</CardTitle>
            <CardDescription>
              Margin interest, borrow fees, credit interest and rebates across all authorized accounts. Negative charges mean cash out. Dates use UTC. Inspect events for exact amounts and statement sources.
            </CardDescription>
          </div>
          <PanelReload reload={() => load(applied)} failed={error !== null} busy={loading} what="financing costs" />
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-4 p-4">
        <form
          className="flex flex-wrap items-end gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            if (!reversed) setApplied({ from, to });
          }}
        >
          <label className="text-xs font-medium">
            From
            <Input type="date" className="mt-1" value={from} onChange={(event) => setFrom(event.target.value)} />
          </label>
          <label className="text-xs font-medium">
            To
            <Input type="date" className="mt-1" value={to} onChange={(event) => setTo(event.target.value)} />
          </label>
          <Button type="submit" size="sm" disabled={reversed} disabledReason="The start date is after the end date.">Apply dates</Button>
          {data ? (
            <p className="text-xs text-muted-foreground">
              {data.fromDate || data.toDate
                ? `Showing events from ${data.fromDate ?? "the earliest retained"} to ${data.toDate ?? "the latest retained"}.`
                : "Showing every retained event."}
            </p>
          ) : null}
        </form>

        {loading && <p role="status" className="text-sm">Loading financing statements…</p>}
        {error ? (
          <div className="rounded-[2px] border border-destructive/40 bg-destructive/5 p-3 text-xs text-destructive" role="alert">
            {error}
            {data ? " The last loaded figures remain visible; the refresh failed." : ""}
          </div>
        ) : null}

        {data ? (
          <>
            <div className="rounded-[2px] border border-amber-300/70 bg-amber-50 p-3 text-xs leading-5 text-amber-950">
              {data.authorityNote} <span className="font-medium">Next:</span> {data.nextAction}
            </div>
            <div className="flex flex-wrap gap-2 text-xs text-muted-foreground">
              <span>Accounts: <strong className="text-foreground">{data.accountCount}</strong></span>
              <span>Statements read: <strong className="text-foreground">{data.evidenceFileCount}</strong></span>
              <span>Repeated events counted once: <strong className="text-foreground">{data.duplicateEventsSuppressed}</strong></span>
              {data.unattributedEventCount > 0 ? (
                <Badge variant="warning">{data.unattributedEventCount} events not tied to an account</Badge>
              ) : null}
            </div>

            {rows.some(item => item.row && !item.row.currency) && (
              <p role="status" className="text-sm">Some events lack a currency. Their amounts are excluded from summary and account sums. Inspect them individually.</p>
            )}
            <div className="overflow-x-auto">
              <TableWorkbench<(typeof data.currencyTotals)[number]>
                workbenchId="financing-cost-currency-totals"
                sourceKey={JSON.stringify(totals)}
                rows={totals}
                columns={[
                  { id: "currency", label: "Currency", exportValue: total => total.currency, render: total => <>{total.currency ?? "Not stated"}</> },
                  { id: "accounts", label: "Accounts", exportValue: total => total.accountCount, render: total => <>{total.accountCount}</> },
                  { id: "margin-interest", label: "Margin interest", exportValue: total => total.marginInterest, render: total => <>{money(total.marginInterest, total.currency)}</> },
                  { id: "borrow-fees", label: "Borrow fees", exportValue: total => total.borrowFees, render: total => <>{money(total.borrowFees, total.currency)}</> },
                  { id: "credit-interest", label: "Credit interest", exportValue: total => total.creditInterest, render: total => <>{money(total.creditInterest, total.currency)}</> },
                  { id: "rebates", label: "Borrow rebates", exportValue: total => total.borrowRebates, render: total => <>{money(total.borrowRebates, total.currency)}</> },
                  { id: "charged-net", label: "Charged net", exportValue: total => total.chargedNet, render: total => <strong>{money(total.chargedNet, total.currency)}</strong> }
                ]}
                getRowId={total => total.currency ?? "not-stated"}
                getSearchText={total => total.currency ?? ""}
                completePopulation
                sourceDescription="Charged financing across authorized accounts, one row per stated currency. Unknown units are excluded."
                ariaLabel="Charged financing by currency"
                emptyText="No charged events with a stated currency are retained for these dates."
              />
            </div>

            <div className="overflow-x-auto">
              <TableWorkbench<FinancingRow>
                workbenchId="financing-cost-accounts"
                sourceKey={JSON.stringify(rows.map(item => [item.account.providerId, item.account.accountId, item.row?.currency ?? ""]))}
                rows={rows}
                columns={[
                  { id: "provider", label: "Provider", exportValue: item => item.account.providerId, render: item => <>{item.account.providerId}</> },
                  { id: "account", label: "Account", exportValue: item => item.account.accountId, render: item => <>{item.account.accountId}</> },
                  { id: "currency", label: "Event currency", exportValue: item => item.row?.currency ?? null, render: item => <>{item.row ? item.row.currency ?? "Not stated" : "No financing events"}</> },
                  eventAmountColumn("charged-net", "Charged net", "chargedNet"),
                  { id: "inspect", label: "Statement detail", render: ({ account, row }) => row?.evidence
                    ? <Button type="button" size="sm" variant="outline" disabled={loading} disabledReason="Refreshing statement evidence."
                        aria-label={`Inspect events for ${account.providerId} ${account.accountId} ${row.currency ?? "currency not stated"}`}
                        onClick={() => setSelection({ account, row })}>Inspect events</Button>
                    : row ? "Detail unavailable" : "No events" },
                  { id: "margin-loan", label: "Margin loan (latest)", exportValue: item => item.account.reportedMarginLoan, render: item => <>{money(item.account.reportedMarginLoan, item.account.principalCurrency, "Not reported")}</> },
                  { id: "margin-loan-currency", label: "Loan currency", exportValue: item => item.account.reportedMarginLoan == null ? null : item.account.principalCurrency, render: item => <>{item.account.reportedMarginLoan == null ? VALUE_STATE_LABELS.unavailable : item.account.principalCurrency ?? "Not stated"}</> },
                  eventAmountColumn("margin-interest", "Margin interest", "marginInterest"),
                  eventAmountColumn("borrow-fees", "Borrow fees", "borrowFees"),
                  eventAmountColumn("credit-interest", "Credit interest", "creditInterest"),
                  eventAmountColumn("rebates", "Borrow rebates", "borrowRebates"),
                  eventAmountColumn("accrued", "Accrued, not charged", "accruedNotCharged"),
                  eventAmountColumn("unclassified", "Basis not stated", "unclassifiedBasis"),
                  { id: "events", label: "Event dates", exportValue: item => item.row ? `${item.row.firstEventDate ?? ""}..${item.row.lastEventDate ?? ""}` : null, render: item => <>{item.row?.firstEventDate ? `${item.row.firstEventDate} to ${item.row.lastEventDate}` : VALUE_STATE_LABELS.unavailable}</> },
                  { id: "activity", label: "Activity complete", exportValue: item => item.account.activityComplete, render: item => <>{item.account.activityComplete == null ? "Not reported" : item.account.activityComplete ? "Yes" : "No"}</> },
                  { id: "principal-as-of", label: "Loan as of", defaultHidden: true, exportValue: item => item.account.principalAsOf, render: item => <>{item.account.principalAsOf ? formatDateTimeLabel(item.account.principalAsOf) : VALUE_STATE_LABELS.unavailable}</> },
                  { id: "evidence", label: "Evidence", defaultHidden: true, exportValue: item => item.account.evidencePaths.join("; "), render: item => <>{item.account.evidencePaths.join("; ")}</> }
                ]}
                getRowId={item => JSON.stringify([item.account.providerId, item.account.accountId, item.row?.currency])}
                getSearchText={item => `${item.account.providerId} ${item.account.accountId} ${item.row?.currency ?? ""}`}
                completePopulation
                sourceDescription="Retained statement activity per account and currency. Unknown-unit sums are withheld. The margin loan is the latest reported balance in the account currency, not an average for the period."
                ariaLabel="Financing costs by account and currency"
                emptyText="No connector account snapshots are retained yet."
              />
            </div>

            {notes.length > 0 ? (
              <ul className="flex flex-col gap-1 text-xs text-muted-foreground" aria-label="Financing cost notes">
                {notes.map((item) => (
                  <li key={item.key}><span className="font-medium text-foreground">{item.label}:</span> {item.note}</li>
                ))}
              </ul>
            ) : null}

            {borrowRows.length > 0 ? (
              <div className="overflow-x-auto" data-position-source="retained-statement">
                <p className="mb-2 text-xs text-muted-foreground">
                  Source: each account&apos;s most recently retained broker statement.
                </p>
                <TableWorkbench<BorrowRow>
                  workbenchId="financing-cost-borrow-positions"
                  sourceKey={JSON.stringify(borrowRows.map(item => [item.account.providerId, item.account.accountId, item.position.symbol]))}
                  rows={borrowRows}
                  columns={[
                    { id: "provider", label: "Provider", exportValue: item => item.account.providerId, render: item => <>{item.account.providerId}</> },
                    { id: "account", label: "Account", exportValue: item => item.account.accountId, render: item => <>{item.account.accountId}</> },
                    { id: "symbol", label: "Symbol", exportValue: item => item.position.symbol, render: item => <>{item.position.symbol}</> },
                    { id: "quantity", label: "Quantity", exportValue: item => item.position.quantity, render: item => <>{formatNumber(item.position.quantity, { maximumFractionDigits: 4 })}</> },
                    { id: "status", label: "Borrow status", exportValue: item => item.position.status, render: item => <>{item.position.status}</> },
                    { id: "currency", label: "Currency", exportValue: item => item.position.currency, render: item => <>{item.position.currency ?? "Not stated"}</> },
                    { id: "rate", label: "Provider rate", exportValue: item => item.position.borrowRate, render: item => <>{item.position.borrowRate == null ? "Not reported" : `${formatNumber(item.position.borrowRate, { maximumFractionDigits: 4 })}%`}</> },
                    { id: "daily-cost", label: "Daily cost", exportValue: item => item.position.dailyCost, render: item => <>{money(item.position.dailyCost, item.position.currency, "Not reported")}</> },
                    { id: "collateral", label: "Collateral", exportValue: item => item.position.collateral, render: item => <>{money(item.position.collateral, item.position.currency, "Not reported")}</> },
                    { id: "recall", label: "Recall date", exportValue: item => item.position.recallDate, render: item => <>{item.position.recallDate ?? "None reported"}</> }
                  ]}
                  getRowId={item => `${item.account.providerId}:${item.account.accountId}:${item.position.symbol}:${item.index}`}
                  getSearchText={item => `${item.account.providerId} ${item.account.accountId} ${item.position.symbol}`}
                  completePopulation
                  sourceDescription="Borrow positions from each account's most recently retained statement; rate and daily cost are the provider's own figures."
                  ariaLabel="Borrow positions and provider-reported borrow cost"
                  emptyText="No borrow positions are retained."
                />
              </div>
            ) : null}
            {feeChecks.length > 0 ? <BorrowFeeCheckTable rows={feeChecks} inspect={setSelection} loading={loading} /> : null}
            {selection && <FinancingEvidenceSheet selection={selection} center={data} stale={error !== null} close={() => setSelection(null)} />}
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}

const FEE_CHECK_LABELS: Record<string, string> = {
  Matched: "Matched",
  Differs: "Differs",
  NoFeeCharged: "No fee charged",
  FeeWithoutBorrow: "Fee without borrow",
  CostNotReported: "Cost not reported",
  DatesTooFarApart: "Dates too far apart"
};

/** The provider's stated daily borrow cost against the fee it charged on its latest fee day. */
function BorrowFeeCheckTable({ rows, inspect, loading }: {
  rows: { account: FinancingCostAccount; check: FinancingBorrowFeeCheck }[];
  inspect: (selection: FinancingSelection) => void;
  loading: boolean;
}) {
  return (
    <div className="overflow-x-auto">
      <p className="mb-2 text-xs text-muted-foreground">
        Borrow fee check: the stated daily cost from the latest statement against the fee charged on the latest fee day
        for the symbol. A difference is something to ask the broker about; Meridian posts and adjusts nothing.
      </p>
      <TableWorkbench<{ account: FinancingCostAccount; check: FinancingBorrowFeeCheck }>
        workbenchId="financing-cost-borrow-fee-checks"
        sourceKey={JSON.stringify(rows.map(item => [item.account.providerId, item.account.accountId, item.check.symbol, item.check.currency, item.check.status]))}
        rows={rows}
        columns={[
          { id: "account", label: "Account", exportValue: item => `${item.account.providerId} ${item.account.accountId}`, render: item => <>{item.account.providerId} · {item.account.accountId}</> },
          { id: "symbol", label: "Symbol", exportValue: item => item.check.symbol, render: item => <>{item.check.symbol}</> },
          { id: "status", label: "Check", exportValue: item => item.check.currency ? item.check.status : "Unit unknown", render: item => !item.check.currency ? <>Unit unknown</> : <Badge variant={item.check.status === "Matched" ? "success" : item.check.status === "Differs" || item.check.status === "NoFeeCharged" ? "warning" : "outline"}>{FEE_CHECK_LABELS[item.check.status] ?? item.check.status}</Badge> },
          { id: "inspect-fees", label: "Source", render: ({ account, check }) => {
            const row = account.currencies.find(candidate => candidate.currency === check.currency);
            if (!check.latestFeeDate) return <>No fee date</>;
            return row?.evidence
              ? <Button type="button" size="sm" variant="outline" disabled={loading} disabledReason="Refreshing statement evidence."
                  aria-label={`Inspect fees for ${account.providerId} ${account.accountId} ${check.symbol} ${check.currency ?? "currency not stated"}`}
                  onClick={() => inspect({ account, row, check })}>Inspect fees</Button>
              : <>Detail unavailable</>;
          } },
          { id: "stated", label: "Stated daily cost", exportValue: item => item.check.reportedDailyCost, render: item => <>{money(item.check.reportedDailyCost, item.check.currency, "Not reported")}</> },
          { id: "charged", label: "Latest daily fee", exportValue: item => item.check.currency ? item.check.latestDailyFee : null, render: item => !item.check.currency ? <>Unit unknown</> : <>{money(item.check.latestDailyFee, item.check.currency, "None charged")}</> },
          { id: "fee-date", label: "Fee date", exportValue: item => item.check.latestFeeDate, render: item => <>{item.check.latestFeeDate ?? VALUE_STATE_LABELS.unavailable}</> },
          { id: "variance", label: "Variance", exportValue: item => item.check.currency ? item.check.variance : null, render: item => !item.check.currency ? <>Unit unknown</> : <>{money(item.check.variance, item.check.currency)}</> },
          { id: "snapshot", label: "Borrow as of", defaultHidden: true, exportValue: item => item.check.snapshotDate, render: item => <>{item.check.snapshotDate ?? VALUE_STATE_LABELS.unavailable}</> },
          { id: "days", label: "Fee days", defaultHidden: true, exportValue: item => item.check.chargedFeeDays, render: item => <>{item.check.chargedFeeDays}</> }
        ]}
        getRowId={item => `${item.account.providerId}:${item.account.accountId}:${item.check.symbol}:${item.check.currency ?? ""}`}
        getSearchText={item => `${item.account.providerId} ${item.account.accountId} ${item.check.symbol} ${item.check.status}`}
        completePopulation
        sourceDescription="Provider-stated daily borrow cost against charged borrow fees on the latest fee date within 5 days of the borrow snapshot; both are the provider's own figures."
        ariaLabel="Borrow fee check"
        emptyText="No borrow positions or borrow fees are retained."
      />
    </div>
  );
}

/** A missing amount is "not reported", never zero; an amount with no stated currency is shown bare. */
function money(value: string | number | null | undefined, currency: string | null | undefined, missing: string = VALUE_STATE_LABELS.unavailable) {
  if (value == null) return missing;
  const decimals = Math.max(2, parseExactDecimal(value)?.scale ?? 0);
  return formatMoney(value, { currency: currency || null, decimals }) + (currency ? "" : " (currency not stated)");
}
