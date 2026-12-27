import { useEffect, useId, useRef, useState } from "react";
import { useLocation } from "react-router-dom";
import { BondOpportunityChanges } from "@/components/meridian/bond-opportunity-changes";
import { BondOpportunitySchedule } from "@/components/meridian/bond-opportunity-schedule";
import type { BondResearchShortlist } from "@/components/meridian/bond-screening-panel";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { FormGrid, FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { LocalDateText } from "@/components/ui/local-date-text";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { describeApiError } from "@/lib/api-errors";
import { pluralizeCount } from "@/lib/format";
import { getBondOpportunityStudy, listBondOpportunityStudies, recheckBondOpportunityStudy } from "@/lib/api/bond-opportunity.api";
import type { BondOpportunityRecheck, BondOpportunityStudy, BondOpportunityStudyList } from "@/types/bond-opportunity.types";
import { BondOpportunityResultView } from "./bond-opportunity-result";

const today = () => new Date().toISOString().slice(0, 10);

/** Reopens saved priced screens exactly as retained, and reruns their criteria at a later date. */
export function BondOpportunityStudies({ savedVersion, onShortlist }: {
  savedVersion: number;
  onShortlist: (shortlist: BondResearchShortlist) => void;
}) {
  const id = useId();
  const [list, setList] = useState<BondOpportunityStudyList | null>(null);
  const [study, setStudy] = useState<BondOpportunityStudy | null>(null);
  const [recheck, setRecheck] = useState<BondOpportunityRecheck | null>(null);
  const [asOf, setAsOf] = useState(today);
  const [settlement, setSettlement] = useState(today);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);

  async function load<T>(read: (options: { signal: AbortSignal }) => Promise<T>, apply: (value: T) => void, failed: string) {
    active.current?.abort();
    const controller = new AbortController(); active.current = controller;
    setPending(true); setError(null);
    try {
      const value = await read({ signal: controller.signal });
      if (!controller.signal.aborted) apply(value);
    } catch (failure) {
      if (!controller.signal.aborted) setError(describeApiError(failure, failed).summary);
    } finally { if (!controller.signal.aborted) setPending(false); }
  }
  const loadList = () => load(listBondOpportunityStudies, setList, "Saved bond studies are unavailable.");
  function recheckStudy(studyId: string) {
    const knownAtUtc = new Date().toISOString();
    return load((options) => recheckBondOpportunityStudy(studyId, { asOf, knownAtUtc, settlementDate: settlement }, options), setRecheck, "The study could not be rechecked.");
  }
  // The operator inbox links here when a scheduled recheck found something.
  const { hash, key } = useLocation();
  const section = useRef<HTMLElement>(null);
  const visited = useRef<string | null>(null);
  const linked = hash === "#saved-bond-studies" ? key : null;
  useEffect(() => {
    if (linked === null || linked === visited.current) return;
    visited.current = linked;
    section.current?.scrollIntoView?.({ block: "start" });
    section.current?.focus({ preventScroll: true });
    void loadList();
  });
  // A study saved beside an open list belongs in it.
  const listed = useRef(savedVersion);
  useEffect(() => {
    if (listed.current === savedVersion) return;
    listed.current = savedVersion;
    void loadList();
  });

  return <section ref={section} id="saved-bond-studies" tabIndex={-1} aria-label="Saved bond studies" className="scroll-mt-24 space-y-3 rounded border border-border p-3">
    <div className="flex flex-wrap items-center justify-between gap-2"><h3 className="text-sm font-semibold">Saved bond studies</h3>
      <Button type="button" size="sm" variant="outline" disabled={pending} onClick={() => void loadList()}>{list ? "Refresh studies" : "Show saved studies"}</Button></div>
    {error ? <StatusBanner role="alert" tone="danger" title={error} /> : null}
    {list?.unreadableStudies ? <StatusBanner tone="warning" title={`${list.unreadableStudies} saved ${list.unreadableStudies === 1 ? "study" : "studies"} failed verification and cannot be opened.`} /> : null}
    {list && !list.studies.length ? <p className="text-sm">No study is saved yet. Price a screen above, then save it.</p> : null}
    {list?.studies.length ? <ul className="space-y-2">{list.studies.map((row) => <li key={row.studyId} className="flex flex-wrap items-center gap-2 text-sm">
      <Button type="button" size="sm" variant="outline" disabled={pending} aria-label={`Open study ${row.name} (${row.studyId.slice(0, 8)})`}
        onClick={() => void load((options) => getBondOpportunityStudy(row.studyId, options), (value) => { setStudy(value); setRecheck(null); }, "The study could not be opened.")}>Open</Button>
      <span>{row.name}</span>{row.runsAwaitingReview ? <Badge variant="warning">{pluralizeCount(row.runsAwaitingReview, "recheck")} to review</Badge>
        : row.monitored ? <Badge variant="outline">Rechecked weekdays</Badge> : null}<span className="text-xs text-muted-foreground">as of <LocalDateText value={row.asOf} /> · {row.shortlisted} of {row.bonds} shortlisted · saved <TimeText value={row.savedAtUtc} /> by {row.savedBy}</span></li>)}</ul> : null}
    {study ? <div className="space-y-3 border-t border-border pt-3">
      <h4 className="text-sm font-semibold">{study.name}</h4>
      <BondOpportunityResultView key={study.studyId} result={study.result} label="Retained study" onShortlist={onShortlist} />
      <BondOpportunitySchedule key={`schedule-${study.studyId}`} studyId={study.studyId} onChanged={() => void loadList()}
        monitored={Boolean(list?.studies.some((row) => row.studyId === study.studyId && (row.monitored || row.runsAwaitingReview)))} />
      <FormGrid columns={3}>
        <FormRow label="Recheck as of" labelFor={`${id}-as-of`}><Input id={`${id}-as-of`} type="date" value={asOf} onChange={(e) => { setAsOf(e.target.value); setRecheck(null); }} /></FormRow>
        <FormRow label="Recheck settlement" labelFor={`${id}-settle`}><Input id={`${id}-settle`} type="date" value={settlement} onChange={(e) => { setSettlement(e.target.value); setRecheck(null); }} /></FormRow>
      </FormGrid>
      <Button type="button" variant="outline" disabled={pending || !asOf || !settlement}
        onClick={() => void recheckStudy(study.studyId)}>Recheck the same criteria</Button>
      {recheck ? <section aria-label="Changes since the study" className="space-y-2">
        <BondOpportunityChanges joined={recheck.joined} left={recheck.left} unresolved={recheck.unresolved} />
        <BondOpportunityResultView result={recheck.result} label="Rechecked screen" onShortlist={onShortlist} />
      </section> : null}
    </div> : null}
  </section>;
}
