import { useEffect, useId, useRef, useState } from "react";
import { SurplusAttribution, SurplusResources } from "./asset-liability-surplus-evidence";
import { FundingBreachEvidence } from "./funding-breach-evidence";
import { FundingResilienceEvidence } from "./funding-resilience-evidence";
import { LiabilityCsvImport, RunFinancingCheck } from "./liability-csv-import";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import {
  analyzeAccountAssetLiability, compareAccountAssetLiabilityRuns, listAccountAssetLiabilityRuns, loadAccountAssetLiabilityRun
} from "@/lib/api/asset-liability.api";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { TimeText } from "@/components/ui/time-text";
import type {
  AlmBucketFrequency, AlmCurrencyLadder, AlmFundingStress, AlmFundingStressCurrency, AlmLiabilityDiscount, AlmLiabilityProfile, AlmOpeningLiquidity, AlmReinvestmentAssumption, AssetLiabilityAnalysisResult,
  AssetLiabilityRunComparison, AssetLiabilityRunSummary
} from "@/types/asset-liability.types";

type Api = {
  analyze?: typeof analyzeAccountAssetLiability; list?: typeof listAccountAssetLiabilityRuns;
  load?: typeof loadAccountAssetLiabilityRun; compare?: typeof compareAccountAssetLiabilityRuns;
};

const statusLabel = { Met: "Met", NotMet: "Not met", Unavailable: VALUE_STATE_LABELS.unavailable } as const;

function fundingShortfall(ladder: AlmCurrencyLadder) {
  if (ladder.firstShortfallDate) {
    return ` · first end-of-day shortfall on ${ladder.firstShortfallDate} · largest known modeled shortfall ${bondDecimalText(ladder.largestShortfall)} ${ladder.currency}. Same-day receipts and payments are netted.`;
  }
  if (ladder.firstShortfallBucketEnd) {
    return ` · first shortfall in bucket ending ${ladder.firstShortfallBucketEnd}, largest ${bondDecimalText(ladder.largestShortfall)}`;
  }
  return "";
}

function reinvestmentSummary(ladder: AlmCurrencyLadder) {
  const path = ladder.reinvestment;
  if (!path) return null;
  const outcome = path.fundingDependsOnReinvestment === true
    ? "Funding throughout the horizon relies on this hypothetical income; the contractual ladder is short."
    : path.firstShortfallDate
      ? `First shortfall on this path ${path.firstShortfallDate}, largest ${bondDecimalText(path.largestShortfall)} ${ladder.currency}.`
      : path.fundingDependsOnReinvestment === false ? "No reliance on reinvestment income to meet the reserve." : "Reliance on reinvestment cannot be established.";
  return `Hypothetical reinvestment at ${bondDecimalText(path.annualEffectiveRate)} (${path.label}): income ${bondDecimalText(path.reinvestmentIncome)}, closing ${bondDecimalText(path.closingLiquidity)}. ${outcome} Deficits are neither funded nor charged.`;
}

function stressLevers(stress: AlmFundingStress) {
  const levers = [
    stress.projectedLiabilityIncreasePercent && Number(stress.projectedLiabilityIncreasePercent) !== 0 ? `projected liabilities +${stress.projectedLiabilityIncreasePercent}%` : null,
    stress.projectedLiabilityAccelerationDays ? `projected payments ${stress.projectedLiabilityAccelerationDays} days earlier` : null,
    stress.assetReceiptDelayDays ? `receipts ${stress.assetReceiptDelayDays} days late` : null,
    stress.defaultedSecurityIds?.length ? `${stress.defaultedSecurityIds.length} security ID(s) selected for default, no recovery` : null,
    stress.excludeForecastReceipts ? "forecast receipts removed" : null
  ].filter(Boolean);
  return levers.join(" · ");
}

function stressOutcome(row: AlmFundingStressCurrency, base?: AlmCurrencyLadder) {
  if (!row.isComplete) return row.firstShortfallDate ? `Incomplete · known shortfall from ${row.firstShortfallDate}` : "Incomplete";
  if (!row.firstShortfallDate) return "Reserve met under stress";
  if (base?.isComplete && row.newShortfall) return `New shortfall from ${row.firstShortfallDate}`;
  // Compare retained ISO payment dates only. A legacy bucket end is not a breach date.
  if (base?.isComplete && base.firstShortfallDate && row.firstShortfallDate < base.firstShortfallDate) {
    return `Earlier shortfall from ${row.firstShortfallDate}`;
  }
  return `Short from ${row.firstShortfallDate}`;
}

function baseTiming(base?: AlmCurrencyLadder) {
  if (!base) return "Base unavailable";
  const label = base.isComplete ? "Base short" : "Base incomplete · known shortfall";
  if (base.firstShortfallDate) return `${label} from ${base.firstShortfallDate}`;
  if (base.firstShortfallBucketEnd) return `${label} in bucket ending ${base.firstShortfallBucketEnd}`;
  return base.isComplete ? "Base reserve met" : "Base incomplete";
}

function gapText(path?: AlmCurrencyLadder | AlmFundingStressCurrency) {
  if (!path) return VALUE_STATE_LABELS.unavailable;
  if (path.largestShortfall == null) return path.isComplete ? "None" : VALUE_STATE_LABELS.unavailable;
  return `${bondDecimalText(path.largestShortfall)}${path.isComplete ? "" : " (known only)"}`;
}

function StressEvidence({ scenario, row }: { scenario: string; row: AlmFundingStressCurrency }) {
  const [expanded, setExpanded] = useState(false);
  const title = `${scenario} · ${row.currency} stress movements`;
  const breach = row.firstShortfallDate;
  const movements = row.movements;
  if (!movements) return <p className="text-xs">{title} · Movement evidence unavailable for this run.</p>;
  return <details className="text-xs" onToggle={(event) => setExpanded(event.currentTarget.open)}>
    <summary className="cursor-pointer">{title} ({movements.length}){!row.isComplete && " · Incomplete coverage"}</summary>
    {expanded && <>
      {row.issues.map((issue, index) => <p key={index}>{issue}</p>)}
      {row.reserveBreachEpisodes?.map((episode) => <p key={episode.breachDate}>
        Breach {episode.breachDate} · Worst known gap {bondDecimalText(episode.worstShortfall)} {row.currency} on {episode.worstShortfallDate}
        {" · "}{episode.status} {episode.recoveryDate}
      </p>)}
      {movements.length === 0 ? <p>No identified flows in this window.</p> :
        <DenseDataTable
          ariaLabel={title}
          emptyText="No identified flows in this window."
          maxVisibleRows={null}
          rows={movements.map((movement, index) => ({ movement, index }))}
          getRowId={(row) => String(row.index)}
          columns={[
            { id: "flow", label: "Flow / security", render: ({ movement: m }) => `${m.flowId} ${m.securityId ?? ""} · ${m.basis}` },
            { id: "scheduled", label: "Scheduled", render: ({ movement: m }) => m.paymentDate },
            { id: "base", label: "Base date / signed cash", className: "font-mono", render: ({ movement: m }) =>
              `${m.originalEffectiveDate} · ${bondDecimalText(m.originalAmount, VALUE_STATE_LABELS.unavailable)}` },
            { id: "stress", label: "Stress date / signed cash", className: "font-mono", render: ({ movement: m }) => m.stressedEffectiveDate
              ? `${m.stressedEffectiveDate} · ${bondDecimalText(m.stressedAmount, VALUE_STATE_LABELS.unavailable)}` : "Removed" },
            { id: "reason", label: "Reason", render: ({ movement: m }) => {
              const displaced = m.securityId && breach && m.originalEffectiveDate <= breach &&
                (!m.stressedEffectiveDate || m.stressedEffectiveDate > breach);
              return <>{m.reason}{displaced && <strong> · Missing at first breach on {breach}</strong>}</>;
            } }
          ]}
        />}
    </>}
  </details>;
}

function parseTenors(text: string): number[] | undefined {
  const trimmed = text.trim();
  if (!trimmed) return undefined;
  if (trimmed.toLowerCase() === "none") return [];
  const values = trimmed.split(",").map((part) => part.trim());
  if (values.some((part) => !/^\d{1,2}$/.test(part))) throw new Error("Key-rate tenors are whole years separated by commas, for example 1, 2, 5, 10, 20, 30.");
  return values.map(Number);
}

/**
 * Account asset-liability analysis: compares accepted bond holdings with a supplied liability profile.
 * Every result is a retained hypothetical analysis; nothing here trades, transfers, posts or changes a mandate.
 */
export function AccountAssetLiabilityPanel({ bookId, accountId, asOf, analyze = analyzeAccountAssetLiability, list = listAccountAssetLiabilityRuns, load = loadAccountAssetLiabilityRun, compare = compareAccountAssetLiabilityRuns }: {
  bookId: string; accountId: string; asOf: string;
} & Api) {
  const id = useId();
  const [liabilitySource, setLiabilitySource] = useState<"profile" | "arrangement">("profile");
  const [arrangement, setArrangement] = useState("");
  const [profile, setProfile] = useState(""); const [opening, setOpening] = useState("");
  const [curveId, setCurveId] = useState(""); const [curveVersionId, setCurveVersionId] = useState("");
  const [flatRate, setFlatRate] = useState(""); const [flatCurrency, setFlatCurrency] = useState(""); const [flatLabel, setFlatLabel] = useState(""); const [moreBases, setMoreBases] = useState("");
  const [horizon, setHorizon] = useState(""); const [buckets, setBuckets] = useState<AlmBucketFrequency>("Monthly"); const [shock, setShock] = useState("100"); const [spread, setSpread] = useState("");
  const [tenors, setTenors] = useState(""); const [reinvestment, setReinvestment] = useState(""); const [stresses, setStresses] = useState("");
  const [runId, setRunId] = useState(""); const [compareRunId, setCompareRunId] = useState("");
  const [result, setResult] = useState<AssetLiabilityAnalysisResult | null>(null); const [history, setHistory] = useState<AssetLiabilityRunSummary[] | null>(null);
  const [comparison, setComparison] = useState<AssetLiabilityRunComparison | null>(null);
  const [error, setError] = useState<string | null>(null); const [pending, setPending] = useState(false);
  const [context, setContext] = useState<AssetLiabilityAnalysisResult["context"] | null>(null);
  const active = useRef<AbortController | null>(null); useEffect(() => () => active.current?.abort(), []);

  function edit(change: () => void) { active.current?.abort(); setPending(false); setError(null); setResult(null); setComparison(null); setRunId(""); setContext(null); change(); }
  async function guarded(work: (signal: AbortSignal) => Promise<void>, fallback: string) {
    active.current?.abort(); const controller = new AbortController(); active.current = controller; setError(null);
    if (!bookId.trim() || !accountId.trim() || !asOf) { setError("Enter an account, ledger book and planning start date first."); return; }
    setPending(true);
    try { await work(controller.signal); }
    catch (failure) { if (!controller.signal.aborted) setError(describeApiError(failure, fallback).summary); }
    finally { if (!controller.signal.aborted) setPending(false); }
  }

  function discount(): AlmLiabilityDiscount | null {
    const curve = curveId.trim() || curveVersionId.trim(); const flat = flatRate.trim();
    if (curve && flat) throw new Error("Select either a retained discount curve version or a flat rate assumption, not both.");
    if (curve) {
      if (!curveId.trim() || !curveVersionId.trim()) throw new Error("A curve basis needs both the curve ID and the exact retained version ID.");
      return { curveId: curveId.trim(), curveVersionId: curveVersionId.trim() };
    }
    if (flat) {
      if (!DECIMAL_LITERAL.test(flat) || !/^[A-Z]{3}$/.test(flatCurrency.trim()) || !flatLabel.trim()) throw new Error("A flat assumption needs a decimal annual rate (0.04 for 4%), an ISO currency and a stated label.");
      return { flatAnnualEffectiveRate: flat, currency: flatCurrency.trim(), assumptionLabel: flatLabel.trim() };
    }
    return null;
  }

  const run = () => guarded(async (signal) => {
    let liabilities: AlmLiabilityProfile | null = null;
    let liquidity: AlmOpeningLiquidity[];
    try {
      if (liabilitySource === "profile") liabilities = JSON.parse(profile);
      liquidity = JSON.parse(opening || "[]");
    } catch { throw new Error("Liability profile and opening liquidity must be valid JSON."); }
    if (liabilitySource === "profile" && !Array.isArray(liabilities?.flows)) throw new Error("The liability profile needs a flows array.");
    if (!Array.isArray(liquidity)) throw new Error("Opening liquidity must be an array.");
    if (liabilitySource === "arrangement" && !arrangement.trim()) throw new Error("Enter a financial arrangement definition.");
    if (!/^\d{4}-\d{2}-\d{2}$/.test(horizon) || !DECIMAL_LITERAL.test(shock.trim())) throw new Error("Enter a horizon date and a decimal parallel shock in basis points.");
    if (spread.trim() && !DECIMAL_LITERAL.test(spread.trim())) throw new Error("Enter the asset spread widening as a decimal in basis points, or leave it blank.");
    const keyRateTenorsYears = parseTenors(tenors);
    let reinvestmentRows: AlmReinvestmentAssumption[] | undefined;
    if (reinvestment.trim()) {
      try { reinvestmentRows = JSON.parse(reinvestment); } catch { throw new Error("Reinvestment assumptions must be valid JSON."); }
      if (!Array.isArray(reinvestmentRows)) throw new Error("Reinvestment assumptions must be an array.");
    }
    let stressRows: AlmFundingStress[] | undefined;
    if (stresses.trim()) {
      try { stressRows = JSON.parse(stresses); } catch { throw new Error("Funding stresses must be valid JSON."); }
      if (!Array.isArray(stressRows)) throw new Error("Funding stresses must be an array.");
    }
    let additionalBases: AlmLiabilityDiscount[] | undefined;
    if (moreBases.trim()) {
      try { additionalBases = JSON.parse(moreBases); } catch { throw new Error("Further liability discount bases must be valid JSON."); }
      if (!Array.isArray(additionalBases)) throw new Error("Further liability discount bases must be an array.");
    }
    const identity = runId.trim() || crypto.randomUUID(); setRunId(identity);
    const cutoffs = context ?? { asOf: `${asOf}T00:00:00Z`, settlementDate: asOf, knownAt: new Date().toISOString() }; setContext(cutoffs);
    const response = await analyze(bookId.trim(), accountId.trim(), {
      context: cutoffs,
      liabilities, arrangementDefinition: liabilitySource === "arrangement" ? arrangement : undefined,
      openingLiquidity: liquidity, liabilityDiscount: discount(), horizonEnd: horizon, buckets, parallelShiftBps: shock.trim(),
      dv01MatchTolerancePercent: "10", runId: identity,
      ...(keyRateTenorsYears ? { keyRateTenorsYears } : {}), ...(reinvestmentRows ? { reinvestment: reinvestmentRows } : {}),
      ...(stressRows ? { fundingStresses: stressRows } : {}), ...(spread.trim() ? { assetSpreadWideningBps: spread.trim() } : {}),
      ...(additionalBases ? { additionalLiabilityDiscounts: additionalBases } : {})
    }, { signal });
    if (signal.aborted) return;
    if (response.scope.accountId.toLowerCase() !== accountId.trim().toLowerCase() || response.scope.bookId.toLowerCase() !== bookId.trim().toLowerCase()) throw new Error("The analysis returned a different account or book.");
    setResult(response);
  }, "Asset-liability analysis unavailable.");

  const loadHistory = () => guarded(async (signal) => { const rows = await list(bookId.trim(), accountId.trim(), { signal }); if (!signal.aborted) setHistory(rows); }, "Retained analyses unavailable.");
  const reopen = (target: string) => guarded(async (signal) => {
    const saved = await load(bookId.trim(), accountId.trim(), target, { signal }); if (signal.aborted) return;
    if (saved.result.runId !== target) throw new Error("The retained analysis returned a different run identity.");
    setResult(saved.result); setRunId(target); setContext(saved.request.context); setComparison(null);
  }, "Retained analysis unavailable.");
  const compareRuns = () => guarded(async (signal) => {
    if (!result || !compareRunId.trim()) throw new Error("Open a retained analysis and enter the run to compare against.");
    const response = await compare(bookId.trim(), accountId.trim(), result.runId, compareRunId.trim(), { signal }); if (!signal.aborted) setComparison(response);
  }, "Run comparison unavailable.");

  return <details className="rounded border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Asset-liability analysis</summary><div className="mt-3 space-y-3">
    <p className="text-xs text-muted-foreground">Compare the accepted bond holdings with a supplied liability profile: a native-currency funding ladder, economic liability value on an explicitly selected discount basis, surplus, DV01 and rate scenarios. Results are retained hypothetical analyses — not accounting, statutory or regulatory measures — and nothing here places orders, moves cash or changes a mandate.</p>
    <FormRow label="Liability source" labelFor={`${id}-liability-source`}>
      <Select id={`${id}-liability-source`} value={liabilitySource}
        onChange={(e) => edit(() => setLiabilitySource(e.target.value as "profile" | "arrangement"))}>
        <option value="profile">Manual liability profile</option>
        <option value="arrangement">Hypothetical borrower arrangement</option>
      </Select>
    </FormRow>
    {liabilitySource === "profile" ? <>
    <LiabilityCsvImport bookId={bookId} accountId={accountId} onImported={(imported) => edit(() => setProfile(JSON.stringify(imported, null, 2)))} />
    <label htmlFor={`${id}-profile`} className="block text-xs">Liability profile JSON: profileId, name, version, source, assumptions, flows (flowId, paymentDate, currency, amount or null when unavailable, basis Contractual or Projected, category)</label>
    <textarea id={`${id}-profile`} value={profile} onChange={(e) => edit(() => setProfile(e.target.value))} className="min-h-24 w-full rounded border border-border bg-background p-2 font-mono text-xs" />
    </> : <FormRow label="Arrangement definition JSON" labelFor={`${id}-arrangement`}
      hint="Paste the definition downloaded from the arrangement builder. Use fixed-rate borrower terms with unadjusted dates and no calls. Enter settled opening cash before any fee the scenario still deducts.">
      <textarea id={`${id}-arrangement`} value={arrangement} onChange={(e) => edit(() => setArrangement(e.target.value))}
        className="min-h-24 w-full rounded border border-border bg-background p-2 font-mono text-xs" />
    </FormRow>}
    <label htmlFor={`${id}-opening`} className="block text-xs">Settled opening liquidity JSON: one row per currency with currency, amount, source and optional minimumReserve</label>
    <textarea id={`${id}-opening`} value={opening} onChange={(e) => edit(() => setOpening(e.target.value))} className="min-h-16 w-full rounded border border-border bg-background p-2 font-mono text-xs" />
    <FormGrid columns={2}>
      <FormRow label="Liability discount curve ID" labelFor={`${id}-curve`}><Input id={`${id}-curve`} value={curveId} onChange={(e) => edit(() => setCurveId(e.target.value))} /></FormRow>
      <FormRow label="Retained curve version ID" labelFor={`${id}-version`}><Input id={`${id}-version`} value={curveVersionId} onChange={(e) => edit(() => setCurveVersionId(e.target.value))} /></FormRow>
      <FormRow label="Or flat annual rate assumption" labelFor={`${id}-flat`} hint="A fraction: 0.04 is 4%."><Input id={`${id}-flat`} value={flatRate} inputMode="decimal" onChange={(e) => edit(() => setFlatRate(e.target.value))} /></FormRow>
      <FormRow label="Assumption currency" labelFor={`${id}-flat-currency`}><Input id={`${id}-flat-currency`} value={flatCurrency} onChange={(e) => edit(() => setFlatCurrency(e.target.value.toUpperCase()))} /></FormRow>
      <FormRow label="Assumption label" labelFor={`${id}-flat-label`}><Input id={`${id}-flat-label`} value={flatLabel} onChange={(e) => edit(() => setFlatLabel(e.target.value))} /></FormRow>
      <FormRow label="Horizon end" labelFor={`${id}-horizon`}><Input id={`${id}-horizon`} type="date" value={horizon} onChange={(e) => edit(() => setHorizon(e.target.value))} /></FormRow>
      <FormRow label="Ladder buckets" labelFor={`${id}-buckets`}><Select id={`${id}-buckets`} value={buckets} onChange={(e) => edit(() => setBuckets(e.target.value as AlmBucketFrequency))}><option value="Monthly">Monthly</option><option value="Quarterly">Quarterly</option><option value="Annual">Annual</option></Select></FormRow>
      <FormRow label="Parallel rate shock (bp)" labelFor={`${id}-shock`}><Input id={`${id}-shock`} value={shock} inputMode="decimal" onChange={(e) => edit(() => setShock(e.target.value))} /></FormRow>
      <FormRow label="Asset spread widening (bp)" labelFor={`${id}-spread`} hint="Optional. Widens holdings' credit spreads and leaves the liability basis unchanged."><Input id={`${id}-spread`} value={spread} inputMode="decimal" onChange={(e) => edit(() => setSpread(e.target.value))} /></FormRow>
      <FormRow label="Key-rate tenors (years)" labelFor={`${id}-tenors`} hint="Blank uses 1, 2, 5, 10, 20, 30. Enter none to skip."><Input id={`${id}-tenors`} value={tenors} onChange={(e) => edit(() => setTenors(e.target.value))} /></FormRow>
    </FormGrid>
    <label htmlFor={`${id}-more-bases`} className="block text-xs">Optional discount bases for liabilities in other currencies, JSON: one row per currency with curveId and curveVersionId, or flatAnnualEffectiveRate, currency and assumptionLabel. Values are never converted between currencies.</label>
    <textarea id={`${id}-more-bases`} value={moreBases} onChange={(e) => edit(() => setMoreBases(e.target.value))} className="min-h-12 w-full rounded border border-border bg-background p-2 font-mono text-xs" />
    <label htmlFor={`${id}-reinvestment`} className="block text-xs">Optional reinvestment assumptions JSON: one row per currency with currency, annualEffectiveRate (0.03 for 3%) and label. Shown as a separate hypothetical path; the funding check never uses it.</label>
    <textarea id={`${id}-reinvestment`} value={reinvestment} onChange={(e) => edit(() => setReinvestment(e.target.value))} className="min-h-12 w-full rounded border border-border bg-background p-2 font-mono text-xs" />
    <label htmlFor={`${id}-stresses`} className="block text-xs">Optional funding stresses JSON: up to 10 named rows with any of projectedLiabilityIncreasePercent, projectedLiabilityAccelerationDays, assetReceiptDelayDays, defaultedSecurityIds and excludeForecastReceipts. Each re-runs only the contractual ladder; contractual liability amounts are never scaled.</label>
    <textarea id={`${id}-stresses`} value={stresses} onChange={(e) => edit(() => setStresses(e.target.value))} className="min-h-12 w-full rounded border border-border bg-background p-2 font-mono text-xs" />
    <FormRow label="Analysis run ID" labelFor={`${id}-run`} hint="Blank generates an ID. A retained run is never recalculated; changed inputs start a new run."><Input id={`${id}-run`} value={runId} onChange={(e) => { active.current?.abort(); setPending(false); setRunId(e.target.value); }} /></FormRow>
    <div className="flex flex-wrap gap-2">
      <Button type="button" variant="outline" disabled={pending} onClick={() => void run()}>Analyze assets against liabilities</Button>
      <Button type="button" variant="outline" disabled={pending} onClick={() => void loadHistory()}>Load retained analyses</Button>
    </div>
    {error ? <StatusBanner role="alert" tone="danger" title="Asset-liability analysis unavailable" detail={error} /> : null}
    {history ? <section aria-label="Retained asset-liability analyses"><p className="mb-2 text-left text-xs">Retained analyses, newest first</p><DenseDataTable
      ariaLabel="Retained analyses, newest first"
      emptyText="No retained analyses"
      maxVisibleRows={null}
      rows={history}
      getRowId={row => row.runId}
      columns={[
        { id: "run", label: "Run", className: "break-all font-mono", render: row => row.runId },
        { id: "generated", label: "Generated", render: row => <TimeText value={row.generatedAt} precision="second" /> },
        { id: "profile", label: "Liability profile", render: row => <>{row.liabilityProfileId} {row.liabilityProfileVersion}</> },
        { id: "coverage", label: "Coverage", render: row => row.isComplete ? "Complete" : "Incomplete" },
        { id: "surplus", label: "Surplus by currency", render: row => row.currencies.map((c) => `${c.currency} ${bondDecimalText(c.surplus)}`).join(" · ") },
        { id: "headroom", label: "Funding headroom", render: row => row.currencies.map((c) => `${c.currency} ${bondDecimalText(c.fundingHeadroom, VALUE_STATE_LABELS.unavailable)}`).join(" · ") },
        { id: "actions", label: "", srLabel: "Actions", render: row => <Button type="button" variant="outline" disabled={pending} onClick={() => void reopen(row.runId)}>Open</Button> }
      ]}
    /></section> : null}
    {result ? <section aria-label="Asset-liability analysis result" className="space-y-3">
      <p className="text-sm font-medium">{result.isComplete ? "Complete coverage" : "Incomplete coverage — unavailable values are not treated as zero"} · run {result.runId} · {result.methodologyVersion}</p>
      <p className="break-all text-xs text-muted-foreground">Start {result.analysisStart} · horizon {result.horizonEnd} · liabilities {result.liabilityProfileId} {result.liabilityProfileVersion} · discount {[result.liabilityDiscount, ...(result.additionalLiabilityDiscounts ?? [])].flatMap((basis) => (basis ? [`${basis.currency} ${basis.description}`] : [])).join("; ") || "not selected"} · holdings {result.holdingsBatchId ?? "unavailable"}</p>
      <RunFinancingCheck key={`financing-${result.runId}`} bookId={bookId} accountId={accountId} runId={result.runId} />
      {result.arrangementLiability ? <details>
        <summary className="cursor-pointer text-sm">Projected borrower payments</summary>
        <p className="break-all text-xs text-muted-foreground">Definition {result.arrangementLiability.definitionHash}</p>
        <ul className="list-disc space-y-1 pl-5 pt-2 text-xs">{result.arrangementLiability.profile.assumptions.map((item) => <li key={item}>{item}</li>)}</ul>
        <DenseDataTable
          ariaLabel="Projected borrower payments" emptyText="No projected payments."
          rows={result.arrangementLiability.profile.flows} getRowId={(flow) => flow.flowId}
          columns={[
            { id: "date", label: "Payment date", render: (flow) => flow.paymentDate },
            { id: "component", label: "Component", render: (flow) => flow.category },
            { id: "currency", label: "Currency", render: (flow) => flow.currency },
            { id: "amount", label: "Projected amount", align: "right", className: "font-mono", render: (flow) => bondDecimalText(flow.amount) }
          ]}
        />
      </details> : null}
      {result.issues.length ? <StatusBanner tone="warning" title="Coverage gaps" detail={<ul>{result.issues.map((issue, index) => <li key={index}>{issue}</li>)}</ul>} /> : null}
      <DenseDataTable
        ariaLabel="Economic position by currency" caption="Economic position by currency · currencies are not netted"
        emptyText="No economic positions." rows={result.economicPositions} getRowId={(position) => position.currency}
        columns={[
          { id: "currency", label: "Currency", render: (position) => position.currency },
          { id: "assetValue", label: "Assets", align: "right", className: "font-mono", render: (position) => bondDecimalText(position.assetValue) },
          { id: "liabilityValue", label: "Liabilities", align: "right", className: "font-mono", render: (position) => bondDecimalText(position.liabilityValue) },
          { id: "surplus", label: "Surplus", align: "right", className: "font-mono", render: (position) => bondDecimalText(position.surplus) },
          { id: "fundingRatio", label: "Funding ratio", align: "right", className: "font-mono", render: (position) => bondDecimalText(position.fundingRatio) },
          { id: "assetDv01", label: "Asset DV01", align: "right", className: "font-mono", render: (position) => bondDecimalText(position.assetDv01) },
          { id: "liabilityDv01", label: "Liability DV01", align: "right", className: "font-mono", render: (position) => bondDecimalText(position.liabilityDv01) },
          { id: "durationGap", label: "Duration gap", align: "right", className: "font-mono", render: (position) => bondDecimalText(position.durationGap) },
          { id: "firstOrderSurplusChange", label: "First-order surplus change", align: "right", className: "font-mono", render: (position) => bondDecimalText(position.firstOrderSurplusChange) }
        ]}
      />
      <SurplusResources positions={result.economicPositions} />
      <div><p className="mb-2 text-left text-xs">Full-revaluation scenarios</p><DenseDataTable
        ariaLabel="Full-revaluation scenarios"
        emptyText="No revaluation scenarios"
        maxVisibleRows={null}
        rows={result.economicPositions.flatMap((p) => p.scenarios.map((s) => ({ p, s })))}
        getRowId={({ p, s }) => `${p.currency}-${s.scenario}`}
        columns={[
          { id: "currency", label: "Currency", render: ({ p }) => p.currency },
          { id: "scenario", label: "Scenario", render: ({ s }) => s.scenario },
          { id: "assets", label: "Assets", className: "font-mono", render: ({ s }) => bondDecimalText(s.assetValue) },
          { id: "liabilities", label: "Liabilities", className: "font-mono", render: ({ s }) => bondDecimalText(s.liabilityValue) },
          { id: "surplus", label: "Surplus", className: "font-mono", render: ({ s }) => bondDecimalText(s.surplus) },
          { id: "change", label: "Change", className: "font-mono", render: ({ s }) => bondDecimalText(s.surplusChange) }
        ]}
      /></div>
      {result.economicPositions.some((p) => p.keyRates?.length) ? <DenseDataTable
        ariaLabel="Key-rate DV01 profile" caption="Key-rate DV01 profile · value lost per +1bp at each vertex · net is assets minus liabilities"
        emptyText="No key-rate profile." rows={result.economicPositions.flatMap((p) => (p.keyRates ?? []).map((k) => ({ ...k, currency: p.currency })))}
        getRowId={(row) => `${row.currency}-${row.tenor}`}
        columns={[
          { id: "currency", label: "Currency", render: (row) => row.currency },
          { id: "tenor", label: "Key rate", render: (row) => row.tenor },
          { id: "date", label: "Vertex date", render: (row) => row.date },
          { id: "assetDv01", label: "Asset DV01", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.assetDv01) },
          { id: "liabilityDv01", label: "Liability DV01", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.liabilityDv01) },
          { id: "netDv01", label: "Net DV01", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.netDv01) }
        ]}
      /> : null}
      <FundingResilienceEvidence rows={result.fundingResilience} />
      {result.ladders.map((ladder) => <div key={ladder.currency} className="space-y-1"><DenseDataTable
        ariaLabel={`${ladder.currency} funding ladder`} caption={`${ladder.currency} funding ladder · opening ${bondDecimalText(ladder.openingLiquidity)}${fundingShortfall(ladder)}`}
        emptyText="No ladder buckets." rows={ladder.buckets} getRowId={(b) => b.start}
        getRowClassName={(b) => (b.belowMinimum ? "text-danger" : undefined)}
        columns={[
          { id: "bucket", label: "Bucket", render: (b) => `${b.start} – ${b.end}` },
          { id: "contractual", label: "Contractual receipts", align: "right", className: "font-mono", render: (b) => bondDecimalText(b.assetContractualReceipts) },
          { id: "forecast", label: "Forecast receipts", align: "right", className: "font-mono", render: (b) => bondDecimalText(b.assetForecastReceipts) },
          { id: "payments", label: "Liability payments", align: "right", className: "font-mono", render: (b) => `${bondDecimalText(b.knownLiabilityPayments)}${b.unavailableLiabilityFlows ? ` + ${b.unavailableLiabilityFlows} unavailable` : ""}` },
          { id: "net", label: "Net", align: "right", className: "font-mono", render: (b) => bondDecimalText(b.netFlow) },
          { id: "closing", label: "Closing liquidity", align: "right", className: "font-mono", render: (b) => `${bondDecimalText(b.closingLiquidity)}${b.belowMinimum ? " · shortfall" : ""}` },
          ...(ladder.reinvestment ? [
            { id: "reinvestmentIncome", label: "Hypothetical reinvestment income", align: "right" as const, className: "font-mono", render: (b: AlmCurrencyLadder["buckets"][number]) => bondDecimalText(b.reinvestmentIncome) },
            { id: "reinvestedClosing", label: "Closing with reinvestment", align: "right" as const, className: "font-mono", render: (b: AlmCurrencyLadder["buckets"][number]) => bondDecimalText(b.reinvestedClosingLiquidity) }
          ] : [])
        ]}
      />
        <FundingBreachEvidence key={result.runId} result={result} ladder={ladder} />
        {ladder.reinvestment ? <p className="text-xs text-muted-foreground">{reinvestmentSummary(ladder)}</p> : null}{ladder.issues.length ? <ul className="text-xs text-warning">{ladder.issues.map((issue, index) => <li key={index}>{issue}</li>)}</ul> : null}</div>)}
      {result.fundingStresses?.length ? <div className="space-y-1"><DenseDataTable
        ariaLabel="Funding stresses" caption="Funding stresses · hypothetical contractual-ladder re-runs beside the base · no repricing, reinvestment, recovery or currency conversion"
        emptyText="No funding stresses." rows={result.fundingStresses.flatMap((s) => s.currencies.map((c) => ({
          ...c, stress: s.definition, method: s.methodologyVersion,
          base: result.ladders.find((ladder) => ladder.currency === c.currency)
        })))}
        getRowId={(row) => `${row.stress.name}-${row.currency}`}
        getRowClassName={(row) => (row.newShortfall ? "text-danger" : undefined)}
        columns={[
          { id: "stress", label: "Stress", render: (row) => <>{row.stress.name}<div className="text-xs text-muted-foreground">{row.method}</div></> },
          { id: "levers", label: "Levers", render: (row) => stressLevers(row.stress) },
          { id: "currency", label: "Currency", render: (row) => row.currency },
          { id: "outcome", label: "First shortfall", render: (row) => <>
            <div>{baseTiming(row.base)}</div>
            <div>{stressOutcome(row, row.base)}</div>
            {row.base?.issues.map((issue, i) => <div key={i}>Base · {issue}</div>)}
            {row.issues.map((issue, i) => <div key={i}>Stress · {issue}</div>)}
          </> },
          { id: "largest", label: "Largest shortfall", align: "right", className: "font-mono", render: (row) => <>
            <div>Base {gapText(row.base)}</div><div>Stress {gapText(row)}</div>
          </> },
          { id: "closing", label: "Closing liquidity", align: "right", className: "font-mono", render: (row) => <>
            <div>Base {bondDecimalText(row.base?.closingLiquidity ?? null, VALUE_STATE_LABELS.unavailable)}</div>
            <div>Stress {bondDecimalText(row.closingLiquidity, VALUE_STATE_LABELS.unavailable)}</div>
          </> },
          { id: "change", label: "Closing change", align: "right", className: "font-mono", render: (row) =>
            row.base?.isComplete && row.isComplete ? bondDecimalText(row.closingLiquidityChange, VALUE_STATE_LABELS.unavailable) : VALUE_STATE_LABELS.unavailable },
          { id: "moved", label: "Flows affected", render: (row) => `${row.liabilityFlowsStressed} liability · ${row.receiptsRemoved} receipts removed · ${row.receiptsPushedBeyondHorizon} past horizon` }
        ]}
      />{result.fundingStresses.flatMap((s) => s.currencies.map((row) =>
        <StressEvidence key={JSON.stringify([result.runId, s.definition.name, row.currency])} scenario={s.definition.name} row={row} />
      ))}{result.fundingStresses.flatMap((s) => s.notes.map((note) => `${s.definition.name}: ${note}`)).map((note, index) => <p key={index} className="text-xs text-muted-foreground">{note}</p>)}</div> : null}
      <div><p className="mb-2 text-left text-xs">Immunization checks · meeting every check is not a guarantee</p><DenseDataTable
        ariaLabel="Immunization checks · meeting every check is not a guarantee"
        emptyText="No immunization checks"
        maxVisibleRows={null}
        rows={result.immunization.map((c, index) => ({ c, index }))}
        getRowId={({ index }) => String(index)}
        columns={[
          { id: "currency", label: "Currency", render: ({ c }) => c.currency },
          { id: "condition", label: "Condition", render: ({ c }) => c.condition },
          { id: "status", label: "Status", render: ({ c }) => statusLabel[c.status] },
          { id: "detail", label: "Detail", render: ({ c }) => c.detail }
        ]}
      /></div>
      <details><summary className="cursor-pointer text-sm">Methodology and limitations</summary><ul className="list-disc space-y-1 pl-5 pt-2 text-xs">{result.limitations.map((item, index) => <li key={index}>{item}</li>)}</ul></details>
      <FormRow label="Compare with retained run ID" labelFor={`${id}-compare`} hint="Open the earlier run, then enter the later run to see why the surplus changed."><Input id={`${id}-compare`} value={compareRunId} onChange={(e) => { setComparison(null); setCompareRunId(e.target.value); }} /></FormRow>
      <Button type="button" variant="outline" disabled={pending} onClick={() => void compareRuns()}>Compare retained runs</Button>
    </section> : null}
    {comparison ? <section aria-label="Asset-liability run comparison" className="space-y-2 text-xs"><p>Inputs changed: holdings {comparison.holdingsChanged ? "yes" : "no"} · liability profile {comparison.liabilityProfileChanged ? "yes" : "no"} · discount basis {comparison.discountBasisChanged ? "yes" : "no"} · economic date {comparison.economicDateChanged ? "yes" : "no"}</p><ul>{comparison.currencies.map((c) => <li key={c.currency}>{c.currency}: surplus {bondDecimalText(c.surplusBase)} → {bondDecimalText(c.surplusCompare)} (change {bondDecimalText(c.surplusChange)}) · funding ratio {bondDecimalText(c.fundingRatioBase)} → {bondDecimalText(c.fundingRatioCompare)} · largest shortfall {bondDecimalText(c.largestShortfallBase, "No amount reported")} → {bondDecimalText(c.largestShortfallCompare, "No amount reported")} · funding headroom {bondDecimalText(c.fundingHeadroomBase, VALUE_STATE_LABELS.unavailable)} → {bondDecimalText(c.fundingHeadroomCompare, VALUE_STATE_LABELS.unavailable)}</li>)}</ul><SurplusAttribution attributions={comparison.surplusAttribution} /><ul className="text-muted-foreground">{comparison.notes.map((note, index) => <li key={index}>{note}</li>)}</ul></section> : null}
  </div></details>;
}
