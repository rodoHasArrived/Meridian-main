import { useEffect, useId, useRef, useState } from "react";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { FormGrid, FormRow } from "@/components/ui/form";
import { StatusBanner } from "@/components/ui/status-banner";
import { listAccountDedications, loadAccountDedication, proposeAccountDedication } from "@/lib/api/asset-liability.api";
import { describeApiError } from "@/lib/api-errors";
import { formatTimestamp } from "@/lib/format";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import type {
  AlmDedicationCandidate, AlmDedicationLedgerRow, AlmDedicationStatus, AlmLiabilityProfile, AlmOpeningLiquidity,
  AssetLiabilityDedicationResult, AssetLiabilityDedicationRunSummary
} from "@/types/asset-liability.types";

type Api = { propose?: typeof proposeAccountDedication; list?: typeof listAccountDedications; load?: typeof loadAccountDedication };

const statusText: Record<AlmDedicationStatus, { title: string; tone: "success" | "info" | "warning" | "danger" }> = {
  Proposed: { title: "Proposal found: every payment is met with the reserve kept", tone: "success" },
  AlreadyFunded: { title: "Already funded: no purchase is needed", tone: "info" },
  Infeasible: { title: "Infeasible: the stated limits cannot all hold, and none was relaxed", tone: "warning" },
  Unavailable: { title: "Unavailable: required evidence is missing", tone: "danger" }
};

function optionalDecimal(label: string, value: string) {
  const text = value.trim();
  if (!text) return null;
  if (!DECIMAL_LITERAL.test(text)) throw new Error(`${label} must be a decimal number.`);
  return text;
}

function LedgerTable({ label, rows, currency }: { label: string; rows: AlmDedicationLedgerRow[]; currency: string }) {
  return <DenseDataTable
    ariaLabel={label} caption={`${label} · ${currency} · end-of-day cash; a shortfall is measured against the reserve`}
    emptyText="No ledger rows." rows={rows} getRowId={(row) => row.date}
    getRowClassName={(row) => (Number(row.shortfall) > 0 ? "text-danger" : undefined)}
    columns={[
      { id: "date", label: "Date", render: (row) => row.date },
      { id: "payments", label: "Liability payments", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.liabilityPayments) },
      { id: "existing", label: "Existing receipts", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.existingReceipts) },
      { id: "proposed", label: "Proposed receipts", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.proposedReceipts) },
      { id: "purchase", label: "Purchases paid", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.purchaseCost) },
      { id: "newMoney", label: "New money", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.newMoney) },
      { id: "closing", label: "Closing cash", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.closingCash) },
      { id: "shortfall", label: "Shortfall", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.shortfall) }
    ]}
  />;
}

/**
 * Dedicated funding proposal: the minimum new money, and the Security Master bonds to buy with it at the
 * analysis start, so that one currency's liabilities are met on every payment date given accepted holdings
 * and settled cash. Mandate limits are hard constraints. Nothing here places an order or changes a holding.
 */
export function AccountDedicationPanel({ bookId, accountId, asOf, propose = proposeAccountDedication, list = listAccountDedications, load = loadAccountDedication }: {
  bookId: string; accountId: string; asOf: string;
} & Api) {
  const id = useId();
  const [profile, setProfile] = useState(""); const [opening, setOpening] = useState(""); const [candidates, setCandidates] = useState("");
  const [currency, setCurrency] = useState("USD"); const [horizon, setHorizon] = useState(""); const [includeExisting, setIncludeExisting] = useState(true);
  const [maxCost, setMaxCost] = useState(""); const [issuerShare, setIssuerShare] = useState(""); const [securityShare, setSecurityShare] = useState(""); const [lotFace, setLotFace] = useState(""); const [maxNewMoney, setMaxNewMoney] = useState("");
  const [runId, setRunId] = useState("");
  const [result, setResult] = useState<AssetLiabilityDedicationResult | null>(null); const [history, setHistory] = useState<AssetLiabilityDedicationRunSummary[] | null>(null);
  const [error, setError] = useState<string | null>(null); const [pending, setPending] = useState(false);
  const [context, setContext] = useState<AssetLiabilityDedicationResult["context"] | null>(null);
  const active = useRef<AbortController | null>(null); useEffect(() => () => active.current?.abort(), []);

  function edit(change: () => void) { active.current?.abort(); setPending(false); setError(null); setResult(null); setRunId(""); setContext(null); change(); }
  async function guarded(work: (signal: AbortSignal) => Promise<void>, fallback: string) {
    active.current?.abort(); const controller = new AbortController(); active.current = controller; setError(null);
    if (!bookId.trim() || !accountId.trim() || !asOf) { setError("Enter an account, ledger book and planning start date first."); return; }
    setPending(true);
    try { await work(controller.signal); }
    catch (failure) { if (!controller.signal.aborted) setError(describeApiError(failure, fallback).summary); }
    finally { if (!controller.signal.aborted) setPending(false); }
  }

  const run = () => guarded(async (signal) => {
    let liabilities: AlmLiabilityProfile; let liquidity: AlmOpeningLiquidity[]; let offered: AlmDedicationCandidate[];
    try { liabilities = JSON.parse(profile); liquidity = JSON.parse(opening || "[]"); offered = JSON.parse(candidates || "[]"); }
    catch { throw new Error("Liability profile, opening cash and candidates must be valid JSON."); }
    if (!Array.isArray(liabilities?.flows)) throw new Error("The liability profile needs a flows array.");
    if (!Array.isArray(liquidity) || !Array.isArray(offered)) throw new Error("Opening cash and candidates must be arrays.");
    if (!/^[A-Z]{3}$/.test(currency.trim())) throw new Error("Enter the ISO currency to fund.");
    if (!/^\d{4}-\d{2}-\d{2}$/.test(horizon)) throw new Error("Enter a horizon end date.");
    const identity = runId.trim() || crypto.randomUUID(); setRunId(identity);
    const cutoffs = context ?? { asOf: `${asOf}T00:00:00Z`, settlementDate: asOf, knownAt: new Date().toISOString() }; setContext(cutoffs);
    const response = await propose(bookId.trim(), accountId.trim(), {
      context: cutoffs, liabilities, currency: currency.trim(), openingLiquidity: liquidity, candidates: offered, horizonEnd: horizon,
      includeExistingHoldings: includeExisting, maxPurchaseCost: optionalDecimal("The purchase cost ceiling", maxCost),
      maxIssuerCostShare: optionalDecimal("The issuer limit", issuerShare), maxSecurityCostShare: optionalDecimal("The security limit", securityShare),
      lotFace: optionalDecimal("The lot face", lotFace), maxNewMoney: optionalDecimal("The new money limit", maxNewMoney), runId: identity
    }, { signal });
    if (signal.aborted) return;
    if (response.scope.accountId.toLowerCase() !== accountId.trim().toLowerCase()) throw new Error("The proposal returned a different account.");
    setResult(response);
  }, "Dedicated funding proposal unavailable.");

  const loadHistory = () => guarded(async (signal) => { const rows = await list(bookId.trim(), accountId.trim(), { signal }); if (!signal.aborted) setHistory(rows); }, "Retained proposals unavailable.");
  const reopen = (target: string) => guarded(async (signal) => {
    const saved = await load(bookId.trim(), accountId.trim(), target, { signal }); if (signal.aborted) return;
    if (saved.result.runId !== target) throw new Error("The retained proposal returned a different run identity.");
    setResult(saved.result); setRunId(target); setContext(saved.request.context);
  }, "Retained proposal unavailable.");

  const status = result ? statusText[result.status] : null;
  return <details className="rounded border border-border p-3"><summary className="cursor-pointer text-sm font-medium">Dedicated funding proposal</summary><div className="mt-3 space-y-3">
    <p className="text-xs text-muted-foreground">Find the minimum new money, and the bonds to buy with it, so that every payment in one currency is met on its date with the reserve kept. Existing holdings and settled cash are counted first. Limits are never relaxed. The result is a retained hypothetical proposal: it places no order and changes no holding, journal or mandate.</p>
    <label htmlFor={`${id}-profile`} className="block text-xs">Liability profile JSON (same shape as the asset-liability analysis; amounts that are null keep the proposal unavailable)</label>
    <textarea id={`${id}-profile`} value={profile} onChange={(e) => edit(() => setProfile(e.target.value))} className="min-h-24 w-full rounded border border-border bg-background p-2 font-mono text-xs" />
    <label htmlFor={`${id}-opening`} className="block text-xs">Settled opening cash JSON: one row per currency with currency, amount, source and optional minimumReserve</label>
    <textarea id={`${id}-opening`} value={opening} onChange={(e) => edit(() => setOpening(e.target.value))} className="min-h-12 w-full rounded border border-border bg-background p-2 font-mono text-xs" />
    <label htmlFor={`${id}-candidates`} className="block text-xs">Candidate bonds JSON: securityId, optional cleanPricePer100 (stated purchase price) and optional maxFace</label>
    <textarea id={`${id}-candidates`} value={candidates} onChange={(e) => edit(() => setCandidates(e.target.value))} className="min-h-16 w-full rounded border border-border bg-background p-2 font-mono text-xs" />
    <FormGrid columns={2}>
      <FormRow label="Currency to fund" labelFor={`${id}-currency`}><Input id={`${id}-currency`} value={currency} onChange={(e) => edit(() => setCurrency(e.target.value.toUpperCase()))} /></FormRow>
      <FormRow label="Dedication horizon end" labelFor={`${id}-horizon`}><Input id={`${id}-horizon`} type="date" value={horizon} onChange={(e) => edit(() => setHorizon(e.target.value))} /></FormRow>
      <FormRow label="New money available" labelFor={`${id}-new-money`} hint="Optional. Without it, uninvested new money held as cash can always fund the gap."><Input id={`${id}-new-money`} value={maxNewMoney} inputMode="decimal" onChange={(e) => edit(() => setMaxNewMoney(e.target.value))} /></FormRow>
      <FormRow label="Purchase cost ceiling" labelFor={`${id}-max-cost`} hint="Optional."><Input id={`${id}-max-cost`} value={maxCost} inputMode="decimal" onChange={(e) => edit(() => setMaxCost(e.target.value))} /></FormRow>
      <FormRow label="Maximum share per issuer" labelFor={`${id}-issuer`} hint="Optional fraction of purchase cost: 0.4 is 40%."><Input id={`${id}-issuer`} value={issuerShare} inputMode="decimal" onChange={(e) => edit(() => setIssuerShare(e.target.value))} /></FormRow>
      <FormRow label="Maximum share per security" labelFor={`${id}-security`} hint="Optional fraction of purchase cost."><Input id={`${id}-security`} value={securityShare} inputMode="decimal" onChange={(e) => edit(() => setSecurityShare(e.target.value))} /></FormRow>
      <FormRow label="Lot face" labelFor={`${id}-lot`} hint="Optional. Proposes whole lots of this face."><Input id={`${id}-lot`} value={lotFace} inputMode="decimal" onChange={(e) => edit(() => setLotFace(e.target.value))} /></FormRow>
    </FormGrid>
    <label className="flex items-center gap-2 text-xs"><input type="checkbox" checked={includeExisting} onChange={(e) => edit(() => setIncludeExisting(e.target.checked))} />Count receipts from accepted holdings</label>
    <FormRow label="Proposal run ID" labelFor={`${id}-run`} hint="Blank generates an ID. A retained proposal is never recalculated."><Input id={`${id}-run`} value={runId} onChange={(e) => { active.current?.abort(); setPending(false); setRunId(e.target.value); }} /></FormRow>
    <div className="flex flex-wrap gap-2">
      <Button type="button" variant="outline" disabled={pending} onClick={() => void run()}>Find dedicated funding</Button>
      <Button type="button" variant="outline" disabled={pending} onClick={() => void loadHistory()}>Load retained proposals</Button>
    </div>
    {error ? <StatusBanner role="alert" tone="danger" title="Dedicated funding proposal unavailable" detail={error} /> : null}
    {history ? <DenseDataTable
      ariaLabel="Retained funding proposals" caption="Retained proposals, newest first" emptyText="No retained proposals."
      rows={history} getRowId={(row) => row.runId}
      columns={[
        { id: "run", label: "Run", className: "break-all font-mono", render: (row) => row.runId },
        { id: "generated", label: "Generated", render: (row) => formatTimestamp(row.generatedAt) },
        { id: "profile", label: "Liabilities", render: (row) => `${row.liabilityProfileId} ${row.liabilityProfileVersion} · ${row.currency}` },
        { id: "status", label: "Status", render: (row) => row.status },
        { id: "newMoney", label: "New money", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.newMoney) },
        { id: "open", label: "", render: (row) => <Button type="button" variant="outline" disabled={pending} onClick={() => void reopen(row.runId)}>Open</Button> }
      ]}
    /> : null}
    {result && status ? <section aria-label="Dedicated funding proposal result" className="space-y-3">
      <StatusBanner tone={status.tone} title={status.title} detail={`Run ${result.runId} · ${result.methodologyVersion} · ${result.currency} · start ${result.analysisStart}`} />
      <p className="break-all text-xs text-muted-foreground">Liabilities {result.liabilityProfileId} {result.liabilityProfileVersion} · holdings {result.holdingsBatchId ?? "not counted"} · opening cash {bondDecimalText(result.openingCash)} · reserve {bondDecimalText(result.minimumReserve)}{result.solver ? ` · solver ${result.solver.name} ${result.solver.runtimeVersion} (${result.solver.status})` : ""}</p>
      <p className="text-sm">Current position: {result.currentFirstShortfallDate ? `first shortfall on ${result.currentFirstShortfallDate}, largest ${bondDecimalText(result.currentLargestShortfall)} ${result.currency}` : "no shortfall"}{result.newMoney !== null ? ` · minimum new money ${bondDecimalText(result.newMoney)} · purchase cost ${bondDecimalText(result.totalPurchaseCost)}` : ""}</p>
      {result.issues.length ? <StatusBanner tone="warning" title="Coverage gaps" detail={<ul>{result.issues.map((issue, index) => <li key={index}>{issue}</li>)}</ul>} /> : null}
      {result.diagnostics.length ? <ul className="list-disc pl-5 text-xs">{result.diagnostics.map((item, index) => <li key={index}>{item}</li>)}</ul> : null}
      {result.purchases.length ? <DenseDataTable
        ariaLabel="Proposed purchases" caption="Proposed purchases · analytical only, not orders" emptyText="No purchases."
        rows={result.purchases} getRowId={(row) => row.securityId}
        columns={[
          { id: "security", label: "Security", className: "break-all font-mono", render: (row) => row.securityId },
          { id: "issuer", label: "Issuer", render: (row) => row.issuer ?? "Unknown" },
          { id: "face", label: "Face", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.face) },
          { id: "cost", label: "Cost", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.cost) },
          { id: "share", label: "Share of cost", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.costShare) }
        ]}
      /> : null}
      <DenseDataTable
        ariaLabel="Candidate eligibility" caption="Candidate eligibility" emptyText="No candidates were offered."
        rows={result.candidates} getRowId={(row) => row.securityId}
        columns={[
          { id: "security", label: "Security", className: "break-all font-mono", render: (row) => row.securityId },
          { id: "issuer", label: "Issuer", render: (row) => row.issuer ?? "Unknown" },
          { id: "final", label: "Final payment", render: (row) => row.finalPaymentDate ?? "None" },
          { id: "cost", label: "Cost per 100", align: "right", className: "font-mono", render: (row) => bondDecimalText(row.costPer100) },
          { id: "price", label: "Price source", render: (row) => row.priceSource },
          { id: "eligible", label: "Eligible", render: (row) => (row.eligible ? "Yes" : `No: ${row.exclusionReason}`) }
        ]}
      />
      <LedgerTable label="Current funding ledger" rows={result.currentLedger} currency={result.currency} />
      {result.proposedLedger.length ? <LedgerTable label="Funding ledger with the proposal" rows={result.proposedLedger} currency={result.currency} /> : null}
      <details><summary className="cursor-pointer text-sm">Assumptions and limitations</summary><ul className="list-disc space-y-1 pl-5 pt-2 text-xs">{[...result.assumptions, ...result.limitations].map((item, index) => <li key={index}>{item}</li>)}</ul></details>
    </section> : null}
  </div></details>;
}
