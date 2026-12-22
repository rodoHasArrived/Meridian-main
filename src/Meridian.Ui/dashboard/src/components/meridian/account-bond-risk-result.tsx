import { StatusBanner } from "@/components/ui/status-banner";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import type { BondPortfolioRiskRequest, BondPortfolioRiskResult, BondPortfolioScenarioSummary, BondRateSpreadAttribution } from "@/types/bond-workflow.types";
import { DenseDataTable, type DenseDataTableColumn } from "./ui-kit-primitives";
import { AsOfText } from "@/components/ui/as-of-text";

const scenarioNames: Record<string, string> = {
  "parallel-up": "Parallel rates up",
  "parallel-down": "Parallel rates down",
  steepening: "Curve steepening",
  "spread-widening": "Credit spreads widen",
  "rates-and-spreads-up": "Rates and spreads rise together"
};

const scenarioColumns: DenseDataTableColumn<BondPortfolioScenarioSummary>[] = [
  { id: "scenario", label: "Scenario", rowHeader: true, render: row => scenarioNames[row.scenario] ?? row.scenario },
  { id: "currency", label: "Currency", render: row => row.currency },
  { id: "coverage", label: "Covered positions", render: row => `${row.coveredPositions} / ${row.positions} · ${row.isComplete ? "Complete" : "Partial"}` },
  { id: "baseline", label: "Covered baseline PV", numeric: true, render: row => bondDecimalText(row.knownBaselinePresentValue) },
  { id: "value", label: "Covered scenario PV", numeric: true, render: row => bondDecimalText(row.knownPresentValue) },
  { id: "change", label: "Covered change", numeric: true, render: row => bondDecimalText(row.knownChange) }
];

const attributionColumns: DenseDataTableColumn<BondPortfolioScenarioSummary>[] = [
  { id: "currency", label: "Currency", rowHeader: true, render: row => row.currency },
  { id: "coverage", label: "Covered positions", render: row => `${row.coveredPositions} / ${row.positions} · ${row.isComplete ? "Complete" : "Partial"}` },
  { id: "rate", label: "Rate effect", numeric: true, render: row => bondDecimalText(row.rateSpreadAttribution?.rateEffect) },
  { id: "spread", label: "Spread effect", numeric: true, render: row => bondDecimalText(row.rateSpreadAttribution?.spreadEffect) },
  { id: "interaction", label: "Interaction residual", numeric: true, render: row => bondDecimalText(row.rateSpreadAttribution?.interactionEffect) },
  { id: "combined", label: "Combined change", numeric: true, render: row => bondDecimalText(row.rateSpreadAttribution?.combinedChange) }
];

/** Display server-owned results and the executed request. No scenario values are calculated here. */
export function AccountBondRiskResult({ result, request }: { result: BondPortfolioRiskResult; request: BondPortfolioRiskRequest }) {
  const analysis = result.scenarioAnalysis;
  const combinedRows = analysis?.summaries.filter(row => row.scenario === "rates-and-spreads-up") ?? [];
  return <section aria-label="Account bond risk result" className="space-y-4">
    <div>
      <h3 className="text-sm font-semibold">Hypothetical account bond scenarios</h3>
      <p className="text-sm">{result.isComplete ? "Complete calculation coverage" : "Partial calculation coverage"} · {result.positions.length} modeled positions</p>
      <p className="mt-1 text-xs text-muted-foreground">Full revaluation under the retained supported model. Amounts are in each position's native currency; no currency conversion is implied. Actual holdings and accounting carrying values are unchanged.</p>
    </div>
    <section aria-label="Executed scenario assumptions" className="space-y-2 rounded border border-border p-3">
      <h4 className="text-sm font-medium">Executed assumptions</h4>
      <dl className="grid gap-2 text-xs sm:grid-cols-2">
        <div><dt className="text-muted-foreground">Parallel rate shock</dt><dd>{bondDecimalText(request.parallelShiftBps)} bp</dd></div>
        <div><dt className="text-muted-foreground">Credit spread widening</dt><dd>{bondDecimalText(request.spreadWideningBps)} bp</dd></div>
        <div><dt className="text-muted-foreground">Combined rate and spread scenario</dt><dd>{request.includeCombinedRateSpread ? "Included with the same two shocks" : "Not requested"}</dd></div>
        <div><dt className="text-muted-foreground">Economic date</dt><dd><AsOfText value={request.context.asOf} /></dd></div>
        <div><dt className="text-muted-foreground">Settlement date</dt><dd>{request.context.settlementDate ?? "Unavailable"}</dd></div>
        <div><dt className="text-muted-foreground">Information cutoff</dt><dd>{request.context.knownAt ?? "Unavailable"}</dd></div>
      </dl>
      <p className="text-xs">Curve steepening: {request.steepeningPillars == null
        ? "default −25 bp at two years and +25 bp at ten years from the economic date."
        : request.steepeningPillars.length === 0 ? "no pillars supplied."
          : request.steepeningPillars.map(pillar => `${pillar.date}: ${bondDecimalText(pillar.shiftBps)} bp`).join("; ")}</p>
      <p className="break-all text-xs text-muted-foreground">Retained scenario {result.runId ?? "Identity unavailable"} · holdings snapshot {result.holdingsBatchId ?? "Unavailable"}</p>
    </section>
    {result.issues.length ? <StatusBanner tone="warning" title="Risk coverage gaps" detail={<ul>{result.issues.map((issue, index) => <li key={index}>{issue}</li>)}</ul>} /> : null}
    {analysis ? <>
      <section aria-label="Native currency scenario comparison" className="space-y-2">
        <h4 className="text-sm font-medium">Scenario comparison by currency</h4>
        <p className="text-xs text-muted-foreground">Each row's baseline, scenario value and change use the same covered positions. Missing amounts are unavailable. Holdings excluded before modeling remain listed below and prevent complete account coverage.</p>
        <DenseDataTable columns={scenarioColumns} rows={analysis.summaries} getRowId={row => `${row.scenario}:${row.currency}`} ariaLabel="Native currency scenario values" emptyText="No scenario totals were retained." />
      </section>
      <section aria-label="Combined scenario attribution" className="space-y-2">
        <h4 className="text-sm font-medium">Explain the combined change</h4>
        <p className="text-xs text-muted-foreground">Separate rate and spread revaluations plus the nonlinear interaction residual reconcile to the joint change. The residual is not a causal allocation of the interaction to either factor.</p>
        <DenseDataTable columns={attributionColumns} rows={combinedRows} getRowId={row => row.currency} ariaLabel="Rate spread and interaction attribution" emptyText="Combined attribution was not retained." />
      </section>
      {analysis.unmodeledHoldings.length ? <section aria-label="Unmodeled account holdings" className="space-y-2">
        <h4 className="text-sm font-medium">Holdings outside model coverage</h4>
        <ul className="list-disc space-y-1 pl-5 text-xs">{analysis.unmodeledHoldings.map((holding, index) => <li key={`${holding.identifier}:${index}`}>
          <span className="break-all">{holding.identifier} · {holding.currency || "Currency unavailable"} · {holding.securityId ?? "Security identity unavailable"}</span>: {holding.reason}
        </li>)}</ul>
      </section> : null}
      {analysis.limitations.length ? <section aria-label="Scenario methodology limitations" className="space-y-1 text-xs"><h4 className="font-medium">Model limitations</h4><ul className="list-disc space-y-1 pl-5">{analysis.limitations.map((limitation, index) => <li key={index}>{limitation}</li>)}</ul></section> : null}
    </> : <p className="text-sm text-muted-foreground">{request.includeCombinedRateSpread
      ? "Scenario comparison and attribution are unavailable in this retained result."
      : "This result has no retained scenario comparison or attribution; the combined scenario was not requested. Earlier position results remain available below."}</p>}
    <details>
      <summary className="cursor-pointer text-sm font-medium">Exposure by security, issuer, currency and maturity</summary>
      <div className="pt-2"><p className="mb-2 text-left text-xs">Known baseline exposures · currencies are not summed</p><DenseDataTable
        ariaLabel="Known baseline exposures · currencies are not summed"
        emptyText="No baseline exposures"
        maxVisibleRows={null}
        rows={result.buckets.map((row, index) => ({ row, index }))}
        getRowId={({ index }) => String(index)}
        columns={[
          { id: "dimension", label: "Dimension", render: ({ row }) => row.dimension },
          { id: "bucket", label: "Bucket", render: ({ row }) => row.key },
          { id: "currency", label: "Currency", render: ({ row }) => row.currency },
          { id: "covered", label: "Covered holdings", render: ({ row }) => <>{row.coveredHoldings} / {row.holdings}</> },
          { id: "pv", label: "Known PV", render: ({ row }) => bondDecimalText(row.knownPresentValue) },
          { id: "dv01", label: "Known DV01", render: ({ row }) => bondDecimalText(row.knownDv01) },
          { id: "cs01", label: "Known CS01", render: ({ row }) => bondDecimalText(row.knownCs01) }
        ]}
      /></div>
    </details>
    <details>
      <summary className="cursor-pointer text-sm font-medium">Position scenarios and evidence gaps</summary>
      <ul className="space-y-4 pt-3 text-xs">{result.positions.map((position, index) => <li key={`${position.securityId}:${index}`} className="space-y-1 rounded border border-border p-3">
        <p className="break-all font-medium">{position.securityId} · {position.issuer ?? "Issuer unavailable"} · {position.currency} · original face {bondDecimalText(position.signedOriginalFace)}</p>
        <p>Baseline PV: {bondDecimalText(position.presentValue)} {position.currency}</p>
        {position.scenarios.map(scenario => <p key={scenario.scenario}>{scenarioNames[scenario.scenario] ?? scenario.scenario}: PV {bondDecimalText(scenario.presentValue)} · change {bondDecimalText(scenario.change)} {position.currency}</p>)}
        {request.includeCombinedRateSpread ? <PositionAttribution attribution={position.rateSpreadAttribution} currency={position.currency} /> : null}
        {position.issues.map((issue, issueIndex) => <p key={issueIndex}>{issue}</p>)}
        <details><summary className="cursor-pointer">Retained model and quote evidence</summary><dl className="space-y-1 break-all pt-2">
          <div><dt>Model</dt><dd>{position.calculationRequest?.modelVersion ?? "Unavailable"}</dd></div>
          <div><dt>Terms version</dt><dd>{position.calculationRequest?.context.securityVersion ?? "Unavailable"}</dd></div>
          <div><dt>Curve versions</dt><dd>{position.calculationRequest?.context.curves?.map(curve => `${curve.role}: ${curve.curveId} / ${curve.curveVersionId}`).join("; ") || "Unavailable"}</dd></div>
          <div><dt>Accepted quote evidence</dt><dd>{position.quoteAuthority ? `${position.quoteAuthority.kind} · ${position.quoteAuthority.key} · ${position.quoteAuthority.contentSha256 ?? "Hash unavailable"}` : "Unavailable"}</dd></div>
        </dl></details>
      </li>)}</ul>
    </details>
    <details><summary className="cursor-pointer text-xs">Calculation identity and retention</summary><div className="space-y-1 break-all pt-2 text-xs text-muted-foreground">
      <p>Methodology: {analysis?.methodologyVersion ?? "Not retained for this result"}</p>
      <p>Holdings content hash: {result.holdingsContentHash ?? "Unavailable"}</p>
      <p>Reopening displays the stored request and results. Retrieval alone does not establish independent model verification or offline replay.</p>
    </div></details>
  </section>;
}

function PositionAttribution({ attribution, currency }: { attribution?: BondRateSpreadAttribution | null; currency: string }) {
  return attribution
    ? <p>Attribution ({currency}): rate {bondDecimalText(attribution.rateEffect)} · spread {bondDecimalText(attribution.spreadEffect)} · interaction residual {bondDecimalText(attribution.interactionEffect)} · combined {bondDecimalText(attribution.combinedChange)}</p>
    : <p>Combined rate/spread attribution: Unavailable</p>;
}
