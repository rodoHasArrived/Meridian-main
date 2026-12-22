import { TableWorkbench } from "@/components/meridian/table-workbench";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { formatMoney, formatNumber, formatPercent, VALUE_STATE_LABELS } from "@/lib/format";
import { formatDateTimeLabel } from "@/screens/accounting-screen.formatting";
import { cureLabel } from "@/screens/margin-control-center-screen.stress-proposals";
import type { MarginStressAccountResult, MarginStressRun } from "@/types";

export interface ResultRow {
  scenario: string;
  account: MarginStressAccountResult;
}

export function StressResults({ run, selected, onSelect }: { run: MarginStressRun; selected: ResultRow | null; onSelect: (row: ResultRow) => void }) {
  const rows: ResultRow[] = run.scenarios.flatMap((scenario) => scenario.accounts.map((account) => ({ scenario: scenario.scenario.name, account })));
  return (
    <section className="flex flex-col gap-3" aria-label="Stress results">
      <div className="rounded-sm border border-amber-300/70 bg-amber-50 p-3 text-xs leading-5 text-amber-950">
        {run.authorityNote}{" "}
        <span className="font-medium">Run</span> {run.runId} · model {run.modelId} v{run.modelVersion} · {formatDateTimeLabel(run.executedAtUtc)}
        {run.retained ? " · retained" : " · not retained"}
        {run.sourceRunId ? <p>Frozen baseline source run: <span className="font-mono">{run.sourceRunId}</span></p> : <p>Baseline source: latest account evidence available when this run executed.</p>}
      </div>

      <details className="text-xs">
        <summary className="cursor-pointer font-medium">Baseline evidence used in this run</summary>
        {run.baselines.map((baseline) => <div className="mt-2 break-all" key={JSON.stringify([baseline.providerId, baseline.accountId])}>
          <p className="font-medium">{baseline.providerId} · {baseline.accountId} · {baseline.currency || "Currency not reported"} · observed {formatDateTimeLabel(baseline.asOf)}</p>
          <p>Evidence: {baseline.evidencePath}</p>
          <p>Baseline fingerprint: <span className="font-mono">{baseline.fingerprint}</span></p>
        </div>)}
      </details>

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
            { id: "account", label: "Account", exportValue: (row) => `${row.account.providerId}/${row.account.accountId}`, render: (row) => <Button type="button" variant="ghost" size="sm" className="h-auto min-h-0 justify-start px-0 py-0 text-left font-normal underline-offset-2 hover:underline" onClick={() => onSelect(row)}>{row.account.providerId} · {row.account.accountId}</Button> },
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
          sourceDescription="Modeled results for every account included in this run under each scenario, all against the same captured baselines. Money stays in each account's reporting currency."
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
            <span className="relative h-3 rounded-sm bg-muted" aria-hidden="true">
              {row.account.baselineModeledHeadroom != null ? <span className="absolute inset-y-0 left-0 rounded-sm bg-muted-foreground/30" style={{ width: `${Math.max(0, row.account.baselineModeledHeadroom) / scale * 100}%` }} /> : null}
              {stressed != null ? <span className={stressed < 0 ? "absolute inset-y-0.5 left-0 rounded-sm bg-destructive" : "absolute inset-y-0.5 left-0 rounded-sm bg-primary"} style={{ width: `${Math.abs(stressed) / scale * 100}%` }} /> : null}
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
      <p className="text-xs text-muted-foreground">Source: the broker statement frozen into this run{baseline ? `, as of ${formatDateTimeLabel(baseline.asOf)}` : ""}, revalued under the scenario.</p>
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
