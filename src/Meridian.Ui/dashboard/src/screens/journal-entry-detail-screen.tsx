import { JournalExecutionLineage } from "@/components/meridian/journal-execution-lineage";
import { DetailFieldItem } from "@/components/meridian/detail-pane";
import { useEffect, useState } from "react";
import { Link, useLocation, useNavigate, useSearchParams } from "react-router-dom";
import { formatUtcDate } from "@/lib/format";
import { LedgerTable, type LedgerRow } from "@/components/accounting/LedgerTable";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ScreenLayout } from "@/components/ui/screen-layout";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { getManualJournalEntryWorkbench, getRunLedgerJournal } from "@/lib/api";
import { getLedgerBooks, getLedgerPeriodJournalEntries } from "@/lib/ledger-reports-api";
import { JournalCorrectionPanel } from "@/screens/reporting-financial-correction";
import { JournalEntryPostingRule } from "@/screens/journal-entry-posting-rule";
import { JournalEntryTaxResults } from "@/screens/journal-entry-tax-results";
import { evidenceWorkbenchPath, WORKSTATION_ROUTE_CATALOG, workstationRouteWithQuery } from "@/lib/workspace";
import { readPostedExplanationReturn, POSTED_EXPLANATION_RETURN_PARAM } from "@/lib/posted-explanation-navigation";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import {
  buildJournalEntryDetailViewState,
  journalSummaryAmount,
  type JournalEntryDetailSourceKind
} from "@/screens/journal-entry-detail-screen.view-model";
import type { LedgerJournalLine, LedgerPostedJournalEntry, ManualJournalEntryDraft } from "@/types";
import { cn } from "@/lib/utils";
import { usesTrackedCaps } from "@/design-system/label-case";

const JOURNAL_ENTRY_SOURCE_LABELS: Record<JournalEntryDetailSourceKind, string> = {
  "manual-draft": "Manual journal workbench",
  "posted-journal": "Posted journal",
  "run-summary": "Run ledger summary",
  none: "Unknown"
};

export function JournalEntryDetailScreen() {
  const [searchParams] = useSearchParams();
  // Reset evidence before children can read a previous book under the new URL.
  const scope = ["journalEntryId", "periodId", "ledgerBookId", "fundProfileId", "runId", "correctionSourceRun"].map(key => searchParams.get(key));
  return <ScopedJournalEntryDetail key={JSON.stringify(scope)} searchParams={searchParams} />;
}

function journalIdKey(value: string): string {
  return /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(value) ? value.toLowerCase() : value;
}

function validPostingLines(entry: LedgerPostedJournalEntry) {
  if (!Array.isArray(entry.lines) || !entry.lines.length) return false;
  const ids = new Set<string>();
  for (const line of entry.lines) {
    if (!line?.entryId || ids.has(journalIdKey(line.entryId)) || journalIdKey(line.journalEntryId) !== journalIdKey(entry.journalEntryId)
      || !Number.isFinite(line.debit) || !Number.isFinite(line.credit)
      || line.debit < 0 || line.credit < 0 || (line.debit > 0 && line.credit > 0)) return false;
    ids.add(journalIdKey(line.entryId));
  }
  return true;
}

function ScopedJournalEntryDetail({ searchParams }: { searchParams: URLSearchParams }) {
  const journalEntryId = searchParams.get("journalEntryId") ?? "";
  const runId = searchParams.get("runId");
  // Trial Balance links posted entries with ?periodId=. Those live in the governed journal, not
  // in the manual workbench and not in any strategy run, so without this the fund's own postings
  // were the one kind of entry this screen could not open.
  const periodId = searchParams.get("periodId");
  const fundProfileId = searchParams.get("fundProfileId");
  const ledgerBookId = searchParams.get("ledgerBookId");
  const comparisonReturn = readPostedExplanationReturn(searchParams.get(POSTED_EXPLANATION_RETURN_PARAM), ledgerBookId);
  const location = useLocation();
  const navigate = useNavigate();
  const comparisonReturnNotice = searchParams.get("returnTo") === WORKSTATION_ROUTE_CATALOG.tradingOrders ?
    <Button asChild variant="outline" size="sm">
      <Link to={workstationRouteWithQuery("tradingOrders", {
        orderId: searchParams.get("orderId"), attemptId: searchParams.get("attemptId")
      })} onClick={event => {
        if (location.state?.fromTradeJournal && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey) {
          event.preventDefault();
          navigate(-1);
        }
      }}>Return to trade journal</Link>
    </Button> : comparisonReturn ? <StatusBanner tone="info" title="Posted change investigation"
    detail={<>This comparison is pinned to {formatDateTimeLabel(comparisonReturn.asOf)}. Journal proof evaluates currently retained evidence separately; it does not certify historical evidence at that cutoff. <Button asChild variant="outline" size="sm"><Link to={comparisonReturn.href}>Return to posted change</Link></Button></>} /> : null;

  const [draft, setDraft] = useState<ManualJournalEntryDraft | null>(null);
  const [journalLine, setJournalLine] = useState<LedgerJournalLine | null>(null);
  const [postedEntry, setPostedEntry] = useState<LedgerPostedJournalEntry | null>(null);
  // Posted amounts are in the ledger book's base currency, which the posted payload does not
  // carry — only its ledgerBookId. Resolved from the books list so a EUR or GBP book is not
  // labelled in dollars.
  const [postedCurrency, setPostedCurrency] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [errorText, setErrorText] = useState<string | null>(null);
  const [reloadVersion, setReloadVersion] = useState(0);

  useEffect(() => {
    if (!journalEntryId) {
      setDraft(null);
      setJournalLine(null);
      setPostedEntry(null);
      setPostedCurrency(null);
      setErrorText(null);
      setLoading(false);
      return;
    }

    let cancelled = false;
    setLoading(true);
    setErrorText(null);
    // These three sources are mutually exclusive. Clearing only on an empty id or an error left a
    // previous period's posting on screen when the same mounted route moved to a run-scoped
    // entry, and buildJournalEntryDetailViewState prefers postedEntry.
    setDraft(null);
    setJournalLine(null);
    setPostedEntry(null);
    setPostedCurrency(null);

    // A period scope means the governed journal is the authority. Nesting it inside the
    // manual-workbench continuation meant an unavailable or forbidden workbench reported the
    // posted entry as unavailable without ever asking the period route.
    if (periodId) {
      getLedgerPeriodJournalEntries(periodId, {}, { allowDevelopmentFallback: false })
        .then((entries) => {
          if (cancelled) return;
          const matches = entries.filter(entry => entry && journalIdKey(entry.journalEntryId) === journalIdKey(journalEntryId));
          const matched = matches[0];
          // Period totals are derived from the returned lines. An empty or foreign posting
          // cannot stand in for a strategy summary or authorize a tax evidence lookup.
          if (matched && (matches.length !== 1 || journalIdKey(matched.periodId) !== journalIdKey(periodId)
            || !matched.ledgerBookId?.trim() || (ledgerBookId && journalIdKey(matched.ledgerBookId) !== journalIdKey(ledgerBookId))
            || !validPostingLines(matched))) {
            setErrorText("The posted entry is incomplete or does not match the requested book and period. No posting detail is shown.");
            return;
          }
          setPostedEntry(matched ?? null);

          // Fire-and-forget, deliberately not returned into this chain. The currency only decides
          // how the amounts are labelled, so awaiting it here would hold `loading` — and therefore
          // every piece of posting detail already in hand — behind a books request that may be
          // slow or never settle.
          const bookId = matched?.ledgerBookId;
          if (bookId) {
            void getLedgerBooks({ allowDevelopmentFallback: false })
              .then((books) => {
                if (cancelled) return;
                const matchingBooks = books.filter(book => journalIdKey(book.ledgerBookId) === journalIdKey(bookId));
                const code = matchingBooks.length === 1 ? matchingBooks[0].baseCurrency : null;
                setPostedCurrency(typeof code === "string" && /^[a-z]{3}$/i.test(code.trim()) ? code : null);
              })
              .catch(() => undefined);
          }
        })
        .catch(() => {
          if (!cancelled) {
            setErrorText("The posted journal for this period could not be loaded. No posting detail is shown until the source responds.");
          }
        })
        .finally(() => {
          if (!cancelled) {
            setLoading(false);
          }
        });

      return () => {
        cancelled = true;
      };
    }

    // Unlike periodId, runId does not choose the source: a manual draft is routinely reached with
    // a runId on the query for the "Back to Run Ledger" link, and the draft is still the record.
    // So the workbench is asked first and a matching draft still wins. What must not happen is the
    // workbench deciding the whole screen when it refuses: it authorizes on the manual-journal
    // permissions, a ViewStrategies-only operator is refused there, and the run journal route does
    // authorize them. Treating that refusal as "no draft" rather than as fatal lets the run lookup
    // below answer for exactly those operators, who previously saw an unavailable-workbench error
    // for a run journal they could in fact read.
    let workbenchUnavailable = false;

    getManualJournalEntryWorkbench(fundProfileId && ledgerBookId ? { fundProfileId, ledgerBookId, journalEntryId } : {}, { allowDevelopmentFallback: false })
      .then((workbench) => workbench.drafts.find((candidate) => candidate.journalEntryId === journalEntryId) ?? null)
      .catch(() => {
        workbenchUnavailable = true;
        return null;
      })
      .then((matchedDraft) => {
        if (cancelled) {
          return;
        }

        setDraft(matchedDraft);

        if (matchedDraft) {
          setLoading(false);
          return;
        }

        if (runId) {
          return getRunLedgerJournal(runId, {}, { allowDevelopmentFallback: false })
            .then((lines) => {
              if (!cancelled) {
                setJournalLine(lines.find((line) => journalIdKey(line.journalEntryId) === journalIdKey(journalEntryId)) ?? null);
              }
            })
            .catch(() => {
              if (!cancelled) {
                setErrorText("The run journal could not be loaded. No posting detail is shown until the source responds.");
              }
            })
            .finally(() => {
              if (!cancelled) {
                setLoading(false);
              }
            });
        }

        // Only report the workbench as the failure when it actually failed and nothing else could
        // answer. A workbench that responded and simply held no such draft is not an error.
        if (workbenchUnavailable) {
          setJournalLine(null);
          setPostedEntry(null);
          setErrorText("The journal-entry record could not be loaded from the workbench. No posting detail is shown until the source responds.");
        }

        setLoading(false);
      });

    return () => {
      cancelled = true;
    };
  }, [journalEntryId, periodId, fundProfileId, ledgerBookId, reloadVersion, runId]);

  if (!journalEntryId) {
    return (
      <Card className="panel-surface">
        <CardHeader>
          <CardTitle>Journal Entry Detail</CardTitle>
          <CardDescription>Open this page from a trial balance, ledger, or reconciliation row to inspect one posting.</CardDescription>
        </CardHeader>
        <CardContent className="flex flex-wrap gap-2">
          {comparisonReturnNotice}
          <Button asChild size="sm">
            <Link to={WORKSTATION_ROUTE_CATALOG.accountingJournalEntries}>Open Journal Entries</Link>
          </Button>
          <Button asChild size="sm" variant="outline">
            <Link to={WORKSTATION_ROUTE_CATALOG.accountingLedger}>Open Ledger Explorer</Link>
          </Button>
        </CardContent>
      </Card>
    );
  }

  if (loading) {
    return (
      <Card
        className="panel-surface"
        role="status"
        aria-busy="true"
        aria-live="polite"
        aria-labelledby="journal-entry-loading-title"
      >
        <CardHeader>
          <CardTitle id="journal-entry-loading-title">Loading journal entry</CardTitle>
          <CardDescription>Looking up the selected posting.</CardDescription>
        </CardHeader>
        {comparisonReturnNotice ? <CardContent>{comparisonReturnNotice}</CardContent> : null}
      </Card>
    );
  }

  if (errorText) {
    return (
      <Card className="panel-surface" role="region" aria-labelledby="journal-entry-error-title">
        <CardHeader>
          <CardTitle id="journal-entry-error-title">Journal entry unavailable</CardTitle>
          <CardDescription>The selected posting reference could not be loaded.</CardDescription>
        </CardHeader>
        <CardContent className="space-y-3">
          {comparisonReturnNotice}
          <StatusBanner role="alert" tone="danger" title="Source unavailable" detail={errorText} />
          <div className="flex flex-wrap gap-2">
            <Button size="sm" onClick={() => setReloadVersion((current) => current + 1)}>Retry</Button>
            <Button asChild size="sm" variant="outline">
              <Link to={WORKSTATION_ROUTE_CATALOG.accountingJournalEntries}>Back to Journal Entries</Link>
            </Button>
          </div>
        </CardContent>
      </Card>
    );
  }

  const view = buildJournalEntryDetailViewState({ journalEntryId, draft, journalLine, postedEntry, postedCurrency });
  const technicalSummaryFields = view.summaryFields.filter((field) => ["Journal entry", "Fund", "Ledger book"].includes(field.label));
  const operationalSummaryFields = view.summaryFields.filter((field) => !technicalSummaryFields.includes(field));

  const postedPassports = new Map(postedEntry?.lines.map(line => [line.entryId, line.amountPassport]));
  const lineRows: LedgerRow[] = view.lines.map((line) => ({
    date: line.date ?? draft?.accountingDate ?? "",
    ref: "Current entry",
    memo: line.description ?? "",
    account: line.account,
    debit: line.debit,
    credit: line.credit,
    amountPassport: postedEntry ? postedPassports.get(line.lineId) ?? null : undefined,
    evidenceSubject: draft ? { subjectKind: "journal-entry", subjectId: draft.journalEntryId, ledgerBookId: draft.ledgerBookId } : undefined
  }));

  return (
    <ScreenLayout
      title={view.title}
      scope="Journal entry detail"
      actions={<Badge variant={view.statusTone} dot>{view.statusLabel}</Badge>}
    >
      {comparisonReturnNotice}
      <Card className="panel-surface">
        <CardContent>
          {view.notFoundText ? (
            <StatusBanner role="alert" tone="warning" title="Journal entry not found" detail={view.notFoundText} />
          ) : (
            <>
              {view.summaryOnlyNotice ? (
                <StatusBanner
                  role="status"
                  tone="warning"
                  title="Summary-only entry"
                  detail={view.summaryOnlyNotice}
                  className="mb-4"
                />
              ) : null}
              <dl className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
                {operationalSummaryFields.map((field) => (
                  <div key={field.label}>
                    <dt className={cn("text-xs font-semibold text-muted-foreground", usesTrackedCaps(field.label) && "uppercase tracking-[0.08em]")}>{field.label}</dt>
                    <dd className="mt-1 text-sm text-foreground">{field.label === "Accounting date" ? presentJournalDate(field.value) : field.label === "Posted at" ? formatDateTimeLabel(field.value) : field.value}</dd>
                  </div>
                ))}
              </dl>
              {technicalSummaryFields.length > 0 ? (
                <TechnicalDetails label="Journal identifiers" className="mt-4">
                  <dl className="grid gap-2 sm:grid-cols-2">
                    {technicalSummaryFields.map((field) => (
                      <JournalEntryFact key={field.label} label={field.label} value={field.value} />
                    ))}
                  </dl>
                </TechnicalDetails>
              ) : null}
            </>
          )}
        </CardContent>
      </Card>

      {postedEntry?.execution ? (
        <Card className="panel-surface">
          <CardContent className="pt-4">
            <JournalExecutionLineage lineage={postedEntry.execution} journalEntryId={journalEntryId} />
          </CardContent>
        </Card>
      ) : null}

      {view.dataCompleteness === "summary-only" ? (
        <Card className="panel-surface">
          <CardHeader>
            <CardTitle>Posting summary</CardTitle>
            <CardDescription>Run ledger totals. The ≈ symbol marks older values supplied without exact decimals.</CardDescription>
          </CardHeader>
          <CardContent className="space-y-3">
            <dl className="grid gap-3 sm:grid-cols-2">
              <JournalEntryFact label="Total debits" value={journalSummaryAmount(view.totalDebits, journalLine?.totalDebitsExact)} />
              <JournalEntryFact label="Total credits" value={journalSummaryAmount(view.totalCredits, journalLine?.totalCreditsExact)} />
            </dl>
            {runId ? (
              <Button asChild size="sm" variant="outline">
                <Link to={workstationRouteWithQuery("strategyRunLedger", { runId })}>Open in Run Ledger</Link>
              </Button>
            ) : null}
          </CardContent>
        </Card>
      ) : null}

      {view.dataCompleteness === "full" ? (
        <Card className="panel-surface">
          <CardHeader>
            <CardTitle>Lines</CardTitle>
            <CardDescription>Debit and credit lines for this posting.</CardDescription>
          </CardHeader>
          <CardContent>
            <LedgerTable rows={lineRows} currency={view.currency} showAccount caption={`Lines for journal entry ${view.journalEntryId}`} />
            {postedEntry?.lines.some(line => line.memo || line.chartAccount || line.currency) ? (
              <TechnicalDetails label="Posting line evidence" className="mt-3">
                <ul className="divide-y divide-border text-sm">
                  {postedEntry.lines.filter(line => line.memo || line.chartAccount || line.currency).map(line => (
                    <li key={line.entryId} className="space-y-1 py-2">
                      <div className="font-medium">
                        {[line.chartAccount?.accountCode, line.accountName, line.symbol].filter(Boolean).join(" · ")}
                      </div>
                      {line.memo ? <div>{line.memo}</div> : null}
                      {line.chartAccount ? <div className="break-all text-xs text-muted-foreground">
                        Chart node {line.chartAccount.nodeId} · revision {line.chartAccount.revision}
                      </div> : null}
                      {line.currency ? <div className="text-xs text-muted-foreground">
                        {line.currency.transactionDebit ? "Debit" : "Credit"} {line.currency.transactionDebit || line.currency.transactionCredit} {line.currency.transactionCurrency}
                        {line.currency.transactionCurrency !== line.currency.functionalCurrency
                          ? ` · rate ${line.currency.fxRateToFunctional} to ${line.currency.functionalCurrency}` : ""}
                      </div> : null}
                      <div className="break-all font-mono text-xs text-muted-foreground">{line.entryId}</div>
                    </li>
                  ))}
                </ul>
              </TechnicalDetails>
            ) : null}
          </CardContent>
        </Card>
      ) : null}

      {postedEntry?.ledgerBookId && periodId ? (
        <JournalCorrectionPanel
          identity={{ journalEntryId: postedEntry.journalEntryId, ledgerBookId: postedEntry.ledgerBookId, periodId: postedEntry.periodId }}
          sourceRunId={searchParams.get("correctionSourceRun") ?? undefined} />
      ) : null}

      {postedEntry?.ledgerBookId && periodId ? (
        <JournalEntryPostingRule key={`rule:${periodId}:${journalEntryId}`} ledgerBookId={postedEntry.ledgerBookId} periodId={periodId} journalEntryId={journalEntryId} />
      ) : null}

      {postedEntry?.ledgerBookId && periodId ? (
        <JournalEntryTaxResults key={`tax:${periodId}:${journalEntryId}`} ledgerBookId={postedEntry.ledgerBookId} periodId={periodId} journalEntryId={journalEntryId} />
      ) : null}

      {/* Lifecycle, Evidence and Approval belong to the manual workbench's workflow. A governed
          posted entry has none of them, and gating on completeness rendered all three for posted
          entries with empty arrays and an "Approval pending" that can never resolve. */}
      {view.sourceKind === "manual-draft" ? (
        <Card className="panel-surface">
          <CardHeader>
            <CardTitle>Lifecycle</CardTitle>
            <CardDescription>Posting lifecycle history for this entry.</CardDescription>
          </CardHeader>
          <CardContent>
            {view.lifecycle.length > 0 ? (
              <ul className="space-y-2" aria-label="Journal entry lifecycle">
                {view.lifecycle.map((transition) => (
                  <li key={transition.transitionId} className="rounded-md border border-border/70 bg-secondary/15 px-3 py-2">
                    <div className="flex flex-wrap items-center justify-between gap-2">
                      <span className="text-sm font-semibold text-foreground">{transition.label}</span>
                      <span className="text-xs text-muted-foreground">{formatDateTimeLabel(transition.recordedAtUtc)}</span>
                    </div>
                    <p className="mt-1 text-xs text-muted-foreground">By {transition.actor}{transition.notes ? ` - ${transition.notes}` : ""}</p>
                  </li>
                ))}
              </ul>
            ) : (
              <p className="text-sm text-muted-foreground">No lifecycle transitions recorded yet.</p>
            )}
          </CardContent>
        </Card>
      ) : null}

      {view.sourceKind === "manual-draft" ? (
        <Card className="panel-surface">
          <CardHeader>
            <CardTitle>Evidence</CardTitle>
            <CardDescription>Documents attached to this journal entry.</CardDescription>
          </CardHeader>
          <CardContent>
            {view.evidence.length > 0 ? (
              <ul className="space-y-2" aria-label="Journal entry evidence">
                {view.evidence.map((attachment) => (
                  <li key={attachment.attachmentId} className="rounded-md border border-border/70 bg-secondary/15 px-3 py-2">
                    <Link
                      className="text-sm font-semibold text-primary underline-offset-2 hover:underline"
                      to={evidenceWorkbenchPath("journal-entry", view.journalEntryId)}
                    >
                      {attachment.displayName}
                    </Link>
                    <p className="mt-1 text-xs text-muted-foreground">Added by {attachment.addedBy} on {formatDateTimeLabel(attachment.addedAtUtc)}</p>
                  </li>
                ))}
              </ul>
            ) : (
              <p className="text-sm text-muted-foreground">No evidence attached to this entry yet.</p>
            )}
          </CardContent>
        </Card>
      ) : null}

      {view.dataCompleteness !== "not-found" ? (
        <section className="grid gap-4 xl:grid-cols-3">
          {view.sourceKind === "manual-draft" ? (
          <Card className="panel-surface">
            <CardHeader>
              <CardTitle>Approval</CardTitle>
              <CardDescription>Review who prepared, reviewed, and approved this posting.</CardDescription>
            </CardHeader>
            <CardContent>
              <dl className="grid gap-2">
                <JournalEntryFact label="Prepared by" value={fieldValue(view.summaryFields, "Prepared by") ?? "System"} />
                <JournalEntryFact label="Reviewed by" value={view.lifecycle[0]?.actor ?? "Review pending"} />
                <JournalEntryFact label="Approved by" value={view.lifecycle.find((item) => item.label.includes("Approve"))?.actor ?? "Approval pending"} />
              </dl>
              {view.lifecycle.some((item) => item.label.includes("Approve")) ? (
                <TechnicalDetails label="Approval reference" className="mt-3">
                  <JournalEntryFact label="Approval ID" value={view.lifecycle.find((item) => item.label.includes("Approve"))?.transitionId ?? "Not approved"} />
                </TechnicalDetails>
              ) : null}
            </CardContent>
          </Card>
          ) : null}

          <Card className="panel-surface">
            <CardHeader>
              <CardTitle>Source lineage</CardTitle>
              <CardDescription>Trace where this entry came from before using it in close or reporting.</CardDescription>
            </CardHeader>
            <CardContent>
              <dl className="grid gap-2">
                <JournalEntryFact label="Source" value={JOURNAL_ENTRY_SOURCE_LABELS[view.sourceKind]} />
                <JournalEntryFact label="Reversal of" value="No reversal retained" />
                <JournalEntryFact label="Rebooked from" value="No rebook lineage retained" />
              </dl>
              <TechnicalDetails label="Lineage references" className="mt-3">
                <dl className="grid gap-2">
                  <JournalEntryFact label="Journal entry" value={view.journalEntryId} />
                  <JournalEntryFact label="Run / case" value={runId ?? "No run context"} />
                </dl>
              </TechnicalDetails>
            </CardContent>
          </Card>

          <Card className="panel-surface">
            <CardHeader>
              <CardTitle>Actions</CardTitle>
              <CardDescription>Use routed actions for evidence, cloning, review, export, or controlled reversal.</CardDescription>
            </CardHeader>
            <CardContent>
              <div className="flex flex-wrap gap-2">
                <Button type="button" size="sm" variant="outline" disabled disabledReason="Reversals are created from the Journal Entries workbench.">
                  Reverse
                </Button>
                <Button asChild size="sm" variant="outline">
                  <Link to={WORKSTATION_ROUTE_CATALOG.accountingJournalEntries}>Clone</Link>
                </Button>
                <Button asChild size="sm" variant="outline">
                  <Link to={evidenceWorkbenchPath("journal-entry", view.journalEntryId)}>Attach evidence</Link>
                </Button>
                <Button type="button" size="sm" variant="outline" disabled disabledReason="Review requests are submitted from the approval workflow.">
                  Request review
                </Button>
                <Button type="button" size="sm" variant="outline" disabled disabledReason="Exports are generated from retained report or workbench output.">
                  Export
                </Button>
              </div>
            </CardContent>
          </Card>
        </section>
      ) : null}

      <div className="flex flex-wrap gap-2">
        {runId ? (
          <Button asChild size="sm" variant="outline">
            <Link to={workstationRouteWithQuery("strategyRunLedger", { runId })}>Back to Run Ledger</Link>
          </Button>
        ) : null}
        <Button asChild size="sm" variant="outline">
          <Link to={WORKSTATION_ROUTE_CATALOG.accountingJournalEntries}>Open Journal Entries workbench</Link>
        </Button>
      </div>
    </ScreenLayout>
  );
}

function JournalEntryFact({ label, value }: { label: string; value: string }) {
  return (
    <DetailFieldItem label={label} value={value} />
  );
}

function fieldValue(fields: { label: string; value: string }[], label: string): string | null {
  return fields.find((field) => field.label === label)?.value ?? null;
}

function presentJournalDate(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime())
    ? value
    : formatUtcDate(date);
}
