import { useEffect, useId, useMemo, useState } from "react";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { FormRow } from "@/components/ui/form";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { formatTaxDecimal } from "@/lib/ledger-tax-results-format";
import type { ApiRequestOptions } from "@/lib/api";
import {
  basisEventsAwaitingPosting,
  getLedgerBasisReconciliation,
  type LedgerBasisDifferenceKind,
  type LedgerBasisBridgeSection,
  type LedgerBasisBridgeSectionKind,
  type LedgerBasisReconciliation,
  type LedgerBasisReconciliationBook,
  type LedgerBasisReconciliationLine,
  type LedgerBasisReconciliationQuery
} from "@/lib/ledger-basis-reconciliation-api";
import { accountingBasisDisplayName } from "@/screens/accounting-screen.basis-bridge.view-model";
import type { AccountingBasisKind, LedgerBook } from "@/types";

type ReconciliationService = (query: LedgerBasisReconciliationQuery, options?: ApiRequestOptions) => Promise<LedgerBasisReconciliation>;

const SECTION_LABELS: Record<LedgerBasisBridgeSectionKind, string> = {
  Assets: "Assets", Liabilities: "Liabilities", Equity: "Equity", Revenue: "Revenue", Expenses: "Expenses", NetAssets: "Net assets"
};

const KIND_LABELS: Record<LedgerBasisDifferenceKind, string> = {
  Measurement: "Measurement", Classification: "Classification", RecognitionOrTiming: "Recognition/timing",
  NotRecognized: "Not in declared policy", AwaitingPosting: "Awaiting posting", PeriodClose: "Period close", Unattributed: "Unexplained"
};

function basisLabel(basis: string): string {
  return accountingBasisDisplayName(basis as AccountingBasisKind);
}

function amount(value: string): string {
  const formatted = formatTaxDecimal(value, 2);
  return formatted.startsWith("-") ? `(${formatted.slice(1)})` : formatted;
}

/** Books another book of this entity can be compared with: same fund profile and fund-structure node, different book. */
export function basisReconciliationCandidates(book: LedgerBook | null, books: readonly LedgerBook[]): LedgerBook[] {
  if (!book) return [];
  const same = (left: string | undefined, right: string | undefined) => (left ?? "").toLowerCase() === (right ?? "").toLowerCase();
  return books.filter((candidate) => !same(candidate.ledgerBookId, book.ledgerBookId)
    && candidate.fundProfileId === book.fundProfileId && same(candidate.fundStructureNodeId, book.fundStructureNodeId));
}

function BookIdentity({ role, book }: { role: string; book: LedgerBasisReconciliationBook }) {
  const posted = book.postedPolicies.length === 0
    ? "no postings by the cutoff"
    : book.postedPolicies.map((policy) => `${policy.accountingPolicyId} ${policy.accountingPolicyVersion} (${policy.journalCount} journal${policy.journalCount === 1 ? "" : "s"})`).join(", ");
  return (
    <div>
      <dt className="text-xs text-muted-foreground">{role}</dt>
      <dd className="text-sm">
        <span className="font-medium">{book.displayName}</span> · {basisLabel(book.accountingBasis)} basis · {book.baseCurrency}
        <span className="block text-xs text-muted-foreground">Current policy {book.accountingPolicyId} {book.accountingPolicyVersion}. Postings made under: {posted}.</span>
      </dd>
    </div>
  );
}

/**
 * Reconciles the selected ledger book with another book of the same entity (for example its GAAP
 * or Tax book). Every figure comes from the server's retained-posting reconciliation; the panel
 * never subtracts one book from another itself and never presents the books as required to agree.
 */
export function AccountingBasisReconciliation({ book, books, enabled = true, service = getLedgerBasisReconciliation }: {
  book: LedgerBook | null;
  books: readonly LedgerBook[];
  enabled?: boolean;
  service?: ReconciliationService;
}) {
  const id = useId();
  const [show, setShow] = useState(false);
  const [comparisonBookId, setComparisonBookId] = useState("");
  const [reload, setReload] = useState(0);
  const candidates = useMemo(() => basisReconciliationCandidates(book, books), [book, books]);
  const selected = candidates.find((candidate) => candidate.ledgerBookId === comparisonBookId) ?? null;
  const bookId = book?.ledgerBookId ?? null;
  const key = JSON.stringify({ bookId, comparison: selected?.ledgerBookId ?? null, show, enabled, reload });
  const [state, setState] = useState<{ key: string; result?: LedgerBasisReconciliation; error?: string }>({ key: "" });

  useEffect(() => {
    if (!show || !enabled || !bookId || !selected) { setState({ key }); return; }
    const controller = new AbortController();
    setState({ key });
    service({ bookId, comparisonBookId: selected.ledgerBookId }, { signal: controller.signal, allowDevelopmentFallback: false })
      .then((result) => { if (!controller.signal.aborted) setState({ key, result }); })
      .catch((failure: unknown) => { if (!controller.signal.aborted) setState({ key, error: failure instanceof Error ? failure.message : "The reconciliation could not be loaded." }); });
    return () => controller.abort();
  }, [key, show, enabled, bookId, selected, service]);

  const current = state.key === key ? state : null;
  const result = current?.result;
  const currency = result?.functionalCurrency ?? "";
  const awaiting = useMemo(() => result ? basisEventsAwaitingPosting(result) : [], [result]);
  const outsidePolicy = useMemo(() => [...new Set((result?.lines ?? []).flatMap((line) => line.attributions)
    .filter((attribution) => attribution.kind === "NotRecognized").map((attribution) => attribution.eventType ?? "Event"))].sort(), [result]);

  return (
    <section aria-label="Cross-basis reconciliation" className="min-w-0 max-w-full space-y-3 [contain:inline-size]">
      <Button variant="outline" size="sm" aria-pressed={show} onClick={() => setShow((value) => !value)}>Compare with another book</Button>
      {show ? <>
        <p className="text-xs text-muted-foreground">
          This comparison uses all retained postings through the server read time, regardless of the trial balance period selected above.
          Differences are attributed to the
          economic events both books retained; anything without an event identity stays an unexplained residual. The books
          are not expected to agree.
        </p>
        {!enabled || !book ? <p role="status" className="text-sm">Choose an available posted book before comparing.</p>
          : candidates.length === 0 ? <p role="status" className="text-sm">No other ledger book is kept for this entity. A second accounting basis is a separate book; none is inferred.</p>
          : <FormRow label="Comparison book" labelFor={id}>
            <Select id={id} value={comparisonBookId} onChange={(event) => setComparisonBookId(event.target.value)}>
              <option value="">Choose a book of this entity</option>
              {candidates.map((candidate) => <option key={candidate.ledgerBookId} value={candidate.ledgerBookId}>
                {candidate.displayName || candidate.ledgerBookId} · {basisLabel(candidate.accountingBasis)} · {candidate.baseCurrency}
              </option>)}
            </Select>
          </FormRow>}
        {!book || !selected || !enabled ? null
          : current?.error ? <StatusBanner role="alert" tone="warning" title="Reconciliation unavailable"
            detail={<>{current.error} <Button variant="outline" size="sm" onClick={() => setReload((value) => value + 1)}>Retry reconciliation</Button></>} />
          : !result ? <p role="status" className="text-sm">Reading both books' retained postings…</p>
          : result.status === "Incompatible" || result.status === "Unavailable"
            ? <StatusBanner tone="warning" title={result.status === "Incompatible" ? "Books not comparable" : "Reconciliation unavailable"}
              detail={`${result.reason ?? "The books could not be compared."} No figures are shown.`} />
            : <>
              <dl className="grid gap-2 md:grid-cols-2">
                <BookIdentity role="This book" book={result.primary} />
                <BookIdentity role="Comparison book" book={result.comparison} />
              </dl>
              {result.status === "UnexplainedResidual"
                ? <StatusBanner tone="warning" title="Unexplained residual" detail={`${result.reason ?? "Some differences have no economic-event identity."} ${result.accountsWithUnexplainedResidual} account(s) carry a residual; it is shown, not forced to zero.`} />
                : awaiting.length > 0 ? null
                : <StatusBanner tone="success" title="Every difference attributed" detail={`${result.accountsWithDifference} account(s) differ; each difference is attributed to a retained economic event or to a period close.`} />}
              {awaiting.length > 0 ? <StatusBanner tone="warning" title="Postings missing from a book"
                detail={<>
                  A book's own policy declaration requires these events, but the book does not carry them. Post them there, or correct the other book.
                  <ul className="mt-1 list-disc pl-5">
                    {awaiting.map((event) => <li key={event.key}>
                      {event.eventType ?? "Event"}{event.accountingDate ? ` on ${event.accountingDate}` : ""}: missing from {result[event.missingFrom].displayName}.
                      {" "}Posted in the other book by {event.journalEntryIds.join(", ")}.
                    </li>)}
                  </ul>
                </>} /> : null}
              {outsidePolicy.length > 0 ? <StatusBanner tone="info" title="Confirm events left out of a book's policy"
                detail={`${outsidePolicy.join(", ")}: posted in one book, and not named in the other book's policy declaration. Confirm the omission is intended; if it is not, that book is missing a posting.`} /> : null}
              <DenseDataTable<LedgerBasisBridgeSection> rows={result.bridge} getRowId={(section) => section.section} maxVisibleRows={null}
                ariaLabel="Cross-basis statement bridge"
                caption={`${basisLabel(result.primary.accountingBasis)} to ${basisLabel(result.comparison.accountingBasis)} bridge · ${currency} · as of ${result.asOf}`}
                emptyText="Neither book has postings by the cutoff."
                columns={[
                  { id: "section", label: "Section", rowHeader: true, render: (section) => SECTION_LABELS[section.section] },
                  { id: "primary", label: "This book", numeric: true, render: (section) => amount(section.primaryTotal) },
                  { id: "measurement", label: "Measurement", numeric: true, render: (section) => amount(section.measurement) },
                  { id: "classification", label: "Classification", numeric: true, render: (section) => amount(section.classification) },
                  { id: "timing", label: "Recognition or timing", numeric: true, render: (section) => amount(section.recognitionOrTiming) },
                  { id: "not-recognized", label: "Not in declared policy", numeric: true, render: (section) => amount(section.notRecognized) },
                  { id: "awaiting", label: "Awaiting posting", numeric: true, render: (section) => amount(section.awaitingPosting) },
                  { id: "period-close", label: "Period close", numeric: true, render: (section) => amount(section.periodClose) },
                  { id: "residual", label: "Unexplained", numeric: true, render: (section) => amount(section.unexplainedResidual) },
                  { id: "comparison", label: "Comparison book", numeric: true, render: (section) => amount(section.comparisonTotal) }
                ]} />
              <p className="text-xs text-muted-foreground">
                When only one book carries an event, the other book's declared policy decides the column: not in declared policy
                if its policy leaves the event out, awaiting posting if its policy requires it. Recognition or timing means there is
                no declaration that settles it, so neither is assumed. Period close is one book's closing entries moving income
                into equity; it never changes net assets.
              </p>
              <TableWorkbench<LedgerBasisReconciliationLine> workbenchId="accounting-basis-reconciliation" sourceKey={key}
                sourceDescription={`${result.primary.displayName} vs ${result.comparison.displayName} · ${currency} · as of ${result.asOf} · content ${result.contentHash ?? ""}`}
                exportContext={{ "Ledger book": result.primary.ledgerBookId, "Comparison book": result.comparison.ledgerBookId,
                  Basis: result.primary.accountingBasis, "Comparison basis": result.comparison.accountingBasis, Currency: currency,
                  "As of": result.asOf, Methodology: result.methodology, "Content hash": result.contentHash ?? "" }}
                completePopulation getSearchText={(line) => `${accountLabel(line)} ${line.accountType}`}
                ariaLabel="Cross-basis account reconciliation" rows={result.lines}
                getRowId={(line) => [line.accountName, line.accountType, line.financialAccountId ?? "", line.securityId ?? "", line.symbol ?? ""].join("|")}
                emptyText="Neither book has postings by the cutoff."
                columns={[
                  { id: "account", label: "Account", render: accountLabel, exportValue: accountLabel },
                  { id: "type", label: "Type", render: (line) => line.accountType, exportValue: (line) => line.accountType },
                  { id: "primary", label: `This book · ${currency}`, align: "right", className: "tabular-nums", render: (line) => line.postedInPrimary ? amount(line.primaryBalance) : "Not posted", exportType: "decimal", exportValue: (line) => line.primaryBalance },
                  { id: "comparison", label: `Comparison · ${currency}`, align: "right", className: "tabular-nums", render: (line) => line.postedInComparison ? amount(line.comparisonBalance) : "Not posted", exportType: "decimal", exportValue: (line) => line.comparisonBalance },
                  { id: "difference", label: "Difference", align: "right", className: "tabular-nums", render: (line) => amount(line.difference), exportType: "decimal", exportValue: (line) => line.difference },
                  { id: "explained", label: "Attributed", render: (line) => line.attributions.filter((a) => a.kind !== "Unattributed").map((a) => `${KIND_LABELS[a.kind]} ${amount(a.difference)}`).join("; ") || "No attributed difference",
                    exportValue: (line) => line.explained },
                  { id: "residual", label: "Unexplained", align: "right", className: "tabular-nums", render: (line) => amount(line.unexplainedResidual), exportType: "decimal", exportValue: (line) => line.unexplainedResidual }
                ]} />
              <TechnicalDetails label="Reconciliation source">
                <dl className="space-y-2 text-xs">
                  <div><dt>Methodology</dt><dd>{result.methodology}</dd></div>
                  <div><dt>Content hash</dt><dd className="break-all font-mono">{result.contentHash}</dd></div>
                  <div><dt>Journals read</dt><dd>{result.primary.journalCount} in this book · {result.comparison.journalCount} in the comparison book</dd></div>
                  <div><dt>Shared economic events</dt><dd>{result.economicEvents?.filter(event => event.postedInPrimary && event.postedInComparison).length ?? 0}</dd></div>
                </dl>
              </TechnicalDetails>
            </>}
      </> : null}
    </section>
  );
}

function accountLabel(line: LedgerBasisReconciliationLine) {
  return [line.accountName, line.symbol, line.securityId, line.financialAccountId].filter(Boolean).join(" · ");
}
