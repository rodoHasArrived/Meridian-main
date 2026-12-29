import { formatTimestamp } from "@/lib/format";
import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { ApiError, describeApiError } from "@/lib/api-errors";
import type { getBondMonitoring, captureBondMonitoring } from "@/lib/api/bond-workflow.api";
import type { BondMonitoringCaptureRequest as Request } from "@/types/bond-workflow.types";
import { current, evidence, planningId, validateDraft, type Snapshot, type Evidence } from "./bond-collection-model";
import { CollectionView, Comparison } from "./bond-collection-view";
import { EvidenceEditor } from "./bond-evidence-editor";
import { RetentionReview } from "./bond-retention-review";

function recordedTime(snapshot: Snapshot) {
    return formatTimestamp(snapshot.inputs.recordedAtUtc, { precision: "millisecond" });
}

interface Props {
    account: string;
    book: string;
    records: Snapshot[];
    setRecords: (rows: Snapshot[]) => void;
    plan?: Request;
    history: typeof getBondMonitoring;
    capture: typeof captureBondMonitoring;
    lock: (value: boolean) => void;
    loading: boolean;
}
interface Draft {
    base: Request;
    parent: string | null;
    data: Evidence;
    rationale: string;
}

export function BondCollections({
    account,
    book,
    records,
    setRecords,
    plan,
    history,
    capture,
    lock,
    loading
}: Props) {
    const [selected, select] = useState("");
    const [compare, setCompare] = useState("");
    const [draft, setDraft] = useState<Draft | null>(null);
    const [review, setReview] = useState<Request | null>(null);
    const [uncertain, setUncertain] = useState(false);
    const [pending, setPending] = useState(false);
    const [conflict, setConflict] = useState<Snapshot | null>(null);
    const [error, setError] = useState("");
    const [message, setMessage] = useState("");
    const active = useRef<AbortController | null>(null);
    useEffect(() => () => active.current?.abort(), []);
    const latest = current(records);
    const find = (id?: string | null) => records.find((s) => s.snapshotId === id);
    const snapshot = find(selected) ?? latest;
    const other = find(compare);
    const parent = find(draft?.parent);
    function start(base: Request, fromPlan: boolean) {
        setMessage("");
        setError("");
        lock(true);
        setDraft({
            base,
            data: evidence(base),
            parent: fromPlan ? (base.previousSnapshotId ?? null) : snapshot!.snapshotId,
            rationale: fromPlan ? (base.correctionRationale ?? "") : ""
        });
    }
    function close() {
        setDraft(null);
        setReview(null);
        setConflict(null);
        setUncertain(false);
        setError("");
        lock(false);
    }
    function checkScope(s: Snapshot) {
        const scope = s.inputs.scope;
        if (
            scope.accountId.toLowerCase() !== account.toLowerCase() ||
            scope.bookId.toLowerCase() !== book.toLowerCase() ||
            (draft &&
                ["tenantId", "companyId", "baseCurrency"].some(
                    (k) => scope[k as keyof typeof scope] !== draft.base.scope[k as keyof typeof scope]
                ))
        )
            throw Error("History returned a different account or book scope.");
    }
    async function execute(mode: "review" | "retain" | "recover") {
        if (!draft || active.current) return;
        const controller = new AbortController();
        active.current = controller;
        const options = { signal: controller.signal, allowDevelopmentFallback: false };
        setError("");
        setPending(true);
        const read = async () => {
            const rows = await history(book, account, options);
            controller.signal.throwIfAborted();
            rows.forEach(checkScope);
            setRecords(rows);
            return rows;
        };
        const stale = (rows: Snapshot[]) => {
            const head = current(rows);
            if ((head?.snapshotId ?? null) === draft.parent) return false;
            setError(
                "The current snapshot changed. Your draft is still bound to its original parent. Compare the records before starting a new correction."
            );
            setConflict(head ?? null);
            setReview(null);
            return true;
        };
        function success(s: Snapshot, rows: Snapshot[]) {
            checkScope(s);
            if (
                !s.snapshotId ||
                !s.inputs.recordedAtUtc ||
                s.inputs.runId !== review?.runId ||
                (s.inputs.previousSnapshotId ?? null) !== draft?.parent ||
                (s.inputs.planningRunId ?? s.inputs.runId) !== (review?.planningRunId ?? review?.runId)
            )
                throw Error("The returned record does not match this monitoring run.");
            setRecords([...rows.filter((row) => row.snapshotId !== s.snapshotId), s]);
            select(s.snapshotId);
            setCompare("");
            close();
            setMessage("Retained snapshot " + s.snapshotId + " · recorded " + recordedTime(s));
        }
        async function recover() {
            const rows = await read();
            const match = rows.find((s) => s.inputs.runId === review?.runId);
            if (match) {
                success(match, rows);
                return;
            }
            setUncertain(false);
            if (!stale(rows))
                setError(
                    "Scoped history has no record of this run. You can retry the reviewed request with the same run ID."
                );
        }
        try {
            if (mode === "recover") {
                await recover();
                return;
            }
            if (draft.parent && !draft.rationale.trim())
                throw Error("A revised snapshot requires a correction rationale.");
            const invalid = validateDraft(draft.base, draft.data);
            if (invalid) throw Error(invalid);
            const rows = await read();
            if (mode === "retain" && review) {
                const found = rows.find((s) => s.inputs.runId === review.runId);
                if (found) {
                    success(found, rows);
                    return;
                }
            }
            if (stale(rows)) return;
            if (mode === "review") {
                setReview({
                    ...draft.base,
                    ...draft.data,
                    previousSnapshotId: draft.parent,
                    correctionRationale: draft.rationale.trim() || null,
                    recordedAtUtc: new Date().toISOString(),
                    planningRunId: draft.base.planningRunId ?? draft.base.runId,
                    runId: crypto.randomUUID()
                });
                return;
            }
            if (!review) return;
            try {
                const saved = await capture(book, account, review, options);
                controller.signal.throwIfAborted();
                success(saved, rows);
            } catch (failure) {
                if (controller.signal.aborted) return;
                if (
                    failure instanceof ApiError &&
                    failure.status >= 400 &&
                    failure.status < 500 &&
                    failure.status !== 408
                ) {
                    if (stale(await read())) return;
                    throw failure;
                }
                setUncertain(true);
                await recover();
            }
        } catch (failure) {
            if (!controller.signal.aborted)
                setError(describeApiError(failure, "Could not verify monitoring history.").summary);
        } finally {
            active.current = null;
            if (!controller.signal.aborted) setPending(false);
        }
    }
    const option = (s: Snapshot) => (
        <option key={s.snapshotId} value={s.snapshotId}>
            {recordedTime(s)} · {s.snapshotId} · Plan {planningId(s.inputs)} ·{" "}
            {s.inputs.correctionRationale || "Initial capture"}
        </option>
    );
    return (
        <div className="space-y-3 text-sm">
            {message && <StatusBanner tone="info" role="status" title={message} />}
            {snapshot && (
                <section aria-label="Bond collection and watch" className="space-y-3">
                    <div className="grid gap-3 lg:grid-cols-2">
                        <label>
                            Monitoring history
                            <Select
                                disabled={!!draft || loading}
                                value={snapshot.snapshotId}
                                onChange={(e) => {
                                    select(e.target.value);
                                    setCompare("");
                                }}
                            >
                                {records.map(option)}
                            </Select>
                        </label>
                        <label>
                            Compare with
                            <Select value={compare} onChange={(e) => setCompare(e.target.value)}>
                                <option value="">Choose another snapshot</option>
                                {records.filter((s) => s !== snapshot).map(option)}
                            </Select>
                        </label>
                    </div>
                    <p className="break-all text-xs text-muted-foreground">
                        {snapshot === latest ? "Current" : "Historical"} · {recordedTime(snapshot)} · Snapshot{" "}
                        {snapshot.snapshotId} · Planning run {planningId(snapshot.inputs)} ·{" "}
                        {snapshot.inputs.correctionRationale || "Initial capture"} · {snapshot.engineVersion}
                    </p>
                    {other && <Comparison left={other} right={snapshot} />}
                    {!!snapshot.issues.length && (
                        <StatusBanner
                            tone="warning"
                            title="Monitoring issues"
                            detail={
                                <ul>
                                    {snapshot.issues.map((issue, index) => (
                                        <li key={index}>
                                            {issue.code} · {issue.message}
                                        </li>
                                    ))}
                                </ul>
                            }
                        />
                    )}
                    <CollectionView snapshot={snapshot} />
                    <h4 className="font-medium">Lifecycle and credit watch</h4>
                    {snapshot.watch.length ? (
                        snapshot.watch.map((item) => (
                            <p key={item.watchId}>
                                {item.date} · {item.kind} · {item.agency} {item.summary} · Source {item.source}
                            </p>
                        ))
                    ) : (
                        <p>No retained watch observations.</p>
                    )}
                </section>
            )}
            {!draft && (
                <div className="flex flex-wrap gap-2">
                    {plan && !records.some((s) => planningId(s.inputs) === plan.runId) && (
                        <Button disabled={loading || !plan.obligations.length} onClick={() => start(plan, true)}>
                            Retain expected obligations for monitoring
                        </Button>
                    )}
                    {snapshot && (
                        <Button disabled={loading} variant="outline" onClick={() => start(snapshot.inputs, false)}>
                            Correct payment and watch evidence
                        </Button>
                    )}
                </div>
            )}
            {draft && (
                <section className="space-y-3 rounded border p-3" aria-label="Monitoring draft">
                    <h4 className="font-semibold">Monitoring draft · {draft.parent ?? "Initial plan"}</h4>
                    {error && <StatusBanner tone="danger" role="alert" title={error} />}
                    {conflict && (
                        <>
                            <p>
                                Current snapshot {conflict.snapshotId} · {recordedTime(conflict)} ·{" "}
                                {conflict.inputs.correctionRationale}
                            </p>
                            {parent && (
                                <details>
                                    <summary className="cursor-pointer">Compare parent snapshots</summary>
                                    <Comparison left={parent} right={conflict} />
                                </details>
                            )}
                            <RetentionReview
                                previous={conflict}
                                request={{
                                    ...draft.base,
                                    ...draft.data,
                                    previousSnapshotId: draft.parent,
                                    correctionRationale: draft.rationale
                                }}
                            />
                        </>
                    )}
                    {review ? (
                        <RetentionReview previous={parent} request={review} />
                    ) : (
                        <fieldset disabled={pending} className="space-y-3">
                            <EvidenceEditor
                                base={draft.base}
                                draft={draft.data}
                                change={(data) => setDraft({ ...draft, data })}
                            />
                            <label>
                                Monitoring correction rationale
                                <Input
                                    value={draft.rationale}
                                    onChange={(e) => setDraft({ ...draft, rationale: e.target.value })}
                                />
                            </label>
                        </fieldset>
                    )}
                    {uncertain ? (
                        <>
                            <p role="status">
                                Outcome unknown for run {review?.runId}. Check scoped history before submitting again.
                            </p>
                            <Button disabled={pending} onClick={() => void execute("recover")}>
                                Check scoped history
                            </Button>
                        </>
                    ) : (
                        <div className="flex flex-wrap gap-2">
                            {!conflict && (
                                <Button disabled={pending} onClick={() => void execute(review ? "retain" : "review")}>
                                    {review ? "Confirm retention" : "Review monitoring evidence"}
                                </Button>
                            )}
                            {review && (
                                <Button
                                    disabled={pending}
                                    variant="outline"
                                    onClick={() => {
                                        setReview(null);
                                        setError("");
                                    }}
                                >
                                    Edit draft
                                </Button>
                            )}
                            <Button
                                disabled={pending}
                                variant="ghost"
                                onClick={() => {
                                    close();
                                    select("");
                                    setCompare("");
                                }}
                            >
                                Discard draft
                            </Button>
                        </div>
                    )}
                </section>
            )}
        </div>
    );
}
