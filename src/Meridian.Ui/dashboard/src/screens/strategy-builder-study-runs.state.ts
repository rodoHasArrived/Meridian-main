// State and commands for background walk-forward studies: the polled list, starting, cancelling and
// starting again, and the study the address names (?studyRun=<id>), which a reload opens again.
import { useCallback, useEffect, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { useCommandIdentity } from "@/hooks/use-command-identity";
import { usePolledRead } from "@/hooks/use-polled-read";
import {
  cancelStrategyBuilderStudyRun,
  getStrategyBuilderStudyRun,
  getStrategyBuilderStudyRunResult,
  getStrategyBuilderStudyRuns,
  startStrategyBuilderStudyRun
} from "@/lib/api/strategy-builder-study-runs.api";
import { isAbortError, isApiError } from "@/lib/api-errors";
import { formatCount } from "@/lib/format";
import { describeBuilderError } from "@/screens/strategy-builder-screen.view-model";
import type { StrategyBuilderWalkForwardRequest, StrategyBuilderWalkForwardResponse } from "@/types";
import type { StrategyBuilderStudyRunDetail, StrategyBuilderStudyRunList, StrategyBuilderStudyRunSummary } from "@/types/strategy-builder-study-runs.types";

const ACTIVE_POLL_MS = 2_000;
const IDLE_POLL_MS = 30_000;
const STUDY_RUN_PARAM = "studyRun";
const START_UNCERTAIN = "The host did not answer, so whether the study started is not known. Trying again will not start it twice.";

export function isOutstanding(run: StrategyBuilderStudyRunSummary): boolean {
  return run.status === "Queued" || run.status === "Running";
}

/** What an unfinished study is doing, in words. Progress that has not been reported is not a zero. */
export function describeOutstanding(run: StrategyBuilderStudyRunSummary): string {
  if (run.status === "Queued") return run.waitsForOwnStudy ? "Waiting for an earlier study" : "Waiting to start";
  if (run.cancelRequestedAt) return "Cancel requested. Waiting for the study to stop.";
  const progress = run.progress;
  if (!progress) return "Running. Progress is not known yet.";
  const window = Math.min(progress.windowsCompleted + 1, progress.windows);
  return `Window ${formatCount(window)} of ${formatCount(progress.windows)} · ${formatCount(progress.backtestsFinished)} of up to ${formatCount(progress.backtestsPlanned)} backtests`;
}

/** True while the last poll does not yet show what a command returned. */
function isAhead(command: StrategyBuilderStudyRunSummary, listed: StrategyBuilderStudyRunSummary | undefined): boolean {
  return !listed || (isOutstanding(listed) && command.cancelRequestedAt !== null && listed.cancelRequestedAt === null);
}

function mergeRuns(list: StrategyBuilderStudyRunList | null, commands: StrategyBuilderStudyRunSummary[]): StrategyBuilderStudyRunSummary[] {
  const listed = list?.runs ?? [];
  const ahead = commands.filter((command) => isAhead(command, listed.find((run) => run.runId === command.runId)));
  return [
    ...ahead.filter((command) => !listed.some((run) => run.runId === command.runId)),
    ...listed.map((run) => ahead.find((command) => command.runId === run.runId) ?? run)
  ];
}

interface OpenedStudy {
  key: string;
  detail: StrategyBuilderStudyRunDetail | null;
  result: StrategyBuilderWalkForwardResponse | null;
  error: unknown;
}

/** Reads the study the address names, and its result once it has one. Reads again when its state changes. */
function useOpenedStudy(runId: string | null, listedStatus: string | undefined) {
  const [attempt, setAttempt] = useState(0);
  const [opened, setOpened] = useState<OpenedStudy | null>(null);
  const key = JSON.stringify([runId, listedStatus, attempt]);
  useEffect(() => {
    if (!runId) return undefined;
    const controller = new AbortController();
    const load = async () => {
      let detail: StrategyBuilderStudyRunDetail | null = null;
      try {
        detail = await getStrategyBuilderStudyRun(runId, { signal: controller.signal });
        const result = detail.run.status === "Completed" ? await getStrategyBuilderStudyRunResult(runId, { signal: controller.signal }) : null;
        if (!controller.signal.aborted) setOpened({ key, detail, result, error: null });
      } catch (error) {
        if (!controller.signal.aborted && !isAbortError(error)) setOpened({ key, detail, result: null, error });
      }
    };
    void load();
    return () => controller.abort();
  }, [key, runId]);
  return { opened: runId && opened?.key === key ? opened : null, reload: useCallback(() => setAttempt((value) => value + 1), []) };
}

export function useStrategyBuilderStudyRuns() {
  const [outstanding, setOutstanding] = useState(false);
  const { data, error } = usePolledRead(getStrategyBuilderStudyRuns, outstanding ? ACTIVE_POLL_MS : IDLE_POLL_MS);
  /** What start and cancel returned, shown until a poll includes it. */
  const [commands, setCommands] = useState<StrategyBuilderStudyRunSummary[]>([]);
  const [seen, setSeen] = useState(data);
  if (seen !== data) {
    setSeen(data);
    if (data) setCommands((current) => current.filter((command) => isAhead(command, data.runs.find((run) => run.runId === command.runId))));
  }
  const runs = mergeRuns(data, commands);
  const anyOutstanding = runs.some(isOutstanding);
  if (anyOutstanding !== outstanding) setOutstanding(anyOutstanding);

  /** "start", or the study a command is acting on. */
  const [pending, setPending] = useState<string | null>(null);
  const [commandError, setCommandError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const starts = useCommandIdentity();
  const restarts = useCommandIdentity();

  const send = useCallback(async (target: string, command: () => Promise<StrategyBuilderStudyRunSummary>, done: string, fallback: string) => {
    setPending(target);
    setCommandError(null);
    setNotice(null);
    try {
      const run = await command();
      setCommands((current) => [run, ...current.filter((other) => other.runId !== run.runId)]);
      setNotice(done);
    } catch (failure) {
      setCommandError(describeBuilderError(failure, "manage", fallback));
    } finally {
      setPending(null);
    }
  }, []);

  /** Sends one start under an identifier that a retry after a lost response reuses. */
  const submit = useCallback(async (
    identity: ReturnType<typeof useCommandIdentity>, key: unknown, request: StrategyBuilderWalkForwardRequest
  ) => {
    try {
      const run = await startStrategyBuilderStudyRun(identity.identify("study", key), request);
      identity.settle();
      return run;
    } catch (failure) {
      const refused = isApiError(failure) && failure.status < 500;
      if (identity.fail(refused) && !isApiError(failure)) throw new Error(START_UNCERTAIN, { cause: failure });
      throw failure;
    }
  }, []);

  const start = useCallback((request: StrategyBuilderWalkForwardRequest) => send(
    "start", () => submit(starts, request, request),
    "Study started in the background.", "The study could not be started."
  ), [send, starts, submit]);

  const startAgain = useCallback((runId: string) => send(
    runId, async () => submit(restarts, runId, (await getStrategyBuilderStudyRun(runId)).request),
    "The same study was started again as a new run.", "The study could not be started again."
  ), [restarts, send, submit]);

  const cancel = useCallback((runId: string) => send(
    runId, () => cancelStrategyBuilderStudyRun(runId), "Cancel requested.", "The study could not be cancelled."
  ), [send]);

  const [params, setParams] = useSearchParams();
  const openId = params.get(STUDY_RUN_PARAM)?.trim() || null;
  const open = useCallback((runId: string | null) => setParams((current) => {
    const next = new URLSearchParams(current);
    if (runId) next.set(STUDY_RUN_PARAM, runId);
    else next.delete(STUDY_RUN_PARAM);
    return next;
  }), [setParams]);
  // Waits for the first list, so a study is not read once without its state and again with it.
  const listAnswered = data !== null || error !== null;
  const { opened, reload } = useOpenedStudy(listAnswered ? openId : null, runs.find((run) => run.runId === openId)?.status);

  return {
    runs,
    /** True once a list has been read; before that an empty list means nothing. */
    loaded: data !== null,
    listError: error,
    unreadable: data?.unreadable ?? 0,
    /** Null until the host has said. */
    acceptingRuns: data?.acceptingRuns ?? null,
    pending, commandError, notice,
    start, startAgain, cancel,
    openId, open, opened, reload
  };
}

export type StrategyBuilderStudyRunsState = ReturnType<typeof useStrategyBuilderStudyRuns>;
