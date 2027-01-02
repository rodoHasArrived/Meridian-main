import { useEffect, useId, useRef, useState, type FormEvent } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { describeApiError } from "@/lib/api-errors";
import { getSecurityBondReadiness, type BondWorkflowAssessment, type SecurityBondReadiness } from "@/lib/api/security-bond-readiness.api";
import { utcInstantFromLocalInput } from "@/lib/bond-decimal-format";

interface Props {
  securityId: string;
  fundProfileId: string | null;
  load?: typeof getSecurityBondReadiness;
}

type State = { status: "idle" | "loading" } | { status: "error"; message: string } | { status: "checked"; result: SecurityBondReadiness };
const tones = { Ready: "success", Blocked: "warning", Unsupported: "outline", Unavailable: "danger" } as const;

function Assessment({ row }: { row: BondWorkflowAssessment }) {
  const income = row.workflow === "ContractualIncomeProjection";
  return (
    <li className="grid min-w-0 gap-1 py-3 sm:grid-cols-[minmax(12rem,1fr)_minmax(0,2fr)] sm:gap-4">
      <div className="flex flex-wrap items-baseline gap-2">
        <h4 className="font-medium">{income ? "Contractual income projection" : "Quoted valuation"}</h4>
        <Badge variant={tones[row.status]}>{row.status}</Badge>
      </div>
      <div className="min-w-0 space-y-1 break-words">
        <p>{row.reason}</p>
        <div className="flex flex-wrap gap-x-3 gap-y-1 text-xs text-muted-foreground">
          {row.evidenceAsOf && (
            <span>{income ? "Source assigned" : "Price observed"} <TimeText value={row.evidenceAsOf} precision="second" /></span>
          )}
          {row.modelVersion && <span>Model {row.modelVersion}</span>}
          <span className="font-mono">{row.code}</span>
        </div>
      </div>
    </li>
  );
}

/** Key by session, instrument revision and pricing scope so neither values nor pending reads cross selections. */
export function SecurityBondReadinessPanel({ securityId, fundProfileId, load = getSecurityBondReadiness }: Props) {
  const id = useId();
  const [dates, setDates] = useState(() => {
    const now = new Date().toISOString().slice(0, 19);
    return { asOf: now, knownAt: now };
  });
  const [state, setState] = useState<State>({ status: "idle" });
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);

  function edit(key: keyof typeof dates, value: string) {
    pending.current?.abort();
    setDates(previous => ({ ...previous, [key]: value }));
    setState({ status: "idle" });
  }

  async function check(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    const asOf = utcInstantFromLocalInput(dates.asOf);
    const knownAt = utcInstantFromLocalInput(dates.knownAt);
    if (!Number.isFinite(Date.parse(asOf)) || !Number.isFinite(Date.parse(knownAt)) || Date.parse(knownAt) > Date.now()) {
      setState({ status: "error", message: "Enter both dates in UTC. The knowledge cutoff cannot be in the future." });
      return;
    }
    setState({ status: "loading" });
    try {
      const result = await load({ securityId, fundProfileId, asOf, knownAt }, controller.signal);
      if (!controller.signal.aborted) setState({ status: "checked", result });
    } catch (error) {
      if (!controller.signal.aborted) {
        setState({ status: "error", message: describeApiError(error, "Could not verify this bond’s inputs. Check again.").summary });
      }
    }
  }

  const result = state.status === "checked" ? state.result : null;
  return (
    <section aria-labelledby={id} className="min-w-0 space-y-3 rounded-md border border-border p-4 text-sm xl:col-span-2">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h3 id={id} className="text-base font-semibold">Bond workflow readiness</h3>
        <span className="break-all text-muted-foreground">{fundProfileId ? `Pricing fund · ${fundProfileId}` : "Security-wide pricing"}</span>
      </div>
      <p className="text-muted-foreground">
        Check the terms effective on the economic date using evidence recorded by the knowledge cutoff.
        These checks do not authorize trades, income recognition or posting.
      </p>
      <form className="flex flex-wrap items-end gap-3" onSubmit={check}>
        <FormRow label="Economic date (UTC)" labelFor={`${id}-as-of`}>
          <Input id={`${id}-as-of`} type="datetime-local" step="1" required value={dates.asOf} onChange={e => edit("asOf", e.target.value)} />
        </FormRow>
        <FormRow label="Knowledge cutoff (UTC)" labelFor={`${id}-known-at`}>
          <Input id={`${id}-known-at`} type="datetime-local" step="1" required value={dates.knownAt} onChange={e => edit("knownAt", e.target.value)} />
        </FormRow>
        <Button type="submit" disabled={state.status === "loading"}>
          {state.status === "loading" ? "Checking…" : state.status === "idle" ? "Check readiness" : "Check again"}
        </Button>
      </form>
      {state.status === "error" && <StatusBanner tone="danger" role="alert" title="Check unavailable" detail={state.message} />}
      <div aria-live="polite" aria-atomic="true">
        {state.status === "loading" && <p role="status">Checking the schedule and price…</p>}
        {result && (
          <>
            <div className="flex flex-wrap gap-x-4 gap-y-1 text-muted-foreground">
              {result.securityVersion ? <strong className="text-foreground">Revision {result.securityVersion}</strong> : "No verified revision"}
              {result.couponKind && <span>{result.couponKind} rate</span>}
              {result.termsValidFrom && <span>Effective <TimeText value={result.termsValidFrom} precision="second" /></span>}
              {result.termsRecordedAt && <span>Recorded <TimeText value={result.termsRecordedAt} precision="second" /></span>}
            </div>
            <ul className="mt-2 divide-y divide-border border-t border-border">
              {result.workflows.map(row => <Assessment key={row.workflow} row={row} />)}
            </ul>
          </>
        )}
      </div>
    </section>
  );
}
