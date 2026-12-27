import { useId } from "react";
import { Link } from "react-router-dom";
import { PeriodComparisonPanel, accountingAmount } from "@/components/meridian/period-comparison-panel";
import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { DatePicker } from "@/components/ui/date-picker";
import { FormRow } from "@/components/ui/form";
import type { FundNavKnownOn, FundNavLateJournal, getNavKnownOn } from "@/lib/api/period-comparison.api";
import { formatCount, formatUtcDate, formatUtcTimestamp } from "@/lib/format";
import { defaultMaterialityPolicyForClass } from "@/lib/reporting-materiality";
import { isIsoDate } from "@/lib/reporting-periods";
import { usePeriodComparison } from "@/lib/use-period-comparison";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";

const NAV_MATERIALITY = defaultMaterialityPolicyForClass("Portfolio");
const dayLabel = (isoDate: string) => formatUtcDate(new Date(`${isoDate}T00:00:00Z`));

/**
 * Ledger NAV on one date as recorded by now, against the same date as recorded by the end of an
 * earlier day. The later journals listed below are the whole difference.
 */
export function NavKnownOn({ fundProfileId, navDate, knownOn, onChange, service }: {
  fundProfileId: string;
  navDate: string;
  knownOn: string;
  onChange: (key: "navDate" | "knownOn", value: string) => void;
  service: typeof getNavKnownOn;
}) {
  const id = useId();
  const invalid = [navDate, knownOn].some((date) => date && !isIsoDate(date));
  const ready = Boolean(navDate && knownOn && !invalid);
  const state = usePeriodComparison<FundNavKnownOn>(ready ? JSON.stringify({ fundProfileId, navDate, knownOn }) : null,
    (options) => service({ fundProfileId, navDate, knownOn }, options));
  return <section aria-label="NAV as known on an earlier date" className="space-y-3 rounded-md border p-3">
    <h3 className="text-sm font-medium">NAV as known on an earlier date</h3>
    <div className="grid gap-3 sm:grid-cols-2">
      <FormRow label="NAV date" labelFor={`${id}-nav`} hint="The date the NAV is for.">
        <DatePicker id={`${id}-nav`} value={isIsoDate(navDate) ? navDate : null} placeholder="Choose a date" onChange={(value) => onChange("navDate", value)} />
      </FormRow>
      <FormRow label="As known on" labelFor={`${id}-known`} hint="Counts journals recorded by the end of this day (UTC).">
        <DatePicker id={`${id}-known`} value={isIsoDate(knownOn) ? knownOn : null} placeholder="Choose a date" onChange={(value) => onChange("knownOn", value)} />
      </FormRow>
    </div>
    {invalid ? <p role="alert" className="text-sm">Invalid date. Choose both dates from the calendar.</p>
      : !ready ? <p role="status" className="text-sm text-muted-foreground">Choose both dates to compare what was recorded then with what is recorded now.</p>
        : <>
          <PeriodComparisonPanel title="Recorded then and now" workbenchId="portfolio-nav-known-on" state={state} onRetry={state.retry}
            policy={NAV_MATERIALITY} currentLabel="Recorded by now" priorLabel={`Recorded by ${dayLabel(knownOn)}`} />
          {state.result ? <LateJournals result={state.result} knownOn={dayLabel(knownOn)} fundProfileId={fundProfileId} /> : null}
        </>}
  </section>;
}

function LateJournals({ result, knownOn, fundProfileId }: { result: FundNavKnownOn; knownOn: string; fundProfileId: string }) {
  const { lateJournalCount: count, lateJournals: journals, status } = result;
  if (count === null) return null;
  if (count === 0) return <p role="status" className="text-sm">No journal for this date was recorded later. Both figures are the same.</p>;
  const title = `Journals recorded after ${knownOn}`;
  return <section aria-label={title} className="space-y-2">
    <h4 className="text-sm font-medium">{title}: {formatCount(count)}</h4>
    {status === "Ready" ? <p className="text-sm text-muted-foreground">Together they account for the whole difference. Some may not change NAV, and some may cancel out.</p> : null}
    {result.lateJournalsWithheld ? <p className="text-sm">You need ledger report access to see the journals.</p> : <>
      {journals.length < count ? <p className="text-sm">Showing the {formatCount(journals.length)} most recently recorded.</p> : null}
      <DenseDataTable<FundNavLateJournal> ariaLabel={title} rows={journals} getRowId={(journal) => journal.journalEntryId} emptyText="The journals were not supplied."
        columns={[
          { id: "date", label: "Journal date", render: (journal) => formatUtcDate(new Date(journal.accountingTimestamp)) },
          // UTC, because the cut-off is the end of a UTC day.
          { id: "recorded", label: "Recorded", render: (journal) => formatUtcTimestamp(new Date(journal.recordedAt)) },
          { id: "description", label: "Journal", rowHeader: true, render: (journal) => <Link className="underline underline-offset-2"
            to={`${WORKSTATION_ROUTE_CATALOG.accountingJournalEntryDetail}?${new URLSearchParams({ journalEntryId: journal.journalEntryId, periodId: journal.periodId, fundProfileId })}`}>
            {journal.description || "No description"}</Link> },
          { id: "debits", label: "Total debits (book currency)", numeric: true, render: (journal) => accountingAmount(journal.totalDebits) }
        ]} />
    </>}
  </section>;
}
