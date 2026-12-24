/** Fund fees → new schedule: enter the agreed terms, review what each run would draft, then retain exactly that. */
import { useRef, useState } from "react";
import { RetainedEvidenceFields, emptyRetainedEvidence, retainedEvidenceReference } from "@/components/accounting/retained-evidence-fields";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Combobox } from "@/components/ui/combobox";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import { previewFundFeeSchedule, retainFundFeeSchedule, type FundFeeKind, type FundFeePreview, type FundFeePreviewRun, type FundFeeScheduleInput, type FundFeeWorkbench } from "@/lib/api/fund-fees.api";
import { useScopeStructure } from "@/lib/operating-scope/use-scope-structure";
import { CADENCE_LABELS, type FixedAssetError } from "@/screens/fixed-assets.view-model";
import {
  KIND_LABELS, buildFeeInput, describeFundFeeError, feeFormProblem, feePreviewDetail, feePreviewProblem, feePreviewStatus, signedAmount, type FeeForm
} from "@/screens/fund-fees.view-model";
import { FailureBanner } from "@/screens/ledger-book-picker";

const KIND_HELP: Record<FundFeeKind, string> = {
  "management-fee-accrual": "Charged on net assets at the close of the day before each run's first accrual day.",
  "performance-fee-accrual": "Accrued to its total above the high-water mark and hurdle. Each run drafts only the change, and takes back fee that is not crystallized after a loss. Money paid in or out never changes it.",
  "fund-expense-accrual": "An annual amount spread evenly by day."
};

export function FundFeeScheduleForm({ book, today, initial, onCancel, onRetained }: {
  book: FundFeeWorkbench; today: string; initial: FeeForm; onCancel: () => void; onRetained: () => Promise<void>;
}) {
  const [form, setForm] = useState(initial);
  const [evidence, setEvidence] = useState({ ...emptyRetainedEvidence, kind: "Fee agreement" });
  const [preview, setPreview] = useState<{ input: FundFeeScheduleInput; result: FundFeePreview } | null>(null);
  const [reviewed, setReviewed] = useState(false);
  const [busy, setBusy] = useState<"preview" | "retain" | null>(null);
  const [error, setError] = useState<FixedAssetError | null>(null);
  const attempt = useRef(0);
  const { structure, loading } = useScopeStructure(true);
  const entities = structure.status === "ready" ? structure.entities.map((entity) => ({ value: entity.id, label: entity.label })) : [];

  // A preview speaks only for the inputs it was made with.
  const withdraw = () => { attempt.current++; setPreview(null); setReviewed(false); setError(null); };
  const change = (patch: Partial<FeeForm>) => { withdraw(); setForm((current) => ({ ...current, ...patch })); };
  const problem = feeFormProblem(form);
  const expense = form.kind === "fund-expense-accrual";
  const performance = form.kind === "performance-fee-accrual";

  const runPreview = async () => {
    withdraw();
    const current = attempt.current;
    let reference: Record<string, unknown>;
    try {
      reference = retainedEvidenceReference(evidence);
    } catch (failure) {
      setError({ title: "Complete the evidence", detail: failure instanceof Error ? failure.message : "Check the retained evidence.", retryable: false });
      return;
    }
    setBusy("preview");
    try {
      const input = buildFeeInput(form, book, reference);
      const result = await previewFundFeeSchedule(input);
      if (attempt.current === current) setPreview({ input, result });
    } catch (failure) {
      if (attempt.current === current) setError(describeFundFeeError(failure, "Could not preview the schedule"));
    } finally {
      setBusy(null);
    }
  };
  const retain = async () => {
    if (!preview) return;
    setBusy("retain");
    setError(null);
    try {
      await retainFundFeeSchedule(preview.input, preview.result.fingerprint);
      await onRetained();
    } catch (failure) {
      setError(describeFundFeeError(failure, "Could not retain the schedule"));
      setBusy(null);
    }
  };

  const text = (field: "firstRunOn" | "endsOn" | "accrueFrom" | "ratePercent" | "highWaterMark" | "highWaterMarkDate" | "openingBalanceDate" | "hurdleAmount" | "annualAmount" | "expenseId" | "fundAccountId", label: string, help?: string, type?: string) => (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={`ff-${field}`}>{label}</Label>
      <Input id={`ff-${field}`} type={type} value={form[field]} onChange={(event) => change({ [field]: event.target.value })} aria-describedby={help ? `ff-${field}-help` : undefined} />
      {help ? <p id={`ff-${field}-help`} className="text-xs text-muted-foreground">{help}</p> : null}
    </div>
  );
  const columns: DenseDataTableColumn<FundFeePreviewRun>[] = [
    { id: "date", label: "Run date", rowHeader: true, render: (run) => run.effectiveDate },
    { id: "status", label: "Status", render: (run) => { const status = feePreviewStatus(run, today); return <StatusBadge status={status.severity} label={status.label} />; } },
    { id: "from", label: "Accrues from", render: (run) => performance ? "Cumulative" : run.windowStart ?? "Not known" },
    { id: "amount", label: "Amount", numeric: true, render: (run) => signedAmount(run, book.currency) },
    { id: "detail", label: "How it is calculated", render: feePreviewDetail }
  ];
  const blocked = preview ? feePreviewProblem(preview.result.runs) : null;

  return (
    <form aria-label="New fee schedule" className="flex flex-col gap-4 rounded-md border border-border p-3" onSubmit={(event) => { event.preventDefault(); void runPreview(); }}>
      <fieldset disabled={busy !== null} className="flex min-w-0 flex-col gap-4">
        <legend className="mb-2 text-sm font-semibold">New schedule</legend>
        <div className="grid gap-3 sm:grid-cols-3">
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="ff-kind">What to charge</Label>
            <Select id="ff-kind" value={form.kind} onChange={(event) => change({ kind: event.target.value as FundFeeKind })} aria-describedby="ff-kind-help">
              {Object.entries(KIND_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
            </Select>
            <p id="ff-kind-help" className="text-xs text-muted-foreground">{KIND_HELP[form.kind]}</p>
          </div>
          {entities.length > 0 ? <Combobox label="Legal entity" options={entities} value={form.entityId} onChange={(entityId) => change({ entityId })} placeholder="Search entities…" /> : (
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="ff-entity">Legal entity id</Label>
              <Input id="ff-entity" disabled={loading} value={form.entityId} onChange={(event) => change({ entityId: event.target.value })} aria-describedby="ff-entity-help" />
              <p id="ff-entity-help" className="text-xs text-muted-foreground">{loading ? "Loading entity names…" : "Entity names are unavailable, so enter the id."}</p>
            </div>
          )}
          {expense ? text("expenseId", "Expense name", "Such as audit or administration. Each name has its own schedule.") : text("ratePercent", performance ? "Performance fee rate (%)" : "Annual rate (%)")}
          {expense ? text("annualAmount", `Annual amount (${book.currency})`) : null}
          {performance ? text("highWaterMark", `High-water mark (${book.currency})`, "The fund's total net assets to beat, not a price per unit.") : null}
          {performance ? text("highWaterMarkDate", "High-water mark date", "The day the mark was measured, at its close. Net assets already above the mark are charged too.", "date") : null}
          {performance ? text("openingBalanceDate", "Opening balance date (optional)", "Only when the mark was measured before this book's opening balances were posted: the day they made the books complete, not the day later capital was added.", "date") : null}
          {performance ? text("hurdleAmount", `Hurdle amount (${book.currency})`, "Enter 0 when the agreement has none.") : null}
          {performance ? null : (
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="ff-basis">Year basis</Label>
              <Select id="ff-basis" value={form.yearBasisDays} placeholder="As the agreement states" onChange={(event) => change({ yearBasisDays: event.target.value })}>
                {["365", "360", "366"].map((days) => <option key={days} value={days}>{`${days} days`}</option>)}
              </Select>
            </div>
          )}
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="ff-cadence">How often</Label>
            <Select id="ff-cadence" value={form.cadence} onChange={(event) => change({ cadence: event.target.value as FeeForm["cadence"] })}>
              {Object.entries(CADENCE_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
            </Select>
          </div>
          {text("firstRunOn", "First run (a month end)", undefined, "date")}
          {performance ? null : text("accrueFrom", "Accrue from (optional)", "Leave empty to start with the accounting period.", "date")}
          {text("endsOn", "Last run (optional)", "Leave empty to continue. You can end it later.", "date")}
          {text("fundAccountId", "Fund account id (optional)", "Needed only when an account or sleeve owns the book.")}
        </div>
        {performance ? <Checkbox checked={form.crystallize} disabled={busy !== null} onCheckedChange={(crystallize) => change({ crystallize })} label="Crystallize: each posted fee sets the next high-water mark, and later runs measure from it." /> : null}
        <RetainedEvidenceFields value={evidence} onChange={(value) => { withdraw(); setEvidence(value); }} />
        <div className="flex flex-wrap items-center gap-2">
          <Button size="sm" type="submit" busy={busy === "preview"} busyLabel="Calculating…" disabled={busy !== null || problem !== null} disabledReason={problem ?? "Another action is running."}>Preview runs</Button>
          <Button size="sm" type="button" variant="ghost" onClick={onCancel} disabled={busy !== null} disabledReason="Another action is running.">Cancel</Button>
          {problem ? <p className="text-xs text-muted-foreground">{problem}</p> : null}
        </div>
      </fieldset>
      {error ? <FailureBanner error={error} /> : null}
      {preview ? (
        <section aria-label="Schedule preview" className="flex flex-col gap-3">
          {blocked ? <StatusBanner tone="danger" title="This schedule cannot be retained yet" detail={blocked} /> : null}
          {preview.result.warnings.map((warning) => <StatusBanner key={warning} tone="warning" title="Check before retaining" detail={warning} />)}
          <DenseDataTable ariaLabel="Previewed runs" caption="Every run already due, and the next twelve" rows={preview.result.runs} getRowId={(run) => run.effectiveDate} emptyText="No run falls in this schedule." columns={columns} />
          {blocked ? null : (
            <>
              <Checkbox checked={reviewed} disabled={busy !== null} onCheckedChange={setReviewed} label="I reviewed the terms, dates and amounts." />
              <div><Button size="sm" type="button" busy={busy === "retain"} busyLabel="Retaining…" disabled={!reviewed || busy !== null} disabledReason="Confirm that you reviewed the runs." onClick={() => void retain()}>Retain schedule</Button></div>
            </>
          )}
        </section>
      ) : null}
    </form>
  );
}
