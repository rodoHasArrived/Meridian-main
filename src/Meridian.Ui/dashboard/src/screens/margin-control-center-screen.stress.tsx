import { CommonDeposits } from "@/screens/margin-control-center-screen.common-deposit";
import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { listMarginStressRuns, getMarginStressRun, runMarginStress, verifyMarginStressRun } from "@/lib/api";
import { formatMoney, formatNumber, formatPercent, VALUE_STATE_LABELS } from "@/lib/format";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import { cureLabel, parseProposals, ProposalEditor, ProposalResults, type ProposalAccountOption, type ProposalDraft } from "@/screens/margin-control-center-screen.stress-proposals";
import type {
  MarginStressAccountResult,
  MarginStressRun,
  MarginStressRunSummary,
  MarginStressRunVerification,
  MarginStressScenario
} from "@/types";
import { useCallback, useEffect, useRef, useState } from "react";

/** One editable scenario row. Every field is text so a blank stays blank instead of becoming zero. */
export interface ScenarioDraft {
  key: number;
  name: string;
  priceChange: string;
  symbolShocks: string;
  longMaintenance: string;
  shortMaintenance: string;
  baseRate: string;
  stressedRate: string;
  horizonDays: string;
  basis: "360" | "365";
}

interface ResultRow {
  scenario: string;
  account: MarginStressAccountResult;
}

const MAX_SCENARIOS = 8;

let nextKey = 1;
function draft(partial: Partial<ScenarioDraft>): ScenarioDraft {
  return { key: nextKey++, name: "", priceChange: "", symbolShocks: "", longMaintenance: "", shortMaintenance: "", baseRate: "", stressedRate: "", horizonDays: "30", basis: "360", ...partial };
}

const DEFAULT_DRAFTS = (): ScenarioDraft[] => [
  draft({ name: "Equity -20%", priceChange: "-20" }),
  draft({ name: "Equity -20%, financing +250bp", priceChange: "-20", baseRate: "5", stressedRate: "7.5" })
];

/**
 * Hypothetical stress of the retained brokerage accounts shown above: price shocks, a modeled
 * maintenance requirement, financing at an assumed rate, and the uniform move and financing rate
 * at which modeled headroom reaches zero. Results are model output, never balances or broker
 * requirements, and nothing here can place an order or move cash.
 */
export function MarginStressPanel({ accounts = [] }: { accounts?: ProposalAccountOption[] }) {
  const [drafts, setDrafts] = useState<ScenarioDraft[]>(DEFAULT_DRAFTS);
  const [proposalDrafts, setProposalDrafts] = useState<ProposalDraft[]>([]);
  const [retain, setRetain] = useState(false);
  const [note, setNote] = useState("");
  const [running, setRunning] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [run, setRun] = useState<MarginStressRun | null>(null);
  const [selected, setSelected] = useState<ResultRow | null>(null);
  const [runs, setRuns] = useState<MarginStressRunSummary[]>([]);
  const [runsError, setRunsError] = useState<string | null>(null);
  const [verification, setVerification] = useState<MarginStressRunVerification | null>(null);
  const pending = useRef<AbortController | null>(null);
  // The latest result request (run or open) and the latest verification win; older replies are dropped.
  const resultToken = useRef(0);
  const verifyToken = useRef(0);

  const loadRuns = useCallback(async () => {
    try {
      setRuns(await listMarginStressRuns());
      setRunsError(null);
    } catch (reason) {
      setRunsError(reason instanceof Error ? reason.message : "Retained stress runs could not be listed.");
    }
  }, []);

  useEffect(() => {
    void loadRuns();
    return () => pending.current?.abort();
  }, [loadRuns]);

  const parsed = parseDrafts(drafts);
  const parsedProposals = parseProposals(proposalDrafts);
  const inputErrors = [...parsed.errors, ...parsedProposals.errors];

  const execute = async () => {
    if (inputErrors.length > 0) return;
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    const token = ++resultToken.current;
    verifyToken.current++;
    setRunning(true);
    setError(null);
    setVerification(null);
    try {
      const result = await runMarginStress({
        scenarios: parsed.scenarios,
        retain,
        note: note.trim() || null,
        proposals: parsedProposals.proposals.length > 0 ? parsedProposals.proposals : null
      }, { signal: controller.signal });
      if (controller.signal.aborted || token !== resultToken.current) return;
      setRun(result);
      setSelected(null);
      if (result.retained) void loadRuns();
    } catch (reason) {
      if (!controller.signal.aborted && token === resultToken.current) setError(reason instanceof Error ? reason.message : "The stress run failed.");
    } finally {
      if (!controller.signal.aborted && token === resultToken.current) setRunning(false);
    }
  };

  const openRun = async (runId: string) => {
    pending.current?.abort();
    setRunning(false);
    const token = ++resultToken.current;
    verifyToken.current++;
    setError(null);
    setVerification(null);
    try {
      const opened = await getMarginStressRun(runId);
      if (token !== resultToken.current) return;
      setRun(opened);
      setSelected(null);
    } catch (reason) {
      if (token === resultToken.current) setError(reason instanceof Error ? reason.message : "The retained run could not be opened.");
    }
  };

  const verifyRun = async (runId: string) => {
    const token = ++verifyToken.current;
    setError(null);
    setVerification(null);
    try {
      const result = await verifyMarginStressRun(runId);
      if (token === verifyToken.current) setVerification(result);
    } catch (reason) {
      if (token === verifyToken.current) setError(reason instanceof Error ? reason.message : "The retained run could not be verified.");
    }
  };

  const update = (key: number, patch: Partial<ScenarioDraft>) =>
    setDrafts((current) => current.map((item) => (item.key === key ? { ...item, ...patch } : item)));

  return (
    <Card aria-label="Margin stress scenarios">
      <CardHeader>
        <CardTitle>Stress scenarios (hypothetical)</CardTitle>
        <CardDescription>
          Apply price and financing shocks to the latest retained account snapshots above and compare the modeled outcome.
          Results are Meridian model estimates, not balances or broker requirements, and nothing here places orders or moves cash.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4 p-4">
        <form
          className="flex flex-col gap-3"
          aria-label="Scenario definitions"
          onSubmit={(event) => {
            event.preventDefault();
            void execute();
          }}
        >
          {drafts.map((item, index) => (
            <fieldset key={item.key} className="grid gap-2 rounded-[2px] border border-border p-3 sm:grid-cols-2 xl:grid-cols-4" aria-label={`Scenario ${index + 1}`}>
              <Field label="Name" value={item.name} onChange={(name) => update(item.key, { name })} />
              <Field label="Price change %" value={item.priceChange} onChange={(priceChange) => update(item.key, { priceChange })} placeholder="-20" />
              <Field label="Symbol overrides" value={item.symbolShocks} onChange={(symbolShocks) => update(item.key, { symbolShocks })} placeholder="XYZ=-35, ABC=-10" />
              <Field label="Long maintenance %" value={item.longMaintenance} onChange={(longMaintenance) => update(item.key, { longMaintenance })} placeholder="Regime default" />
              <Field label="Short maintenance %" value={item.shortMaintenance} onChange={(shortMaintenance) => update(item.key, { shortMaintenance })} placeholder="Regime default" />
              <Field label="Base financing rate %" value={item.baseRate} onChange={(baseRate) => update(item.key, { baseRate })} placeholder="Not modeled" />
              <Field label="Stressed financing rate %" value={item.stressedRate} onChange={(stressedRate) => update(item.key, { stressedRate })} placeholder="Not modeled" />
              <Field label="Horizon days" value={item.horizonDays} onChange={(horizonDays) => update(item.key, { horizonDays })} />
              <label className="text-xs font-medium">
                Day count
                <Select
                  className="mt-1"
                  value={item.basis}
                  onChange={(event) => update(item.key, { basis: event.target.value === "365" ? "365" : "360" })}
                >
                  <option value="360">Actual/360</option>
                  <option value="365">Actual/365</option>
                </Select>
              </label>
              <div className="sm:col-span-2 xl:col-span-4">
                <Button type="button" size="sm" variant="outline" onClick={() => setDrafts((current) => current.filter((row) => row.key !== item.key))} disabled={drafts.length === 1} disabledReason="Keep at least one scenario.">
                  Remove scenario
                </Button>
              </div>
            </fieldset>
          ))}
          <ProposalEditor drafts={proposalDrafts} accounts={accounts} onChange={setProposalDrafts} />
          <div className="flex flex-wrap items-end gap-3">
            <Button type="button" size="sm" variant="outline" onClick={() => setDrafts((current) => [...current, draft({ name: `Scenario ${current.length + 1}` })])} disabled={drafts.length >= MAX_SCENARIOS} disabledReason={`At most ${MAX_SCENARIOS} scenarios compare in one run.`}>
              Add scenario
            </Button>
            <label className="flex items-center gap-2 text-xs font-medium">
              <input type="checkbox" checked={retain} onChange={(event) => setRetain(event.target.checked)} />
              Retain this run
            </label>
            <label className="min-w-0 flex-1 text-xs font-medium">
              Run note
              <Input className="mt-1" value={note} onChange={(event) => setNote(event.target.value)} placeholder="Optional; kept with a retained run" />
            </label>
            <Button type="submit" size="sm" disabled={inputErrors.length > 0} disabledReason="Fix the scenario and proposal inputs first." busy={running} busyLabel="Running…">
              Run scenarios
            </Button>
          </div>
          {inputErrors.length > 0 ? (
            <ul className="list-disc pl-5 text-xs text-destructive" aria-label="Scenario input problems">
              {inputErrors.map((message) => <li key={message}>{message}</li>)}
            </ul>
          ) : null}
        </form>

        {error ? <div className="rounded-[2px] border border-destructive/40 bg-destructive/5 p-3 text-xs text-destructive" role="alert">{error}</div> : null}

        {run ? <StressResults run={run} selected={selected} onSelect={setSelected} /> : null}
        {run ? <CommonDeposits run={run} /> : null}
        {run ? <ProposalResults run={run} /> : null}

        <RetainedRuns runs={runs} error={runsError} verification={verification} onOpen={(id) => void openRun(id)} onVerify={(id) => void verifyRun(id)} />
      </CardContent>
    </Card>
  );
}

function StressResults({ run, selected, onSelect }: { run: MarginStressRun; selected: ResultRow | null; onSelect: (row: ResultRow) => void }) {
  const rows: ResultRow[] = run.scenarios.flatMap((scenario) => scenario.accounts.map((account) => ({ scenario: scenario.scenario.name, account })));
  return (
    <section className="flex flex-col gap-3" aria-label="Stress results">
      <div className="rounded-[2px] border border-amber-300/70 bg-amber-50 p-3 text-xs leading-5 text-amber-950">
        {run.authorityNote}{" "}
        <span className="font-medium">Run</span> {run.runId} · model {run.modelId} v{run.modelVersion} · {formatDateTimeLabel(run.executedAtUtc)}
        {run.retained ? " · retained" : " · not retained"}
      </div>

      <details className="text-xs">
        <summary className="cursor-pointer font-medium">Scenario assumptions used in this run</summary>
        {run.scenarios.map(({ scenario }, index) => (
          <section key={index} className="mt-2" aria-label={`Assumptions for ${scenario.name}`}>
            <h4 className="font-medium">{scenario.name}</h4>
            <p>Uniform price change {scenario.equityPriceChangePercent}%</p>
            {scenario.symbolShocks?.map((shock) => <p key={shock.symbol}>{shock.symbol} price override {shock.priceChangePercent}%</p>)}
            <p>Long maintenance {scenario.longMaintenanceRatePercent == null ? "uses account regime default, if available" : `${scenario.longMaintenanceRatePercent}%`}</p>
            <p>Short maintenance {scenario.shortMaintenanceRatePercent == null ? "uses account regime default, if available" : `${scenario.shortMaintenanceRatePercent}%`}</p>
            <p>Base annual financing {scenario.baseFinancingRatePercent == null ? "unspecified" : `${scenario.baseFinancingRatePercent}%`}</p>
            <p>Stressed annual financing {scenario.stressedFinancingRatePercent == null ? "unspecified" : `${scenario.stressedFinancingRatePercent}%`}</p>
            <p>Horizon {scenario.horizonDays} days on a {scenario.dayCountBasis}-day basis</p>
          </section>
        ))}
      </details>

      {run.modelVersion === "1" && run.baselines.some((baseline) => baseline.positions.some((position) =>
        position.treatment === "OptionNotModeled" && position.currency?.trim() &&
        position.currency.trim().toUpperCase() !== baseline.currency.trim().toUpperCase())) ? (
        <p role="alert">This retained model v1 result includes a foreign-currency option. Its maintenance, leverage, headroom and thresholds may combine currencies. Run the assumptions again with the current model.</p>
      ) : null}
      <HeadroomChart rows={rows} />

      <div className="overflow-x-auto">
        <TableWorkbench<ResultRow>
          workbenchId="margin-stress-results"
          sourceKey={JSON.stringify([run.runId, rows.length])}
          rows={rows}
          columns={[
            { id: "scenario", label: "Scenario", exportValue: (row) => row.scenario, render: (row) => <>{row.scenario}</> },
            { id: "account", label: "Account", exportValue: (row) => `${row.account.providerId}/${row.account.accountId}`, render: (row) => <button type="button" className="text-left underline-offset-2 hover:underline" onClick={() => onSelect(row)}>{row.account.providerId} · {row.account.accountId}</button> },
            { id: "currency", label: "Currency", exportValue: (row) => row.account.currency, render: (row) => <>{row.account.currency || "Not reported"}</> },
            { id: "coverage", label: "Coverage", exportValue: (row) => row.account.coverage, render: (row) => <Badge variant={row.account.coverage === "Complete" ? "success" : "warning"}>{row.account.coverage}</Badge> },
            { id: "baseline-equity", label: "Reported equity", exportValue: (row) => row.account.baselineEquity, render: (row) => <>{money(row.account.baselineEquity, row.account.currency)}</> },
            { id: "stressed-equity", label: "Modeled equity", exportValue: (row) => row.account.stressedEquity, render: (row) => <>{money(row.account.stressedEquity, row.account.currency)}</> },
            { id: "change", label: "Change", exportValue: (row) => row.account.equityChangePercent, render: (row) => <>{money(row.account.equityChange, row.account.currency)} ({formatPercent(row.account.equityChangePercent, { maximumFractionDigits: 2, fallback: VALUE_STATE_LABELS.unavailable })})</> },
            { id: "headroom", label: "Modeled headroom", exportValue: (row) => row.account.stressedModeledHeadroom, render: (row) => <>{money(row.account.stressedModeledHeadroom, row.account.currency)}</> },
            { id: "breach", label: "Modeled breach", exportValue: (row) => row.account.modeledBreach, render: (row) => row.account.modeledBreach == null ? <>{VALUE_STATE_LABELS.unavailable}</> : row.account.modeledBreach ? <Badge variant="danger">Below modeled maintenance</Badge> : <>No</> },
            { id: "financing", label: "Extra financing", exportValue: (row) => row.account.incrementalFinancingCost, render: (row) => <>{money(row.account.incrementalFinancingCost, row.account.currency)}</> },
            { id: "after-financing", label: "Headroom after financing", exportValue: (row) => row.account.stressedHeadroomAfterFinancing, render: (row) => <>{money(row.account.stressedHeadroomAfterFinancing, row.account.currency)}</> },
            { id: "reverse", label: "Uniform move to zero headroom", exportValue: (row) => row.account.uniformPriceChangeToZeroHeadroomPercent, render: (row) => <>{reverseLabel(row.account)}</> },
            { id: "cure", label: "Modeled cure to zero headroom", exportValue: (row) => row.account.cure?.cashDepositToRestoreHeadroom ?? null, render: (row) => <>{cureLabel(row.account)}</> },
            { id: "max-rate", label: "Break-even financing rate", exportValue: (row) => row.account.maximumFinancingRatePercentBeforeZeroHeadroom, render: (row) => <>{formatPercent(row.account.maximumFinancingRatePercentBeforeZeroHeadroom, { maximumFractionDigits: 2, fallback: VALUE_STATE_LABELS.unavailable })}</> }
          ]}
          getRowId={(row) => JSON.stringify([row.scenario, row.account.providerId, row.account.accountId])}
          getSearchText={(row) => `${row.scenario} ${row.account.providerId} ${row.account.accountId}`}
          completePopulation
          sourceDescription="Modeled results for every visible account under each scenario, all against the same retained snapshots. Money stays in each account's reporting currency."
          exportContext={{ runId: run.runId, modelVersion: run.modelVersion }}
          ariaLabel="Stress results by scenario and account"
          emptyText="No accounts were stressed."
        />
      </div>

      {run.scenarios.map((scenario) => (
        <div key={scenario.scenario.name} className="text-xs" aria-label={`Currency totals for ${scenario.scenario.name}`}>
          <span className="font-medium">{scenario.scenario.name}:</span>{" "}
          {scenario.currencyTotals.length === 0
            ? "No account reported a currency."
            : scenario.currencyTotals.map((total) => `${total.currency} ${money(total.baselineEquity, total.currency)} → ${money(total.stressedEquity, total.currency)} across ${total.accountCount} account(s), ${total.modeledBreachCount} modeled breach(es)${total.completeCoverageAccountCount < total.accountCount ? `, ${total.accountCount - total.completeCoverageAccountCount} with partial coverage` : ""}`).join(" · ")}
        </div>
      ))}

      {selected ? <PositionDrillDown row={selected} baselines={run.baselines} /> : <p className="text-xs text-muted-foreground">Select an account to see position-level effects and warnings.</p>}

      <details className="text-xs">
        <summary className="cursor-pointer font-medium">Methodology and limitations</summary>
        <ul className="mt-2 list-disc pl-5" aria-label="Stress methodology">{run.methodology.map((item) => <li key={item}>{item}</li>)}</ul>
        <ul className="mt-2 list-disc pl-5 text-muted-foreground" aria-label="Stress limitations">{run.limitations.map((item) => <li key={item}>{item}</li>)}</ul>
      </details>
    </section>
  );
}

/** Baseline and stressed modeled headroom per account and scenario, scaled to the largest magnitude. */
function HeadroomChart({ rows }: { rows: ResultRow[] }) {
  const values = rows.flatMap((row) => [row.account.baselineModeledHeadroom, row.account.stressedModeledHeadroom]).filter((value): value is number => value != null);
  const scale = Math.max(1, ...values.map((value) => Math.abs(value)));
  if (values.length === 0) return null;
  return (
    <figure className="flex flex-col gap-1.5" aria-label="Modeled headroom by scenario">
      <figcaption className="text-xs font-medium">Modeled headroom: reported snapshot vs scenario</figcaption>
      {rows.map((row) => {
        const stressed = row.account.stressedModeledHeadroom;
        return (
          <div key={`${row.scenario}:${row.account.providerId}:${row.account.accountId}`} className="grid grid-cols-[minmax(0,14rem)_1fr_auto] items-center gap-2 text-xs">
            <span className="truncate">{row.scenario} · {row.account.accountId}</span>
            <span className="relative h-3 rounded-[2px] bg-muted" aria-hidden="true">
              {row.account.baselineModeledHeadroom != null ? <span className="absolute inset-y-0 left-0 rounded-[2px] bg-muted-foreground/30" style={{ width: `${Math.max(0, row.account.baselineModeledHeadroom) / scale * 100}%` }} /> : null}
              {stressed != null ? <span className={stressed < 0 ? "absolute inset-y-0.5 left-0 rounded-[2px] bg-destructive" : "absolute inset-y-0.5 left-0 rounded-[2px] bg-primary"} style={{ width: `${Math.abs(stressed) / scale * 100}%` }} /> : null}
            </span>
            <span className="font-mono tabular-nums">{money(stressed, row.account.currency)}</span>
          </div>
        );
      })}
    </figure>
  );
}

function PositionDrillDown({ row, baselines }: { row: ResultRow; baselines: MarginStressRun["baselines"] }) {
  const { account } = row;
  const baseline = baselines.find((item) => item.providerId === account.providerId && item.accountId === account.accountId);
  const currencies = new Map(baseline?.positions.map((position) => [position.symbol, position.currency?.trim().toUpperCase()]));
  const reportedCurrency = (position: MarginStressAccountResult["positions"][number]) =>
    currencies.get(position.symbol) || (position.treatment === "ForeignCurrencyNotModeled" ? null : account.currency);
  return (
    <div className="flex flex-col gap-2" data-position-source="retained-statement">
      <p className="text-xs font-medium">{row.scenario} · {account.providerId} · {account.accountId}</p>
      <p className="text-xs text-muted-foreground">Source: the account&apos;s most recently retained broker statement, revalued under the scenario.</p>
      {account.warnings.length > 0 ? (
        <ul className="list-disc pl-5 text-xs text-amber-900" aria-label="Stress warnings">{account.warnings.map((warning) => <li key={warning}>{warning}</li>)}</ul>
      ) : null}
      <div className="overflow-x-auto">
        <TableWorkbench<MarginStressAccountResult["positions"][number]>
          workbenchId="margin-stress-positions"
          sourceKey={JSON.stringify([row.scenario, account.providerId, account.accountId])}
          rows={account.positions}
          columns={[
            { id: "symbol", label: "Symbol", exportValue: (p) => p.symbol, render: (p) => <>{p.symbol}</> },
            { id: "treatment", label: "Treatment", exportValue: (p) => p.treatment, render: (p) => <>{treatmentLabel(p.treatment)}</> },
            { id: "currency", label: "Reported value currency", exportValue: reportedCurrency, render: (p) => <>{reportedCurrency(p) || VALUE_STATE_LABELS.unavailable}</> },
            { id: "baseline", label: "Reported value", exportValue: (p) => reportedCurrency(p) === "MIXED" ? null : p.baselineMarketValue, render: (p) => <>{reportedCurrency(p) === "MIXED" ? VALUE_STATE_LABELS.unavailable : money(p.baselineMarketValue, reportedCurrency(p))}</> },
            { id: "shock", label: "Price change", exportValue: (p) => p.priceChangePercent, render: (p) => <>{formatPercent(p.priceChangePercent, { maximumFractionDigits: 2, fallback: "Not revalued" })}</> },
            { id: "stressed", label: "Modeled value", exportValue: (p) => p.stressedMarketValue, render: (p) => <>{money(p.stressedMarketValue, account.currency)}</> },
            { id: "change", label: "Change", exportValue: (p) => p.valueChange, render: (p) => <>{money(p.valueChange, account.currency)}</> },
            { id: "maintenance", label: "Modeled maintenance", exportValue: (p) => p.stressedModeledMaintenance, render: (p) => <>{money(p.stressedModeledMaintenance, account.currency)}</> }
          ]}
          getRowId={(p) => p.symbol}
          getSearchText={(p) => `${p.symbol} ${p.treatment}`}
          completePopulation
          sourceDescription="Positions of the retained statement; options, other-currency and unvalued positions are listed but not revalued."
          exportContext={{ currency: account.currency, account: account.accountId, scenario: row.scenario }}
          ariaLabel="Position-level stress effects"
          emptyText="The retained statement has no position rows for this account."
        />
      </div>
    </div>
  );
}

function RetainedRuns({ runs, error, verification, onOpen, onVerify }: {
  runs: MarginStressRunSummary[];
  error: string | null;
  verification: MarginStressRunVerification | null;
  onOpen: (runId: string) => void;
  onVerify: (runId: string) => void;
}) {
  return (
    <section className="flex flex-col gap-2" aria-label="Retained stress runs">
      <p className="text-xs font-medium">Retained runs</p>
      {error ? <p className="text-xs text-destructive">{error}</p> : null}
      {runs.length === 0 && !error ? <p className="text-xs text-muted-foreground">No stress runs are retained yet.</p> : null}
      <ul className="flex flex-col gap-1.5">
        {runs.map((summary) => (
          <li key={summary.runId} className="flex flex-wrap items-center gap-2 rounded-[2px] border border-border p-2 text-xs">
            <span className="font-mono">{formatDateTimeLabel(summary.executedAtUtc)}</span>
            <span>{summary.scenarioNames.join(", ")}</span>
            <span className="text-muted-foreground">{summary.accountCount} account(s) · {summary.modeledBreachCount} modeled breach(es){summary.proposalCount ? ` · ${summary.proposalCount} proposal(s)` : ""} · model v{summary.modelVersion}{summary.executedBy ? ` · ${summary.executedBy}` : ""}</span>
            {summary.note ? <span className="text-muted-foreground">“{summary.note}”</span> : null}
            <span className="ml-auto flex gap-1.5">
              <Button type="button" size="sm" variant="outline" onClick={() => onOpen(summary.runId)}>Open</Button>
              <Button type="button" size="sm" variant="outline" onClick={() => onVerify(summary.runId)}>Verify</Button>
            </span>
          </li>
        ))}
      </ul>
      {verification ? (
        <div className="rounded-[2px] border border-border p-3 text-xs" aria-label="Stress run verification">
          <p>
            <Badge variant={verification.reproductionStatus === "Reproduced" ? "success" : "warning"}>{verification.reproductionStatus}</Badge>{" "}
            Run <span className="font-mono">{verification.runId}</span> recomputed from its retained baselines with model v{verification.currentModelVersion} (retained with v{verification.retainedModelVersion}).
          </p>
          {verification.differences.length > 0 ? <ul className="mt-1 list-disc pl-5">{verification.differences.map((item) => <li key={item}>{item}</li>)}</ul> : null}
          <ul className="mt-1 list-disc pl-5">
            {verification.baselineDrift.map((drift) => (
              <li key={`${drift.providerId}:${drift.accountId}`}>
                {drift.providerId} · {drift.accountId}: {drift.status === "Unchanged" ? "current evidence matches the retained baseline" : drift.status === "Changed" ? `evidence has changed since the run (now as of ${drift.currentAsOf ? formatDateTimeLabel(drift.currentAsOf) : "unknown"})` : "no current evidence is visible"}
              </li>
            ))}
          </ul>
        </div>
      ) : null}
    </section>
  );
}

function Field({ label, value, onChange, placeholder }: { label: string; value: string; onChange: (value: string) => void; placeholder?: string }) {
  return (
    <label className="text-xs font-medium">
      {label}
      <Input className="mt-1" value={value} onChange={(event) => onChange(event.target.value)} placeholder={placeholder} />
    </label>
  );
}

/** Turns editor rows into request scenarios. Blank optional fields stay null; malformed ones are errors. */
export function parseDrafts(drafts: ScenarioDraft[]): { scenarios: MarginStressScenario[]; errors: string[] } {
  const errors: string[] = [];
  const scenarios = drafts.map((item, index) => {
    const label = item.name.trim() || `Scenario ${index + 1}`;
    if (!item.name.trim()) errors.push(`Scenario ${index + 1} needs a name.`);
    const number = (text: string, what: string, required: boolean): number | null => {
      const trimmed = text.trim();
      if (!trimmed) {
        if (required) errors.push(`${label}: ${what} is required.`);
        return null;
      }
      const value = Number(trimmed);
      if (!Number.isFinite(value)) {
        errors.push(`${label}: ${what} must be a number.`);
        return null;
      }
      return value;
    };
    const maintenance = (text: string, side: string): number | null => {
      const rate = number(text, side + " maintenance", false);
      if (rate != null && (rate < 0 || rate > 500)) {
        errors.push(label + ": " + side + " maintenance must be between 0% and 500%.");
      }
      return rate;
    };
    const priceChange = number(item.priceChange, "price change", true);
    if (priceChange != null && priceChange <= -100) errors.push(`${label}: a price cannot fall 100% or more.`);
    const horizon = number(item.horizonDays, "horizon days", true);
    if (horizon != null && (!Number.isInteger(horizon) || horizon < 1)) errors.push(`${label}: horizon days must be a whole number of at least 1.`);
    const symbolShocks = item.symbolShocks.split(",").map((part) => part.trim()).filter(Boolean).map((part) => {
      const [symbol, change] = part.split("=").map((piece) => piece?.trim() ?? "");
      const value = Number(change);
      if (!symbol || !change || !Number.isFinite(value)) {
        errors.push(`${label}: symbol override "${part}" must look like XYZ=-35.`);
        return null;
      }
      return { symbol: symbol.toUpperCase(), priceChangePercent: value };
    }).filter((shock): shock is { symbol: string; priceChangePercent: number } => shock != null);
    return {
      name: item.name.trim(),
      equityPriceChangePercent: priceChange ?? 0,
      symbolShocks,
      longMaintenanceRatePercent: maintenance(item.longMaintenance, "long"),
      shortMaintenanceRatePercent: maintenance(item.shortMaintenance, "short"),
      baseFinancingRatePercent: number(item.baseRate, "base financing rate", false),
      stressedFinancingRatePercent: number(item.stressedRate, "stressed financing rate", false),
      horizonDays: horizon ?? 30,
      dayCountBasis: item.basis === "365" ? 365 : 360
    } satisfies MarginStressScenario;
  });
  return { scenarios, errors };
}

function reverseLabel(account: MarginStressAccountResult): string {
  const move = account.uniformPriceChangeToZeroHeadroomPercent;
  switch (account.reverseStressStatus) {
    case "BreachOnUniformFall":
    case "BreachOnUniformRise":
    case "AtModeledMaintenance":
      return formatPercent(move, { maximumFractionDigits: 2, signed: true });
    case "AlreadyBelowModeledMaintenance":
      return "Already below";
    case "NoBreachBeforePricesReachZero":
    case "NoBreachFromUniformMove":
      return "No uniform move reaches it";
    case "NoLinearExposure":
      return "No revalued positions";
    default:
      return VALUE_STATE_LABELS.unavailable;
  }
}

function treatmentLabel(treatment: string): string {
  switch (treatment) {
    case "Linear": return "Revalued";
    case "OptionNotModeled": return "Option, not revalued";
    case "ForeignCurrencyNotModeled": return "Other currency, not revalued";
    case "Unvalued": return "No reported value";
    default: return treatment;
  }
}

function money(value: number | null | undefined, currency: string | null | undefined): string {
  if (value == null) return VALUE_STATE_LABELS.unavailable;
  return currency?.trim() ? formatMoney(value, { currency }) : formatNumber(value, { maximumFractionDigits: 2 });
}
