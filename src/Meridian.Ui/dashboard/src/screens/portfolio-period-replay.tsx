import type { FormEvent } from "react";
import { History } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { ErrorNotice } from "@/components/ui/error-notice";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { replayHoldingsPeriod } from "@/lib/api/holdings-period-replay.api";
import { formatNumber } from "@/lib/format";
import { PortfolioKeptReplays } from "@/screens/portfolio-kept-replays";
import { ReplayResult } from "@/screens/portfolio-period-replay-result";
import { BASIS_CHOICE_LABELS } from "@/screens/portfolio-price-basis";
import { PRICE_BASIS_CHOICES } from "@/screens/portfolio-loss-study.form";
import {
  EMPTY_PERIOD_REPLAY_FORM,
  KNOWN_PERIODS,
  PORTFOLIO_PERIOD_REPLAY_SECTION_ID,
  SEARCH_CHOICES,
  STRETCH_CHOICES,
  parsePeriodReplayForm,
  periodChoice,
  periodReplayFormFor,
  readPeriodReplayForm,
  withPeriodChoice,
  writePeriodReplayForm,
  type PeriodReplayForm
} from "@/screens/portfolio-period-replay.form";
import { useAddressedStudy } from "@/hooks/use-addressed-study";

const PERIOD_REPLAY = {
  empty: EMPTY_PERIOD_REPLAY_FORM,
  read: readPeriodReplayForm,
  write: writePeriodReplayForm,
  parse: parsePeriodReplayForm,
  send: replayHoldingsPeriod
};

/**
 * Carries the current holdings, options included, through a past period's price moves: where they
 * would end, how low they would go first, and which holdings caused it. It can also find the stretch
 * of stored history that would have cost these holdings the most. It creates no
 * order. The inputs live in the address, so a replay reopens on today's holdings; a kept one reopens as it was.
 */
export function PortfolioPeriodReplayPanel({ shown = true }: { shown?: boolean }) {
  const { form, setForm, problems, busy, error, result, start, edited } = useAddressedStudy(PERIOD_REPLAY, shown);

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    start(form);
  }

  const set = (key: keyof PeriodReplayForm) => (event: { target: { value: string } }) =>
    setForm(current => ({ ...current, [key]: event.target.value }));
  const sources = [...new Set([...(result?.value.holdings.filter(row => row.storedSources.length > 1).flatMap(row => row.storedSources) ?? []), ...(form.barSource ? [form.barSource] : [])])].sort();

  return (
    <Card id={PORTFOLIO_PERIOD_REPLAY_SECTION_ID} className="panel-surface min-w-0 scroll-mt-6">
      <CardHeader>
        <CardTitle className="flex items-center gap-2 text-base">
          <History className="h-4 w-4 text-primary" aria-hidden="true" />
          Replay a past period
        </CardTitle>
        <CardDescription>
          See what your current holdings, options included, would do if a past period happened again: how low they would go, where they would end,
          and which stretch of stored history would have cost them the most. Nothing is ordered, and a result is saved only if you keep it.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-4">
        <form aria-label="Period replay inputs" onSubmit={submit} className="space-y-3">
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            <label className="grid gap-1 text-sm">
              Period
              <Select value={periodChoice(form)} onChange={event => setForm(current => withPeriodChoice(current, event.target.value))}>
                <option value="worst">Find the costliest stretch</option>
                {KNOWN_PERIODS.map(period => <option key={period.id} value={period.id}>{period.label}</option>)}
                <option value="dates">Two dates I choose</option>
              </Select>
            </label>
            {form.mode === "worst" ? (
              <>
                <label className="grid gap-1 text-sm">
                  Length of the stretch
                  <Select value={form.stretch} onChange={set("stretch")}>
                    {STRETCH_CHOICES.map(choice => <option key={choice.value} value={choice.value}>{choice.label}</option>)}
                  </Select>
                </label>
                <label className="grid gap-1 text-sm">
                  Past days to look through
                  <Select value={form.search} onChange={set("search")}>
                    {SEARCH_CHOICES.map(value => <option key={value} value={value}>{formatNumber(Number(value))}</option>)}
                  </Select>
                </label>
              </>
            ) : (
              <>
                <label className="grid gap-1 text-sm">First date<Input type="date" value={form.from} onChange={set("from")} /></label>
                <label className="grid gap-1 text-sm">Last date<Input type="date" value={form.to} onChange={set("to")} /></label>
              </>
            )}
            <label className="grid gap-1 text-sm">
              Closing prices
              <Select value={form.priceBasis} onChange={set("priceBasis")}>
                {PRICE_BASIS_CHOICES.map(value => <option key={value} value={value}>{BASIS_CHOICE_LABELS[value]}</option>)}
              </Select>
            </label>
            <label className="grid gap-1 text-sm">Option volatility change (points)<Input value={form.volatility} onChange={set("volatility")} autoComplete="off" /></label>
            <label className="grid gap-1 text-sm">Interest rate for options now (%)<Input value={form.optionRate} onChange={set("optionRate")} autoComplete="off" /></label>
            <label className="grid gap-1 text-sm">Dividend yield for options (%)<Input value={form.dividendYield} onChange={set("dividendYield")} autoComplete="off" /></label>
            {sources.length > 0 ? (
              <label className="grid gap-1 text-sm">
                Provider, where several are stored
                <Select value={form.barSource} onChange={set("barSource")}>
                  <option value="">Choose a provider</option>
                  {sources.map(source => <option key={source} value={source}>{source}</option>)}
                </Select>
              </label>
            ) : null}
          </div>
          <div className="grid gap-3 lg:grid-cols-2">
            <label className="grid gap-1 text-sm">
              Stand-ins for missing history (optional): symbol, then the one it moves like
              <Input value={form.standIns} onChange={set("standIns")} placeholder="ABNB QQQ, SPX SPY" autoComplete="off" />
            </label>
            <label className="grid gap-1 text-sm">
              Trades to try (optional): symbol and quantity, minus to sell
              <Input value={form.trades} onChange={set("trades")} placeholder="AAPL -50, SPY270618P00500000 2" autoComplete="off" />
            </label>
          </div>
          {form.mode === "dates" && !["worst", "dates"].includes(periodChoice(form))
            ? <p className="text-xs text-muted-foreground">These dates are the S&amp;P 500&apos;s closing high and the low that followed. Your holdings may have turned on other days.</p> : null}
          <div className="flex flex-wrap items-center gap-3">
            <Button type="submit" size="sm" busy={busy} busyLabel="Replaying price history…">Replay holdings</Button>
            {edited ? <p role="status" className="text-sm text-muted-foreground">The figures below are from the previous inputs.</p> : null}
          </div>
        </form>
        {problems.length > 0 ? (
          <ul role="alert" aria-label="Fix before replaying" className="list-disc space-y-1 pl-5 text-sm text-destructive">
            {problems.map(problem => <li key={problem}>{problem}</li>)}
          </ul>
        ) : null}
        {error ? <ErrorNotice error={error} title="The replay could not run." onRetry={() => start(form)} /> : null}
        {result ? (
          <ReplayResult replay={result.value} live={{
            form: result.form, busy, onReplay: stretch => start({ ...result.form, mode: "dates", from: stretch.from, to: stretch.to })
          }} />
        ) : null}
        <PortfolioKeptReplays shown={shown} latest={result?.value ?? null} onReuse={assumptions => start(periodReplayFormFor(assumptions))} />
      </CardContent>
    </Card>
  );
}
