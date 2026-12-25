import { useEffect, useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { FinancialValue } from "@/components/meridian/financial-value";
import { TodayPaymentAmount } from "@/components/meridian/today-queue-parts";
import { Button } from "@/components/ui/button";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { getOperatorBooksBrief } from "@/lib/api/operator-books-brief.api";
import { currencyMinorUnits, parseExactDecimal } from "@/lib/exact-financial-value";
import { formatTimestamp } from "@/lib/format";
import { reconciliationBreakHref } from "@/lib/reconciliation-break-links";
import { AMOUNT_NOT_KNOWN, knownAmount } from "@/lib/reconciliation-break-headline";
import { WORKSTATION_ROUTE_CATALOG, workstationRouteWithQuery } from "@/lib/workspace";
import type {
  BooksBriefBreak, BooksBriefBreakChange, BooksBriefBreakCounts, BooksBriefCorrection, BooksBriefCorrectionKind,
  BooksBriefSectionState, OperatorBooksBrief
} from "@/types/operator-books-brief.types";

const DIFFERENCE_NOTE_ID = "today-books-brief-difference-note";
const LINK_CLASS = "font-medium text-primary underline-offset-4 hover:underline";

const BREAK_CHANGE_TEXT: Record<BooksBriefBreakChange, string> = {
  Opened: "Opened",
  Reopened: "Reopened",
  Resolved: "Resolved",
  Waived: "Waived; the difference may remain",
  Superseded: "Replaced by another case; the difference may remain",
  Dismissed: "Dismissed as not a real break"
};

const CORRECTION_TEXT: Record<BooksBriefCorrectionKind, string> = {
  PriorPeriodAdjustment: "Prior-period adjustment",
  Reversal: "Reversal",
  Rebook: "Rebook"
};

type BriefState = { status: "loading" } | { status: "failed" } | { status: "ready"; brief: OperatorBooksBrief };

/**
 * What changed in the books since the operator's last visit to Today. Closed by default and read only
 * once opened, so a normal load of Today makes no extra request. It never counts as attention.
 */
export function TodayBooksBrief({ since, fundAccountId }: { since: string; fundAccountId: string | null | undefined }) {
  const [opened, setOpened] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const [state, setState] = useState<BriefState>({ status: "loading" });

  useEffect(() => {
    if (!opened) return;
    const controller = new AbortController();
    setState({ status: "loading" });
    getOperatorBooksBrief(since, fundAccountId, { signal: controller.signal })
      .then((brief) => { if (!controller.signal.aborted) setState({ status: "ready", brief }); })
      .catch(() => { if (!controller.signal.aborted) setState({ status: "failed" }); });
    return () => controller.abort();
  }, [attempt, fundAccountId, opened, since]);

  return (
    <TechnicalDetails
      label={`What changed in your books since ${formatTimestamp(since)}`}
      data-testid="today-books-brief"
      onToggle={(event) => { if (event.currentTarget.open) setOpened(true); }}
    >
      {!opened || state.status === "loading" ? <p role="status" className="text-sm text-muted-foreground">Reading what changed…</p>
        : state.status === "failed" ? (
          <p role="alert" className="flex flex-wrap items-center gap-2 text-sm">
            What changed could not be read. This does not mean nothing changed.
            <Button type="button" size="sm" variant="outline" onClick={() => setAttempt((value) => value + 1)}>Retry</Button>
          </p>
        ) : <BriefBody brief={state.brief} onRetry={() => setAttempt((value) => value + 1)} />}
    </TechnicalDetails>
  );
}

function BriefBody({ brief, onRetry }: { brief: OperatorBooksBrief; onRetry: () => void }) {
  const { breaks, corrections } = brief;
  return (
    <div className="space-y-4 text-sm">
      <BriefPart title="Reconciliation breaks" state={breaks.state} reason={breaks.reason} rowCount={breaks.rows.length} hasMore={breaks.hasMore}
        total={breaks.counts ? describeBreakCounts(breaks.counts) : null} nothing={`No break opened or closed.${describeFoundAgain(breaks.counts)}`} onRetry={onRetry}
        noAccess="You do not have access to reconciliation breaks."
        note={breaks.rows.some((row) => row.difference) ? <span id={DIFFERENCE_NOTE_ID}>Amounts are the differences each source reported. </span> : null}>
        {breaks.rows.map((row) => <BreakRow key={`${row.runId}:${row.breakId}`} row={row} />)}
      </BriefPart>
      <BriefPart title="Corrections posted" state={corrections.state} reason={corrections.reason} rowCount={corrections.rows.length} hasMore={corrections.hasMore}
        total={corrections.count === null ? null : `Posted ${corrections.count}.`} nothing="No correction was posted." onRetry={onRetry}
        noAccess="You do not have access to the journal workbench."
        note="Prior-period adjustments, reversals and rebooks from the journal workbench only. Lending and automatic adjustments and consolidation eliminations are not included.">
        {corrections.rows.map((row) => <CorrectionRow key={row.journalEntryId} row={row} />)}
      </BriefPart>
      <p className="text-xs text-muted-foreground">
        As of {formatTimestamp(brief.asOf)}. Not listed here: changes in <Link className={LINK_CLASS} to={WORKSTATION_ROUTE_CATALOG.portfolioBrokerageSync}>account
        value</Link> and <Link className={LINK_CLASS} to={WORKSTATION_ROUTE_CATALOG.accountingPriceChanges}>posted prices that later changed</Link>.
      </p>
    </div>
  );
}

function BriefPart({ title, state, reason, rowCount, hasMore, total, nothing, noAccess, note, onRetry, children }: {
  title: string;
  state: BooksBriefSectionState;
  reason: string | null;
  rowCount: number;
  hasMore: boolean;
  /** Null when the part was not read completely, so no total can be stated. */
  total: string | null;
  nothing: string;
  noAccess: string;
  note: ReactNode;
  onRetry: () => void;
  children: ReactNode;
}) {
  const readable = state === "Read" || state === "Partial";
  return (
    <section aria-label={title} className="space-y-1">
      <h4 className="font-semibold">{title}</h4>
      {state === "NotPermitted" ? <p className="text-muted-foreground">{noAccess}</p> : null}
      {state === "Unavailable" ? (
        <p className="flex flex-wrap items-center gap-2 text-warning">
          This part could not be read. This does not mean nothing changed.
          <Button type="button" size="sm" variant="outline" aria-label={`Retry: ${title}`} onClick={onRetry}>Retry</Button>
        </p>
      ) : null}
      {state === "Partial" ? <p>{rowCount === 0 ? "None was found in what could be checked. " : ""}{reason ?? "This list is not complete."}</p> : null}
      {state === "Read" ? <p>{rowCount === 0 ? nothing : total}</p> : null}
      {readable && rowCount > 0 ? <ul aria-label={title} className="divide-y divide-border/70">{children}</ul> : null}
      {readable && hasMore ? <p className="text-xs text-muted-foreground">Only the latest {rowCount} are listed.</p> : null}
      {readable && note ? <p className="text-xs text-muted-foreground">{note}</p> : null}
    </section>
  );
}

function BreakRow({ row }: { row: BooksBriefBreak }) {
  const difference = knownAmount(row.difference?.valueExact, row.difference?.currency);
  const change = BREAK_CHANGE_TEXT[row.change];
  return (
    <li className="flex flex-wrap items-baseline justify-between gap-x-3 py-1.5">
      <span className="min-w-0">
        <Link className={LINK_CLASS} to={reconciliationBreakHref(row)}>{row.title}</Link>
        <span className="block text-xs text-muted-foreground">
          {row.alsoOpened ? `Opened, then ${change.charAt(0).toLowerCase()}${change.slice(1)}` : change} · {formatTimestamp(row.at)}
        </span>
      </span>
      {difference
        ? <FinancialValue value={difference.value} currency={difference.currency} signed conditionContextId={DIFFERENCE_NOTE_ID}
            decimals={Math.max(currencyMinorUnits(difference.currency), parseExactDecimal(difference.value)?.scale ?? 0)} />
        : <span className="text-xs text-muted-foreground">{AMOUNT_NOT_KNOWN}</span>}
    </li>
  );
}

function CorrectionRow({ row }: { row: BooksBriefCorrection }) {
  return (
    <li className="flex flex-wrap items-baseline justify-between gap-x-3 py-1.5">
      <span className="min-w-0">
        <Link className={LINK_CLASS} to={workstationRouteWithQuery("accountingJournalEntryDetail", {
          journalEntryId: row.journalEntryId, fundProfileId: row.fundProfileId, ledgerBookId: row.ledgerBookId
        })}>{CORRECTION_TEXT[row.kind]}</Link>
        <span className="block text-xs text-muted-foreground">Posted · {formatTimestamp(row.postedAt)}</span>
      </span>
      <TodayPaymentAmount amount={knownAmount(row.amount?.valueExact, row.amount?.currency)} />
    </li>
  );
}

function describeBreakCounts(counts: BooksBriefBreakCounts): string {
  const parts = ([
    ["opened", counts.opened], ["reopened", counts.reopened], ["resolved", counts.resolved], ["waived", counts.waived],
    ["replaced by another case", counts.superseded], ["dismissed", counts.dismissed]
  ] as const).filter(([, count]) => count > 0).map(([label, count]) => `${count} ${label}`);
  return `${parts.join(", ")}. Each break is counted once, by its latest change.${describeFoundAgain(counts)}`;
}

function describeFoundAgain(counts: BooksBriefBreakCounts | null): string {
  if (!counts || counts.foundAgain === 0) return "";
  return counts.foundAgain === 1
    ? " 1 earlier difference was found again and has a new case. It is not counted as opened."
    : ` ${counts.foundAgain} earlier differences were found again and have new cases. They are not counted as opened.`;
}
