import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { RadioGroup } from "@/components/ui/radio-group";
import { compareMarginInterest, getInterestCharges } from "@/lib/api/margin-rate-comparison.api";
import { describeApiError, isApiError } from "@/lib/api-errors";
import { formatTimestamp } from "@/lib/format";
import type { InterestCharge, MarginRateResult } from "@/types/margin-rate-comparison";

interface Props {
  fundAccountId: string;
  linkId: string;
  name: string;
  today: string;
}

const utc = (date: string) => formatTimestamp(date, { timeZone: "UTC" });

function Comparison({ result }: { result: MarginRateResult }) {
  const spread = result.differenceBasisPoints;
  const plus = spread.startsWith("-") || /^0([.]0+)?$/.test(spread) ? "" : "+";
  return <section aria-label="Observed rates" className="grid min-w-0 gap-3 border-t border-border pt-3">
    <p role="status">From {result.firstDay} through {result.lastDay} UTC · {result.loanDaysUsd} USD loan-days</p>
    <dl className="grid gap-3 tabular-nums sm:grid-cols-3">
      <div><dt>Annualized charge</dt><dd className="break-all font-semibold">{result.annualizedChargePercent}%</dd></div>
      <div><dt>Compounded SOFR</dt><dd className="break-all font-semibold">{result.compoundedSofrPercent}%</dd></div>
      <div><dt>Charge less SOFR</dt><dd className="break-all font-semibold">{plus}{spread} bp</dd></div>
    </dl>
    <ul className="grid gap-1 text-xs text-muted-foreground">
      {result.notes.map(note => <li key={note}>{note}</li>)}
    </ul>
    <details>
      <summary className="cursor-pointer font-medium">Calculation and sources</summary>
      <div className="mt-2 grid gap-2 text-xs">
        <p>The charge rate uses the absolute debit times 360 divided by USD loan-days. The benchmark uses the change
          in the SOFR Index divided by its opening level, annualized over the same number of calendar days.</p>
        {[result.opening, result.closing].map(point => <p key={point.date}>
          New York Fed SOFR Index · {point.date} · {point.level} · read {utc(point.readAt)} · {point.sourceNote}
        </p>)}
        <p>Last reported loan on each UTC day</p>
        <ol className="max-h-52 overflow-y-auto tabular-nums" tabIndex={0} aria-label="Loan reports used">
          {result.dailyReports.map(day => <li key={day.date}>{day.date} · {day.loan} USD · {utc(day.reportedAt)}</li>)}
        </ol>
      </div>
    </details>
  </section>;
}

export function MarginRateComparison({ fundAccountId, linkId, name, today }: Props) {
  const [chargedOn, setChargedOn] = useState("");
  const [charges, setCharges] = useState<InterestCharge[] | null>(null);
  const [version, setVersion] = useState("");
  const [firstDay, setFirst] = useState("");
  const [lastDay, setLast] = useState("");
  const [confirmedAccount, confirmAccount] = useState(false);
  const [confirmedPeriod, confirmPeriod] = useState(false);
  const [result, setResult] = useState<MarginRateResult | null>(null);
  const [error, setError] = useState("");
  const [reading, setReading] = useState(false);
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);
  const selected = charges?.find(entry => entry.version === version);

  function clearComparison() {
    pending.current?.abort();
    setReading(false);
    setResult(null);
    setError("");
    confirmPeriod(false);
  }

  function clearSelection() {
    clearComparison();
    setVersion("");
    setFirst("");
    setLast("");
    confirmAccount(false);
  }

  async function read(compare: boolean) {
    if (!chargedOn || reading) return;
    if (compare && (!selected || !confirmedPeriod || !confirmedAccount)) return;
    if (!compare) {
      clearSelection();
      setCharges(null);
    }
    const controller = new AbortController();
    pending.current = controller;
    setError("");
    setResult(null);
    setReading(true);
    const query = { fundAccountId, linkId, chargedOn };
    try {
      if (compare) {
        const next = await compareMarginInterest({ ...query, chargeVersion: version, firstDay, lastDay,
          confirmPeriodAndAct360: confirmedPeriod, confirmLiveStatementAccount: confirmedAccount }, controller.signal);
        if (!controller.signal.aborted) setResult(next);
      } else {
        const entries = await getInterestCharges(query, controller.signal);
        if (!controller.signal.aborted) setCharges(entries);
      }
    } catch (reason) {
      if (controller.signal.aborted) return;
      if (isApiError(reason) && [401, 403, 409].includes(reason.status)) {
        clearSelection();
        setCharges(null);
      }
      setError(describeApiError(reason, "This comparison is unavailable. Check the charge and daily loan reports.").summary);
    } finally {
      if (!controller.signal.aborted) setReading(false);
    }
  }

  return <section aria-label="Compare one margin charge" className="grid min-w-0 gap-3 rounded-md border border-border p-4 text-sm">
    <div>
      <h3 className="font-medium">Compare one USD margin charge with SOFR</h3>
      <p className="break-words text-muted-foreground">{name} · Live · Use a committed statement and a complete loan report for every day.</p>
    </div>
    <form className="flex flex-wrap items-end gap-2" onSubmit={event => { event.preventDefault(); void read(false); }}>
      <label className="grid gap-1">Charge date (UTC)
        <Input required type="date" max={today} value={chargedOn}
          onChange={event => { clearSelection(); setCharges(null); setChargedOn(event.target.value); }} />
      </label>
      <Button type="submit" variant="outline" disabled={reading || !chargedOn}>Find statement charges</Button>
    </form>
    {charges?.length === 0 ? <p role="status">No verified USD margin interest debit for this account on that date.</p> : null}
    {charges?.length ? <fieldset className="grid min-w-0 gap-2">
      <legend className="mb-1 font-medium">Choose a statement debit</legend>
      <RadioGroup name={"charge-" + linkId} aria-label="Choose a statement debit" value={version}
        onChange={next => { clearSelection(); setVersion(next); }}
        options={charges.map(item => ({
          value: item.version,
          label: <span className="break-all tabular-nums">{item.signedAmount} USD · {item.eventId || "No event ID"} · {utc(item.chargedAtUtc)}</span>
        }))} />
    </fieldset> : null}
    {selected ? <form className="grid min-w-0 gap-3" onSubmit={event => { event.preventDefault(); void read(true); }}>
      <p className="break-all text-xs text-muted-foreground">Retained {utc(selected.retainedAtUtc)} · {selected.evidencePath}</p>
      <div className="flex flex-wrap gap-2">
        <label className="grid gap-1">First day (UTC)
          <Input type="date" required max={lastDay || chargedOn} value={firstDay}
            onChange={event => { clearComparison(); setFirst(event.target.value); }} />
        </label>
        <label className="grid gap-1">Last day (UTC)
          <Input type="date" required min={firstDay} max={chargedOn} value={lastDay}
            onChange={event => { clearComparison(); setLast(event.target.value); }} />
        </label>
      </div>
      <Checkbox required checked={confirmedAccount}
        onCheckedChange={checked => { clearComparison(); confirmAccount(checked); }}
        label={<>I verified the statement belongs to the live account {name}.</>} />
      <Checkbox required checked={confirmedPeriod} disabled={!firstDay || !lastDay}
        onCheckedChange={checked => { clearComparison(); confirmPeriod(checked); }}
        label="I verified this debit covers exactly these inclusive dates on an ACT/360 basis." />
      <p className="text-xs text-muted-foreground">Compare sends only the first day and the day after the last to the New York Fed.
        Both index dates must be available. No amount is posted.</p>
      <Button type="submit" className="justify-self-start"
        disabled={reading || !confirmedAccount || !confirmedPeriod || !firstDay || firstDay > lastDay || lastDay >= today || lastDay > chargedOn}>
        Compare with SOFR
      </Button>
    </form> : null}
    {reading ? <p role="status">Checking the evidence…</p> : null}
    {error ? <p role="alert">{error}</p> : null}
    {result ? <Comparison result={result} /> : null}
  </section>;
}
