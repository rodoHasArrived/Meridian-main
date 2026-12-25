import type { FormEvent } from "react";
import { Waypoints } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ErrorNotice } from "@/components/ui/error-notice";
import { Input } from "@/components/ui/input";
import { evaluateHoldingsScenario } from "@/lib/api/holdings-scenario.api";
import { PortfolioKeptScenarios } from "@/screens/portfolio-kept-scenarios";
import { ScenarioResult } from "@/screens/portfolio-scenario-result";
import {
  EMPTY_SCENARIO_FORM,
  PORTFOLIO_SCENARIO_SECTION_ID,
  parseScenarioForm,
  readScenarioForm,
  scenarioFormFor,
  writeScenarioForm,
  type ScenarioForm
} from "@/screens/portfolio-scenario.form";
import { useAddressedStudy } from "@/hooks/use-addressed-study";

const SCENARIO = {
  empty: EMPTY_SCENARIO_FORM,
  read: readScenarioForm,
  write: writeScenarioForm,
  parse: parseScenarioForm,
  send: evaluateHoldingsScenario
};

const NUMBER_FIELDS: { key: keyof ScenarioForm; label: string; placeholder?: string }[] = [
  { key: "price", label: "Price change (%)" },
  { key: "volatility", label: "Option volatility change (points)" },
  { key: "days", label: "Days that pass" },
  { key: "rate", label: "Interest rate change (basis points)" },
  { key: "optionRate", label: "Interest rate for options now (%)" },
  { key: "dividendYield", label: "Dividend yield for options (%)" },
  { key: "lossLimit", label: "Loss to look for (% of portfolio)", placeholder: "Optional" }
];

/**
 * Reprices the current holdings, options included, under conditions the operator chooses: what
 * changes, why, how it varies, what would reach a chosen loss, and what a trade would do to it. It
 * creates no order. The inputs live in the address, so a scenario reopens on today's holdings; one
 * that is kept reopens as it was.
 */
export function PortfolioScenarioPanel({ shown = true }: { shown?: boolean }) {
  const { form, setForm, problems, busy, error, result, start, edited } = useAddressedStudy(SCENARIO, shown);

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    start(form);
  }

  const set = (key: keyof ScenarioForm) => (event: { target: { value: string } }) =>
    setForm(current => ({ ...current, [key]: event.target.value }));

  return (
    <Card id={PORTFOLIO_SCENARIO_SECTION_ID} className="panel-surface min-w-0 scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <Waypoints className="h-4 w-4 text-primary" aria-hidden="true" />
          What if the market moves
        </CardTitle>
        <CardDescription>
          See what your current holdings, options included, would gain or lose if prices, volatility or interest rates changed,
          what fall would reach a loss you choose, and how a trade or hedge would change it. Nothing is ordered, and a result is saved only if you keep it.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <form aria-label="Scenario inputs" onSubmit={submit} className="space-y-3">
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            {NUMBER_FIELDS.map(field => (
              <label key={field.key} className="grid gap-1 text-sm">
                {field.label}
                <Input value={form[field.key]} onChange={set(field.key)} placeholder={field.placeholder} autoComplete="off" />
              </label>
            ))}
          </div>
          <div className="grid gap-3 lg:grid-cols-2">
            <label className="grid gap-1 text-sm">
              Symbols that move differently (optional): symbol and % change
              <Input value={form.symbols} onChange={set("symbols")} placeholder="AAPL -40, MSFT -10" autoComplete="off" />
            </label>
            <label className="grid gap-1 text-sm">
              Trades to try (optional): symbol and quantity, minus to sell
              <Input value={form.trades} onChange={set("trades")} placeholder="AAPL -50, SPY270618P00500000 2" autoComplete="off" />
            </label>
          </div>
          <div className="flex flex-wrap items-center gap-3">
            <Button type="submit" size="sm" busy={busy} busyLabel="Repricing holdings…">Reprice holdings</Button>
            {edited ? <p role="status" className="text-sm text-muted-foreground">The figures below are from the previous inputs.</p> : null}
          </div>
        </form>
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before repricing" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}
        {error ? <ErrorNotice error={error} title="The scenario could not run." onRetry={() => start(form)} /> : null}
        {result ? <ScenarioResult scenario={result.value} /> : null}
        <PortfolioKeptScenarios shown={shown} latest={result?.value ?? null} onReuse={assumptions => start(scenarioFormFor(assumptions))} />
      </CardContent>
    </Card>
  );
}
