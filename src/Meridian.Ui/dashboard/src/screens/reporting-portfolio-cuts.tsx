import { useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { formatCurrency as formatCurrencyAmount } from "@/lib/format";
import type { PortfolioReportingCut } from "@/types";
import { ReportingCutMetric } from "./reporting-screen.shared-components";
import { ReportingCutCashBasis } from "./reporting-cut-cash-basis";

const pageSize = 6;

export function ReportingPortfolioCuts({ cuts }: { cuts: PortfolioReportingCut[] }) {
  const [search, setSearch] = useState("");
  const [page, setPage] = useState(0);
  const query = search.trim().toLowerCase();
  const matches = cuts.filter(cut => [cut.label, cut.kind, cut.cutId].some(value => value.toLowerCase().includes(query)));
  const pages = Math.ceil(matches.length / pageSize);
  const current = Math.min(page, Math.max(0, pages - 1));
  const start = current * pageSize;

  return <div className="space-y-3">
    <div className="flex flex-wrap items-end gap-3 text-sm">
      <label>Find a cut by name, kind or ID
        <Input type="search" value={search} onChange={event => { setSearch(event.target.value); setPage(0); }} />
      </label>
      <p role="status" className="py-2">{matches.length
        ? `Showing ${start + 1}–${Math.min(start + pageSize, matches.length)} of ${matches.length} cuts`
        : "No matching cuts. Clear the search to see all cuts."}</p>
      {pages > 1 && <>
        <Button variant="outline" size="sm" aria-disabled={!current} onClick={() => { if (current > 0) setPage(current - 1); }}>Previous cuts</Button>
        <Button variant="outline" size="sm" aria-disabled={current + 1 >= pages} onClick={() => { if (current + 1 < pages) setPage(current + 1); }}>Next cuts</Button>
      </>}
    </div>
    <div role="list" aria-label="Portfolio reporting cut rows" className="grid gap-3 lg:grid-cols-3">
      {matches.slice(start, start + pageSize).map((cut) => (
        <div
          key={JSON.stringify([cut.cutId, cut.versionStamp, cut.asOf, cut.tags])}
          role="listitem"
          aria-label={`${cut.label} ${cut.kind} portfolio reporting cut`}
          className="rounded-md border border-border/70 bg-secondary/20 px-3 py-2"
        >
          <div className="flex flex-wrap items-start justify-between gap-2">
            <span className="min-w-0">
              <span className="block font-semibold text-foreground">{cut.label}</span>
              <span className="mt-1 block break-all font-mono text-xs text-muted-foreground">{cut.cutId}</span>
            </span>
            <Badge variant="outline">{cut.kind}</Badge>
          </div>
          <dl className="mt-3 grid grid-cols-2 gap-x-3 gap-y-2 text-xs">
            <ReportingCutMetric label="Gross" value={formatReportingMoney(cut.grossExposure, cut.currency)} />
            <ReportingCutMetric label="Net" value={formatReportingMoney(cut.netExposure, cut.currency)} />
            <ReportingCutMetric label="P&L" value={formatReportingMoney(cut.totalPnl, cut.currency)} />
            <ReportingCutMetric label="Shadow NAV" value={formatReportingMoney(cut.shadowNav, cut.currency)} />
            <ReportingCutMetric label="Variance" value={formatReportingVariance(cut.shadowNavVariance, cut.currency)} />
          </dl>
          <ReportingCutCashBasis cut={cut} />
          <p className="mt-2 break-all text-xs text-muted-foreground">
            {cut.sourceCount} source{cut.sourceCount === 1 ? "" : "s"} · {cut.versionStamp ?? cut.asOf}
          </p>
        </div>
      ))}
    </div>
  </div>;
}

export function formatReportingMoney(value: number, currency: string): string {
  return formatCurrencyAmount(value, { currency, maximumFractionDigits: Math.abs(value) >= 1000 ? 0 : 2 });
}

export function formatReportingVariance(value: number | null, currency: string): string {
  return value === null ? "Not available" : formatReportingMoney(value, currency);
}
