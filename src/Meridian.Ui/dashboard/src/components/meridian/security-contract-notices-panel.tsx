import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { LocalDateText } from "@/components/ui/local-date-text";
import { Select } from "@/components/ui/select";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import {
  getSecurityContractNotices, type SecurityContractNotice, type SecurityContractNoticeList, type SecurityNoticeDateRole
} from "@/lib/api/security-contract-notices.api";
import { describeApiError } from "@/lib/api-errors";
import { pluralizeCount } from "@/lib/format";
import { normalizeFundAccountGuid } from "@/lib/fund-account-scope";
import { useFundAccountScopeSelection } from "@/lib/operating-scope/scope-picker-context";
import { passportFieldHref } from "./security-master-finding-links";

const WINDOWS = [30, 60, 90, 180];

const KIND_LABELS: Record<SecurityNoticeDateRole, string> = {
  FirstNotice: "First notice", LastTrade: "Last trade", Expiry: "Expiry", Call: "Call notice", Put: "Put notice", Fixing: "Rate fixing"
};

const columns: DenseDataTableColumn<SecurityContractNotice>[] = [
  { id: "noticeDate", label: "Act by", render: (notice) => <LocalDateText value={notice.noticeDate} /> },
  { id: "daysAway", label: "Days", numeric: true, render: (notice) => notice.daysAway },
  {
    id: "kind", label: "Date", render: (notice) => (
      <>{KIND_LABELS[notice.kind] ?? notice.kind}{notice.deadlineElapsed ? <> <Badge variant="warning">Notice deadline passed</Badge></> : null}</>
    )
  },
  {
    id: "security", label: "Security", rowHeader: true, render: (notice) => (
      <Link to={passportFieldHref(notice.securityId, notice.fieldPath) ?? `/portfolio/asset-detail?securityId=${encodeURIComponent(notice.securityId)}`}>
        {notice.displayName}
      </Link>
    )
  },
  { id: "assetClass", label: "Asset class", render: (notice) => notice.assetClass },
  { id: "contractDate", label: "Contract date", render: (notice) => <LocalDateText value={notice.contractDate} /> }
];

export interface SecurityContractNoticesPanelProps {
  load?: typeof getSecurityContractNotices;
  /** The account whose holdings may limit the list; defaults to the account in the operating scope. */
  accountId?: string | null;
}

/**
 * One list of contract dates that need attention: notice, last trade, expiry, call, put and fixing. It
 * always says which dates it does not cover, so an empty list is not read as nothing due. Read-only.
 */
export function SecurityContractNoticesPanel({ load = getSecurityContractNotices, accountId }: SecurityContractNoticesPanelProps) {
  const scope = useFundAccountScopeSelection();
  const account = accountId ?? normalizeFundAccountGuid(scope?.scope?.fundAccountId) ?? null;
  const [open, setOpen] = useState(false);
  const [days, setDays] = useState(WINDOWS[0]);
  const [heldOnly, setHeldOnly] = useState(false);
  const [list, setList] = useState<SecurityContractNoticeList | null>(null);
  const [error, setError] = useState<string | null>(null);
  const limitTo = heldOnly ? account : null;
  // Without an account "held" names no holdings; reading every security instead would answer another question.
  const needsAccount = heldOnly && account === null;

  useEffect(() => {
    setList(null);
    setError(null);
    if (!open || needsAccount) return;
    const controller = new AbortController();
    load({ days, accountId: limitTo }, controller.signal)
      .then((value) => { if (!controller.signal.aborted) setList(value); })
      .catch((loadError) => {
        if (!controller.signal.aborted) {
          setError(`${describeApiError(loadError, "The contract notice list could not be loaded.").summary} No date-free result is implied.`);
        }
      });
    return () => controller.abort();
  }, [days, limitTo, load, needsAccount, open]);

  return (
    <section id="security-contract-notices" className="scroll-mt-28 rounded border border-border p-4" aria-label="Contract notices">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h2 className="text-base font-semibold">Contract notices</h2>
          <p className="mt-1 text-sm text-muted-foreground">Notice, last trade, expiry, call, put and fixing dates coming up.</p>
        </div>
        <Button variant="outline" size="sm" aria-expanded={open} aria-controls="security-contract-notices-content" onClick={() => setOpen((value) => !value)}>
          {open ? "Close contract notices" : "Open contract notices"}
        </Button>
      </div>
      <div id="security-contract-notices-content" className="mt-4 space-y-3 text-sm" hidden={!open}>
        {!open ? null : (
          <>
            <div className="flex flex-wrap items-center gap-3">
              <Select className="h-9 w-40 text-sm" aria-label="Notice window" value={String(days)} onChange={(event) => setDays(Number(event.target.value))}>
                {WINDOWS.map((window) => <option key={window} value={window}>Next {window} days</option>)}
              </Select>
              <Select className="h-9 w-64 text-sm" aria-label="Securities" value={heldOnly ? "held" : "all"} onChange={(event) => setHeldOnly(event.target.value === "held")}>
                <option value="all">Every active security</option>
                <option value="held" disabled={!account}>{account ? "Held in the selected account" : "Held (choose an account first)"}</option>
              </Select>
            </div>
            {needsAccount ? <p role="status">Choose an account to list the securities it holds.</p> : error ? <p role="alert">{error}</p> : !list ? <p role="status">Reading contract dates…</p> : <NoticeList list={list} />}
          </>
        )}
      </div>
    </section>
  );
}

function NoticeList({ list }: { list: SecurityContractNoticeList }) {
  return (
    <>
      <p data-testid="contract-notice-summary">
        {pluralizeCount(list.notices.length, "date")} from <LocalDateText value={list.asOf} /> to <LocalDateText value={list.through} />, across {list.accountId ? "held" : "active"} securities
        ({list.securitiesRead} read{list.holdingsAsOf ? <>; position statement of <LocalDateText value={list.holdingsAsOf} /></> : null}).
        {list.unidentifiedHoldings > 0 ? ` ${pluralizeCount(list.unidentifiedHoldings, "held position")} could not be matched to a security, so any dates on them are missing.` : ""}
        {" "}Missed notice deadlines stay listed until their contract date.
      </p>
      <DenseDataTable
        columns={columns}
        rows={list.notices}
        getRowId={(notice) => `${notice.securityId}:${notice.kind}:${notice.noticeDate}:${notice.contractDate}`}
        ariaLabel="Contract notices by date"
        emptyText="No covered date falls in this window."
      />
      {list.unresolved.length > 0 ? (
        <section aria-label="Schedules that could not be read">
          <h3 className="font-semibold">{pluralizeCount(list.unresolved.length, "call or put schedule")} could not be read</h3>
          <ul className="mt-1 list-disc space-y-1 pl-5">
            {list.unresolved.map((gap) => <li key={gap.securityId}>{gap.displayName}: {gap.reason}</li>)}
          </ul>
        </section>
      ) : null}
      <div className="grid gap-3 text-muted-foreground sm:grid-cols-2">
        <DateList title="Dates covered" items={list.covered} />
        <DateList title="Not covered" items={list.notCovered} />
      </div>
    </>
  );
}

function DateList({ title, items }: { title: string; items: string[] }) {
  return (
    <section aria-label={title}>
      <h3 className="font-semibold text-foreground">{title}</h3>
      <ul className="mt-1 list-disc space-y-1 pl-5">{items.map((item) => <li key={item}>{item}</li>)}</ul>
    </section>
  );
}
