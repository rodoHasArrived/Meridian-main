import type { FormEvent } from "react";
import { Columns3, Plus, X } from "lucide-react";
import { ValueHeatmap } from "@/components/charts";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { AsOfText } from "@/components/ui/as-of-text";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ErrorNotice } from "@/components/ui/error-notice";
import { Input } from "@/components/ui/input";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { useAddressedStudy } from "@/hooks/use-addressed-study";
import { compareHoldingsChoices } from "@/lib/api/holdings-scenario.api";
import { formatAmountWithCode, formatNumber, formatPercent } from "@/lib/format";
import {
  EMPTY_CHOICES_FORM,
  EMPTY_CONDITION,
  MAXIMUM_CHOICES,
  MAXIMUM_CONDITIONS,
  PORTFOLIO_CHOICES_SECTION_ID,
  parseChoicesForm,
  readChoicesForm,
  writeChoicesForm,
  type ChoiceForm,
  type ConditionForm
} from "@/screens/portfolio-choices.form";
import type { HoldingsChoiceResult, HoldingsChoices } from "@/types/holdings-choices";

const STUDY = {
  empty: EMPTY_CHOICES_FORM,
  read: readChoicesForm,
  write: writeChoicesForm,
  parse: parseChoicesForm,
  send: compareHoldingsChoices
};

const CONDITION_COLUMNS: { key: keyof ConditionForm; label: string; wide?: boolean; placeholder?: string }[] = [
  { key: "name", label: "Condition", wide: true },
  { key: "price", label: "Prices (%)" },
  { key: "volatility", label: "Option volatility (points)" },
  { key: "rate", label: "Interest rate (basis points)" },
  { key: "days", label: "Days that pass" },
  { key: "symbols", label: "Symbols that move differently", wide: true, placeholder: "AAPL -40" }
];

/** How a choice's outcomes compare with doing nothing, counted and not judged. */
export function againstNothing(choice: HoldingsChoiceResult, nothing: HoldingsChoiceResult): string {
  if (!choice.changes || !nothing.changes) return "Not measured";
  const differences = choice.changes.map((change, index) => change - nothing.changes![index]);
  const better = differences.filter(value => value >= 0.01).length;
  const worse = differences.filter(value => value <= -0.01).length;
  if (better === 0 && worse === 0) return "The same in every condition";
  return [better > 0 ? `Better in ${better}` : "", worse > 0 ? `Worse in ${worse}` : ""].filter(Boolean).join(", ") + ` of ${differences.length}`;
}

function Result({ result }: { result: HoldingsChoices }) {
  const { doingNothing: nothing, currency, assumptions } = result;
  const money = (value: number | null, signed = false) => value === null ? "Not stated" : formatAmountWithCode(value, currency, { signed });
  const whole = (value: number) => formatNumber(value, { maximumFractionDigits: 0, signed: value !== 0 });
  const columns = nothing ? [nothing, ...result.choices] : [];
  return (
    <section aria-label="Comparison result" className="grid min-w-0 gap-4">
      <div role="status" className="space-y-1 rounded-md border p-3 text-sm">
        <p className="flex flex-wrap items-center gap-2">
          <Badge variant="outline">Hypothetical</Badge>
          {result.status === "unavailable" ? <Badge variant="warning">No figure</Badge> : null}
          {result.status === "partial" ? <Badge variant="warning">{result.leftOut.length} left out</Badge> : null}
          <span>{result.summary}</span>
        </p>
        <p className="text-xs text-muted-foreground">
          {result.recordId ? "Starts from the kept holdings and prices of " : "Starts from today's holdings, read "}<AsOfText value={result.startedFrom} />.
          {result.pricesFrom && result.pricesTo ? <> Prices observed <AsOfText value={result.pricesFrom} />{result.pricesFrom === result.pricesTo ? null : <> to <AsOfText value={result.pricesTo} /></>}.</>
            : nothing ? " The source does not say when every price was observed." : null}
        </p>
      </div>
      {result.leftOut.length > 0 ? (
        <Callout tone="warning" title="The figures say nothing about these holdings">
          <ul className="list-disc space-y-1 pl-5">{result.leftOut.map((item, index) => <li key={`${item.symbol}:${index}`}><strong>{item.symbol}</strong>: {item.reason}</li>)}</ul>
        </Callout>
      ) : null}
      {result.checks.length > 0 ? (
        <Callout tone="warning" title="Check these before relying on the figures">
          <ul className="list-disc space-y-1 pl-5">{result.checks.map(check => <li key={check}>{check}</li>)}</ul>
        </Callout>
      ) : null}
      {nothing ? (
        <>
          <section aria-label="Change in value by condition" className="space-y-2">
            <h4 className="text-sm font-semibold">Change in value{currency ? ` (${currency})` : ""}</h4>
            <ValueHeatmap ariaLabel="Change in value by condition and choice" rowTitle="Condition" columnTitle="choice" scale="diverging" valueFmt={whole} emptyText="Not measured"
              rowLabels={assumptions.conditions.map(condition => condition.name)} columnLabels={columns.map(column => column.name)}
              cells={assumptions.conditions.map((_, index) => columns.map(column => column.changes === null ? null : { value: column.changes[index], text: whole(column.changes[index]) }))} />
          </section>
          <DenseDataTable<HoldingsChoiceResult>
            ariaLabel="What each choice takes" rows={columns} getRowId={row => row.name} emptyText="No choices."
            columns={[
              { id: "name", label: "Choice", rowHeader: true, render: row => (
                <>{row.name}<span className="block text-xs font-normal text-muted-foreground">{row === nothing ? "Holdings as they are" : row.trades.map(trade => `${trade.symbol} ${formatNumber(trade.quantity, { maximumFractionDigits: 8, signed: true })}`).join(", ")}</span></>
              ) },
              { id: "worst", label: "Largest loss", numeric: true, render: row => row.changes === null ? "Not measured" : row.worstCondition === null ? "None in these conditions" : (
                <>{money(row.changes[row.worstCondition], true)}<span className="block text-xs text-muted-foreground">
                  {row.ofPortfolio ? `${formatPercent(row.ofPortfolio[row.worstCondition] * 100, { maximumFractionDigits: 1 })} of portfolio value, ` : ""}{assumptions.conditions[row.worstCondition].name}
                </span></>
              ) },
              { id: "against", label: "Against doing nothing", render: row => row === nothing ? "" : row.unavailable ?? againstNothing(row, nothing) },
              { id: "cash", label: "Cash in or out", numeric: true, render: row => row.cashChange === null ? "Not measured" : money(row.cashChange, true) },
              { id: "after", label: "Cash after", numeric: true, render: row => row.changes === null ? "Not measured" : (
                <>{money(row.cashAfter)}{row.cashAfter !== null && row.cashAfter < 0 ? <Badge variant="warning" className="ml-2">Borrowed</Badge> : null}</>
              ) }
            ]} />
        </>
      ) : null}
      {result.methodology.length > 0 ? (
        <TechnicalDetails label="How this is worked out, and what it leaves out">
          <ul className="list-disc space-y-1 pl-5 text-sm">{[...result.methodology, ...result.limitations].map(item => <li key={item}>{item}</li>)}</ul>
          {result.inputDigest ? <p className="mt-2 break-all text-xs text-muted-foreground">Inputs SHA-256 {result.inputDigest} ({result.modelVersion}).</p> : null}
        </TechnicalDetails>
      ) : null}
    </section>
  );
}

/**
 * Puts several sets of trades through the same conditions, beside doing nothing: what each would
 * lose or gain, and the cash it would take. It ranks nothing and creates no order. It starts from
 * today's holdings, or from a kept scenario's when opened from one.
 */
export function PortfolioChoicesPanel({ shown = true }: { shown?: boolean }) {
  const { form, setForm, problems, busy, error, result, start, edited } = useAddressedStudy(STUDY, shown);

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    start(form);
  }

  const setCondition = (index: number, change: Partial<ConditionForm>) =>
    setForm(current => ({ ...current, conditions: current.conditions.map((item, at) => at === index ? { ...item, ...change } : item) }));
  const setChoice = (index: number, change: Partial<ChoiceForm>) =>
    setForm(current => ({ ...current, choices: current.choices.map((item, at) => at === index ? { ...item, ...change } : item) }));

  return (
    <Card id={PORTFOLIO_CHOICES_SECTION_ID} className="panel-surface min-w-0 scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <Columns3 className="h-4 w-4 text-primary" aria-hidden="true" />
          Trades side by side
        </CardTitle>
        <CardDescription>
          Put up to {MAXIMUM_CHOICES} sets of trades through the same conditions and see how each would do against changing nothing, and the
          cash it would take. The conditions are a starting point to edit, not a forecast. Nothing is ordered or saved.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <form aria-label="Comparison inputs" onSubmit={submit} className="space-y-4">
          {form.recordId ? (
            <Callout tone="info" title="Starting from a kept scenario">
              <p>These figures use the holdings and prices kept then. Only symbols held then, or in the trades kept with it, can be tried.</p>
              <Button type="button" size="sm" variant="outline" className="mt-2" onClick={() => setForm(current => ({ ...current, recordId: "" }))}>Use today&apos;s holdings instead</Button>
            </Callout>
          ) : null}
          <fieldset className="space-y-2">
            <legend className="text-sm font-semibold">Conditions</legend>
            {form.conditions.map((condition, index) => (
              <div key={index} role="group" aria-label={`Condition ${index + 1}`} className="grid items-end gap-2 sm:grid-cols-2 lg:grid-cols-[2fr_1fr_1fr_1fr_1fr_2fr_auto]">
                {CONDITION_COLUMNS.map(column => (
                  <label key={column.key} className="grid gap-1 text-xs">
                    {column.label}
                    <Input value={condition[column.key]} placeholder={column.placeholder} autoComplete="off" onChange={event => setCondition(index, { [column.key]: event.target.value })} />
                  </label>
                ))}
                <Button type="button" size="sm" variant="ghost" aria-label={`Remove condition ${index + 1}`} disabled={form.conditions.length === 1}
                  onClick={() => setForm(current => ({ ...current, conditions: current.conditions.filter((_, at) => at !== index) }))}><X className="h-4 w-4" aria-hidden="true" /></Button>
              </div>
            ))}
            <Button type="button" size="sm" variant="outline" disabled={form.conditions.length >= MAXIMUM_CONDITIONS}
              onClick={() => setForm(current => ({ ...current, conditions: [...current.conditions, EMPTY_CONDITION] }))}><Plus className="mr-1 h-4 w-4" aria-hidden="true" />Add a condition</Button>
          </fieldset>
          <fieldset className="space-y-2">
            <legend className="text-sm font-semibold">Trades to compare</legend>
            {form.choices.map((choice, index) => (
              <div key={index} role="group" aria-label={`Choice ${index + 1}`} className="grid items-end gap-2 sm:grid-cols-[1fr_3fr_auto]">
                <label className="grid gap-1 text-xs">Name<Input value={choice.name} autoComplete="off" onChange={event => setChoice(index, { name: event.target.value })} /></label>
                <label className="grid gap-1 text-xs">Symbol and quantity, minus to sell
                  <Input value={choice.trades} placeholder="AAPL -50, SPY270618P00500000 2" autoComplete="off" onChange={event => setChoice(index, { trades: event.target.value })} />
                </label>
                <Button type="button" size="sm" variant="ghost" aria-label={`Remove choice ${index + 1}`}
                  onClick={() => setForm(current => ({ ...current, choices: current.choices.filter((_, at) => at !== index) }))}><X className="h-4 w-4" aria-hidden="true" /></Button>
              </div>
            ))}
            <Button type="button" size="sm" variant="outline" disabled={form.choices.length >= MAXIMUM_CHOICES}
              onClick={() => setForm(current => ({ ...current, choices: [...current.choices, { name: `Choice ${current.choices.length + 1}`, trades: "" }] }))}><Plus className="mr-1 h-4 w-4" aria-hidden="true" />Add a choice</Button>
          </fieldset>
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            <label className="grid gap-1 text-sm">Interest rate for options now (%)<Input value={form.optionRate} autoComplete="off" onChange={event => setForm(current => ({ ...current, optionRate: event.target.value }))} /></label>
            <label className="grid gap-1 text-sm">Dividend yield for options (%)<Input value={form.dividendYield} autoComplete="off" onChange={event => setForm(current => ({ ...current, dividendYield: event.target.value }))} /></label>
          </div>
          <div className="flex flex-wrap items-center gap-3">
            <Button type="submit" size="sm" busy={busy} busyLabel="Comparing…">Compare</Button>
            {edited ? <p role="status" className="text-sm text-muted-foreground">The figures below are from the previous inputs.</p> : null}
          </div>
        </form>
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before comparing" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}
        {error ? <ErrorNotice error={error} title="The comparison could not run." onRetry={() => start(form)} /> : null}
        {result ? <Result result={result.value} /> : null}
      </CardContent>
    </Card>
  );
}
