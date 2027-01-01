import { Link } from "react-router-dom";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Select } from "@/components/ui/select";
import { formatCompactTimestamp, formatDecimal, formatNumber, formatRatioAsPercent } from "@/lib/format";
import { ApiError } from "@/lib/api-errors";
import { getStrategyBuilderPublication } from "@/lib/api/strategy-builder.api";
import type { ResearchHistoricalResult, ResearchAssumptions, StrategyBuilderBacktestEvidence, StrategyBuilderEvidenceRecord } from "@/types";
import { Facts, Failure, Stamp } from "./common";
import { authoritative, useRecord, verify } from "./resource";
import { resultFindings } from "./findings";
import { runPath } from "./navigation";
import { Findings, useWorkspaceNavigation } from "./shell";
import type { BuilderData } from "./builder-data";
import { short, words } from "./library-model";

export function Metrics({ result, currency }: { result?: StrategyBuilderBacktestEvidence | null; currency?: string | null }) {
  if (!result) return <p>No backtest result retained for this selection.</p>;
  const { summary } = result;
  const cells = [
    [currency ? "Net P&L (" + currency + ")" : "Net P&L", formatDecimal(summary.netPnl, 2)], ["Return", formatRatioAsPercent(summary.totalReturn)],
    ["Sharpe", formatDecimal(summary.sharpeRatio, 2)], ["Max drawdown", formatRatioAsPercent(summary.maxDrawdownPercent)],
    ["Trades", formatNumber(summary.totalTrades)], ["Fills", formatNumber(summary.fillCount)]
  ];
  return <dl className="strategy-metrics">{cells.map(([label, value]) => <div key={label}><dt>{label}</dt><dd>{value}</dd></div>)}</dl>;
}

function DateWindow({ from, to }: Pick<ResearchAssumptions, "from" | "to">) {
  return <><time className="whitespace-nowrap" dateTime={from}>{from}</time> – <time className="whitespace-nowrap" dateTime={to}>{to}</time></>;
}

export function Assumptions({ value }: { value: ResearchAssumptions }) {
  return <Facts items={[
    ["Window", <DateWindow from={value.from} to={value.to} />], ["Working set", value.workingSetId ?? "Unsealed"],
    ["Benchmark", value.benchmarkSymbol ?? "None"], ["Initial cash", formatDecimal(value.initialCash, 2)],
    ["Slippage (bp)", formatNumber(value.slippageBasisPoints)], ["Participation", value.maxParticipationRate === 0 ? "Uncapped" : formatRatioAsPercent(value.maxParticipationRate)],
    ["Per share", formatNumber(value.commissionPerShare, { maximumFractionDigits: 8 })],
    ["Min. commission", formatNumber(value.commissionMinimum)], ["Price treatment", words(value.corporateActions)],
    ["Bar sources", value.barSources?.join(", ") || "All stored"], ["Data cutoff", value.dataReceivedThroughUtc ?? "No cutoff"]
  ]} />;
}

export function ObservedInputs({ result }: { result: ResearchHistoricalResult }) {
  const { instrumentCoverage, dataSources, benchmark, dataQuality } = result;
  const { params } = useWorkspaceNavigation();
  const selected = params.get("instrument");
  return <details>
    <summary>Data used by this run</summary>
    <Facts items={[
      ["Engine version", result.engineVersion], ["Dataset identity", result.dataset.datasetIdentity],
      ["Data through", <Stamp value={result.dataReceivedThroughUtc} />],
      ["Days with a carried price", dataQuality?.daysWithCarriedPrice],
      ["Benchmark", benchmark?.benchmarkSymbol], ["Benchmark status", benchmark && words(benchmark.status)]
    ]} />
    {benchmark?.unavailableReason && <p>{benchmark.unavailableReason}</p>}
    {selected && <p>Selected instrument · {selected}</p>}
    {instrumentCoverage?.length ? <DenseDataTable rows={instrumentCoverage} getRowId={item => item.instrument}
      ariaLabel="Observed instrument coverage" emptyText="Coverage unavailable" columns={[
        { id: "symbol", label: "Instrument", rowHeader: true, render: item => item.instrument },
        { id: "status", label: "Status", render: item => words(item.status) },
        { id: "calendar", label: "Calendar", render: item => item.calendar ?? "Unknown" },
        { id: "observed", label: "Observed sessions", numeric: true, render: item => formatNumber(item.observedSessions) },
        { id: "expected", label: "Expected sessions", numeric: true, render: item => formatNumber(item.expectedSessions) },
        { id: "missing", label: "Missing sessions", render: item => item.missingSessions.join(", ") || "None reported" }
      ]} /> : <p>No instrument coverage retained.</p>}
    {dataSources?.map(item => <p key={item.symbol + "-" + item.source}>{item.symbol} · {item.source} · {formatNumber(item.bars)} bars</p>)}
  </details>;
}

function Publication({ record }: { record: StrategyBuilderEvidenceRecord }) {
  const { params } = useWorkspaceNavigation();
  const publication = useRecord(JSON.stringify([record.definitionId, record.evidenceId]), async signal => {
    try {
      const value = await getStrategyBuilderPublication(record.definitionId, record.evidenceId, authoritative(signal));
      verify(value?.evidenceId === record.evidenceId);
      return value;
    } catch (error) {
      if (error instanceof ApiError && error.status === 501) return null;
      throw error;
    }
  });
  const data = publication.data;
  if (publication.error) return <Failure error={publication.error} retry={publication.refresh} />;
  if (data === null) return <p>Publication status unavailable on this host. The recorded backtest remains available for research.</p>;
  if (!data) return <p>Checking publication…</p>;
  return <p>Publication · {data.status} {data.error}
    {data.status === "Published" && data.runId && <Link className="strategy-link" to={runPath(params, data.runId)}>Open retained run {short(data.runId)}</Link>}</p>;
}

export function ExperimentInputs({ data }: { data: BuilderData }) {
  const { experiment } = data;
  if (!experiment) return null;
  return <section className="strategy-surface space-y-2 p-3">
    <h3>Fixed experiment inputs</h3>
    <Facts items={Object.entries(experiment.parameters)} />
    <Assumptions value={experiment.assumptions} />
    <p>Currency · {experiment.currency ?? "Unknown"}</p>
    <p>{words(experiment.dataset.status)} · Checked <Stamp value={experiment.dataset.verifiedAt} /></p>
  </section>;
}

export function StudyResult({ record }: { record: StrategyBuilderEvidenceRecord }) {
  const { walkForward, costSensitivity, sweep, sourceAgreement } = record;
  if (walkForward) return <Facts items={[
    ["Windows scored", walkForward.windowsScored + " of " + walkForward.windows],
    ["Training / test days", walkForward.trainingDays + " / " + walkForward.testDays],
    ["Step days", walkForward.stepDays], ["Objective", words(walkForward.objective)],
    ["Out-of-sample net P&L", formatDecimal(walkForward.outOfSampleNetPnl, 2)],
    ["Closed trades", walkForward.outOfSampleClosedTrades], ["Win rate", formatRatioAsPercent(walkForward.outOfSampleWinRate)]
  ]} />;
  if (sweep) return <Facts items={[
    ["Objective", words(sweep.objective)], ["Runs", sweep.runs], ["Failed", sweep.runsFailed],
    ["Prior trials", sweep.priorTrials], ["Selected score", formatDecimal(sweep.selectedObjective, 4)],
    ...Object.entries(sweep.selectedParameters ?? {})
  ]} />;
  if (costSensitivity) return <><p>Break-even slippage (bp) · {formatDecimal(costSensitivity.breakevenSlippageBasisPoints, 2)}</p>
    <DenseDataTable rows={costSensitivity.levels} getRowId={row => String(row.slippageBasisPoints)}
      emptyText="No cost levels retained." ariaLabel="Cost sensitivity" columns={[
        { id: "slippage", label: "Slippage (bp)", rowHeader: true, numeric: true, render: row => formatDecimal(row.slippageBasisPoints, 2) },
        { id: "rules", label: "Rule contribution", numeric: true, render: row => formatDecimal(row.ruleContribution, 2) },
        { id: "pnl", label: "Net P&L", numeric: true, render: row => formatDecimal(row.netPnl, 2) }
      ]} /></>;
  if (sourceAgreement) return <DenseDataTable rows={sourceAgreement.sources} getRowId={row => row.source}
    emptyText="No sources retained." ariaLabel="Data source comparison" columns={[
      { id: "source", label: "Source", rowHeader: true, render: row => row.source },
      { id: "status", label: "Status", render: row => words(row.status) },
      { id: "pnl", label: "Net P&L", numeric: true, render: row => formatDecimal(row.netPnl, 2) },
      { id: "return", label: "Return", numeric: true, render: row => formatRatioAsPercent(row.totalReturn) }
    ]} />;
  return <p>No study measures retained with this record.</p>;
}

export function Evidence({ data, studies }: { data: BuilderData; studies?: boolean }) {
  const { evidence, entry } = data;
  const entries = studies ? data.entries.filter(row => row.record.kind !== "Backtest") : data.entries;
  const { params, href, change } = useWorkspaceNavigation();
  const record = studies && evidence.data?.backtest ? undefined : evidence.data;
  const select = (row: StrategyBuilderEvidenceRecord) => ({ evidenceId: row.evidenceId, timestamp: row.recordedAt, workspace: "history" });
  return <section className="strategy-surface space-y-3 p-4 text-sm">
    <div className="strategy-toolbar"><h3 className="mr-auto">{studies ? "Retained studies" : "Retained evidence"}</h3>
      {entries.length > 0 && <label className="strategy-toolbar">Recorded time
        <Select value={record && params.get("timestamp") === record.recordedAt ? record.evidenceId : ""} aria-label="Recorded time"
          onChange={e => {
            const row = entries.find(item => item.record.evidenceId === e.target.value);
            change(row ? select(row.record) : { timestamp: null });
          }}>
          <option value="">Select a timestamp</option>
          {entries.map(({ record: item }) => <option key={item.evidenceId} value={item.evidenceId}>
            {formatCompactTimestamp(item.recordedAt)} · {words(item.kind)} · {short(item.evidenceId)}
          </option>)}
        </Select></label>}
    </div>
    {data.experiment && <p>All evidence for this definition revision. Only the selected attempt identifies experiment output.</p>}
    <DenseDataTable rows={entries} getRowId={row => row.record.evidenceId} ariaLabel="Evidence for selected revision"
      emptyText="No retained records available for this revision." columns={[
        { id: "id", label: "Evidence", rowHeader: true, render: row =>
          <Link className="strategy-link" to={href(select(row.record))}>{short(row.record.evidenceId)}</Link> },
        { id: "kind", label: "Study", render: row => words(row.record.kind) },
        { id: "when", label: "Recorded", render: row => <Stamp value={row.record.recordedAt} /> },
        { id: "window", label: "Window", render: row => <DateWindow from={row.record.assumptions.from} to={row.record.assumptions.to} /> },
        { id: "check", label: "Last check", render: row => row.latestCheck?.outcome ?? "No check" },
        { id: "standing", label: "Standing", render: row => words(row.applicability) }
      ]} />
    {evidence.loading && <p role="status">Reading selected evidence…</p>}
    {evidence.error && <Failure error={evidence.error} retry={evidence.refresh} />}
    {record && <>
      <h3>{words(record.kind)} · {record.evidenceId}</h3>
      {record.backtest ? <><Metrics result={record.backtest} /><Publication record={record} /></> :
        <StudyResult record={record} />}
      <p>Amounts use the currency of the stored prices. This record supplies no currency code.</p>
      <Assumptions value={record.assumptions} />
      {entry?.latestCheck && <p>Latest check · {entry.latestCheck.detail}</p>}
      <Findings items={resultFindings(record)} />
      {record.note && <p>Research note · {record.note}</p>}
    </>}
  </section>;
}
