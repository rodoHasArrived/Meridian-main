/**
 * Measured rows (bond purchases, loan repayments) and the balanced journal each one proposes. A fund's
 * own posting rules can be evaluated for a new row; nothing is created or posted from here.
 */
import { useEffect, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { previewAccountActivityJournal, type AccountActivityStage, type ActivityJournalPreview } from "@/lib/api/account-activity.api";
import { getLedgerBooks } from "@/lib/ledger-reports-api";
import { ErrorState, Field } from "@/screens/portfolio-exchange-shared";
import {
  buildJournalView,
  describeActivityError,
  journalEvaluationBlocker,
  measuredRows
} from "@/screens/portfolio-account-activity.view-model";
import type { HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";
import type { LedgerBook } from "@/types";

type JournalLine = ReturnType<typeof buildJournalView>["lines"][number];

const lineColumns: DenseDataTableColumn<JournalLine>[] = [
  { id: "account", label: "Account", rowHeader: true, render: (row) => <span className="font-mono">{row.accountPath}</span> },
  { id: "debit", label: "Debit", numeric: true, render: (row) => row.debitLabel },
  { id: "credit", label: "Credit", numeric: true, render: (row) => row.creditLabel },
  { id: "source", label: "Measured from", render: (row) => row.sourceLabel }
];

export function MeasuredJournalSection({ stage, retentionState }: { stage: AccountActivityStage; retentionState: string | null }) {
  const rows = measuredRows(stage);
  const [rowNumber, setRowNumber] = useState(rows[0]?.rowNumber ?? 0);
  const [books, setBooks] = useState<LedgerBook[] | null>(null);
  const [booksError, setBooksError] = useState(false);
  const [bookId, setBookId] = useState("");
  const [evaluated, setEvaluated] = useState<{ book: LedgerBook; preview: ActivityJournalPreview } | null>(null);
  const [error, setError] = useState<HoldingsMigrationErrorView | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    getLedgerBooks({ signal: controller.signal, allowDevelopmentFallback: false })
      .then((result) => { if (!controller.signal.aborted) setBooks(result); })
      .catch(() => { if (!controller.signal.aborted) setBooksError(true); });
    return () => controller.abort();
  }, []);

  const row = rows.find((candidate) => candidate.rowNumber === rowNumber) ?? rows[0];
  if (!row) return null;
  const proposal = buildJournalView(row.journalPreview);
  const result = evaluated ? buildJournalView(evaluated.preview) : null;
  const book = books?.find((candidate) => candidate.ledgerBookId === bookId) ?? null;
  const blocker = journalEvaluationBlocker(row, retentionState);
  const reset = () => { setEvaluated(null); setError(null); };

  const evaluate = async () => {
    if (!book) return;
    reset();
    setBusy(true);
    try {
      const preview = await previewAccountActivityJournal(stage.stageId, row.rowNumber, { fundProfileId: book.fundProfileId, ledgerBookId: book.ledgerBookId });
      setEvaluated({ book, preview });
    } catch (failure) {
      setError(describeActivityError(failure, "journal"));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Card>
      <CardHeader>
        <CardTitle>Measured journals</CardTitle>
        <CardDescription>
          These rows state each amount separately, so each one proposes a journal built only from the file&apos;s own measurements. Check a
          new row against a book&apos;s posting rules before retaining the file. Nothing here creates or posts a journal.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <div className="flex flex-wrap items-end gap-3">
          <div className="flex min-w-[16rem] flex-col gap-1.5">
            <Label htmlFor="activity-journal-row">Transaction</Label>
            <Select id="activity-journal-row" value={String(row.rowNumber)} disabled={busy} onChange={(event) => { setRowNumber(Number(event.target.value)); reset(); }}>
              {rows.map((candidate) => (
                <option key={candidate.rowNumber} value={candidate.rowNumber}>
                  {`${candidate.sourceTransactionId ?? `Row ${candidate.rowNumber}`} · ${buildJournalView(candidate.journalPreview).title}`}
                </option>
              ))}
            </Select>
          </div>
          <div className="flex min-w-[16rem] flex-col gap-1.5">
            <Label htmlFor="activity-journal-book">Ledger book</Label>
            <Select id="activity-journal-book" value={bookId} placeholder={books?.length === 0 ? "No ledger books in this scope" : "Choose a book"}
              disabled={busy || !books?.length} onChange={(event) => { setBookId(event.target.value); reset(); }}>
              {(books ?? []).map((candidate) => <option key={candidate.ledgerBookId} value={candidate.ledgerBookId}>{candidate.displayName}</option>)}
            </Select>
          </div>
          <Button size="sm" variant="outline" onClick={() => void evaluate()} busy={busy} busyLabel="Evaluating…"
            disabled={Boolean(blocker) || !book} disabledReason={blocker ?? "Choose a ledger book first."}>
            Evaluate posting rules
          </Button>
        </div>
        {blocker ? <p className="text-xs text-muted-foreground">{blocker}</p> : null}
        {booksError ? <StatusBanner tone="warning" title="Ledger books could not be loaded" detail="Posting rules cannot be evaluated. The file's own proposal is still shown." /> : null}
        {error ? <ErrorState error={error} /> : null}

        {proposal.reviewReason ? (
          <StatusBanner
            tone={row.classification === "Unchanged" ? "info" : "warning"}
            title={row.classification === "Unchanged" ? "No new journal for this transaction" : "This row needs review before it can propose a journal"}
            detail={proposal.reviewReason}
          />
        ) : (
          <DenseDataTable ariaLabel="Journal proposed by the file" caption={`${proposal.title}: proposed from the file's measurements`}
            rows={proposal.lines} getRowId={(line) => line.id} emptyText="The file proposes no journal lines." columns={lineColumns} />
        )}
        <dl><Field label="Cash not explained by the measurements">{proposal.differenceLabel}</Field></dl>

        {result && evaluated ? (
          <section aria-label="Posting rule result" className="flex flex-col gap-3">
            {result.reviewReason ? (
              <StatusBanner tone="warning" title={`${evaluated.book.displayName} cannot post this transaction yet`}
                detail={`${result.reviewReason}${result.ruleId === "unresolved" ? " No posting rule matched." : ` Rule ${result.ruleId}.`}`} />
            ) : (
              <DenseDataTable ariaLabel="Journal under the book's posting rules" caption={`${evaluated.book.displayName}: rule ${result.ruleId}`}
                rows={result.lines} getRowId={(line) => line.id} emptyText="The rule generated no lines." columns={lineColumns} />
            )}
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}
