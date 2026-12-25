import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { LocalDateText } from "@/components/ui/local-date-text";
import { StatusBanner } from "@/components/ui/status-banner";
import { getCorporateActionSourceProposalImpact } from "@/lib/api/corporate-action-impact.api";
import { describeApiError, isApiError } from "@/lib/api-errors";
import { formatCurrencyAmount, formatQuantity } from "@/lib/format";
import { workstationRouteWithQuery } from "@/lib/workspace";
import type { CorporateAction } from "@/types";
import type { CorporateActionImpactJournal, CorporateActionImpactLot, CorporateActionImpactPreview } from "@/types/workstation-corporate-actions";

const UNKNOWN = "Unknown";

type ImpactState =
  | { status: "loading" }
  | { status: "failed"; message: string; canRetry: boolean }
  | { status: "ready"; preview: CorporateActionImpactPreview };

const LINK_REASONS: Readonly<Record<string, string>> = {
  DividendPosting: "Automated dividend entry",
  ProcessingCase: "Posted by a case",
  FollowsLinkedJournal: "Reverses or adjusts a linked entry",
  SecurityOnLine: "Same security",
  SymbolOnly: "Same ticker only"
};

const lotColumns: DenseDataTableColumn<CorporateActionImpactLot>[] = [
  { id: "book", label: "Book", render: (lot) => lot.bookName },
  { id: "lot", label: "Lot", rowHeader: true, className: "font-mono", render: (lot) => lot.lotId },
  { id: "side", label: "Side", render: (lot) => lot.side },
  { id: "quantity", label: "Open quantity", numeric: true, render: (lot) => `${formatQuantity(lot.openQuantity, { maxDecimals: 12 })}${lot.quantityBasis === "Face" ? " face" : ""}` },
  { id: "cost", label: "Cost", numeric: true, render: (lot) => formatCurrencyAmount(lot.costBasis, lot.currency, { showCode: true, fallback: UNKNOWN }) },
  { id: "held", label: "Held on", render: (lot) => <LocalDateText value={lot.holdingDate} /> }
];

const journalColumns: DenseDataTableColumn<CorporateActionImpactJournal>[] = [
  { id: "date", label: "Date", render: (journal) => <LocalDateText value={journal.accountingDate} /> },
  {
    id: "description",
    label: "Description",
    rowHeader: true,
    render: (journal) => (
      <Link
        className="underline underline-offset-4"
        target="_blank"
        rel="noreferrer"
        to={workstationRouteWithQuery("accountingJournalEntryDetail", { journalEntryId: journal.journalEntryId, periodId: journal.periodId })}
      >
        {journal.description}
        <span className="sr-only"> (opens in a new tab)</span>
      </Link>
    )
  },
  { id: "book", label: "Book", render: (journal) => journal.bookName },
  { id: "period", label: "Period", render: (journal) => `${journal.periodLabel ?? UNKNOWN} · ${journal.periodStatus ?? "Status unknown"}` },
  { id: "debits", label: "Debits", numeric: true, render: (journal) => formatCurrencyAmount(journal.totalDebits, journal.currency, { showCode: true, fallback: UNKNOWN }) },
  {
    id: "link",
    label: "Link to this action",
    render: (journal) => (
      <span className="block">
        <Badge variant={journal.link === "RecordedLink" ? "outline" : "warning"}>
          {journal.link === "RecordedLink" ? "Recorded link" : "No recorded link: check"}
        </Badge>
        <span className="mt-0.5 block text-xs text-muted-foreground">{LINK_REASONS[journal.linkReason] ?? UNKNOWN}</span>
      </span>
    )
  }
];

function describeTerms(action: CorporateAction): string {
  if (action.dividendPerShare !== null) return `${action.dividendPerShare} ${action.currency ?? "(currency unknown)"}`;
  const ratio = action.splitRatio ?? action.exchangeRatio ?? action.distributionRatio ?? action.rightsPerShare;
  if (ratio !== null) return `ratio ${ratio}`;
  return "other terms not shown";
}

function ActionSummary({ action }: { action: CorporateAction }) {
  return (
    <>
      {action.eventType}, ex <LocalDateText value={action.exDate} />, {describeTerms(action)}
      {action.lifecycleState === "Cancelled" ? ", cancelled" : null}
    </>
  );
}

function DateList({ dates }: { dates: string[] }) {
  return <>{dates.map((date, index) => <span key={date}>{index > 0 ? " and " : null}<LocalDateText value={date} /></span>)}</>;
}

function RowLimit({ shown, total, what }: { shown: number; total: number; what: string }) {
  return shown < total
    ? <p className="text-xs text-muted-foreground">Showing the first {shown} of {total} {what}.</p>
    : null;
}

function Findings({ preview }: { preview: CorporateActionImpactPreview }) {
  if (preview.searchedBookCount === 0) {
    return <p className="text-sm">No books were searched, so affected lots and journals are unknown.</p>;
  }
  const partly = preview.isReadComplete ? "" : " that could be read";
  return (
    <>
      <div className="space-y-2">
        <h4 className="text-sm font-semibold">Lots held before the ex-date ({preview.lotCount})</h4>
        {preview.lots.length > 0 ? (
          <DenseDataTable ariaLabel="Lots held before the ex-date" emptyText="No lots were found." columns={lotColumns} rows={preview.lots}
            getRowId={(lot) => `${lot.taxLotRecordId}:${lot.holdingDate}`} />
        ) : (
          <p className="text-sm">No lots were found in your books{partly} on <DateList dates={preview.holdingDates} />.</p>
        )}
        <RowLimit shown={preview.lots.length} total={preview.lotCount} what="lots" />
      </div>
      {preview.isCorrection && preview.journalsFrom ? (
        <div className="space-y-2">
          <h4 className="text-sm font-semibold">
            Posted journals in this security since <LocalDateText value={preview.journalsFrom} /> ({preview.journalCount})
          </h4>
          {preview.journals.length > 0 ? (
            <DenseDataTable ariaLabel="Posted journals in this security" emptyText="No journals were found." columns={journalColumns} rows={preview.journals}
              getRowId={(journal) => journal.journalEntryId} />
          ) : (
            <p className="text-sm">No journals were found in your books{partly}.</p>
          )}
          <RowLimit shown={preview.journals.length} total={preview.journalCount} what="journals" />
        </div>
      ) : (
        <p className="text-sm">This is a new action, so earlier journals are not listed.</p>
      )}
    </>
  );
}

function PreviewBody({ preview }: { preview: CorporateActionImpactPreview }) {
  return (
    <>
      {preview.supersededAction ? (
        <dl className="grid gap-2 text-xs sm:grid-cols-2">
          <div><dt className="text-muted-foreground">Replaces</dt><dd className="font-medium"><ActionSummary action={preview.supersededAction} /></dd></div>
          <div><dt className="text-muted-foreground">Proposed</dt><dd className="font-medium"><ActionSummary action={preview.proposedAction} /></dd></div>
        </dl>
      ) : null}
      {preview.issues.length > 0 ? (
        <StatusBanner
          role="status"
          tone="warning"
          title={preview.isReadComplete ? "Check these points" : "This list is incomplete"}
          detail={<ul className="list-disc pl-4">{preview.issues.map((issue) => <li key={`${issue.code}:${issue.ledgerBookId ?? ""}`}>{issue.message}</li>)}</ul>}
        />
      ) : null}
      {preview.isCorrection && !preview.supersededAction
        ? <p className="text-sm">Affected lots and journals are unknown.</p>
        : <Findings preview={preview} />}
      <p className="text-xs leading-5 text-muted-foreground">
        Accepting changes no lot and no journal. Only books your company owns and you can read are included.
        {preview.isCorrection ? " Meridian cannot prove this list is complete: manual and imported entries do not record the corporate action, and entries with no security on any line cannot be found. A journal posted by a corporate-action case is listed whatever its date." : null}
      </p>
    </>
  );
}

export interface CorporateActionImpactSectionProps {
  proposalId: string;
  /** The version the operator is about to accept. A preview of any other version is not shown. */
  proposalVersion: number;
}

/**
 * What accepting a proposal could affect. It is information only: a failed read never blocks
 * acceptance, and the server checks stay the authority. Mount it with a key of the proposal and
 * version, so one proposal's answer can never appear under another.
 */
export function CorporateActionImpactSection({ proposalId, proposalVersion }: CorporateActionImpactSectionProps) {
  const [state, setState] = useState<ImpactState>({ status: "loading" });
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    getCorporateActionSourceProposalImpact(proposalId, { signal: controller.signal })
      .then((preview) => {
        if (controller.signal.aborted) return;
        setState(preview.proposalId.toLowerCase() === proposalId.toLowerCase() && preview.proposalVersion === proposalVersion
          ? { status: "ready", preview }
          : { status: "failed", message: "This proposal changed after the queue was loaded. Close this window and refresh the queue.", canRetry: false });
      })
      .catch((error: unknown) => {
        if (controller.signal.aborted) return;
        const denied = isApiError(error) && error.status === 403;
        setState({
          status: "failed",
          message: denied
            ? "You need ledger report access to see affected lots and journals."
            : describeApiError(error, "Affected lots and journals could not be read.").summary,
          canRetry: !denied
        });
      });
    return () => controller.abort();
  }, [attempt, proposalId, proposalVersion]);

  const incomplete = state.status === "failed" || (state.status === "ready" && !state.preview.isReadComplete);
  return (
    <section className="mt-3 space-y-3 rounded-sm border border-border p-3" aria-labelledby="corporate-action-impact-title">
      <h3 id="corporate-action-impact-title" className="flex items-center gap-2 text-sm font-semibold">
        What this could affect
        {incomplete ? <Badge variant="warning">{state.status === "failed" ? UNKNOWN : "Incomplete"}</Badge> : null}
      </h3>
      {state.status === "loading" ? <p className="text-sm text-muted-foreground" role="status">Reading lots and journals…</p> : null}
      {state.status === "failed" ? (
        <>
          <StatusBanner role="status" tone="warning" title="Affected lots and journals are unknown" detail={state.message} />
          {state.canRetry ? (
            <Button type="button" size="sm" variant="outline" onClick={() => { setState({ status: "loading" }); setAttempt(attempt + 1); }}>Retry</Button>
          ) : null}
        </>
      ) : null}
      {state.status === "ready" ? <PreviewBody preview={state.preview} /> : null}
    </section>
  );
}
