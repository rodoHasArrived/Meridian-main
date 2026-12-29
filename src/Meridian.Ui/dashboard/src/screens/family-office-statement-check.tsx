import { useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { compareWithStatement, recordStatementCheck } from "@/lib/api/statement-tie-out.api";
import { isApiError } from "@/lib/api-errors";
import { formatUtcTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxDecimal as exactDecimal } from "@/lib/ledger-tax-results-format";
import type { FamilyAccountCoverage } from "@/types/family-office.types";
import type { StatementTieOut, StatementTieOutRow } from "@/types/statement-tie-out.types";

const STATUS_LABELS: Record<string, string> = {
  Matches: "Matches",
  Differences: "Differs",
  Incomplete: "Partly compared",
  NothingToCompare: "Nothing separate to compare",
  StatementMissing: "No statement accepted",
  CheckAgain: "Check again, records changed"
};
const RESULT_LABELS: Record<StatementTieOutRow["result"], string> = {
  Matches: "Matches", Differs: "Differs", NotCompared: "Not compared"
};

/** An unknown status keeps the server's own word instead of a reassuring label. */
const statusLabel = (status: string) => STATUS_LABELS[status] ?? status;

export function describeStatementCheck(row: FamilyAccountCoverage): string {
  return row.statementCheckStatus && row.statementCheckDate
    ? `${statusLabel(row.statementCheckStatus)} (${row.statementCheckDate})` : "Not checked";
}

/** Lets the operator compare one account with its accepted statement and keep the result. */
export function FamilyOfficeStatementCheck({ accounts, onRecorded }: { accounts: FamilyAccountCoverage[]; onRecorded: () => void }) {
  const [accountId, setAccountId] = useState("");
  const [date, setDate] = useState("");
  const [result, setResult] = useState<StatementTieOut | null>(null);
  const [busy, setBusy] = useState<"compare" | "record" | null>(null);
  const [failure, setFailure] = useState("");
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  const run = async (account: string, statementDate: string | null, record: boolean) => {
    const controller = new AbortController();
    const signal = controller.signal;
    active.current?.abort();
    active.current = controller;
    setBusy(record ? "record" : "compare");
    setFailure("");
    if (!record) setResult(null);
    try {
      const next = record && statementDate ? await recordStatementCheck(account, statementDate, signal)
        : await compareWithStatement(account, statementDate, signal);
      if (signal.aborted) return;
      setResult(next);
      setDate(next.statementDate ?? "");
      if (record) onRecorded();
    } catch (error) {
      if (signal.aborted) return;
      setResult(null);
      setFailure(isApiError(error) && [401, 403, 404].includes(error.status) ? "You do not have access to check this account."
        : isApiError(error) && [400, 409].includes(error.status) ? error.message
          : record ? "The service did not confirm that the check was recorded. Compare again to see what was kept."
            : "The account could not be compared with its statement. Try again.");
    } finally {
      if (!signal.aborted) setBusy(null);
    }
  };

  const clear = () => {
    active.current?.abort();
    setBusy(null);
    setResult(null);
    setFailure("");
  };
  const choose = (next: string) => {
    clear();
    setAccountId(next);
    setDate("");
    if (next) void run(next, null, false);
  };

  const waiting = busy ? "A request is in progress." : null;
  // Paper money has no institution statement.
  const choices = accounts.filter(row => row.state !== "Paper");
  return <section className="flex flex-col gap-3 text-sm" aria-labelledby="family-office-statement-check-heading" aria-busy={!!busy}>
    <h2 id="family-office-statement-check-heading" className="text-base font-semibold text-foreground">Statement check</h2>
    <p className="text-muted-foreground">
      Compare an account's cash and position quantities with its accepted statement. Nothing is kept until you record the check.
    </p>
    <div className="flex flex-wrap items-end gap-3">
      <label>Account
        <Select className="mt-1" value={accountId} onChange={event => choose(event.target.value)}>
          <option value="">Choose an account</option>
          {choices.map(row => <option key={row.accountId} value={row.accountId}>{row.displayName}</option>)}
        </Select>
      </label>
      <label>Statement date
        <Input type="date" className="mt-1" value={date} disabled={!accountId}
          onChange={event => { clear(); setDate(event.target.value); }} />
      </label>
      <Button size="sm" variant="outline" disabled={!accountId || !!busy} disabledReason={accountId ? waiting : "Choose an account first."}
        onClick={() => void run(accountId, date || null, false)}>Compare</Button>
      {result?.canRecord && result.statementDate && (
        <Button size="sm" disabled={!!busy} disabledReason={waiting}
          onClick={() => void run(accountId, result.statementDate!, true)}>Record this check</Button>
      )}
    </div>
    <div role="status" className="text-xs">{busy === "compare" ? "Comparing with the statement…" : busy === "record" ? "Recording the check…" : ""}</div>
    {failure && <StatusBanner role="alert" tone="danger" title="Statement check not completed" detail={failure} />}
    {result && <CheckResult result={result} />}
  </section>;
}

const quantity = (value: string | null | undefined) => value == null ? VALUE_STATE_LABELS.unavailable : exactDecimal(value);
const COLUMNS: DenseDataTableColumn<StatementTieOutRow>[] = [
  { id: "name", label: "Compared", render: row => row.name },
  { id: "recorded", label: "Recorded by Meridian", numeric: true, render: row => quantity(row.recorded) },
  { id: "stated", label: "On the statement", numeric: true, render: row => quantity(row.stated) },
  { id: "difference", label: "Difference", numeric: true, render: row => quantity(row.difference) },
  { id: "result", label: "Result", render: row => <Badge variant={row.result === "Matches" ? "success" : "warning"}>{RESULT_LABELS[row.result] ?? row.result}</Badge> }
];

function CheckResult({ result }: { result: StatementTieOut }) {
  const { lastRecorded } = result;
  const reasons = [...new Set(result.rows.filter(row => row.result === "NotCompared").map(row => row.reason))];
  const title = result.statementDate ? `${statusLabel(result.status)}: ${result.accountName}, ${result.statementDate}` : statusLabel(result.status);
  return <>
    <StatusBanner tone={result.status === "Matches" ? "success" : "warning"} title={title} detail={result.summary} />
    {result.rows.length > 0 && (
      <DenseDataTable columns={COLUMNS} rows={result.rows} getRowId={row => row.id} ariaLabel="Statement comparison"
        caption={`Cash and values are in ${result.currency}; positions are quantities.`} emptyText="Nothing was compared." />
    )}
    {[...reasons, ...result.notes].map(note => <p key={note} className="text-xs text-muted-foreground">{note}</p>)}
    {result.status === "Differences" && (
      <p className="text-xs text-muted-foreground">Recording keeps each difference open until a later check of the same date agrees. If a trade explains it, choose another date instead.</p>
    )}
    <p className="text-xs text-muted-foreground">
      {lastRecorded
        ? `Last recorded check: ${statusLabel(lastRecorded.status)} for ${lastRecorded.statementDate}, by ${lastRecorded.recordedBy} at ${formatUtcTimestamp(new Date(lastRecorded.recordedAtUtc))}.`
        : "No check has been recorded for this account."}
      {result.statementDates.length > 0 && ` Accepted statements: ${result.statementDates.slice(0, 6).map(row => row.hasSeparateBalance ? row.date : `${row.date} (no separate balance)`).join(", ")}.`}
    </p>
  </>;
}
