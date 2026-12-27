import { ReviewFacts } from "./review-facts";
import { ComparisonFrame } from "./comparison-frame";
import { formatTimestamp } from "@/lib/format";
import { StatusBanner } from "@/components/ui/status-banner";
import { Button } from "@/components/ui/button";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { varianceColumns } from "@/components/meridian/variance-columns";
import { formatTaxDecimal } from "@/lib/ledger-tax-results-format";
import { roundDecimal } from "@/lib/variance";
import type { MaterialityPolicy } from "@/lib/reporting-materiality";
import type { PeriodComparison, PeriodComparisonLine, PeriodComparisonWindow } from "@/lib/api/period-comparison.api";

/** Two places, negatives in parentheses, exact digits: the accounting display of a decimal. */
export function accountingAmount(value: string): string {
  const formatted = formatTaxDecimal(value, 2);
  return formatted.startsWith("-") ? `(${formatted.slice(1)})` : formatted;
}

export interface PeriodComparisonState<T extends PeriodComparison = PeriodComparison> {
  loading: boolean;
  error: string | null;
  result: T | null;
}

const framePeriod = (name: string, period: PeriodComparisonWindow | null) =>
  ({ name, label: period?.label ?? null, start: period?.start, end: period?.end, state: period?.isPartial ? "not final" : null });

/**
 * A prior-period comparison (UX Phase E): the two windows compared, a table of current, prior,
 * variance and variance %, with material variances flagged, and the source's notes on what the
 * figures include. Unavailable and incompatible comparisons say why instead of showing zeros.
 */
export function PeriodComparisonPanel({ title, state, onRetry, policy, workbenchId, currentLabel = "Current", priorLabel = "Prior", formatAmount = accountingAmount, countKeys = [] }: {
  title: string;
  state: PeriodComparisonState;
  onRetry?: () => void;
  policy?: MaterialityPolicy;
  workbenchId: string;
  currentLabel?: string;
  /** Names the second side in the frame, the table and exports when it is not a prior period. */
  priorLabel?: string;
  formatAmount?: (value: string) => string;
  /** Line keys whose figures are counts, shown without decimals. */
  countKeys?: readonly string[];
}) {
  const { loading, error, result } = state;
  const amount = (line: PeriodComparisonLine, value: string) => countKeys.includes(line.key) ? formatTaxDecimal(value, 0) : formatAmount(value);
  const source = result?.notes.find(note => note.startsWith("Source:"));
  const partial = [result?.current.isPartial && currentLabel, result?.baseline?.isPartial && priorLabel].filter(Boolean);
  return (
    <section aria-label={title} className="space-y-2" data-period-comparison={workbenchId}>
      <h3 className="text-sm font-semibold">{title}</h3>
      {loading ? <p role="status" className="text-sm text-muted-foreground">Loading the {priorLabel === "Prior" ? "prior-period " : ""}comparison…</p>
        : error ? <StatusBanner role="alert" tone="warning" title="Comparison unavailable" detail={<>{error}{onRetry ? <> <Button size="sm" variant="outline" onClick={onRetry}>Retry comparison</Button></> : null}</>} />
          : !result ? null
            : <>
              <div aria-live="polite"><ComparisonFrame frame={{ scope: result.subject, currency: result.currency, basis: result.basis,
                current: framePeriod(currentLabel, result.current), prior: framePeriod(priorLabel, result.baseline) }} /></div>
              <ReviewFacts lifecycle={result.status}
                freshness={result.generatedAt ? `Generated ${formatTimestamp(result.generatedAt)}` : "Generation time unavailable"}
                completeness={result.status !== "Ready" || !result.baseline || !result.lines.length ? "Comparison unavailable"
                  : partial.length ? `Not final: ${partial.join(" and ")}` : "Both sides supplied"}
                source={source?.slice(7).trim() || undefined} />
              {result.status !== "Ready" || !result.baseline ? <StatusBanner tone="warning"
                title={result.status === "Incompatible" ? "Incompatible periods" : "Comparison unavailable"}
                detail={result.reason ?? "No prior figures could be established."} /> :
                <TableWorkbench<PeriodComparisonLine> workbenchId={workbenchId} sourceKey={`${result.subject}:${result.current.end}:${result.baseline?.end ?? ""}`}
                  sourceDescription={`${result.subject} · ${currentLabel}: ${result.current.label} · ${priorLabel}: ${result.baseline?.label ?? "unavailable"}`}
                  exportContext={{ Subject: result.subject, Currency: result.currency ?? "Not stated", Basis: result.basis ?? "Not stated", [currentLabel]: result.current.label, [priorLabel]: result.baseline?.label ?? "Unavailable", Generated: result.generatedAt }}
                  completePopulation rows={result.lines} getRowId={(line) => line.key} ariaLabel={title}
                  getRowClassName={(line) => line.isTotal ? "font-semibold" : undefined}
                  emptyText="No figures to compare in these periods."
                  columns={[
                    { id: "label", label: "Line", rowHeader: true, render: (line) => line.label, exportValue: (line) => line.label },
                    { id: "current", label: `${currentLabel}${result.currency ? ` · ${result.currency}` : ""}`, align: "right", className: "tabular-nums",
                      render: (line) => amount(line, line.current), exportType: "decimal", exportValue: (line) => line.current, exportDisplay: (line) => amount(line, line.current) },
                    ...varianceColumns<PeriodComparisonLine>({
                      prior: (line) => line.prior, change: (line) => line.change, percent: (line) => line.percentChange,
                      formatAmount: (value, line) => amount(line, value), formatPercent: (value) => `${formatTaxDecimal(roundDecimal(value, 2) ?? value, 2)}%`,
                      priorLabel, unit: result.currency ?? undefined, policy, assessRow: (line) => !countKeys.includes(line.key)
                    })
                  ]} />}
                {result.notes.some(note => note !== source) ? <ul className="list-disc space-y-0.5 pl-5 text-xs text-muted-foreground">{result.notes.filter(note => note !== source).map((note) => <li key={note}>{note}</li>)}</ul> : null}
              </>}
    </section>
  );
}
