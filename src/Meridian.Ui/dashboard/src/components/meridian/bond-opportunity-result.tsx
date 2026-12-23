import { useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import type { BondResearchShortlist } from "@/components/meridian/bond-screening-panel";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { LocalDateText } from "@/components/ui/local-date-text";
import { TimeText } from "@/components/ui/time-text";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { BondHoldingsOverlapResult, BondOpportunityMetric, BondOpportunityResult, BondOpportunityRow } from "@/types/bond-opportunity.types";
import { BondHoldingsOverlapCell, BondHoldingsOverlapForm } from "./bond-holdings-overlap";
import { BOND_OPPORTUNITY_METRICS, BOND_QUOTE_CATEGORIES, BOND_STATUS_LABELS, bondMetricText } from "./bond-opportunity-metrics";

const MAX_SELECTED = 10;

function bondName(row: BondOpportunityRow) {
  return [row.displayName, row.primaryIdentifier].filter((part, index, all) => part && all.indexOf(part) === index).join(" · ") || row.securityId;
}

/**
 * Hands the chosen bonds to the existing comparison with the dates and quotes shown here. A bond
 * read on several quotes goes without one, so the researcher still makes that choice.
 */
function toShortlist(result: BondOpportunityResult, selected: string[]): BondResearchShortlist {
  const rows = selected.map((securityId) => result.rows.find((row) => row.securityId === securityId)!);
  return {
    // Same instant, in the "Z" form the comparison's date inputs read; every digit is kept.
    criteria: { ...result.request.terms, knownAtUtc: result.request.terms.knownAtUtc.replace(/\+00:00$/, "Z"), cursor: undefined },
    securityIds: selected,
    labels: Object.fromEntries(rows.map((row) => [row.securityId, bondName(row)])),
    economicAsOf: result.economicAsOf,
    settlementDate: result.request.settlementDate,
    quotes: Object.fromEntries(rows.filter((row) => row.readings.length === 1).map((row) => [row.securityId, row.readings[0].quote]))
  };
}

export function BondOpportunityResultView({ result, label, onShortlist }: {
  result: BondOpportunityResult;
  label: string;
  onShortlist?: (shortlist: BondResearchShortlist) => void;
}) {
  const [selected, setSelected] = useState<string[]>([]);
  const [overlap, setOverlap] = useState<BondHoldingsOverlapResult | null>(null);
  const ranked = BOND_OPPORTUNITY_METRICS.find((row) => row.metric === result.request.rankBy)!;
  const used = new Set<BondOpportunityMetric>(["YieldToWorst", "Duration", result.request.rankBy,
    ...(result.request.criteria ?? []).map((row) => row.metric)]);

  const columns: DenseDataTableColumn<BondOpportunityRow>[] = [
    { id: "order", label: "Order", render: (row) => row.rank.position ? <>{row.rank.position} of {row.rank.outOf}
      <span className="block text-xs text-muted-foreground">{row.rank.group}</span></>
      : <span className="block max-w-48 whitespace-normal text-xs text-muted-foreground">{row.rank.reason ?? "Not ordered"}</span> },
    { id: "bond", label: "Bond", rowHeader: true, render: (row) => <div className="min-w-56 max-w-64 whitespace-normal">
      <span>{bondName(row)}</span>
      <span className="block text-xs text-muted-foreground">{row.issuerName ?? "Issuer not recorded"}</span>
      <span className="block break-all font-mono text-xs text-muted-foreground">{row.securityId}</span></div> },
    { id: "terms", label: "Terms", render: (row) => <>{row.currency} · {row.maturityDate ? <LocalDateText value={row.maturityDate} /> : "No maturity"}
      <span className="block text-xs text-muted-foreground">{row.couponKind ?? "Coupon unknown"}{row.isCallable ? " · callable" : ""}</span>
      {row.ratings.map((rating) => <span key={`${rating.agency}-${rating.sourceName}`} className="block text-xs text-muted-foreground">{rating.agency} {rating.rating} ({rating.sourceName})</span>)}</> },
    ...BOND_OPPORTUNITY_METRICS.filter((row) => used.has(row.metric)).map(({ metric, label: heading }) => ({
      id: metric, label: heading, render: (row: BondOpportunityRow) => row.readings.length ? row.readings.map((reading) => {
        const value = reading.metrics.find((item) => item.metric === metric);
        return <span key={reading.quote.observationId} className="block font-mono" title={value?.reason ?? undefined}>{bondMetricText(metric, value?.value)}</span>;
      }) : VALUE_STATE_LABELS.unavailable
    })),
    { id: "quote", label: "Retained quote", render: (row) => row.readings.length ? row.readings.map(({ quote }) =>
      <span key={quote.observationId} className="block">{String(quote.input.value)} · {quote.input.sourceName}
        <span className="block text-xs text-muted-foreground">{BOND_QUOTE_CATEGORIES.find((item) => item.category === quote.input.quote?.category)?.label}, <LocalDateText value={quote.input.economicDate} /></span></span>)
      : "None" },
    { id: "standing", label: "Standing", render: (row) => <div className="max-w-64 whitespace-normal">
      <Badge variant={row.shortlisted ? "success" : row.status === "DoesNotQualify" ? "outline" : "warning"}>{BOND_STATUS_LABELS[row.status]}</Badge>
      {row.shortlisted && row.status !== "Qualifies" ? <span className="block text-xs">Shortlisted as unverified</span> : null}
      {row.statusReason ? <span className="block text-xs text-muted-foreground">{row.statusReason}</span> : null}
      {row.restrictions.map((restriction) => <span key={restriction} className="block text-xs">{restriction}</span>)}</div> },
    ...(overlap ? [{ id: "holdings", label: "Account holdings", render: (row: BondOpportunityRow) =>
      <BondHoldingsOverlapCell row={overlap.rows.find((item) => item.securityId === row.securityId)} /> }] : []),
    ...(onShortlist ? [{ id: "select", label: "Compare", render: (row: BondOpportunityRow) => <Checkbox
      aria-label={`Compare ${bondName(row)} (${row.securityId})`} checked={selected.includes(row.securityId)}
      disabled={selected.length >= MAX_SELECTED && !selected.includes(row.securityId)}
      onCheckedChange={(checked) => setSelected((current) => checked ? [...current, row.securityId] : current.filter((id) => id !== row.securityId))} /> }] : [])
  ];

  const shortlisted = result.rows.filter((row) => row.shortlisted).length;
  return <section aria-label={label} className="space-y-3">
    <p role="status" className="text-sm">{shortlisted} of {result.rows.length} matching bonds shortlisted, ordered by {ranked.label.toLowerCase()} within each currency and cash-flow basis.</p>
    <p className="text-xs text-muted-foreground">Quotes known by <TimeText value={result.request.terms.knownAtUtc} precision="second" /> · common settlement <LocalDateText value={result.request.settlementDate} />
      {result.request.funding ? ` · funding ${bondMetricText("Yield", result.request.funding.annualEffectiveRate)} ${result.request.funding.currency}, your assumption` : ""}</p>
    {result.coverage.length ? <ul aria-label="Coverage" className="space-y-1 text-xs">{result.coverage.map((row) =>
      <li key={`${row.status}-${row.cause}`}><strong>{row.bonds}</strong> {BOND_STATUS_LABELS[row.status].toLowerCase()}: {row.cause}</li>)}</ul> : null}
    {/* Wide rows scroll inside the table instead of widening the page. */}
    <div className="contain-inline-size"><DenseDataTable ariaLabel={`${label} table`} caption={null} columns={columns} rows={result.rows} maxVisibleRows={null}
      getRowId={(row) => row.securityId} emptyText="No bond matches the reference-term filters." /></div>
    <BondHoldingsOverlapForm result={result} overlap={overlap} onOverlap={setOverlap} />
    {result.termsGaps.length ? <details><summary className="cursor-pointer text-xs">Bonds left out because their reference evidence is missing ({result.termsGaps.length})</summary>
      <ul className="space-y-1 pt-2 text-xs">{result.termsGaps.map((gap, index) => <li className="break-all" key={index}>{gap.securityId}: {gap.reason}</li>)}</ul></details> : null}
    <details><summary className="cursor-pointer text-xs">What this screen does not establish</summary>
      <ul className="list-disc space-y-1 pl-4 pt-2 text-xs">{result.limitations.map((limitation) => <li key={limitation}>{limitation}</li>)}</ul></details>
    {onShortlist ? <div className="flex flex-wrap items-center gap-2">
      <Button type="button" size="sm" disabled={selected.length < 2} onClick={() => onShortlist(toShortlist(result, selected))}>Compare selected bonds on these quotes</Button>
      <span className="text-xs text-muted-foreground">{selected.length} selected · choose 2–{MAX_SELECTED}</span></div> : null}
  </section>;
}
