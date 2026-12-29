import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { FormGrid, FormRow } from "@/components/ui/form";
import { StatusBanner } from "@/components/ui/status-banner";
import { screenBonds } from "@/lib/api/bond-workflow.api";
import { describeApiError } from "@/lib/api-errors";
import { defaultBondScreeningFilters, readBondScreeningFilters, saveBondScreeningFilters, type BondScreeningFilters } from "./bond-screening-filters";
import type { BondMarketObservation, BondScreeningPage, BondScreeningQuery } from "@/types/bond-workflow.types";
import { TimeText } from "@/components/ui/time-text";
import { AsOfText } from "@/components/ui/as-of-text";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";

export interface BondResearchShortlist {
  criteria: BondScreeningQuery;
  securityIds: string[];
  labels: Record<string, string>;
  /** Set by a priced screen, so the comparison opens on the same dates and quotes. */
  economicAsOf?: string;
  settlementDate?: string;
  quotes?: Record<string, BondMarketObservation>;
}

interface BondScreeningPanelProps {
  asOf: string;
  knownAtUtc?: string;
  currentSecurityId?: string;
  onCandidate?: (securityId: string) => void;
  onShortlist?: (shortlist: BondResearchShortlist) => void;
  /** The filters behind the results on screen; null once they no longer apply. */
  onScreened?: (query: BondScreeningQuery | null) => void;
  savedFiltersScope?: string;
  screen?: typeof screenBonds;
}

const MAX_SHORTLIST_SIZE = 10;

function bondLabel(reference: BondScreeningPage["rows"][number]["reference"]) {
  return [reference.displayName, reference.primaryIdentifier].filter(Boolean).join(" · ") || reference.securityId;
}

export function BondScreeningPanel({
  asOf, knownAtUtc, currentSecurityId, onCandidate, onShortlist, onScreened, savedFiltersScope, screen = screenBonds
}: BondScreeningPanelProps) {
  const id = useId();
  const [filters, setFilters] = useState(() => defaultBondScreeningFilters(asOf, knownAtUtc));
  const { issuer, currency, coupon, from, through, callProtection, agency, ratings } = filters;
  const [result, setResult] = useState<BondScreeningPage | null>(null);
  const [query, setQuery] = useState<BondScreeningQuery | null>(null);
  const [shortlist, setShortlist] = useState<string[]>([]);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [storageMessage, setStorageMessage] = useState<string | null>(null);
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  function resetResults() {
    active.current?.abort();
    setPending(false);
    setResult(null);
    setQuery(null);
    setShortlist([]);
    setError(null);
    onScreened?.(null);
  }

  function edit(field: keyof BondScreeningFilters, value: string) {
    resetResults();
    setStorageMessage(null);
    setFilters((current) => ({ ...current, [field]: value }));
  }

  function manageSavedFilters(save: boolean) {
    if (!savedFiltersScope) return;
    try {
      if (save) {
        saveBondScreeningFilters(savedFiltersScope, filters);
        setStorageMessage("Filters saved in this browser.");
      } else {
        const saved = readBondScreeningFilters(savedFiltersScope);
        if (saved) {
          resetResults();
          setFilters(saved);
        }
        setStorageMessage(saved ? "Saved filters restored. Run the screen to load candidates." : "No screen filters are saved in this browser.");
      }
    } catch {
      setStorageMessage("The browser could not access saved filters.");
    }
  }

  function selectCandidate(securityId: string) {
    setShortlist((current) => current.includes(securityId)
      ? current.filter((id) => id !== securityId)
      : current.length < MAX_SHORTLIST_SIZE ? [...current, securityId] : current);
  }

  async function run(next: boolean) {
    active.current?.abort(); const controller = new AbortController(); active.current = controller; setError(null);
    const effectiveDate = onShortlist ? filters.asOf : asOf;
    const cutoff = onShortlist && filters.knownAt ? new Date(`${filters.knownAt}Z`) : null;
    if (!effectiveDate || !from || !through || from > through || (cutoff && !Number.isFinite(cutoff.valueOf()))
      || (ratings.trim() && !agency.trim())) {
      setError("Enter a valid economic date and ordered maturity dates. An exact rating filter needs a rating agency.");
      return;
    }
    const request: BondScreeningQuery = next && query && result?.nextCursor ? { ...query, cursor: result.nextCursor } : {
      asOf: effectiveDate, knownAtUtc: cutoff?.toISOString() ?? knownAtUtc ?? new Date().toISOString(), maturityFrom: from, maturityTo: through,
      issuer: issuer.trim() || null, currency: currency.trim() || null, couponKind: coupon || null,
      callProtectedThrough: callProtection || null, ratingAgency: agency.trim() || null,
      acceptedRatings: ratings.split(",").map((rating) => rating.trim()).filter(Boolean), pageSize: 25
    };
    if (!next) {
      setResult(null);
      setShortlist([]);
      onScreened?.(null);
    }
    setPending(true);
    try {
      const page = await screen(request, { signal: controller.signal, allowDevelopmentFallback: false });
      if (controller.signal.aborted) return;
      setQuery({ ...request, cursor: undefined });
      if (!next) onScreened?.({ ...request, cursor: undefined });
      setResult(next && result ? {
        ...page,
        rows: [...result.rows, ...page.rows.filter((candidate) =>
          !result.rows.some((row) => row.reference.securityId === candidate.reference.securityId))],
        gaps: [...result.gaps, ...page.gaps],
        limitations: [...new Set([...result.limitations, ...page.limitations])]
      } : page);
    } catch (failure) { if (!controller.signal.aborted) setError(describeApiError(failure, "Bond screening unavailable.").summary); }
    finally { if (!controller.signal.aborted) setPending(false); }
  }
  return <details className="rounded border border-border p-3"><summary className="cursor-pointer text-sm font-medium">{onShortlist ? "Screen bond opportunities" : "Find and screen comparison bonds"}</summary><form aria-label="Bond screening filters" onSubmit={(event) => { event.preventDefault(); void run(false); }} className="mt-3 space-y-3">
    <p className="text-xs text-muted-foreground">Server-side combined filters use bounded reference pages. Ratings retain their selected agency; missing terms or competing sources stay visible. {onShortlist ? "Choose an economic date and knowledge cutoff for the research." : `Economic date ${asOf} uses the calculation date above.`}</p>
    <FormGrid columns={3}>
      {onShortlist ? <>
        <FormRow label="Economic date (UTC)" labelFor={`${id}-as-of`}>
          <Input id={`${id}-as-of`} type="date" value={filters.asOf} onChange={(e) => edit("asOf", e.target.value)} required />
        </FormRow>
        <FormRow label="Screen knowledge cutoff (UTC)" labelFor={`${id}-known-at`} hint="Leave blank to use the time you run the screen.">
          <Input id={`${id}-known-at`} type="datetime-local" step="0.001" value={filters.knownAt} onChange={(e) => edit("knownAt", e.target.value)} />
        </FormRow>
      </> : null}
      <FormRow label="Screen issuer name" labelFor={`${id}-issuer`}><Input id={`${id}-issuer`} value={issuer} onChange={(e) => edit("issuer", e.target.value)} /></FormRow>
      <FormRow label="Screen currency" labelFor={`${id}-currency`}><Input id={`${id}-currency`} value={currency} maxLength={3} onChange={(e) => edit("currency", e.target.value)} /></FormRow>
      <FormRow label="Coupon structure" labelFor={`${id}-coupon`}><Select id={`${id}-coupon`} value={coupon} onChange={(e) => edit("coupon", e.target.value)}><option value="">Any coupon</option><option value="Fixed">Fixed</option><option value="ZeroCoupon">Zero coupon</option><option value="Floating">Floating / overnight</option><option value="InflationLinked">Inflation linked</option></Select></FormRow>
      <FormRow label="Maturity from" labelFor={`${id}-from`}><Input id={`${id}-from`} type="date" value={from} onChange={(e) => edit("from", e.target.value)} /></FormRow>
      <FormRow label="Maturity through" labelFor={`${id}-through`}><Input id={`${id}-through`} type="date" value={through} onChange={(e) => edit("through", e.target.value)} /></FormRow>
      <FormRow label="Call-protected through (optional)" labelFor={`${id}-call`}><Input id={`${id}-call`} type="date" value={callProtection} onChange={(e) => edit("callProtection", e.target.value)} /></FormRow>
      <FormRow label="Rating agency (source label)" labelFor={`${id}-agency`}><Input id={`${id}-agency`} value={agency} onChange={(e) => edit("agency", e.target.value)} /></FormRow>
      <FormRow label="Accepted rating labels (comma separated)" labelFor={`${id}-ratings`}><Input id={`${id}-ratings`} value={ratings} onChange={(e) => edit("ratings", e.target.value)} /></FormRow>
    </FormGrid>
    <div className="flex flex-wrap gap-2">
      <Button type="submit" variant="outline" disabled={pending}>{pending ? "Screening retained bonds…" : "Screen comparison bonds"}</Button>
      {savedFiltersScope ? <>
        <Button type="button" variant="outline" onClick={() => manageSavedFilters(true)}>Save filters in this browser</Button>
        <Button type="button" variant="outline" onClick={() => manageSavedFilters(false)}>Restore saved filters</Button>
      </> : null}
    </div>
    {storageMessage ? <p role="status" className="text-xs">{storageMessage}</p> : null}
    {error ? <StatusBanner role="alert" tone="danger" title="Bond screening unavailable" detail={error} /> : null}
    {result ? <section aria-label="Bond screening results" className="space-y-3">
      {result.limitations.length ? <StatusBanner tone="warning" title="Screening evidence scope" detail={<ul>{result.limitations.map((limitation, index) => <li key={index}>{limitation}</li>)}</ul>} /> : null}
      <DenseDataTable
        ariaLabel="Server-screened comparison candidates"
        caption="Server-screened comparison candidates"
        emptyText="No matching bonds in this bounded result."
        maxVisibleRows={null}
        rows={result.rows.map((row, index) => ({ row, index }))}
        getRowId={({ row, index }) => `${row.reference.securityId}-${index}`}
        columns={[
          {
            id: "security", label: "Security / issuer", rowHeader: true, className: "max-w-64 break-all", render: ({ row }) => <>{row.reference.displayName || row.reference.issuerName || "Bond"}
              {row.reference.displayName && row.reference.issuerName ? <span className="block">{row.reference.issuerName}</span> : null}
              <span className="block font-mono">{row.reference.primaryIdentifier || row.reference.securityId}</span>
              {row.reference.primaryIdentifier ? <span className="block font-mono">{row.reference.securityId}</span> : null}</>
          },
          { id: "currency", label: "Currency", render: ({ row }) => row.reference.currency },
          { id: "maturity", label: "Maturity", render: ({ row }) => row.reference.lifecycle?.maturityDate ?? "Unavailable" },
          { id: "coupon", label: "Coupon", render: ({ row }) => row.reference.couponStructure?.kind ?? row.reference.accrualConvention?.couponKind ?? "Unavailable" },
          { id: "ratings", label: "Agency ratings", render: ({ row }) => row.ratings.length ? row.ratings.map((rating) => <p key={rating.observationId}>{rating.input.ratingAgency} · {rating.input.rating} · {rating.input.sourceName}</p>) : "No retained rating" },
          { id: "evidence", label: "Evidence / comparison", render: ({ row }) => <>{row.gaps.map((gap, gapIndex) => <p key={gapIndex}>{gap}</p>)}{onShortlist ? <label className="flex items-center gap-2">
        <input type="checkbox" checked={shortlist.includes(row.reference.securityId)}
          disabled={shortlist.length >= MAX_SHORTLIST_SIZE && !shortlist.includes(row.reference.securityId)}
          onChange={() => selectCandidate(row.reference.securityId)} />
        Select {bondLabel(row.reference)}
      </label> : <Button type="button" size="sm" variant="outline" disabled={row.reference.securityId === currentSecurityId}
        onClick={() => onCandidate?.(row.reference.securityId)}>{row.reference.securityId === currentSecurityId ? "Current bond" : "Add comparison candidate"}</Button>}</> }
        ]}
      />
      {query ? <p className="text-xs text-muted-foreground">Economic date <AsOfText value={query.asOf} /> · Knowledge cutoff <TimeText value={query.knownAtUtc} precision="second" /></p> : null}
      {onShortlist && query ? <div className="flex flex-wrap items-center gap-2">
        <Button type="button" size="sm" disabled={pending || shortlist.length < 2}
          onClick={() => onShortlist({
            criteria: query, securityIds: shortlist,
            labels: Object.fromEntries(result.rows.filter((row) => shortlist.includes(row.reference.securityId))
              .map(({ reference }) => [reference.securityId, bondLabel(reference)]))
          })}>Open selected bonds in comparison</Button>
        <span role="status" className="text-xs text-muted-foreground">{shortlist.length} selected · select 2–{MAX_SHORTLIST_SIZE} bonds</span>
      </div> : null}
      {result.gaps.length ? <details><summary className="cursor-pointer text-xs">Source coverage gaps ({result.gaps.length})</summary><ul className="space-y-1 pt-2 text-xs">{result.gaps.map((gap, index) => <li className="break-all" key={index}>{gap.securityId}: {gap.reason}</li>)}</ul></details> : null}
      {result.nextCursor ? <Button type="button" variant="outline" disabled={pending} onClick={() => void run(true)}>Load next screened page</Button> : <p className="text-xs text-muted-foreground">End of the returned screening population.</p>}
    </section> : null}
  </form></details>;
}
