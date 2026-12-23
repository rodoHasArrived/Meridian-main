import { useEffect, useId, useRef, useState, type FormEvent } from "react";
import type { BondResearchShortlist } from "@/components/meridian/bond-screening-panel";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TextArea } from "@/components/ui/text-area";
import { describeApiError } from "@/lib/api-errors";
import { retainBondOpportunityStudy, screenBondOpportunities } from "@/lib/api/bond-opportunity.api";
import { DECIMAL_LITERAL, shiftDecimalPoint } from "@/lib/bond-decimal-format";
import type { BondOpportunityMetric, BondOpportunityRequest, BondOpportunityResult, BondQuoteCategory } from "@/types/bond-opportunity.types";
import type { BondScreeningQuery } from "@/types/bond-workflow.types";
import { BOND_OPPORTUNITY_METRICS, BOND_QUOTE_CATEGORIES, bondMetricUnit } from "./bond-opportunity-metrics";
import { BondOpportunityResultView } from "./bond-opportunity-result";

type Bounds = Partial<Record<BondOpportunityMetric, { minimum: string; maximum: string }>>;

/** Prices every bond the terms screen matched on retained quotes, then filters and orders them. */
export function BondOpportunityPricing({ terms, onShortlist, onSaved }: {
  terms: BondScreeningQuery;
  onShortlist: (shortlist: BondResearchShortlist) => void;
  onSaved?: () => void;
}) {
  const id = useId();
  const [settlement, setSettlement] = useState(terms.asOf);
  const [categories, setCategories] = useState<BondQuoteCategory[]>(["EvaluatedValuation", "IndicativeQuote", "ExecutableQuote"]);
  const [maxAge, setMaxAge] = useState("7");
  const [provider, setProvider] = useState("");
  const [bounds, setBounds] = useState<Bounds>({});
  const [fundingRate, setFundingRate] = useState("");
  const [fundingCurrency, setFundingCurrency] = useState(terms.currency ?? "");
  const [rankBy, setRankBy] = useState<BondOpportunityMetric>("YieldToWorst");
  const [order, setOrder] = useState<BondOpportunityRequest["order"]>("HighestFirst");
  const [missingData, setMissingData] = useState<BondOpportunityRequest["missingData"]>("Exclude");
  const [excluded, setExcluded] = useState("");
  const [name, setName] = useState("");
  const [result, setResult] = useState<BondOpportunityResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [saved, setSaved] = useState<string | null>(null);
  const [pending, setPending] = useState<"screen" | "save" | null>(null);
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  function edit(change: () => void) {
    active.current?.abort(); setPending(null); setResult(null); setError(null); setSaved(null); change();
  }

  function readRequest(): BondOpportunityRequest | string {
    if (!categories.length) return "Choose at least one kind of quote.";
    if (!/^\d{1,3}$/.test(maxAge.trim())) return "Enter the oldest quote to accept as a whole number of days.";
    if (!settlement) return "Enter a settlement date.";
    const criteria = [];
    for (const { metric, label, unit } of BOND_OPPORTUNITY_METRICS) {
      const { minimum = "", maximum = "" } = bounds[metric] ?? {};
      if (!minimum.trim() && !maximum.trim()) continue;
      if ([minimum, maximum].some((bound) => bound.trim() && !DECIMAL_LITERAL.test(bound.trim()))) return `Enter plain numbers for ${label.toLowerCase()}.`;
      const exact = (bound: string) => !bound.trim() ? null : unit === "%" ? shiftDecimalPoint(bound, -2) : bound.trim();
      criteria.push({ metric, minimum: exact(minimum), maximum: exact(maximum) });
    }
    if (fundingRate.trim() && (!DECIMAL_LITERAL.test(fundingRate.trim()) || !/^[A-Za-z]{3}$/.test(fundingCurrency.trim()))) {
      return "Enter the funding rate as a number and its three-letter currency.";
    }
    if (!fundingRate.trim() && (rankBy === "YieldOverFunding" || criteria.some((row) => row.metric === "YieldOverFunding"))) {
      return "Yield over funding needs your funding rate.";
    }
    return {
      terms: { ...terms, cursor: undefined }, settlementDate: settlement,
      quotes: { categories, maxAgeDays: Number(maxAge), providerId: provider.trim() || null },
      criteria, rankBy, order, missingData,
      funding: fundingRate.trim() ? { annualEffectiveRate: shiftDecimalPoint(fundingRate, -2), currency: fundingCurrency.trim().toUpperCase() } : null,
      excludedIssuers: excluded.split(/\r?\n/).map((line) => line.trim()).filter(Boolean)
    };
  }

  async function run(event: FormEvent) {
    event.preventDefault();
    active.current?.abort(); setResult(null); setSaved(null); setPending(null);
    const request = readRequest();
    if (typeof request === "string") { setError(request); return; }
    const controller = new AbortController(); active.current = controller;
    setError(null); setPending("screen");
    try {
      const response = await screenBondOpportunities(request, { signal: controller.signal });
      if (!controller.signal.aborted) setResult(response);
    } catch (failure) {
      if (!controller.signal.aborted) setError(describeApiError(failure, "The bonds could not be priced.").summary);
    } finally { if (!controller.signal.aborted) setPending(null); }
  }

  async function save() {
    if (!result) return;
    if (!name.trim()) { setError("Name the study before saving it."); return; }
    const controller = new AbortController(); active.current = controller;
    setError(null); setSaved(null); setPending("save");
    try {
      const study = await retainBondOpportunityStudy(
        { name: name.trim(), request: result.request, expectedContentSha256: result.contentSha256 }, { signal: controller.signal });
      if (controller.signal.aborted) return;
      setSaved(study.name);
      onSaved?.();
    } catch (failure) {
      if (!controller.signal.aborted) setError(describeApiError(failure, "The study could not be saved.").summary);
    } finally { if (!controller.signal.aborted) setPending(null); }
  }

  return <section aria-label="Price and order matching bonds" className="space-y-3 rounded border border-border p-3">
    <div><h3 className="text-sm font-semibold">Price and order matching bonds</h3>
      <p className="text-xs text-muted-foreground">Uses every bond the filters above match, up to 100, and the quotes already retained. A bond with quotes from several providers is read on each one; no provider is chosen for you.</p></div>
    <form aria-label="Bond pricing criteria" onSubmit={(event) => void run(event)} className="space-y-3">
      <FormGrid columns={3}>
        <FormRow label="Settlement for every bond" labelFor={`${id}-settle`}><Input id={`${id}-settle`} type="date" value={settlement} onChange={(e) => edit(() => setSettlement(e.target.value))} required /></FormRow>
        <FormRow label="Oldest quote to accept (days)" labelFor={`${id}-age`}><Input id={`${id}-age`} inputMode="numeric" value={maxAge} onChange={(e) => edit(() => setMaxAge(e.target.value))} /></FormRow>
        <FormRow label="Quote provider (optional)" labelFor={`${id}-provider`} hint="The provider ID in the market observations. Leave blank to read every provider."><Input id={`${id}-provider`} value={provider} maxLength={100} onChange={(e) => edit(() => setProvider(e.target.value))} /></FormRow>
      </FormGrid>
      <fieldset className="flex flex-wrap gap-4"><legend className="mb-1 text-sm font-medium">Quotes to accept</legend>{BOND_QUOTE_CATEGORIES.map(({ category, label }) =>
        <Checkbox key={category} label={label} checked={categories.includes(category)}
          onCheckedChange={(checked) => edit(() => setCategories((current) => checked ? [...current, category] : current.filter((row) => row !== category)))} />)}</fieldset>
      <fieldset><legend className="mb-1 text-sm font-medium">Criteria (leave blank to ignore)</legend>
        <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-3">{BOND_OPPORTUNITY_METRICS.map(({ metric, label, unit }) => {
          const suffix = unit === "%" ? " (%)" : unit === "years" ? " (years)" : " (per 100)";
          const value = bounds[metric] ?? { minimum: "", maximum: "" };
          return <div key={metric} role="group" aria-label={label + suffix}><span className="text-xs text-muted-foreground">{label}{suffix}</span>
            <div className="flex gap-2">{(["minimum", "maximum"] as const).map((side) => <Input key={side} inputMode="decimal"
              aria-label={`${side === "minimum" ? "Minimum" : "Maximum"} ${label.toLowerCase()}${suffix}`} placeholder={side === "minimum" ? "At least" : "At most"}
              value={value[side]} onChange={(e) => edit(() => setBounds((current) => ({ ...current, [metric]: { ...value, [side]: e.target.value } })))} />)}</div></div>;
        })}</div></fieldset>
      <FormGrid columns={3}>
        <FormRow label="Your funding rate (%, optional)" labelFor={`${id}-funding`} hint="Annual effective. Compared only with bonds in the same currency."><Input id={`${id}-funding`} inputMode="decimal" value={fundingRate} onChange={(e) => edit(() => setFundingRate(e.target.value))} /></FormRow>
        <FormRow label="Funding currency" labelFor={`${id}-funding-currency`}><Input id={`${id}-funding-currency`} maxLength={3} value={fundingCurrency} onChange={(e) => edit(() => setFundingCurrency(e.target.value))} /></FormRow>
        <FormRow label="When a figure is missing" labelFor={`${id}-missing`}><Select id={`${id}-missing`} value={missingData} onChange={(e) => edit(() => setMissingData(e.target.value as BondOpportunityRequest["missingData"]))}>
          <option value="Exclude">Keep the bond off the shortlist</option><option value="KeepAsUnverified">Shortlist it as unverified</option></Select></FormRow>
        <FormRow label="Order by" labelFor={`${id}-rank`}><Select id={`${id}-rank`} value={rankBy} onChange={(e) => {
          const metric = e.target.value as BondOpportunityMetric;
          edit(() => { setRankBy(metric); setOrder(bondMetricUnit(metric) === "%" ? "HighestFirst" : "LowestFirst"); });
        }}>{BOND_OPPORTUNITY_METRICS.map(({ metric, label }) => <option key={metric} value={metric}>{label}</option>)}</Select></FormRow>
        <FormRow label="Direction" labelFor={`${id}-order`}><Select id={`${id}-order`} value={order} onChange={(e) => edit(() => setOrder(e.target.value as BondOpportunityRequest["order"]))}>
          <option value="HighestFirst">Highest first</option><option value="LowestFirst">Lowest first</option></Select></FormRow>
        <FormRow label="Issuers to exclude (one per line)" labelFor={`${id}-excluded`}><TextArea id={`${id}-excluded`} rows={2} value={excluded} onChange={(e) => edit(() => setExcluded(e.target.value))} /></FormRow>
      </FormGrid>
      <Button type="submit" disabled={pending !== null}>{pending === "screen" ? "Pricing bonds…" : "Price and order bonds"}</Button>
    </form>
    {error ? <StatusBanner role="alert" tone="danger" title={error} /> : null}
    {result ? <>
      <BondOpportunityResultView result={result} label="Priced bond screen" onShortlist={onShortlist} />
      <div className="flex flex-wrap items-end gap-2">
        <FormRow label="Study name" labelFor={`${id}-name`}><Input id={`${id}-name`} value={name} maxLength={120} onChange={(e) => { setName(e.target.value); setSaved(null); }} /></FormRow>
        <Button type="button" variant="outline" disabled={pending !== null} onClick={() => void save()}>{pending === "save" ? "Saving study…" : "Save study"}</Button>
        {saved ? <p role="status" className="text-sm">Saved “{saved}”. Its bonds, quotes and figures will not change.</p> : null}
      </div>
    </> : null}
  </section>;
}
