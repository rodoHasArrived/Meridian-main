import { useEffect, useId, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Combobox, type ComboboxOption } from "@/components/ui/combobox";
import { listIntegrationBooks } from "@/lib/api/accounting-integration.api";
import type { LedgerBook } from "@/types";
import { FormRow } from "@/components/ui/form";
import { PeriodComparisonPanel } from "@/components/meridian/period-comparison-panel";
import { getFundAccountHeadline, getNavComparison, getNavKnownOn, getNavTrend, type PeriodComparison } from "@/lib/api/period-comparison.api";
import { NavTrendChart } from "@/components/meridian/nav-trend-chart";
import type { ApiRequestOptions } from "@/lib/api";
import { isIsoDate } from "@/lib/reporting-periods";
import { formatDecimal } from "@/lib/format";
import { defaultMaterialityPolicyForClass } from "@/lib/reporting-materiality";
import { usePeriodComparison } from "@/lib/use-period-comparison";
import { Button } from "@/components/ui/button";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { DatePicker } from "@/components/ui/date-picker";
import { FundNavMovement } from "./nav-comparison-screen.movement";
import { NavKnownOn } from "./nav-comparison-screen.known-on";

type NavComparisonService = (query: { fundProfileId: string; baselineAsOf?: string | null }, options?: ApiRequestOptions) => Promise<PeriodComparison>;

const NAV_MATERIALITY = defaultMaterialityPolicyForClass("Portfolio");

/**
 * NAV against a prior date (UX Phase E). Both figures use the ledger source identified by the
 * comparison response. The fund comes from the link or the reporting selection;
 * the prior date defaults to the end of the previous month.
 */
export function NavComparisonScreen({ defaultFundProfileId = null, service = getNavComparison, trendService = getNavTrend, booksService = listIntegrationBooks, headlineService = getFundAccountHeadline, knownOnService = getNavKnownOn }: {
  defaultFundProfileId?: string | null;
  service?: NavComparisonService;
  trendService?: typeof getNavTrend;
  headlineService?: typeof getFundAccountHeadline;
  knownOnService?: typeof getNavKnownOn;
  /** Ledger books, whose fund profiles fill the picker; tests inject fakes. */
  booksService?: () => Promise<LedgerBook[]>;
}) {
  const fundId = useId();
  const dateId = useId();
  const [search, setSearch] = useSearchParams();
  const fundProfileId = search.get("fundProfileId")?.trim() || defaultFundProfileId?.trim() || "";
  const baselineDate = search.get("baselineAsOf") ?? "";
  const books = useLedgerBooks(booksService);
  const profileOptions = fundProfileOptionsFromBooks(books ?? [], fundProfileId);
  const update = (key: string, value: string) => {
    const next = new URLSearchParams(search);
    if (value.trim()) next.set(key, value.trim()); else next.delete(key);
    setSearch(next, { replace: true });
  };
  const invalidDate = Boolean(baselineDate && !isIsoDate(baselineDate));
  const baselineAsOf = baselineDate ? `${baselineDate}T23:59:59.9999999Z` : null;
  const comparison = usePeriodComparison(
    fundProfileId && !invalidDate ? JSON.stringify({ fundProfileId, baselineAsOf }) : null,
    (options) => service({ fundProfileId, baselineAsOf }, options)
  );

  return (
    <div className="space-y-4">
      <Card>
        <CardHeader>
          <CardTitle>NAV vs prior period</CardTitle>
          <CardDescription>Compare retained ledger balances at two dates, in total and by asset class. The comparison identifies the ledger source.</CardDescription>
        </CardHeader>
        <CardContent className="space-y-4">
          <div className="grid gap-3 sm:grid-cols-2">
            <FormRow label="Fund profile" labelFor={fundId}>
              {profileOptions.length > 0 ? (
                <Combobox id={fundId} aria-label="Fund profile" options={profileOptions} value={fundProfileId} placeholder="Choose a fund profile"
                  emptyText="No fund profile matches." onChange={(value) => update("fundProfileId", value)} />
              ) : (
                <Input id={fundId} defaultValue={fundProfileId} placeholder="Fund profile ID"
                  onBlur={(event) => update("fundProfileId", event.target.value)}
                  onKeyDown={(event) => { if (event.key === "Enter") update("fundProfileId", event.currentTarget.value); }} />
              )}
            </FormRow>
            <FormRow label="Prior date" labelFor={dateId} hint="Empty means the end of the previous month.">
              <div className="flex items-center gap-2">
                <DatePicker id={dateId} value={invalidDate ? null : baselineDate || null} placeholder="End of previous month" onChange={(value) => update("baselineAsOf", value)} />
                {baselineDate ? <Button type="button" size="sm" variant="ghost" onClick={() => update("baselineAsOf", "")}>Use previous month-end</Button> : null}
              </div>
            </FormRow>
          </div>
          {fundProfileId ? <>
            {invalidDate ? <p role="alert">Invalid prior date. Choose a calendar date or use the previous month-end.</p>
              : <PeriodComparisonPanel title="NAV comparison" workbenchId="portfolio-nav-comparison" state={comparison}
                  onRetry={comparison.retry} policy={NAV_MATERIALITY} currentLabel="Now" />}
            <FundNavMovement books={books} fundProfileId={fundProfileId}
              from={comparison.result?.baseline?.end} to={comparison.result?.current.end} />
            <AccountHeadline key={fundProfileId} fundProfileId={fundProfileId} load={headlineService} />
            <NavTrendChart fundProfileId={fundProfileId} service={trendService}
              baselineDate={baselineDate || comparison.result?.baseline?.end}
              onBaselineChange={(date) => update("baselineAsOf", date)} />
            <NavKnownOn fundProfileId={fundProfileId} navDate={search.get("navDate") ?? ""} knownOn={search.get("knownOn") ?? ""}
              onChange={update} service={knownOnService} />
          </> : <p role="status" className="text-sm text-muted-foreground">Choose a fund profile to compare its NAV with a prior date.</p>}
        </CardContent>
      </Card>
    </div>
  );
}

function AccountHeadline({ fundProfileId, load }: { fundProfileId: string; load: typeof getFundAccountHeadline }) {
  const [headline, setHeadline] = useState<Awaited<ReturnType<typeof getFundAccountHeadline>> | undefined>();
  useEffect(() => {
    const controller = new AbortController();
    void load(fundProfileId, { signal: controller.signal }).then((value) => {
      if (!controller.signal.aborted) setHeadline(value);
    }).catch(() => {
      if (!controller.signal.aborted) setHeadline(null);
    });
    return () => controller.abort();
  }, [fundProfileId, load]);

  const amount = headline?.amount;
  const dates = headline?.observations?.map((observation) => observation.asOfDate).sort() ?? [];
  const first = dates[0];
  const last = dates.at(-1);
  return (
    <section aria-label="Observed account cash and securities" className="rounded-md border p-3">
      <p className="text-sm font-medium">Observed account cash + securities</p>
      <p className="text-xs text-muted-foreground">Account balance snapshots are separate from ledger NAV and excluded from its change.</p>
      {headline === undefined ? <p role="status">Loading account balances…</p>
        : amount != null && headline?.source === "AccountBalanceSnapshot" && Number.isFinite(amount)
          && headline.fundProfileId.toLowerCase() === fundProfileId.toLowerCase() && headline.currency
          && dates.length > 0 && dates.every(isIsoDate)
          ? <>
            <p>{formatDecimal(amount, 2)} {headline.currency}</p>
            {first && <p className="text-sm text-muted-foreground">
              {first === last ? `Retained account balances for ${first}.` : `Retained account balances dated ${first} through ${last}.`}
            </p>}
            <TechnicalDetails className="mt-2" label="Account snapshot sources">
              <ul className="space-y-1 break-words text-xs">
                {headline.observations.map((observation, index) => <li key={index}>
                  {observation.asOfDate} · {observation.source || "Source unavailable"} · Account {observation.accountId || "unavailable"} · Snapshot {observation.snapshotId || "unavailable"}
                </li>)}
              </ul>
            </TechnicalDetails>
          </>
          : <p role="status">{headline?.unavailableReason ?? "Account headline evidence is unavailable."}</p>}
      {headline?.notes?.map((note) => <p key={note} className="text-sm text-muted-foreground">{note}</p>)}
    </section>
  );
}

/**
 * The ledger books, the only list of fund profiles. Undefined while loading and null when they
 * cannot be read; the profile picker then keeps typed entry.
 */
function useLedgerBooks(load: () => Promise<LedgerBook[]>): LedgerBook[] | null | undefined {
  const [books, setBooks] = useState<LedgerBook[] | null | undefined>();
  useEffect(() => {
    let cancelled = false;
    load().then((rows) => { if (!cancelled) setBooks(Array.isArray(rows) ? rows : null); }).catch(() => { if (!cancelled) setBooks(null); });
    return () => { cancelled = true; };
  }, [load]);
  return books;
}

export function fundProfileOptionsFromBooks(books: readonly LedgerBook[], current: string): ComboboxOption[] {
  const names = new Map<string, string[]>();
  for (const book of books) {
    const id = book.fundProfileId?.trim();
    if (!id) continue;
    names.set(id, [...(names.get(id) ?? []), book.displayName]);
  }
  const options = [...names].map(([value, bookNames]) => ({ value, label: `${bookNames.join(", ")} · ${value}` }))
    .sort((left, right) => left.label.localeCompare(right.label));
  if (options.length > 0 && current && !names.has(current)) options.unshift({ value: current, label: `${current} (from the link)` });
  return options;
}
