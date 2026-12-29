import { useCallback, useEffect, useId, useRef, useState, type FormEvent, type ReactNode } from "react";
import { useSearchParams } from "react-router-dom";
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
import { formatAmountWithCode, formatNumber, formatPercent } from "@/lib/format";
import type { HoldingsScenarioDifference, HoldingsScenarioSinceRow, HoldingsScenarioSource } from "@/types/holdings-scenario";

const PARTS: { id: string; label: string; read: (difference: HoldingsScenarioDifference) => number; always?: boolean }[] = [
  { id: "holdings", label: "What you hold changed", read: part => part.fromHoldings, always: true },
  { id: "market", label: "Prices, volatility and time", read: part => part.fromMarket, always: true },
  { id: "both", label: "Both changing together", read: part => part.fromBoth },
  { id: "coverage", label: "Repriced at one time only", read: part => part.fromCoverage }
];

const ROW_STATUS: Record<HoldingsScenarioSinceRow["status"], string> = { held: "Held", opened: "Opened since", closed: "Closed since", coverage: "Not measured both times" };

/** What every comparison of a kept study with today carries. */
export interface KeptComparison {
  recordId: string;
  name: string;
  asOf: string;
  summary: string;
  modelVersion: string;
  keptModelVersion: string;
  reproduced: boolean;
  currencyThen: string | null;
  currency: string | null;
  difference: HoldingsScenarioDifference | null;
  rows: HoldingsScenarioSinceRow[];
  checks: string[];
  methodology: string[];
}

export interface ComparedMeasure {
  id: string;
  label: string;
  then: string;
  now: string;
}

/** An amount in a comparison; one that was not measured never reads as zero. */
export const comparedAmount = (value: number | null | undefined, currency: string | null) =>
  value == null ? "Not measured" : formatAmountWithCode(value, currency, { signed: true });

/** A fraction of portfolio value on each side, or no row when neither is known. */
export function comparedShare(id: string, label: string, then: number | null | undefined, now: number | null | undefined): ComparedMeasure[] {
  if (then == null && now == null) return [];
  const text = (value: number | null | undefined) => value == null ? "Not known" : formatPercent(value * 100, { maximumFractionDigits: 1 });
  return [{ id, label, then: text(then), now: text(now) }];
}

function Since({ since, assumptions, measures, differenceTitle }: { since: KeptComparison; assumptions: string; measures: ComparedMeasure[]; differenceTitle: string }) {
  const { currency, difference } = since;
  const money = (value: number | null, code = currency) => comparedAmount(value, code);
  const quantity = (value: number) => formatNumber(value, { maximumFractionDigits: 8 });
  const parts = difference ? PARTS.filter(part => part.always || part.read(difference) !== 0) : [];
  return (
    <section aria-label={`${since.name} against today`} className="grid min-w-0 gap-4">
      <div role="status" className="space-y-1 rounded-md border p-3 text-sm">
        <p className="flex flex-wrap items-center gap-2">
          <Badge variant="outline">Hypothetical</Badge>
          {since.reproduced ? <Badge variant="success">Kept result reproduced</Badge> : <Badge variant="warning">Kept result not reproduced</Badge>}
          <span>{since.summary}</span>
        </p>
        <p className="text-xs text-muted-foreground">Assumptions: {assumptions}. Compared <AsOfText value={since.asOf} />.</p>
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
        <ChartCard height={divergingBarsHeight(parts.length) + 24} title={`${differenceTitle} ${money(difference.total)}`} subtitle="The parts add up to the difference. A bar to the left makes today's result worse.">
          <DivergingBars ariaLabel="Parts of the difference" ariaDescription="What accounts for the difference between the kept result and today's."
            accessibleData={{ columns: ["Part", "Difference"], rows: parts.map(part => [part.label, money(part.read(difference))]) }}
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

interface KeptIdentity {
  recordId: string;
  name: string;
  note: string | null;
  keptAt: string;
  keptBy: string;
  source: HoldingsScenarioSource;
}

interface KeptList<TSummary> {
  records: TSummary[];
  unreadable: number;
  notShown: number;
}

type Options = { signal: AbortSignal };

/**
 * One kind of kept study: how to reach it and how to word and draw it. Pass one constant object.
 * `TRequest` is what is asked again, `TRecord` a kept result and `TSince` its comparison with today.
 */
export interface KeptStudy<TRequest, TSummary, TRecord, TSince> {
  /** Lower case, for example `scenario`. */
  noun: string;
  /** A sentence naming what is stored beside the result. */
  keptWithIt: string;
  emptyText: string;
  changeLabel: string;
  /** Start of the chart's title; the amount follows. */
  differenceTitle: string;
  keep: (request: TRequest, name: string, note: string | null, fundAccountId: string | null, options: Options) => Promise<TRecord>;
  list: (fundAccountId: string | null, options: Options) => Promise<KeptList<TSummary>>;
  read: (recordId: string, fundAccountId: string | null, options: Options) => Promise<TRecord>;
  compare: (recordId: string, fundAccountId: string | null, options: Options) => Promise<TSince>;
  remove: (recordId: string, fundAccountId: string | null, options: Options) => Promise<unknown>;
  /** The assumptions in a few words. */
  describe: (study: TSummary | TSince) => string;
  change: (row: TSummary) => number | null;
  measures: (since: TSince) => ComparedMeasure[];
  result: (record: TRecord) => ReactNode;
  /** Further actions in a row. */
  actions?: (row: TSummary, fundAccountId: string | null) => ReactNode;
}

function KeptResult({ record, children }: { record: KeptIdentity; children: ReactNode }) {
  return (
    <section aria-label={`${record.name} as kept`} className="grid min-w-0 gap-3">
      <Callout tone="info" title={`${record.name}, as kept`}>
        <p>Kept <AsOfText value={record.keptAt} /> by {record.keptBy}, from {record.source === "broker" ? "holdings a broker reported" : "this host's simulated book"}. Today&apos;s prices do not change it.</p>
        {record.note ? <p className="mt-1">{record.note}</p> : null}
      </Callout>
      {children}
    </section>
  );
}

/**
 * Keeps the study on screen and lists the ones kept for this account. Each can be reopened as it was,
 * compared with today's holdings, asked again or deleted.
 */
export function KeptStudies<TRequest, TSummary extends KeptIdentity & { currency: string | null; leftOut: number }, TRecord extends KeptIdentity, TSince extends KeptComparison>({ study, shown, keepable, onReuse }: {
  study: KeptStudy<TRequest, TSummary, TRecord, TSince>;
  shown: boolean;
  /** What produced the result on screen, or null when there is none to keep. */
  keepable: TRequest | null;
  onReuse: (row: TSummary) => void;
}) {
  const plural = `Kept ${study.noun}s`;
  const [params] = useSearchParams();
  const fundAccountId = params.get("fundAccountId") ?? params.get("accountId");
  const [list, setList] = useState<KeptList<TSummary> | null>(null);
  const [listError, setListError] = useState<unknown>(null);
  const [opened, setOpened] = useState<{ kind: "record"; value: TRecord } | { kind: "since"; value: TSince } | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [name, setName] = useState("");
  const [note, setNote] = useState("");
  const titleId = useId();
  const descriptionId = useId();
  const [doomed, setDoomed] = useState<TSummary | null>(null);
  // Starting another action would cancel one that changes what is kept, and hide how it ended.
  const locked = busy === "keep" || busy === "delete";
  const listing = useRef<AbortController | null>(null);
  const action = useRef<AbortController | null>(null);

  const load = useCallback(() => {
    listing.current?.abort();
    const controller = new AbortController();
    listing.current = controller;
    setListError(null);
    study.list(fundAccountId, { signal: controller.signal })
      .then(value => { if (!controller.signal.aborted) setList(value); })
      .catch(cause => { if (!controller.signal.aborted) setListError(cause); });
  }, [fundAccountId, study]);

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
    if (!keepable || !name.trim()) return;
    run("keep", options => study.keep(keepable, name.trim(), note.trim() || null, fundAccountId, options), value => {
      setOpened({ kind: "record", value });
      setName("");
      setNote("");
      load();
    });
  }

  const open = (row: TSummary) =>
    run(`open:${row.recordId}`, options => study.read(row.recordId, fundAccountId, options), value => setOpened({ kind: "record", value }));
  const compare = (row: TSummary) =>
    run(`since:${row.recordId}`, options => study.compare(row.recordId, fundAccountId, options), value => setOpened({ kind: "since", value }));

  function remove(row: TSummary) {
    setDoomed(null);
    run("delete", options => study.remove(row.recordId, fundAccountId, options), () => {
      setOpened(current => current?.value.recordId === row.recordId ? null : current);
      load();
    });
  }

  return (
    <section aria-label={plural} className="grid min-w-0 gap-3 border-t pt-4">
      <h3 className="text-sm font-semibold">{plural}</h3>
      {keepable ? (
        <form aria-label={`Keep this ${study.noun}`} onSubmit={keep} className="grid items-end gap-3 sm:grid-cols-[1fr_2fr_auto]">
          <label className="grid gap-1 text-sm">Name<Input value={name} maxLength={80} autoComplete="off" onChange={event => setName(event.target.value)} /></label>
          <label className="grid gap-1 text-sm">Why you are keeping it (optional)<Input value={note} maxLength={500} autoComplete="off" onChange={event => setNote(event.target.value)} /></label>
          <Button type="submit" size="sm" variant="outline" busy={busy === "keep"} busyLabel="Keeping…" disabled={!name.trim()}>Keep this {study.noun}</Button>
          <p className="text-xs text-muted-foreground sm:col-span-3">Prices are read again when you keep it, so the kept figures can differ slightly from those above. {study.keptWithIt} It cannot be changed later, only deleted.</p>
        </form>
      ) : null}
      {listError ? <ErrorNotice error={listError} title={`${plural} could not be listed.`} onRetry={load} /> : null}
      {list ? (
        <>
          <DenseDataTable<TSummary> ariaLabel={plural} rows={list.records} getRowId={row => row.recordId}
            emptyText={study.emptyText}
            columns={[
              { id: "name", label: "Name", rowHeader: true, render: row => <>{row.name}{row.note ? <span className="block text-xs font-normal text-muted-foreground">{row.note}</span> : null}</> },
              { id: "kept", label: "Kept", render: row => <><AsOfText value={row.keptAt} /><span className="block text-xs text-muted-foreground">{row.source === "broker" ? "Broker holdings" : "Simulated book"}</span></> },
              { id: "assumptions", label: "Assumptions", render: study.describe },
              { id: "change", label: study.changeLabel, numeric: true, render: row => (
                <>{study.change(row) === null ? "Not measured" : <FinancialValue value={study.change(row)} currency={row.currency ?? undefined} decimals={2} signed condition="estimated" reason="Hypothetical, as kept." />}
                  {row.leftOut > 0 ? <span className="block text-xs text-muted-foreground">{row.leftOut} left out</span> : null}</>
              ) },
              { id: "actions", label: "", srLabel: "Actions", render: row => (
                <div className="flex flex-wrap gap-2">
                  <Button type="button" size="sm" variant="outline" aria-label={`Open ${row.name}`} busy={busy === `open:${row.recordId}`} busyLabel="Opening…" disabled={locked} onClick={() => open(row)}>Open</Button>
                  <Button type="button" size="sm" variant="outline" aria-label={`Compare ${row.name} with today`} busy={busy === `since:${row.recordId}`} busyLabel="Comparing…" disabled={locked} onClick={() => compare(row)}>Compare with today</Button>
                  <Button type="button" size="sm" variant="ghost" aria-label={`Run ${row.name} on today's holdings`} onClick={() => onReuse(row)}>Run again</Button>
                  {study.actions?.(row, fundAccountId)}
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
                It is deleted for everyone who can view this portfolio, with everything kept in it. This cannot be undone. Your actual holdings are not affected.
              </DialogDescription>
            </DialogHeader>
            <div className="mt-4 flex justify-end gap-2">
              <Button type="button" variant="outline" onClick={() => setDoomed(null)}>Cancel</Button>
              <Button type="button" variant="destructive" onClick={() => remove(doomed)}>Delete for good</Button>
            </div>
          </DialogContent>
        ) : null}
      </Dialog>
      {opened?.kind === "record" ? <KeptResult record={opened.value}>{study.result(opened.value)}</KeptResult> : null}
      {opened?.kind === "since" ? <Since since={opened.value} assumptions={study.describe(opened.value)} measures={study.measures(opened.value)} differenceTitle={study.differenceTitle} /> : null}
    </section>
  );
}
