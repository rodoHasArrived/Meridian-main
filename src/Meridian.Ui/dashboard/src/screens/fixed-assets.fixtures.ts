// Synthetic fixed-asset records shaped like the server's camelCase JSON, for tests only.
import type { DepreciationPreview, DepreciationRun, DepreciationSchedule, FixedAssetPosition, FixedAssetWorkbench } from "@/lib/api/fixed-assets.api";
import { BOOK_ID } from "@/screens/accounting-trial-balance-file.fixtures";

export const asset = (overrides: Partial<FixedAssetPosition> = {}): FixedAssetPosition => ({
  assetId: "22222222-2222-4222-8222-222222222222", displayName: "Office server", currency: "USD", cost: 36000, salvageValue: 0,
  inServiceDate: "2026-01-01", usefulLifeMonths: 36, method: "StraightLine", decliningBalanceFactor: 2, depreciatedThrough: "2026-10-31", retiredOn: null,
  recordedBefore: 10000, posted: 1000, awaitingPosting: 0, withdrawn: 0, netBookValue: 25000, remaining: 25000, chargedAfterRetirement: 0, issue: null,
  registeredBy: "controller", registeredAtUtc: "2026-11-02T09:00:00Z", evidenceUri: "evidence://invoice-1", revisions: [], ...overrides
});

export const schedule: DepreciationSchedule = {
  scheduleId: "depreciation:11111111111141118111111111111111:20261130", version: 1, entityId: "entity-1", cadence: "Monthly", firstRunOn: "2026-11-30",
  endsOn: null, monthEnd: true, createdBy: "controller", createdAtUtc: "2026-12-01T09:00:00Z"
};

export const run = (overrides: Partial<DepreciationRun> = {}): DepreciationRun => ({
  occurrenceId: "occurrence-1", scheduleId: schedule.scheduleId, effectiveDate: "2026-11-30", state: "Drafted", amount: 1000, assetCount: 1,
  journalEntryId: "journal-1", journalStatus: "Draft", periodId: "period-11", reason: null, lockOwner: null, reopenPath: null, ...overrides
});

export const workbench = (overrides: Partial<FixedAssetWorkbench> = {}): FixedAssetWorkbench => ({
  fundProfileId: "fund-alpha", ledgerBookId: BOOK_ID, currency: "USD", canManage: true, canSetUpScheduling: false, schedulingIssue: null,
  assets: [], schedules: [], runs: [], ...overrides
});

export const schedulePreview = (overrides: Partial<DepreciationPreview["runs"][number]> = {}): DepreciationPreview => ({
  fingerprint: "fingerprint-1", currency: "USD", scheduleId: schedule.scheduleId,
  runs: [{
    effectiveDate: "2026-11-30", windowStart: "2026-11-01", amount: 1000, earlierAmount: 0, blocker: null, periodMissing: false,
    assets: [{ assetId: asset().assetId, displayName: "Office server", amount: 1000, earlierAmount: 0, periods: 1 }], ...overrides
  }]
});
