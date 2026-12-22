/** Fixed assets → month-end schedule: preview what each run would draft, retain it, and draft due runs. */
import { useRef, useState } from "react";
import { Link } from "react-router-dom";
import { RetainedEvidenceFields, emptyRetainedEvidence, retainedEvidenceReference } from "@/components/accounting/retained-evidence-fields";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Combobox } from "@/components/ui/combobox";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import {
  previewDepreciationSchedule, retainDepreciationSchedule, runDepreciationSchedule, setUpRecurringJournals,
  type DepreciationCadence, type DepreciationPreview, type DepreciationPreviewRun, type DepreciationRun, type DepreciationSchedule,
  type DepreciationScheduleInput, type FixedAssetBookScope, type FixedAssetWorkbench
} from "@/lib/api/fixed-assets.api";
import { formatCurrencyAmount, pluralizeCount } from "@/lib/format";
import { isMonthEnd } from "@/lib/local-date";
import { useScopeStructure } from "@/lib/operating-scope/use-scope-structure";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import {
  CADENCE_LABELS, describeFixedAssetError, previewProblem, previewRunStatus, runStatus, type FixedAssetError
} from "@/screens/fixed-assets.view-model";

export function DepreciationScheduleSection({ book, today, onChanged }: { book: FixedAssetWorkbench; today: string; onChanged: () => Promise<void> }) {
  const scope: FixedAssetBookScope = { fundProfileId: book.fundProfileId, ledgerBookId: book.ledgerBookId };
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<FixedAssetError | null>(null);
  const [message, setMessage] = useState<string | null>(null);

  const act = async (name: string, title: string, action: () => Promise<string>) => {
    setBusy(name);
    setError(null);
    setMessage(null);
    try {
      const result = await action();
      await onChanged();
      setMessage(result);
    } catch (failure) {
      setError(describeFixedAssetError(failure, title));
    } finally {
      setBusy(null);
    }
  };
  const run = (schedule: DepreciationSchedule) => void act(schedule.scheduleId, "Could not draft the due runs", async () => {
    const results = await runDepreciationSchedule(schedule, scope);
    const drafted = results.filter((result) => result.state === "DraftReady").length;
    const blocked = results.filter((result) => result.state === "Blocked" || result.state === "NeedsInvestigation").length;
    return results.length === 0 ? "No run is due yet."
      : `${pluralizeCount(drafted, "run")} ${drafted === 1 ? "has" : "have"} a journal draft${blocked > 0 ? `; ${pluralizeCount(blocked, "run")} ${blocked === 1 ? "needs" : "need"} attention below` : ""}.`;
  });

  return (
    <Card>
      <CardHeader>
        <CardTitle>Depreciation schedule</CardTitle>
        <CardDescription>
          Each run drafts one journal for every registered asset, dated the last day of the month. A person still approves and posts it.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {book.schedulingIssue ? (
          <StatusBanner tone="warning" title="Recurring journals are not available on this host" detail={book.canSetUpScheduling
            ? <>{book.schedulingIssue} If this host has never used them, set them up once. If it has, restore the retained state instead; setting up will not replace it.</>
            : <>{book.schedulingIssue} An administrator can set them up here. Assets can be registered meanwhile.</>} />
        ) : null}
        {book.schedulingIssue && book.canSetUpScheduling ? (
          <div><Button size="sm" busy={busy === "setup"} busyLabel="Setting up…" onClick={() => void act("setup", "Could not set up recurring journals", async () => {
            await setUpRecurringJournals();
            return "Recurring journals are set up.";
          })}>Set up recurring journals</Button></div>
        ) : null}
        {book.schedules.map((schedule) => (
          <article key={schedule.scheduleId} className="flex flex-wrap items-center justify-between gap-3 rounded-md border border-border p-3 text-sm">
            <div>
              <p className="font-semibold">{CADENCE_LABELS[schedule.cadence]} from {schedule.firstRunOn}{schedule.endsOn ? ` to ${schedule.endsOn}` : ""}</p>
              <p className="text-xs text-muted-foreground">Retained by {schedule.createdBy}. It covers assets registered later, too.</p>
            </div>
            {book.canManage ? <Button size="sm" variant="outline" busy={busy === schedule.scheduleId} busyLabel="Drafting…" disabled={busy !== null} disabledReason="Another action is running." onClick={() => run(schedule)}>Draft due runs</Button> : null}
          </article>
        ))}
        {error ? <StatusBanner role="alert" tone="danger" title={error.title} detail={error.detail} /> : null}
        {message ? <StatusBanner role="status" tone="success" title={message} /> : null}
        {!book.schedulingIssue && book.schedules.length === 0 ? (
          !book.canManage ? <p className="text-sm text-muted-foreground">No schedule yet. Creating one needs the Manage ledger reports permission.</p>
            : book.assets.length === 0 ? <p className="text-sm text-muted-foreground">Register an asset first. The preview shows what each run would charge.</p>
              : <ScheduleForm book={book} scope={scope} today={today} onRetained={() => act("retain", "The schedule was saved, but the page could not refresh", () => Promise.resolve("Schedule retained. Draft the runs that are due, or let the scheduled worker do it."))} />
        ) : null}
        {book.runs.length > 0 ? <RunsTable runs={book.runs} scope={scope} currency={book.currency} /> : null}
      </CardContent>
    </Card>
  );
}

function RunsTable({ runs, scope, currency }: { runs: DepreciationRun[]; scope: FixedAssetBookScope; currency: string }) {
  const columns: DenseDataTableColumn<DepreciationRun>[] = [
    { id: "date", label: "Run date", rowHeader: true, render: (run) => run.effectiveDate },
    { id: "status", label: "Status", render: (run) => { const status = runStatus(run); return <StatusBadge status={status.severity} label={status.label} />; } },
    { id: "assets", label: "Assets", numeric: true, render: (run) => run.assetCount },
    { id: "amount", label: "Depreciation", numeric: true, render: (run) => formatCurrencyAmount(run.amount, currency) },
    { id: "detail", label: "Detail", render: (run) => <>{run.reason}{run.lockOwner ? ` Locked by ${run.lockOwner}.` : ""}</> },
    { id: "journal", label: "Journal", render: (run) => run.journalEntryId ? (
      <Link className="underline" aria-label={`Open the ${run.effectiveDate} depreciation journal`}
        to={`${WORKSTATION_ROUTE_CATALOG.accountingJournalEntries}?${new URLSearchParams({ ...scope, periodId: run.periodId ?? "", journalEntryId: run.journalEntryId })}`}>Open journal</Link>
    ) : "None" }
  ];
  return <DenseDataTable ariaLabel="Depreciation runs" caption="Runs so far" rows={runs} getRowId={(run) => run.occurrenceId} emptyText="No run yet." columns={columns} />;
}

const emptySchedule = { entityId: "", cadence: "Monthly" as DepreciationCadence, firstRunOn: "", endsOn: "", fundAccountId: "" };

function ScheduleForm({ book, scope, today, onRetained }: { book: FixedAssetWorkbench; scope: FixedAssetBookScope; today: string; onRetained: () => Promise<void> }) {
  const [form, setForm] = useState(emptySchedule);
  const [evidence, setEvidence] = useState({ ...emptyRetainedEvidence, kind: "Depreciation policy" });
  const [preview, setPreview] = useState<{ input: DepreciationScheduleInput; result: DepreciationPreview } | null>(null);
  const [reviewed, setReviewed] = useState(false);
  const [busy, setBusy] = useState<"preview" | "retain" | null>(null);
  const [error, setError] = useState<FixedAssetError | null>(null);
  const attempt = useRef(0);
  const { structure, loading } = useScopeStructure(true);
  const entities = structure.status === "ready" ? structure.entities.map((entity) => ({ value: entity.id, label: entity.label })) : [];

  // A preview speaks only for the inputs it was made with.
  const withdraw = () => { attempt.current++; setPreview(null); setReviewed(false); setError(null); };
  const change = (patch: Partial<typeof emptySchedule>) => { withdraw(); setForm((current) => ({ ...current, ...patch })); };
  const problem = !form.entityId.trim() ? "Choose the legal entity."
    : !isMonthEnd(form.firstRunOn) ? "Enter the first run as the last day of a month."
      : form.endsOn && form.endsOn < form.firstRunOn ? "The last run cannot be before the first." : null;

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
      const input: DepreciationScheduleInput = {
        ...scope, entityId: form.entityId.trim(), cadence: form.cadence, firstRunOn: form.firstRunOn, endsOn: form.endsOn || null,
        fundAccountId: form.fundAccountId.trim() || null, evidence: [reference]
      };
      const result = await previewDepreciationSchedule(input);
      if (attempt.current === current) setPreview({ input, result });
    } catch (failure) {
      if (attempt.current === current) setError(describeFixedAssetError(failure, "Could not preview the schedule"));
    } finally {
      setBusy(null);
    }
  };
  const retain = async () => {
    if (!preview) return;
    setBusy("retain");
    setError(null);
    try {
      await retainDepreciationSchedule(preview.input, preview.result.fingerprint);
      await onRetained();
    } catch (failure) {
      setError(describeFixedAssetError(failure, "Could not retain the schedule"));
    } finally {
      setBusy(null);
    }
  };

  const columns: DenseDataTableColumn<DepreciationPreviewRun>[] = [
    { id: "date", label: "Run date", rowHeader: true, render: (run) => run.effectiveDate },
    { id: "status", label: "Status", render: (run) => { const status = previewRunStatus(run, today); return <StatusBadge status={status.severity} label={status.label} />; } },
    { id: "amount", label: "Depreciation", numeric: true, render: (run) => formatCurrencyAmount(run.amount, book.currency) },
    { id: "earlier", label: "Of which earlier months", numeric: true, render: (run) => formatCurrencyAmount(run.earlierAmount, book.currency) },
    { id: "assets", label: "Assets", render: (run) => run.assets.map((asset) => `${asset.displayName} ${formatCurrencyAmount(asset.amount, book.currency)}`).join("; ") || "None" },
    { id: "blocker", label: "Detail", render: (run) => run.periodMissing ? "It drafts once the period exists." : run.blocker ?? "" }
  ];
  const blocked = preview ? previewProblem(preview.result.runs) : null;

  return (
    <form aria-label="New depreciation schedule" className="flex flex-col gap-4 rounded-md border border-border p-3" onSubmit={(event) => { event.preventDefault(); void runPreview(); }}>
      <fieldset disabled={busy !== null} className="flex min-w-0 flex-col gap-4">
        <legend className="mb-2 text-sm font-semibold">New schedule</legend>
        <div className="grid gap-3 sm:grid-cols-3">
          {entities.length > 0 ? <Combobox label="Legal entity" options={entities} value={form.entityId} onChange={(entityId) => change({ entityId })} placeholder="Search entities…" /> : (
            <div className="flex flex-col gap-1.5">
              <Label htmlFor="fa-entity">Legal entity id</Label>
              <Input id="fa-entity" disabled={loading} value={form.entityId} onChange={(event) => change({ entityId: event.target.value })} aria-describedby="fa-entity-help" />
              <p id="fa-entity-help" className="text-xs text-muted-foreground">{loading ? "Loading entity names…" : "Entity names are unavailable, so enter the id."}</p>
            </div>
          )}
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="fa-cadence">How often</Label>
            <Select id="fa-cadence" value={form.cadence} onChange={(event) => change({ cadence: event.target.value as DepreciationCadence })}>
              {Object.entries(CADENCE_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
            </Select>
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="fa-first">First run (a month end)</Label>
            <Input id="fa-first" type="date" value={form.firstRunOn} onChange={(event) => change({ firstRunOn: event.target.value })} />
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="fa-last">Last run (optional)</Label>
            <Input id="fa-last" type="date" value={form.endsOn} onChange={(event) => change({ endsOn: event.target.value })} aria-describedby="fa-last-help" />
            <p id="fa-last-help" className="text-xs text-muted-foreground">Leave empty to continue. A retained schedule cannot be changed.</p>
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="fa-account">Fund account id (optional)</Label>
            <Input id="fa-account" value={form.fundAccountId} onChange={(event) => change({ fundAccountId: event.target.value })} aria-describedby="fa-account-help" />
            <p id="fa-account-help" className="text-xs text-muted-foreground">Needed only when an account or sleeve owns the book.</p>
          </div>
        </div>
        <RetainedEvidenceFields value={evidence} onChange={(value) => { withdraw(); setEvidence(value); }} />
        <div className="flex flex-wrap items-center gap-2">
          <Button size="sm" type="submit" busy={busy === "preview"} busyLabel="Calculating…" disabled={busy !== null || problem !== null} disabledReason={problem ?? "Another action is running."}>Preview runs</Button>
          {problem ? <p className="text-xs text-muted-foreground">{problem}</p> : null}
        </div>
      </fieldset>
      {error ? <StatusBanner role="alert" tone="danger" title={error.title} detail={error.detail} /> : null}
      {preview ? (
        <section aria-label="Schedule preview" className="flex flex-col gap-3">
          {blocked ? <StatusBanner tone="danger" title="This schedule cannot be retained yet" detail={blocked} /> : null}
          <DenseDataTable ariaLabel="Previewed runs" caption="Every run already due, and the next twelve" rows={preview.result.runs} getRowId={(run) => run.effectiveDate} emptyText="No run falls in this schedule." columns={columns} />
          {blocked ? null : (
            <>
              <Checkbox checked={reviewed} disabled={busy !== null} onCheckedChange={setReviewed} label="I reviewed the runs and their amounts." />
              <div><Button size="sm" type="button" busy={busy === "retain"} busyLabel="Retaining…" disabled={!reviewed || busy !== null} disabledReason="Confirm that you reviewed the runs." onClick={() => void retain()}>Retain schedule</Button></div>
            </>
          )}
        </section>
      ) : null}
    </form>
  );
}
