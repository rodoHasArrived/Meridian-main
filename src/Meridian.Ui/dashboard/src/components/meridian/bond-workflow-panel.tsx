import { useEffect, useId, useRef, useState, type FormEvent } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { BondMarketInputsPanel } from "@/components/meridian/bond-market-inputs-panel";
import { BondSavedComparison } from "@/components/meridian/bond-saved-comparison";
import { BondScreeningPanel, type BondResearchShortlist } from "@/components/meridian/bond-screening-panel";
import { calculateBondWorkflow } from "@/lib/api/bond-workflow.api";
import { describeApiError } from "@/lib/api-errors";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { bondDecimalText, DECIMAL_LITERAL, utcInstantFromLocalInput } from "@/lib/bond-decimal-format";
import type { BondMarketObservation, BondWorkflowRequest, BondWorkflowResult } from "@/types/bond-workflow.types";

const today = () => new Date().toISOString().slice(0, 10);
type ComparisonRow = { securityId: string; result?: BondWorkflowResult; error?: string };
type PeerQuoteInputs = { price: string; fees: string; priceBasis: BondWorkflowRequest["priceBasis"] | ""; observation: BondMarketObservation | null };
const defaultPeerQuote: PeerQuoteInputs = { price: "", fees: "0", priceBasis: "NominalClean", observation: null };

/** Quotes a priced screen already read, nominally: it never prices an indexed bond, the only kind quoted in real terms. */
function screenedQuotes(shortlist?: BondResearchShortlist): Record<string, PeerQuoteInputs> {
  return Object.fromEntries(Object.entries(shortlist?.quotes ?? {}).map(([bond, observation]) => [bond, { ...defaultPeerQuote, observation }]));
}

interface BondWorkflowPanelProps {
  securityId: string;
  calculate?: typeof calculateBondWorkflow;
  shortlist?: BondResearchShortlist;
}

export function BondWorkflowPanel({ securityId, calculate = calculateBondWorkflow, shortlist }: BondWorkflowPanelProps) {
  return <WorkflowInputs key={securityId} securityId={securityId} calculate={calculate} shortlist={shortlist} />;
}

function WorkflowInputs({ securityId, calculate, shortlist }: BondWorkflowPanelProps & { calculate: typeof calculateBondWorkflow }) {
  const id = useId();
  const [economicTime, setEconomicTime] = useState(() => {
    if (!shortlist) return new Date().toISOString().slice(0, 19);
    if (shortlist.economicAsOf) return new Date(shortlist.economicAsOf).toISOString().slice(0, 19);
    const dayEnd = Date.parse(`${shortlist.criteria.asOf}T23:59:59Z`);
    return new Date(Math.min(dayEnd, Date.now())).toISOString().slice(0, 19);
  });
  const [peerQuotes, setPeerQuotes] = useState(() => screenedQuotes(shortlist));
  const screenedPrimary = shortlist?.quotes?.[securityId];
  const [settlement, setSettlement] = useState(() => shortlist?.settlementDate ?? today());
  const [quoteDate, setQuoteDate] = useState(() => screenedPrimary?.input.quote?.settlementDate ?? shortlist?.settlementDate ?? today());
  const [face, setFace] = useState("10000");
  const [price, setPrice] = useState("");
  const [fees, setFees] = useState("0");
  const [rateShift, setRateShift] = useState("0");
  const [spreadShift, setSpreadShift] = useState("0");
  const [priceBasis, setPriceBasis] = useState<BondWorkflowRequest["priceBasis"]>("NominalClean");
  const [retainedPriceBasis, setRetainedPriceBasis] = useState<BondWorkflowRequest["priceBasis"] | "">(screenedPrimary ? "NominalClean" : "");
  const [comparisons, setComparisons] = useState("");
  const [comparisonOpen, setComparisonOpen] = useState(false);
  const [comparisonFocusVersion, setComparisonFocusVersion] = useState(0);
  const comparisonInput = useRef<HTMLTextAreaElement | null>(null);
  const [knownAt, setKnownAt] = useState(shortlist?.criteria.knownAtUtc.replace(/Z$/, "") ?? "");
  const [quoteObservationId, setQuoteObservationId] = useState<string | null>(screenedPrimary?.observationId ?? null);
  const [selectionReceiptId, setSelectionReceiptId] = useState("");
  const [pricingAccountId, setPricingAccountId] = useState("");
  const [pricingBookId, setPricingBookId] = useState("");
  const [confirmationCash, setConfirmationCash] = useState("");
  const [confirmationEvidence, setConfirmationEvidence] = useState("");
  const [submittedRequests, setSubmittedRequests] = useState<BondWorkflowRequest[]>([]);
  const [result, setResult] = useState<BondWorkflowResult | null>(null);
  const [rows, setRows] = useState<ComparisonRow[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  useEffect(() => { if (comparisonFocusVersion > 0) comparisonInput.current?.focus(); }, [comparisonFocusVersion]);

  function edit(change: () => void) {
    active.current?.abort(); setPending(false); setResult(null); setRows([]); setSubmittedRequests([]); setError(null); change();
  }

  function editPeer(peer: string, inputs: Partial<PeerQuoteInputs>) {
    edit(() => setPeerQuotes((current) => ({ ...current, [peer]: { ...defaultPeerQuote, ...current[peer], ...inputs } })));
  }

  function clearPeerObservations() {
    setPeerQuotes((current) => Object.fromEntries(Object.entries(current).map(([peer, quote]) =>
      [peer, quote.observation ? { ...quote, observation: null, priceBasis: "" } : quote])));
  }

  function clearScopedSelections() {
    clearPeerObservations();
    if (quoteObservationId) {
      setQuoteObservationId(null);
      setRetainedPriceBasis("");
      setQuoteDate("");
    }
    setSelectionReceiptId("");
  }

  async function submit(event: FormEvent) {
    event.preventDefault(); active.current?.abort();
    const controller = new AbortController(); active.current = controller;
    setError(null); setResult(null); setRows([]); setSubmittedRequests([]);
    const asOf = utcInstantFromLocalInput(economicTime);
    if (![face, fees, rateShift, spreadShift].every((value) => DECIMAL_LITERAL.test(value.trim()))
      || !Number.isFinite(Date.parse(asOf)) || !settlement || !quoteDate || Number(face) <= 0 || Number(fees) < 0
      || (knownAt && !Number.isFinite(Date.parse(utcInstantFromLocalInput(knownAt))))
      || (price.trim() !== "" && (!DECIMAL_LITERAL.test(price.trim()) || Number(price) < 0))) {
      setError("Enter valid dates, positive original face, and decimal price, fees and shifts."); return;
    }
    if (confirmationCash.trim() && (!DECIMAL_LITERAL.test(confirmationCash.trim()) || !confirmationEvidence.trim())) {
      setError("A confirmation cash amount requires a decimal amount and its retained evidence reference."); return;
    }
    if (Boolean(pricingAccountId.trim()) !== Boolean(pricingBookId.trim())) {
      setError("Account-specific pricing requires both its account ID and authorized ledger book ID."); return;
    }
    const effectivePriceBasis = quoteObservationId ? retainedPriceBasis : priceBasis;
    if (!effectivePriceBasis) {
      setError("Choose the nominal or real price basis for the selected primary quote."); return;
    }
    const manualPeers = shortlist ? [] : comparisons.split(/\r?\n/).filter((line) => line.trim())
      .map((line) => line.split(",").map((part) => part.trim()));
    if (manualPeers.some((parts) => parts.length !== 2)) {
      setError("Enter comparison rows as security ID, clean price.");
      return;
    }
    const peers = shortlist
      ? shortlist.securityIds.slice(1).map((peer) => ({ securityId: peer, ...(peerQuotes[peer] ?? defaultPeerQuote) }))
      : manualPeers.map(([peer, peerPrice]) => ({ securityId: peer, price: peerPrice, fees, priceBasis: effectivePriceBasis, observation: null }));
    if (peers.length > 9 || peers.some((peer) => !peer.securityId
      || (!peer.observation && (!DECIMAL_LITERAL.test(peer.price.trim()) || Number(peer.price) < 0))
      || !DECIMAL_LITERAL.test(peer.fees.trim()) || Number(peer.fees) < 0)) {
      setError(shortlist ? "Enter a valid clean quote and nonnegative fees for each selected comparison bond."
        : "Enter up to nine comparison rows as security ID, clean price. Each row needs its own price.");
      return;
    }
    if (peers.some((peer) => !peer.priceBasis)) {
      setError("Choose the nominal or real price basis for each selected comparison bond."); return;
    }
    const request: BondWorkflowRequest = {
      securityId, context: { asOf, settlementDate: settlement, ...(knownAt ? { knownAt: shortlist?.criteria.knownAtUtc ?? utcInstantFromLocalInput(knownAt) } : {}) },
      originalFace: face.trim(), cleanPricePer100: price.trim() || null, quoteSettlementDate: quoteDate,
      fees: fees.trim(), priceBasis: effectivePriceBasis, rateShiftBps: rateShift.trim(), spreadShiftBps: spreadShift.trim(),
      quoteObservationId, priceSelectionReceiptId: selectionReceiptId.trim() || null, accountId: pricingAccountId.trim() || null,
      observedDirtyCash: confirmationCash.trim() || null, confirmationEvidenceReference: confirmationEvidence.trim() || null
    };
    setPending(true);
    const candidates: BondWorkflowRequest[] = [request, ...peers.map((peer) => ({
      ...request, securityId: peer.securityId, cleanPricePer100: peer.observation ? null : peer.price.trim(),
      fees: peer.fees.trim(), priceBasis: peer.priceBasis as BondWorkflowRequest["priceBasis"],
      quoteSettlementDate: peer.observation?.input.quote?.settlementDate ?? (shortlist ? settlement : request.quoteSettlementDate),
      quoteObservationId: peer.observation?.observationId ?? null, priceSelectionReceiptId: null, observedDirtyCash: null, confirmationEvidenceReference: null
    }))];
    const responses = await Promise.all(candidates.map(async (candidate): Promise<ComparisonRow> => {
      try {
        const calculated = await calculate(candidate,
          { signal: controller.signal, allowDevelopmentFallback: false, ledgerBookId: pricingBookId.trim() || undefined });
        if (calculated.securityId.toLowerCase() !== candidate.securityId.toLowerCase()) throw new Error("Response security does not match the requested bond.");
        if (calculated.context.settlementDate !== settlement || Date.parse(calculated.context.asOf) !== Date.parse(request.context.asOf)
          || (shortlist && (!calculated.context.knownAt || Date.parse(calculated.context.knownAt) !== Date.parse(knownAt + "Z"))))
          throw new Error("Response dates do not match the reviewed calculation.");
        return { securityId: candidate.securityId, result: calculated };
      } catch (failure) {
        return { securityId: candidate.securityId, error: describeApiError(failure, "Bond calculation unavailable.").summary };
      }
    }));
    if (controller.signal.aborted) return;
    if (!shortlist || responses.every((row) => row.result && !row.result.isBlocked)) {
      setSubmittedRequests(candidates.map((candidate, index) => responses[index].result?.request ?? candidate));
    }
    setRows(responses); setResult(responses[0].result ?? null); setError(responses[0].error ?? null); setPending(false);
  }

  return <Card className="panel-surface">
    <CardHeader><div className="flex flex-wrap items-center justify-between gap-2"><CardTitle>Bond purchase and comparison</CardTitle><Badge variant="outline">All-model analysis</Badge></div>
      <CardDescription>{shortlist ? <>Primary bond <span className="break-all font-mono">{shortlist.labels[securityId] ?? securityId}</span>. </> : null}Original face, signed cash flows and retained model inputs. Manual prices are operator assumptions. Forecast yields and modeled settlement adjustments remain distinct from provider quotes.</CardDescription></CardHeader>
    <CardContent className="space-y-4">
      <form onSubmit={submit} aria-label="Bond workflow inputs" className="space-y-3">
        <FormGrid columns={3}>
          <FormRow label="Economic date and time (UTC)" labelFor={`${id}-date`} hint={<span id={`${id}-economic-help`}>Enter UTC. Quotes observed after this instant remain unavailable. Selecting a quote keeps this cutoff unchanged.</span>}><Input id={`${id}-date`} type="datetime-local" step="1" aria-describedby={`${id}-economic-help`} readOnly={Boolean(shortlist)} value={economicTime} onChange={(e) => edit(() => { setEconomicTime(e.target.value); clearScopedSelections(); })} required /></FormRow>
          <FormRow label="Comparison settlement" labelFor={`${id}-settle`}><Input id={`${id}-settle`} type="date" value={settlement} onChange={(e) => edit(() => setSettlement(e.target.value))} required /></FormRow>
          <FormRow label="Original quote settlement" labelFor={`${id}-quote`}><Input id={`${id}-quote`} type="date" value={quoteDate} onChange={(e) => edit(() => setQuoteDate(e.target.value))} required /></FormRow>
          <FormRow label="Original face amount" labelFor={`${id}-face`}><Input id={`${id}-face`} inputMode="decimal" value={face} onChange={(e) => edit(() => setFace(e.target.value))} /></FormRow>
          <FormRow label="Clean quote / 100 current face" labelFor={`${id}-price`} hint="Optional for curve valuation. Manual editing clears a retained quote selection."><Input id={`${id}-price`} inputMode="decimal" value={price} onChange={(e) => edit(() => { setPrice(e.target.value); setQuoteObservationId(null); setSelectionReceiptId(""); })} /></FormRow>
          <FormRow label="Quote basis" labelFor={`${id}-basis`} hint="Manual prices start nominal; verify the basis. Retained clean/dirty metadata is separate."><Select id={`${id}-basis`} value={quoteObservationId ? retainedPriceBasis : priceBasis} onChange={(e) => edit(() => { if (quoteObservationId) setRetainedPriceBasis(e.target.value as BondWorkflowRequest["priceBasis"] | ""); else setPriceBasis(e.target.value as BondWorkflowRequest["priceBasis"]); })}>{quoteObservationId ? <option value="">Choose nominal or real</option> : null}<option value="NominalClean">Nominal clean</option><option value="RealClean">Real clean · indexed principal</option></Select></FormRow>
          <FormRow label="Fees (transaction currency)" labelFor={`${id}-fees`}><Input id={`${id}-fees`} inputMode="decimal" value={fees} onChange={(e) => edit(() => setFees(e.target.value))} /></FormRow>
          <FormRow label="Parallel rate shift (bp)" labelFor={`${id}-rates`}><Input id={`${id}-rates`} inputMode="decimal" value={rateShift} onChange={(e) => edit(() => setRateShift(e.target.value))} /></FormRow>
          <FormRow label="Credit spread shift (bp)" labelFor={`${id}-spread`}><Input id={`${id}-spread`} inputMode="decimal" value={spreadShift} onChange={(e) => edit(() => setSpreadShift(e.target.value))} /></FormRow>
        </FormGrid>
        <FormRow label="Knowledge cutoff (UTC, optional)" labelFor={`${id}-known`}><Input id={`${id}-known`} type="datetime-local" step="0.001" readOnly={Boolean(shortlist)} value={knownAt} onChange={(e) => edit(() => { setKnownAt(e.target.value); clearScopedSelections(); })} /></FormRow>
        <FormRow label="Price selection receipt ID (optional)" labelFor={`${id}-receipt`} hint="Use an existing retained pricing decision. The server verifies its exact inputs."><Input id={`${id}-receipt`} value={selectionReceiptId} onChange={(e) => edit(() => setSelectionReceiptId(e.target.value))} /></FormRow>
        <FormRow label="Pricing account ID (optional)" labelFor={`${id}-pricing-account`} hint="Scopes connection entitlement checks and retained pricing selection."><Input id={`${id}-pricing-account`} value={pricingAccountId} onChange={(e) => edit(() => { setPricingAccountId(e.target.value); clearScopedSelections(); })} /></FormRow>
        <FormRow label="Pricing ledger book ID (required with account)" labelFor={`${id}-pricing-book`}><Input id={`${id}-pricing-book`} value={pricingBookId} onChange={(e) => edit(() => { setPricingBookId(e.target.value); clearScopedSelections(); })} /></FormRow>
        <details><summary className="cursor-pointer text-sm font-medium">Compare a broker confirmation</summary><FormGrid columns={2}><FormRow label="Observed confirmation cash" labelFor={`${id}-confirmation`}><Input id={`${id}-confirmation`} inputMode="decimal" value={confirmationCash} onChange={(e) => edit(() => setConfirmationCash(e.target.value))} /></FormRow><FormRow label="Confirmation evidence reference" labelFor={`${id}-confirmation-evidence`}><Input id={`${id}-confirmation-evidence`} value={confirmationEvidence} onChange={(e) => edit(() => setConfirmationEvidence(e.target.value))} /></FormRow></FormGrid></details>
        {quoteObservationId ? <p className="break-all text-xs text-muted-foreground">Selected retained quote {quoteObservationId}. <Button type="button" variant="outline" size="sm" onClick={() => edit(() => { setQuoteObservationId(null); setRetainedPriceBasis(""); setSelectionReceiptId(""); })}>Clear retained quote</Button></p> : null}
        {shortlist ? <><p className="text-xs text-muted-foreground">Quote input coverage only: a manual assumption or selected observation does not establish valuation readiness. The calculation checks terms, cutoffs, currency and other required evidence.</p>
          <p className="break-all text-xs">Quote input for {shortlist.labels[securityId] ?? securityId}: {quoteObservationId ? `Retained observation ${quoteObservationId}` : price.trim() ? "Manual assumption (not verified)" : "No quote selected (curve valuation may be available)"}</p></> : null}
        {shortlist ? shortlist.securityIds.slice(1).map((peer) => {
          const label = shortlist.labels[peer] ?? peer;
          const quote = peerQuotes[peer] ?? defaultPeerQuote;
          return <div key={peer} className="space-y-2"><p className="break-all text-xs">Quote input for {label}: {quote.observation ? `Retained observation ${quote.observation.observationId} · ${quote.observation.input.sourceName} · economic date ${quote.observation.input.economicDate} · original settlement ${quote.observation.input.quote?.settlementDate}` : quote.price.trim() ? "Manual assumption (not verified)" : "Missing"}</p><FormGrid columns={3}>
            <FormRow label={`Clean quote for ${label}`} labelFor={`${id}-price-${peer}`} hint="Price per 100 current face at comparison settlement.">
              <Input id={`${id}-price-${peer}`} inputMode="decimal" value={quote.price}
                onChange={(event) => editPeer(peer, { price: event.target.value, observation: null })} />
            </FormRow>
            <FormRow label={`Quote basis for ${label}`} labelFor={`${id}-basis-${peer}`} hint="Manual prices start nominal; verify the basis. Retained clean/dirty metadata is separate.">
              <Select id={`${id}-basis-${peer}`} value={quote.priceBasis}
                onChange={(event) => editPeer(peer, { priceBasis: event.target.value as PeerQuoteInputs["priceBasis"] })}>
                <option value="">Choose nominal or real</option>
                <option value="NominalClean">Nominal clean</option>
                <option value="RealClean">Real clean · indexed principal</option>
              </Select>
            </FormRow>
            <FormRow label={`Fees for ${label}`} labelFor={`${id}-fees-${peer}`} hint="In this bond's transaction currency.">
              <Input id={`${id}-fees-${peer}`} inputMode="decimal" value={quote.fees}
                onChange={(event) => editPeer(peer, { fees: event.target.value })} />
            </FormRow>
          </FormGrid>{quote.observation ? <Button type="button" variant="outline" size="sm" onClick={() => editPeer(peer, { observation: null })}>Clear retained quote for {label}</Button> : null}</div>;
        }) : <details open={comparisonOpen} onToggle={(event) => setComparisonOpen(event.currentTarget.open)}><summary className="cursor-pointer text-sm font-medium">Compare other bonds at the same face and settlement</summary>
          <label className="mt-2 block text-sm" htmlFor={`${id}-compare`}>One security ID and clean price per line, separated by a comma</label>
          <textarea ref={comparisonInput} id={`${id}-compare`} className="mt-1 min-h-24 w-full rounded border border-border bg-background p-2 text-sm focus-visible:outline focus-visible:outline-2" value={comparisons} onChange={(e) => edit(() => setComparisons(e.target.value))} />
          <p className="text-xs text-muted-foreground">Up to nine alternatives. Compare monetary values within the same currency; no FX conversion is implied.</p>
        </details>}
        <Button type="submit" disabled={pending}>{pending ? "Calculating bonds…" : "Calculate purchase and comparison"}</Button>
      </form>
      <BondMarketInputsPanel key={`${securityId}-${pricingAccountId}`} securityId={securityId} accountId={pricingAccountId} onQuoteSelected={(observation) => edit(() => { setQuoteObservationId(observation.observationId); setRetainedPriceBasis(""); setPrice(""); setSelectionReceiptId(""); if (observation.input.quote) setQuoteDate(observation.input.quote.settlementDate); })} />
      {shortlist ? shortlist.securityIds.slice(1).map((peer) => <section key={`${peer}-${pricingAccountId}`} aria-label={`Market evidence for ${shortlist.labels[peer] ?? peer}`} className="space-y-2">
        <h4 className="break-all text-sm font-medium">Market evidence for {shortlist.labels[peer] ?? peer}</h4>
        <BondMarketInputsPanel securityId={peer} accountId={pricingAccountId} showIntake={false} onQuoteSelected={(observation) => editPeer(peer, { observation, price: "", priceBasis: "" })} />
      </section>) : null}
      {shortlist ? null : <BondScreeningPanel key={`screen-${economicTime.slice(0, 10)}-${knownAt}`} asOf={economicTime.slice(0, 10)} knownAtUtc={knownAt ? utcInstantFromLocalInput(knownAt) : undefined} currentSecurityId={securityId} onCandidate={(candidate) => edit(() => { setComparisons((current) => current.split(/\r?\n/).some((line) => line.split(",")[0].trim() === candidate) ? current : `${current}${current.trim() ? "\n" : ""}${candidate}, `); setComparisonOpen(true); setComparisonFocusVersion((version) => version + 1); })} />}
      {error ? <StatusBanner tone="danger" role="alert" title="Calculation unavailable" detail={error} /> : null}
      {rows.length > 1 ? <DenseDataTable
        ariaLabel="Bond comparison at common original face and settlement; amounts remain in each currency"
        caption="Bond comparison at common original face and settlement; amounts remain in each currency"
        emptyText="No bonds to compare"
        maxVisibleRows={null}
        rows={rows.map((row, index) => ({ row, index }))}
        getRowId={({ row, index }) => `${row.securityId}-${index}`}
        columns={[
          { id: "security", label: "Security", rowHeader: true, className: "max-w-64 break-words", render: ({ row }) => shortlist?.labels[row.securityId] ?? row.securityId },
          { id: "currency", label: "Currency", render: ({ row }) => row.result?.currency ?? "Unavailable" },
          { id: "cash", label: "Total purchase cash", render: ({ row }) => bondDecimalText(row.result?.totalCash) },
          { id: "pv", label: "Present value", render: ({ row }) => bondDecimalText(row.result?.presentValue) },
          {
            id: "yield", label: "Projected-flow yield (annual fraction)", render: ({ row }) => <>{bondDecimalText(row.result?.yield)}
              {row.result?.yieldBasis === "NominalForecastCashFlowAnnualEffective"
                ? <p className="text-xs text-muted-foreground">Forecast cash flows</p> : null}</>
          },
          { id: "ytw", label: "Yield to worst (annual fraction)", render: ({ row }) => bondDecimalText(row.result?.yieldToWorst) },
          { id: "duration", label: "Duration (years)", render: ({ row }) => bondDecimalText(row.result?.duration) },
          { id: "dv01", label: "DV01 / bp", render: ({ row }) => bondDecimalText(row.result?.dv01) },
          {
            id: "coverage", label: "Coverage / evidence", render: ({ row }) => <div className="flex flex-wrap items-center gap-2"><span>{row.error ?? (row.result?.isBlocked ? "Blocked" : row.result?.issues.length || row.result?.metrics.some((metric) => !metric.available) ? "Partial coverage" : "Calculated")}</span>
              {row.result ? <Button type="button" size="sm" variant="outline" aria-label={`Inspect calculation for ${row.securityId}`} onClick={() => { setResult(row.result!); setError(null); }}>Inspect</Button> : null}
            </div>
          }
        ]}
      /> : null}
      {result ? <WorkflowResult result={result} /> : null}
      {shortlist && rows.some((row) => !row.result || row.result.isBlocked)
        ? <StatusBanner tone="warning" title="Comparison coverage is incomplete" detail="Resolve unavailable or blocked bonds before retaining this shortlist." />
        : null}
      <BondSavedComparison requests={submittedRequests} screeningCriteria={shortlist?.criteria}
        pricingScope={shortlist && pricingAccountId.trim() ? { accountId: pricingAccountId.trim(), bookId: pricingBookId.trim() } : undefined} />
    </CardContent>
  </Card>;
}

function WorkflowResult({ result }: { result: BondWorkflowResult }) {
  const metrics = [["Clean consideration", result.cleanConsideration], ["Purchased accrued interest", result.accruedInterest], ["Fees", result.fees], ["Total purchase cash", result.totalCash], ["Curve present value", result.presentValue], ["Current face", result.currentFace], ["Meridian projected-flow yield (annual fraction)", result.yield], ["Meridian yield to worst (annual fraction)", result.yieldToWorst], ["Provider yield (provider convention)", result.providerYield], ["Calibrated spread (annual fraction)", result.calibratedSpread], ["DV01 (signed cash / bp)", result.dv01], ["CS01 (signed cash / bp)", result.cs01], ["Duration (years)", result.duration]] as const;
  return <section aria-label="Bond workflow result" className="space-y-3">
    <div className="flex flex-wrap gap-2"><Badge variant="outline">{result.currency}</Badge><Badge variant="outline">{result.modelVersion}</Badge><Badge variant="outline">{result.isBlocked ? "Calculation blocked" : result.issues.length ? "Partial coverage" : "Calculated"}</Badge></div>
    <p className="break-all text-xs text-muted-foreground">Security {result.securityId}</p>
    <dl className="grid gap-3 sm:grid-cols-2 xl:grid-cols-3">{metrics.map(([label, value]) => <div key={label}><dt className="text-xs text-muted-foreground">{label}</dt><dd className="font-mono text-sm">{bondDecimalText(value)}</dd></div>)}</dl>
    <p className="text-xs text-muted-foreground">Amounts are absolute {result.currency} for original face {bondDecimalText(result.originalFace)}. Coupon outflows remain negative. This preview grants no trading, payment or posting authority.</p>
    <p className="text-xs text-muted-foreground">Yield basis: {result.yieldBasis === "NominalForecastCashFlowAnnualEffective" ? "Nominal forecast cash flows, annual effective. Future rates or index levels remain assumptions." : "Annual-effective cash-flow yield."}</p>
    {result.quoteSource ? <p className="text-xs text-muted-foreground">Quote source: {result.quoteSource} · {result.quoteCategory ?? "Category unavailable"} · observed {result.quoteObservedAt ?? "Time unavailable"}{result.quoteIsExpired ? " · Expired quote" : ""}</p> : null}
    {result.quoteSettlementDate && result.quoteSettlementDate !== result.context.settlementDate ? <StatusBanner tone="info" title="Modeled settlement adjustment" detail={<>Original settlement {result.quoteSettlementDate}: clean {bondDecimalText(result.originalCleanConsideration)}, dirty {bondDecimalText(result.originalDirtyConsideration)}. Comparison settlement {result.context.settlementDate}. The original quote remains source evidence; adjusted amounts use the retained cash-flow model and calibrated spread.</>} /> : null}
    {result.settlementDifference != null ? <StatusBanner tone={/^-?0(?:\.0+)?$/.test(String(result.settlementDifference)) ? "success" : "warning"} title="Broker confirmation cash difference" detail={`${bondDecimalText(result.settlementDifference)} ${result.currency} · observed cash less calculated clean consideration, accrued interest and fees.`} /> : null}
    {result.providerYieldConvention ? <p className="text-xs text-muted-foreground">Provider yield convention: {result.providerYieldConvention}. It remains separate from Meridian-calculated yields.</p> : null}
    {result.quoteObservationId || result.priceSelectionReceiptId ? <p className="break-all text-xs text-muted-foreground">Quote observation: {result.quoteObservationId ?? "None"} · price selection receipt: {result.priceSelectionReceiptId ?? "None"}</p> : null}
    {result.exerciseScenarios?.length ? <details><summary className="cursor-pointer text-sm">Discrete exercise yields and notice dates</summary><ul className="space-y-1 pt-2 text-xs">{result.exerciseScenarios.map((scenario, index) => <li key={index}>{scenario.kind} · {scenario.exerciseDate} · redemption {bondDecimalText(scenario.redemptionPrice)} · yield {bondDecimalText(scenario.yield)} · latest notice {scenario.latestNoticeDate ?? "Unavailable"}{scenario.issue ? ` · ${scenario.issue}` : ""}</li>)}</ul></details> : null}
    {result.issues.length ? <StatusBanner tone="warning" title="Input and metric coverage" detail={<ul className="space-y-1">{result.issues.map((issue, index) => <li key={`${issue.code}-${index}`}>{issue.operation}: {issue.reason} <span className="break-all">({issue.code})</span></li>)}</ul>} /> : null}
    {result.metrics.some((metric) => !metric.available) ? <ul className="text-xs text-muted-foreground">{result.metrics.filter((metric) => !metric.available).map((metric) => <li key={metric.name}>{metric.name}: {metric.reason ?? "Unavailable"}</li>)}</ul> : null}
    <div><p className="mb-2 text-left text-sm font-medium">Expected coupon and principal cash</p><DenseDataTable
      ariaLabel="Expected coupon and principal cash"
      emptyText="No projected payments available."
      maxVisibleRows={null}
      rows={result.cashFlows.map((flow, index) => ({ flow, index }))}
      getRowId={({ flow, index }) => `${flow.paymentDate}-${index}`}
      columns={[
        { id: "date", label: "Payment date", render: ({ flow }) => flow.paymentDate },
        { id: "coupon", label: "Coupon", className: "font-mono", render: ({ flow }) => bondDecimalText(flow.interest) },
        { id: "principal", label: "Principal", className: "font-mono", render: ({ flow }) => bondDecimalText(flow.principal) },
        { id: "outstanding", label: "Outstanding principal", className: "font-mono", render: ({ flow }) => bondDecimalText(flow.outstandingPrincipal) },
        { id: "indexRatio", label: "Index ratio", className: "font-mono", render: ({ flow }) => bondDecimalText(flow.indexRatio) },
        { id: "evidence", label: "Rate evidence", render: ({ flow }) => <>{flow.isForecast ? "Includes forecasts" : "Contractual / observed"}{flow.observations.length ? <details><summary className="cursor-pointer">{flow.observations.length} observations</summary><ul className="max-h-48 overflow-auto text-xs">{flow.observations.map((observation, observationIndex) => <li key={observationIndex}>{observation.observationDate} · {observation.days} days · {bondDecimalText(observation.rate)} · {observation.isObserved ? "Observed" : "Forecast"} · {observation.source}</li>)}</ul></details> : null}</> }
      ]}
    /></div>
    <details><summary className="cursor-pointer text-sm font-medium">Retained calculation inputs ({result.inputs.length})</summary><ul className="space-y-2 pt-2 text-xs">{result.inputs.map((input, index) => <li key={index} className="break-all">{input.kind} · {input.key}{input.version != null ? ` · version ${input.version}` : ""}{input.contentSha256 ? ` · SHA-256 ${input.contentSha256}` : ""}</li>)}</ul></details>
  </section>;
}
