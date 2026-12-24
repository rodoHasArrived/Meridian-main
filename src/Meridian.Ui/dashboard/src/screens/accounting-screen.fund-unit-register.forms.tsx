import { useId, useState, type ReactNode } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { TextArea } from "@/components/ui/text-area";
import { getEntityOperation } from "@/lib/api/entity-operations.api";
import { parseDecimalInput, type FundUnitDistributionResult } from "@/lib/api/fund-capital.api";
import {
  ORDER_HEADER, VALUATION_HEADER, dealingToCsv, parseOrdersCsv, parseValuationCsv, unitRegisterPath, valuationToCsv,
  type UnitDealingStrike, type UnitLedgerValuation, type UnitRegisterActivity, type UnitRegisterDealingInput, type UnitRegisterDistributionInput,
  type UnitRegisterStatementPreview, type UnitRegisterView
} from "@/lib/api/fund-unit-register.api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { formatTaxDecimal as formatDecimalText } from "@/lib/ledger-tax-results-format";
import { MutationFeedback, OperationError, operationFailure, useEntityMutation } from "./accounting-screen.entity-operations.shared";
import { DistributionResult, StatementResult } from "./accounting-screen.investor-unit-statement";

export interface RegisterFormProps {
  view: UnitRegisterView;
  onChanged: () => void;
}

export function show(value: string | null | undefined, unit = ""): string {
  return value === null || value === undefined ? VALUE_STATE_LABELS.unavailable : `${formatDecimalText(value)}${unit ? ` ${unit}` : ""}`;
}

export function Field({ label, value, onChange, type = "text", hint }: {
  label: string; value: string; onChange: (value: string) => void; type?: string; hint?: string;
}) {
  const id = useId();
  return <FormRow label={label} labelFor={id} hint={hint}>
    <Input id={id} type={type} value={value} autoComplete="off" onChange={event => onChange(event.currentTarget.value)} />
  </FormRow>;
}

function CsvField({ label, header, value, onChange }: { label: string; header: readonly string[]; value: string; onChange: (value: string) => void }) {
  const id = useId();
  return <FormRow label={label} labelFor={id}>
    <TextArea id={id} className="font-mono text-xs" placeholder={header.join(",")} value={value} onChange={event => onChange(event.currentTarget.value)} />
  </FormRow>;
}

/** Reads typed input, keeping a parsing mistake on the form instead of sending it. */
function useParsed<T>(parse: () => T) {
  const [error, setError] = useState<string | null>(null);
  return {
    error, clear: () => setError(null),
    read: (): T | null => {
      try { setError(null); return parse(); } catch (failure) { setError(failure instanceof Error ? failure.message : "Check the values entered."); return null; }
    }
  };
}

function PreviewThenRetain({ busy, ready, retainable, previewLabel, retainLabel, rationale, onRationale, onPreview, onRetain, children }: {
  busy: boolean; ready: boolean; retainable: boolean; previewLabel: string; retainLabel: string; rationale: string;
  onRationale: (value: string) => void; onPreview: () => void; onRetain: () => void; children?: ReactNode;
}) {
  return <>
    <Button type="button" variant="outline" disabled={!ready || busy} onClick={onPreview}>{previewLabel}</Button>
    {children}
    {retainable ? <div className="space-y-2">
      <Field label={`Rationale to ${retainLabel.toLowerCase()}`} value={rationale} onChange={onRationale} />
      <Button type="button" disabled={busy || !rationale.trim()} onClick={onRetain}>{retainLabel}</Button>
    </div> : null}
  </>;
}

export function DealingForm({ view, onChanged, correcting }: RegisterFormProps & { correcting: UnitRegisterActivity | null }) {
  const original = correcting?.dealing?.input ?? null;
  const [dealingDate, setDealingDate] = useState(original?.dealingDate ?? "");
  const [valuationDate, setValuationDate] = useState(original?.valuationDate ?? "");
  const [valuation, setValuation] = useState(() => original ? dealingToCsv(original).valuation : `${VALUATION_HEADER.join(",")}\n`);
  const [orders, setOrders] = useState(() => original ? dealingToCsv(original).orders : `${ORDER_HEADER.join(",")}\n`);
  const [source, setSource] = useState("");
  const [rationale, setRationale] = useState("");
  const [priced, setPriced] = useState<{ input: UnitRegisterDealingInput; strike: UnitDealingStrike } | null>(null);
  const [fromLedger, setFromLedger] = useState<{ busy: boolean; note: string | null; error: string | null }>({ busy: false, note: null, error: null });
  const mutation = useEntityMutation();
  const parsed = useParsed<UnitRegisterDealingInput>(() => ({
    dealingDate, valuationDate: valuationDate || dealingDate, valuation: parseValuationCsv(valuation), orders: parseOrdersCsv(orders),
    sourceReference: source.trim(), correctsActivityId: correcting?.activityId ?? null
  }));
  // The figures shown must be the ones retained, so any edit drops the price.
  const edit = (set: (value: string) => void) => (value: string) => { set(value); setPriced(null); parsed.clear(); };
  const ids = { shareClassId: view.shareClassId };

  const price = async () => {
    const input = parsed.read();
    if (!input) return;
    const strike = await mutation.run<UnitDealingStrike>(unitRegisterPath("LedgerPrivateCapitalUnitRegisterDealingPreview", view.scope.ledgerBookId, ids), input, "Priced. Nothing has been proposed.");
    if (strike) setPriced({ input, strike });
  };
  const propose = async () => {
    if (!priced) return;
    const command = { expectedRevision: view.revision, dealing: priced.input, rationale: rationale.trim() };
    if (await mutation.run(unitRegisterPath("LedgerPrivateCapitalUnitRegisterDealings", view.scope.ledgerBookId, ids),
      { commandId: mutation.identity(command), ...command }, "Dealing proposed.")) onChanged();
  };
  const strike = priced?.strike;
  const valueOn = valuationDate || dealingDate || correcting?.dealing?.input.valuationDate || "";
  // Reads the class valuation from posted journals; the operator still prices, proposes and approves it.
  const fillFromLedger = async () => {
    setFromLedger({ busy: true, note: null, error: null });
    try {
      const read = await getEntityOperation<UnitLedgerValuation>(unitRegisterPath("LedgerPrivateCapitalUnitRegisterLedgerValuation",
        view.scope.ledgerBookId, ids, { valuationDate: valueOn }));
      if (read.basis === "Unavailable") { setFromLedger({ busy: false, note: null, error: read.reason ?? "The ledger cannot value this class for that date." }); return; }
      edit(setValuation)(valuationToCsv(read.lines));
      if (!source.trim()) setSource(`Ledger valuation ${read.valuationDate}`);
      setFromLedger({ busy: false, error: null, note: read.basis === "ClassAllocation"
        ? `Class share of the book: ${show(read.classNetAssets, view.scope.currency)} of ${show(read.bookNetAssets, view.scope.currency)}, allocated by net assets after the classes' prior dealing.`
        : `Ledger net assets before dealing: ${show(read.classNetAssets, view.scope.currency)}.` });
    } catch (failure) {
      setFromLedger({ busy: false, note: null, error: operationFailure(failure, "The ledger valuation could not be read.") });
    }
  };

  return <fieldset className="space-y-3" disabled={mutation.busy}>
    {correcting ? <p className="text-sm">Correcting the dealing of {correcting.effectiveDate}. The original stays on record; later activity is not repriced.</p> : null}
    <FormGrid columns={3}>
      {correcting ? null : <Field label="Dealing date" type="date" value={dealingDate} onChange={edit(setDealingDate)} />}
      <Field label="Valuation date" type="date" value={valuationDate} onChange={edit(setValuationDate)} hint="Leave empty to use the dealing date" />
      <Field label="Dealing source" value={source} onChange={edit(setSource)} />
    </FormGrid>
    <CsvField label="Class valuation (CSV; leave an amount empty when it is unavailable)" header={VALUATION_HEADER} value={valuation} onChange={edit(setValuation)} />
    <Button type="button" variant="outline" disabled={!valueOn || fromLedger.busy} onClick={() => void fillFromLedger()}>Fill valuation from the ledger</Button>
    {fromLedger.note ? <p className="text-sm text-muted-foreground" role="status">{fromLedger.note}</p> : null}
    <OperationError error={fromLedger.error} />
    <CsvField label="Orders (CSV; cash for a subscription, units for a redemption)" header={ORDER_HEADER} value={orders} onChange={edit(setOrders)} />
    <OperationError error={parsed.error} />
    <PreviewThenRetain busy={mutation.busy} ready={!!dealingDate && !!source.trim()} previewLabel="Price dealing" retainLabel="Propose dealing"
      retainable={strike?.status === "Struck" && strike.orders.every(order => order.outcome !== "Rejected")}
      rationale={rationale} onRationale={setRationale} onPreview={() => void price()} onRetain={() => void propose()}>
      {strike ? <StrikeResult strike={strike} currency={view.scope.currency} /> : null}
    </PreviewThenRetain>
    <MutationFeedback state={mutation} />
  </fieldset>;
}

export function StrikeResult({ strike, currency }: { strike: UnitDealingStrike; currency: string }) {
  return <section className="space-y-2" aria-label="Dealing price">
    <StatusBanner tone={strike.status === "Struck" ? "success" : "warning"}
      title={strike.status === "Struck" ? `${show(strike.navPerUnit)} ${currency} per unit` : "No price: the valuation is incomplete or cannot price a unit"}
      detail={`Net assets before ${show(strike.netAssetsBefore, currency)} · after ${show(strike.netAssetsAfter, currency)} · rounding left with the class ${show(strike.roundingResidual, currency)}`} />
    {strike.diagnostics.length ? <ul className="list-disc space-y-1 pl-5 text-sm">{strike.diagnostics.map(item => <li key={item.code}>{item.message}</li>)}</ul> : null}
    <TableWorkbench workbenchId="fund-unit-dealing-orders" sourceKey={strike.inputDigest} rows={strike.orders} getRowId={row => row.orderId}
      getSearchText={row => `${row.orderId} ${row.investorId} ${row.outcome}`} ariaLabel="Priced orders" emptyText="No orders; this records a valuation only." completePopulation
      sourceDescription="Each order at the dealing price. Redemption proceeds are payable, not paid."
      columns={[
        { id: "order", label: "Order", rowHeader: true, exportValue: row => row.orderId, render: row => row.orderId },
        { id: "investor", label: "Investor", exportValue: row => row.investorId, render: row => row.investorId },
        { id: "outcome", label: "Outcome", exportValue: row => row.outcome, render: row => row.outcome === "PendingCash" ? "Pending cash" : row.outcome === "NotPriced" ? "Not priced" : row.outcome },
        { id: "cash", label: "Cash", exportType: "decimal", exportValue: row => row.cashAmount, render: row => show(row.cashAmount, currency) },
        { id: "units", label: "Units", exportType: "decimal", exportValue: row => row.kind === "Redemption" ? row.unitsCancelled : row.unitsIssued,
          render: row => row.kind === "Redemption" ? `−${show(row.unitsCancelled)}` : show(row.unitsIssued) },
        { id: "reason", label: "Detail", exportValue: row => row.reason, render: row => row.reason }
      ]} />
  </section>;
}

export function DistributionForm({ view, onChanged, correcting }: RegisterFormProps & { correcting: UnitRegisterActivity | null }) {
  const original = correcting?.distribution?.input ?? null;
  const [distributionId, setDistributionId] = useState(original?.distributionId ?? "");
  const [recordDate, setRecordDate] = useState(original?.recordDate ?? "");
  const [paymentDate, setPaymentDate] = useState(original?.paymentDate ?? "");
  const [amount, setAmount] = useState(String(original?.declaredAmount ?? ""));
  const [netAssets, setNetAssets] = useState(String(original?.netAssetsAtRecordDate ?? ""));
  const [source, setSource] = useState("");
  const [rationale, setRationale] = useState("");
  const [allocated, setAllocated] = useState<{ input: UnitRegisterDistributionInput; result: FundUnitDistributionResult } | null>(null);
  const mutation = useEntityMutation();
  const parsed = useParsed<UnitRegisterDistributionInput>(() => ({
    distributionId: distributionId.trim(), recordDate, paymentDate, declaredAmount: parseDecimalInput(amount, "Declared amount"),
    netAssetsAtRecordDate: netAssets.trim() ? parseDecimalInput(netAssets, "Net assets at record date") : null,
    sourceReference: source.trim(), correctsActivityId: correcting?.activityId ?? null
  }));
  const edit = (set: (value: string) => void) => (value: string) => { set(value); setAllocated(null); parsed.clear(); };
  const ids = { shareClassId: view.shareClassId };
  const allocate = async () => {
    const input = parsed.read();
    if (!input) return;
    const result = await mutation.run<FundUnitDistributionResult>(unitRegisterPath("LedgerPrivateCapitalUnitRegisterDistributionPreview", view.scope.ledgerBookId, ids), input, "Allocated. Nothing has been proposed.");
    if (result) setAllocated({ input, result });
  };
  const propose = async () => {
    if (!allocated) return;
    const command = { expectedRevision: view.revision, distribution: allocated.input, rationale: rationale.trim() };
    if (await mutation.run(unitRegisterPath("LedgerPrivateCapitalUnitRegisterDistributions", view.scope.ledgerBookId, ids),
      { commandId: mutation.identity(command), ...command }, "Distribution proposed.")) onChanged();
  };
  return <fieldset className="space-y-3" disabled={mutation.busy}>
    {correcting ? <p className="text-sm">Correcting distribution {original?.distributionId} of {correcting.effectiveDate}.</p> : null}
    <FormGrid columns={3}>
      {correcting ? null : <>
        <Field label="Distribution identifier" value={distributionId} onChange={edit(setDistributionId)} />
        <Field label="Holders of record on" type="date" value={recordDate} onChange={edit(setRecordDate)} />
      </>}
      <Field label="Payable on" type="date" value={paymentDate} onChange={edit(setPaymentDate)} />
      <Field label="Amount declared" value={amount} onChange={edit(setAmount)} />
      <Field label="Class net assets before it (optional)" value={netAssets} onChange={edit(setNetAssets)} />
      <Field label="Distribution source" value={source} onChange={edit(setSource)} />
    </FormGrid>
    <OperationError error={parsed.error} />
    <PreviewThenRetain busy={mutation.busy} ready={!!distributionId.trim() && !!recordDate && !!paymentDate && !!amount.trim() && !!source.trim()}
      previewLabel="Allocate to holders" retainLabel="Propose distribution" retainable={allocated?.result.status === "Allocated"}
      rationale={rationale} onRationale={setRationale} onPreview={() => void allocate()} onRetain={() => void propose()}>
      {allocated ? <DistributionResult allocation={allocated.result} /> : null}
    </PreviewThenRetain>
    <MutationFeedback state={mutation} />
  </fieldset>;
}

const NAV_SOURCES: Record<string, string> = {
  Unavailable: "unavailable", Supplied: "entered here", RetainedDealing: "retained dealing", RetainedDistribution: "retained distribution"
};

export function StatementForm({ view, onChanged }: RegisterFormProps) {
  const [periodStart, setPeriodStart] = useState("");
  const [periodEnd, setPeriodEnd] = useState("");
  const [opening, setOpening] = useState("");
  const [closing, setClosing] = useState("");
  const [rationale, setRationale] = useState("");
  const [built, setBuilt] = useState<{ input: unknown; preview: UnitRegisterStatementPreview } | null>(null);
  const mutation = useEntityMutation();
  const parsed = useParsed(() => ({
    periodStart, periodEnd,
    openingNavPerUnit: opening.trim() ? parseDecimalInput(opening, "Opening price") : null,
    closingNavPerUnit: closing.trim() ? parseDecimalInput(closing, "Closing price") : null
  }));
  const edit = (set: (value: string) => void) => (value: string) => { set(value); setBuilt(null); parsed.clear(); };
  const ids = { shareClassId: view.shareClassId };
  const build = async () => {
    const input = parsed.read();
    if (!input) return;
    const preview = await mutation.run<UnitRegisterStatementPreview>(unitRegisterPath("LedgerPrivateCapitalUnitRegisterStatementPreview", view.scope.ledgerBookId, ids), input, "Built. Nothing has been retained.");
    if (preview) setBuilt({ input, preview });
  };
  const retain = async () => {
    if (!built) return;
    const command = { expectedRevision: view.revision, statement: built.input, rationale: rationale.trim() };
    if (await mutation.run(unitRegisterPath("LedgerPrivateCapitalUnitRegisterStatements", view.scope.ledgerBookId, ids),
      { commandId: mutation.identity(command), ...command }, "Statement retained.")) onChanged();
  };
  const preview = built?.preview;
  return <fieldset className="space-y-3" disabled={mutation.busy}>
    <p className="text-sm text-muted-foreground">An empty price is taken from a dealing or distribution retained on that date.</p>
    <FormGrid columns={2}>
      <Field label="Statement opens at the close of" type="date" value={periodStart} onChange={edit(setPeriodStart)} />
      <Field label="Statement closes at the close of" type="date" value={periodEnd} onChange={edit(setPeriodEnd)} />
      <Field label="Opening price per unit (optional)" value={opening} onChange={edit(setOpening)} />
      <Field label="Closing price per unit (optional)" value={closing} onChange={edit(setClosing)} />
    </FormGrid>
    <OperationError error={parsed.error} />
    <PreviewThenRetain busy={mutation.busy} ready={!!periodStart && !!periodEnd} previewLabel="Build statement" retainLabel="Retain statement"
      retainable={preview?.retentionBlockers.length === 0} rationale={rationale} onRationale={setRationale} onPreview={() => void build()} onRetain={() => void retain()}>
      {preview ? <>
        <p className="text-sm">Opening price: {NAV_SOURCES[preview.openingNavSource] ?? preview.openingNavSource}. Closing price: {NAV_SOURCES[preview.closingNavSource] ?? preview.closingNavSource}.</p>
        {preview.retentionBlockers.length ? <StatusBanner tone="warning" title="This statement cannot be retained yet" detail={<ul className="list-disc pl-5">{preview.retentionBlockers.map(item => <li key={item}>{item}</li>)}</ul>} /> : null}
        <StatementResult statement={preview.statement} />
      </> : null}
    </PreviewThenRetain>
    <MutationFeedback state={mutation} />
  </fieldset>;
}
