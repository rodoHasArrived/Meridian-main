/**
 * Accounting → Fund fees: schedule management fees, performance fees and expenses, follow each run to
 * its journal, and end a schedule so that new terms continue from the next day.
 *
 * Terms never change in place. A posted fee keeps the terms it was calculated with, and a fee reaches the
 * ledger only when a person approves and posts the drafted run.
 */
import { useCallback, useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PageHeading } from "@/components/ui/page-heading";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import { setUpRecurringJournals } from "@/lib/api/fixed-assets.api";
import { endFundFeeSchedule, getFundFees, runFundFeeSchedule, type FundFeeRun, type FundFeeSchedule, type FundFeeWorkbench } from "@/lib/api/fund-fees.api";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import { utcToday } from "@/lib/local-date";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { runStatus, type FixedAssetError } from "@/screens/fixed-assets.view-model";
import { FundFeeScheduleForm } from "@/screens/fund-fees-schedule-form";
import {
  EMPTY_FEE_FORM, continueForm, describeFundFeeError, endOptions, feeName, hasEnded, readableBasis, scheduleText, signedAmount, termsText, type FeeForm
} from "@/screens/fund-fees.view-model";
import { FailureBanner, LedgerBookPicker, type PageLoad } from "@/screens/ledger-book-picker";

export function FundFeesScreen() {
  return (
    <section className="flex flex-col gap-4" aria-labelledby="fund-fees-heading">
      <PageHeading id="fund-fees-heading" title="Fund fees"
        purpose="Schedule management fees, performance fees and expenses, and follow each run to its journal." />
      <LedgerBookPicker id="ff-book" describeError={describeFundFeeError}>
        {(book) => <FundFeeBook key={book.ledgerBookId} fundProfileId={book.fundProfileId} ledgerBookId={book.ledgerBookId} />}
      </LedgerBookPicker>
    </section>
  );
}

/** Everything for one book; the parent remounts it when the book changes. */
function FundFeeBook({ fundProfileId, ledgerBookId }: { fundProfileId: string; ledgerBookId: string }) {
  const [load, setLoad] = useState<PageLoad<FundFeeWorkbench>>({ state: "loading" });
  const [today] = useState(utcToday);
  const request = useRef<AbortController | null>(null);

  const read = useCallback(async () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    try {
      const data = await getFundFees({ fundProfileId, ledgerBookId }, { signal: controller.signal });
      if (!controller.signal.aborted) setLoad({ state: "ready", data });
    } catch (error) {
      if (!controller.signal.aborted) setLoad({ state: "error", error: describeFundFeeError(error, "Could not load the fund fees") });
    }
  }, [fundProfileId, ledgerBookId]);
  useEffect(() => {
    void read();
    return () => request.current?.abort();
  }, [read]);

  if (load.state === "loading") return <StatusBanner role="status" tone="info" title="Loading fund fees" />;
  if (load.state === "error") return <FailureBanner error={load.error} onRetry={() => { setLoad({ state: "loading" }); void read(); }} />;
  return (
    <>
      <SchedulesSection book={load.data} today={today} onChanged={read} />
      <RunsSection book={load.data} />
    </>
  );
}

function SchedulesSection({ book, today, onChanged }: { book: FundFeeWorkbench; today: string; onChanged: () => Promise<void> }) {
  const [draft, setDraft] = useState<{ key: number; form: FeeForm } | null>(null);
  const [endingId, setEndingId] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<FixedAssetError | null>(null);
  const [message, setMessage] = useState<string | null>(null);

  const act = async (name: string, title: string, action: () => Promise<string>) => {
    setBusy(name);
    setError(null);
    setMessage(null);
    try {
      const result = await action();
      await onChanged();
      setMessage(result);
    } catch (failure) {
      setError(describeFundFeeError(failure, title));
    } finally {
      setBusy(null);
    }
  };
  const open = (form: FeeForm) => { setMessage(null); setError(null); setEndingId(null); setDraft((current) => ({ key: (current?.key ?? 0) + 1, form })); };
  const run = (schedule: FundFeeSchedule) => void act(schedule.scheduleId, "Could not draft the due runs", async () => {
    const results = await runFundFeeSchedule(schedule, book);
    const count = (...states: string[]) => results.filter((result) => states.includes(result.state)).length;
    const parts = [
      [count("DraftReady"), "has a journal draft", "have a journal draft"], [count("NoDraftRequired"), "had nothing to post", "had nothing to post"],
      [count("Blocked", "NeedsInvestigation"), "needs attention below", "need attention below"]
    ] as const;
    return results.length === 0 ? "No run is due yet."
      : `${parts.filter(([total]) => total > 0).map(([total, one, many]) => `${pluralizeCount(total, "run")} ${total === 1 ? one : many}`).join("; ")}.`;
  });

  return (
    <Card>
      <CardHeader>
        <CardTitle>Schedules</CardTitle>
        <CardDescription>Each run drafts one journal on a month end. A person still approves and posts it. To change terms, end the schedule and continue with new ones.</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {book.schedulingIssue ? (
          <StatusBanner tone="warning" title="Recurring journals are not available on this host" detail={book.canSetUpScheduling
            ? <>{book.schedulingIssue} If this host has never used them, set them up once. If it has, restore the retained state instead; setting up will not replace it.</>
            : <>{book.schedulingIssue} An administrator can set them up here.</>} />
        ) : null}
        {book.schedulingIssue && book.canSetUpScheduling ? (
          <div><Button size="sm" busy={busy === "setup"} busyLabel="Setting up…" onClick={() => void act("setup", "Could not set up recurring journals", async () => {
            await setUpRecurringJournals();
            return "Recurring journals are set up.";
          })}>Set up recurring journals</Button></div>
        ) : null}
        {!book.schedulingIssue && book.schedules.length === 0 ? <p className="text-sm text-muted-foreground">No fee or expense is scheduled for this book.</p> : null}
        {book.schedules.map((schedule) => {
          const name = feeName({ kind: schedule.kind, expenseId: schedule.terms.expenseId });
          const ended = hasEnded(schedule, today);
          return (
            <article key={schedule.scheduleId} aria-label={`${name}, ${scheduleText(schedule)}`} className="flex flex-col gap-3 rounded-md border border-border p-3 text-sm">
              <div className="flex flex-wrap items-center justify-between gap-3">
                <div>
                  <p className="font-semibold">{name} <StatusBadge status={ended ? "info" : "ready"} label={ended ? "Ended" : schedule.lastRunOn ? "Ending" : "Active"} /></p>
                  <p>{termsText(schedule, book.currency)}</p>
                  <p className="text-xs text-muted-foreground">{scheduleText(schedule)}{schedule.accrueFrom ? `, accruing from ${schedule.accrueFrom}` : ""}. Retained by {schedule.createdBy}.</p>
                  {schedule.endedBy && schedule.endedAtUtc ? <p className="text-xs text-muted-foreground">{`Ended by ${schedule.endedBy} at ${formatTimestamp(schedule.endedAtUtc)}: ${schedule.endReason}`}</p> : null}
                </div>
                {book.canManage ? (
                  <div className="flex flex-wrap gap-2">
                    <Button size="sm" variant="outline" aria-label={`Draft due runs for ${name} from ${schedule.firstRunOn}`} busy={busy === schedule.scheduleId} busyLabel="Drafting…" disabled={busy !== null} disabledReason="Another action is running." onClick={() => run(schedule)}>Draft due runs</Button>
                    {schedule.lastRunOn ? <Button size="sm" variant="ghost" aria-label={`Continue ${name} with new terms`} onClick={() => open(continueForm(schedule))}>Continue with new terms</Button> : null}
                    {ended ? null : <Button size="sm" variant="ghost" aria-label={`End ${name}`} aria-expanded={endingId === schedule.scheduleId} onClick={() => { setMessage(null); setEndingId(endingId === schedule.scheduleId ? null : schedule.scheduleId); }}>End schedule</Button>}
                  </div>
                ) : null}
              </div>
              {endingId === schedule.scheduleId ? (
                <EndForm schedule={schedule} name={name} book={book} busy={busy !== null} onCancel={() => setEndingId(null)}
                  onEnd={(lastRunOn, reason) => void act("end", "Could not end the schedule", async () => {
                    await endFundFeeSchedule(schedule, book, lastRunOn, reason);
                    setEndingId(null);
                    return `${name} ${lastRunOn ? `ends after the ${lastRunOn} run` : "ended before any run"}. Continue with new terms if the fee goes on.`;
                  })} />
              ) : null}
            </article>
          );
        })}
        {error ? <FailureBanner error={error} /> : null}
        {message ? <StatusBanner role="status" tone="success" title={message} /> : null}
        {!book.canManage ? <p className="text-xs text-muted-foreground">Scheduling or ending a fee needs the Manage ledger reports permission.</p>
          : book.schedulingIssue ? null
            : draft ? <FundFeeScheduleForm key={draft.key} book={book} today={today} initial={draft.form} onCancel={() => setDraft(null)}
              onRetained={() => act("retain", "The schedule was saved, but the page could not refresh", () => { setDraft(null); return Promise.resolve("Schedule retained. Draft the runs that are due, or let the scheduled worker do it."); })} />
              : <div><Button size="sm" onClick={() => open(EMPTY_FEE_FORM)}>Schedule a fee or expense</Button></div>}
      </CardContent>
    </Card>
  );
}

const BEFORE_ANY = "none";

function EndForm({ schedule, name, book, busy, onCancel, onEnd }: {
  schedule: FundFeeSchedule; name: string; book: FundFeeWorkbench; busy: boolean; onCancel: () => void; onEnd: (lastRunOn: string | null, reason: string) => void;
}) {
  const options = endOptions(schedule, book.runs);
  const [last, setLast] = useState(options.beforeAny ? "" : options.dates[0] ?? "");
  const [reason, setReason] = useState("");
  const problem = !last ? "Choose the last run to keep." : reason.trim() ? null : "Say why the schedule ends.";
  return (
    <form aria-label={`End ${name}`} className="flex flex-col gap-3 border-t border-border pt-3" onSubmit={(event) => { event.preventDefault(); onEnd(last === BEFORE_ANY ? null : last, reason.trim()); }}>
      <p className="text-xs text-muted-foreground">Journals already drafted or posted are not changed. The end can be brought forward later, but not extended. A later run that never produced a journal is recorded as not needed.</p>
      <fieldset disabled={busy} className="grid min-w-0 gap-3 sm:grid-cols-2">
        <legend className="sr-only">End schedule</legend>
        <div className="flex flex-col gap-1.5">
          <Label htmlFor="ff-last">Last run to keep</Label>
          <Select id="ff-last" value={last} placeholder="Choose a run" onChange={(event) => setLast(event.target.value)}>
            {options.beforeAny ? <option value={BEFORE_ANY}>None; end it before any run</option> : null}
            {options.dates.map((date) => <option key={date} value={date}>{date}</option>)}
          </Select>
        </div>
        <div className="flex flex-col gap-1.5"><Label htmlFor="ff-reason">Reason</Label><Input id="ff-reason" value={reason} onChange={(event) => setReason(event.target.value)} /></div>
      </fieldset>
      <div className="flex flex-wrap items-center gap-2">
        <Button size="sm" type="submit" busy={busy} busyLabel="Ending…" disabled={busy || problem !== null} disabledReason={problem ?? "Another action is running."}>Confirm end</Button>
        <Button size="sm" type="button" variant="ghost" disabled={busy} disabledReason="Another action is running." onClick={onCancel}>Cancel</Button>
        {problem ? <p className="text-xs text-muted-foreground">{problem}</p> : null}
      </div>
    </form>
  );
}

function RunsSection({ book }: { book: FundFeeWorkbench }) {
  const columns: DenseDataTableColumn<FundFeeRun>[] = [
    { id: "date", label: "Run date", rowHeader: true, render: (run) => run.effectiveDate },
    { id: "fee", label: "Fee", render: feeName },
    { id: "status", label: "Status", render: (run) => { const status = runStatus(run); return <StatusBadge status={status.severity} label={status.label} />; } },
    { id: "amount", label: "Amount", numeric: true, render: (run) => run.amount === null ? "None" : signedAmount(run, book.currency) },
    { id: "detail", label: "How it was calculated", render: (run) => <>{[run.reason, readableBasis(run.basis)].filter(Boolean).join(" ")}{run.lockOwner ? ` Locked by ${run.lockOwner}.` : ""}</> },
    { id: "journal", label: "Journal", render: (run) => run.journalEntryId ? (
      <Link className="underline" aria-label={`Open the ${run.effectiveDate} ${feeName(run)} journal`}
        to={`${WORKSTATION_ROUTE_CATALOG.accountingJournalEntries}?${new URLSearchParams({ fundProfileId: book.fundProfileId, ledgerBookId: book.ledgerBookId, periodId: run.periodId ?? "", journalEntryId: run.journalEntryId })}`}>Open journal</Link>
    ) : "None" }
  ];
  return (
    <Card>
      <CardHeader>
        <CardTitle>Runs</CardTitle>
        <CardDescription>A minus amount takes back performance fee accrued earlier. A blocked run keeps its date and is tried again.</CardDescription>
      </CardHeader>
      <CardContent><DenseDataTable ariaLabel="Fund fee runs" rows={book.runs} getRowId={(run) => run.occurrenceId} emptyText="No run yet." columns={columns} /></CardContent>
    </Card>
  );
}
