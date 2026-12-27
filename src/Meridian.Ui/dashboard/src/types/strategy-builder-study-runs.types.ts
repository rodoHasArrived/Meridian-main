// Background walk-forward studies (StrategyBuilderStudyRunModels.cs).
import type { StrategyBuilderObjective, StrategyBuilderWalkForwardRequest } from "./strategy-builder.types";

export type StrategyBuilderStudyRunStatus = "Queued" | "Running" | "Completed" | "Failed" | "Cancelled" | "Interrupted";

export interface StrategyBuilderStudyProgress {
  windowsCompleted: number;
  windows: number;
  backtestsFinished: number;
  /** An upper bound: a window with no usable training choice skips its test run. */
  backtestsPlanned: number;
}

export interface StrategyBuilderStudyRunSummary {
  runId: string;
  status: StrategyBuilderStudyRunStatus;
  definitionName: string;
  from: string;
  to: string;
  objective: StrategyBuilderObjective;
  submittedBy: string;
  submittedAt: string;
  windows: number;
  backtestsPlanned: number;
  /** Stored bars are read from then on, so files changed while it runs can affect it unless it uses a sealed working set. */
  startedAt: string | null;
  /** Null while outstanding, and when the host stopped under the study. */
  finishedAt: string | null;
  interruptionNoticedAt: string | null;
  cancelRequestedAt: string | null;
  cancelRequestedBy: string | null;
  message: string | null;
  /** Null when not known, for example when another host is running it. */
  progress: StrategyBuilderStudyProgress | null;
  /** True when a queued study waits behind another of the same company. */
  waitsForOwnStudy: boolean;
}

export interface StrategyBuilderStudyRunDetail {
  run: StrategyBuilderStudyRunSummary;
  request: StrategyBuilderWalkForwardRequest;
}

export interface StrategyBuilderStudyRunList {
  /** Newest first. */
  runs: StrategyBuilderStudyRunSummary[];
  /** Stored studies that could not be read, and so are not in `runs`. */
  unreadable: number;
  /** False when this host cannot start or cancel studies. */
  acceptingRuns: boolean;
}
