import { useEffect, useId, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { Button } from "@/components/ui/button";
import { Dialog, DialogCloseButton, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { countedAccounts, getTreasuryEvidence, type TreasuryCurrencyEvidence, type TreasuryEvidence } from "@/lib/api/treasury-evidence.api";
import { isApiError } from "@/lib/api-errors";
import { formatCountOfTotal, formatMoney, formatUtcTimestamp } from "@/lib/format";
import { parseExactDecimal } from "@/lib/exact-decimal";
import { Input } from "@/components/ui/input";

function exactAmount(value: string | null | undefined) {
  if (value == null) return "Not reported";
  return formatMoney(value, { currency: null, decimals: Math.max(2, parseExactDecimal(value)?.scale ?? 0) });
}

function range(first?: string | null, last?: string | null) {
  if (!first || !last) return "No dates";
  return first === last ? first : `${first} to ${last}`;
}

type Read = { kind: "loading" } | { kind: "error"; message: string } | { kind: "ready"; evidence: TreasuryEvidence };

function readFailure(error: unknown) {
  if (isApiError(error)) {
    if (error.status === 401 || error.status === 403) return "Access to this fund and all its active accounts is required. No balances are shown.";
    if (error.status === 422) return "This fund exceeds the 500 active account limit. No partial totals are shown.";
  }
  return "Could not verify the current account evidence. No balances are shown.";
}

export function ReportingTreasuryEvidence({ profile, close }: { profile: string; close: () => void }) {
  const title = useId();
  const description = useId();
  const [read, setRead] = useState<Read>({ kind: "loading" });
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    getTreasuryEvidence(profile, controller.signal)
      .then(evidence => { if (!controller.signal.aborted) setRead({ kind: "ready", evidence }); })
      .catch(error => { if (!controller.signal.aborted) setRead({ kind: "error", message: readFailure(error) }); });
    return () => controller.abort();
  }, [profile, revision]);

  return createPortal(<Dialog open onOpenChange={open => { if (!open) close(); }}>
    <DialogContent aria-labelledby={title} aria-describedby={description} className="relative max-w-5xl! space-y-4">
      <DialogHeader className="pr-10">
        <DialogTitle id={title} className="break-all">Current cash and settlement · {profile}</DialogTitle>
        <DialogDescription id={description}>
          Latest observations for active accounts under this exact profile ID. Retained reports can group IDs differing only by case.
          No FX conversion or ledger reconciliation. Cash does not establish buying power or availability.
        </DialogDescription>
        <DialogCloseButton label="Close treasury investigation" className="absolute right-3 top-3" onClick={close} />
      </DialogHeader>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <p className="text-sm font-medium">Native currency · Signed amounts</p>
        {/* Native disabling drops keyboard focus to the document during a refresh. */}
        <Button variant="outline" size="sm" aria-busy={read.kind === "loading"} aria-disabled={read.kind === "loading"}
          onClick={() => {
            if (read.kind === "loading") return;
            setRead({ kind: "loading" });
            setRevision(n => n + 1);
          }}>
          {read.kind === "loading" ? "Reading accounts" : read.kind === "error" ? "Retry" : "Refresh balances"}
        </Button>
      </div>
      {read.kind === "loading" && <p role="status">Loading account evidence…</p>}
      {read.kind === "error" && <p role="alert">{read.message}</p>}
      {read.kind === "ready" && (read.evidence.currencies.length ? <CurrencyInvestigation rows={read.evidence.currencies} notes={read.evidence.notes ?? []} />
        : <p role="status">No active accounts were returned for this fund. Cash and settlement are unknown.</p>)}
    </DialogContent>
  </Dialog>, document.body);
}

function CurrencyInvestigation({ rows, notes }: { rows: TreasuryCurrencyEvidence[]; notes: string[] }) {
  const [selected, setSelected] = useState<TreasuryCurrencyEvidence>();
  const back = useRef<HTMLButtonElement | null>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    if (selected) heading.current?.focus();
    else back.current?.focus();
  }, [selected]);

  return <>
    <p className="text-xs text-muted-foreground">
      Totals include only reporting accounts. Dates show the oldest and newest contributing observations.
      Missing accounts use their base currency for grouping only. No freshness threshold is applied. Brokerage sync uses the sync date and its placeholder settlement zero is excluded.
    </p>
    {notes.length > 0 && <ul className="space-y-1 text-sm" aria-label="Accounts left out of the totals">
      {notes.map(note => <li key={note} className="break-words">{note}</li>)}
    </ul>}
    <ul className="divide-y divide-border border-y border-border" aria-label="Current balances by currency">
      {rows.map(row => <li key={row.currency} className="grid items-center gap-3 py-3 sm:grid-cols-[6rem_1fr_1fr_auto]">
        <span className="break-all font-mono font-semibold">{row.currency}</span>
        <Amount label="Cash" value={row.cash} count={row.cashCount} row={row}
          dates={range(row.oldestObservationDate, row.latestObservationDate)} />
        <Amount label="Pending settlement" value={row.pendingSettlement} count={row.settlementCount} row={row}
          dates={range(row.oldestSettlementDate, row.latestSettlementDate)} />
        <Button variant="outline" size="sm" aria-label={`${selected === row ? "Hide" : "Inspect"} accounts for ${row.currency}`} aria-expanded={selected === row}
          onClick={event => { back.current = event.currentTarget; setSelected(selected === row ? undefined : row); }}>
          {selected === row ? "Hide accounts" : "Inspect accounts"}
        </Button>
      </li>)}
    </ul>
    {selected && <section className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 ref={heading} tabIndex={-1} className="font-semibold focus-visible:outline">{selected.currency} account evidence</h3>
        <Button variant="outline" size="sm" onClick={() => setSelected(undefined)}>Back to currencies</Button>
      </div>
      <Accounts key={selected.currency} row={selected} />
    </section>}
  </>;
}

function Amount({ row, label, count, value, dates }: {
  row: TreasuryCurrencyEvidence; label: string; count: number; value?: string | null; dates: string;
}) {
  const counted = countedAccounts(row).length;
  const leftOut = row.accounts.length - counted;
  return <div className="min-w-0 text-sm sm:text-right">
    <p>{label}</p>
    <p className="break-all font-mono font-semibold tabular-nums">
      {row.currency === "UNSPECIFIED" ? "Currency unknown · Total withheld" : exactAmount(value)}
    </p>
    <p className="text-xs">{formatCountOfTotal(count, counted, "account")}{count < counted ? " · Incomplete" : ""}{leftOut > 0 ? ` · ${leftOut} left out` : ""}</p>
    <p className="text-xs text-muted-foreground">{dates}</p>
  </div>;
}

function Accounts({ row }: { row: TreasuryCurrencyEvidence }) {
  const [filter, setFilter] = useState("");
  const [gaps, setGaps] = useState(false);
  const accounts = row.accounts.filter(account => (!gaps || account.pendingSettlement == null)
    && [account.accountCode, account.structure, account.source].some(value => value?.toLowerCase().includes(filter.trim().toLowerCase())));
  return <>
    <div className="flex flex-wrap items-end gap-3 text-sm">
      <label>Find account, structure or source<Input type="search" value={filter} onChange={event => setFilter(event.target.value)} /></label>
      <label className="flex items-center gap-2 py-2"><input type="checkbox" checked={gaps} onChange={event => setGaps(event.target.checked)} />Missing cash or settlement</label>
    </div>
    <p role="status" className="text-xs">{formatCountOfTotal(accounts.length, row.accounts.length, "account")} shown. Filters leave currency totals unchanged.</p>
    {!accounts.length ? <p>No matching accounts. Change the search or coverage filter.</p> :
      <ul className="divide-y divide-border" aria-label={`${row.currency} accounts`}>
        {accounts.map((account, index) => <li key={account.snapshotId ?? index} className="space-y-2 py-3 text-sm">
          <div className="grid gap-2 sm:grid-cols-3">
            <div className="break-words"><strong>{account.accountCode}</strong><p>{account.structure}</p></div>
            <div className="sm:text-right">Cash · {row.currency}<p className="break-all font-mono">{exactAmount(account.cash)}</p></div>
            <div className="sm:text-right">Pending · {row.currency}<p className="break-all font-mono">{exactAmount(account.pendingSettlement)}</p></div>
          </div>
          {account.leftOutReason && <p>Not in the totals. {account.leftOutReason}</p>}
          {account.asOfDate ? <div className="break-words text-xs text-muted-foreground">
            <p>{account.source || "Source unavailable"} · As of {account.asOfDate} · Recorded {formatUtcTimestamp(new Date(account.recordedAt!), { precision: "second" })}</p>
            <p className="break-all">Snapshot {account.snapshotId}</p>
          </div> : <p>No balance observation</p>}
        </li>)}
      </ul>}
  </>;
}
