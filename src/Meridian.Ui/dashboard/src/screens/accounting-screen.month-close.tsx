import { useCallback, useEffect, useId, useRef, useState } from "react";
import { Link, useLocation } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { closeLedgerMonthToPosting, expectLedgerMonthStatements, getLedgerMonthClose } from "@/lib/api/ledger-month-close.api";
import { validLockVersion } from "@/lib/api/month-close-evidence.api";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { isApiError } from "@/lib/api-errors";
import { formatTaxAmount } from "@/lib/ledger-tax-results-format";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { LedgerBookSelection } from "@/screens/accounting-screen.fiscal-year-close";
import { MonthCloseEvidence } from "@/screens/accounting-screen.month-close-evidence";
import { ExpectedStatements } from "@/screens/accounting-screen.month-close-statements";
import type { LedgerMonthClose, LedgerMonthCloseAccount, LedgerMonthCloseCheck, LedgerMonthCloseCheckStatus } from "@/types/ledger-month-close";

/** One list of everything a month still needs before it can be locked, with a way to settle each item. */
export function MonthClosePanel({ initialBookId, readOnly = false }: { initialBookId?: string; readOnly?: boolean }) {
  const { hash, search } = useLocation();
  const params = new URLSearchParams(search);
  const linked = hash === "#month-lock";
  const lockVersion = linked ? params.get("lockVersion") ?? undefined : undefined;
  const periodId = params.get("periodId")?.trim();
  if ((linked || hash === "#month-close") && (params.getAll("ledgerBookId").length > 1 || params.getAll("periodId").length > 1))
    return <StatusBanner role="alert" tone="warning" title="This link names more than one book or month."
      detail={<Link className="underline" to="/accounting/workflow#month-close">Choose a book and month</Link>} />;
  if (lockVersion !== undefined && (params.getAll("lockVersion").length !== 1 || !validLockVersion(lockVersion)))
    return <StatusBanner role="alert" tone="warning" title="This link needs one valid lock version."
      detail={<Link className="underline" to="/accounting/workflow#month-close">Choose a book and month</Link>} />;
  // A research symbol does not scope the ledger. Keep the journal and draft filter open
  // for that change alone. A different book, account, period or version still resets the review.
  params.delete("symbol");
  const reviewKey = params.toString();
  // A lock link is a read of one exact book and period. Never default to the first available book.
  if (linked) return <section id="month-lock" className="panel-surface space-y-4 p-4" aria-label="Whole-book lock evidence">
    <h3 className="workspace-section-title">Whole-book lock evidence</h3>
    {initialBookId && normalizeFundAccountGuid(initialBookId) && periodId && normalizeFundAccountGuid(periodId)
      && params.get("ledgerBookId")?.trim().toLowerCase() === initialBookId.toLowerCase()
      ? <MonthClose key={reviewKey} ledgerBookId={initialBookId} initialPeriodId={periodId} lockOnly lockVersion={lockVersion} />
      : <StatusBanner role="alert" tone="warning" title="Select a book and period in the Close hub." />}
    <Link className="underline text-sm" to="/accounting/workflow#month-close">Check a different month</Link>
  </section>;
  const expanded = hash === "#month-close";
  return <MonthSelector key={expanded ? "#month-close" + reviewKey : ""} initialBookId={initialBookId} expanded={expanded}
    initialPeriodId={expanded ? periodId : undefined} readOnly={readOnly} />;
}

function MonthSelector({ initialBookId, initialPeriodId, expanded, readOnly }: {
  initialBookId?: string; initialPeriodId?: string; expanded: boolean; readOnly: boolean;
}) {
  const panelId = useId();
  const [open, setOpen] = useState(expanded);
  return <section id="month-close" className="panel-surface space-y-4 p-4" aria-label="What this month still needs">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h3 className="workspace-section-title">What this month still needs</h3>
        <p className="text-sm text-muted-foreground">See every missing statement, unmatched entry and open step for a whole book in one place.</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={panelId} onClick={() => setOpen(value => !value)}>
        {open ? "Hide the month" : "Check the month"}
      </Button>
    </div>
    {readOnly ? <StatusBanner role="status" tone="warning" title="Month review is read-only"
      detail="The Accounting overview has not loaded. If it remains unavailable, check Accounting access and reload the workstation before preparing entries." /> : null}
    <div id={panelId} hidden={!open}>{open
      ? <LedgerBookSelection key={initialBookId} initialBookId={initialBookId} requireExplicitChange={expanded}>{book => {
        const sameBook = book.ledgerBookId.toLowerCase() === initialBookId?.toLowerCase();
        const requested = sameBook ? normalizeFundAccountGuid(initialPeriodId) : undefined;
        return <MonthClose key={book.ledgerBookId} ledgerBookId={book.ledgerBookId} initialPeriodId={requested}
          readOnly={readOnly} needsSelection={initialPeriodId !== undefined && !requested} />;
      }}</LedgerBookSelection>
      : null}</div>
  </section>;
}

function MonthClose({ ledgerBookId, initialPeriodId, lockOnly = false, lockVersion, readOnly = false, needsSelection = false }: {
  ledgerBookId: string; initialPeriodId?: string; lockOnly?: boolean; lockVersion?: string;
  readOnly?: boolean; needsSelection?: boolean;
}) {
  const { search: locationSearch } = useLocation();
  const fieldId = useId();
  const [month, setMonth] = useState<LedgerMonthClose | null>(null);
  const [busy, setBusy] = useState<"read" | "save" | null>("read");
  const [failure, setFailure] = useState("");
  const [confirming, setConfirming] = useState(false);
  const active = useRef<AbortController | null>(null);

  const request = useCallback(async (kind: "read" | "save", run: (signal: AbortSignal) => Promise<LedgerMonthClose>) => {
    const controller = new AbortController();
    const { signal } = controller;
    active.current?.abort();
    active.current = controller;
    setBusy(kind);
    setFailure("");
    setConfirming(false);
    try {
      const result = await run(signal);
      if (!signal.aborted) setMonth(result);
    } catch (error) {
      if (signal.aborted) return;
      const status = isApiError(error) ? error.status : null;
      setFailure(status === 400 || status === 409 || status === 501 ? (error as Error).message
        : status === 401 || status === 403 || status === 404 ? "This book or month is unavailable to this session."
          : kind === "save" ? "The service did not confirm the change. Reload to see whether it was saved." : "The month could not be read. Reload to try again.");
    } finally {
      if (!signal.aborted) setBusy(null);
    }
  }, []);
  const read = useCallback((periodId?: string) => request("read", signal => getLedgerMonthClose(ledgerBookId, periodId, signal)), [ledgerBookId, request]);

  useEffect(() => {
    void read(initialPeriodId);
    return () => active.current?.abort();
  }, [read, initialPeriodId]);

  const choose = (periodId: string) => {
    // The checks of another month must never sit beside the new one.
    setMonth(value => value && { ...value, periodId, accounts: [], bookChecks: [], trialBalance: null, notes: [], openChecks: 0, status: "NeedsWork" });
    void read(periodId);
  };
  const periodId = month?.periodId ?? undefined;
  const loaded = !!month && month.bookChecks.length > 0;
  // A legacy label or a book change can leave the selector showing the service default.
  // Make an operator bind that choice to a fresh scoped read before offering any commands.
  const canPrepare = month?.canManage && !readOnly && !needsSelection;
  const waiting = busy ? "A request is in progress." : null;

  const evidence = month && !busy && !failure && month.status === "Locked"
    ? <MonthCloseEvidence key={month.periodId} month={month} expanded={lockOnly} /> : null;
  const reload = <Button variant="outline" disabled={!!busy} disabledReason={waiting}
    onClick={() => void read(periodId ?? initialPeriodId)}>Check again</Button>;
  if (lockOnly) {
    const checklist = new URLSearchParams(locationSearch);
    checklist.delete("lockVersion");
    const review = { search: checklist.toString(), hash: "#month-close" };
    const period = month?.periods.find(row => row.periodId === month.periodId);
    const changed = lockVersion && (month?.status !== "Locked" || period?.version !== lockVersion);
    let result;
    if (busy) {
      result = <p role="status">Checking the selected month…</p>;
    } else if (failure || !month) {
      result = <StatusBanner tone="warning" role="alert" title="Lock evidence unavailable" detail={failure} />;
    } else if (changed) {
      result = <StatusBanner role="alert" tone="warning" title="This link does not match the current lock"
        detail={<>{month.bookName} · {period?.label} · requested version {lockVersion}. No journals were loaded.{" "}
          <Link className="underline" to={review}>Review this month again</Link></>} />;
    } else if (!evidence) {
      result = <StatusBanner tone="warning" role="alert" title="Lock evidence unavailable"
        detail="The selected month is no longer locked. Refresh the close workflow." />;
    } else {
      result = <>
        {month.openChecks > 0 ? <StatusBanner tone="warning" title={currentCheckNotice(month.openChecks)}
          detail={<Link className="underline" to={review}>Review current checks for this month</Link>} /> : null}
        {evidence}
      </>;
    }
    return <div className="space-y-3 text-sm" aria-busy={!!busy}>{result}{reload}</div>;
  }

  return <div className="space-y-4 text-sm" aria-busy={!!busy}>
    {month && month.periods.length > 0 ? <FormRow label="Month" labelFor={`${fieldId}-month`}>
      <Select id={`${fieldId}-month`} value={periodId ?? ""} disabled={busy === "save"} onChange={event => choose(event.currentTarget.value)}>
        {month.periods.map(period => <option key={period.periodId} value={period.periodId}>{period.label} · {PERIOD[period.status]}</option>)}
      </Select>
    </FormRow> : null}
    {needsSelection ? <StatusBanner tone="warning" title="Choose the ledger month"
      detail={<>The workflow did not identify a period in this book. Check the book and month above.
        {month?.canManage && !readOnly && !busy && !failure && periodId && isOpen(month) ? <>{" "}
          <Link className="underline" to={{ search: new URLSearchParams({ ledgerBookId, periodId }).toString(), hash: "#month-close" }}>
            Use this book and month for preparation
          </Link>
        </> : null}
      </>} /> : null}
    <div role="status" className="text-xs">{busy === "read" ? "Checking the month…" : busy === "save" ? "Saving…" : ""}</div>
    {failure ? <StatusBanner role="alert" tone="danger" title="Month not read or changed" detail={failure} /> : null}
    {month && !failure ? <>
      {loaded ? <MonthStatus month={month} /> : null}
      {evidence}
      {month.notes.map(note => <p key={note} className="text-muted-foreground">{note}</p>)}
      {month.accounts.map(account => <CheckList key={account.accountId} title={account.displayName} subtitle={account.institution}
        checks={account.checks} month={month} account={account}>
        {canPrepare && periodId && isOpen(month) && account.checks.some(check => check.key === "statements" && check.status !== "Done")
          ? <ExpectedStatements month={month} accountId={account.accountId} disabled={!!busy}
            onExpect={datasets => void request("save", signal => expectLedgerMonthStatements(ledgerBookId, { accountId: account.accountId, periodId, datasets }, signal))}
            onAccepted={() => void read(periodId)} />
          : null}
      </CheckList>)}
      {loaded ? <CheckList title="Whole book" subtitle={month.trialBalance
        ? `Debits ${formatTaxAmount(month.trialBalance.debits, month.currency)} · Credits ${formatTaxAmount(month.trialBalance.credits, month.currency)}` : null}
        checks={month.bookChecks} month={month}>
        {canPrepare && periodId && isOpen(month) ? <CloseToPosting blocked={waiting ?? closeBlocked(month)} confirming={confirming} onConfirm={setConfirming}
          onClose={() => void request("save", async signal => {
            await closeLedgerMonthToPosting(periodId, signal);
            return getLedgerMonthClose(ledgerBookId, periodId, signal);
          })} /> : null}
      </CheckList> : null}
    </> : null}
    {reload}
    {failure && initialPeriodId && !month ? <Link className="ml-3 underline"
      to={{ search: new URLSearchParams({ ledgerBookId }).toString(), hash: "#month-close" }}>Choose another month in this book</Link> : null}
  </div>;
}

function currentCheckNotice(count: number) {
  return count === 1 ? "1 current check needs review" : `${count} current checks need review`;
}

function MonthStatus({ month }: { month: LedgerMonthClose }) {
  if (month.status === "Locked") return <StatusBanner tone={month.openChecks > 0 ? "warning" : "success"} title="This month is locked"
    detail={month.openChecks > 0 ? currentCheckNotice(month.openChecks) + ". Review the checklist below."
      : "The current checks are clear. Inspect the retained journals to review what was locked."} />;
  if (month.status === "ReadyToLock") return <StatusBanner tone="success" title="Ready to lock" detail={<>Everything is settled. Lock the month in the <Link className="underline" to={CLOSE_PLAN}>close plan</Link>.</>} />;
  return <StatusBanner tone="warning" title={month.openChecks === 0 ? "Not ready to lock" : `${month.openChecks} ${month.openChecks === 1 ? "thing" : "things"} left before this month can be locked`}
    detail="Work from the top. Later checks often settle once earlier ones do." />;
}

function CheckList({ title, subtitle, checks, month, account, children }: {
  title: string; subtitle: string | null; checks: LedgerMonthCloseCheck[]; month: LedgerMonthClose; account?: LedgerMonthCloseAccount; children?: React.ReactNode;
}) {
  const titleId = useId();
  return <section aria-labelledby={titleId} className="space-y-2">
    <h4 id={titleId} className="font-semibold">{title}{subtitle ? <span className="font-normal text-muted-foreground"> · {subtitle}</span> : null}</h4>
    <ul className="divide-y divide-border rounded-sm border border-border">
      {checks.map(check => {
        const step = check.status === "Open" || check.status === "NotChecked" ? nextStep(check.key, month, account) : null;
        return <li key={check.key} className="grid gap-2 px-3 py-2 sm:grid-cols-[8.5rem_11rem_1fr]">
          <span><Badge variant={STATUS[check.status].variant}>{STATUS[check.status].label}</Badge></span>
          <span className="font-medium">{CHECKS[check.key] ?? check.key}</span>
          <div className="space-y-1">
            <p>{check.summary}</p>
            {check.items.length > 0 ? <ul className="list-disc space-y-0.5 pl-4 text-xs text-muted-foreground">
              {check.items.map(item => <li key={item}>{item}</li>)}
              {check.count > check.items.length ? <li>And {check.count - check.items.length} more.</li> : null}
            </ul> : null}
            {step ? step.href ? <Link className="underline" to={step.href}>{step.label}</Link> : <p className="text-xs text-muted-foreground">{step.label}</p> : null}
          </div>
        </li>;
      })}
    </ul>
    {children}
  </section>;
}

function CloseToPosting({ blocked, confirming, onConfirm, onClose }: {
  blocked: string | null; confirming: boolean; onConfirm: (value: boolean) => void; onClose: () => void;
}) {
  if (!confirming || blocked) return <Button disabled={!!blocked} disabledReason={blocked} onClick={() => onConfirm(true)}>Close the month to posting</Button>;
  return <div className="space-y-2" role="group" aria-label="Confirm closing the month to posting">
    <StatusBanner tone="warning" title="Close this month to posting?"
      detail="After this only approved adjustments can be posted in it, and it cannot be opened again from here. It is not locked yet." />
    <div className="flex flex-wrap gap-2">
      <Button onClick={onClose}>Close to posting</Button>
      <Button variant="outline" onClick={() => onConfirm(false)}>Keep it open</Button>
    </div>
  </div>;
}

const CLOSE_PLAN = "/accounting/workflow#close-command-center";
const PERIOD = { Open: "open", SoftClosed: "closed to posting", HardClosed: "locked" } as const;
const STATUS: Record<LedgerMonthCloseCheckStatus, { label: string; variant: "success" | "warning" | "outline" }> = {
  Done: { label: "Done", variant: "success" },
  Open: { label: "To do", variant: "warning" },
  NotChecked: { label: "Not checked", variant: "warning" },
  NotNeeded: { label: "Not needed", variant: "outline" }
};
const CHECKS: Record<string, string> = {
  account: "Account", opening: "Opening balances", statements: "Statements", entries: "Statement entries", trades: "Purchases and sales",
  "statement-balances": "Statement balances", agreement: "Books against statement", "earlier-month": "Earlier months", journals: "Prepared journals",
  "soft-close": "Closed to posting", "trial-balance": "Trial balance", controls: "Other controls", "sign-offs": "Checklist and sign-offs"
};
// These only settle after the month is closed to posting, so they never hold that step back.
const AFTER_CLOSING = ["soft-close", "trial-balance", "controls", "sign-offs"];

const isOpen = (month: LedgerMonthClose) => month.periods.find(period => period.periodId === month.periodId)?.status === "Open";

function closeBlocked(month: LedgerMonthClose): string | null {
  const open = [...month.accounts.flatMap(account => account.checks), ...month.bookChecks]
    .filter(check => !AFTER_CLOSING.includes(check.key) && check.status !== "Done" && check.status !== "NotNeeded").length;
  // The server adds a note while the month is still running.
  if (open > 0) return `Settle ${open === 1 ? "the 1 check" : `the ${open} checks`} above first.`;
  return month.notes.length > 0 ? "The month has not ended yet." : null;
}

function nextStep(key: string, month: LedgerMonthClose, account?: LedgerMonthCloseAccount): { label: string; href?: string } | null {
  const query = new URLSearchParams({ fundProfileId: month.fundProfileId, ledgerBookId: month.ledgerBookId, periodId: month.periodId ?? "" });
  if (account) query.set("fundAccountId", account.accountId);
  if (account?.entityId) query.set("entityId", account.entityId);
  switch (key) {
    case "account": return { label: "Set up accounts and owners", href: routes.accountingEntitySetup };
    case "opening": return { label: "Use Opening balances in Valuation and period operations." };
    case "statements":
    case "statement-balances": return { label: "Import or review statements", href: `${routes.accountingStatementImport}?${query}` };
    case "entries":
      query.set("classification", "1");
      return { label: "Review statement entries", href: `${routes.accountingJournalEntries}?${query}` };
    case "trades": return { label: "Use Purchases and sales in Valuation and period operations." };
    case "agreement": return { label: "Review the statement", href: routes.accountingReconciliation };
    case "earlier-month": return { label: "Choose the earlier month at the top of this list." };
    case "journals": return { label: "Review prepared journals", href: routes.accountingJournalEntries };
    case "trial-balance": return month.trialBalance ? { label: "Check the ledger", href: routes.accountingLedger } : null;
    case "controls":
    case "sign-offs": return { label: "Open the close plan", href: CLOSE_PLAN };
    default: return null;
  }
}
