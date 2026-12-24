import { useCallback, useEffect, useId, useRef, useState, type FormEvent } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { ChartCard, DivergingBars, divergingBarsHeight } from "@/components/charts";
import { FinancialValue } from "@/components/meridian/financial-value";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { AsOfText } from "@/components/ui/as-of-text";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Callout } from "@/components/ui/callout";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { ErrorNotice } from "@/components/ui/error-notice";
import { Input } from "@/components/ui/input";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { compareHoldingsScenarioSince, deleteHoldingsScenarioRecord, keepHoldingsScenario, listHoldingsScenarioRecords, readHoldingsScenarioRecord } from "@/lib/api/holdings-scenario.api";
import { formatAmountWithCode, formatNumber, formatPercent } from "@/lib/format";
import { choicesHrefForRecord } from "@/screens/portfolio-choices.form";
import { ScenarioResult } from "@/screens/portfolio-scenario-result";
import type {
  HoldingsScenario,
  HoldingsScenarioBreach,
  HoldingsScenarioDifference,
  HoldingsScenarioRecord,
  HoldingsScenarioRecordList,
  HoldingsScenarioRecordSummary,
  HoldingsScenarioRequest,
  HoldingsScenarioSince,
  HoldingsScenarioSinceRow
} from "@/types/holdings-scenario";

/** The assumptions in a few words, naming only what changes. */
export function describeAssumptions(request: HoldingsScenarioRequest): string {
  const signed = (value: number) => formatNumber(value, { signed: value !== 0, maximumFractionDigits: 2 });
  return [
    `Prices ${signed(request.priceChangePercent)}%`,
    ...request.symbolMoves.map(move => `${move.symbol} ${signed(move.priceChangePercent)}%`),
    ...(request.volatilityChangePoints !== 0 ? [`volatility ${signed(request.volatilityChangePoints)} points`] : []),
    ...(request.rateChangeBasisPoints !== 0 ? [`rates ${signed(request.rateChangeBasisPoints)} bp`] : []),
    ...(request.daysLater > 0 ? [`${request.daysLater} days later`] : []),
    ...(request.trades.length > 0 ? [`${request.trades.length} ${request.trades.length === 1 ? "trade" : "trades"} tried`] : [])
  ].join(", ");
}

const PARTS: { id: string; label: string; read: (difference: HoldingsScenarioDifference) => number; always?: boolean }[] = [
  { id: "holdings", label: "What you hold changed", read: part => part.fromHoldings, always: true },
  { id: "market", label: "Prices, volatility and time", read: part => part.fromMarket, always: true },
  { id: "both", label: "Both changing together", read: part => part.fromBoth },
  { id: "coverage", label: "Repriced at one time only", read: part => part.fromCoverage }
];

const ROW_STATUS: Record<HoldingsScenarioSinceRow["status"], string> = { held: "Held", opened: "Opened since", closed: "Closed since", coverage: "Not measured both times" };

function fall(breach: HoldingsScenarioBreach | null): string {
  if (!breach) return "Not measured";
  if (breach.status === "already-reached") return "Reached before prices move";
  return breach.status === "not-reached" ? "Not reached" : formatPercent(breach.priceChangePercent ?? 0, { maximumFractionDigits: 2, signed: true });
}

function Since({ since }: { since: HoldingsScenarioSince }) {
  const { currency, difference } = since;
  const money = (value: number | null, code = currency) => value === null ? "Not measured" : formatAmountWithCode(value, code, { signed: true });
  const quantity = (value: number) => formatNumber(value, { maximumFractionDigits: 8 });
  const parts = difference ? PARTS.filter(part => part.always || part.read(difference) !== 0) : [];
  const measures = [
    { id: "change", label: "Change in value", then: money(since.then?.change ?? null, since.currencyThen), now: money(since.now?.change ?? null) },
    ...(since.then?.ofPortfolio != null || since.now?.ofPortfolio != null ? [{
      id: "share", label: "As a share of portfolio value",
      then: since.then?.ofPortfolio == null ? "Not known" : formatPercent(since.then.ofPortfolio * 100, { maximumFractionDigits: 1 }),
      now: since.now?.ofPortfolio == null ? "Not known" : formatPercent(since.now.ofPortfolio * 100, { maximumFractionDigits: 1 })
    }] : []),
    ...(since.lossPercent !== null ? [{ id: "fall", label: `Fall that loses ${formatPercent(since.lossPercent, { maximumFractionDigits: 2 })}`, then: fall(since.fallThen), now: fall(since.fallNow) }] : [])
  ];
  return (
    <section aria-label={`${since.name} against today`} className="grid min-w-0 gap-4">
      <div role="status" className="space-y-1 rounded-md border p-3 text-sm">
        <p className="flex flex-wrap items-center gap-2">
          <Badge variant="outline">Hypothetical</Badge>
          {since.reproduced ? <Badge variant="success">Kept result reproduced</Badge> : <Badge variant="warning">Kept result not reproduced</Badge>}
          <span>{since.summary}</span>
        </p>
        <p className="text-xs text-muted-foreground">Assumptions: {describeAssumptions(since.assumptions)}. Compared <AsOfText value={since.asOf} />.</p>
      </div>
      {since.checks.length > 0 ? (
        <Callout tone="warning" title="Check these before relying on the figures">
          <ul className="list-disc space-y-1 pl-5">{since.checks.map(check => <li key={check}>{check}</li>)}</ul>
        </Callout>
      ) : null}
      <DenseDataTable ariaLabel="Kept holdings against today's" rows={measures} getRowId={row => row.id} emptyText="No figures."
        columns={[
          { id: "label", label: "Under the same assumptions", rowHeader: true, render: row => row.label },
          { id: "then", label: "Holdings then", numeric: true, render: row => row.then },
          { id: "now", label: "Holdings today", numeric: true, render: row => row.now }
        ]} />
      {difference ? (
        <ChartCard height={divergingBarsHeight(parts.length) + 24} title={`Why it changed by ${money(difference.total)}`} subtitle="The parts add up to the difference. A bar to the left makes today's result worse.">
          <DivergingBars ariaLabel="Parts of the difference" ariaDescription="What accounts for the difference between the kept result and today's."
            rows={parts.map(part => ({ id: part.id, label: part.label, values: [part.read(difference)], valueLabels: [formatNumber(part.read(difference), { minimumFractionDigits: 2, maximumFractionDigits: 2, signed: part.read(difference) !== 0 })] }))} />
        </ChartCard>
      ) : null}
      <DenseDataTable<HoldingsScenarioSinceRow> ariaLabel="Difference by holding" rows={since.rows} getRowId={row => row.symbol} emptyText="No holdings."
        columns={[
          { id: "symbol", label: "Symbol", rowHeader: true, render: row => row.symbol },
          { id: "quantity", label: "Quantity then and today", numeric: true, render: row => `${quantity(row.quantityThen)} → ${quantity(row.quantityNow)}` },
          { id: "then", label: "Change then", numeric: true, render: row => money(row.changeThen, since.currencyThen) },
          { id: "now", label: "Change today", numeric: true, render: row => money(row.changeNow) },
          { id: "difference", label: "Difference", numeric: true, render: row => money(row.difference?.total ?? null) },
          { id: "holdings", label: "From holdings", numeric: true, render: row => row.difference ? money(row.difference.fromHoldings) : "" },
          { id: "market", label: "From the market", numeric: true, render: row => row.difference ? money(row.difference.fromMarket) : "" },
          { id: "both", label: "From both", numeric: true, render: row => row.difference ? money(row.difference.fromBoth) : "" },
          { id: "status", label: "Status", render: row => row.reason ? <span><Badge variant="warning" className="mr-2">{ROW_STATUS[row.status]}</Badge>{row.reason}</span> : ROW_STATUS[row.status] }
        ]} />
      <TechnicalDetails label="How the difference is worked out">
        <ul className="list-disc space-y-1 pl-5 text-sm">{since.methodology.map(item => <li key={item}>{item}</li>)}</ul>
        <p className="mt-2 text-xs text-muted-foreground">Kept with {since.keptModelVersion}; compared with {since.modelVersion}.</p>
      </TechnicalDetails>
    </section>
  );
}

function KeptResult({ record }: { record: HoldingsScenarioRecord }) {
  return (
    <section aria-label={`${record.name} as kept`} className="grid min-w-0 gap-3">
      <Callout tone="info" title={`${record.name}, as kept`}>
        <p>Kept <AsOfText value={record.keptAt} /> by {record.keptBy}, from {record.source === "broker" ? "holdings a broker reported" : "this host's simulated book"}. Today&apos;s prices do not change it.</p>
        {record.note ? <p className="mt-1">{record.note}</p> : null}
      </Callout>
      <ScenarioResult scenario={record.result} />
    </section>
  );
}

type Opened = { kind: "record"; value: HoldingsScenarioRecord } | { kind: "since"; value: HoldingsScenarioSince };

/**
 * Keeps the scenario on screen and lists the ones kept for this account. Each can be reopened as it
 * was, compared with today's holdings, asked again, or used as the start of a comparison of trades.
 */
export function PortfolioKeptScenarios({ shown, latest, onReuse }: {
  shown: boolean;
  /** The scenario on screen, or null when there is none to keep. */
  latest: HoldingsScenario | null;
  onReuse: (assumptions: HoldingsScenarioRequest) => void;
}) {
  const [params] = useSearchParams();
  const fundAccountId = params.get("fundAccountId") ?? params.get("accountId");
  const [list, setList] = useState<HoldingsScenarioRecordList | null>(null);
  const [listError, setListError] = useState<unknown>(null);
  const [opened, setOpened] = useState<Opened | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [name, setName] = useState("");
  const [note, setNote] = useState("");
  const titleId = useId();
  const descriptionId = useId();
  const [doomed, setDoomed] = useState<HoldingsScenarioRecordSummary | null>(null);
  // Starting another action would cancel one that changes what is kept, and hide how it ended.
  const locked = busy === "keep" || busy === "delete";
  const listing = useRef<AbortController | null>(null);
  const action = useRef<AbortController | null>(null);

  const load = useCallback(() => {
    listing.current?.abort();
    const controller = new AbortController();
    listing.current = controller;
    setListError(null);
    listHoldingsScenarioRecords(fundAccountId, { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) setList(value); })
      .catch(cause => { if (!controller.signal.aborted) setListError(cause); });
  }, [fundAccountId]);

  // Records of one account must not stay on screen under another.
  useEffect(() => {
    setList(null);
    setListError(null);
    setOpened(null);
    setDoomed(null);
    setError(null);
    setBusy(null);
    return () => {
      listing.current?.abort();
      action.current?.abort();
    };
  }, [fundAccountId]);
  useEffect(() => {
    if (shown) load();
  }, [load, shown]);

  function run<T>(key: string, send: (options: { signal: AbortSignal }) => Promise<T>, done: (value: T) => void) {
    action.current?.abort();
    const controller = new AbortController();
    action.current = controller;
    setBusy(key);
    setError(null);
    send({ signal: controller.signal })
      .then(value => {
        if (controller.signal.aborted) return;
        setBusy(null);
        done(value);
      })
      .catch(cause => {
        if (controller.signal.aborted) return;
        setBusy(null);
        setOpened(null);
        setError(cause);
      });
  }

  function keep(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!latest || !name.trim()) return;
    run("keep", options => keepHoldingsScenario({ scenario: latest.assumptions, name: name.trim(), note: note.trim() || null }, fundAccountId, options), value => {
      setOpened({ kind: "record", value });
      setName("");
      setNote("");
      load();
    });
  }

  const open = (row: HoldingsScenarioRecordSummary) =>
    run(`open:${row.recordId}`, options => readHoldingsScenarioRecord(row.recordId, fundAccountId, options), value => setOpened({ kind: "record", value }));
  const compare = (row: HoldingsScenarioRecordSummary) =>
    run(`since:${row.recordId}`, options => compareHoldingsScenarioSince(row.recordId, fundAccountId, options), value => setOpened({ kind: "since", value }));

  function remove(row: HoldingsScenarioRecordSummary) {
    setDoomed(null);
    run("delete", options => deleteHoldingsScenarioRecord(row.recordId, fundAccountId, options), () => {
      setOpened(current => current?.value.recordId === row.recordId ? null : current);
      load();
    });
  }

  return (
    <section aria-label="Kept scenarios" className="grid min-w-0 gap-3 border-t pt-4">
      <h3 className="text-sm font-semibold">Kept scenarios</h3>
      {latest?.current ? (
        <form aria-label="Keep this scenario" onSubmit={keep} className="grid items-end gap-3 sm:grid-cols-[1fr_2fr_auto]">
          <label className="grid gap-1 text-sm">Name<Input value={name} maxLength={80} autoComplete="off" onChange={event => setName(event.target.value)} /></label>
          <label className="grid gap-1 text-sm">Why you are keeping it (optional)<Input value={note} maxLength={500} autoComplete="off" onChange={event => setNote(event.target.value)} /></label>
          <Button type="submit" size="sm" variant="outline" busy={busy === "keep"} busyLabel="Keeping…" disabled={!name.trim()}>Keep this scenario</Button>
          <p className="text-xs text-muted-foreground sm:col-span-3">Prices are read again when you keep it, so the kept figures can differ slightly from those above. The holdings and prices used are kept with it. It cannot be changed later, only deleted.</p>
        </form>
      ) : null}
      {listError ? <ErrorNotice error={listError} title="Kept scenarios could not be listed." onRetry={load} /> : null}
      {list ? (
        <>
          <DenseDataTable<HoldingsScenarioRecordSummary> ariaLabel="Kept scenarios" rows={list.records} getRowId={row => row.recordId}
            emptyText="None kept for this account yet. Reprice holdings, then keep the result to see later what changed."
            columns={[
              { id: "name", label: "Name", rowHeader: true, render: row => <>{row.name}{row.note ? <span className="block text-xs font-normal text-muted-foreground">{row.note}</span> : null}</> },
              { id: "kept", label: "Kept", render: row => <><AsOfText value={row.keptAt} /><span className="block text-xs text-muted-foreground">{row.source === "broker" ? "Broker holdings" : "Simulated book"}</span></> },
              { id: "assumptions", label: "Assumptions", render: row => describeAssumptions(row.assumptions) },
              { id: "change", label: "Change in value", numeric: true, render: row => (
                <>{row.change === null ? "Not measured" : <FinancialValue value={row.change} currency={row.currency ?? undefined} decimals={2} signed condition="estimated" reason="Hypothetical, as kept." />}
                  {row.leftOut > 0 ? <span className="block text-xs text-muted-foreground">{row.leftOut} left out</span> : null}</>
              ) },
              { id: "actions", label: "", srLabel: "Actions", render: row => (
                <div className="flex flex-wrap gap-2">
                  <Button type="button" size="sm" variant="outline" aria-label={`Open ${row.name}`} busy={busy === `open:${row.recordId}`} busyLabel="Opening…" disabled={locked} onClick={() => open(row)}>Open</Button>
                  <Button type="button" size="sm" variant="outline" aria-label={`Compare ${row.name} with today`} busy={busy === `since:${row.recordId}`} busyLabel="Comparing…" disabled={locked} onClick={() => compare(row)}>Compare with today</Button>
                  <Button type="button" size="sm" variant="ghost" aria-label={`Run ${row.name} on today's holdings`} onClick={() => onReuse(row.assumptions)}>Run again</Button>
                  <Button asChild size="sm" variant="ghost"><Link to={choicesHrefForRecord(row, fundAccountId)} aria-label={`Try trades on ${row.name}`}>Try trades</Link></Button>
                  <Button type="button" size="sm" variant="ghost" aria-label={`Delete ${row.name}`} disabled={locked} onClick={() => setDoomed(row)}>Delete</Button>
                </div>
              ) }
            ]} />
          {list.unreadable > 0 || list.notShown > 0 ? (
            <p className="text-sm text-muted-foreground">
              {list.unreadable > 0 ? `${list.unreadable} kept ${list.unreadable === 1 ? "file" : "files"} could not be read. ` : ""}
              {list.notShown > 0 ? `${list.notShown} older ${list.notShown === 1 ? "one is" : "ones are"} not listed.` : ""}
            </p>
          ) : null}
        </>
      ) : null}
      {error ? <ErrorNotice error={error} title="That did not work." /> : null}
      <Dialog open={doomed !== null} onOpenChange={next => { if (!next) setDoomed(null); }}>
        {doomed ? (
          <DialogContent className="max-w-md" aria-labelledby={titleId} aria-describedby={descriptionId}>
            <DialogHeader>
              <DialogTitle id={titleId}>Delete {doomed.name}?</DialogTitle>
              <DialogDescription id={descriptionId}>
                It is deleted for everyone who can view this portfolio, with the holdings and prices kept in it. This cannot be undone. Your actual holdings are not affected.
              </DialogDescription>
            </DialogHeader>
            <div className="mt-4 flex justify-end gap-2">
              <Button type="button" variant="outline" onClick={() => setDoomed(null)}>Cancel</Button>
              <Button type="button" variant="destructive" onClick={() => remove(doomed)}>Delete for good</Button>
            </div>
          </DialogContent>
        ) : null}
      </Dialog>
      {opened?.kind === "record" ? <KeptResult record={opened.value} /> : null}
      {opened?.kind === "since" ? <Since since={opened.value} /> : null}
    </section>
  );
}
