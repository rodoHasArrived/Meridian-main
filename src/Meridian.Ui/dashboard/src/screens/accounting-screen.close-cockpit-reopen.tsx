import { LockKeyholeOpen, X } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { TextArea } from "@/components/ui/text-area";
import { SELF_ATTESTED_LABEL } from "@/lib/self-attested";
import { cn } from "@/lib/utils";
import type {
  AccountingClosePeriodReopenDraft,
  AccountingClosePeriodReopenViewModel
} from "./accounting-screen.close-cockpit.reopen";

/** "Reopen period" header action; arms the governed reopen form. */
export function AccountingClosePeriodReopenButton({ reopen }: { reopen: AccountingClosePeriodReopenViewModel | undefined }) {
  if (!reopen) {
    return null;
  }
  return (
    <Button
      type="button"
      size="sm"
      variant="outline"
      disabled={Boolean(reopen.disabledReason) || reopen.armed}
      disabledReason={reopen.disabledReason ?? (reopen.armed ? "Complete or cancel the reopen record below." : undefined)}
      busy={reopen.busy}
      busyLabel="Reopening close period"
      onClick={reopen.begin}
    >
      <LockKeyholeOpen className="h-3.5 w-3.5" aria-hidden="true" />
      {reopen.buttonLabel}
    </Button>
  );
}

const REOPEN_TEXT_FIELDS: ReadonlyArray<{ field: keyof AccountingClosePeriodReopenDraft; label: string; multiline?: boolean }> = [
  { field: "incidentId", label: "Incident ID" },
  { field: "approvalReference", label: "Approval reference" },
  { field: "rationale", label: "Rationale", multiline: true },
  { field: "justification", label: "Justification", multiline: true },
  { field: "impactSummary", label: "Impact summary", multiline: true }
];

/** Status banner plus, while armed, the governed reopen record and its confirm action. */
export function AccountingClosePeriodReopenForm({ reopen }: { reopen: AccountingClosePeriodReopenViewModel | undefined }) {
  if (!reopen) {
    return null;
  }
  return (
    <>
      {reopen.statusText ? (
        <div
          role={reopen.statusTone === "danger" ? "alert" : "status"}
          className={cn(
            "rounded-md border px-3 py-2 text-sm",
            reopen.statusTone === "success" && "border-success/30 bg-success/10 text-success",
            reopen.statusTone === "danger" && "border-danger/30 bg-danger/10 text-danger",
            reopen.statusTone === "neutral" && "border-border/70 bg-secondary/20 text-muted-foreground"
          )}
        >
          {reopen.statusText}
        </div>
      ) : null}
      {reopen.armed ? (
        <form
          className="grid gap-3 rounded-md border border-warning/40 bg-warning/5 px-3 py-3"
          aria-label="Reopen close period record"
          onSubmit={(event) => {
            event.preventDefault();
            void reopen.submit();
          }}
        >
          <div className="text-xs font-semibold uppercase text-muted-foreground">Reopen record</div>
          {reopen.singlePerson ? (
            <>
              <TextArea
                label="Reason for reopening"
                rows={3}
                value={reopen.draft.rationale}
                onChange={(event) => reopen.updateDraft({ rationale: event.target.value })}
              />
              <p className="text-xs text-muted-foreground">
                One person runs this book. The reopen is recorded with your reason and labeled &quot;{SELF_ATTESTED_LABEL}&quot;.
              </p>
            </>
          ) : (
            <div className="grid gap-2 md:grid-cols-2">
              {REOPEN_TEXT_FIELDS.map(({ field, label, multiline }) => multiline ? (
                <TextArea
                  key={field}
                  label={label}
                  rows={2}
                  value={reopen.draft[field]}
                  onChange={(event) => reopen.updateDraft({ [field]: event.target.value })}
                />
              ) : (
                <label key={field} className="space-y-1 text-sm">
                  <span className="text-xs font-semibold uppercase text-muted-foreground">{label}</span>
                  <Input value={reopen.draft[field]} onChange={(event) => reopen.updateDraft({ [field]: event.target.value })} />
                </label>
              ))}
              <TextArea
                label="Evidence links (one per line)"
                rows={2}
                value={reopen.draft.evidenceLinks}
                onChange={(event) => reopen.updateDraft({ evidenceLinks: event.target.value })}
              />
            </div>
          )}
          <div className="flex flex-wrap items-center gap-2">
            <Button
              type="submit"
              size="sm"
              variant="destructive"
              disabled={Boolean(reopen.submitDisabledReason)}
              disabledReason={reopen.submitDisabledReason ?? undefined}
              busy={reopen.busy}
              busyLabel="Reopening close period"
            >
              <LockKeyholeOpen className="h-3.5 w-3.5" aria-hidden="true" />
              Confirm reopen period
            </Button>
            <Button type="button" size="sm" variant="ghost" disabled={reopen.busy} onClick={reopen.cancel}>
              <X className="h-3.5 w-3.5" aria-hidden="true" />
              Cancel
            </Button>
            {reopen.submitDisabledReason ? <p className="text-xs text-muted-foreground">{reopen.submitDisabledReason}</p> : null}
          </div>
        </form>
      ) : null}
    </>
  );
}
