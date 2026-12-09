import { useEffect, useMemo, useRef, useState } from "react";
import { Link, useLocation } from "react-router-dom";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { TimeText } from "@/components/ui/time-text";
import { formatTaxDecimal } from "@/lib/ledger-tax-results-format";
import { pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { postedExplanationQuery, serializePostedExplanationReceipt, validatePostedPeriodComparison,
  type PostedComparisonLine, type PostedComparisonQuery, type PostedExplanationEntry, type PostedPeriodComparison } from "@/lib/posted-period-comparison-api";
import type { ApiRequestOptions } from "@/lib/api";
import { postedExplanationReturnPath, POSTED_EXPLANATION_RETURN_PARAM } from "@/lib/posted-explanation-navigation";

type ComparisonService = (query: PostedComparisonQuery, options?: ApiRequestOptions) => Promise<PostedPeriodComparison>;
const EMPTY_DIMENSIONS: Record<string, string> = {};

/** Parent keys this panel by scope, population and selected account so old evidence is never reused. */
export function AccountingPeriodExplanation({ id, comparison, accountKey, dimensions = EMPTY_DIMENSIONS, service, onClose, onRefresh }: {
  id: string; comparison: PostedPeriodComparison; accountKey: string; dimensions?: Record<string, string>;
  service: ComparisonService; onClose: () => void; onRefresh: () => void;
}) {
  const location = useLocation();
  const heading = useRef<HTMLHeadingElement>(null);
  const query = useMemo(() => postedExplanationQuery(comparison, accountKey, dimensions), [comparison, accountKey, dimensions]);
  const [response, setResponse] = useState<PostedPeriodComparison | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [attempt, setAttempt] = useState(0);
  const [selectedDriver, setSelectedDriver] = useState<string | null>(null);
  const [exportNotice, setExportNotice] = useState<string | null>(null);
  const account = comparison.lines.find(line => line.accountKey === accountKey)!;
  useEffect(() => {
    heading.current?.focus();
    heading.current?.scrollIntoView?.({ block: "nearest" });
  }, [attempt]);
  useEffect(() => {
    const controller = new AbortController();
    setResponse(null); setError(null); setSelectedDriver(null); setExportNotice(null);
    service(query, { signal: controller.signal, allowDevelopmentFallback: false })
      .then(result => {
        if (controller.signal.aborted) return;
        validatePostedPeriodComparison(result, query);
        // The selected row is part of the already displayed source cut, not a new financial query.
        const returned = result.lines.find(line => line.accountKey === accountKey);
        if (result.explanation?.status !== "StalePopulation" && result.explanation?.status !== "Unavailable"
          && (!returned || !sameAccountIdentity(returned, account)
            || returned.priorBalance !== account.priorBalance || returned.currentBalance !== account.currentBalance
            || returned.change !== account.change || result.fundProfileId !== comparison.fundProfileId
            || result.currency !== comparison.currency || result.accountingPolicyId !== comparison.accountingPolicyId
            || result.accountingPolicyVersion !== comparison.accountingPolicyVersion
            || dimensionScopeKey(result.dimensions) !== dimensionScopeKey(comparison.dimensions)
            || result.current.rangeStart !== comparison.current.rangeStart || result.current.rangeEnd !== comparison.current.rangeEnd
            || result.baseline?.rangeStart !== comparison.baseline?.rangeStart || result.baseline?.rangeEnd !== comparison.baseline?.rangeEnd)) {
          throw new Error("The explanation does not match the displayed account, denomination, or accounting policy. Refresh the comparison.");
        }
        setResponse(result);
      })
      .catch((failure: unknown) => {
        if (!controller.signal.aborted) setError(failure instanceof Error ? failure.message : "The posting explanation could not be loaded.");
      });
    return () => controller.abort();
  }, [query, service, attempt, accountKey, account, comparison]);

  const explanation = response?.explanation;
  const available = explanation?.status === "Ready" || explanation?.status === "Incomplete";
  const unavailableReason = error ?? (!available && explanation ? explanation.reason : null);
  const movement = query.measure === "Movements";
  const sourceKey = `${comparison.ledgerBookId}:${comparison.current.periodId}:${accountKey}:${comparison.populationHash}`;
  const entries = explanation?.entries.filter(entry => !selectedDriver || entry.driverKey === selectedDriver) ?? [];
  const driverLabel = explanation?.drivers.find(driver => driver.key === selectedDriver)?.label;
  const context = { "Ledger book": comparison.ledgerBookId, Fund: comparison.fundProfileId, Currency: comparison.currency,
    Basis: comparison.accountingBasis, Measure: query.measure!, Account: account.accountName, "Account key": accountKey,
    "As of": comparison.asOf, "Current period": comparison.current.periodId, "Baseline period": comparison.baseline!.periodId,
    "Dimension scope": JSON.stringify(comparison.dimensions ?? {}), Population: comparison.populationHash,
    "Explanation fingerprint": explanation?.explanationHash ?? VALUE_STATE_LABELS.unavailable, "Evidence verification": "Not performed" };

  function exportReceipt() {
    if (!response) return;
    try {
      const content = serializePostedExplanationReceipt(query, response);
      const url = URL.createObjectURL(new Blob([content], { type: "application/json;charset=utf-8" }));
      const link = document.createElement("a");
      link.href = url;
      link.download = `posted-balance-explanation-${comparison.current.rangeEnd}.json`;
      try { link.click(); } finally { setTimeout(() => URL.revokeObjectURL(url), 0); }
      setExportNotice("Analysis receipt downloaded with exact amounts, source identities, assumptions and verification status.");
    } catch (failure: unknown) {
      setExportNotice(failure instanceof Error ? failure.message : "The analysis receipt could not be exported.");
    }
  }

  return (
    <section id={id} aria-labelledby={`${id}-heading`} className="min-w-0 max-w-full space-y-3 border-t border-border pt-4">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="min-w-0 space-y-1">
          <h3 id={`${id}-heading`} ref={heading} tabIndex={-1} className="text-base font-semibold focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[var(--interaction-focus)]">Explain change · {account.accountName}</h3>
          <p className="text-sm text-muted-foreground">{comparison.bookName} · {comparison.accountingBasis} · {comparison.currency} · {movement ? "posted period movements" : "posted closing balances"}</p>
        </div>
        <div className="flex flex-wrap gap-2">
          {available ? <Button variant="outline" size="sm" onClick={exportReceipt}>Export analysis JSON</Button> : null}
          <Button variant="ghost" size="sm" onClick={onClose}>Close explanation</Button>
        </div>
      </div>
      {unavailableReason ? <>
        <StatusBanner role="alert" tone="warning" title={explanation?.status === "StalePopulation" ? "Posted population changed" : "Explanation unavailable"} detail={<span className="text-foreground">{unavailableReason}</span>} />
        <div className="flex flex-wrap gap-2"><Button variant="outline" size="sm" onClick={() => setAttempt(value => value + 1)}>Retry explanation</Button><Button variant="outline" size="sm" onClick={onRefresh}>Refresh comparison</Button></div>
      </> : !available || !explanation ? <p role="status" className="text-sm">Reading the retained postings behind this change…</p> : <>
        <div className="flex flex-wrap items-center gap-2 text-sm">
          <Badge variant={explanation.arithmeticReconciled ? "default" : "warning"}>Arithmetic {explanation.arithmeticReconciled ? "reconciled" : "unreconciled"}</Badge>
          <Badge variant={explanation.unclassifiedEntryCount === 0 ? "default" : "warning"}>Recorded classification {explanation.unclassifiedEntryCount === 0 ? "complete" : "incomplete"}</Badge>
          <span>Independent evidence verification: not performed</span>
        </div>
        {explanation.reason ? <StatusBanner tone="warning" title="Review required" detail={<span className="text-foreground">{explanation.reason}</span>} /> : null}
        <dl aria-label="Exact balance bridge" className="grid gap-x-5 gap-y-3 sm:grid-cols-2 lg:grid-cols-3">
          {([
            [`Prior ${movement ? "movement" : "closing balance"}`, explanation.priorBalance],
            [`Current ${movement ? "movement" : "closing balance"}`, explanation.currentBalance],
            ["Net change", explanation.change], ["Classified change", explanation.classifiedChange],
            ["Unclassified change", explanation.unclassifiedChange], ["Reconciliation residual", explanation.reconciliationResidual]
          ] as const).map(([label, amount]) => <div key={label}><dt className="text-xs text-muted-foreground">{label}</dt><dd className="break-all font-mono text-sm tabular-nums">{exactAmount(amount, comparison.currency)}</dd></div>)}
        </dl>
        <p className="text-sm">Prior {movement ? "movement" : "balance"} + classified change + unclassified change + reconciliation residual = current {movement ? "movement" : "balance"}. Amounts and the reconciliation result are supplied by the server.</p>
        <p className="text-sm">{pluralizeCount(explanation.totalEntryCount, "contributing posting")} · {explanation.unclassifiedEntryCount} unclassified · {explanation.missingEvidenceCount} without retained evidence references. A zero net unclassified amount does not establish complete classification.</p>
        {explanation.cancelledInheritedEntryCount > 0 ? <p className="text-xs text-muted-foreground">{pluralizeCount(explanation.cancelledInheritedEntryCount, "identical inherited posting")} {explanation.cancelledInheritedEntryCount === 1 ? "occurs" : "occur"} in both closing populations and {explanation.cancelledInheritedEntryCount === 1 ? "cancels" : "cancel"} from this change. Distinct offsetting postings remain visible.</p> : null}
        <TableWorkbench workbenchId="accounting-explanation-drivers" sourceKey={sourceKey} sourceDescription="Recorded activity classifications of retained posted entries; economic causation and external evidence are not independently established."
          exportContext={context} completePopulation ariaLabel="Recorded change drivers" rows={explanation.drivers} getRowId={driver => driver.key}
          emptyText="No contributing posted activity remains in this change."
          columns={[
            { id: "driver", label: "Recorded driver", wrap: true, render: driver => <div>{driver.label}{!driver.isClassified ? <div className="text-xs text-muted-foreground">Classification unavailable</div> : null}</div>, exportValue: driver => driver.label },
            { id: "prior", label: `Prior contribution · ${comparison.currency}`, priority: "low", align: "right", className: "tabular-nums", render: driver => exactAmount(driver.priorAmount), exportType: "decimal", exportValue: driver => driver.priorAmount },
            { id: "current", label: `Current contribution · ${comparison.currency}`, priority: "low", align: "right", className: "tabular-nums", render: driver => exactAmount(driver.currentAmount), exportType: "decimal", exportValue: driver => driver.currentAmount },
            { id: "change", label: `Change · ${comparison.currency}`, align: "right", className: "tabular-nums", render: driver => exactAmount(driver.change), exportType: "decimal", exportValue: driver => driver.change },
            { id: "evidence", label: "Evidence gaps", render: driver => `${driver.missingEvidenceCount} without references`, exportValue: driver => driver.missingEvidenceCount },
            { id: "inspect", label: "Inspect", render: driver => <Button variant="ghost" size="sm" aria-pressed={selectedDriver === driver.key} aria-label={`Inspect postings for ${driver.label}`} onClick={() => setSelectedDriver(driver.key)}>{pluralizeCount(driver.entryCount, "posting")}</Button> }
          ]} />
        <div className="flex flex-wrap items-center justify-between gap-2"><h4 className="text-sm font-semibold">{driverLabel ? `Postings · ${driverLabel}` : "Contributing posted entries"}</h4>{selectedDriver ? <Button variant="outline" size="sm" onClick={() => setSelectedDriver(null)}>Show all contributing postings</Button> : null}</div>
        <TableWorkbench workbenchId="accounting-explanation-entries" sourceKey={`${sourceKey}:${selectedDriver ?? "all"}`} sourceDescription="Exact retained posting identities supporting the selected calculated change. Open each journal to inspect its amount proof."
          exportContext={{ ...context, "Driver filter": driverLabel ?? "All contributing postings" }} completePopulation exportLabel={selectedDriver ? "Export selected driver CSV" : "Export CSV"}
          ariaLabel="Contributing posted entries" rows={entries} getRowId={entry => `${entry.periodId}:${entry.journalEntryId}:${entry.entryId}`}
          getSearchText={entry => `${entry.description} ${entry.activityType ?? "unclassified"} ${entry.entryId} ${entry.journalEntryId} ${entry.symbol ?? ""}`}
          emptyText="No contributing postings for this selection." columns={[
            { id: "posting", label: "Posting", wrap: true, render: entry => <div><span>{entry.description || "Retained posting"}</span><div className="text-xs text-muted-foreground">Effective {entry.effectiveDate} · {entry.postingKind}</div></div>, exportValue: entry => entry.description },
            { id: "change", label: `Change · ${comparison.currency}`, align: "right", className: "tabular-nums", render: entry => exactAmount(entry.change), exportType: "decimal", exportValue: entry => entry.change },
            { id: "identity", label: "Source and evidence", wrap: true, render: entry => <PostingEvidence entry={entry} />, exportValue: entry => entry.entryId },
            { id: "journal", label: "Inspect proof", wrap: true, render: entry => <Link className="underline underline-offset-4 focus-visible:outline-2 focus-visible:outline-offset-2" to={journalPath(comparison, entry, postedExplanationReturnPath(comparison, accountKey, location.search))}>Open journal and amount proof</Link> }
          ]} />
        <p className="text-sm">Inspect unclassified activity and missing references in the existing journal proof workflow. Any correction remains a separate governed accounting action.</p>
        <p className="text-xs text-muted-foreground">Journal proof evaluates currently retained evidence. Return to this comparison to reopen its pinned dates and account; changed source content requires an explicit refresh.</p>
        <TechnicalDetails label="Analysis assumptions and source identity">
          <dl className="space-y-2 text-xs"><div><dt>Calculation version</dt><dd>{explanation.engineVersion}</dd></div><div><dt>Read cutoff</dt><dd><TimeText value={comparison.asOf} precision="second" /></dd></div><div><dt>Population fingerprint</dt><dd className="break-all font-mono">{explanation.populationHash}</dd></div><div><dt>Explanation fingerprint</dt><dd className="break-all font-mono">{explanation.explanationHash}</dd></div><div><dt>Dimensions</dt><dd className="break-all font-mono">{JSON.stringify(comparison.dimensions ?? {})}</dd></div></dl>
          <ul className="mt-3 list-disc space-y-1 pl-5 text-sm">{explanation.limitations.map((limitation, index) => <li key={`${index}:${limitation}`}>{limitation}</li>)}</ul>
        </TechnicalDetails>
      </>}
      {exportNotice ? <p role="status" className="text-sm">{exportNotice}</p> : null}
    </section>
  );
}

function exactAmount(value: string | null, currency?: string): string {
  if (value === null) return VALUE_STATE_LABELS.unavailable;
  const formatted = formatTaxDecimal(value, 2);
  return `${formatted.startsWith("-") ? `(${formatted.slice(1)})` : formatted}${currency ? ` ${currency}` : ""}`;
}

function dimensionScopeKey(dimensions: Record<string, unknown> | null): string {
  return JSON.stringify(Object.entries(dimensions ?? {}).filter(([, value]) => value != null)
    .map(([key, value]) => [key, typeof value === "object" && value !== null
      ? Object.entries(value).sort(([left], [right]) => left.localeCompare(right)) : value])
    .sort(([left], [right]) => String(left).localeCompare(String(right))));
}

/** Mirrors the posted row identity: ticker is identity only before canonical SecurityId keying. */
function sameAccountIdentity(left: PostedComparisonLine, right: PostedComparisonLine): boolean {
  const insensitive = (value: string | null | undefined) => value == null ? null : value.toLowerCase();
  return left.accountName === right.accountName && left.accountType === right.accountType
    && insensitive(left.securityId) === insensitive(right.securityId)
    && insensitive(left.financialAccountId) === insensitive(right.financialAccountId)
    && (right.securityId != null || left.symbol === right.symbol)
    && (left.dimensions === null) === (right.dimensions === null)
    && dimensionScopeKey(left.dimensions) === dimensionScopeKey(right.dimensions);
}

function journalPath(comparison: PostedPeriodComparison, entry: PostedExplanationEntry, returnPath: string): string {
  return `/accounting/journal-entries/detail?${new URLSearchParams({ journalEntryId: entry.journalEntryId,
    periodId: entry.periodId, ledgerBookId: comparison.ledgerBookId, fundProfileId: comparison.fundProfileId,
    [POSTED_EXPLANATION_RETURN_PARAM]: returnPath })}`;
}

function PostingEvidence({ entry }: { entry: PostedExplanationEntry }) {
  return <TechnicalDetails label={`${pluralizeCount(entry.evidenceReferences.length, "retained reference")} · posting identity`}>
    <dl className="space-y-1 text-xs"><div><dt>Entry</dt><dd className="break-all font-mono">{entry.entryId}</dd></div><div><dt>Recorded</dt><dd><TimeText value={entry.recordedAtUtc} precision="second" /></dd></div><div><dt>Activity</dt><dd>{entry.activityType ?? "Unclassified"}</dd></div><div><dt>Rule</dt><dd>{entry.ruleId ? `${entry.ruleId} · ${entry.ruleVersion ?? "Version unavailable"}` : VALUE_STATE_LABELS.unavailable}</dd></div><div><dt>Source event</dt><dd className="break-all">{entry.sourceEventId ?? VALUE_STATE_LABELS.unavailable}</dd></div>{entry.securityId ? <div><dt>Canonical security</dt><dd className="break-all">{entry.securityId}{entry.symbol ? ` · ${entry.symbol}` : ""}</dd></div> : null}{entry.sourceJournalEntryId ? <div><dt>Correction source journal</dt><dd className="break-all">{entry.sourceJournalEntryId}</dd></div> : null}</dl>
    {entry.evidenceReferences.length ? <ul className="mt-2 space-y-2 text-xs">{entry.evidenceReferences.map((evidence, index) => <li key={`${index}:${evidence.evidenceId}`} className="space-y-1 border-t border-border pt-2"><p>{evidence.kind} · {evidence.sourceSystem}</p><p className="break-all">Reference: {evidence.evidenceId} · {evidence.sourceReference ?? "Source record unavailable"}</p><p className="break-all">Retained URI: {evidence.uri}</p><p className="break-all">Content hash: {evidence.contentHash ?? VALUE_STATE_LABELS.unavailable}</p><p>Retained <TimeText value={evidence.retainedAtUtc} precision="second" /> by {evidence.retainedBy}</p><p>Recorded review: {evidence.reviewStatus ?? VALUE_STATE_LABELS.unavailable}; independent verification not performed here.</p></li>)}</ul> : <p className="mt-2 text-xs">No retained evidence reference. This posting is not independently verified.</p>}
  </TechnicalDetails>;
}
