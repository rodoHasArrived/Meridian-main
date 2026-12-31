import { useEffect, useId, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { FormRow } from "@/components/ui/form";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { acceptStatementGap, getStatementGaps, type StatementGap } from "@/lib/api/ledger-month-close.api";
import type { LedgerMonthClose } from "@/types/ledger-month-close";

const DATASETS = [["Activity", "Activity"], ["Positions", "Holdings"], ["Cash", "Cash balance"]] as const;
const KINDS: Record<string, string> = {
  MissingAccount: "no statement imported", Gap: "days without a statement", Overlap: "two statements overlap", StaleSource: "past its deadline",
  ChangedMapping: "file layout or account link changed", IncompletePages: "statement not complete"
};

/** Lists what an account's statements must cover for the month, and accepts a gap with a written reason. */
export function ExpectedStatements({ month, accountId, disabled, onExpect, onAccepted }: {
  month: LedgerMonthClose; accountId: string; disabled: boolean; onExpect: (datasets: string[]) => void; onAccepted: () => void;
}) {
  const fieldId = useId();
  const [open, setOpen] = useState(false);
  const [chosen, setChosen] = useState<string[]>(DATASETS.map(([value]) => value));
  const [gaps, setGaps] = useState<StatementGap[] | null>(null);
  const [reason, setReason] = useState("");
  const [saving, setSaving] = useState(false);
  const [failure, setFailure] = useState("");
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  useEffect(() => {
    if (!open) return;
    const controller = new AbortController();
    setGaps(null);
    getStatementGaps(month, accountId, controller.signal)
      .then(result => { if (!controller.signal.aborted) setGaps(result); })
      .catch(() => { if (!controller.signal.aborted) setFailure("The missing statements could not be read. Check the month again."); });
    return () => controller.abort();
  }, [accountId, month, open]);

  const accept = async (gap: StatementGap) => {
    const controller = new AbortController();
    active.current = controller;
    setSaving(true);
    setFailure("");
    try {
      await acceptStatementGap(gap, reason.trim(), controller.signal);
      if (controller.signal.aborted) return;
      setReason("");
      onAccepted();
    } catch {
      if (!controller.signal.aborted) setFailure("The gap was not accepted. Check the month again, because its statements may have changed.");
    } finally {
      if (!controller.signal.aborted) setSaving(false);
    }
  };
  const reasonMissing = reason.trim() ? null : "Write a reason first.";
  const waiting = disabled || saving ? "A request is in progress." : null;

  if (!open) return <Button variant="outline" size="sm" onClick={() => setOpen(true)}>List or accept statements</Button>;
  return <div className="space-y-4 rounded-sm border border-border p-3" role="group" aria-label="Expected statements">
    <fieldset className="space-y-2">
      <legend className="font-medium">This account needs, for the whole month</legend>
      <div className="flex flex-wrap gap-4">{DATASETS.map(([value, label]) => <Checkbox key={value} label={label} checked={chosen.includes(value)}
        onCheckedChange={checked => setChosen(current => checked ? [...current, value] : current.filter(item => item !== value))} />)}</div>
      <p className="text-xs text-muted-foreground">What is already listed stays listed, so choose only what the institution provides.</p>
      <Button size="sm" disabled={!!waiting || chosen.length === 0} disabledReason={waiting ?? "Choose at least one."} onClick={() => onExpect(chosen)}>List these statements</Button>
    </fieldset>
    {failure ? <StatusBanner role="alert" tone="danger" title="Statements not updated" detail={failure} /> : null}
    {gaps && gaps.length > 0 ? <div className="space-y-2">
      <FormRow label="Reason for accepting a gap" labelFor={`${fieldId}-reason`}>
        <Input id={`${fieldId}-reason`} value={reason} maxLength={1000} onChange={event => setReason(event.currentTarget.value)} />
      </FormRow>
      <ul className="space-y-2">{gaps.map(gap => {
        const text = `${DATASETS.find(([value]) => value === gap.dataset)?.[1] ?? gap.dataset}, ${gap.start} to ${gap.end}: ${KINDS[gap.kind] ?? gap.kind}`;
        return <li key={gap.exceptionId} className="flex flex-wrap items-center gap-3">
          <span>{text}</span>
          <Button variant="outline" size="sm" aria-label={`Accept ${text}`} disabled={!!(waiting ?? reasonMissing)} disabledReason={waiting ?? reasonMissing} onClick={() => void accept(gap)}>Accept with this reason</Button>
        </li>;
      })}</ul>
    </div> : null}
  </div>;
}
