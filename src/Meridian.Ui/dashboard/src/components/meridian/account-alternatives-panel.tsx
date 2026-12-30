import { compareFundingStress, fullFundingDate, fundingChange, fundingPeaks, initialFunding, stressLevers } from "@/lib/alm-funding-stress";
import { useEffect, useId, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import {
  evaluateAccountAlternatives, listAccountAlternatives, loadAccountAlternatives, loadAccountAssetLiabilityRun, loadAccountDedication
} from "@/lib/api/asset-liability.api";
import { describeApiError } from "@/lib/api-errors";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import type {
  AlmAlternativeCurrency, AlmAlternativeMeasure, AlmAlternativeResult, AlmPortfolioAlternative, AssetLiabilityAlternativesResult,
  AssetLiabilityAlternativesRunSummary, AssetLiabilityAnalysisResult
} from "@/types/asset-liability.types";

type Api = {
  evaluate?: typeof evaluateAccountAlternatives; list?: typeof listAccountAlternatives; load?: typeof loadAccountAlternatives;
  loadBase?: typeof loadAccountAssetLiabilityRun; loadProposal?: typeof loadAccountDedication;
};
type ChangeKind = "Buy" | "Sell" | "Call" | "Put" | "New money";
type Change = { alternative: string } & (
  | { kind: "Buy" | "Sell"; securityId: string; face: string; price: string; cost: string }
  | { kind: "Call" | "Put"; securityId: string; date: string }
  | { kind: "New money"; currency: string; amount: string; source: string });

const measureLabels: Record<AlmAlternativeMeasure, string> = {
  FundingShortfall: "Largest funding shortfall",
  FundingHeadroom: "Funding headroom above the reserve",
  SurplusIncludingCash: "Surplus including cash",
  ParallelRateExposure: "Net DV01 (smaller is better matched)",
  KeyRateExposure: "Largest net key-rate DV01"
};

const decimalText = (value: Parameters<typeof bondDecimalText>[0]) => bondDecimalText(value, VALUE_STATE_LABELS.unavailable);

function measureRows(row: AlmAlternativeCurrency) {
  const values = (measure: AlmAlternativeMeasure) => measure === "FundingShortfall" ? [row.base.largestShortfall, row.alternative.largestShortfall]
    : measure === "FundingHeadroom" ? [row.base.fundingHeadroom, row.alternative.fundingHeadroom]
    : measure === "SurplusIncludingCash" ? [row.base.surplusIncludingCash, row.alternative.surplusIncludingCash]
      : measure === "ParallelRateExposure" ? [row.base.netDv01, row.alternative.netDv01] : [row.base.largestNetKeyRateDv01, row.alternative.largestNetKeyRateDv01];
  return [
    ...row.effects.map((effect) => ({ label: measureLabels[effect.measure], base: decimalText(values(effect.measure)[0]), alternative: decimalText(values(effect.measure)[1]), direction: effect.direction === "Unavailable" ? VALUE_STATE_LABELS.unavailable : effect.direction as string })),
    { label: "First shortfall", base: row.base.firstShortfallDate ?? (row.base.largestShortfall == null ? VALUE_STATE_LABELS.unavailable : "None"), alternative: row.alternative.firstShortfallDate ?? (row.alternative.largestShortfall == null ? VALUE_STATE_LABELS.unavailable : "None"), direction: "" },
    { label: "Cash on the analysis start", base: decimalText(row.base.settledCash), alternative: decimalText(row.alternative.settledCash), direction: "" },
    { label: "Closing liquidity", base: decimalText(row.base.closingLiquidity), alternative: decimalText(row.alternative.closingLiquidity), direction: "" },
    { label: "Funding ratio including cash", base: decimalText(row.base.fundingRatioIncludingCash), alternative: decimalText(row.alternative.fundingRatioIncludingCash), direction: "" }
  ];
}

function describeChange(change: Change) {
  if (change.kind === "New money") return `${change.amount} ${change.currency} from ${change.source}`;
  if ("date" in change) return `${change.securityId} on ${change.date}`;
  return `${change.face} face of ${change.securityId} at ${change.price}${change.cost ? `, cost ${change.cost}` : ""}`;
}

function toAlternatives(changes: Change[]): AlmPortfolioAlternative[] {
  return [...new Set(changes.map((change) => change.alternative))].map((name) => {
    const alternative: AlmPortfolioAlternative = { name, trades: [] };
    for (const change of changes.filter((row) => row.alternative === name)) {
      if (change.kind === "New money") (alternative.contributions ??= []).push({ currency: change.currency, amount: change.amount, source: change.source });
      else if ("date" in change) (alternative.exercises ??= []).push({ securityId: change.securityId, kind: change.kind, exerciseDate: change.date });
      else alternative.trades.push({ securityId: change.securityId, faceChange: change.kind === "Sell" ? `-${change.face}` : change.face, cleanPricePer100: change.price, ...(change.cost ? { transactionCost: change.cost } : {}) });
    }
    return alternative;
  });
}

function positiveDecimal(label: string, value: string) {
  const text = value.trim();
  if (!DECIMAL_LITERAL.test(text) || text.startsWith("-") || !/[1-9]/.test(text)) throw new Error(`${label} must be a positive decimal number.`);
  return text;
}

function AlternativeOutcome({ row, start, end }: { row: AlmAlternativeResult; start: string; end: string }) {
  const name = row.definition.name;
  return <section aria-label={`Alternative ${name}`} className="space-y-2">
    <h4 className="text-sm font-medium">{name}</h4>
    {row.status === "Unavailable"
      ? <StatusBanner tone="danger" title="This alternative could not be evaluated" detail={<ul>{row.issues.map((issue, index) => <li key={index}>{issue}</li>)}</ul>} />
      : !row.isComplete ? <StatusBanner tone="warning" title="Some measures are incomplete or unavailable" detail={<ul>{[...row.issues, ...row.ladders.flatMap((l) => l.issues), ...row.economicPositions.flatMap((p) => p.issues)].map((issue, index) => <li key={index}>{issue}</li>)}</ul>} /> : null}
    {row.notes.length ? <ul className="list-disc pl-5 text-xs">{row.notes.map((note, index) => <li key={index}>{note}</li>)}</ul> : null}
    {row.currencies.map((currency) => <DenseDataTable key={currency.currency}
      ariaLabel={`${name} ${currency.currency} comparison`} caption={`${currency.currency} · base against ${name}`} emptyText="No measures."
      rows={measureRows(currency)} getRowId={(measure) => measure.label}
      getRowClassName={(measure) => (measure.direction === "Worsened" ? "text-danger" : undefined)}
      columns={[
        { id: "measure", label: "Measure", render: (measure) => measure.label },
        { id: "base", label: "Base run", align: "right", className: "font-mono", render: (measure) => measure.base },
        { id: "alternative", label: "Alternative", align: "right", className: "font-mono", render: (measure) => measure.alternative },
        { id: "direction", label: "Effect", render: (measure) => measure.direction }
      ]}
    />)}
    {row.fundingStressComparisons?.length ? <DenseDataTable
      ariaLabel={`${name} maximum retained funding`} caption="Maximum cash top-up across listed stresses · held through horizon · each portfolio may peak under a different stress"
      rows={fundingPeaks(row.fundingStressComparisons)} getRowId={item => item.currency} emptyText="No stress results."
      columns={[
        { id: "currency", label: "Currency", render: item => item.currency },
        { id: "base", label: "Base maximum", render: ({ peaks }) => peaks
          ? <>{decimalText(peaks.base.amount)}<div className="text-xs">{peaks.base.stresses.join(", ")}</div></> : VALUE_STATE_LABELS.unavailable },
        { id: "alternative", label: "Alternative maximum", render: ({ peaks }) => peaks
          ? <>{decimalText(peaks.alternative.amount)}<div className="text-xs">{peaks.alternative.stresses.join(", ")}</div></> : VALUE_STATE_LABELS.unavailable },
        { id: "change", label: "Alternative minus base", render: ({ peaks, blocked }) => peaks
          ? decimalText(peaks.change) : `Check funding evidence for ${blocked.join(", ")}` }
      ]}
    /> : null}
    {row.fundingStressComparisons?.length ? <DenseDataTable
      ariaLabel={`${name} funding stresses`} caption="Same hypothetical stress on both portfolios · Changes are alternative minus base. The full requirement includes the initial top-up. No funds are transferred."
      emptyText="No stress results." rows={row.fundingStressComparisons.map((pair) => ({ ...pair, comparison: compareFundingStress(pair), fundingDelta: fundingChange(pair) }))}
      getRowId={(item) => JSON.stringify([item.definition.name, item.currency])}
      columns={[
        { id: "scenario", label: "Stress", render: (item) => <>
          <div>{item.definition.name}</div>
          <div className="text-xs text-muted-foreground">{stressLevers(item.definition)}</div>
          {item.definition.defaultedSecurityIds?.length ? <details className="text-xs">
            <summary>Assumed defaults</summary>
            {[...new Set(item.definition.defaultedSecurityIds)].map((id) => <div className="break-all" key={id}>{id}</div>)}
          </details> : null}
          <div className="text-xs text-muted-foreground">{item.methodologyVersion}</div>
        </> },
        { id: "currency", label: "Currency", render: (item) => item.currency },
        { id: "timing", label: "First shortfall", render: (item) => item.comparison ? <>
          <div>{item.comparison.timing}</div>
          <div className="text-xs">Base {item.baseFirstShortfall ?? "None"}</div>
          <div className="text-xs">Alternative {item.alternativeFirstShortfall ?? "None"}</div>
        </> : VALUE_STATE_LABELS.unavailable },
        { id: "initial", label: "Initial top-up", align: "right", className: "font-mono", render: (item) =>
          item.fundingDelta !== null ? <>
            <div>Base {decimalText(initialFunding(item.baseInitialFunding, item.baseRequiredFunding, item.baseFirstShortfall, start, end))}</div>
            <div>Alternative {decimalText(initialFunding(item.alternativeInitialFunding, item.alternativeRequiredFunding, item.alternativeFirstShortfall, start, end))}</div>
          </> : VALUE_STATE_LABELS.unavailable },
        { id: "funding", label: "Full requirement", align: "right", className: "font-mono", render: (item) =>
          item.fundingDelta !== null ? <>
            <div>Base {decimalText(item.baseRequiredFunding)}</div>
            <div>Alternative {decimalText(item.alternativeRequiredFunding)}</div>
          </> : VALUE_STATE_LABELS.unavailable },
        { id: "fullFunding", label: "Full amount by", render: (item) =>
          item.fundingDelta !== null ? <>
            <div>Base {fullFundingDate(item.baseFullFundingDate, item.baseFirstShortfall, start, end)}</div>
            <div>Alternative {fullFundingDate(item.alternativeFullFundingDate, item.alternativeFirstShortfall, start, end)}</div>
          </> : VALUE_STATE_LABELS.unavailable },
        { id: "delta", label: "Retained funding change", align: "right", className: "font-mono", render: (item) => decimalText(item.fundingDelta) },
        { id: "close", label: "Closing change", align: "right", className: "font-mono", render: (item) => <>
          <div>{decimalText(item.comparison?.change)}</div>
          <div className="text-xs">Base {decimalText(item.baseClosing)}</div>
          <div className="text-xs">Alternative {decimalText(item.alternativeClosing)}</div>
        </> },
        { id: "coverage", label: "Evidence", render: (item) => item.issues.join(" ") || (item.comparison ? (item.fundingDelta === null ? "Funding unavailable" : "Complete") : VALUE_STATE_LABELS.unavailable) }
      ]}
    /> : null}
    {row.trades.length ? <DenseDataTable
      ariaLabel={`${name} trades`} caption="Hypothetical trades · not orders" emptyText="No trades." rows={row.trades} getRowId={(trade) => trade.securityId}
      columns={[
        { id: "security", label: "Security", className: "break-all font-mono", render: (trade) => trade.securityId },
        { id: "before", label: "Face before", align: "right", className: "font-mono", render: (trade) => decimalText(trade.faceBefore) },
        { id: "after", label: "Face after", align: "right", className: "font-mono", render: (trade) => decimalText(trade.faceAfter) },
        { id: "accrued", label: "Accrued interest", align: "right", className: "font-mono", render: (trade) => decimalText(trade.accruedInterest) },
        { id: "cost", label: "Transaction cost", align: "right", className: "font-mono", render: (trade) => decimalText(trade.transactionCost) },
        { id: "cash", label: "Cash change", align: "right", className: "font-mono", render: (trade) => `${decimalText(trade.cashChange)} ${trade.currency}` }
      ]}
    /> : null}
    {row.exercises.map((exercise) => <p key={exercise.securityId} className="text-xs">Assumed {exercise.kind.toLowerCase()} of {exercise.securityId} on {exercise.exerciseDate} at {decimalText(exercise.redemptionPrice)}: {decimalText(exercise.redemptionCash)} received, {decimalText(exercise.interestForgone)} of later interest lost.{exercise.latestNoticeDate ? ` Notice deadline ${exercise.latestNoticeDate}.` : ""}</p>)}
    {row.checkChanges.length ? <DenseDataTable
      ariaLabel={`${name} changed checks`} caption="Immunization checks that change" emptyText="No changed checks." rows={row.checkChanges} getRowId={(check) => `${check.currency}-${check.condition}`}
      columns={[
        { id: "currency", label: "Currency", render: (check) => check.currency },
        { id: "condition", label: "Condition", render: (check) => check.condition },
        { id: "from", label: "Base run", render: (check) => checkText(check.base) },
        { id: "to", label: "Alternative", render: (check) => checkText(check.alternative) },
        { id: "detail", label: "Detail", render: (check) => check.detail }
      ]}
    /> : null}
  </section>;
}

function checkText(status: AlmAlternativeResult["checkChanges"][number]["base"]) {
  return status === null ? "Not applicable" : status === "NotMet" ? "Not met" : status === "Met" ? "Met" : VALUE_STATE_LABELS.unavailable;
}

/**
 * Tests hypothetical trades, new money and assumed calls against the liabilities of one retained analysis, before
 * anything is decided. The base run is only read, and nothing here places an order or changes a holding.
 */
export function AccountAlternativesPanel({ bookId, accountId, evaluate = evaluateAccountAlternatives, list = listAccountAlternatives, load = loadAccountAlternatives, loadBase = loadAccountAssetLiabilityRun, loadProposal = loadAccountDedication }: {
  bookId: string; accountId: string;
} & Api) {
  const id = useId();
  function matchesScope(scope: AssetLiabilityAnalysisResult["scope"]) {
    return scope?.accountId?.toLowerCase() === accountId.trim().toLowerCase()
      && scope?.bookId?.toLowerCase() === bookId.trim().toLowerCase();
  }
  const [baseId, setBaseId] = useState(""); const [base, setBase] = useState<AssetLiabilityAnalysisResult | null>(null);
  const [changes, setChanges] = useState<Change[]>([]); const [proposalId, setProposalId] = useState("");
  const [name, setName] = useState("Alternative 1"); const [kind, setKind] = useState<ChangeKind>("Buy"); const [security, setSecurity] = useState("");
  const [amount, setAmount] = useState(""); const [price, setPrice] = useState(""); const [cost, setCost] = useState("");
  const [date, setDate] = useState(""); const [currency, setCurrency] = useState("USD"); const [source, setSource] = useState("");
  const [result, setResult] = useState<AssetLiabilityAlternativesResult | null>(null); const [history, setHistory] = useState<AssetLiabilityAlternativesRunSummary[] | null>(null);
  const [error, setError] = useState<string | null>(null); const [pending, setPending] = useState(false);
  // One identity per set of inputs, so a retry after a lost response returns the retained evaluation.
  const runId = useRef<string | null>(null);
  const active = useRef<AbortController | null>(null); useEffect(() => () => active.current?.abort(), []);

  function reset() { active.current?.abort(); setPending(false); setError(null); setResult(null); runId.current = null; }
  async function guarded(work: (signal: AbortSignal) => Promise<void>, fallback: string) {
    active.current?.abort(); const controller = new AbortController(); active.current = controller; setError(null);
    if (!bookId.trim() || !accountId.trim()) { setError("Enter an account and ledger book first."); return; }
    setPending(true);
    try { await work(controller.signal); }
    catch (failure) { if (!controller.signal.aborted) setError(describeApiError(failure, fallback).summary); }
    finally { if (!controller.signal.aborted) setPending(false); }
  }

  const openBase = () => guarded(async (signal) => {
    if (!baseId.trim()) throw new Error("Enter the retained asset-liability run to start from.");
    const saved = await loadBase(bookId.trim(), accountId.trim(), baseId.trim(), { signal }); if (signal.aborted) return;
    if (!matchesScope(saved.result.scope) || saved.result.runId !== baseId.trim()) throw new Error("The retained analysis returned a different run identity.");
    setBase(saved.result);
  }, "Retained analysis unavailable.");

  function addChange() {
    try {
      const alternative = name.trim();
      if (!alternative) throw new Error("Name the alternative.");
      let change: Change;
      if (kind === "New money") {
        if (!/^[A-Z]{3}$/.test(currency.trim()) || !source.trim()) throw new Error("New money needs an ISO currency and a stated source.");
        change = { alternative, kind, currency: currency.trim(), amount: positiveDecimal("The amount", amount), source: source.trim() };
      } else {
        if (!security.trim()) throw new Error("Enter a security ID.");
        if (kind === "Call" || kind === "Put") {
          if (!/^\d{4}-\d{2}-\d{2}$/.test(date)) throw new Error("Enter the assumed exercise date.");
          change = { alternative, kind, securityId: security.trim(), date };
        } else change = { alternative, kind, securityId: security.trim(), face: positiveDecimal("Face", amount), price: positiveDecimal("The clean price", price), cost: cost.trim() ? positiveDecimal("The transaction cost", cost) : "" };
      }
      reset(); setChanges((rows) => [...rows, change]); setSecurity(""); setAmount(""); setPrice(""); setCost(""); setDate("");
    } catch (failure) { setError(describeApiError(failure, "The change could not be added.").summary); }
  }

  const importProposal = () => guarded(async (signal) => {
    if (!base) throw new Error("Open the base run first.");
    const saved = await loadProposal(bookId.trim(), accountId.trim(), proposalId.trim(), { signal }); if (signal.aborted) return;
    const { request, result: proposal } = saved;
    if (!matchesScope(proposal.scope) || proposal.runId !== proposalId.trim()) throw new Error("The proposal returned a different account, book or run.");
    if (proposal.status !== "Proposed") throw new Error("That proposal has no purchases or new money to test.");
    if (proposal.analysisStart !== base.analysisStart || proposal.liabilityProfileContentSha256 !== base.liabilityProfileContentSha256) throw new Error("That proposal was solved for another date or liability profile than the base run.");
    const alternative = `Proposal ${proposal.runId}`;
    const bought: Change[] = proposal.purchases.map((purchase) => {
      const stated = request.candidates.find((candidate) => candidate.securityId === purchase.securityId)?.cleanPricePer100;
      if (stated == null) throw new Error(`The proposal states no clean price for ${purchase.securityId}. Add that purchase yourself with a price.`);
      return { alternative, kind: "Buy", securityId: purchase.securityId, face: String(purchase.face), price: String(stated), cost: "" };
    });
    if (proposal.newMoney != null && Number(proposal.newMoney) > 0) bought.push({ alternative, kind: "New money", currency: proposal.currency, amount: String(proposal.newMoney), source: `Dedicated funding proposal ${proposal.runId}` });
    setResult(null); runId.current = null; setChanges((rows) => [...rows.filter((row) => row.alternative !== alternative), ...bought]);
  }, "Retained proposal unavailable.");

  const run = () => guarded(async (signal) => {
    if (!base) throw new Error("Open the base run first.");
    if (!changes.length) throw new Error("Add at least one change.");
    setResult(null); runId.current ??= crypto.randomUUID();
    const response = await evaluate(bookId.trim(), accountId.trim(), { baseRunId: base.runId, alternatives: toAlternatives(changes), runId: runId.current }, { signal });
    if (signal.aborted) return;
    if (response.runId !== runId.current || !matchesScope(response.scope) || response.baseRunId !== base.runId) throw new Error("The evaluation returned a different account, book or run identity.");
    setResult(response);
  }, "Portfolio alternatives unavailable.");

  const loadHistory = () => guarded(async (signal) => { const rows = await list(bookId.trim(), accountId.trim(), { signal }); if (!signal.aborted) setHistory(rows); }, "Retained evaluations unavailable.");
  const reopen = (target: string) => guarded(async (signal) => {
    setResult(null);
    const saved = await load(bookId.trim(), accountId.trim(), target, { signal }); if (signal.aborted) return;
    if (!matchesScope(saved.result.scope) || saved.result.runId !== target || saved.request.baseRunId !== saved.result.baseRunId) throw new Error("The retained evaluation returned a different run identity.");
    setResult(saved.result);
  }, "Retained evaluation unavailable.");

  const exercise = kind === "Call" || kind === "Put"; const money = kind === "New money";
  return <details className="rounded border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Test portfolio alternatives</summary><div className="mt-3 space-y-3">
    <p className="text-xs text-muted-foreground">Start from a retained asset-liability analysis and test hypothetical trades, new money or an assumed call against the same liabilities. Each alternative shows what improves and what worsens. Results are retained hypothetical analyses: nothing here places an order or changes a holding, journal or mandate.</p>
    <FormRow label="Base analysis run ID" labelFor={`${id}-base`} hint="A retained run from Asset-liability analysis above."><Input id={`${id}-base`} value={baseId} onChange={(e) => { reset(); setBase(null); setBaseId(e.target.value); }} /></FormRow>
    <div className="flex flex-wrap gap-2">
      <Button type="button" variant="outline" disabled={pending} onClick={() => void openBase()}>Open base run</Button>
      <Button type="button" variant="outline" disabled={pending} onClick={() => void loadHistory()}>Load retained evaluations</Button>
    </div>
    {base ? <>
      <DenseDataTable ariaLabel="Base run holdings" caption={`Holdings in ${base.runId} · start ${base.analysisStart} · liabilities ${base.liabilityProfileId} ${base.liabilityProfileVersion}`}
        emptyText="The base run has no bond holdings." rows={base.assets} getRowId={(asset) => asset.securityId}
        columns={[
          { id: "security", label: "Security", className: "break-all font-mono", render: (asset) => asset.securityId },
          { id: "face", label: "Face", align: "right", className: "font-mono", render: (asset) => decimalText(asset.signedOriginalFace) },
          { id: "value", label: "Value", align: "right", className: "font-mono", render: (asset) => `${decimalText(asset.presentValue)} ${asset.currency}` },
          { id: "options", label: "Call or put", render: (asset) => (asset.hasEmbeddedOptionality ? "Yes" : "No") }
        ]} />
      <FormGrid columns={2}>
        <FormRow label="Alternative name" labelFor={`${id}-name`} hint="Changes with the same name are evaluated together."><Input id={`${id}-name`} value={name} onChange={(e) => setName(e.target.value)} /></FormRow>
        <FormRow label="Change" labelFor={`${id}-kind`}><Select id={`${id}-kind`} value={kind} onChange={(e) => setKind(e.target.value as ChangeKind)}>
          <option value="Buy">Buy</option><option value="Sell">Sell</option><option value="Call">Assume called</option><option value="Put">Assume put</option><option value="New money">New money</option>
        </Select></FormRow>
        {money ? null : <FormRow label="Security ID" labelFor={`${id}-security`}><Input id={`${id}-security`} list={`${id}-held`} value={security} onChange={(e) => setSecurity(e.target.value)} /></FormRow>}
        {exercise ? <FormRow label="Assumed exercise date" labelFor={`${id}-date`} hint="A declared exercise date on a coupon date."><Input id={`${id}-date`} type="date" value={date} onChange={(e) => setDate(e.target.value)} /></FormRow>
          : <FormRow label={money ? "Amount" : "Original face"} labelFor={`${id}-amount`}><Input id={`${id}-amount`} value={amount} inputMode="decimal" onChange={(e) => setAmount(e.target.value)} /></FormRow>}
        {exercise || money ? null : <>
          <FormRow label="Assumed clean price per 100" labelFor={`${id}-price`} hint="Nominal, per 100 of current face. The bond model adds accrued interest."><Input id={`${id}-price`} value={price} inputMode="decimal" onChange={(e) => setPrice(e.target.value)} /></FormRow>
          <FormRow label="Transaction cost" labelFor={`${id}-cost`} hint="Optional amount."><Input id={`${id}-cost`} value={cost} inputMode="decimal" onChange={(e) => setCost(e.target.value)} /></FormRow>
        </>}
        {money ? <>
          <FormRow label="Currency" labelFor={`${id}-currency`}><Input id={`${id}-currency`} value={currency} onChange={(e) => setCurrency(e.target.value.toUpperCase())} /></FormRow>
          <FormRow label="Source of the money" labelFor={`${id}-source`}><Input id={`${id}-source`} value={source} onChange={(e) => setSource(e.target.value)} /></FormRow>
        </> : null}
      </FormGrid>
      <datalist id={`${id}-held`}>{base.assets.map((asset) => <option key={asset.securityId} value={asset.securityId} />)}</datalist>
      <Button type="button" variant="outline" disabled={pending} onClick={addChange}>Add change</Button>
      <FormRow label="Dedicated funding proposal ID" labelFor={`${id}-proposal`} hint="Optional. Adds a proposal's purchases and new money as one alternative."><Input id={`${id}-proposal`} value={proposalId} onChange={(e) => setProposalId(e.target.value)} /></FormRow>
      <Button type="button" variant="outline" disabled={pending || !proposalId.trim()} onClick={() => void importProposal()}>Add proposal purchases</Button>
      <DenseDataTable ariaLabel="Declared changes" caption="Declared changes" emptyText="No changes yet." rows={changes.map((change, index) => ({ change, index }))} getRowId={(row) => String(row.index)}
        columns={[
          { id: "alternative", label: "Alternative", render: (row) => row.change.alternative },
          { id: "kind", label: "Change", render: (row) => row.change.kind },
          { id: "detail", label: "Detail", className: "break-all", render: (row) => describeChange(row.change) },
          { id: "remove", label: "", render: (row) => <Button type="button" variant="outline" disabled={pending} onClick={() => { reset(); setChanges((rows) => rows.filter((_, index) => index !== row.index)); }}>Remove</Button> }
        ]} />
      <Button type="button" variant="outline" disabled={pending || !changes.length} onClick={() => void run()}>Evaluate alternatives</Button>
    </> : null}
    {error ? <StatusBanner role="alert" tone="danger" title="Portfolio alternatives unavailable" detail={error} /> : null}
    {history ? <DenseDataTable ariaLabel="Retained alternative evaluations" caption="Retained evaluations, newest first" emptyText="No retained evaluations." rows={history} getRowId={(row) => row.runId}
      columns={[
        { id: "run", label: "Run", className: "break-all font-mono", render: (row) => row.runId },
        { id: "generated", label: "Generated", render: (row) => formatTimestamp(row.generatedAt) },
        { id: "base", label: "Base run", className: "break-all font-mono", render: (row) => row.baseRunId },
        { id: "names", label: "Alternatives", render: (row) => row.alternatives.join(", ") },
        { id: "open", label: "", render: (row) => <Button type="button" variant="outline" disabled={pending} onClick={() => void reopen(row.runId)}>Open</Button> }
      ]} /> : null}
    {result ? <section aria-label="Portfolio alternatives result" className="space-y-4">
      <p className="break-all text-xs text-muted-foreground">Run {result.runId} · {result.methodologyVersion} · base {result.baseRunId} · start {result.analysisStart} · liabilities {result.liabilityProfileId} {result.liabilityProfileVersion}</p>
      {result.alternatives.map((row) => <AlternativeOutcome key={row.definition.name} row={row} start={result.analysisStart} end={result.horizonEnd} />)}
      <details><summary className="cursor-pointer text-sm">Methodology and limitations</summary><ul className="list-disc space-y-1 pl-5 pt-2 text-xs">{result.limitations.map((item, index) => <li key={index}>{item}</li>)}</ul></details>
    </section> : null}
  </div></details>;
}
