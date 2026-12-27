/** Mirrors AutomationBoardDtos, RecoveryStatusDtos and the backfill interruption and storage contracts. */

export type AutomationKind =
  | "Backfill" | "Report" | "StatementFetch" | "ArchiveMaintenance" | "AccrualJournal" | "FundFeeJournal" | "DepreciationJournal"
  | "RecurringJournal" | "MonthlyJournal" | "DailyValuation" | "BondRecheck" | "DiscoveryScreen" | "ProviderLedgerReconciliation";
export type AutomationState = "Unknown" | "OnSchedule" | "Due" | "Running" | "Missed" | "Blocked" | "Failed" | "Paused" | "Ended";

export interface AutomationSchedule {
  id: string;
  name: string;
  kind: AutomationKind;
  state: AutomationState;
  /** Null when no successful run is recorded. */
  lastSuccessUtc: string | null;
  lastResult: string;
  nextRunUtc: string | null;
  detail: string | null;
}

export interface AutomationSourceStatus {
  id: string;
  name: string;
  state: "Read" | "Unavailable" | "NotPermitted";
  /** Null when the source was not read. That is not the same as having no schedules. */
  scheduleCount: number | null;
  missedRule: string;
  detail: string | null;
}

export interface AutomationBoard {
  checkedAtUtc: string;
  sources: AutomationSourceStatus[];
  schedules: AutomationSchedule[];
  notIncluded: string[];
}

export interface RecoveryObjective {
  state: "Unproven" | "Proven" | "Breached";
  measuredSeconds: number | null;
  limitSeconds: number | null;
}

export interface RecoveryRun {
  startedAtUtc: string;
  completedAtUtc: string | null;
  passed: boolean;
}

export interface RecoveryStatus {
  available: boolean;
  unreadableReceipts: number;
  lastBackup: RecoveryRun | null;
  lastBackupFailedAtUtc: string | null;
  lastDrill: RecoveryRun | null;
  recoveryPoint: RecoveryObjective;
  recoveryTime: RecoveryObjective;
  /** The nightly check that a backup can be restored. Null when no check has ever reported to this host. */
  restoreCheck?: RecoveryRestoreCheck | null;
}

export interface RecoveryRestoreCheck {
  /** False when a result is there but could not be read, so nothing else here is known. */
  readable: boolean;
  passed: boolean;
  completedAtUtc: string | null;
  lastPassedAtUtc: string | null;
  overdue: boolean;
}

export interface BackfillUncoveredRange {
  symbol: string;
  from: string;
  to: string;
}

export interface BackfillInterruptionRecovery {
  executionId: string;
  state: "RangesMissing" | "NothingMissing" | "CoverageUnavailable" | "AlreadyResubmitted";
  message: string;
  ranges: BackfillUncoveredRange[];
  /** Present only when the listed ranges can be submitted. */
  confirmationCode: string | null;
  resubmissionId: string | null;
  resubmissionStatus: string | null;
}

export interface BackfillStorageCheck {
  freeBytes: number | null;
  warningBelowBytes: number;
  isLow: boolean;
  estimatedDaysUntilFull: number | null;
  trendSinceUtc: string | null;
  message: string;
}
