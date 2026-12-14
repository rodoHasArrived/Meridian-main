import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { PanelReload } from "@/components/ui/panel-reload";
import { getCashTransferTrace, raiseCashTransferCases } from "@/lib/api/cash-transfers.api";
import { formatCurrency, VALUE_STATE_LABELS } from "@/lib/format";
import type {
  CashTransferAccountCoverage,
  CashTransferCurrencyPosition,
  CashTransferLeg,
  CashTransferTrace,
  CashTransferTraceItem,
  CashTransferTraceStatus
} from "@/types/cash-transfer-trace";
import { useCallback, useEffect, useRef, useState } from "react";

const bankColumns: TableWorkbenchColumn<CashTransferAccountCoverage>[] = [
  { id: "bank-statement", label: "Statement lines", exportValue: row => row.bankStatementLineCount ?? null, render: row => <>{row.bankStatementLineCount ?? VALUE_STATE_LABELS.unavailable}</> },
  { id: "bank-feed", label: "Feed lines", exportValue: row => row.bankFeedLineCount ?? null, render: row => <>{row.bankFeedLineCount ?? VALUE_STATE_LABELS.unavailable}</> },
  { id: "bank-excluded", label: "Excluded lines", exportValue: row => row.excludedBankLineCount ?? null, render: row => <>{row.excludedBankLineCount ?? VALUE_STATE_LABELS.unavailable}</> }
];

const fundColumn: TableWorkbenchColumn<{ fundId: string }> = {
  id: "fund", label: "Fund", exportValue: row => row.fundId, render: row => <>{row.fundId}</>
};

const STATUS_LABELS: Record<CashTransferTraceStatus, string> = {
  InTransit: "In transit",
  ReceivedAhead: "Received before sent",
  Ambiguous: "Several possible matches",
  AwaitingEvidence: "Waiting for the other statement",
  NoCounterpartObserved: "Other side not in these accounts",
  Completed: "Both sides reported"
};

const STATUS_VARIANTS: Record<CashTransferTraceStatus, "warning" | "danger" | "success" | "outline"> = {
  InTransit: "warning",
  ReceivedAhead: "warning",
  Ambiguous: "danger",
  AwaitingEvidence: "warning",
  NoCounterpartObserved: "outline",
  Completed: "success"
};

/**
 * Transfers between a fund's own bank and broker accounts, paired from what each institution
 * reported. Shows the cash that account balances at the as-of date leave out (in transit) or
 * count twice (received before sent). Amounts stay in the reported currency and nothing is posted.
 */
export function CashInTransitPanel() {
  const [data, setData] = useState<CashTransferTrace | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [asOf, setAsOf] = useState("");
  const [applied, setApplied] = useState("");
  const pendingRead = useRef<AbortController | null>(null);
  // What became of each transfer the operator raised, keyed by transfer; cleared when the trace reloads.
  const [raised, setRaised] = useState<Record<string, string>>({});
  const [raising, setRaising] = useState<string | null>(null);
  const [raiseError, setRaiseError] = useState<string | null>(null);

  const load = useCallback(async (asOfDate: string) => {
    pendingRead.current?.abort();
    const controller = new AbortController();
    pendingRead.current = controller;
    setLoading(true);
    setError(null);
    try {
      const response = await getCashTransferTrace({ asOf: asOfDate || undefined }, { signal: controller.signal });
      if (!controller.signal.aborted && pendingRead.current === controller) {
        setData(response ?? null);
        setRaised({});
        setRaiseError(null);
      }
    } catch (reason) {
      if (!controller.signal.aborted && pendingRead.current === controller) {
        setError(reason instanceof Error ? reason.message : "Transfers between accounts could not be loaded.");
      }
    } finally {
      if (!controller.signal.aborted && pendingRead.current === controller) setLoading(false);
    }
  }, []);

  useEffect(() => {
    void load(applied);
    return () => pendingRead.current?.abort();
  }, [load, applied]);

  const raise = useCallback(async (item: CashTransferTraceItem, asOfDate: string, windowDays: number) => {
    const traceRead = pendingRead.current;
    setRaising(item.transferKey);
    setRaiseError(null);
    try {
      const result = await raiseCashTransferCases({ asOfDate, transferKeys: [item.transferKey], windowDays });
      if (traceRead !== pendingRead.current) return;
      const outcome = result.cases.find((entry) => entry.transferKey === item.transferKey);
      setRaised((current) => ({
        ...current,
        [item.transferKey]: outcome?.outcome === "Created"
          ? "Case raised"
          : outcome?.outcome === "AlreadyRaised"
            ? "Case already raised"
            : `Not raised: ${outcome?.reason ?? "the server gave no reason."}`
      }));
    } catch (reason) {
      if (traceRead === pendingRead.current) {
        setRaiseError(reason instanceof Error ? reason.message : "The case could not be raised.");
      }
    } finally {
      setRaising(null);
    }
  }, []);

  const conflicts = data?.bankConflicts ?? [];
  const caseBlock = loading ? "The trace is refreshing."
    : error !== null ? "Refresh the trace before raising cases."
      : raising !== null ? "Another case is being raised." : undefined;
  const partial = conflicts.length > 0;
  const completePopulation = !partial && !loading && error === null;
  const showFund = partial || new Set([
    ...(data?.accounts ?? []).map(row => row.fundId),
    ...(data?.positions ?? []).map(row => row.fundId)
  ]).size > 1;
  const hasBankCounts = data?.accounts.some(row =>
    row.bankStatementLineCount != null || row.bankFeedLineCount != null || row.excludedBankLineCount != null);
  const emptyTransfers = partial
    ? "No transfers were reported for the funds shown. Other funds are withheld."
    : "No transfers between these accounts were reported in the period.";
  const unobserved = (data?.accounts ?? []).filter((account) => !account.observedThrough);

  return (
    <Card aria-label="Cash in transit between accounts">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>Cash in transit between accounts</CardTitle>
            <CardDescription>
              Transfers between each fund&apos;s own bank and broker accounts, matched from what each institution
              reported. A transfer sent before the date and received after it is in neither balance on that date.
            </CardDescription>
          </div>
          <PanelReload reload={() => load(applied)} failed={error !== null} busy={loading} what="transfers between accounts" />
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-4 p-4">
        <form
          className="flex flex-wrap items-end gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            if (asOf === applied) void load(asOf);
            else setApplied(asOf);
          }}
        >
          <label className="text-xs font-medium">
            As of
            <Input type="date" className="mt-1" value={asOf} onChange={(event) => setAsOf(event.target.value)} />
          </label>
          <Button type="submit" size="sm">Apply date</Button>
          {data ? (
            <p className="text-xs text-muted-foreground">
              Position at {data.asOfDate}. Transfers listed from {data.fromDate}; legs matched when booked within {data.windowDays} days of each other.
            </p>
          ) : null}
        </form>

        {error ? (
          <div className="rounded-[2px] border border-destructive/40 bg-destructive/5 p-3 text-xs text-destructive" role="alert">
            {error}
            {data ? " The last loaded figures remain visible; the refresh failed." : ""}
          </div>
        ) : null}

        {partial ? (
          <div role="alert" className="break-words rounded-[2px] border border-destructive/40 bg-destructive/5 p-3 text-xs leading-5">
            <strong>Conflicting bank statements</strong>
            <p>Several batches share the highest revision. The latest conflict for each affected account appears below.</p>
            <ul className="list-disc pl-4">
              {conflicts.map(conflict => (
                <li key={conflict.fundAccountId}>
                  <strong>{conflict.accountName}</strong> (account {conflict.fundAccountId}, fund {conflict.fundId})
                  {" · "}{conflict.statementDate} · revision {conflict.revision}
                  {conflict.revision === 0 ? " (includes unnumbered statements)" : ""} · batches {conflict.batchIds.join(", ")}
                </li>
              ))}
            </ul>
            <p>{data?.nextAction}</p>
          </div>
        ) : null}
        {data && (!partial || data.accounts.length > 0) ? (
          <>
            <div className="rounded-[2px] border border-amber-300/70 bg-amber-50 p-3 text-xs leading-5 text-amber-950">
              {data.authorityNote} {!partial ? <><span className="font-medium">Next:</span> {data.nextAction}</> : null}
            </div>
            <div className="flex flex-wrap gap-2 text-xs text-muted-foreground">
              <span>{partial ? "Accounts checked in unaffected funds" : "Accounts checked"}: <strong className="text-foreground">{data.accounts.length - unobserved.length}</strong></span>
              {unobserved.length > 0 ? (
                <Badge variant="warning">{unobserved.length} {unobserved.length === 1 ? "account has" : "accounts have"} no cash evidence</Badge>
              ) : null}
              {data.movementsWithoutCurrency > 0 ? (
                <Badge variant="warning">{data.movementsWithoutCurrency} movements left out: no currency stated</Badge>
              ) : null}
              {data.unattributedEvidenceEvents > 0 ? (
                <Badge variant="warning">{data.unattributedEvidenceEvents} broker transfers not tied to one account</Badge>
              ) : null}
            </div>

            <div className="overflow-x-auto">
              <TableWorkbench<CashTransferCurrencyPosition>
                workbenchId="cash-transfer-positions"
                sourceKey={JSON.stringify(data.positions)}
                rows={data.positions}
                columns={[
                  ...(showFund ? [fundColumn] : []),
                  { id: "currency", label: "Currency", exportValue: row => row.currency, render: row => <>{row.currency}</> },
                  { id: "in-transit", label: "In transit", exportValue: row => row.inTransit ?? null, render: row => <strong>{money(row.inTransit, row.currency)}</strong> },
                  { id: "in-transit-count", label: "Transfers", exportValue: row => row.inTransitCount, render: row => <>{row.inTransitCount}</> },
                  { id: "received-ahead", label: "Received before sent", exportValue: row => row.receivedAhead ?? null, render: row => <>{money(row.receivedAhead, row.currency)}</> },
                  { id: "unpaired-out", label: "Sent, other side not seen", exportValue: row => row.unpairedOutflows ?? null, render: row => <>{money(row.unpairedOutflows, row.currency)}</> },
                  { id: "unpaired-in", label: "Received, other side not seen", exportValue: row => row.unpairedInflows ?? null, render: row => <>{money(row.unpairedInflows, row.currency)}</> },
                  { id: "awaiting", label: "Waiting for a statement", exportValue: row => row.awaitingEvidenceCount, render: row => <>{row.awaitingEvidenceCount}</> },
                  { id: "ambiguous", label: "Several possible matches", exportValue: row => row.ambiguousCount, render: row => <>{row.ambiguousCount}</> },
                  { id: "completed", label: "Both sides reported", exportValue: row => row.completedCount, render: row => <>{row.completedCount}</> }
                ]}
                getRowId={row => `${row.fundId}:${row.currency}`}
                getSearchText={row => `${row.fundId} ${row.currency}`}
                completePopulation={completePopulation}
                sourceDescription="Cash between accounts per currency at the as-of date. In transit is confirmed by both institutions; the one-sided amounts are not part of it. Currencies are never added together."
                ariaLabel="Cash in transit by currency"
                emptyText={emptyTransfers}
              />
            </div>

            {raiseError ? (
              <div className="rounded-[2px] border border-destructive/40 bg-destructive/5 p-3 text-xs text-destructive" role="alert">
                The case was not raised. {raiseError}
              </div>
            ) : null}
            <p className="text-xs text-muted-foreground">
              Raising a case adds the transfer to the reconciliation queue for review. It posts and adjusts nothing.
            </p>
            <div className="overflow-x-auto">
              <TableWorkbench<CashTransferTraceItem>
                workbenchId="cash-transfer-items"
                sourceKey={JSON.stringify(data.transfers.map(item => [item.transferKey, item.status, raised[item.transferKey] ?? "", raising === item.transferKey]))}
                rows={data.transfers}
                columns={[
                  ...(showFund ? [fundColumn] : []),
                  { id: "status", label: "Status", exportValue: item => STATUS_LABELS[item.status] ?? item.status, render: item => <Badge variant={STATUS_VARIANTS[item.status] ?? "outline"}>{STATUS_LABELS[item.status] ?? item.status}</Badge> },
                  { id: "amount", label: "Amount", exportValue: item => item.amount, render: item => <strong>{money(item.amount, item.currency)}</strong> },
                  { id: "currency", label: "Currency", exportValue: item => item.currency, render: item => <>{item.currency}</> },
                  { id: "sent-from", label: "Sent from", exportValue: item => item.outflow?.accountName ?? null, render: item => <>{account(item.outflow)}</> },
                  { id: "sent-on", label: "Sent on", exportValue: item => item.outflow?.bookingDate ?? null, render: item => <>{item.outflow?.bookingDate ?? "Not seen"}</> },
                  { id: "received-in", label: "Received in", exportValue: item => item.inflow?.accountName ?? null, render: item => <>{account(item.inflow)}</> },
                  { id: "received-on", label: "Received on", exportValue: item => item.inflow?.bookingDate ?? null, render: item => <>{item.inflow?.bookingDate ?? "Not seen"}</> },
                  { id: "days", label: "Days between", exportValue: item => item.daysBetweenLegs ?? null, render: item => <>{item.daysBetweenLegs ?? VALUE_STATE_LABELS.unavailable}</> },
                  { id: "references", label: "References", exportValue: item => item.referenceAgrees ?? null, render: item => <>{item.referenceAgrees == null ? "Not on both sides" : item.referenceAgrees ? "Agree" : "Differ"}</> },
                  { id: "note", label: "What this means", exportValue: item => item.note, render: item => <>{item.note}</> },
                  {
                    id: "case",
                    label: "Reconciliation case",
                    exportValue: item => raised[item.transferKey] ?? null,
                    render: item => item.status === "Completed"
                      ? <>Nothing to raise</>
                      : raised[item.transferKey]
                        ? <>{raised[item.transferKey]}</>
                        : (
                          <Button
                            type="button"
                            size="sm"
                            variant="outline"
                            disabled={!!caseBlock}
                            disabledReason={caseBlock}
                            aria-label={`Raise a reconciliation case for the ${money(item.amount, item.currency)} transfer ${item.outflow ? `from ${item.outflow.accountName}` : `into ${item.inflow?.accountName ?? "an account"}`}`}
                            onClick={() => void raise(item, data.asOfDate, data.windowDays)}
                          >
                            Raise case
                          </Button>
                        )
                  },
                  { id: "sent-reference", label: "Sent reference", defaultHidden: true, exportValue: item => item.outflow?.reference ?? null, render: item => <>{item.outflow?.reference ?? VALUE_STATE_LABELS.unavailable}</> },
                  { id: "received-reference", label: "Received reference", defaultHidden: true, exportValue: item => item.inflow?.reference ?? null, render: item => <>{item.inflow?.reference ?? VALUE_STATE_LABELS.unavailable}</> },
                  { id: "evidence", label: "Evidence", defaultHidden: true, exportValue: item => evidence(item), render: item => <>{evidence(item)}</> }
                ]}
                getRowId={item => item.transferKey}
                getSearchText={item => `${STATUS_LABELS[item.status] ?? item.status} ${item.currency} ${item.outflow?.accountName ?? ""} ${item.inflow?.accountName ?? ""} ${item.note}`}
                completePopulation={completePopulation}
                sourceDescription="Each row pairs the outflow one institution reported with the inflow another reported: same fund, same currency, equal amount, booked within the matching window. A pairing is evidence for review, not a reconciliation decision."
                ariaLabel="Transfers between accounts"
                emptyText={emptyTransfers}
              />
            </div>

            {hasBankCounts ? (
              <p className="text-xs text-muted-foreground">
                Statement and feed lines count selected bank rows in the extended booking window before duplicate
                movements are removed. Excluded lines come from superseded revisions or feed entries covered by statements.
              </p>
            ) : null}
            <div className="overflow-x-auto">
              <TableWorkbench<CashTransferAccountCoverage>
                workbenchId="cash-transfer-account-coverage"
                sourceKey={JSON.stringify(data.accounts)}
                rows={data.accounts}
                columns={[
                  ...(showFund ? [fundColumn] : []),
                  { id: "account", label: "Account", exportValue: row => row.accountName, render: row => <>{row.accountName}</> },
                  { id: "type", label: "Type", exportValue: row => row.accountType, render: row => <>{row.accountType}</> },
                  { id: "institution", label: "Institution", exportValue: row => row.institution ?? null, render: row => <>{row.institution ?? "Not stated"}</> },
                  { id: "observed-through", label: "Evidence through", exportValue: row => row.observedThrough ?? null, render: row => <>{row.observedThrough ?? "No cash evidence"}</> },
                  { id: "source", label: "Read from", exportValue: row => row.movementSource ?? null, render: row => <>{row.movementSource ?? "Nothing in this period"}</> },
                  ...(hasBankCounts ? bankColumns : []),
                  { id: "movements", label: "Movements read", exportValue: row => row.movementCount, render: row => <>{row.movementCount}</> },
                  { id: "declared", label: "Typed as transfers", exportValue: row => row.declaredTransferCount, render: row => <>{row.declaredTransferCount}</> }
                ]}
                getRowId={row => row.fundAccountId}
                getSearchText={row => `${row.accountName} ${row.accountType} ${row.institution ?? ""}`}
                completePopulation={completePopulation}
                sourceDescription="The accounts the trace could read and how far each one's retained evidence reaches. A transfer to or from an account with no cash evidence cannot be seen."
                ariaLabel="Accounts read for transfer tracing"
                emptyText="No accounts are available to trace transfers between."
              />
            </div>
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}

/** A missing amount means none was observed, never zero. */
function money(value: number | null | undefined, currency: string) {
  return value == null ? "None" : formatCurrency(value, { currency, maximumFractionDigits: 2 });
}

function account(leg: CashTransferLeg | null | undefined) {
  if (!leg) return "Not seen";
  return leg.institution ? `${leg.accountName} (${leg.institution})` : leg.accountName;
}

function evidence(item: CashTransferTraceItem) {
  return [item.outflow?.evidence, item.inflow?.evidence].filter(Boolean).join("; ") || VALUE_STATE_LABELS.unavailable;
}
