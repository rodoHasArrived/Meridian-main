// A `?runId=` link can name any retained run, while the strategy library holds only recent ones and
// is not read again on every visit. A linked run the library lacks is read by its id and joins the
// table for this visit, or the page says why it cannot be shown.
import { useEffect, useMemo, useState } from "react";
import { Button } from "@/components/ui/button";
import { getStrategyRunRecord } from "@/lib/api";
import { isAbortError, isApiError } from "@/lib/api-errors";
import type { StrategyRunRecord, StrategyWorkspaceResponse } from "@/types";

export type LinkedRunStatus = "none" | "loading" | "loaded" | "missing" | "failed";

interface LinkedRunRead { id: string; run: StrategyRunRecord | null; status: "loaded" | "missing" | "failed" }

export function useLinkedStrategyRun(search: string, showRuns: boolean, data: StrategyWorkspaceResponse | null) {
  const requested = showRuns ? new URLSearchParams(search).get("runId")?.trim() ?? "" : "";
  const absent = requested !== "" && data !== null && !data.runs.some((run) => run.id === requested);
  const [read, setRead] = useState<LinkedRunRead | null>(null);
  const [attempt, setAttempt] = useState(0);

  // Read again when the library is, so a refresh also revises or withdraws the linked run.
  useEffect(() => {
    if (!absent) return;
    const controller = new AbortController();
    getStrategyRunRecord(requested, { signal: controller.signal })
      .then((run) => {
        if (!controller.signal.aborted) setRead(run?.id === requested ? { id: requested, run, status: "loaded" } : { id: requested, run: null, status: "failed" });
      })
      .catch((cause: unknown) => {
        if (controller.signal.aborted || isAbortError(cause)) return;
        setRead({ id: requested, run: null, status: isApiError(cause) && cause.status === 404 ? "missing" : "failed" });
      });
    return () => controller.abort();
  }, [absent, requested, data, attempt]);

  const current = absent && read?.id === requested ? read : null;
  const run = current?.run ?? null;
  const merged = useMemo(() => data && run ? { ...data, runs: [...data.runs, run] } : data, [data, run]);
  const status: LinkedRunStatus = !absent ? "none" : current?.status ?? "loading";
  return {
    data: merged, status, requested,
    retry: () => { setRead(null); setAttempt((value) => value + 1); }
  };
}

export function LinkedRunNotice({ status, runId, onRetry }: { status: LinkedRunStatus; runId: string; onRetry: () => void }) {
  if (status === "none") return null;
  const name = <code className="break-all font-mono text-xs">{runId}</code>;
  if (status === "missing" || status === "failed") {
    return (
      <div role="alert" className="space-y-2 rounded-md border border-border/70 px-4 py-3 text-sm">
        <p>{status === "missing"
          ? <>The linked run {name} was not found, or you do not have access to it.</>
          : <>The linked run {name} could not be read.</>}</p>
        {status === "failed" ? <Button type="button" size="sm" variant="outline" onClick={onRetry}>Try again</Button> : null}
      </div>
    );
  }
  return (
    <p role="status" className="text-sm text-muted-foreground">
      {status === "loading"
        ? <>Reading the linked run {name}.</>
        : <>The linked run {name} was not among the recent runs, so it was read separately and is listed with them below.</>}
    </p>
  );
}
