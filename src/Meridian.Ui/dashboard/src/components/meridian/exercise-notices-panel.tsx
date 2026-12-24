import { type FormEvent, useEffect, useRef, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { TimeText } from "@/components/ui/time-text";
import { useCommandIdentity } from "@/hooks/use-command-identity";
import { describeApiError, isApiError } from "@/lib/api-errors";
import { decideExerciseNotice, getExerciseNoticeWindows, listExerciseNotices, recordExerciseNotice } from "@/lib/api/exercise-notices.api";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";
import type { CashFlowExerciseEligibility, ContractualExerciseEntry } from "@/types/contractual-cash-flow.types";
import type { ExerciseNotice, ExerciseNoticeWatch, ExerciseNoticeWindow } from "@/types/exercise-notices.types";
import { checkNoticeAgainstTerms, entryKey, fileSha256, hasNoExerciseRights } from "./exercise-notices.view-model";

export interface ExerciseNoticesPanelProps {
  securityId: string;
  subjectLabel: string;
  /** Call and put entries of the last preview; empty until a scenario has been previewed. */
  eligibility: CashFlowExerciseEligibility[];
  entries: ContractualExerciseEntry[];
  onUse: (notice: ExerciseNotice, entry: CashFlowExerciseEligibility) => void;
}

type ListState = { status: "loading" } | { status: "ready"; notices: ExerciseNotice[]; stale?: string } | { status: "failed"; detail: string };
type WatchState = { status: "loading" } | { status: "ready"; watch: ExerciseNoticeWatch } | { status: "failed"; detail: string };

const fieldLabel = "grid gap-1 font-medium text-muted-foreground";
const SHA256 = /^[0-9a-f]{64}$/i;
const WINDOW_STATUS: Record<ExerciseNoticeWindow["status"], string> = {
  NotStated: "No notice period stated", Upcoming: "Not open yet", Open: "Open", DeadlineElapsed: "Deadline passed"
};

/** Says whether the command may have been recorded, not only that the last response failed. */
function commandFailure(failure: unknown, uncertain: boolean, fallback: string): string {
  if (isApiError(failure) && failure.status === 403) return "Modify Security Master permission is required.";
  const summary = describeApiError(failure, fallback).summary;
  return uncertain ? `${summary} The outcome is unknown. Refresh the list, or submit the same values again: a notice already recorded is not recorded twice.` : summary;
}

/**
 * Evidence that an issuer call or holder put was actually noticed: record what the source document says,
 * have another operator decide it, then use the approved notice in a cash-flow scenario. Recording and
 * deciding post nothing and redeem nothing.
 */
export function ExerciseNoticesPanel({ securityId, subjectLabel, eligibility, entries, onUse }: ExerciseNoticesPanelProps) {
  const [list, setList] = useState<ListState>({ status: "loading" });
  const [watch, setWatch] = useState<WatchState>({ status: "loading" });
  const [recording, setRecording] = useState(false);
  const [decidingId, setDecidingId] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const reads = useRef<AbortController | null>(null);

  async function refresh() {
    reads.current?.abort();
    const controller = new AbortController();
    reads.current = controller;
    const { signal } = controller;
    // Rows already read stay visible, so a refresh never discards a decision the operator is writing.
    setList((current) => current.status === "ready" ? current : { status: "loading" });
    await Promise.all([
      listExerciseNotices(securityId, { signal }).then(
        (notices) => { if (!signal.aborted) setList({ status: "ready", notices }); },
        (failure: unknown) => { 
          if (signal.aborted) return;
          const detail = describeApiError(failure, "Exercise notices could not be listed.").summary;
          setList((current) => current.status === "ready" ? { ...current, stale: detail } : { status: "failed", detail });
        }),
      getExerciseNoticeWindows(securityId, { signal }).then(
        (next) => { if (!signal.aborted) setWatch({ status: "ready", watch: next }); },
        (failure: unknown) => { if (!signal.aborted) setWatch({ status: "failed", detail: describeApiError(failure, "Notice windows could not be read.").summary }); })
    ]);
  }

  useEffect(() => {
    void refresh();
    return () => reads.current?.abort();
    // eslint-disable-next-line react-hooks/exhaustive-deps -- reload only when the security changes
  }, [securityId]);

  function settled(notice: ExerciseNotice, text: string) {
    setMessage(text);
    setRecording(false);
    setDecidingId(null);
    setList((current) => current.status !== "ready" ? current : {
      status: "ready",
      notices: [...current.notices.filter((item) => item.noticeId !== notice.noticeId), notice].sort((a, b) => a.exerciseDate.localeCompare(b.exerciseDate))
    });
    void refresh();
  }

  const notices = list.status === "ready" ? list.notices : [];
  if (list.status === "ready" && watch.status === "ready" && hasNoExerciseRights(watch.watch, notices, eligibility)) return null;

  const windows = watch.status === "ready" ? watch.watch.windows : [];
  const deciding = notices.find((notice) => notice.noticeId === decidingId && notice.approvalState === "Recorded") ?? null;
  const columns: DenseDataTableColumn<ExerciseNotice>[] = [
    { id: "exercise", label: "Exercise", render: (row) => `${row.side} on ${row.exerciseDate}` },
    { id: "notice", label: "Noticed / received", render: (row) => `${row.noticeDate} / ${row.receivedDate}` },
    { id: "price", label: "Price", align: "right", render: (row) => bondDecimalText(row.price) },
    { id: "amount", label: "Amount", align: "right", render: (row) => row.amount == null ? "Not stated" : bondDecimalText(row.amount) },
    { id: "source", label: "Source", render: (row) => <span title={`SHA-256 ${row.sourceDocumentSha256}`}>{row.sourceReference}</span> },
    {
      id: "state", label: "Decision", render: (row) => row.approvalState === "Recorded"
        ? `Waiting. Recorded by ${row.recordedBy}`
        : <>{row.approvalState} by {row.decidedBy ?? "unknown"} <TimeText value={row.decidedAtUtc} precision="second" />{row.decisionReason ? `: ${row.decisionReason}` : ""}</>
    },
    {
      id: "terms", label: "Retained terms", render: (row) => {
        const check = checkNoticeAgainstTerms(row, eligibility, entries, windows);
        return check.status === "matches" ? "Matches" : check.status === "differs" ? `Differs. ${check.reason}` : "Preview a scenario to compare";
      }
    },
    {
      id: "actions", label: "", srLabel: "Actions", render: (row) => {
        if (row.approvalState === "Recorded")
          return <Button type="button" size="sm" variant="outline" aria-label={`Decide ${row.side.toLowerCase()} notice for ${row.exerciseDate}`} onClick={() => { setMessage(null); setRecording(false); setDecidingId(row.noticeId); }}>Decide</Button>;
        const check = checkNoticeAgainstTerms(row, eligibility, entries, windows);
        return row.approvalState === "Approved" && check.status === "matches"
          ? <Button type="button" size="sm" variant="outline" aria-label={`Use ${row.side.toLowerCase()} notice for ${row.exerciseDate} in the scenario`} onClick={() => { setMessage(null); onUse(row, check.entry); }}>Use in scenario</Button>
          : null;
      }
    }
  ];

  return (
    <section className="grid gap-2 rounded-md border border-border/60 p-3" aria-label={`${subjectLabel} exercise notices`}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4 className="font-semibold text-foreground">Exercise notices</h4>
        <div className="flex gap-2">
          <Button type="button" size="sm" variant="ghost" disabled={list.status === "loading"} onClick={() => void refresh()}>Refresh notices</Button>
          <Button type="button" size="sm" variant="outline" disabled={eligibility.length === 0 || recording} onClick={() => { setMessage(null); setDecidingId(null); setRecording(true); }}>Record a notice</Button>
        </div>
      </div>
      <p className="text-muted-foreground">
        Record a call or put notice you have received. After another operator approves it, a scenario can treat the exercise as noticed instead of hypothetical.
        This posts nothing and redeems nothing.{eligibility.length === 0 ? " Preview a scenario first to load the call and put dates." : ""}
      </p>

      {watch.status === "failed" ? <p role="status" className="text-muted-foreground">{watch.detail}</p> : null}
      {watch.status === "ready" && watch.watch.windows.length > 0 ? (
        <ul className="grid gap-1" aria-label="Notice windows in the next year">
          {watch.watch.windows.map((window) => {
            const evidence = notices.filter((notice) => notice.side === window.kind && notice.exerciseDate === window.exerciseDate);
            const held = (["Approved", "Recorded", "Rejected"] as const).find((state) => evidence.some((notice) => notice.approvalState === state));
            return (
              <li key={`${window.kind}:${window.exerciseDate}`}>
                {window.kind} on {window.exerciseDate} at {bondDecimalText(window.redemptionPrice)}: {WINDOW_STATUS[window.status]}
                {window.latestNoticeDate ? `, notice due by ${window.latestNoticeDate}` : ""}.{" "}
                {held === "Approved" ? "Approved notice held." : held === "Recorded" ? "Notice waiting for a decision." : held === "Rejected" ? "The recorded notice was rejected."
                  : list.status === "ready" ? "No notice recorded." : "Notices not read."}
              </li>
            );
          })}
        </ul>
      ) : null}

      {message ? <StatusBanner tone="success" role="status" title={message} /> : null}
      {list.status === "loading" ? <p role="status" className="text-muted-foreground">Loading exercise notices…</p> : null}
      {list.status === "failed" ? <StatusBanner tone="danger" role="alert" title="Exercise notices unavailable" detail={list.detail} /> : null}
      {list.status === "ready" && list.stale ? <StatusBanner tone="warning" role="alert" title="Notices not refreshed. This list may be out of date." detail={list.stale} /> : null}
      {list.status === "ready" ? (
        <DenseDataTable rows={notices} getRowId={(row) => row.noticeId} columns={columns} ariaLabel={`${subjectLabel} retained exercise notices`} caption={null}
          emptyText="No exercise notice is recorded for this security." />
      ) : null}

      {recording ? <RecordNoticeForm securityId={securityId} eligibility={eligibility} onCancel={() => setRecording(false)} onRecorded={(notice) =>
        settled(notice, `${notice.side} notice for ${notice.exerciseDate} recorded. Another operator must now approve or reject it.`)} /> : null}
      {deciding ? <DecideNoticeForm key={deciding.noticeId} notice={deciding} onCancel={() => setDecidingId(null)} onRefresh={() => void refresh()} onDecided={(notice) =>
        settled(notice, `${notice.side} notice for ${notice.exerciseDate} ${notice.approvalState === "Approved" ? "approved" : "rejected"}. The decision is final.`)} /> : null}
    </section>
  );
}

interface RecordNoticeFormProps {
  securityId: string;
  eligibility: CashFlowExerciseEligibility[];
  onCancel: () => void;
  onRecorded: (notice: ExerciseNotice) => void;
}

function RecordNoticeForm({ securityId, eligibility: offered, onCancel, onRecorded }: RecordNoticeFormProps) {
  // Held from when the form opened: a later preview can return no exercise dates, and must not discard what was typed.
  const [eligibility] = useState(offered);
  const [key, setKey] = useState(() => entryKey(eligibility[0]));
  const [exerciseDate, setExerciseDate] = useState(eligibility[0].dates[0] ?? "");
  const [values, setValues] = useState({ noticeDate: "", receivedDate: "", price: "", amount: "", sourceReference: "", sourceDocumentSha256: "" });
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const { identify, settle, fail } = useCommandIdentity();
  const entry = eligibility.find((item) => entryKey(item) === key) ?? eligibility[0];
  const set = (name: keyof typeof values) => (event: { target: { value: string } }) => setValues((current) => ({ ...current, [name]: event.target.value }));

  function chooseEntry(next: string) {
    setKey(next);
    setExerciseDate(eligibility.find((item) => entryKey(item) === next)?.dates[0] ?? "");
  }

  async function hash(file: File | undefined) {
    if (!file) return;
    setError(null);
    try {
      const sourceDocumentSha256 = await fileSha256(file);
      setValues((current) => ({ ...current, sourceDocumentSha256, sourceReference: current.sourceReference || file.name }));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "The document could not be read.");
    }
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!exerciseDate || !values.noticeDate || !values.receivedDate) { setError("Enter the exercise, notice and received dates."); return; }
    if (!DECIMAL_LITERAL.test(values.price.trim())) { setError("Enter the redemption price as a plain decimal."); return; }
    if (values.amount.trim() && !DECIMAL_LITERAL.test(values.amount.trim())) { setError("Enter the amount as a plain decimal, or leave it blank."); return; }
    if (!values.sourceReference.trim() || !SHA256.test(values.sourceDocumentSha256.trim())) { setError("Name the source document and choose the file, or enter its 64-character SHA-256."); return; }
    const request = {
      streamId: entry.streamId, side: entry.side, noticeDate: values.noticeDate, exerciseDate,
      price: values.price.trim(), amount: values.amount.trim() || null,
      sourceDocumentSha256: values.sourceDocumentSha256.trim().toLowerCase(), receivedDate: values.receivedDate, sourceReference: values.sourceReference.trim()
    };
    setBusy(true);
    setError(null);
    try {
      const notice = await recordExerciseNotice(securityId, { noticeId: identify("record-exercise-notice", request), ...request });
      settle();
      onRecorded(notice);
    } catch (failure) {
      setError(commandFailure(failure, fail(isApiError(failure) && failure.status < 500), "The notice could not be recorded."));
      setBusy(false);
    }
  }

  return (
    <form onSubmit={(event) => void submit(event)} aria-label="Record an exercise notice" className="grid gap-2 border-t border-border/60 pt-2 md:grid-cols-4">
      <label className={fieldLabel}>Exercise right
        <Select value={key} onChange={(event) => chooseEntry(event.target.value)}>
          {eligibility.map((item) => <option key={entryKey(item)} value={entryKey(item)}>{item.side} from {item.entryStartDate} ({item.streamId})</option>)}
        </Select>
      </label>
      <label className={fieldLabel}>Exercise date stated
        {entry.dates.length > 0 ? (
          <Select value={exerciseDate} onChange={(event) => setExerciseDate(event.target.value)}>
            {entry.dates.map((date) => <option key={date} value={date}>{date}</option>)}
          </Select>
        ) : <Input type="date" min={entry.entryStartDate} max={entry.windowEnd} value={exerciseDate} onChange={(event) => setExerciseDate(event.target.value)} />}
      </label>
      <label className={fieldLabel}>Notice date stated<Input type="date" value={values.noticeDate} onChange={set("noticeDate")} /></label>
      <label className={fieldLabel}>Date received<Input type="date" value={values.receivedDate} onChange={set("receivedDate")} /></label>
      <label className={fieldLabel}>Price stated (per 100)<Input inputMode="decimal" placeholder="For example 101" value={values.price} onChange={set("price")} /></label>
      <label className={fieldLabel}>Amount stated (optional)<Input inputMode="decimal" value={values.amount} onChange={set("amount")} /></label>
      <label className={fieldLabel}>Source document<Input type="file" onChange={(event) => void hash(event.target.files?.[0])} /></label>
      <label className={fieldLabel}>Document reference<Input value={values.sourceReference} onChange={set("sourceReference")} /></label>
      <label className={`${fieldLabel} md:col-span-4`}>Document SHA-256<Input className="font-mono" value={values.sourceDocumentSha256} onChange={set("sourceDocumentSha256")} /></label>
      <p className="text-muted-foreground md:col-span-4">Choosing a file fills in its SHA-256. The file stays on this computer, so keep the original: the reviewer needs it.</p>
      {error ? <StatusBanner className="md:col-span-4" tone="danger" role="alert" title="Notice not recorded" detail={error} /> : null}
      <div className="flex gap-2 md:col-span-4">
        <Button type="submit" size="sm" disabled={busy} aria-busy={busy}>{busy ? "Recording…" : "Record notice"}</Button>
        <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={onCancel}>Cancel</Button>
      </div>
    </form>
  );
}

interface DecideNoticeFormProps {
  notice: ExerciseNotice;
  onCancel: () => void;
  onRefresh: () => void;
  onDecided: (notice: ExerciseNotice) => void;
}

function DecideNoticeForm({ notice, onCancel, onRefresh, onDecided }: DecideNoticeFormProps) {
  const [reason, setReason] = useState("");
  const [documentCheck, setDocumentCheck] = useState<{ matches: boolean; text: string } | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function check(file: File | undefined) {
    setDocumentCheck(null);
    if (!file) return;
    try {
      const matches = await fileSha256(file) === notice.sourceDocumentSha256.toLowerCase();
      setDocumentCheck({ matches, text: matches ? `${file.name} is the recorded document.` : `${file.name} is not the recorded document.` });
    } catch (failure) {
      setDocumentCheck({ matches: false, text: failure instanceof Error ? failure.message : "The document could not be read." });
    }
  }

  async function decide(approve: boolean) {
    if (!approve && !reason.trim()) { setError("Give a reason for the rejection."); return; }
    setBusy(true);
    setError(null);
    try {
      onDecided(await decideExerciseNotice(notice.securityId, notice.noticeId, { approve, reason: reason.trim() || null }));
    } catch (failure) {
      const uncertain = !isApiError(failure) || failure.status >= 500;
      setError(uncertain ? `${describeApiError(failure, "The decision could not be sent.").summary} The outcome is unknown. Refresh the notices to see whether it was recorded.`
        : commandFailure(failure, false, "The decision was refused."));
      setBusy(false);
    }
  }

  return (
    <section aria-label={`Decide ${notice.side.toLowerCase()} notice for ${notice.exerciseDate}`} className="grid gap-2 border-t border-border/60 pt-2">
      <p>
        {notice.side} on {notice.exerciseDate} at {bondDecimalText(notice.price)}, {notice.amount == null ? "no amount stated" : `amount ${bondDecimalText(notice.amount)}`}.
        Noticed {notice.noticeDate}, received {notice.receivedDate}. Recorded by {notice.recordedBy}, who cannot decide it.
      </p>
      <p className="break-all font-mono text-muted-foreground">{notice.sourceReference} · SHA-256 {notice.sourceDocumentSha256}</p>
      <label className={`${fieldLabel} md:max-w-md`}>Check your copy of the document<Input type="file" onChange={(event) => void check(event.target.files?.[0])} /></label>
      {documentCheck ? <StatusBanner tone={documentCheck.matches ? "success" : "warning"} role="status" title={documentCheck.text} /> : null}
      <label className={`${fieldLabel} md:max-w-md`}>Reason (required to reject)<Input value={reason} onChange={(event) => setReason(event.target.value)} /></label>
      {error ? <StatusBanner tone="danger" role="alert" title="Decision not confirmed" detail={error} /> : null}
      <div className="flex flex-wrap gap-2">
        <Button type="button" size="sm" disabled={busy} onClick={() => void decide(true)}>Approve notice</Button>
        <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => void decide(false)}>Reject notice</Button>
        {error ? <Button type="button" size="sm" variant="ghost" onClick={onRefresh}>Refresh notices</Button> : null}
        <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={onCancel}>Close</Button>
      </div>
    </section>
  );
}
