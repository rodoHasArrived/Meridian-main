import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { StatusBanner as Banner, type StatusBannerProps } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { describeApiError } from "@/lib/api-errors";
import { formatIncomeAmount } from "@/lib/income-movement-waterfall";
import { redactReportingCredentialText as redact } from "@/lib/reporting-link-safety";
import type { IncomeComparisonRun } from "@/types/reporting-income-comparison";

type Request<T> = (signal: AbortSignal) => Promise<T>;
interface RequestState<T> { data?: T; busy?: boolean; error?: string }

/** Key each reader by its full evidence identity. Changing scope discards both data and in-flight requests. */
export function useRetainedEvidence<T>(initial?: Request<T>) {
  const [first] = useState(() => initial);
  const [state, setState] = useState<RequestState<T>>({ busy: !!first });
  const active = useRef<AbortController | null>(null);
  const reset = useCallback(() => {
    active.current?.abort();
    setState({});
  }, []);
  const run = useCallback(async (request: Request<T>) => {
    active.current?.abort();
    const controller = new AbortController();
    active.current = controller;
    setState({ busy: true });
    try {
      const data = await request(controller.signal);
      if (!controller.signal.aborted) {
        setState({ data });
        return data;
      }
    } catch (error) {
      if (!controller.signal.aborted) {
        setState({ error: redact(describeApiError(error, "The retained evidence could not be verified.").summary) });
      }
    }
  }, []);
  useEffect(() => {
    if (first) void run(first);
    return () => active.current?.abort();
  }, [first, run]);
  return { ...state, run, reset };
}

export function FinancialNotice(props: StatusBannerProps) {
  return <Banner {...props} className="[&>.font-mono]:text-foreground" />;
}

export function EvidenceStatus({ state, retry }: { state: RequestState<unknown>; retry?: () => void }) {
  if (state.busy) return <p role="status" className="text-sm text-muted-foreground">Checking retained evidence…</p>;
  if (!state.error) return null;
  return <FinancialNotice role="alert" tone="danger" title="Evidence check failed"
    detail={<>{state.error} {retry ? <Button type="button" size="sm" variant="outline" onClick={retry}>Retry</Button> : null}</>} />;
}

export function EvidenceDisclosure({ label, children, open = false }: { label: string; children: ReactNode; open?: boolean }) {
  const [expanded, setExpanded] = useState(open);
  return <TechnicalDetails label={label} open={expanded} onToggle={event => setExpanded(event.currentTarget.open)}>
    {expanded ? children : null}
  </TechnicalDetails>;
}

export function runLabel(run: IncomeComparisonRun) {
  const revision = run.revision === null ? run.status : `revision ${run.revision} · ${run.status}`;
  return redact(`${run.publicationLabel} · ${revision} · ${run.periodId} · ${run.asOfDate} · ${run.currency} · ${run.runId}`);
}

export function ReportLink({ runId, children }: { runId: string; children?: ReactNode }) {
  return <Link className="break-all text-primary underline underline-offset-2"
    to={`/reporting/runs/detail?runId=${encodeURIComponent(runId)}`}>{children ?? redact(runId)}</Link>;
}

interface EvidenceColumn<T> {
  label: string;
  value: (row: T) => string;
  currency?: string;
  signed?: boolean;
}

/** Display formatting remains separate from exact decimal text in the evidence export. */
export function EvidenceTable<T>({ id, title, source, rows, fields, inspect, currency }: {
  id: string; title: string; source: string; rows: T[]; fields: EvidenceColumn<T>[];
  inspect?: (row: T) => ReactNode; currency?: string;
}) {
  type Indexed = { row: T; index: number };
  const columns = fields.map<TableWorkbenchColumn<Indexed>>(({ label, value, currency: denomination, signed }, index) => {
    const raw = (item: Indexed) => redact(value(item.row));
    const display = (item: Indexed) => denomination ? formatIncomeAmount(raw(item), denomination, signed) : raw(item);
    return {
      id: label, label, rowHeader: index === 0, numeric: !!denomination, wrap: !denomination,
      render: item => <span className={denomination ? "font-mono tabular-nums" : "break-words [overflow-wrap:anywhere]"}>{display(item)}</span>,
      exportType: denomination ? "decimal" : "text", exportValue: raw, exportDisplay: display
    };
  });
  if (inspect) columns.push({ id: "inspect", label: "Evidence", render: item => inspect(item.row) });
  return <TableWorkbench<Indexed> workbenchId={`financial-${id}`} sourceKey={source}
    rows={rows.map((row, index) => ({ row, index }))} columns={columns} getRowId={item => String(item.index)}
    getSearchText={item => fields.map(field => redact(field.value(item.row))).join(" ")}
    ariaLabel={title} caption={title} compactToolbar completePopulation
    sourceDescription="All returned records for this retained selection. Credential text is redacted."
    exportContext={{ Source: redact(source), ...(currency ? { Currency: currency } : {}) }} emptyText="No records in this selection." />;
}
