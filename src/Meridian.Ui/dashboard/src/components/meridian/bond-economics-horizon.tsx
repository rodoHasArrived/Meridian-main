import { useState } from "react";
import { Button } from "@/components/ui/button";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import { formatRatioAsPercent } from "@/lib/format";
import type { BondAnalyticsResult, BondDecimal } from "@/types/bond-analytics.types";
import { utcDayOfInstant } from "@/lib/local-date";

function day(value: string | null | undefined): number | null {
  if (!value || !/^\d{4}-\d{2}-\d{2}$/.test(value)) return null;
  const parsed = Date.parse(`${value}T00:00:00Z`);
  return Number.isFinite(parsed) && new Date(parsed).toISOString().slice(0, 10) === value ? parsed : null;
}
function canonical(value: BondDecimal): string {
  return String(value).replace(/(\.\d*?)0+$/, "$1").replace(/\.$/, "");
}
/** Float conversion is only for geometry; missing/invalid retained amounts never become zero. */
function plotNumber(value: BondDecimal | null | undefined): number | null {
  if (value == null || (typeof value === "string" && !DECIMAL_LITERAL.test(value))) return null;
  const numeric = Number(value);
  return Number.isFinite(numeric) ? numeric : null;
}
function isPlottableDecimal(value: BondDecimal | null | undefined): value is BondDecimal {
  return plotNumber(value) !== null;
}

export function BondEconomicsHorizon({ result }: { result: BondAnalyticsResult }) {
  const [selected, setSelected] = useState<string | null>(null);
  const [selectedFlowId, setSelectedFlowId] = useState<string | null>(null);
  if (result.isBlocked) return null;
  const retainedMaturity = result.redemptionScenarios?.find((scenario) => scenario.kind === "Maturity");
  const maturity = result.maturityDate ?? retainedMaturity?.exerciseDate;
  const maturityYield = result.yieldToMaturity ?? retainedMaturity?.yield;
  if (!maturity || day(maturity) == null || !isPlottableDecimal(maturityYield)) {
    return <section aria-label="Callable bond economics horizon" className="space-y-2"><h3 className="text-sm font-semibold">Callable-bond horizon</h3><p className="text-xs text-muted-foreground">The host did not supply contractual maturity and its yield together for the horizon. Retained analytics and payment tables remain available.</p></section>;
  }
  const points = (result.redemptionScenarios?.length ? result.redemptionScenarios : [
    { kind: "Maturity", exerciseDate: maturity, yield: maturityYield, redemptionPrice: null, earliestNoticeDate: null, latestNoticeDate: null },
    ...result.exerciseYields
  ]).map((point, index) => ({ ...point, id: `${point.kind}:${point.exerciseDate}:${index}`,
    governing: result.yieldToWorstScenarios != null ? result.yieldToWorstScenarios.some((reference) => reference.kind === point.kind
      && reference.exerciseDate === point.exerciseDate && canonical(reference.yield) === canonical(point.yield)
      && point.redemptionPrice != null && canonical(reference.redemptionPrice) === canonical(point.redemptionPrice))
      : result.governingYieldScenarios?.some((reference) => reference.kind === point.kind
        && reference.date === point.exerciseDate && canonical(reference.yield) === canonical(point.yield)) === true
  }));
  const plottable = points.filter((point) => day(point.exerciseDate) != null && plotNumber(point.yield) != null);
  const plottableFlows = result.cashFlows.filter((flow) => day(flow.paymentDate) != null && plotNumber(flow.interest) != null && plotNumber(flow.principal) != null);
  const dates = [day(maturity), ...plottable.flatMap((point) => [day(point.exerciseDate), day(point.earliestNoticeDate), day(point.latestNoticeDate)]), ...plottableFlows.map((flow) => day(flow.paymentDate))].filter((value): value is number => value != null);
  const start = Math.min(...dates), end = Math.max(...dates);
  const low = Math.min(0, ...plottable.map((point) => Number(point.yield)));
  const high = Math.max(0.01, ...plottable.map((point) => Number(point.yield)));
  const yieldMagnitude = Math.max(Math.abs(low), Math.abs(high), 1);
  const x = (date: string) => 100 + ((day(date)! - start) / (end - start || 1)) * 740;
  const y = (value: BondDecimal) => 155 - ((Number(value) / yieldMagnitude - low / yieldMagnitude) / ((high / yieldMagnitude - low / yieldMagnitude) || 1)) * 125;
  const selectedPoint = points.find((point) => point.id === selected);
  const selectedFlow = result.cashFlows.find((flow) => flow.flowId === selectedFlowId);
  const maxInterest = Math.max(1, ...plottableFlows.map((flow) => Math.abs(Number(flow.interest))));
  const maxPrincipal = Math.max(1, ...plottableFlows.map((flow) => Math.abs(Number(flow.principal))));
  const interestZero = 230;
  const principalZero = 300;
  const paymentBar = (value: BondDecimal, zero: number, maximum: number) => {
    const displacement = Number(value) / maximum * 28;
    return { y: Math.min(zero, zero - displacement), height: Math.abs(displacement) };
  };
  const analysisDate = result.context.asOf.slice(0, 10);
  return <section aria-label="Callable bond economics horizon" className="space-y-3 border-y border-border py-4">
    <h3 className="text-sm font-semibold">Callable-bond horizon</h3>
    <p className="text-xs text-muted-foreground">Discrete contractual scenarios; the yield axis is in percent and exact yields are annual fractions. Yield to worst compares maturity and issuer calls. Holder puts remain separate elections. The payment strip uses the contractual maturity basis.</p>
    {result.governingYieldScenarios == null && result.yieldToWorstScenarios == null ? <p className="text-xs text-warning">The host did not identify governing scenarios; no governing point has been inferred.</p> : null}
    {points.length > plottable.length ? <p className="text-xs text-warning">{points.length - plottable.length} scenarios have an unavailable or invalid date or yield and are not plotted. Exact scenario records remain available below.</p> : null}
    {result.cashFlows.length > plottableFlows.length ? <p className="text-xs text-warning">{result.cashFlows.length - plottableFlows.length} payments have an unavailable or invalid date or amount and are not plotted. Review the retained payment table.</p> : null}
    <div className="overflow-x-auto">
      <svg viewBox="0 0 920 395" className="min-w-[640px] w-full" role="group" aria-label="Exercise yield scenarios and projected payments">
        <title>Exercise yield scenarios and projected contractual payments per 100 face</title>
        {[0, 0.5, 1].map((fraction) => {
          const rate = fraction === 0 ? low : fraction === 1 ? high : low / 2 + high / 2;
          return <g key={fraction}><line x1="100" x2="840" y1={y(rate)} y2={y(rate)} stroke="var(--chart-grid, #E2DED5)" /><text x="90" y={y(rate) + 4} textAnchor="end" fill="currentColor" fontSize="12">{formatRatioAsPercent(rate)}</text></g>;
        })}
        {plottable.map((point) => <g key={point.id} role="button" tabIndex={0} aria-pressed={selected === point.id}
          aria-label={`${point.kind} ${point.exerciseDate}, annual yield ${bondDecimalText(point.yield)}${point.governing ? ", governs yield to worst" : ""}`}
          className="cursor-pointer focus-visible:outline focus-visible:outline-2 focus-visible:outline-primary" onClick={() => setSelected(point.id)}
          onKeyDown={(event) => { if (event.key === "Enter" || event.key === " ") { event.preventDefault(); setSelected(point.id); } }}>
          <rect x={x(point.exerciseDate) - 14} y={y(point.yield) - 14} width="28" height="28" fill="transparent" />
          {point.kind === "Put" ? <path d={`M${x(point.exerciseDate)},${y(point.yield) - 6}l6,12h-12z`} fill="var(--chart-drawdown, #B54B42)" />
            : point.kind === "Maturity" ? <rect x={x(point.exerciseDate) - 5} y={y(point.yield) - 5} width="10" height="10" fill="var(--chart-axis, #606870)" />
              : <circle cx={x(point.exerciseDate)} cy={y(point.yield)} r="5" fill="hsl(var(--primary, 208 17% 19%))" />}
          {point.governing ? <circle cx={x(point.exerciseDate)} cy={y(point.yield)} r="10" fill="none" stroke="currentColor" strokeWidth="2" /> : null}
        </g>)}
        {plottable.flatMap((point) => [point.earliestNoticeDate, point.latestNoticeDate].filter((date): date is string => !!date && day(date) != null).map((date, index) =>
          <g key={`${point.id}:notice:${index}`}><path d={`M${x(date)},180l-4,7h8z`} fill="var(--chart-axis, #606870)" /><title>{point.kind} {point.exerciseDate}: {index === 0 && point.earliestNoticeDate ? "earliest" : "latest"} notice {date}</title></g>))}
        <text x="90" y="187" textAnchor="end" fontSize="12" fill="currentColor">Notice dates</text>
        <line x1="100" x2="840" y1={interestZero} y2={interestZero} stroke="var(--chart-grid, #E2DED5)" />
        <line x1="100" x2="840" y1={principalZero} y2={principalZero} stroke="var(--chart-grid, #E2DED5)" />
        <text x="90" y={interestZero} textAnchor="end" fontSize="12" fill="currentColor">Interest / 100</text>
        <text x="90" y={principalZero} textAnchor="end" fontSize="12" fill="currentColor">Principal / 100</text>
        {plottableFlows.map((flow) => {
          const interestBar = paymentBar(flow.interest, interestZero, maxInterest);
          const principalBar = paymentBar(flow.principal, principalZero, maxPrincipal);
          return <g key={flow.flowId} role="button" tabIndex={0}
          aria-label={`Inspect projected payment ${flow.paymentDate}`} aria-pressed={flow.flowId === selectedFlowId}
          onClick={() => setSelectedFlowId(flow.flowId)} onKeyDown={(event) => { if (event.key === "Enter" || event.key === " ") { event.preventDefault(); setSelectedFlowId(flow.flowId); } }}
          className="cursor-pointer focus-visible:outline focus-visible:outline-2 focus-visible:outline-primary">
          <rect x={x(flow.paymentDate) - 12} y={interestZero - 34} width="24" height={principalZero - interestZero + 68} fill="transparent" />
          <rect x={x(flow.paymentDate) - 4} {...interestBar} width="8" fill="var(--chart-equity, #2E7655)" />
          <rect x={x(flow.paymentDate) - 4} {...principalBar} width="8" fill="var(--chart-axis, #606870)" />
          <title>{flow.paymentDate}: projected interest {bondDecimalText(flow.interest)}; principal {bondDecimalText(flow.principal)} per 100 face</title>
        </g>;
        })}
        <text x="100" y="352" fontSize="12" fill="currentColor">{utcDayOfInstant(start)}</text>
        <text x="840" y="352" textAnchor="end" fontSize="12" fill="currentColor">{utcDayOfInstant(end)}</text>
        <text x="100" y="378" fontSize="12" fill="currentColor">● Issuer call · ▲ Holder put · ■ Maturity · ring = server-identified yield to worst</text>
      </svg>
    </div>
    <p className="text-xs text-muted-foreground">Projected contractual payments per 100 face. Interest and principal have independent vertical scales; positive amounts extend above zero and negative amounts below. Exact amounts remain in the payment table.</p>
    {selectedFlow ? <p role="status" className="text-xs">Projected payment {selectedFlow.paymentDate}: interest {bondDecimalText(selectedFlow.interest)} / 100 · principal {bondDecimalText(selectedFlow.principal)} / 100.</p> : null}
    <div className="flex flex-wrap gap-2" aria-label="Select exercise scenario">
      {points.map((point) => <Button key={point.id} size="sm" variant="outline" aria-pressed={selected === point.id} onClick={() => setSelected(point.id)}>{point.kind} {point.exerciseDate}{point.governing ? " · YTW" : ""}</Button>)}
    </div>
    {selectedPoint ? <div className="space-y-1 text-xs" role="status">
      <p><strong>{selectedPoint.kind} · {selectedPoint.exerciseDate}</strong> · Annual yield: {bondDecimalText(selectedPoint.yield)}{selectedPoint.governing ? " · Governs yield to worst" : ""}</p>
      {selectedPoint.redemptionPrice != null ? <p>Redemption price per 100: {bondDecimalText(selectedPoint.redemptionPrice)}</p> : null}
      {selectedPoint.kind !== "Maturity" ? <p>Earliest notice: {selectedPoint.earliestNoticeDate ?? "Not supplied"} · Latest notice: {selectedPoint.latestNoticeDate ?? "Not supplied"}</p> : null}
      {selectedPoint.latestNoticeDate && selectedPoint.latestNoticeDate < analysisDate ? <p className="text-warning">Notice deadline precedes the analysis date. Actual exercise status requires retained notice evidence.</p> : null}
    </div> : <p className="text-xs text-muted-foreground">Select a scenario to inspect exact yield, redemption and notice dates.</p>}
  </section>;
}
