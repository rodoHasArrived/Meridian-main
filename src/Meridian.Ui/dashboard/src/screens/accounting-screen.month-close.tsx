import { useCallback, useEffect, useId, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { closeLedgerMonthToPosting, expectLedgerMonthStatements, getLedgerMonthClose } from "@/lib/api/ledger-month-close.api";
import { isApiError } from "@/lib/api-errors";
import { formatTaxAmount } from "@/lib/ledger-tax-results-format";
import { WORKSTATION_ROUTE_CATALOG as routes } from "@/lib/workspace";
import { LedgerBookSelection } from "@/screens/accounting-screen.fiscal-year-close";
import { ExpectedStatements } from "@/screens/accounting-screen.month-close-statements";
import type { LedgerMonthClose, LedgerMonthCloseAccount, LedgerMonthCloseCheck, LedgerMonthCloseCheckStatus } from "@/types/ledger-month-close";

/** One list of everything a month still needs before it can be locked, with a way to settle each item. */
export function MonthClosePanel({ initialBookId }: { initialBookId?: string }) {
  const panelId = useId();
  const [open, setOpen] = useState(false);
  return <section className="panel-surface space-y-4 p-4" aria-label="What this month still needs">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h3 className="workspace-section-title">What this month still needs</h3>
        <p className="text-sm text-muted-foreground">See every missing statement, unmatched entry and open step for a whole book in one place.</p>
      </div>
      <Button variant="outline" aria-expanded={open} aria-controls={panelId} onClick={() => setOpen(value => !value)}>
        {open ? "Hide the month" : "Check the month"}
      </Button>
    </div>
    <div id={panelId} hidden={!open}>{open
      ? <LedgerBookSelection key={initialBookId} initialBookId={initialBookId}>{book => <MonthClose key={book.ledgerBookId} ledgerBookId={book.ledgerBookId} />}</LedgerBookSelection>
      : null}</div>
  </section>;
}

function MonthClose({ ledgerBookId }: { ledgerBookId: string }) {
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
    void read();
    return () => active.current?.abort();
  }, [read]);

  const choose = (periodId: string) => {
    // The checks of another month must never sit beside the new one.
    setMonth(value => value && { ...value, periodId, accounts: [], bookChecks: [], trialBalance: null, notes: [], openChecks: 0, status: "NeedsWork" });
    void read(periodId);
  };
  const periodId = month?.periodId ?? undefined;
  const loaded = !!month && month.bookChecks.length > 0;
  const waiting = busy ? "A request is in progress." : null;

  return <div className="space-y-4 text-sm" aria-busy={!!busy}>
    {month && month.periods.length > 0 ? <FormRow label="Month" labelFor={`${fieldId}-month`}>
      <Select id={`${fieldId}-month`} value={periodId ?? ""} disabled={busy === "save"} onChange={event => choose(event.currentTarget.value)}>
        {month.periods.map(period => <option key={period.periodId} value={period.periodId}>{period.label} · {PERIOD[period.status]}</option>)}
      </Select>
    </FormRow> : null}
    <div role="status" className="text-xs">{busy === "read" ? "Checking the month…" : busy === "save" ? "Saving…" : ""}</div>
    {failure ? <StatusBanner role="alert" tone="danger" title="Month not read or changed" detail={failure} /> : null}
    {month && !failure ? <>
      {loaded ? <MonthStatus month={month} /> : null}
      {month.notes.map(note => <p key={note} className="text-muted-foreground">{note}</p>)}
      {month.accounts.map(account => <CheckList key={account.accountId} title={account.displayName} subtitle={account.institution}
        checks={account.checks} month={month} account={account}>
        {month.canManage && periodId && isOpen(month) && account.checks.some(check => check.key === "statements" && check.status !== "Done")
          ? <ExpectedStatements month={month} accountId={account.accountId} disabled={!!busy}
            onExpect={datasets => void request("save", signal => expectLedgerMonthStatements(ledgerBookId, { accountId: account.accountId, periodId, datasets }, signal))}
            onAccepted={() => void read(periodId)} />
          : null}
      </CheckList>)}
      {loaded ? <CheckList title="Whole book" subtitle={month.trialBalance
        ? `Debits ${formatTaxAmount(month.trialBalance.debits, month.currency)} · Credits ${formatTaxAmount(month.trialBalance.credits, month.currency)}` : null}
        checks={month.bookChecks} month={month}>
        {month.canManage && periodId && isOpen(month) ? <CloseToPosting blocked={waiting ?? closeBlocked(month)} confirming={confirming} onConfirm={setConfirming}
          onClose={() => void request("save", async signal => {
            await closeLedgerMonthToPosting(periodId, signal);
            return getLedgerMonthClose(ledgerBookId, periodId, signal);
          })} /> : null}
      </CheckList> : null}
    </> : null}
    <Button variant="outline" disabled={!!busy} disabledReason={waiting} onClick={() => void read(periodId)}>Check again</Button>
  </div>;
}

function MonthStatus({ month }: { month: LedgerMonthClose }) {
  if (month.status === "Locked") return <StatusBanner tone="success" title="This month is locked" detail={month.openChecks > 0
    ? "Some checks no longer agree with the locked month. Review them below." : "Nothing is left to do."} />;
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
    case "opening": return { label: "Post them under Opening balances, further down this page." };
    case "statements":
    case "statement-balances": return { label: "Import or review statements", href: `${routes.accountingStatementImport}?${query}` };
    case "entries":
      query.set("classification", "1");
      return { label: "Review statement entries", href: `${routes.accountingJournalEntries}?${query}` };
    case "trades": return { label: "Post them under Purchases and sales, further down this page." };
    case "agreement": return { label: "Review the statement", href: routes.accountingReconciliation };
    case "earlier-month": return { label: "Choose the earlier month at the top of this list." };
    case "journals": return { label: "Review prepared journals", href: routes.accountingJournalEntries };
    case "trial-balance": return month.trialBalance ? { label: "Check the ledger", href: routes.accountingLedger } : null;
    case "controls":
    case "sign-offs": return { label: "Open the close plan", href: CLOSE_PLAN };
    default: return null;
  }
}
