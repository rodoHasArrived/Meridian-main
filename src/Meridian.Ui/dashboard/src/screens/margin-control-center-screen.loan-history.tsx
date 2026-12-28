import { FinancialValue } from "@/components/meridian/financial-value";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { PanelReload } from "@/components/ui/panel-reload";
import { StatusBanner } from "@/components/ui/status-banner";
import { getMarginLoanHistory } from "@/lib/api/margin-loan-history.api";
import { describeApiError, isApiError } from "@/lib/api-errors";
import { currencyMinorUnitPrecision, formatTimestamp, pluralizeCount } from "@/lib/format";
import type { MarginLoanAccountHistory, MarginLoanDay, MarginLoanHistory } from "@/types/margin-loan-history.types";
import { useCallback, useEffect, useId, useRef, useState } from "react";

import { MarginRateComparison } from "./margin-rate-comparison";

const DAY_MS = 86_400_000;

/** One calendar day of one account. `report` is null when no report was recorded that day. */
export interface LoanDayRow {
  date: string;
  report: MarginLoanDay | null;
  /** What a day without a report means: nothing was recorded, or the record could not be read. */
  missing: "No report" | "Unknown";
}

/** Every day checked for the account, newest first, with the missing days left visibly missing. */
export function loanDayRows(account: MarginLoanAccountHistory, from: string): LoanDayRow[] {
  const start = account.earlierRecordsExist ? from : account.firstRecordedDate;
  if (!start) return [];
  const reports = new Map(account.days.map(day => [day.date, day]));
  const first = Date.parse(`${start}T00:00:00Z`);
  return Array.from({ length: account.daysInWindow }, (_, index): LoanDayRow => {
    const date = new Date(first + index * DAY_MS).toISOString().slice(0, 10);
    return { date, report: reports.get(date) ?? null, missing: account.historyReadable ? "No report" : "Unknown" };
  }).reverse();
}

/** All the decimals the broker sent, so a very small loan never reads as 0.00. */
function decimalsFor(loan: string, currency: string): number {
  const sent = loan.split(".")[1]?.replace(/0+$/, "").length ?? 0;
  return Math.max(sent, currencyMinorUnitPrecision(currency));
}

function Loan({ report }: { report: MarginLoanDay }) {
  if (report.loan === null || !report.currency) return <>No loan figure</>;
  return <FinancialValue value={report.loan} currency={report.currency} decimals={decimalsFor(report.loan, report.currency)}
    condition={report.isComplete ? "confirmed" : "provisional"} basis="Broker account report" />;
}

const reportTime = (report: MarginLoanDay) => formatTimestamp(report.reportedAt, { timeZone: "UTC" });
const brokerAccount = (account: MarginLoanAccountHistory) => `${account.providerId} · ${account.externalAccountId}`;
const latest = (account: MarginLoanAccountHistory) => account.days.at(-1) ?? null;
const missingText = (account: MarginLoanAccountHistory) => account.historyReadable ? "No report" : "Unknown";

/** One name per row. The fund account is added when two rows show the same broker account. */
function accountNames(accounts: MarginLoanAccountHistory[]): Map<string, string> {
  const rows = new Map<string, number>();
  for (const account of accounts) rows.set(brokerAccount(account), (rows.get(brokerAccount(account)) ?? 0) + 1);
  return new Map(accounts.map(account => [account.fundAccountId, (rows.get(brokerAccount(account)) ?? 0) > 1
    ? `${brokerAccount(account)} · fund account ${account.fundAccountId}` : brokerAccount(account)]));
}

/** What limits the latest loan, so the row can be judged without opening its days. */
export function accountNotes(account: MarginLoanAccountHistory): string {
  const notes = [...(latest(account)?.notes ?? [])];
  if (!account.historyReadable) notes.push("Part of the record could not be read, so a newer report may be missing.");
  else if (account.days.length === 0) notes.push("No account report was recorded on these dates.");
  return notes.join(" ");
}

function coverageText(account: MarginLoanAccountHistory): string {
  if (account.daysInWindow === 0) return missingText(account);
  const loans = account.daysWithLoanFigure < account.daysRecorded ? `, loan figure on ${account.daysWithLoanFigure}` : "";
  return `${account.historyReadable ? "Reports" : "Readable reports"} on ${account.daysRecorded} of ${pluralizeCount(account.daysInWindow, "day")}${loans}`;
}

function gapText(account: MarginLoanAccountHistory): string {
  if (account.daysInWindow === 0 || !account.historyReadable) return missingText(account);
  return account.longestGapDays === 0 ? "None" : pluralizeCount(account.longestGapDays, "day");
}

function dayNotes(row: LoanDayRow): string[] {
  if (row.report) return row.report.notes;
  return [row.missing === "Unknown" ? "Part of the record could not be read, so this day is unknown." : "No account report was recorded this day."];
}

const dayColumns: TableWorkbenchColumn<LoanDayRow>[] = [
  { id: "date", label: "Date (UTC)", rowHeader: true, exportValue: row => row.date, render: row => <>{row.date}</> },
  { id: "loan", label: "Loan in the last report", numeric: true, exportType: "decimal", exportValue: row => row.report?.loan ?? null,
    exportDisplay: row => row.report ? row.report.loan ?? "No loan figure" : row.missing,
    render: row => row.report ? <Loan report={row.report} /> : <>{row.missing}</> },
  { id: "currency", label: "Currency", exportValue: row => row.report ? row.report.currency ?? "No currency" : row.missing,
    render: row => <>{row.report ? row.report.currency ?? "No currency" : row.missing}</> },
  { id: "reported", label: "Last report that day", exportValue: row => row.report?.reportedAt ?? row.missing,
    render: row => <>{row.report ? reportTime(row.report) : row.missing}</> },
  { id: "reports", label: "Reports that day", numeric: true, exportValue: row => row.report?.reportCount ?? row.missing,
    render: row => <>{row.report?.reportCount ?? row.missing}</> },
  { id: "notes", label: "Notes", wrap: true, exportValue: row => dayNotes(row).join(" "), render: row => <>{dayNotes(row).join(" ")}</> }
];

export interface MarginLoanHistoryPanelProps {
  api?: { load?: typeof getMarginLoanHistory };
}

/**
 * The margin loan each broker reported, as account syncs recorded it. Missing days stay missing,
 * an unreported loan is never zero, and there is no rate, average or total.
 */
export function MarginLoanHistoryPanel({ api = {} }: MarginLoanHistoryPanelProps) {
  const read = api.load ?? getMarginLoanHistory;
  const [data, setData] = useState<MarginLoanHistory | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [openId, setOpenId] = useState<string | null>(null);
  const pendingRead = useRef<AbortController | null>(null);
  const daysId = useId();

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
      if (!controller.signal.aborted && pendingRead.current === controller) {
        // Figures the operator may no longer see must not stay on screen.
        if (isApiError(reason) && (reason.status === 401 || reason.status === 403)) setData(null);
        setError(describeApiError(reason, "Recorded loan balances were not returned.").summary);
      }
    } finally {
      if (!controller.signal.aborted && pendingRead.current === controller) setLoading(false);
    }
  }, [read]);

  useEffect(() => {
    void load();
    return () => pendingRead.current?.abort();
  }, [load]);

  const accounts = data?.accounts ?? [];
  const names = accountNames(accounts);
  const accountName = (account: MarginLoanAccountHistory) => names.get(account.fundAccountId) ?? brokerAccount(account);
  const unreadable = accounts.filter(account => !account.historyReadable);
  const nothingRecorded = accounts.length > 0 && unreadable.length === 0
    && accounts.every(account => account.days.length === 0 && !account.earlierRecordsExist);
  const opened = accounts.find(account => account.fundAccountId === openId) ?? null;

  const accountColumns: TableWorkbenchColumn<MarginLoanAccountHistory>[] = [
    { id: "account", label: "Account", rowHeader: true, wrap: true, exportValue: accountName,
      render: account => <>{accountName(account)}</> },
    { id: "environment", label: "Environment", exportValue: account => account.environment, render: account => <>{account.environment}</> },
    { id: "loan", label: "Latest recorded loan", numeric: true, exportType: "decimal", exportValue: account => latest(account)?.loan ?? null,
      exportDisplay: account => latest(account) ? latest(account)?.loan ?? "No loan figure" : missingText(account),
      render: account => {
        const report = latest(account);
        return report ? <Loan report={report} /> : <>{missingText(account)}</>;
      } },
    { id: "notes", label: "Notes on the latest loan", wrap: true, exportValue: accountNotes, render: account => <>{accountNotes(account)}</> },
    { id: "currency", label: "Currency", exportValue: account => latest(account)?.currency ?? null,
      render: account => <>{latest(account) ? latest(account)?.currency ?? "No currency" : missingText(account)}</> },
    { id: "reported", label: "Reported at", exportValue: account => latest(account)?.reportedAt ?? missingText(account),
      render: account => {
        const report = latest(account);
        return <>{report ? reportTime(report) : missingText(account)}</>;
      } },
    { id: "first", label: "First recorded day", exportValue: account => account.firstRecordedDate ?? missingText(account),
      render: account => <>{account.firstRecordedDate ?? missingText(account)}{account.earlierRecordsExist ? " (earlier records exist)" : ""}</> },
    { id: "coverage", label: "Days with a report", exportValue: coverageText, render: account => <>{coverageText(account)}</> },
    { id: "gap", label: "Longest gap between reports", exportValue: gapText, render: account => <>{gapText(account)}</> },
    { id: "days", label: "Days", render: account => {
      const open = account.fundAccountId === openId;
      return account.daysInWindow === 0 ? <>None to show</>
        : <Button type="button" size="sm" variant="ghost" aria-expanded={open} aria-controls={daysId}
            aria-label={`${open ? "Hide" : "Show"} days for ${accountName(account)}`}
            onClick={() => setOpenId(open ? null : account.fundAccountId)}>{open ? "Hide" : "Show"}</Button>;
    } }
  ];

  return (
    <Card role="region" aria-label="Recorded loan balances">
      <CardHeader className="border-b border-border p-4">
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>Recorded loan balances</CardTitle>
            <CardDescription>The margin loan each broker reported, saved at each account sync.</CardDescription>
          </div>
          <PanelReload reload={() => load()} failed={error !== null} busy={loading} what="recorded loan balances" />
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-4 p-4">
        {loading && !data ? <p role="status" className="text-sm">Loading recorded loan balances…</p> : null}
        {error ? (
          <StatusBanner tone="danger" role="alert" title="Recorded loan balances were not loaded"
            detail={data ? `${error} The last loaded figures are still shown; the refresh failed.` : error} />
        ) : null}
        {data ? (
          <>
            <p className="text-sm">{data.rateUnavailableReason}</p>
            {unreadable.length > 0 ? (
              <StatusBanner tone="danger" role="alert" title="Part of the record could not be read"
                detail={`Affected: ${unreadable.map(accountName).join(", ")}. Missing days there are unknown, and the latest figure may not be the newest one.`} />
            ) : null}
            {nothingRecorded ? <p role="status" className="text-sm">No loan balance is recorded yet. The next account sync starts the record.</p> : null}
            <p className="text-xs text-muted-foreground">
              Dates {data.from} to {data.to} (UTC). Read from saved syncs at {formatTimestamp(data.generatedAt, { timeZone: "UTC" })}. No broker was contacted.
            </p>
            <div className="overflow-x-auto">
              <TableWorkbench<MarginLoanAccountHistory>
                workbenchId="margin-loan-history-accounts"
                sourceKey={JSON.stringify(accounts)}
                rows={accounts}
                columns={accountColumns}
                getRowId={account => account.fundAccountId}
                getSearchText={account => `${accountName(account)} ${account.environment}`}
                completePopulation={unreadable.length === 0}
                sourceDescription="Margin loans in saved broker account reports. Not closing balances."
                ariaLabel="Recorded loan balances by account"
                emptyText="No broker account is linked, or none is within your access."
              />
            </div>
            {opened?.linkId && opened.environment.toLowerCase() === "live" && !loading && !error ? (
              <MarginRateComparison key={JSON.stringify([opened.fundAccountId, opened.linkId, data.generatedAt])}
                fundAccountId={opened.fundAccountId} linkId={opened.linkId} name={accountName(opened)}
                today={data.generatedAt.slice(0, 10)} />
            ) : null}
            <div id={daysId} className="overflow-x-auto">
              {opened ? (
                <TableWorkbench<LoanDayRow>
                  workbenchId="margin-loan-history-days"
                  sourceKey={`${opened.fundAccountId} ${JSON.stringify(opened.days)}`}
                  rows={loanDayRows(opened, data.from)}
                  columns={dayColumns}
                  getRowId={row => row.date}
                  getSearchText={row => `${row.date} ${row.report?.loan ?? ""} ${dayNotes(row).join(" ")}`}
                  completePopulation={opened.historyReadable}
                  sourceDescription={`Loan in the last report of each day for ${accountName(opened)}. Not closing balances.`}
                  ariaLabel={`Recorded days for ${accountName(opened)}`}
                  emptyText="No day to show."
                />
              ) : null}
            </div>
            <ul className="grid gap-1 text-xs text-muted-foreground" aria-label="What to know about these balances">
              {data.notes.map(note => <li key={note}>{note}</li>)}
            </ul>
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}
