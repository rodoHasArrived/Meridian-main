import { useEffect, useRef, useState } from "react";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Select } from "@/components/ui/select";
import { compareMarginStressRuns } from "@/lib/api";
import { formatMoney, formatNumber, VALUE_STATE_LABELS } from "@/lib/format";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import type {
  MarginStressAccountComparison, MarginStressCurrencyComparison, MarginStressRun,
  MarginStressRunComparison, MarginStressRunSummary, MarginStressScenario
} from "@/types";

interface Selection { runId: string; scenarioName: string }

/** A retained comparison is computed and compatibility-checked by the shared risk service. */
export function RetainedScenarioComparison({ runs, referenceRun, candidateRun }: {
  runs: MarginStressRunSummary[];
  referenceRun: MarginStressRun | null;
  candidateRun: MarginStressRun | null;
}) {
  const options = [...new Map([
    ...runs.map((run) => [run.runId, run] as const),
    ...[referenceRun, candidateRun].filter((run): run is MarginStressRun => run != null && run.retained)
      .map((run) => [run.runId, {
        ...run, scenarioNames: run.scenarios.map(({ scenario }) => scenario.name),
        accountCount: run.baselines.length, modeledBreachCount: 0
      }] as const)
  ]).values()];
  const initial = (run: MarginStressRun | null): Selection => ({
    runId: run?.runId ?? "", scenarioName: run?.scenarios[0]?.scenario.name ?? ""
  });
  const [reference, setReference] = useState<Selection>(() => initial(referenceRun));
  const [candidate, setCandidate] = useState<Selection>(() => initial(candidateRun));
  const [result, setResult] = useState<MarginStressRunComparison | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const pending = useRef<AbortController | null>(null);
  const requestToken = useRef(0);

  useEffect(() => () => pending.current?.abort(), []);

  const valid = (selection: Selection) => options.some((run) => run.runId === selection.runId && run.scenarioNames.includes(selection.scenarioName));
  const canCompare = valid(reference) && valid(candidate);
  const invalidate = () => {
    pending.current?.abort();
    requestToken.current++;
    setResult(null);
    setError(null);
    setBusy(false);
  };
  const change = (side: "Reference" | "Candidate", selection: Selection) => {
    invalidate();
    (side === "Reference" ? setReference : setCandidate)(selection);
  };

  const compare = async () => {
    if (!canCompare) return;
    invalidate();
    const controller = new AbortController();
    pending.current = controller;
    const token = ++requestToken.current;
    setBusy(true);
    const request = {
      referenceRunId: reference.runId, referenceScenarioName: reference.scenarioName,
      candidateRunId: candidate.runId, candidateScenarioName: candidate.scenarioName
    };
    try {
      const response = await compareMarginStressRuns(request, { signal: controller.signal });
      if (controller.signal.aborted || token !== requestToken.current) return;
      if (response.referenceRunId !== request.referenceRunId || response.candidateRunId !== request.candidateRunId ||
          response.referenceScenario.name !== request.referenceScenarioName || response.candidateScenario.name !== request.candidateScenarioName) {
        throw new Error("The returned comparison does not match the selected retained scenarios. Select them again and retry.");
      }
      setResult(response);
    } catch (reason) {
      if (!controller.signal.aborted && token === requestToken.current) setError(reason instanceof Error ? reason.message : "The retained scenarios could not be compared.");
    } finally {
      if (!controller.signal.aborted && token === requestToken.current) setBusy(false);
    }
  };

  return (
    <section className="flex flex-col gap-3 rounded-[2px] border border-border p-3" aria-label="Compare retained scenarios">
      <h3 className="text-sm font-semibold">Compare retained scenarios</h3>
      <p className="text-xs text-muted-foreground">Choose one scenario from each retained run. Changes are candidate minus reference, with separate native-currency totals. The server checks that the complete account baselines and model match before returning any differences.</p>
      {options.length === 0 ? <p className="text-xs">Retain a run to compare saved scenarios.</p> : <>
        <div className="grid gap-3 lg:grid-cols-2">
          <ScenarioSelector label="Reference" value={reference} runs={options} onChange={(value) => change("Reference", value)} />
          <ScenarioSelector label="Candidate" value={candidate} runs={options} onChange={(value) => change("Candidate", value)} />
        </div>
        <div className="flex gap-2">
          <Button type="button" size="sm" onClick={() => void compare()} busy={busy} busyLabel="Comparing…" disabled={!canCompare} disabledReason="Select a retained run and scenario on each side.">Compare scenarios</Button>
          {busy ? <Button type="button" size="sm" variant="outline" onClick={invalidate}>Cancel comparison</Button> : null}
        </div>
      </>}
      {error ? <p className="text-xs text-destructive" role="alert">{error}</p> : null}
      {canCompare && result ? <ComparisonResult result={result} /> : null}
    </section>
  );
}

function ScenarioSelector({ label, value, runs, onChange }: {
  label: string; value: Selection; runs: MarginStressRunSummary[]; onChange: (selection: Selection) => void;
}) {
  const run = runs.find((item) => item.runId === value.runId);
  return <fieldset className="grid gap-2 rounded-[2px] border border-border p-2" aria-label={`${label} selection`}>
    <label className="text-xs font-medium">{label} run
      <Select className="mt-1" value={value.runId} onChange={(event) => {
        const selected = runs.find((item) => item.runId === event.target.value);
        onChange({ runId: event.target.value, scenarioName: selected?.scenarioNames[0] ?? "" });
      }}>
        <option value="">Select retained run</option>
        {runs.map((item) => <option key={item.runId} value={item.runId}>{formatDateTimeLabel(item.executedAtUtc)} · {item.note || item.scenarioNames.join(", ")} · {item.runId.slice(0, 8)}</option>)}
      </Select>
    </label>
    <label className="text-xs font-medium">{label} scenario
      <Select className="mt-1" value={value.scenarioName} disabled={!run} onChange={(event) => onChange({ ...value, scenarioName: event.target.value })}>
        <option value="">Select scenario</option>
        {run?.scenarioNames.map((name) => <option key={name} value={name}>{name}</option>)}
      </Select>
    </label>
    {run ? <p className="break-all text-xs text-muted-foreground">Run {run.runId} · model v{run.modelVersion} · {run.accountCount} account(s){run.sourceRunId ? ` · frozen baseline from ${run.sourceRunId}` : ""}</p> : null}
  </fieldset>;
}

function ComparisonResult({ result }: { result: MarginStressRunComparison }) {
  const comparable = result.status === "Comparable";
  const sourceKey = JSON.stringify([result.referenceRunId, result.referenceScenario.name, result.candidateRunId, result.candidateScenario.name]);
  return <section className="flex flex-col gap-3 text-xs" aria-label="Retained scenario comparison result">
    <div role="status">
      <Badge variant={comparable ? "success" : "warning"}>{comparable ? "Comparable baseline and model" : "Not comparable"}</Badge>
      {!comparable ? <p className="mt-1">No financial differences are available for these selected runs. Choose scenarios with matching retained account evidence and model.</p> : null}
      {result.reasons.length > 0 ? <ul className="mt-1 list-disc pl-5">{result.reasons.map((reason) => <li key={reason}>{reason}</li>)}</ul> : null}
    </div>
    <p>{result.authorityNote}</p>
    <details>
      <summary className="cursor-pointer font-medium">Comparison assumptions and scope</summary>
      <p className="mt-2">Reference run {result.referenceRunId}; candidate run {result.candidateRunId}. Differences describe the entire selected scenarios, including any different horizon or day-count assumptions. Hypothetical proposal outcomes are separate and are not included in these account deltas.</p>
      <div className="mt-2 grid gap-2 lg:grid-cols-2">
        <ScenarioAssumptions label="Reference" scenario={result.referenceScenario} />
        <ScenarioAssumptions label="Candidate" scenario={result.candidateScenario} />
      </div>
    </details>
    {comparable ? <>
      <p className="text-muted-foreground">Positive equity or headroom change means a higher modeled amount; positive financing-cost change means a higher cost. Partial coverage remains partial even when the baselines are compatible. Unavailable values stay unavailable.</p>
      <div className="overflow-x-auto">
        <TableWorkbench<MarginStressAccountComparison>
          workbenchId="margin-stress-retained-comparison" sourceKey={sourceKey} rows={result.accounts}
          columns={[
            { id: "account", label: "Account", exportValue: (row) => `${row.reference.providerId}/${row.reference.accountId}`, render: (row) => <>{row.reference.providerId} · {row.reference.accountId}</> },
            { id: "currency", label: "Currency", exportValue: (row) => row.reference.currency, render: (row) => <>{row.reference.currency || VALUE_STATE_LABELS.unavailable}</> },
            { id: "reference-coverage", label: "Reference coverage", exportValue: (row) => row.reference.coverage, render: (row) => <Badge variant={row.reference.coverage === "Complete" ? "success" : "warning"}>{row.reference.coverage}</Badge> },
            { id: "candidate-coverage", label: "Candidate coverage", exportValue: (row) => row.candidate.coverage, render: (row) => <Badge variant={row.candidate.coverage === "Complete" ? "success" : "warning"}>{row.candidate.coverage}</Badge> },
            { id: "reference-equity", label: "Reference equity", exportValue: (row) => row.reference.stressedEquity, render: (row) => <>{money(row.reference.stressedEquity, row.reference.currency)}</> },
            { id: "candidate-equity", label: "Candidate equity", exportValue: (row) => row.candidate.stressedEquity, render: (row) => <>{money(row.candidate.stressedEquity, row.candidate.currency)}</> },
            { id: "equity-change", label: "Equity change", exportValue: (row) => row.stressedEquityChange, render: (row) => <>{money(row.stressedEquityChange, row.reference.currency)}</> },
            { id: "reference-headroom", label: "Reference headroom", exportValue: (row) => row.reference.stressedModeledHeadroom, render: (row) => <>{money(row.reference.stressedModeledHeadroom, row.reference.currency)}</> },
            { id: "candidate-headroom", label: "Candidate headroom", exportValue: (row) => row.candidate.stressedModeledHeadroom, render: (row) => <>{money(row.candidate.stressedModeledHeadroom, row.candidate.currency)}</> },
            { id: "headroom-change", label: "Headroom change", exportValue: (row) => row.stressedHeadroomChange, render: (row) => <>{money(row.stressedHeadroomChange, row.reference.currency)}</> },
            { id: "after-financing-change", label: "Headroom after financing change", exportValue: (row) => row.headroomAfterFinancingChange, render: (row) => <>{money(row.headroomAfterFinancingChange, row.reference.currency)}</> },
            { id: "financing-change", label: "Financing cost change", exportValue: (row) => row.stressedFinancingCostChange, render: (row) => <>{money(row.stressedFinancingCostChange, row.reference.currency)}</> }
          ]}
          getRowId={(row) => JSON.stringify([row.reference.providerId, row.reference.accountId])}
          getSearchText={(row) => `${row.reference.providerId} ${row.reference.accountId} ${row.reference.currency}`}
          completePopulation sourceDescription="Server-calculated differences on identical retained account baselines and model. Coverage identifies unsupported positions; currencies are never combined."
          exportContext={{ referenceRunId: result.referenceRunId, candidateRunId: result.candidateRunId, referenceScenario: result.referenceScenario.name, candidateScenario: result.candidateScenario.name }}
          ariaLabel="Retained scenario differences by account" emptyText="No paired account results are available."
        />
      </div>
      <div className="overflow-x-auto">
        <TableWorkbench<MarginStressCurrencyComparison>
          workbenchId="margin-stress-retained-currencies" sourceKey={sourceKey} rows={result.currencyTotals}
          columns={[
            { id: "currency", label: "Currency", exportValue: (row) => row.reference.currency, render: (row) => <>{row.reference.currency}</> },
            { id: "reference-equity", label: "Reference equity", exportValue: (row) => row.reference.stressedEquity, render: (row) => <>{money(row.reference.stressedEquity, row.reference.currency)}</> },
            { id: "candidate-equity", label: "Candidate equity", exportValue: (row) => row.candidate.stressedEquity, render: (row) => <>{money(row.candidate.stressedEquity, row.candidate.currency)}</> },
            { id: "change", label: "Equity change", exportValue: (row) => row.stressedEquityChange, render: (row) => <>{money(row.stressedEquityChange, row.reference.currency)}</> },
            { id: "coverage", label: "Complete account coverage (reference / candidate)", exportValue: (row) => `${row.reference.completeCoverageAccountCount}/${row.reference.accountCount} · ${row.candidate.completeCoverageAccountCount}/${row.candidate.accountCount}`, render: (row) => <>{row.reference.completeCoverageAccountCount}/{row.reference.accountCount} · {row.candidate.completeCoverageAccountCount}/{row.candidate.accountCount}</> }
          ]}
          getRowId={(row) => row.reference.currency} getSearchText={(row) => row.reference.currency} completePopulation
          sourceDescription="Native-currency equity totals describe modeled outcomes; they do not imply shared collateral or transferable cash."
          exportContext={{ referenceRunId: result.referenceRunId, candidateRunId: result.candidateRunId }}
          ariaLabel="Retained scenario native-currency totals" emptyText="No native-currency totals are available."
        />
      </div>
      {result.accounts.map((row) => <details key={JSON.stringify([row.reference.providerId, row.reference.accountId])}>
        <summary className="cursor-pointer font-medium">Account evidence: {row.reference.providerId} · {row.reference.accountId}</summary>
        {(["reference", "candidate"] as const).map((side) => <div className="mt-1" key={side}>
          <p className="font-medium">{side === "reference" ? "Reference" : "Candidate"}: {row[side].coverage} coverage · {row[side].notModeledPositionCount} position(s) not modeled</p>
          <p>Financing cost {money(row[side].horizonFinancingCostAtStressedRate, row[side].currency)}; headroom after financing {money(row[side].stressedHeadroomAfterFinancing, row[side].currency)}</p>
          <ul className="list-disc pl-5">{row[side].warnings.map((warning) => <li key={warning}>{warning}</li>)}</ul>
        </div>)}
      </details>)}
    </> : null}
  </section>;
}

function ScenarioAssumptions({ label, scenario }: { label: string; scenario: MarginStressScenario }) {
  const percent = (value: number | null | undefined, absent: string) => value == null ? absent : `${value}%`;
  return <div aria-label={`${label} comparison assumptions`}>
    <p className="font-medium">{label}: {scenario.name}</p>
    <p>Price change {scenario.equityPriceChangePercent}%; {scenario.symbolShocks?.map((shock) => `${shock.symbol}=${shock.priceChangePercent}%`).join(", ") || "no symbol overrides"}</p>
    <p>Long maintenance {percent(scenario.longMaintenanceRatePercent, "regime default if available")}; short maintenance {percent(scenario.shortMaintenanceRatePercent, "regime default if available")}</p>
    <p>Annual financing: base {percent(scenario.baseFinancingRatePercent, "unspecified")}; stressed {percent(scenario.stressedFinancingRatePercent, "unspecified")}</p>
    <p>Horizon {scenario.horizonDays} days; Actual/{scenario.dayCountBasis}</p>
  </div>;
}

function money(value: number | null | undefined, currency: string): string {
  if (value == null) return VALUE_STATE_LABELS.unavailable;
  return currency.trim() ? formatMoney(value, { currency }) : formatNumber(value, { maximumFractionDigits: 2 });
}
