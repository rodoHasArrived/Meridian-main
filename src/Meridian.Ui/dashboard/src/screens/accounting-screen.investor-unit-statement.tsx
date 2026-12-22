import { useEffect, useId, useRef, useState } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Button } from "@/components/ui/button";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { describeApiError } from "@/lib/api-errors";
import { VALUE_STATE_LABELS, formatNumber, formatRatioAsPercent } from "@/lib/format";
import { formatTaxDecimal as formatDecimalText } from "@/lib/ledger-tax-results-format";
import {
  parseDecimalInput,
  parseUnitMovementsCsv,
  previewFundInvestorUnitStatement,
  previewFundUnitDistribution,
  type DecimalValue,
  type FundInvestorDistributionEntitlement,
  type FundInvestorUnitStatement,
  type FundInvestorUnitStatementLine,
  type FundUnitDistributionResult
} from "@/lib/api/fund-capital.api";

const movementsPlaceholder = "movementId,investorId,dealingDate,kind,navPerUnit,cashAmount,units";

/**
 * Investor unit statement workpaper: paste the dealt unit register, optionally allocate a declared
 * distribution to holders of record, and preview each investor's capital rollforward. Every call
 * is a non-mutating preview; nothing is posted, paid, retained or published from this panel.
 */
export function InvestorUnitStatementPanel() {
  const [open, setOpen] = useState(false);
  const sectionId = useId();
  return <section className="panel-surface space-y-4 p-4" aria-label="Investor unit statement">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h3 className="workspace-section-title">Investor unit statement</h3>
        <p className="text-sm text-muted-foreground">Preview only: allocations and statements are computed from the inputs below and are not posted or retained.</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={sectionId} onClick={() => setOpen(value => !value)}>
        {open ? "Hide statement" : "Build investor statement"}
      </Button>
    </div>
    <div id={sectionId} hidden={!open}>{open ? <InvestorUnitStatementForm /> : null}</div>
  </section>;
}

function optionalDecimal(value: string, label: string): number | null {
  return value.trim() ? parseDecimalInput(value, label) : null;
}

function InvestorUnitStatementForm() {
  const fields = useId();
  const [fundId, setFundId] = useState("");
  const [shareClassId, setShareClassId] = useState("");
  const [currency, setCurrency] = useState("USD");
  const [periodStart, setPeriodStart] = useState("");
  const [periodEnd, setPeriodEnd] = useState("");
  const [openingNav, setOpeningNav] = useState("");
  const [closingNav, setClosingNav] = useState("");
  const [movementsText, setMovementsText] = useState("");
  const [distributionId, setDistributionId] = useState("");
  const [recordDate, setRecordDate] = useState("");
  const [paymentDate, setPaymentDate] = useState("");
  const [declaredAmount, setDeclaredAmount] = useState("");
  const [netAssets, setNetAssets] = useState("");
  const [allocation, setAllocation] = useState<FundUnitDistributionResult | null>(null);
  const [entitlements, setEntitlements] = useState<FundInvestorDistributionEntitlement[]>([]);
  const [statement, setStatement] = useState<FundInvestorUnitStatement | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const active = useRef<AbortController | null>(null);

  useEffect(() => () => active.current?.abort(), []);

  const clearResults = () => { setStatement(null); setError(null); };
  const clearAllocation = () => { setEntitlements([]); setAllocation(null); clearResults(); };
  const run = async (work: (signal: AbortSignal) => Promise<void>, failure: string) => {
    if (active.current) return;
    const controller = new AbortController();
    active.current = controller;
    setBusy(true);
    setError(null);
    try {
      await work(controller.signal);
    } catch (caught) {
      if (!controller.signal.aborted) {
        setError(describeApiError(caught, failure).summary);
      }
    } finally {
      active.current = null;
      if (!controller.signal.aborted) setBusy(false);
    }
  };

  const scopeReady = !!fundId.trim() && !!shareClassId.trim() && !!currency.trim() && !!movementsText.trim();
  const canAllocate = scopeReady && !!distributionId.trim() && !!recordDate && !!paymentDate && !!declaredAmount.trim();
  const canPreview = scopeReady && !!periodStart && !!periodEnd;

  const allocate = () => run(async signal => {
    const result = await previewFundUnitDistribution({
      fundId: fundId.trim(), shareClassId: shareClassId.trim(), distributionId: distributionId.trim(),
      currency: currency.trim(), recordDate, paymentDate,
      declaredAmount: parseDecimalInput(declaredAmount, "Declared amount"),
      netAssetsAtRecordDate: optionalDecimal(netAssets, "Net assets at record date"),
      movements: parseUnitMovementsCsv(movementsText),
      // Declarations already added to this statement would duplicate their payable.
      previouslyDeclaredDistributionIds: [...new Set(entitlements.map(item => item.distributionId))]
    }, signal);
    if (signal.aborted) return;
    setAllocation(result);
    if (result.status === "Allocated") {
      setEntitlements(current => [...current, ...result.lines.filter(line => Number(line.amount) > 0).map(line => ({
        distributionId: result.distributionId, investorId: line.investorId, recordDate: result.recordDate, amount: line.amount
      }))]);
      setStatement(null);
    }
  }, "The distribution could not be allocated.");

  const preview = () => run(async signal => {
    const result = await previewFundInvestorUnitStatement({
      fundId: fundId.trim(), shareClassId: shareClassId.trim(), currency: currency.trim(), periodStart, periodEnd,
      openingNavPerUnit: optionalDecimal(openingNav, "Opening NAV per unit"),
      closingNavPerUnit: optionalDecimal(closingNav, "Closing NAV per unit"),
      movements: parseUnitMovementsCsv(movementsText),
      distributions: entitlements
    }, signal);
    if (!signal.aborted) setStatement(result);
  }, "The investor statement could not be built.");

  return <div className="space-y-4">
    {error ? <StatusBanner tone="danger" role="alert" title="Investor statement requires attention" detail={error} /> : null}
    <fieldset className="space-y-3" disabled={busy}>
      <FormGrid columns={3}>
        <FormRow label="Fund ID" labelFor={fields + "-fund"}>
          <Input id={fields + "-fund"} value={fundId} onChange={event => { setFundId(event.currentTarget.value); clearAllocation(); }} />
        </FormRow>
        <FormRow label="Share class ID" labelFor={fields + "-class"}>
          <Input id={fields + "-class"} value={shareClassId} onChange={event => { setShareClassId(event.currentTarget.value); clearAllocation(); }} />
        </FormRow>
        <FormRow label="Currency" labelFor={fields + "-currency"}>
          <Input id={fields + "-currency"} value={currency} maxLength={3} onChange={event => { setCurrency(event.currentTarget.value.toUpperCase()); clearAllocation(); }} />
        </FormRow>
      </FormGrid>
      <FormRow label="Dealt unit movements (CSV)" labelFor={fields + "-movements"}>
        <textarea id={fields + "-movements"} className="min-h-28 w-full rounded border border-border bg-background p-2 font-mono text-xs"
          placeholder={movementsPlaceholder} value={movementsText}
          onChange={event => { setMovementsText(event.currentTarget.value); clearAllocation(); }} />
      </FormRow>

      <TechnicalDetails label={`Distribution to holders of record (${entitlements.length} entitlements added)`}>
        <div className="space-y-3">
          <FormGrid columns={3}>
            <FormRow label="Distribution ID" labelFor={fields + "-dist"}>
              <Input id={fields + "-dist"} value={distributionId} onChange={event => setDistributionId(event.currentTarget.value)} />
            </FormRow>
            <FormRow label="Record date" labelFor={fields + "-record"}>
              <Input id={fields + "-record"} type="date" value={recordDate} onChange={event => setRecordDate(event.currentTarget.value)} />
            </FormRow>
            <FormRow label="Payment date" labelFor={fields + "-payment"}>
              <Input id={fields + "-payment"} type="date" value={paymentDate} onChange={event => setPaymentDate(event.currentTarget.value)} />
            </FormRow>
            <FormRow label="Declared amount" labelFor={fields + "-declared"}>
              <Input id={fields + "-declared"} inputMode="decimal" value={declaredAmount} onChange={event => setDeclaredAmount(event.currentTarget.value)} />
            </FormRow>
            <FormRow label="Net assets at record date (optional)" labelFor={fields + "-net"}>
              <Input id={fields + "-net"} inputMode="decimal" value={netAssets} onChange={event => setNetAssets(event.currentTarget.value)} />
            </FormRow>
          </FormGrid>
          <Button type="button" variant="outline" disabled={!canAllocate || busy} onClick={() => void allocate()}>Allocate distribution</Button>
          {allocation ? <DistributionResult allocation={allocation} /> : null}
        </div>
      </TechnicalDetails>

      <FormGrid columns={2}>
        <FormRow label="Period start (opening close)" labelFor={fields + "-start"}>
          <Input id={fields + "-start"} type="date" value={periodStart} onChange={event => { setPeriodStart(event.currentTarget.value); clearResults(); }} />
        </FormRow>
        <FormRow label="Period end (closing close)" labelFor={fields + "-end"}>
          <Input id={fields + "-end"} type="date" value={periodEnd} onChange={event => { setPeriodEnd(event.currentTarget.value); clearResults(); }} />
        </FormRow>
        <FormRow label="Opening NAV per unit (blank if unavailable)" labelFor={fields + "-open-nav"}>
          <Input id={fields + "-open-nav"} inputMode="decimal" value={openingNav} onChange={event => { setOpeningNav(event.currentTarget.value); clearResults(); }} />
        </FormRow>
        <FormRow label="Closing NAV per unit (blank if unavailable)" labelFor={fields + "-close-nav"}>
          <Input id={fields + "-close-nav"} inputMode="decimal" value={closingNav} onChange={event => { setClosingNav(event.currentTarget.value); clearResults(); }} />
        </FormRow>
      </FormGrid>
      <Button type="button" disabled={!canPreview || busy} onClick={() => void preview()}>{busy ? "Building statement…" : "Preview investor statement"}</Button>
    </fieldset>
    {statement ? <StatementResult statement={statement} /> : null}
  </div>;
}

const UNAVAILABLE = VALUE_STATE_LABELS.unavailable;

function show(value: DecimalValue | null | undefined, currency?: string): string {
  if (value === null || value === undefined) return UNAVAILABLE;
  const text = typeof value === "number"
    ? formatNumber(value, { maximumFractionDigits: 10, fallback: UNAVAILABLE })
    : formatDecimalText(value);
  return currency ? `${text} ${currency}` : text;
}

function percent(value: DecimalValue | null): string {
  return value === null ? UNAVAILABLE : formatRatioAsPercent(Number(value), { minimumFractionDigits: 4, maximumFractionDigits: 4, fallback: UNAVAILABLE });
}

export function DistributionResult({ allocation }: { allocation: FundUnitDistributionResult }) {
  return <section className="space-y-2" aria-label="Distribution allocation">
    <StatusBanner tone={allocation.status === "Allocated" ? "success" : "warning"}
      title={allocation.status === "Allocated" ? "Distribution allocated to holders of record (payable, not paid)" : "Distribution not allocated"}
      detail={`${allocation.distributionId} · record ${allocation.recordDate} · ${show(allocation.distributionPerUnit)} per unit · ${show(allocation.eligibleUnits)} units of record`} />
    {allocation.diagnostics.length ? <ul className="list-disc space-y-1 pl-5 text-sm">{allocation.diagnostics.map(item =>
      <li key={item.code}>{item.message}</li>)}</ul> : null}
    {allocation.lines.length ? <TableWorkbench workbenchId="fund-distribution-entitlements" sourceKey={allocation.inputDigest}
      rows={allocation.lines} getRowId={line => line.investorId} getSearchText={line => line.investorId}
      sourceDescription="Holders of record at the record-date close and their share of the declared distribution; payable, not paid."
      ariaLabel="Distribution entitlements" emptyText="No holders of record." completePopulation
      exportContext={{ distributionId: allocation.distributionId, recordDate: allocation.recordDate, currency: allocation.currency, method: allocation.method }}
      columns={[
        { id: "investor", label: "Investor", rowHeader: true, exportValue: line => line.investorId, render: line => line.investorId },
        { id: "units", label: "Units of record", exportValue: line => String(line.eligibleUnits), exportType: "decimal", render: line => show(line.eligibleUnits) },
        { id: "amount", label: "Entitlement", exportValue: line => String(line.amount), exportType: "decimal", render: line => show(line.amount, allocation.currency) },
        { id: "residual", label: "Rounding minor units", exportValue: line => String(line.residualUnits), render: line => String(line.residualUnits) }
      ]} /> : null}
  </section>;
}

export function StatementResult({ statement }: { statement: FundInvestorUnitStatement }) {
  const complete = statement.status === "Complete";
  return <section className="space-y-3" aria-label="Investor statement result">
    <StatusBanner tone={complete ? "success" : "warning"}
      title={complete ? "Investor statement complete" : "Investor statement blocked: values unavailable"}
      detail={`${statement.fundId} · ${statement.shareClassId} · ${statement.periodStart} to ${statement.periodEnd} · ${statement.currency}`} />
    {statement.diagnostics.length ? <ul className="list-disc space-y-1 pl-5 text-sm">{statement.diagnostics.map(item =>
      <li key={item.code}>{item.message}</li>)}</ul> : null}
    <dl className="grid gap-2 sm:grid-cols-4">{([
      ["Class opening value", statement.classOpeningValue],
      ["Class closing value", statement.classClosingValue],
      ["Investment result", statement.totalInvestmentResult],
      ["Closing rounding residual", statement.closingValuationResidual]
    ] as const).map(([label, amount]) => <div key={label} className="rounded border border-border p-2">
      <dt className="text-sm text-muted-foreground">{label}</dt>
      <dd className="font-mono text-sm tabular-nums">{show(amount, statement.currency)}</dd>
    </div>)}</dl>
    <TableWorkbench workbenchId="fund-investor-unit-statement" sourceKey={statement.inputDigest} rows={statement.lines}
      getRowId={line => line.investorId} getSearchText={line => line.investorId}
      sourceDescription="Each investor's capital rollforward for the period from the dealt unit register, distribution entitlements and NAV per unit."
      ariaLabel="Investor capital rollforward" emptyText="No investor held or dealt units in this period." completePopulation
      exportContext={{ fundId: statement.fundId, shareClassId: statement.shareClassId, currency: statement.currency,
        periodStart: statement.periodStart, periodEnd: statement.periodEnd, method: statement.method, inputDigest: statement.inputDigest }}
      columns={[
        { id: "investor", label: "Investor", rowHeader: true, exportValue: line => line.investorId, render: line => line.investorId },
        ...([
          ["openingValue", "Opening value"],
          ["subscriptions", "Subscriptions"],
          ["redemptions", "Redemptions"],
          ["distributions", "Distributions"],
          ["closingValue", "Closing value"],
          ["investmentResult", "Investment result"],
          ["closingUnits", "Closing units"]
        ] as const).map(([key, label]) => ({
          id: key, label, exportType: "decimal" as const,
          exportValue: (line: FundInvestorUnitStatementLine) => line[key] === null ? "" : String(line[key]),
          render: (line: FundInvestorUnitStatementLine) => show(line[key])
        })),
        { id: "return", label: "Money-weighted return", exportValue: line => line.modifiedDietzReturn === null ? "" : String(line.modifiedDietzReturn),
          exportType: "decimal", render: line => percent(line.modifiedDietzReturn) }
      ]} />
    <TechnicalDetails label="Method and retained evidence">
      <dl className="break-all text-xs">
        <dt>Method</dt><dd className="font-mono">{statement.method}</dd>
        <dt>Input digest</dt><dd className="font-mono">{statement.inputDigest}</dd>
      </dl>
      <p className="text-xs text-muted-foreground">Investment result is closing value − opening value − subscriptions + redemptions + distributions. Returns are Modified Dietz approximations over the period, not the class time-weighted return.</p>
    </TechnicalDetails>
  </section>;
}
