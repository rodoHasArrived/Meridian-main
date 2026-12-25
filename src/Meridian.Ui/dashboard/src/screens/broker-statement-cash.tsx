import { useCallback, useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { compareBrokerCash, createBrokerCashCase, investigateBrokerCash, loadBrokerCash } from "@/lib/api/broker-statement-cash.api";
import { isApiError } from "@/lib/api-errors";
import { formatEnumLabel } from "@/lib/display-labels";
import { formatUtcTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxAmount as exactAmount } from "@/lib/ledger-tax-results-format";
import { inquiryFromBrokerCash } from "@/lib/inquiry-pack";
import { reconciliationBreakHref } from "@/lib/reconciliation-break-links";
import { InquiryPackButton } from "./inquiry-pack-dialog";
import type {
  BrokerStatementCashLeg, BrokerStatementCashQueue, BrokerStatementCashReview, BrokerStatementCashRow
} from "@/types/broker-statement-cash.types";

type Request =
  | { action: "read"; reviewId?: string }
  | { action: "compare" }
  | { action: "claim" | "case"; reviewId: string; rowId: string };

function utc(value: string) {
  return formatUtcTimestamp(new Date(value), { precision: "second" });
}

/** Mounted only for the active Cash tab and keyed by the selected statement run. */
export function BrokerStatementCash({ runId, validationReady }: { runId: string; validationReady: boolean }) {
  const [queue, setQueue] = useState<BrokerStatementCashQueue | null>(null);
  const [busy, setBusy] = useState<Request["action"] | null>(null);
  const [notice, setNotice] = useState("");
  const [failure, setFailure] = useState("");
  const active = useRef<AbortController | null>(null);

  const request = useCallback(async (command: Request) => {
    const controller = new AbortController();
    const signal = controller.signal;
    active.current?.abort();
    active.current = controller;
    setBusy(command.action);
    setNotice("");
    setFailure("");
    try {
      const result = command.action === "read" ? await loadBrokerCash(runId, signal, command.reviewId)
        : command.action === "compare" ? await compareBrokerCash(runId, signal)
          : command.action === "case" ? await createBrokerCashCase(runId, command.reviewId, command.rowId, signal)
            : await investigateBrokerCash(runId, command.reviewId, command.rowId, signal);
      if (signal.aborted) return;
      setQueue(result);
      if (command.action === "claim") setNotice("Investigation claimed. The difference remains open.");
      if (command.action === "case") setNotice("Case opened. No journal was created, and the difference remains open.");
      if (command.action === "compare") setNotice("Comparison retained. Earlier reviews remain available.");
    } catch (error) {
      if (signal.aborted) return;
      const denied = isApiError(error) && [401, 403, 404].includes(error.status);
      if (denied || command.action === "read") setQueue(null);
      setFailure(denied ? "Broker cash evidence is unavailable in this account scope. Check your statement and brokerage access."
        : isApiError(error) && error.status === 409 ? error.message
          : command.action === "read" ? "Could not load broker cash reviews. Reload to try again."
            : "The service did not confirm this action. Reload the reviews before trying again.");
    } finally {
      if (!signal.aborted) setBusy(null);
    }
  }, [runId]);

  useEffect(() => {
    void request({ action: "read" });
    return () => active.current?.abort();
  }, [request]);

  const review = queue?.selected;
  const waiting = busy ? "A broker cash request is in progress." : null;
  const blocked = waiting ?? (failure ? "Reload reviews to verify the latest evidence." : null);
  const compareBlocked = blocked ?? (!validationReady ? "Check statement validation before comparing broker cash." : null);
  return (
    <section className="min-w-0 space-y-3 text-sm" aria-label="Broker cash reconciliation" aria-busy={!!busy}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div>
          <h3 className="font-semibold">Broker cash reconciliation</h3>
          <p className="text-xs text-muted-foreground">The Cash tab badge counts statement matches. This separate broker review never posts journals or resolves cases. Create a case to work on a difference in the reconciliation queue.</p>
        </div>
        <div className="flex flex-wrap gap-2">
          <Button size="sm" variant="outline" disabled={!!busy} disabledReason={waiting}
            onClick={() => void request({ action: "read" })}>Reload reviews</Button>
          {queue?.canInvestigate === true && (
            <Button size="sm" disabled={!!compareBlocked} disabledReason={compareBlocked}
              onClick={() => void request({ action: "compare" })}>Compare broker cash</Button>
          )}
        </div>
      </div>
      <div role="status" className="text-xs">
        {busy === "read" ? "Loading broker cash reviews…" : busy === "compare" ? "Comparing retained cash activity…"
          : busy === "claim" ? "Claiming investigation…" : busy === "case" ? "Opening the case…" : notice}
      </div>
      {failure && <StatusBanner role="alert" tone="danger" title="Broker cash review unavailable" detail={failure} />}
      {queue && (
        <>
          <div className="flex flex-wrap items-end justify-between gap-2">
            <div>
              <p className="font-medium tabular-nums">{queue.periodStart} to {queue.periodEnd} · inclusive UTC dates</p>
              <p className="break-all text-xs text-muted-foreground">Fund account {queue.fundAccountId}</p>
            </div>
            {review && (
              <label className="min-w-0 text-xs">Retained review
                <Select disabled={!!busy} value={review.summary.reviewId}
                  onChange={event => void request({ action: "read", reviewId: event.target.value })}>
                  {queue.reviews.map(item => (
                    <option key={item.reviewId} value={item.reviewId}>
                      {utc(item.createdAtUtc)} · {item.openCount} open · {item.matchedCount} matched · {item.reviewId.slice(0, 8)}
                    </option>
                  ))}
                </Select>
              </label>
            )}
          </div>
          {queue.reviews.some(item => item.reviewId !== review?.summary.reviewId && item.openCount > 0) && (
            <p className="text-xs text-warning">Other retained reviews have open differences. Select a review to inspect them.</p>
          )}
          {queue.canInvestigate !== true && <p>Read only. Comparing cash and claiming investigations require additional access.</p>}
          {!review ? <p>No broker comparison has been retained for this statement.</p> : (
            <ReviewRows key={review.summary.reviewId} review={review} blocked={blocked}
              caseHref={caseId => reconciliationBreakHref({ runId, breakId: caseId, fundAccountId: queue.fundAccountId })}
              createCase={queue.canCreateCase === true
                ? rowId => void request({ action: "case", reviewId: review.summary.reviewId, rowId }) : null}
              claim={queue.canInvestigate === true
                ? rowId => void request({ action: "claim", reviewId: review.summary.reviewId, rowId }) : null} />
          )}
        </>
      )}
    </section>
  );
}

function CashLeg({ leg }: { leg?: BrokerStatementCashLeg | null }) {
  if (!leg) return <span className="text-muted-foreground">No paired entry</span>;
  return (
    <div className="min-w-36 space-y-0.5">
      <div className="font-mono font-medium">{exactAmount(leg.amount, leg.currency)}</div>
      <div>{leg.sourceRow != null ? "Trade " : ""}{leg.date} · {formatEnumLabel(leg.activityType)} {leg.symbol}</div>
      {!leg.currency && <div>Currency unknown</div>}
      {leg.transactionId && <div className="break-all font-mono">{leg.transactionId}</div>}
      {leg.sourceRow != null && <div>Source row {leg.sourceRow}</div>}
      {leg.settlementDate && <div>Settlement {leg.settlementDate}</div>}
      {leg.postedAt && <div>Posted {utc(leg.postedAt)}</div>}
      {leg.feesCommission != null && <div>Fees {exactAmount(leg.feesCommission, leg.currency)}</div>}
    </div>
  );
}

function describeRow(row: BrokerStatementCashRow) {
  return `${formatEnumLabel(row.classification)}, ${row.statement?.sourceRow != null
    ? `statement row ${row.statement.sourceRow}` : row.broker?.transactionId ?? row.rowId.slice(0, 8)}`;
}

function ReviewRows({ review, blocked, claim, createCase, caseHref }: {
  review: BrokerStatementCashReview;
  blocked: string | null;
  caseHref: (caseId: string) => string;
  createCase: ((rowId: string) => void) | null;
  claim: ((rowId: string) => void) | null;
}) {
  const [filter, setFilter] = useState("open");
  const [search, setSearch] = useState("");
  const query = search.trim().toLowerCase();
  const classes = Array.from(new Set(review.rows.map(row => row.classification))).sort();
  const rows = review.rows.filter(row => {
    const open = row.classification !== "Matched";
    const included = filter === "open" ? open : filter === "unclaimed" ? open && !row.investigator
      : filter === "investigating" ? open && !!row.investigator : filter === "all" || filter === row.classification;
    return included && (!query || [row.investigator, row.statement?.sourceRow, ...[row.statement, row.broker].flatMap(
      leg => [leg?.transactionId, leg?.symbol, leg?.currency, leg?.date]
    )].some(value => String(value ?? "").toLowerCase().includes(query)));
  });

  const columns: DenseDataTableColumn<BrokerStatementCashRow>[] = [
    { id: "finding", label: "Finding", render: row => (
      <div className="min-w-28 max-w-64">
        <p className={row.classification === "Matched" ? "font-semibold" : "font-semibold text-warning"}>
          {formatEnumLabel(row.classification)}
        </p>
        <p className="mt-1 text-muted-foreground">{row.matchBasis}</p>
      </div>
    ) },
    { id: "statement", label: "Statement", render: row => <CashLeg leg={row.statement} /> },
    { id: "broker", label: "Broker", render: row => <CashLeg leg={row.broker} /> },
    { id: "delta", label: "Broker − statement", numeric: true, render: row =>
      row.brokerMinusStatement != null && row.statement && row.statement.currency === row.broker?.currency
        ? exactAmount(row.brokerMinusStatement, row.statement.currency) : VALUE_STATE_LABELS.unavailable },
    { id: "investigation", label: "Investigation", render: row => (
      <div className="min-w-40 max-w-72 space-y-1">
        <p>{row.nextAction}</p>
        {row.classification !== "Matched" && (row.investigator ? (
          <p className="break-words font-medium">Investigating · {row.investigator} {row.claimedAtUtc && utc(row.claimedAtUtc)}</p>
        ) : claim ? (
          <Button size="sm" variant="outline" disabled={!!blocked} disabledReason={blocked} onClick={() => claim(row.rowId)}
            aria-label={`Claim investigation for ${describeRow(row)}`}>
            Claim investigation
          </Button>
        ) : <p>Unclaimed</p>)}
        {row.classification === "Matched" ? null : row.case ? (
          <>
            <Link className="block underline underline-offset-4" to={caseHref(row.case.caseId)}>Open case · {formatEnumLabel(row.case.status)}</Link>
            {row.case.findingDiffers ? (
              <p className="text-muted-foreground">
                This case was opened when this entry read differently, and keeps the amounts from then. To work on the
                figures shown here, close that case first. You can then create a new one.
              </p>
            ) : null}
          </>
        ) : createCase ? (
          <Button size="sm" variant="outline" disabled={!!blocked} disabledReason={blocked} onClick={() => createCase(row.rowId)}
            aria-label={`Create case for ${describeRow(row)}`}>Create case</Button>
        ) : null}
        {row.classification === "Matched" ? null
          : <InquiryPackButton load={inquiryFromBrokerCash(row)} describe={describeRow(row)} />}
      </div>
    ) }
  ];

  return (
    <>
      <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
        <strong>{review.summary.openCount} open · {review.summary.matchedCount} matched</strong>
        <span className="text-xs text-muted-foreground">{review.providerId} · retrieved {utc(review.summary.brokerRetrievedAt)}</span>
      </div>
      <StatusBanner tone="warning" title="Provisional comparison" detail={
        <div>
          <p>Review statement trade dates against broker posting dates in UTC. Claiming a difference keeps it open.</p>
          {review.warnings.map(warning => <p key={warning}>{warning}</p>)}
        </div>
      } />
      <div className="flex flex-wrap items-end gap-3 text-xs">
        <label>Findings
          <Select value={filter} onChange={event => setFilter(event.target.value)}>
            <option value="open">All open differences</option>
            <option value="unclaimed">Unclaimed</option>
            <option value="investigating">Investigating</option>
            <option value="all">All transactions</option>
            {classes.map(item => <option value={item} key={item}>{formatEnumLabel(item)}</option>)}
          </Select>
        </label>
        <label className="min-w-44 flex-1">Search evidence
          <Input type="search" value={search} onChange={event => setSearch(event.target.value)}
            placeholder="Reference, source row, symbol, date, currency or investigator" />
        </label>
        <p role="status" className="py-2">{rows.length} of {review.rows.length} shown</p>
      </div>
      <DenseDataTable columns={columns} rows={rows} getRowId={row => row.rowId} ariaLabel="Broker cash findings"
        caption="Statement transactions and broker activity in the reported currency. Matched transactions are excluded from open differences."
        emptyText={!review.rows.length ? "No transactions were available for comparison."
          : filter === "open" && !query ? "No open differences in this comparison." : "No transactions match these filters."} />
      <TechnicalDetails label="Comparison evidence" contentClassName="space-y-1 break-all font-mono text-xs">
        <p>Review {review.summary.reviewId}</p>
        <p>Broker link {review.linkId}</p>
        <p>Broker capture {utc(review.brokerCapturedAt)}</p>
        <p>Statement hash {review.statementHash}</p>
        <p>Broker hash {review.brokerHash}</p>
      </TechnicalDetails>
    </>
  );
}
