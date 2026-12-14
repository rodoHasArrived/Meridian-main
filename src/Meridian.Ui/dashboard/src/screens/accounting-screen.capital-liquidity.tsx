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
  CAPITAL_ACTIVITY_HEADER,
  DISTRIBUTION_PER_UNIT_HEADER,
  NAV_MARKS_HEADER,
  SETTLED_CASH_HEADER,
  parseCapitalActivityCsv,
  parseDistributionsPerUnitCsv,
  parseNavMarksCsv,
  parseSettledCashCsv,
  previewFundCapitalLiquidityLadder,
  previewFundClassReturn,
  type DecimalValue,
  type FundCapitalLiquidityLadder,
  type FundClassReturnResult,
  type FundCurrencyLiquidityLadder,
  type FundLiquidityLadderRow
} from "@/lib/api/fund-capital.api";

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

function usePreview() {
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  const run = async (work: (signal: AbortSignal) => Promise<void>, failure: string) => {
    if (active.current) return;
    const controller = new AbortController();
    active.current = controller;
    setBusy(true);
    setError(null);
    try {
      await work(controller.signal);
    } catch (caught) {
      if (!controller.signal.aborted) setError(describeApiError(caught, failure).summary);
    } finally {
      active.current = null;
      if (!controller.signal.aborted) setBusy(false);
    }
  };
  return { error, setError, busy, run };
}

/**
 * Capital liquidity ladder and class return workpaper. The ladder lays capital calls, dealt
 * redemptions, declared distributions and unconfirmed subscriptions beside settled cash in each
 * currency, keeping uncalled commitment out of every balance. The class return links NAV per unit
 * marks into the fund-level time-weighted figure. Both are non-mutating previews.
 */
export function CapitalLiquidityPanel() {
  const [open, setOpen] = useState(false);
  const sectionId = useId();
  return <section className="panel-surface space-y-4 p-4" aria-label="Capital liquidity and class return">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h3 className="workspace-section-title">Capital liquidity and class return</h3>
        <p className="text-sm text-muted-foreground">Preview only: no call is issued, no payable is posted and no cash moves.</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={sectionId} onClick={() => setOpen(value => !value)}>
        {open ? "Hide liquidity" : "Plan capital liquidity"}
      </Button>
    </div>
    <div id={sectionId} hidden={!open}>{open ? <div className="space-y-6"><LiquidityLadderForm /><ClassReturnForm /></div> : null}</div>
  </section>;
}

function LiquidityLadderForm() {
  const fields = useId();
  const [fundId, setFundId] = useState("");
  const [asOf, setAsOf] = useState("");
  const [horizonEnd, setHorizonEnd] = useState("");
  const [cashText, setCashText] = useState("");
  const [activityText, setActivityText] = useState("");
  const [ladder, setLadder] = useState<FundCapitalLiquidityLadder | null>(null);
  const { error, busy, run } = usePreview();
  const reset = () => setLadder(null);
  const canPreview = !!fundId.trim() && !!asOf && !!horizonEnd && !!cashText.trim();

  const preview = () => run(async signal => {
    const result = await previewFundCapitalLiquidityLadder({
      fundId: fundId.trim(), asOf, horizonEnd,
      settledCash: parseSettledCashCsv(cashText),
      ...parseCapitalActivityCsv(activityText)
    }, signal);
    if (!signal.aborted) setLadder(result);
  }, "The liquidity ladder could not be built.");

  return <section className="space-y-3" aria-label="Capital liquidity ladder">
    <h4 className="text-sm font-semibold">Capital liquidity ladder</h4>
    {error ? <StatusBanner tone="danger" role="alert" title="Liquidity ladder requires attention" detail={error} /> : null}
    <fieldset className="space-y-3" disabled={busy}>
      <FormGrid columns={3}>
        <FormRow label="Fund ID" labelFor={fields + "-fund"}>
          <Input id={fields + "-fund"} value={fundId} onChange={event => { setFundId(event.currentTarget.value); reset(); }} />
        </FormRow>
        <FormRow label="As of (settled cash close)" labelFor={fields + "-asof"}>
          <Input id={fields + "-asof"} type="date" value={asOf} onChange={event => { setAsOf(event.currentTarget.value); reset(); }} />
        </FormRow>
        <FormRow label="Horizon end" labelFor={fields + "-horizon"}>
          <Input id={fields + "-horizon"} type="date" value={horizonEnd} onChange={event => { setHorizonEnd(event.currentTarget.value); reset(); }} />
        </FormRow>
      </FormGrid>
      <FormRow label="Settled cash by currency (CSV)" labelFor={fields + "-cash"}>
        <textarea id={fields + "-cash"} className="min-h-16 w-full rounded border border-border bg-background p-2 font-mono text-xs"
          placeholder={SETTLED_CASH_HEADER.join(",")} value={cashText} onChange={event => { setCashText(event.currentTarget.value); reset(); }} />
      </FormRow>
      <FormRow label="Capital activity (CSV)" labelFor={fields + "-activity"}>
        <textarea id={fields + "-activity"} className="min-h-28 w-full rounded border border-border bg-background p-2 font-mono text-xs"
          placeholder={CAPITAL_ACTIVITY_HEADER.join(",")} value={activityText} onChange={event => { setActivityText(event.currentTarget.value); reset(); }} />
      </FormRow>
      <p className="text-xs text-muted-foreground">Kinds: commitment, call (reference = commitment), receipt (reference = call, already in settled cash), pending-subscription, redemption-dealt, redemption-requested (amount may be blank), distribution.</p>
      <Button type="button" disabled={!canPreview || busy} onClick={() => void preview()}>{busy ? "Building ladder…" : "Preview liquidity ladder"}</Button>
    </fieldset>
    {ladder ? ladder.currencies.map(currency => <CurrencyLadder key={currency.currency} ladder={ladder} currency={currency} />) : null}
  </section>;
}

const STATUS_TITLE: Record<FundCurrencyLiquidityLadder["status"], string> = {
  Complete: "ladder complete",
  Incomplete: "ladder incomplete: anticipated balance unavailable",
  Blocked: "ladder blocked: settled cash unavailable"
};

function CurrencyLadder({ ladder, currency }: { ladder: FundCapitalLiquidityLadder; currency: FundCurrencyLiquidityLadder }) {
  const ccy = currency.currency;
  const shortfall = currency.gaps.find(gap => gap.measure === "contractual");
  return <section className="space-y-3" aria-label={`${ccy} liquidity ladder`}>
    <StatusBanner tone={currency.status === "Complete" && !shortfall ? "success" : "warning"}
      title={`${ccy} ${STATUS_TITLE[currency.status]}${shortfall ? ` · contractual shortfall of ${show(shortfall.shortfall, ccy)} from ${shortfall.firstShortfallDate}` : ""}`}
      detail={`${ladder.fundId} · as of ${ladder.asOf} · horizon ${ladder.horizonEnd} · settled ${show(currency.settledCash, ccy)}`} />
    {currency.diagnostics.length ? <ul className="list-disc space-y-1 pl-5 text-sm">{currency.diagnostics.map((item, index) =>
      <li key={`${item.code}-${index}`}>{item.message}</li>)}</ul> : null}
    <dl className="grid gap-2 sm:grid-cols-5">{([
      ["Commitment", currency.totalCommitment],
      ["Called", currency.called],
      ["Funded", currency.funded],
      ["Called, unpaid", currency.calledUnpaid],
      ["Uncalled (contingent, not cash)", currency.uncalled]
    ] as const).map(([label, amount]) => <div key={label} className="rounded border border-border p-2">
      <dt className="text-sm text-muted-foreground">{label}</dt>
      <dd className="font-mono text-sm tabular-nums">{show(amount, ccy)}</dd>
    </div>)}</dl>
    <TableWorkbench workbenchId={`fund-liquidity-ladder-${ccy}`} sourceKey={`${ladder.inputDigest}:${ccy}`} rows={currency.rows}
      getRowId={row => row.date} getSearchText={row => row.date}
      sourceDescription="Balances run from settled cash: confirmed-only counts no inflow, contractual adds amounts owed, anticipated adds unconfirmed activity."
      ariaLabel={`${ccy} liquidity ladder rows`} emptyText="No dated activity." completePopulation
      exportContext={{ fundId: ladder.fundId, currency: ccy, asOf: ladder.asOf, horizonEnd: ladder.horizonEnd, method: ladder.method, inputDigest: ladder.inputDigest }}
      columns={[
        { id: "date", label: "Date", rowHeader: true, exportValue: row => row.date, render: row => row.date },
        ...([
          ["contractualInflows", "Contractual in"],
          ["contractualOutflows", "Contractual out"],
          ["anticipatedInflows", "Anticipated in"],
          ["anticipatedOutflows", "Anticipated out"],
          ["confirmedOnlyBalance", "Confirmed-only balance"],
          ["contractualBalance", "Contractual balance"],
          ["anticipatedBalance", "Anticipated balance"]
        ] as const).map(([key, label]) => ({
          id: key, label, exportType: "decimal" as const,
          exportValue: (row: FundLiquidityLadderRow) => row[key] === null ? "" : String(row[key]),
          render: (row: FundLiquidityLadderRow) => show(row[key])
        }))
      ]} />
    <TechnicalDetails label={`Source flows (${currency.flows.length})`}>
      <ul className="space-y-1 text-xs">{currency.flows.map(flow => <li key={`${flow.sourceKind}:${flow.sourceId}`}>
        <span className="font-mono">{flow.ladderDate}</span> · {flow.sourceKind} {flow.sourceId} · {flow.certainty}
        {flow.overdue ? " · overdue" : ""}{flow.withinHorizon ? "" : " · beyond horizon"} · {show(flow.amount, ccy)} — {flow.note}
      </li>)}</ul>
      <dl className="break-all text-xs">
        <dt>Method</dt><dd className="font-mono">{ladder.method}</dd>
        <dt>Input digest</dt><dd className="font-mono">{ladder.inputDigest}</dd>
      </dl>
    </TechnicalDetails>
  </section>;
}

function ClassReturnForm() {
  const fields = useId();
  const [fundId, setFundId] = useState("");
  const [shareClassId, setShareClassId] = useState("");
  const [currency, setCurrency] = useState("USD");
  const [marksText, setMarksText] = useState("");
  const [distributionsText, setDistributionsText] = useState("");
  const [result, setResult] = useState<FundClassReturnResult | null>(null);
  const { error, busy, run } = usePreview();
  const reset = () => setResult(null);
  const canPreview = !!fundId.trim() && !!shareClassId.trim() && !!currency.trim() && !!marksText.trim();

  const preview = () => run(async signal => {
    const response = await previewFundClassReturn({
      fundId: fundId.trim(), shareClassId: shareClassId.trim(), currency: currency.trim(),
      marks: parseNavMarksCsv(marksText),
      distributions: parseDistributionsPerUnitCsv(distributionsText)
    }, signal);
    if (!signal.aborted) setResult(response);
  }, "The class return could not be linked.");

  return <section className="space-y-3" aria-label="Class time-weighted return">
    <h4 className="text-sm font-semibold">Class time-weighted return</h4>
    {error ? <StatusBanner tone="danger" role="alert" title="Class return requires attention" detail={error} /> : null}
    <fieldset className="space-y-3" disabled={busy}>
      <FormGrid columns={3}>
        <FormRow label="Return fund ID" labelFor={fields + "-fund"}>
          <Input id={fields + "-fund"} value={fundId} onChange={event => { setFundId(event.currentTarget.value); reset(); }} />
        </FormRow>
        <FormRow label="Return share class ID" labelFor={fields + "-class"}>
          <Input id={fields + "-class"} value={shareClassId} onChange={event => { setShareClassId(event.currentTarget.value); reset(); }} />
        </FormRow>
        <FormRow label="Return currency" labelFor={fields + "-currency"}>
          <Input id={fields + "-currency"} value={currency} maxLength={3} onChange={event => { setCurrency(event.currentTarget.value.toUpperCase()); reset(); }} />
        </FormRow>
      </FormGrid>
      <FormRow label="NAV per unit marks (CSV, blank price = unavailable)" labelFor={fields + "-marks"}>
        <textarea id={fields + "-marks"} className="min-h-20 w-full rounded border border-border bg-background p-2 font-mono text-xs"
          placeholder={NAV_MARKS_HEADER.join(",")} value={marksText} onChange={event => { setMarksText(event.currentTarget.value); reset(); }} />
      </FormRow>
      <FormRow label="Distributions per unit (CSV, optional)" labelFor={fields + "-dist"}>
        <textarea id={fields + "-dist"} className="min-h-12 w-full rounded border border-border bg-background p-2 font-mono text-xs"
          placeholder={DISTRIBUTION_PER_UNIT_HEADER.join(",")} value={distributionsText} onChange={event => { setDistributionsText(event.currentTarget.value); reset(); }} />
      </FormRow>
      <Button type="button" disabled={!canPreview || busy} onClick={() => void preview()}>{busy ? "Linking return…" : "Preview class return"}</Button>
    </fieldset>
    {result ? <section className="space-y-2" aria-label="Class return result">
      <StatusBanner tone={result.status === "Complete" ? "success" : "warning"}
        title={result.status === "Complete" ? `Class return ${percent(result.cumulativeReturn)}` : "Class return blocked: a mark is unavailable"}
        detail={`${result.fundId} · ${result.shareClassId} · ${result.start} to ${result.end} · net of whatever the approved price is net of`} />
      {result.diagnostics.length ? <ul className="list-disc space-y-1 pl-5 text-sm">{result.diagnostics.map((item, index) =>
        <li key={`${item.code}-${index}`}>{item.message}</li>)}</ul> : null}
      <TableWorkbench workbenchId="fund-class-return-periods" sourceKey={result.inputDigest} rows={result.periods}
        getRowId={period => `${period.start}:${period.end}`} getSearchText={period => `${period.start} ${period.end}`}
        sourceDescription="Sub-period returns between consecutive marks: (closing NAV + distributions per unit) ÷ opening NAV − 1, chain-linked."
        ariaLabel="Class return sub-periods" emptyText="No sub-periods." completePopulation
        exportContext={{ fundId: result.fundId, shareClassId: result.shareClassId, method: result.method, inputDigest: result.inputDigest }}
        columns={[
          { id: "period", label: "Period", rowHeader: true, exportValue: period => `${period.start}..${period.end}`, render: period => `${period.start} → ${period.end}` },
          { id: "start", label: "Opening NAV", exportType: "decimal", exportValue: period => period.startNavPerUnit === null ? "" : String(period.startNavPerUnit), render: period => show(period.startNavPerUnit) },
          { id: "end", label: "Closing NAV", exportType: "decimal", exportValue: period => period.endNavPerUnit === null ? "" : String(period.endNavPerUnit), render: period => show(period.endNavPerUnit) },
          { id: "dist", label: "Distributions per unit", exportType: "decimal", exportValue: period => String(period.distributionsPerUnit), render: period => show(period.distributionsPerUnit) },
          { id: "return", label: "Return", exportType: "decimal", exportValue: period => period.return === null ? "" : String(period.return), render: period => percent(period.return) }
        ]} />
      <p className="text-xs text-muted-foreground">This is the class figure for one unit held throughout. Each investor's money-weighted return on the unit statement can differ because they dealt at different times.</p>
    </section> : null}
  </section>;
}
