import { useEffect, useMemo, useState } from "react";
import { ChartCard } from "@/components/charts/ChartCard";
import { EquityCurve } from "@/components/charts/EquityCurve";
import { Button } from "@/components/ui/button";
import { getNavTrend, type FundNavTrend } from "@/lib/api/period-comparison.api";
import type { ApiRequestOptions } from "@/lib/api";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { formatCurrency, VALUE_STATE_LABELS } from "@/lib/format";
import { accountingAmount } from "@/components/meridian/period-comparison-panel";

type NavTrendService = (query: { fundProfileId: string; months?: number }, options?: ApiRequestOptions) => Promise<FundNavTrend>;

/**
 * Ledger NAV at each of the last month-ends, ending with NAV now (UX Phase E follow-up), and the
 * securities exposure (long, short, gross) at the same dates when the ledger holds any. Every point
 * is the posted ledger as it stood on that date. The plotted values are listed in tables.
 */
export function NavTrendChart({ fundProfileId, months = 12, service = getNavTrend }: { fundProfileId: string; months?: number; service?: NavTrendService }) {
  const key = `${fundProfileId}:${months}`;
  const [result, setResult] = useState<{ key: string; trend?: FundNavTrend; error?: string } | null>(null);
  const [retry, setRetry] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    setResult(null);
    service({ fundProfileId, months }, { signal: controller.signal }).then(
      (trend) => { if (!controller.signal.aborted) setResult({ key, trend }); },
      (failure: unknown) => { if (!controller.signal.aborted) setResult({ key, error: failure instanceof Error ? failure.message : "The NAV trend could not be loaded." }); }
    );
    return () => controller.abort();
    // `service` is a stable import or test seam; `key` covers the request.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, retry]);
  const active = result?.key === key ? result : null;
  const points = useMemo(() => active?.trend?.points ?? [], [active]);
  const latest = points.at(-1)?.asOf;
  const windowLabel = points.length >= 2
    ? `${points.length - 1} prior month-end${points.length === 2 ? "" : "s"} and latest as of ${latest}`
    : null;
  const accessibleData = useMemo(() => ({
    caption: `Ledger NAV through ${latest}, ${active?.trend?.currency}`,
    columns: ["As of", "NAV"],
    rows: points.map((point) => [point.asOf, accountingAmount(point.totalNav)])
  }), [points, latest, active?.trend?.currency]);
  const exposures = useMemo(() => points.map(point =>
    [point.longExposure, point.shortExposure, point.grossExposure, point.netExposure]
  ), [points]);
  const exposureData = useMemo(() => ({
    caption: `Securities exposure through ${latest}, ${active?.trend?.currency}`,
    columns: ["As of", "Long", "Short", "Gross", "Net"],
    rows: exposures.map((row, index) => [points[index]!.asOf, ...row.map(value =>
      value == null ? VALUE_STATE_LABELS.unavailable : accountingAmount(value))])
  }), [exposures, points, latest, active?.trend?.currency]);
  // EquityCurve requires continuous numeric series. Never interpolate or zero-fill gaps.
  const complete = exposures.every(row => row.every(value => value != null));
  const hasExposure = points.length >= 2 && exposures.some(row =>
    row.some(value => value != null && (!complete || Number(value) !== 0)));

  return (
    <section aria-label="NAV trend" className="space-y-2" data-chart-table="nav-trend">
      <h3 className="text-sm font-semibold">NAV{windowLabel ? `, ${windowLabel}` : " trend"}</h3>
      {!active ? <p role="status" className="text-sm text-muted-foreground">Loading the NAV trend…</p>
        : active.error ? <div role="status" className="space-y-2 text-sm"><p>{active.error}</p><Button size="sm" variant="outline" onClick={() => setRetry((value) => value + 1)}>Retry NAV trend</Button></div>
          : points.length < 2 ? <p role="status" className="text-sm text-muted-foreground">At least two dates with ledger NAV are needed for a trend.</p>
            : <ChartCard title={`Ledger NAV · ${active.trend!.currency}`} subtitle={`${points[0]!.asOf} to ${points.at(-1)!.asOf}`} height={240}>
              <EquityCurve labels={points.map((point) => point.asOf)} valueFmt={(value) => formatCurrency(value, { currency: active.trend!.currency, notation: "compact", maximumFractionDigits: 2 })}
                series={[{ label: "NAV", color: "var(--chart-equity, #2E7655)", points: points.map((point) => Number(point.totalNav)) }]}
                ariaLabel={`Ledger NAV from ${points[0]!.asOf} to ${points.at(-1)!.asOf}`} accessibleData={accessibleData} />
            </ChartCard>}
      {hasExposure ? <section aria-label="Exposure trend" className="space-y-2" data-chart-table="exposure-trend">
        <h3 className="text-sm font-semibold">Exposure, {windowLabel}</h3>
        {complete ? <ChartCard title={`Securities exposure · ${active!.trend!.currency}`} subtitle={`${points[0]!.asOf} to ${points.at(-1)!.asOf}`} height={220}>
          <EquityCurve labels={points.map((point) => point.asOf)} valueFmt={(value) => formatCurrency(value, { currency: active!.trend!.currency, notation: "compact", maximumFractionDigits: 2 })}
            series={[
              { label: "Long", color: "var(--chart-up, #2E7655)", points: points.map((point) => Number(point.longExposure!)) },
              { label: "Short", color: "var(--chart-dn, #B54B42)", points: points.map((point) => Number(point.shortExposure!)) },
              { label: "Gross", color: "var(--chart-series-1, #29323A)", points: points.map((point) => Number(point.grossExposure!)) }
            ]}
            ariaLabel={`Securities exposure from ${points[0]!.asOf} to ${points.at(-1)!.asOf}`} accessibleData={exposureData} />
        </ChartCard> : <>
          <p className="text-sm text-muted-foreground">Exposure data is incomplete. The table shows the reported amounts in {active?.trend?.currency}.</p>
          <DenseDataTable<string[]> rows={exposureData.rows} getRowId={row => row[0]!} ariaLabel={exposureData.caption}
            emptyText="No exposure data" columns={exposureData.columns.map((label, index) => ({
              id: label, label, align: index === 0 ? "left" : "right", render: (row: string[]) => row[index]
            }))} />
        </>}
      </section> : null}
      {active?.trend?.notes.length ? <ul className="list-disc space-y-0.5 pl-5 text-xs text-muted-foreground">{active.trend.notes.map((note) => <li key={note}>{note}</li>)}</ul> : null}
    </section>
  );
}
