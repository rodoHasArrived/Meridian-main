import { useId, type ReactNode } from "react";
import { formatCount, pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { formatReportingMoney, formatReportingVariance } from "@/screens/reporting-portfolio-cuts";
import { ReportingCutMetric } from "@/screens/reporting-screen.shared-components";
import type { CrossFundReportingConsolidation } from "@/types";

function FigureGroup({ title, children }: { title: string; children: ReactNode }) {
  const titleId = useId();
  return (
    <section role="group" aria-labelledby={titleId} className="mt-3 border-t border-border/60 pt-2 text-xs">
      <h4 id={titleId} className="font-semibold text-foreground">{title}</h4>
      {children}
    </section>
  );
}

const metricGridClass = "mt-2 grid grid-cols-2 gap-x-3 gap-y-2 text-xs";

/**
 * A consolidation row's money in two groups that are never added together: fund accounts, and the
 * strategy runs beside them. An older host mixes the two, so its figures are not labelled as accounts.
 */
export function ConsolidationFigures({ row }: { row: CrossFundReportingConsolidation }) {
  const runs = row.strategyRuns ?? null;
  const combined = row.strategyRuns === undefined && row.runCount > 0;
  const money = (value: number) => row.accountCount === 0 && !combined
    ? VALUE_STATE_LABELS.unavailable : formatReportingMoney(value, row.currency);
  const runMoney = (value: number | null | undefined) =>
    value == null ? VALUE_STATE_LABELS.unavailable : formatReportingMoney(value, row.currency);
  return (
    <>
      <dl className={metricGridClass}>
        <ReportingCutMetric label="Funds" value={formatCount(row.fundCount)} />
        <ReportingCutMetric label="Entities" value={formatCount(row.entityCount)} />
      </dl>
      <FigureGroup title={combined ? "Fund accounts and strategy runs combined" : "Fund accounts"}>
        {combined ? (
          <p className="mt-1 leading-5 text-warning">
            This host adds {pluralizeCount(row.runCount, "strategy run")} into these figures. Do not read them as account balances.
          </p>
        ) : null}
        <dl className={metricGridClass}>
          <ReportingCutMetric label="Accounts" value={formatCount(row.accountCount)} />
          <ReportingCutMetric label="Cash" value={money(row.totalCash)} />
          <ReportingCutMetric label="Gross" value={money(row.grossExposure)} />
          <ReportingCutMetric label="Net" value={money(row.netExposure)} />
          <ReportingCutMetric label="Shadow NAV" value={money(row.shadowNav)} />
          <ReportingCutMetric label="Variance" value={row.accountCount === 0 && !combined
            ? VALUE_STATE_LABELS.unavailable : formatReportingVariance(row.shadowNavVariance, row.currency)} />
        </dl>
      </FigureGroup>
      <FigureGroup title="Strategy runs (not added to accounts)">
        {runs ? (
          <dl className={metricGridClass}>
            <ReportingCutMetric label="Runs" value={formatCount(runs.runCount)} />
            <ReportingCutMetric label="Run cash" value={runMoney(runs.cash)} />
            <ReportingCutMetric label="Run gross" value={runMoney(runs.grossExposure)} />
            <ReportingCutMetric label="Run net" value={runMoney(runs.netExposure)} />
            <ReportingCutMetric label="Run P&L" value={runMoney(runs.totalPnl)} />
            <ReportingCutMetric label="Run shadow NAV" value={runMoney(runs.shadowNav)} />
          </dl>
        ) : combined ? (
          <dl className={metricGridClass}>
            <ReportingCutMetric label="Runs" value={formatCount(row.runCount)} />
            <ReportingCutMetric label="Run P&L" value={runMoney(row.totalPnl)} />
          </dl>
        ) : (
          <p className="mt-1 leading-5 text-muted-foreground">
            {row.runCount > 0 ? "Strategy run figures are not available." : "No strategy runs in this row."}
          </p>
        )}
      </FigureGroup>
    </>
  );
}
