import { useCallback, useEffect, useState } from "react";
import { CalendarClock, FileDiff } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import { preparePeriodAdjustment, schedulePeriodEndMarkReversal } from "@/lib/api";
import { formatEnumLabel } from "@/lib/display-labels";
import { formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import { cn } from "@/lib/utils";
import { formatAccountingDate, formatCount } from "./accounting-screen.formatting";
import type {
  PeriodAdjustmentIntakeResult,
  PeriodEndMarkReversalSchedule,
  PreparePeriodAdjustmentRequest
} from "@/types";

export interface PeriodAdjustmentServices {
  prepare: (request: PreparePeriodAdjustmentRequest) => Promise<PeriodAdjustmentIntakeResult>;
  scheduleMarkReversal: (request: PreparePeriodAdjustmentRequest) => Promise<PeriodEndMarkReversalSchedule>;
}

const defaultPeriodAdjustmentServices: PeriodAdjustmentServices = {
  prepare: (request) => preparePeriodAdjustment(request),
  scheduleMarkReversal: (request) => schedulePeriodEndMarkReversal(request)
};

export interface PeriodAdjustmentDraft {
  ledgerBookId: string;
  sourceJournalEntryId: string;
  targetPeriodId: string;
  accountingDate: string;
  intentId: string;
  reason: string;
  reversePeriodEndMark: boolean;
}

export type PeriodAdjustmentOutcome =
  | { kind: "prepared"; result: PeriodAdjustmentIntakeResult }
  | { kind: "scheduled"; schedule: PeriodEndMarkReversalSchedule };

type StatusTone = "neutral" | "success" | "danger";

const GUID = /^[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}$/i;
const DATE_ONLY = /^\d{4}-\d{2}-\d{2}$/;

export function createPeriodAdjustmentDraft(ledgerBookId: string | null | undefined = null): PeriodAdjustmentDraft {
  return {
    ledgerBookId: ledgerBookId ?? "",
    sourceJournalEntryId: "",
    targetPeriodId: "",
    accountingDate: "",
    intentId: "",
    reason: "",
    reversePeriodEndMark: false
  };
}

/** Returns why the draft cannot be submitted, or null. The server binds the ids as GUIDs. */
export function validatePeriodAdjustmentDraft(draft: PeriodAdjustmentDraft): string | null {
  const problems: string[] = [];
  const guidFields: Array<[string, string]> = [
    [draft.ledgerBookId, "ledger book ID"],
    [draft.sourceJournalEntryId, "source journal entry ID"],
    [draft.targetPeriodId, "target period ID"]
  ];
  for (const [value, label] of guidFields) {
    if (!value.trim()) problems.push(`enter a ${label}`);
    else if (!GUID.test(value.trim())) problems.push(`the ${label} must be a GUID`);
  }
  if (!DATE_ONLY.test(draft.accountingDate.trim())) problems.push("enter an accounting date (YYYY-MM-DD)");
  if (!draft.intentId.trim()) problems.push("enter an intent ID");
  if (!draft.reason.trim()) problems.push("enter a reason");
  if (problems.length === 0) return null;
  const sentence = problems.join("; ");
  return `${sentence.charAt(0).toUpperCase()}${sentence.slice(1)}.`;
}

export function buildPeriodAdjustmentRequest(draft: PeriodAdjustmentDraft): PreparePeriodAdjustmentRequest {
  return {
    ledgerBookId: draft.ledgerBookId.trim(),
    sourceJournalEntryId: draft.sourceJournalEntryId.trim(),
    targetPeriodId: draft.targetPeriodId.trim(),
    accountingDate: draft.accountingDate.trim(),
    intentId: draft.intentId.trim(),
    reason: draft.reason.trim(),
    reversePeriodEndMark: draft.reversePeriodEndMark
  };
}

export function usePeriodAdjustmentPanel(
  defaultLedgerBookId: string | null | undefined,
  services: PeriodAdjustmentServices = defaultPeriodAdjustmentServices
) {
  const [draft, setDraft] = useState<PeriodAdjustmentDraft>(() => createPeriodAdjustmentDraft(defaultLedgerBookId));
  const [busy, setBusy] = useState(false);
  const [statusText, setStatusText] = useState<string | null>(null);
  const [statusTone, setStatusTone] = useState<StatusTone>("neutral");
  const [outcome, setOutcome] = useState<PeriodAdjustmentOutcome | null>(null);

  // Prefill the ledger book from the loaded close plan without overwriting an operator's entry.
  useEffect(() => {
    if (defaultLedgerBookId) {
      setDraft((current) => (current.ledgerBookId ? current : { ...current, ledgerBookId: defaultLedgerBookId }));
    }
  }, [defaultLedgerBookId]);

  const updateDraft = useCallback((patch: Partial<PeriodAdjustmentDraft>) => {
    setDraft((current) => ({ ...current, ...patch }));
  }, []);

  const validation = validatePeriodAdjustmentDraft(draft);
  const submitDisabledReason = busy ? "A period adjustment request is running." : validation;

  const submit = useCallback(async () => {
    if (validation || busy) {
      setStatusText(validation);
      setStatusTone("danger");
      return;
    }
    const request = buildPeriodAdjustmentRequest(draft);
    setBusy(true);
    setStatusText(null);
    setStatusTone("neutral");
    try {
      if (request.reversePeriodEndMark) {
        const schedule = await services.scheduleMarkReversal(request);
        setOutcome({ kind: "scheduled", schedule });
        setStatusText(`Scheduled the period-end mark reversal${schedule.periodId ? ` for period ${schedule.periodId}` : ""}.`);
        setStatusTone("success");
      } else {
        const result = await services.prepare(request);
        setOutcome({ kind: "prepared", result });
        setStatusText(
          `Prepared ${formatCount(result.created.length, "adjustment draft")}; ${formatCount(result.skipped.length, "source")} skipped. Drafts still need independent approval and posting.`
        );
        setStatusTone(result.created.length > 0 ? "success" : "neutral");
      }
    } catch (error) {
      setOutcome(null);
      setStatusText(error instanceof Error && error.message ? error.message : "The period adjustment could not be prepared.");
      setStatusTone("danger");
    } finally {
      setBusy(false);
    }
  }, [busy, draft, services, validation]);

  return { draft, busy, statusText, statusTone, outcome, submitDisabledReason, updateDraft, submit };
}

const ID_FIELDS: ReadonlyArray<{ field: "ledgerBookId" | "sourceJournalEntryId" | "targetPeriodId" | "intentId"; label: string }> = [
  { field: "ledgerBookId", label: "Ledger book ID" },
  { field: "sourceJournalEntryId", label: "Source journal entry ID" },
  { field: "targetPeriodId", label: "Target period ID" },
  { field: "intentId", label: "Intent ID" }
];

export function AccountingPeriodAdjustmentsPanel({
  ledgerBookId,
  services
}: {
  ledgerBookId?: string | null;
  services?: PeriodAdjustmentServices;
}) {
  const panel = usePeriodAdjustmentPanel(ledgerBookId, services);
  const { draft } = panel;
  return (
    <section
      className="rounded-md border border-border/70 bg-secondary/15 px-3 py-3"
      aria-labelledby="accounting-period-adjustments-heading"
    >
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="min-w-0">
          <h4 id="accounting-period-adjustments-heading" className="text-sm font-semibold">Prior-period adjustment</h4>
          <p className="text-xs text-muted-foreground">
            Drafts a source-linked inverse in an open period. Closed source journals stay unchanged.
          </p>
        </div>
        <Badge variant={draft.reversePeriodEndMark ? "warning" : "outline"}>
          {draft.reversePeriodEndMark ? "Mark reversal" : "Delta adjustment"}
        </Badge>
      </div>
      <form
        className="mt-3 grid gap-3"
        aria-label="Prior-period adjustment request"
        onSubmit={(event) => {
          event.preventDefault();
          void panel.submit();
        }}
      >
        <div className="grid gap-2 md:grid-cols-2 xl:grid-cols-3">
          {ID_FIELDS.map(({ field, label }) => (
            <label key={field} className="space-y-1 text-sm">
              <span className="text-xs font-semibold uppercase text-muted-foreground">{label}</span>
              <Input value={draft[field]} onChange={(event) => panel.updateDraft({ [field]: event.target.value })} />
            </label>
          ))}
          <label className="space-y-1 text-sm">
            <span className="text-xs font-semibold uppercase text-muted-foreground">Accounting date</span>
            <Input type="date" value={draft.accountingDate} onChange={(event) => panel.updateDraft({ accountingDate: event.target.value })} />
          </label>
        </div>
        <TextArea label="Reason" rows={2} value={draft.reason} onChange={(event) => panel.updateDraft({ reason: event.target.value })} />
        <Checkbox
          label="Reverse period-end mark"
          hint="Schedules the reversal of the source period-end mark instead of preparing a delta adjustment."
          checked={draft.reversePeriodEndMark}
          onCheckedChange={(checked) => panel.updateDraft({ reversePeriodEndMark: checked })}
        />
        <div className="flex flex-wrap items-center gap-2">
          <Button
            type="submit"
            size="sm"
            disabled={Boolean(panel.submitDisabledReason)}
            disabledReason={panel.submitDisabledReason ?? undefined}
            busy={panel.busy}
            busyLabel={draft.reversePeriodEndMark ? "Scheduling mark reversal" : "Preparing adjustment"}
          >
            {draft.reversePeriodEndMark
              ? <CalendarClock className="h-3.5 w-3.5" aria-hidden="true" />
              : <FileDiff className="h-3.5 w-3.5" aria-hidden="true" />}
            {draft.reversePeriodEndMark ? "Schedule mark reversal" : "Prepare adjustment"}
          </Button>
          {panel.submitDisabledReason && !panel.busy ? <p className="text-xs text-muted-foreground">{panel.submitDisabledReason}</p> : null}
        </div>
      </form>
      {panel.statusText ? (
        <div
          role={panel.statusTone === "danger" ? "alert" : "status"}
          className={cn(
            "mt-3 rounded-md border px-3 py-2 text-sm",
            panel.statusTone === "success" && "border-success/30 bg-success/10 text-success",
            panel.statusTone === "danger" && "border-danger/30 bg-danger/10 text-danger",
            panel.statusTone === "neutral" && "border-border/70 bg-secondary/20 text-muted-foreground"
          )}
        >
          {panel.statusText}
        </div>
      ) : null}
      {panel.outcome ? <PeriodAdjustmentOutcomeView outcome={panel.outcome} /> : null}
    </section>
  );
}

function PeriodAdjustmentOutcomeView({ outcome }: { outcome: PeriodAdjustmentOutcome }) {
  if (outcome.kind === "scheduled") {
    const { schedule } = outcome;
    return (
      <div className="mt-3 grid gap-1 rounded-md border border-border/70 bg-background/45 px-3 py-2 text-sm" aria-label="Scheduled mark reversal">
        <div className="flex flex-wrap items-center gap-2">
          <span className="font-semibold">Schedule</span>
          <span className="break-all font-mono text-xs">{schedule.scheduleId || VALUE_STATE_LABELS.unavailable}</span>
          <Badge variant="outline">{formatEnumLabel(schedule.state, VALUE_STATE_LABELS.unavailable)}</Badge>
        </div>
        <div className="text-muted-foreground">
          Due {formatAccountingDate(schedule.dueDate)}
          {schedule.scheduledForUtc ? `; runs ${formatTimestamp(schedule.scheduledForUtc)}` : ""}
        </div>
        {schedule.lastSummary ? <p className="text-muted-foreground">{schedule.lastSummary}</p> : null}
        {schedule.blockers.length > 0 ? (
          <ul className="list-disc pl-5 text-warning" aria-label="Schedule blockers">
            {schedule.blockers.map((blocker) => <li key={blocker}>{blocker}</li>)}
          </ul>
        ) : null}
      </div>
    );
  }

  const { result } = outcome;
  return (
    <div className="mt-3 grid gap-2 text-sm">
      {result.created.length > 0 ? (
        <ul className="grid gap-1" aria-label="Prepared adjustment drafts">
          {result.created.map((draft) => (
            <li key={draft.journalEntryId} className="flex flex-wrap items-center gap-2 rounded-md border border-border/70 bg-background/45 px-3 py-2">
              <span className="break-all font-mono text-xs">{draft.journalEntryId}</span>
              <Badge variant={draft.status === "NeedsFix" ? "warning" : "outline"}>{formatEnumLabel(draft.status)}</Badge>
              <span className="text-muted-foreground">{formatAccountingDate(draft.accountingDate)}</span>
              {draft.memo ? <span className="text-muted-foreground">{draft.memo}</span> : null}
            </li>
          ))}
        </ul>
      ) : null}
      {result.skipped.length > 0 ? (
        <ul className="grid gap-1" aria-label="Skipped adjustment sources">
          {result.skipped.map((skip) => (
            <li key={`${skip.journalEntryId}:${skip.idempotencyKey}`} className="rounded-md border border-warning/30 bg-warning/10 px-3 py-2">
              <span className="break-all font-mono text-xs">{skip.journalEntryId}</span>
              {skip.existingStatus ? <Badge className="ml-2" variant="outline">{formatEnumLabel(skip.existingStatus)}</Badge> : null}
              <p className="mt-1 text-muted-foreground">{skip.reason}</p>
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}
