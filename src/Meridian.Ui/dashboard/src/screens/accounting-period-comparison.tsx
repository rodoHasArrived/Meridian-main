import { useEffect, useId, useMemo, useRef, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { FormRow } from "@/components/ui/form";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { ComparisonFrame } from "@/components/meridian/comparison-frame";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { formatTaxDecimal } from "@/lib/ledger-tax-results-format";
import { getPostedPeriodComparison, type PostedComparisonLine, type PostedComparisonMeasure, type PostedComparisonQuery, type PostedPeriodComparison } from "@/lib/posted-period-comparison-api";
import { varianceColumns } from "@/components/meridian/variance-columns";
import { roundDecimal } from "@/lib/variance";
import { defaultMaterialityPolicyForClass } from "@/lib/reporting-materiality";
import { formatCurrencyAmount, VALUE_STATE_LABELS } from "@/lib/format";
import { AccountingPeriodExplanation } from "@/screens/accounting-period-explanation";
import { clearPostedExplanationSelection, isPostedExplanationFingerprint, POSTED_EXPLANATION_ACCOUNT_PARAM,
  POSTED_EXPLANATION_POPULATION_PARAM } from "@/lib/posted-explanation-navigation";

const COMPARISON_MATERIALITY = defaultMaterialityPolicyForClass("Accounting");
import type { ApiRequestOptions } from "@/lib/api";

type ComparisonService = (query: PostedComparisonQuery, options?: ApiRequestOptions) => Promise<PostedPeriodComparison>;
const dimensionKeys = new Set(["fundId", "fundProfileId", "entityId", "sleeveId", "strategyId", "investorId", "capitalAccountId", "instrumentId", "positionId", "taxLotId", "costCenterId", "counterpartyId", "organizationId", "portfolioId", "bookId", "ledgerBookDimensionId", "accountId", "customerId", "vendorId", "projectId", "externalGlDimensionKey", "externalGlDimensionValue"]);

function accountingDecimal(value: string): string {
  const formatted = formatTaxDecimal(value, 2);
  return formatted.startsWith("-") ? `(${formatted.slice(1)})` : formatted;
}

/** Wording and URL state for each measure, so a balance comparison never reads as activity. */
const MEASURE_COPY: Record<PostedComparisonMeasure, { toggle: string; urlValue: string; column: string; defaultBaseline: string; explanation: string; empty: string }> = {
  Movements: {
    toggle: "Vs prior period",
    urlValue: "prior",
    column: "movement",
    defaultBaseline: "Previous completed fiscal period · same elapsed interval",
    explanation: "Account movements from posted entries within these intervals. Opening and cumulative ending balances are not implied.",
    empty: "No posted account activity in these comparable intervals."
  },
  ClosingBalances: {
    toggle: "Closing balances vs prior close",
    urlValue: "closing",
    column: "closing balance",
    defaultBaseline: "Previous completed fiscal period · full period close",
    explanation: "Cumulative closing balances: every posting in this book's earlier periods plus each period's own postings, at the period end (to date while the current period is open).",
    empty: "No posted balances in this book up to these period ends."
  }
};

/** This panel only compares the immutable posted book; it never accepts strategy-run totals. */
export function AccountingPeriodComparison({ bookId, periodId, expectedBasis, enabled = true, periodOptions, service = getPostedPeriodComparison, measure = "Movements" }: {
  bookId: string | null | undefined;
  periodId: string | null;
  expectedBasis?: string;
  enabled?: boolean;
  periodOptions: readonly { id: string; label: string; statusLabel: string }[];
  service?: ComparisonService;
  /** Movements (Ledger Explorer) or ClosingBalances (Trial balance). */
  measure?: PostedComparisonMeasure;
}) {
  const copy = MEASURE_COPY[measure];
  const id = useId();
  const [search, setSearch] = useSearchParams();
  const show = search.get("comparison") === copy.urlValue;
  const baselinePeriodId = search.get("baselinePeriodId") ?? "";
  const asOf = search.get("asOf") ?? undefined;
  const requestedAccountKey = search.get(POSTED_EXPLANATION_ACCOUNT_PARAM);
  const expectedPopulationHash = search.get(POSTED_EXPLANATION_POPULATION_PARAM);
  const hasReturnedSelection = requestedAccountKey !== null || expectedPopulationHash !== null;
  const requestedBasis = hasReturnedSelection ? search.get("accountingBasis") ?? expectedBasis : expectedBasis;
  const invalidReturnedSelection = hasReturnedSelection && (!isPostedExplanationFingerprint(requestedAccountKey)
    || !isPostedExplanationFingerprint(expectedPopulationHash) || !asOf || !baselinePeriodId || !search.get("accountingBasis"));
  const searchKey = search.toString();
  const dimensions = useMemo(() => Object.fromEntries([...new URLSearchParams(searchKey)].filter(([key, value]) => value && (dimensionKeys.has(key) || key.startsWith("externalGl.") || key.startsWith("dimension")))), [searchKey]);
  const incompleteExternalScope = Boolean(search.get("externalGlDimensionKey")?.trim()) !== Boolean(search.get("externalGlDimensionValue")?.trim());
  const unsupportedScope = search.has("shareClassId") || incompleteExternalScope;
  const key = JSON.stringify({ bookId, periodId, baselinePeriodId, asOf, dimensions, expectedBasis, requestedBasis, enabled, show, measure,
    requestedAccountKey, expectedPopulationHash });
  const [state, setState] = useState<{ key: string; result?: PostedPeriodComparison; error?: string }>({ key: "" });
  const [reload, setReload] = useState(0);
  const [selectedAccount, setSelectedAccount] = useState<{ key: string; accountKey: string } | null>(null);
  const explanationTrigger = useRef<HTMLButtonElement | null>(null);
  const comparisonToggle = useRef<HTMLButtonElement | null>(null);
  useEffect(() => {
    if (!show || !enabled || !bookId || !periodId || unsupportedScope) { setState({ key }); return; }
    const controller = new AbortController();
    setState({ key });
    service({ bookId, periodId, baselinePeriodId, asOf, accountingBasis: requestedBasis, dimensions, ...(measure === "Movements" ? {} : { measure }) }, { signal: controller.signal, allowDevelopmentFallback: false })
      .then((result) => { if (!controller.signal.aborted) setState({ key, result }); })
      .catch((failure: unknown) => { if (!controller.signal.aborted) setState({ key, error: failure instanceof Error ? failure.message : "Comparison could not be loaded." }); });
    return () => controller.abort();
  }, [key, reload, service, show, enabled, bookId, periodId, baselinePeriodId, asOf, requestedBasis, dimensions, unsupportedScope, measure]);
  const current = state.key === key ? state : null;
  const result = current?.result;
  const selectedAccountKey = selectedAccount?.key === key ? selectedAccount.accountKey
    : !invalidReturnedSelection ? requestedAccountKey : null;
  const changedReturnedPopulation = hasReturnedSelection && result?.status === "Ready" && result.populationHash !== expectedPopulationHash;
  const missingReturnedAccount = hasReturnedSelection && result?.status === "Ready"
    && !result.lines.some(line => line.accountKey === requestedAccountKey);
  const candidates = periodOptions.filter((option) => option.id !== periodId);
  const unknownBaseline = baselinePeriodId && !candidates.some((option) => option.id === baselinePeriodId);
  function clearSelection(refresh = false) {
    setSelectedAccount(null);
    if (hasReturnedSelection) setSearch(clearPostedExplanationSelection(search), { replace: true });
    else if (refresh) setReload(value => value + 1);
    if (refresh || hasReturnedSelection) comparisonToggle.current?.focus();
    else explanationTrigger.current?.focus();
  }
  function toggle() {
    const next = clearPostedExplanationSelection(search);
    setSelectedAccount(null);
    if (show) next.delete("comparison"); else next.set("comparison", copy.urlValue);
    setSearch(next);
  }
  return (
    <section aria-label={measure === "Movements" ? "Posted period comparison" : "Posted closing balance comparison"} className="min-w-0 max-w-full space-y-3 [contain:inline-size]">
      <Button ref={comparisonToggle} variant="outline" size="sm" aria-pressed={show} onClick={toggle}>{copy.toggle}</Button>
      {show ? <>
        <FormRow label="Comparison baseline" labelFor={id}>
          <Select id={id} value={baselinePeriodId} onChange={(event) => {
            const next = clearPostedExplanationSelection(search);
            setSelectedAccount(null);
            if (event.target.value) next.set("baselinePeriodId", event.target.value); else next.delete("baselinePeriodId");
            setSearch(next);
          }}>
            <option value="">{copy.defaultBaseline}</option>
            {unknownBaseline ? <option value={baselinePeriodId}>Selected baseline unavailable in this book</option> : null}
            {candidates.map((option) => <option key={option.id} value={option.id}>{option.label} · {option.statusLabel}</option>)}
          </Select>
        </FormRow>
        {unsupportedScope ? <StatusBanner tone="warning" title="Comparison unavailable" detail={incompleteExternalScope ? "External GL dimension key and value must both be supplied. No unfiltered comparison was requested." : "Share-class scope is not supported by the posted-ledger comparison contract. Clear that scope before comparing; an unfiltered comparison is not a substitute."} />
          : !enabled || !bookId || !periodId ? <p role="status" className="text-sm">Choose an available posted book and period before comparing.</p>
          : current?.error ? <StatusBanner role="alert" tone="warning" title="Comparison unavailable" detail={<>{current.error} <Button variant="outline" size="sm" onClick={() => setReload((value) => value + 1)}>Retry comparison</Button></>} />
          : !result ? <p role="status" className="text-sm">Reading comparable posted journal populations…</p>
          : expectedBasis && String(result.accountingBasis ?? VALUE_STATE_LABELS.unavailable).toLowerCase() !== expectedBasis.toLowerCase() ? <StatusBanner tone="warning" title="Comparison unavailable" detail={`The response does not match the selected ${expectedBasis} basis. No substitute figures are shown.`} />
          : (result.measure ?? "Movements") !== measure ? <StatusBanner tone="warning" title="Comparison unavailable" detail="The response does not match the requested comparison measure. No substitute figures are shown." />
          : invalidReturnedSelection || changedReturnedPopulation || missingReturnedAccount ? <StatusBanner role="alert" tone="warning"
            title={changedReturnedPopulation ? "Posted population changed" : "Investigation context unavailable"}
            detail={<>{changedReturnedPopulation
              ? "The retained population differs from the comparison you left. No replacement figures are shown. Refresh the comparison to inspect the changed source content at the pinned cutoff."
              : missingReturnedAccount ? "The returned investigation account is absent from this source cut. Refresh the comparison to choose an available account."
              : "The return link is missing its pinned account, dates or population. Refresh the comparison to start a new investigation."} <Button variant="outline" size="sm" onClick={() => clearSelection(true)}>Refresh comparison</Button></>} />
          : result.status !== "Ready" || !result.baseline ? <StatusBanner tone="warning" title="Comparison unavailable" detail={result.reason ?? "A compatible prior posted period could not be established."} />
          : <>
            <ComparisonFrame frame={{ scope: result.bookName, currency: result.currency,
              basis: `${result.accountingBasis} basis · ${measure === "Movements" ? "posted account movements" : "cumulative closing balances"}`,
              current: { name: "Current", label: result.current.label, start: result.current.rangeStart, end: result.current.rangeEnd,
                state: result.current.isPartial ? "period to date" : "completed period" },
              prior: { name: "Prior", label: result.baseline.label, start: result.baseline.rangeStart, end: result.baseline.rangeEnd,
                state: result.baseline.isPartial ? "equivalent elapsed interval" : "completed period" } }} />
            {measure === "ClosingBalances" ? <p className="text-sm">Balances at {result.current.rangeEnd} and {result.baseline.rangeEnd}.</p> : null}
            <p className="text-xs text-muted-foreground">{copy.explanation} The source cut identifies contributing journals; individual amount support remains in journal proof.</p>
            <TableWorkbench<PostedComparisonLine> workbenchId={measure === "Movements" ? "accounting-period-comparison" : "accounting-period-closing-balance-comparison"} sourceKey={key}
              sourceDescription={`${result.bookName} · ${result.accountingBasis} · ${result.currency} · current ${result.current.rangeStart}–${result.current.rangeEnd} · prior ${result.baseline.rangeStart}–${result.baseline.rangeEnd} · population ${result.populationHash}`}
              exportContext={{ Measure: measure, "Ledger book": result.ledgerBookId, Fund: result.fundProfileId, Basis: result.accountingBasis, Currency: result.currency, "As of": result.asOf, "Current period": result.current.periodId, "Prior period": result.baseline.periodId, "Dimension scope": JSON.stringify(result.dimensions ?? {}) }}
              completePopulation getSearchText={(line) => `${line.accountName} ${line.accountType} ${line.symbol ?? ""}`}
              ariaLabel={measure === "Movements" ? "Posted period account comparison" : "Posted closing balance comparison"} rows={result.lines} getRowId={(line) => line.accountKey} emptyText={copy.empty}
              columns={[
                { id: "account", label: "Account", render: (line) => line.accountName, exportValue: (line) => line.accountName },
                { id: "current", label: `Current ${copy.column} · ${result.currency}`, align: "right", className: "tabular-nums", render: (line) => accountingDecimal(line.currentBalance), exportType: "decimal", exportValue: (line) => line.currentBalance },
                // Prior, variance and variance % from the server, flagged against the Accounting
                // materiality policy (UX Phase E).
                ...varianceColumns<PostedComparisonLine>({
                  prior: (line) => line.priorBalance, change: (line) => line.change, percent: (line) => line.percentChange,
                  formatAmount: accountingDecimal, formatPercent: (value) => `${formatTaxDecimal(roundDecimal(value, 2) ?? value, 2)}%`,
                  unit: result.currency, priorLabel: `Prior ${copy.column}`, policy: COMPARISON_MATERIALITY
                }),
                { id: "explain", label: "Investigate", render: (line) => <Button variant="ghost" size="sm"
                  aria-label={`Explain change for ${line.accountName}`} aria-expanded={selectedAccountKey === line.accountKey}
                  aria-controls={selectedAccountKey === line.accountKey ? `${id}-explanation` : undefined}
                  onClick={(event) => { explanationTrigger.current = event.currentTarget; setSelectedAccount({ key, accountKey: line.accountKey }); }}>Explain change</Button> }
              ]} />
            {COMPARISON_MATERIALITY.absoluteVariance != null
              ? <p className="text-xs text-muted-foreground">Variances over {formatCurrencyAmount(COMPARISON_MATERIALITY.absoluteVariance, result.currency, { context: "summary" })} are marked Material (Accounting materiality policy).</p>
              : null}
            {selectedAccountKey && result.lines.some(line => line.accountKey === selectedAccountKey) ? <AccountingPeriodExplanation
              key={`${key}:${result.populationHash}:${selectedAccountKey}`} id={`${id}-explanation`} comparison={result}
              accountKey={selectedAccountKey} dimensions={dimensions} service={service}
              onClose={() => clearSelection()}
              onRefresh={() => clearSelection(true)} /> : null}
            <TechnicalDetails label="Comparison source cut">
              <dl className="space-y-2 text-xs">
                <div><dt>Population fingerprint</dt><dd className="break-all font-mono">{result.populationHash}</dd></div>
                <div><dt>Policy</dt><dd>{result.accountingPolicyId} · {result.accountingPolicyVersion}</dd></div>
                <div><dt>Current journal identities</dt><dd className="break-all font-mono">{result.currentJournalIds.join(", ") || "No posted journals in range"}</dd></div>
                <div><dt>Baseline journal identities</dt><dd className="break-all font-mono">{result.baselineJournalIds.join(", ") || "No posted journals in range"}</dd></div>
              </dl>
            </TechnicalDetails>
          </>}
      </> : null}
    </section>
  );
}
