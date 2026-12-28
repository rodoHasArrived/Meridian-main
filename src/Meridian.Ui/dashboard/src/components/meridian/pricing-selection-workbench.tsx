import { useEffect, useId, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import {
  evaluatePriceSelection, getLatestSourcePrices, recordSourcePrice, replayPriceSelection,
  type PriceSelection, type PricingSourceEntry, type RecordSourcePriceRequest, type SourcePriceObservation,
  type SourcePriceQuotation, type SourcePriceUnit
} from "@/lib/api/pricing-hierarchy.api";
import { describeApiError, isApiError } from "@/lib/api-errors";
import { VALUE_STATE_LABELS } from "@/lib/format";

interface Props {
  securityId: string;
  accountId: string;
  /** Sources in the loaded current hierarchy version, used only to say which observations it consults. */
  hierarchyEntries: readonly PricingSourceEntry[];
  canModify: boolean;
  onDirtyChange?: (dirty: boolean) => void;
}

const decimalPattern = /^(?:0|[1-9]\d*)(?:\.\d+)?$/;
const receiptPattern = /^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/i;

/** Datetime-local inputs carry no zone; this workflow states every cutoff in UTC. */
function utc(value: string): string | null {
  if (!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2})?$/.test(value)) return null;
  const parsed = new Date(`${value}Z`);
  return Number.isNaN(parsed.valueOf()) ? null : parsed.toISOString();
}

function unitLabel(unit: SourcePriceUnit): string {
  return unit === "CurrencyPerUnit" ? "Currency per unit" : unit === "PercentOfPar" ? "Percent of par" : "Unspecified unit";
}

function priceUnitLabel(row: { unit: SourcePriceUnit; quoteCurrency?: string }): string {
  return row.quoteCurrency ? `${unitLabel(row.unit)} · ${row.quoteCurrency}` : unitLabel(row.unit);
}

function quotationLabel(quotation?: SourcePriceQuotation): string {
  return quotation
    ? `${quotation.status} · ${quotation.basis} · ${quotation.convention === "Per100Face" ? "per 100 face" : "per unit"} · settles ${quotation.settlementDate} (${quotation.settlementBasis})`
    : "No quotation evidence declared";
}

function failureText(failure: unknown, fallback: string): string {
  const details = describeApiError(failure, fallback);
  return [details.summary, ...details.details].join(" ");
}

/**
 * Explains a missing selection. The pricing routes are mapped only when a real pricing store is
 * configured, so a bodiless 404 means the host has no pricing service, not that no price qualified.
 */
function missingSelectionText(failure: unknown, fallback: string): string | null {
  if (!isApiError(failure) || failure.status !== 404) return null;
  return failure.responseBody
    ? failure.detail ?? fallback
    : "Price selection is unavailable on this host: no Security Master pricing store is configured.";
}

/**
 * Completes close-price source maintenance: retain dated source observations, see each source's latest
 * observation against the hierarchy, and evaluate or replay the selection the close-price input will use.
 * Evaluation is always an explicit action because the server retains a receipt for every evaluation.
 */
export function PricingSelectionWorkbench({ securityId, accountId, hierarchyEntries, canModify, onDirtyChange }: Props) {
  const id = useId();
  const [sourceId, setSourceId] = useState("");
  const [price, setPrice] = useState("");
  const [unit, setUnit] = useState<"CurrencyPerUnit" | "PercentOfPar">("CurrencyPerUnit");
  const [quoteCurrency, setQuoteCurrency] = useState("");
  const [observedAt, setObservedAt] = useState("");
  const [declareQuote, setDeclareQuote] = useState(false);
  const [quoteBasis, setQuoteBasis] = useState<SourcePriceQuotation["basis"]>("Clean");
  const [quoteStatus, setQuoteStatus] = useState<SourcePriceQuotation["status"]>("Mid");
  const [settlementDate, setSettlementDate] = useState("");
  const [settlementBasis, setSettlementBasis] = useState("");
  const [recordUncertain, setRecordUncertain] = useState(false);
  const pendingRecord = useRef<RecordSourcePriceRequest | null>(null);

  const [latest, setLatest] = useState<SourcePriceObservation[] | null>(null);
  const [cutoff, setCutoff] = useState("");
  const [knownAt, setKnownAt] = useState("");
  const [selection, setSelection] = useState<{ result: PriceSelection; replayed: boolean } | null>(null);
  const [receiptId, setReceiptId] = useState("");

  const [busy, setBusy] = useState<"record" | "latest" | "evaluate" | "replay" | null>(null);
  const [error, setError] = useState<{ area: "record" | "latest" | "selection"; text: string } | null>(null);
  const [notice, setNotice] = useState("");
  const controller = useRef<AbortController | null>(null);
  useEffect(() => () => { controller.current?.abort(); }, []);

  const recordDirty = Boolean(sourceId || price || quoteCurrency || observedAt) || recordUncertain;
  useEffect(() => { onDirtyChange?.(recordDirty); }, [recordDirty, onDirtyChange]);

  const observed = utc(observedAt);
  const quotation: SourcePriceQuotation | undefined = declareQuote
    ? { basis: quoteBasis, convention: unit === "PercentOfPar" ? "Per100Face" : "CurrencyPerUnit", status: quoteStatus, settlementDate, settlementBasis: settlementBasis.trim() }
    : undefined;
  const recordValidation = !canModify ? "Read only · recording source prices requires Modify Security Master permission."
    : !sourceId.trim() ? "Enter the source ID exactly as the hierarchy names it."
      : !decimalPattern.test(price.trim()) ? "Enter the price as a nonnegative decimal, for example 101.25."
        : quoteCurrency.trim() && !/^[A-Za-z]{3}$/.test(quoteCurrency.trim()) ? "Enter the quote currency as three letters, for example GBP, or GBX for pence, or leave it empty."
        : !observed ? "Enter the observation time in UTC."
          : Date.parse(observed) > Date.now() ? "An observation cannot be dated in the future."
            : declareQuote && !/^\d{4}-\d{2}-\d{2}$/.test(settlementDate) ? "Quotation evidence needs a settlement date."
              : declareQuote && !settlementBasis.trim() ? "Quotation evidence needs a settlement basis, for example T+1."
                : null;

  function begin(kind: NonNullable<typeof busy>, keepNotice = false) {
    controller.current?.abort();
    const active = new AbortController(); controller.current = active;
    setBusy(kind); setError(null);
    if (!keepNotice) setNotice("");
    return active;
  }
  function finish(active: AbortController) { if (!active.signal.aborted) { setBusy(null); controller.current = null; } }

  async function loadLatest(keepNotice = false) {
    const active = begin("latest", keepNotice);
    try {
      const rows = await getLatestSourcePrices(securityId, { signal: active.signal });
      if (!active.signal.aborted) setLatest(rows);
    } catch (failure) {
      if (active.signal.aborted) return;
      setLatest(null);
      setError({ area: "latest", text: missingSelectionText(failure, "") ?? failureText(failure, "Latest source observations are unavailable.") });
    } finally { finish(active); }
  }

  async function record() {
    if (busy || (!recordUncertain && recordValidation)) return;
    const request = recordUncertain ? pendingRecord.current : {
      securityId, sourceId: sourceId.trim(), price: price.trim(), priceAsOf: observed!, unit, ...(quotation ? { quotation } : {}),
      ...(quoteCurrency.trim() ? { quoteCurrency: quoteCurrency.trim() } : {})
    };
    if (!request) return;
    pendingRecord.current = request;
    const active = begin("record");
    let retained = false;
    try {
      await recordSourcePrice(request, { signal: active.signal });
      if (active.signal.aborted) return;
      pendingRecord.current = null; setRecordUncertain(false);
      setSourceId(""); setPrice(""); setQuoteCurrency(""); setObservedAt(""); setDeclareQuote(false); setSettlementDate(""); setSettlementBasis("");
      setNotice(`Retained ${request.sourceId} at ${request.price} (${priceUnitLabel(request)}) observed ${request.priceAsOf}. Evaluate the selection to see whether the hierarchy uses it.`);
      retained = true;
    } catch (failure) {
      if (active.signal.aborted) return;
      const conflict = isApiError(failure) && failure.status === 409;
      setError({ area: "record", text: conflict
        ? "A different observation is already retained for this source at this exact time. Retained observations are never replaced; record the correction at a new observation time."
        : failureText(failure, "The source observation could not be retained.") });
      // The server accepts an identical retry of the same source, time and value, so only the
      // unchanged request may be resent while the first outcome is unknown.
      if (!isApiError(failure) || failure.status === 0 || failure.status >= 500) setRecordUncertain(true);
      else { setRecordUncertain(false); pendingRecord.current = null; } // A definitive refusal settles an unknown outcome; unlock editing.
    } finally { finish(active); }
    if (retained) await loadLatest(true);
  }

  const evaluatedCutoff = utc(cutoff);
  const evaluatedKnownAt = knownAt ? utc(knownAt) : null;
  const evaluateValidation = !evaluatedCutoff ? "Enter the pricing cutoff in UTC."
    : knownAt && !evaluatedKnownAt ? "Enter the knowledge cutoff in UTC, or leave it empty to use the time of evaluation."
      : evaluatedKnownAt && Date.parse(evaluatedKnownAt) > Date.now() ? "The knowledge cutoff cannot be in the future."
        : null;

  async function evaluate() {
    if (busy || evaluateValidation) return;
    const active = begin("evaluate");
    setSelection(null);
    try {
      const result = await evaluatePriceSelection(securityId, accountId, { asOf: evaluatedCutoff!, knownAt: evaluatedKnownAt }, { signal: active.signal });
      if (active.signal.aborted) return;
      setSelection({ result, replayed: false });
      setReceiptId(result.selectionReceiptId ?? "");
    } catch (failure) {
      if (active.signal.aborted) return;
      setError({ area: "selection", text: missingSelectionText(failure, "No price could be selected at these cutoffs.") ?? failureText(failure, "The price selection could not be evaluated.") });
    } finally { finish(active); }
  }

  async function replay() {
    if (busy || !receiptPattern.test(receiptId.trim())) return;
    const active = begin("replay");
    setSelection(null);
    try {
      const result = await replayPriceSelection(securityId, accountId, receiptId.trim().toLowerCase(), { signal: active.signal });
      if (!active.signal.aborted) setSelection({ result, replayed: true });
    } catch (failure) {
      if (active.signal.aborted) return;
      setError({ area: "selection", text: missingSelectionText(failure, "No retained selection with this receipt exists in this scope.") ?? failureText(failure, "The retained selection could not be replayed.") });
    } finally { finish(active); }
  }

  const priorities = new Map(hierarchyEntries.map((entry) => [entry.sourceId.trim().toLowerCase(), entry]));
  const latestColumns: DenseDataTableColumn<SourcePriceObservation>[] = [
    { id: "source", label: "Source", render: (row) => row.sourceId },
    { id: "price", label: "Price", render: (row) => <><span className="font-mono">{row.price}</span> · {priceUnitLabel(row)}</> },
    { id: "observed", label: "Observed at (UTC)", render: (row) => <time>{row.priceAsOf}</time> },
    { id: "quotation", label: "Quotation", render: (row) => quotationLabel(row.quotation) },
    { id: "hierarchy", label: "This account's hierarchy", render: (row) => {
      const entry = priorities.get(row.sourceId.trim().toLowerCase());
      return row.unit === "Unspecified" ? "Never selectable · unit unspecified" : entry ? `Priority ${entry.priority} · stale after ${entry.maxDaysStale} day(s)` : "Not consulted by this hierarchy";
    } }
  ];

  return <section aria-label="Source prices and price selection" className="flex min-w-0 flex-col gap-4 border-t border-border pt-4">
    <div>
      <h3 className="text-sm font-semibold">Source prices and selection preview</h3>
      <p className="text-xs text-muted-foreground">Record dated source observations, see which ones this account&apos;s hierarchy consults, and preview the price a close-price input prepared at the same cutoffs would select. Recorded observations are retained and cannot be replaced.</p>
    </div>
    {notice ? <p role="status" className="text-sm">{notice}</p> : null}

    <form aria-label="Record a source price observation" className="flex min-w-0 flex-col gap-3" onSubmit={(event) => { event.preventDefault(); void record(); }}>
      <fieldset disabled={!canModify || Boolean(busy) || recordUncertain} className="flex min-w-0 flex-col gap-3">
        <legend className="mb-2 text-sm font-semibold">Record a source price observation</legend>
        <FormGrid columns={2}>
          <FormRow label="Observation source ID" labelFor={`${id}-source`}>
            <Input id={`${id}-source`} list={`${id}-sources`} value={sourceId} onChange={(event) => { setSourceId(event.target.value); setError(null); }} />
          </FormRow>
          <FormRow label="Observed price" labelFor={`${id}-price`}><Input id={`${id}-price`} inputMode="decimal" value={price} onChange={(event) => { setPrice(event.target.value); setError(null); }} /></FormRow>
          <FormRow label="Quote unit" labelFor={`${id}-unit`}>
            <Select id={`${id}-unit`} value={unit} onChange={(event) => setUnit(event.target.value as typeof unit)}>
              <option value="CurrencyPerUnit">Currency per unit</option>
              <option value="PercentOfPar">Percent of par</option>
            </Select>
          </FormRow>
          <FormRow label="Quote currency (optional)" labelFor={`${id}-currency`}><Input id={`${id}-currency`} maxLength={3} placeholder="GBX for pence" value={quoteCurrency} onChange={(event) => { setQuoteCurrency(event.target.value); setError(null); }} /></FormRow>
          <FormRow label="Observed at (UTC)" labelFor={`${id}-observed`}><Input id={`${id}-observed`} type="datetime-local" step="1" value={observedAt} onChange={(event) => { setObservedAt(event.target.value); setError(null); }} /></FormRow>
        </FormGrid>
        <datalist id={`${id}-sources`}>{hierarchyEntries.map((entry) => <option key={entry.sourceId} value={entry.sourceId}>{entry.sourceDisplayName}</option>)}</datalist>
        <label className="flex items-center gap-2 text-sm"><input type="checkbox" checked={declareQuote} onChange={(event) => setDeclareQuote(event.target.checked)} /> Declare quotation evidence (needed to compare bond quotes on the same basis)</label>
        {declareQuote ? <FormGrid columns={2}>
          <FormRow label="Price basis" labelFor={`${id}-basis`}><Select id={`${id}-basis`} value={quoteBasis} onChange={(event) => setQuoteBasis(event.target.value as typeof quoteBasis)}><option value="Clean">Clean</option><option value="Dirty">Dirty</option></Select></FormRow>
          <FormRow label="Quote status" labelFor={`${id}-status`}><Select id={`${id}-status`} value={quoteStatus} onChange={(event) => setQuoteStatus(event.target.value as typeof quoteStatus)}>{["Bid", "Ask", "Mid", "Evaluated", "Trade"].map((value) => <option key={value} value={value}>{value}</option>)}</Select></FormRow>
          <FormRow label="Settlement date" labelFor={`${id}-settles`}><Input id={`${id}-settles`} type="date" value={settlementDate} onChange={(event) => setSettlementDate(event.target.value)} /></FormRow>
          <FormRow label="Settlement basis" labelFor={`${id}-settlement-basis`}><Input id={`${id}-settlement-basis`} value={settlementBasis} onChange={(event) => setSettlementBasis(event.target.value)} /></FormRow>
          <p className="text-xs text-muted-foreground">Convention follows the quote unit: {unit === "PercentOfPar" ? "per 100 face" : "currency per unit"}.</p>
        </FormGrid> : null}
      </fieldset>
      <p id={`${id}-record-reason`} className="text-xs text-muted-foreground">{recordUncertain ? "The write outcome is unknown. Retry only the unchanged observation; an identical retry is accepted without creating a second record." : recordValidation || "Review the source, price, unit and observation time before retaining it."}</p>
      {error?.area === "record" ? <StatusBanner role="alert" tone="danger" title="Source observation not retained" detail={error.text} /> : null}
      <div><Button type="submit" disabled={!canModify || Boolean(busy) || (!recordUncertain && Boolean(recordValidation))} aria-describedby={`${id}-record-reason`}>{busy === "record" ? "Retaining observation…" : recordUncertain ? "Retry unchanged observation" : "Retain source observation"}</Button></div>
    </form>

    <div className="flex min-w-0 flex-col gap-2">
      <div className="flex flex-wrap items-center gap-3">
        <h4 className="text-sm font-semibold">Latest observation per source</h4>
        <Button type="button" size="sm" variant="outline" disabled={Boolean(busy)} onClick={() => void loadLatest()}>{busy === "latest" ? "Loading observations…" : latest ? "Reload latest observations" : "Load latest observations"}</Button>
      </div>
      {error?.area === "latest" ? <StatusBanner role="alert" tone="danger" title="Latest observations unavailable" detail={error.text} /> : null}
      {latest ? latest.length ? <DenseDataTable columns={latestColumns} rows={latest} getRowId={(row) => row.sourceId} ariaLabel="Latest source observations" emptyText="No source observation is retained for this security." /> : <p className="text-xs">No source observation is retained for this security. Record one above before preparing close prices.</p> : <p className="text-xs text-muted-foreground">Observations are shared by every account; each account&apos;s hierarchy decides which sources it consults.</p>}
    </div>

    <form aria-label="Preview price selection" className="flex min-w-0 flex-col gap-3" onSubmit={(event) => { event.preventDefault(); void evaluate(); }}>
      <h4 className="text-sm font-semibold">Preview the selection at explicit cutoffs</h4>
      <FormGrid columns={2}>
        <FormRow label="Pricing cutoff (UTC)" labelFor={`${id}-cutoff`}><Input id={`${id}-cutoff`} type="datetime-local" step="1" value={cutoff} disabled={Boolean(busy)} onChange={(event) => { setCutoff(event.target.value); setError(null); }} /></FormRow>
        <FormRow label="Knowledge cutoff (UTC, optional)" labelFor={`${id}-known`}><Input id={`${id}-known`} type="datetime-local" step="1" value={knownAt} disabled={Boolean(busy)} onChange={(event) => { setKnownAt(event.target.value); setError(null); }} /></FormRow>
      </FormGrid>
      <p id={`${id}-evaluate-reason`} className="text-xs text-muted-foreground">{evaluateValidation ?? "Uses the hierarchy version in force at the cutoff and observations recorded by the knowledge cutoff. Each evaluation retains a receipt you can replay."}</p>
      <div><Button type="submit" variant="outline" disabled={Boolean(busy) || Boolean(evaluateValidation)} aria-describedby={`${id}-evaluate-reason`}>{busy === "evaluate" ? "Evaluating selection…" : "Evaluate and retain selection receipt"}</Button></div>
    </form>

    <form aria-label="Replay a retained price selection" className="flex min-w-0 flex-col gap-3" onSubmit={(event) => { event.preventDefault(); void replay(); }}>
      <FormGrid columns={2}>
        <FormRow label="Selection receipt ID" labelFor={`${id}-receipt`}><Input id={`${id}-receipt`} value={receiptId} disabled={Boolean(busy)} onChange={(event) => { setReceiptId(event.target.value); setError(null); }} /></FormRow>
      </FormGrid>
      <div><Button type="submit" variant="outline" disabled={Boolean(busy) || !receiptPattern.test(receiptId.trim())}>{busy === "replay" ? "Replaying receipt…" : "Replay retained selection"}</Button></div>
    </form>

    {error?.area === "selection" ? <StatusBanner role="alert" tone="warning" title="No price selection" detail={error.text} /> : null}
    {selection ? <SelectionResult selection={selection.result} replayed={selection.replayed} accountId={accountId} /> : null}
  </section>;
}

const comparisonColumns: DenseDataTableColumn<SourcePriceObservation>[] = [
  { id: "source", label: "Other source", render: (row) => row.sourceId },
  { id: "price", label: "Price", render: (row) => <><span className="font-mono">{row.price}</span> · {priceUnitLabel(row)}</> },
  { id: "observed", label: "Observed at (UTC)", render: (row) => <time>{row.priceAsOf}</time> },
  { id: "deviation", label: "Deviation from selected", render: (row) => row.pctDiffFromGoldenCopy === null ? "Not comparable · check the selected price, unit and quotation basis" : `${row.pctDiffFromGoldenCopy}%` }
];

function SelectionResult({ selection, replayed, accountId }: { selection: PriceSelection; replayed: boolean; accountId: string }) {
  return <section aria-label={replayed ? "Replayed price selection" : "Evaluated price selection"} className="flex min-w-0 flex-col gap-2 rounded border border-border p-3 text-sm">
    <p className="font-semibold">{replayed ? "Retained selection replayed exactly as evaluated" : "Selected price"}: <span className="font-mono">{selection.goldenCopyPrice}</span> · {priceUnitLabel(selection)} from {selection.selectedSource}</p>
    <dl className="grid grid-cols-1 gap-x-4 gap-y-1 text-xs sm:grid-cols-2">
      <dt className="text-muted-foreground">Freshness</dt>
      <dd>{selection.isStaleFallback ? `Stale fallback · ${selection.daysStale ?? VALUE_STATE_LABELS.unavailable} day(s) old; no source was within its staleness limit` : `Within the source's staleness limit · ${selection.daysStale ?? VALUE_STATE_LABELS.unavailable} day(s) old`}</dd>
      <dt className="text-muted-foreground">Observed at (UTC)</dt><dd><time>{selection.priceAsOf}</time></dd>
      <dt className="text-muted-foreground">Quotation</dt><dd>{quotationLabel(selection.quotation)}</dd>
      <dt className="text-muted-foreground">Pricing cutoff (UTC)</dt><dd>{selection.evaluatedAsOf ?? VALUE_STATE_LABELS.unavailable}</dd>
      <dt className="text-muted-foreground">Knowledge cutoff (UTC)</dt><dd>{selection.knowledgeAsOf ?? VALUE_STATE_LABELS.unavailable}</dd>
      <dt className="text-muted-foreground">Hierarchy version</dt><dd>{selection.hierarchyAsOf ? `Effective ${selection.hierarchyAsOf}` : VALUE_STATE_LABELS.unavailable}{selection.hierarchySnapshot ? ` · ${selection.hierarchySnapshot.entries.map((entry) => `${entry.priority}. ${entry.sourceId}`).join(", ")}` : ""}</dd>
      <dt className="text-muted-foreground">Account scope</dt><dd className="break-all">{accountId}</dd>
      <dt className="text-muted-foreground">Selection receipt</dt><dd className="break-all font-mono">{selection.selectionReceiptId ?? VALUE_STATE_LABELS.unavailable}</dd>
    </dl>
    {selection.comparisonPrices.length ? <DenseDataTable columns={comparisonColumns} rows={selection.comparisonPrices} getRowId={(row) => row.sourceId} ariaLabel="Other sources compared with the selected price" emptyText="No other source had an eligible observation." /> : <p className="text-xs">No other source had an eligible observation at this cutoff, so there is nothing to compare.</p>}
    <p className="text-xs text-muted-foreground">This preview does not prepare or approve a close price. Prepare a close-price input at the same cutoffs to retain it for review.</p>
  </section>;
}
