import { useCallback, useEffect, useState } from "react";
import { useRequestLifecycle } from "@/hooks/use-request-lifecycle";
import { useOnGlobalRefresh } from "@/lib/global-refresh";
import { ApiError } from "@/lib/api-errors";
import { financialSync, type FinancialConnection, type FinancialRun, type FinancialRunView } from "@/lib/api/financial-sync.api";

export const historySize = 10;
export type SyncAction = (signal: AbortSignal) => Promise<unknown>;

interface Selection { itemId?: string; offset?: number; runId?: string }
interface Snapshot {
  connections: FinancialConnection[];
  connection?: FinancialConnection;
  offset: number;
  hasMore: boolean;
  runs: FinancialRun[];
  view?: FinancialRunView;
}

function validateDetail(view: FinancialRunView, selected: FinancialRun, accounts: string[]) {
  const { run, controls, revisions, attempts, pages, exceptions, decisions } = view.detail;
  const current = view.detail.balanceAssessments ?? [];
  const decimal = (value: string | null) => value == null || (typeof value === "string" && /^-?\d+(\.\d+)?$/.test(value));
  if (run.runId !== selected.runId || run.itemId !== selected.itemId || run.connectionId !== selected.connectionId ||
      !Number.isSafeInteger(run.version) || run.version < selected.version || !run.counts ||
      ![controls, revisions, attempts, pages, exceptions, decisions, view.excludableIssueIds].every(Array.isArray) ||
      !Array.isArray(current) || current.some(a => !a.assessmentId || !a.feedReceiptId || !a.evidenceDigest ||
        !accounts.includes(a.control.accountId) || !Number.isSafeInteger(a.checkpointVersion) || a.checkpointVersion < 1 ||
        !Number.isSafeInteger(a.movementCount) || a.movementCount < 0 || !a.reason || !a.control.currency ||
        (a.control.verification === "Unavailable" && (a.reason === "Compared" || a.control.variance != null ||
          a.control.expectedClosing != null)) ||
        (a.control.verification !== "Unavailable" && (a.reason !== "Compared" || !a.control.openingBatchId ||
          !a.control.closingBatchId || !a.control.from || !a.control.through || a.control.opening == null ||
          a.control.expectedClosing == null || a.control.observedClosing == null || a.control.variance == null ||
          (a.control.verification === "Verified") !== /^-?0+(\.0+)?$/.test(a.control.variance)))) ||
      [...controls, ...current.map(a => a.control)].some(c => c.inflows == null || c.outflows == null ||
        (c.verification !== "Verified" && c.verification !== "Variance" && c.verification !== "Unavailable") ||
        ![c.opening, c.inflows, c.outflows, c.expectedClosing, c.observedClosing, c.variance].every(decimal)) ||
      revisions.some(r => !decimal(r.cashMovement))) {
    throw new Error("Incomplete synchronization evidence.");
  }
}

export function useFinancialSync(services: typeof financialSync) {
  const [snapshot, setSnapshot] = useState<Snapshot>();
  const { status, start, succeed, fail, finish } = useRequestLifecycle({
    operation: "financial-sync", runningMessage: "Checking bank activity…", successMessage: "Bank activity loaded."
  });

  const load = useCallback(async (selection: Selection = {}, action?: SyncAction) => {
    const token = start({ busyMode: "drop", runningMessage: action ? "Submitting the request and checking its outcome…" : undefined });
    if (!token) return;
    try {
      const signal = token.signal;
      if (action) await action(signal);
      if (!token.isCurrent()) return;
      const connections = await services.connections(signal);
      if (!Array.isArray(connections) || connections.some(c => !c.itemId || !Array.isArray(c.accountIds))) {
        throw new Error("Incomplete connection list.");
      }
      const connection = selection.itemId ? connections.find(c => c.itemId === selection.itemId) : connections[0];
      if (!connection && selection.itemId) throw new Error("Connection access changed.");
      const offset = selection.offset ?? 0;
      const page = connection ? await services.runs(connection.itemId, offset, historySize + 1, signal) : [];
      if (!Array.isArray(page) || page.some(r => r.itemId !== connection?.itemId || r.connectionId !== connection?.connectionId ||
        !r.runId || !r.counts || !Number.isSafeInteger(r.version))) throw new Error("Invalid run history.");
      const runs = page.slice(0, historySize);
      const selected = selection.runId ? runs.find(r => r.runId === selection.runId) : runs[0];
      if (selection.runId && !selected) throw new Error("Run history changed.");
      if (!token.isCurrent()) return;
      const view = selected ? await services.detail(selected.itemId, selected.runId, signal) : undefined;
      if (selected) {
        if (!view) throw new Error("Missing run details.");
        validateDetail(view, selected, connection?.accountIds ?? []);
      }
      if (!token.isCurrent()) return;
      setSnapshot({ connections, connection, offset, hasMore: page.length > historySize, runs, view });
      succeed(token);
    } catch (error) {
      if (!token.isCurrent()) return;
      token.safeSetState<Snapshot | undefined>(setSnapshot, undefined);
      const message = error instanceof ApiError && (error.status === 401 || error.status === 403)
        ? "Bank activity requires access to every mapped account. Check your company and permissions."
        : error instanceof ApiError && error.status === 409
          ? "The run or connection changed. Reload activity before deciding."
          : action ? "The outcome is unconfirmed. Reload activity before sending another request."
            : "Bank activity is unavailable. Check your connection and reload.";
      fail(token, new Error(message), { message, retry: false });
    } finally {
      finish(token);
    }
  }, [fail, finish, services, start, succeed]);

  useEffect(() => { void load(); }, [load]);
  const current = { itemId: snapshot?.connection?.itemId, offset: snapshot?.offset, runId: snapshot?.view?.detail.run.runId };
  useOnGlobalRefresh(() => load(current));
  return {
    snapshot, status, load,
    apply: (action: SyncAction, latest = false) => load(latest ? { itemId: current.itemId } : current, action)
  };
}
