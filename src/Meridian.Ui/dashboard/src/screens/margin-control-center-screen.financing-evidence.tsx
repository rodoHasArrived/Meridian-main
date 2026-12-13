import { useId, useState } from "react";
import { createPortal } from "react-dom";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { Sheet, SheetBody, SheetCloseButton, SheetContent, SheetDescription, SheetHeader, SheetTitle } from "@/components/ui/sheet";
import { StatusBanner } from "@/components/ui/status-banner";
import { parseExactDecimal } from "@/lib/exact-decimal";
import { formatMoney, formatUtcTimestamp } from "@/lib/format";
import type { FinancingBorrowFeeCheck, FinancingCostAccount, FinancingCostCenter, FinancingCostCurrency, FinancingEvent } from "@/types";

export interface FinancingSelection {
  account: FinancingCostAccount;
  row: FinancingCostCurrency;
  check?: FinancingBorrowFeeCheck;
}

const kinds: Record<string, string> = {
  MarginInterest: "Margin interest", CreditInterest: "Credit interest",
  BorrowFee: "Borrow fee", BorrowRebate: "Borrow rebate"
};
const bases: Record<string, string> = {
  Charged: "Charged", Accrued: "Accrued · excluded", Unclassified: "Basis unknown · excluded"
};

// Use the server's decimal strings directly. The currency is in the heading and beside each amount.
function Amount({ value, currency, signed = true }: { value: string | number | null; currency: string | null; signed?: boolean }) {
  const decimals = Math.max(2, parseExactDecimal(value)?.scale ?? 0);
  return <span className="break-all font-mono tabular-nums">
    {value == null ? "Not reported" : formatMoney(value, { currency: null, decimals, signed })}
    {value != null && currency && <span className="text-xs"> {currency}</span>}
  </span>;
}

function EventLine({ event, currency }: { event: FinancingEvent; currency: string | null }) {
  return <li className="py-2">
    <div className="flex flex-wrap items-baseline justify-between gap-2">
      <span className="break-all font-medium">{kinds[event.kind] ?? event.kind}{event.symbol && ` · ${event.symbol}`}</span>
      <Amount value={event.signedAmount} currency={currency} />
    </div>
    <div className="flex flex-wrap justify-between gap-x-3 text-xs text-muted-foreground">
      <time dateTime={event.effectiveAtUtc}>{formatUtcTimestamp(new Date(event.effectiveAtUtc))}</time>
      <span>{bases[event.basis] ?? "Basis unavailable"}</span>
    </div>
    <details className="mt-1 text-xs">
      <summary className="cursor-pointer break-all text-primary">Statement source · {event.eventId || "Event ID unavailable"}</summary>
      <dl className="mt-1 grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 border-l-2 border-border pl-3">
        <dt>Effective</dt><dd className="break-all"><time dateTime={event.effectiveAtUtc} title={event.effectiveAtUtc}>{formatUtcTimestamp(new Date(event.effectiveAtUtc), { precision: "millisecond" })}</time></dd>
        <dt>Retained</dt><dd className="break-all"><time dateTime={event.retainedAtUtc} title={event.retainedAtUtc}>{formatUtcTimestamp(new Date(event.retainedAtUtc), { precision: "millisecond" })}</time></dd>
        <dt>Statement</dt><dd className="break-all font-mono">{event.evidencePath}</dd>
      </dl>
      <p className="mt-1 text-muted-foreground">Values are as retained. A connector can assign an ID or use a default timestamp or zero for missing input. Check the original statement before acting.</p>
    </details>
  </li>;
}

function FeeContext({ check }: { check: FinancingBorrowFeeCheck }) {
  const comparable = check.currency && (check.status === "Matched" || check.status === "Differs");
  return <div className="space-y-1 border-l-2 border-primary pl-3 text-sm">
    <h3 className="break-all font-semibold">{check.symbol} · {check.latestFeeDate} UTC</h3>
    <p>The fee check uses the magnitude of the day’s net signed borrow fees. Check figures may be rounded.</p>
    {check.currency && <p>Latest daily fee <Amount value={check.latestDailyFee} currency={check.currency} signed={false} /> ·
      Stated daily cost <Amount value={check.reportedDailyCost} currency={check.currency} signed={false} /> ·
      Snapshot {check.snapshotDate ?? "unavailable"}</p>}
    {comparable ? <p>{check.status} · Fee less cost <Amount value={check.variance} currency={check.currency} /> ·
      Tolerance <Amount value={check.tolerance} currency={check.currency} signed={false} /></p>
      : <p>{check.status === "DatesTooFarApart" ? "Dates are too far apart for comparison."
        : check.status === "FeeWithoutBorrow" ? "The latest statement has no corresponding borrow."
        : "No supported comparison with a stated daily cost."}</p>}
  </div>;
}

export function FinancingEvidenceSheet({ selection, center, stale, close }: {
  selection: FinancingSelection; center: FinancingCostCenter; stale: boolean; close: () => void;
}) {
  const { account, row, check } = selection;
  const [filter, setFilter] = useState(check ? "fee" : "all");
  const [search, setSearch] = useState("");
  const title = useId();
  const evidence = row.evidence;
  if (!evidence) return null;

  const total = row.chargedEventCount + row.accruedEventCount + row.unclassifiedEventCount;
  const events = evidence.events;
  const term = search.trim().toLowerCase();
  const matches = events.map((event, index) => ({ event, index })).filter(({ event }) => {
    if (filter === "fee" && check) {
      if (event.basis !== "Charged" || event.kind !== "BorrowFee" ||
          event.symbol?.trim().toUpperCase() !== check.symbol.trim().toUpperCase() ||
          event.effectiveAtUtc.slice(0, 10) !== check.latestFeeDate) return false;
    } else if (filter !== "all" && event.basis !== filter) return false;
    return !term || [event.eventId, event.symbol, event.evidencePath, kinds[event.kind], event.effectiveAtUtc]
      .some(field => field?.toLowerCase().includes(term));
  });

  return createPortal(<Sheet open onOpenChange={close}>
    <SheetContent aria-labelledby={title}>
      <SheetHeader className="pr-14">
        <SheetCloseButton label="Close financing events" onClick={close} />
        <SheetTitle id={title}>Financing events</SheetTitle>
        <SheetDescription className="break-all">{account.providerId} · {account.accountId} · {row.currency ?? "Currency not stated"}</SheetDescription>
      </SheetHeader>
      <SheetBody className="min-w-0 text-sm">
        {stale && <StatusBanner tone="warning" title="Refresh failed. These are the last loaded figures." />}
        {account.activityComplete !== true && <StatusBanner tone="warning" title={account.activityComplete === false
          ? "Provider activity is incomplete. Charges may be missing." : "Activity completeness was not reported."} />}
        {!row.currency && <StatusBanner tone="warning" title="Currency is unknown. These events may use different units. Sums are withheld." />}
        <div className="space-y-2">
          <h3 className="font-semibold">Full period · {center.fromDate ?? "Earliest retained"} to {center.toDate ?? "latest retained"} (UTC)</h3>
          <dl className="divide-y divide-border border-y border-border">
            {([
              ["Charged net", row.chargedEventCount, evidence.chargedNet],
              ["Accrued", row.accruedEventCount, evidence.accruedNotCharged],
              ["Basis unknown", row.unclassifiedEventCount, evidence.unclassifiedBasis]
            ] as const).map(([label, count, value]) => <div key={label} className="flex flex-wrap justify-between gap-2 py-1.5">
              <dt>{label} ({count})</dt>
              <dd className={label === "Charged net" ? "font-semibold" : ""}>
                {row.currency ? <Amount value={value} currency={row.currency} /> : "No common unit"}
              </dd>
            </div>)}
          </dl>
          <p className="text-xs text-muted-foreground">Only charged events enter net. Negative charges mean cash out.
            Retained activity does not establish ledger reconciliation. Read {formatUtcTimestamp(new Date(center.generatedAtUtc))}.</p>
        </div>
        {check && <FeeContext check={check} />}
        {events.length < total && <StatusBanner tone="warning" title={`Only the latest ${events.length} of ${total} events are shown.`}
          detail="Filters apply to these events only. Close and narrow the UTC dates to inspect earlier activity. Even one day can exceed the limit." />}
        <div className="flex flex-wrap gap-3">
          <label className="flex-1 space-y-1 text-xs font-medium">Event group
            <Select value={filter} onChange={e => setFilter(e.target.value)}>
              {check && <option value="fee">Latest fee day · {check.symbol}</option>}
              <option value="all">All events</option>
              <option value="Charged">Charged only</option>
              <option value="Accrued">Accrued only</option>
              <option value="Unclassified">Basis unknown</option>
            </Select>
          </label>
          <label className="flex-1 space-y-1 text-xs font-medium">Find event
            <Input type="search" value={search} onChange={e => setSearch(e.target.value)} placeholder="Symbol, date, ID or source" />
          </label>
        </div>
        <p role="status" className="text-xs text-muted-foreground">
          {matches.length ? `${matches.length} of ${events.length} loaded events · newest effective time first` : "No matching events in the loaded detail. Change the group or search."}
        </p>
        <ol aria-label="Statement events" className="divide-y divide-border">
          {matches.map(({ event, index }) => <EventLine key={index} event={event} currency={row.currency} />)}
        </ol>
      </SheetBody>
    </SheetContent>
  </Sheet>, document.body);
}
