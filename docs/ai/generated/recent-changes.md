# Meridian AI Recent Changes

> Auto-generated on 2026-12-11T01:36:44Z by `build/scripts/docs/generate-ai-navigation.py`. Do not edit manually.

Rolling source-file activity for the last 14 days.

| File | Subsystem | Last modified | Commit | Summary | Touches |
|---|---|---|---|---|---|
| `src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.cs` | Desktop and UI Workflows | 2026-12-10T18:32:16-07:00 | `b4c642ce` | [Level 2] Multi-book accounting: freeze a posted book's basis, currency and scope, and retain its policy revisions (#4087) | 6 |
| `src/Meridian.Storage/Ledger/PostgresLedgerJournalStore.cs` | Providers and Storage | 2026-12-10T18:32:16-07:00 | `b4c642ce` | [Level 2] Multi-book accounting: freeze a posted book's basis, currency and scope, and retain its policy revisions (#4087) | 2 |
| `src/Meridian.Contracts/Ledger/LedgerBookIdentityRevisionDtos.cs` | Host and Composition | 2026-12-10T18:32:16-07:00 | `b4c642ce` | [Level 2] Multi-book accounting: freeze a posted book's basis, currency and scope, and retain its policy revisions (#4087) | 1 |
| `src/Meridian.Storage/Ledger/LedgerBookIdentityRules.cs` | Providers and Storage | 2026-12-10T18:32:16-07:00 | `b4c642ce` | [Level 2] Multi-book accounting: freeze a posted book's basis, currency and scope, and retain its policy revisions (#4087) | 1 |
| `src/Meridian.Storage/Ledger/Migrations/V_ledger_091__ledger_book_identity_revisions.sql` | Providers and Storage | 2026-12-10T18:32:16-07:00 | `b4c642ce` | [Level 2] Multi-book accounting: freeze a posted book's basis, currency and scope, and retain its policy revisions (#4087) | 1 |
| `src/Meridian.Storage/Ledger/PostgresLedgerJournalStore.BookIdentity.cs` | Providers and Storage | 2026-12-10T18:32:16-07:00 | `b4c642ce` | [Level 2] Multi-book accounting: freeze a posted book's basis, currency and scope, and retain its policy revisions (#4087) | 1 |
| `src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.BookIdentity.cs` | Desktop and UI Workflows | 2026-12-10T18:32:16-07:00 | `b4c642ce` | [Level 2] Multi-book accounting: freeze a posted book's basis, currency and scope, and retain its policy revisions (#4087) | 1 |
| `src/Meridian.Application/Composition/Features/StorageFeatureRegistration.cs` | Host and Composition | 2026-12-10T18:29:55-07:00 | `db573815` | [Level 2] QLNet schedule-level independent check: rebuild bonds from declared terms (stacked on #4078) (#4082) | 7 |
| `src/Meridian.Contracts/FixedIncome/BondAnalyticsDtos.cs` | Host and Composition | 2026-12-10T18:29:55-07:00 | `db573815` | [Level 2] QLNet schedule-level independent check: rebuild bonds from declared terms (stacked on #4078) (#4082) | 3 |
| `src/Meridian.Instruments/FixedIncome/BondAnalyticsService.cs` | Instrument economics, reference data, and cash-flow projections | 2026-12-10T18:29:55-07:00 | `db573815` | [Level 2] QLNet schedule-level independent check: rebuild bonds from declared terms (stacked on #4078) (#4082) | 3 |
| `src/Meridian.Ui/dashboard/src/components/meridian/bond-analytics-panel.test.tsx` | Desktop and UI Workflows | 2026-12-10T18:29:55-07:00 | `db573815` | [Level 2] QLNet schedule-level independent check: rebuild bonds from declared terms (stacked on #4078) (#4082) | 3 |
| `src/Meridian.Ui/dashboard/src/components/meridian/bond-analytics-panel.tsx` | Desktop and UI Workflows | 2026-12-10T18:29:55-07:00 | `db573815` | [Level 2] QLNet schedule-level independent check: rebuild bonds from declared terms (stacked on #4078) (#4082) | 3 |
| `src/Meridian.Ui/dashboard/src/types/bond-analytics.types.ts` | Desktop and UI Workflows | 2026-12-10T18:29:55-07:00 | `db573815` | [Level 2] QLNet schedule-level independent check: rebuild bonds from declared terms (stacked on #4078) (#4082) | 3 |
| `src/Meridian.Contracts/FixedIncome/BondScheduleIndependentCheck.cs` | Host and Composition | 2026-12-10T18:29:55-07:00 | `db573815` | [Level 2] QLNet schedule-level independent check: rebuild bonds from declared terms (stacked on #4078) (#4082) | 1 |
| `src/Meridian.Instruments/FixedIncome/Verification/QlNetBondScheduleCheck.cs` | Instrument economics, reference data, and cash-flow projections | 2026-12-10T18:29:55-07:00 | `db573815` | [Level 2] QLNet schedule-level independent check: rebuild bonds from declared terms (stacked on #4078) (#4082) | 1 |
| `src/README.md` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 4 |
| `src/Meridian/Meridian.csproj` | Host and Composition | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 2 |
| `src/Meridian/UiServer.cs` | Host and Composition | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 2 |
| `src/Meridian.Connectivity.Fix/FixDropCopyActivitySource.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixDropCopyApplication.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixDropCopyBook.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixDropCopyEngine.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixDropCopyJournal.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixDropCopyOptions.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixDropCopyServiceCollectionExtensions.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixDropCopySession.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixDropCopyStatus.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixExecutionRecord.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/FixExecutionReportAdmission.cs` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/Meridian.Connectivity.Fix.csproj` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/README.md` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Connectivity.Fix/THIRD-PARTY-NOTICES.md` | Unmapped | 2026-12-10T18:27:17-07:00 | `0a529142` | [Level 2] Read-only FIX drop copy on QuickFIX/n feeding the brokerage activity seam (#4093) | 1 |
| `src/Meridian.Contracts/Api/UiApiRoutes.cs` | Host and Composition | 2026-12-10T18:14:01-07:00 | `223124b7` | [Level 2] Accounting rules: deterministic, explainable policy and rule selection (#4080) | 27 |
| `src/Meridian.Mcp/README.md` | MCP Integration | 2026-12-10T18:14:01-07:00 | `223124b7` | [Level 2] Accounting rules: deterministic, explainable policy and rule selection (#4080) | 7 |
| `src/Meridian.Mcp/Services/LedgerApiClient.cs` | MCP Integration | 2026-12-10T18:14:01-07:00 | `223124b7` | [Level 2] Accounting rules: deterministic, explainable policy and rule selection (#4080) | 4 |
| `src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.AccountingConfiguration.cs` | Desktop and UI Workflows | 2026-12-10T18:14:01-07:00 | `223124b7` | [Level 2] Accounting rules: deterministic, explainable policy and rule selection (#4080) | 3 |
| `src/Meridian.FinancialOperations/Ledger/AccountingJournalDraftService.cs` | Accounting preparation, reconciliation, and close | 2026-12-10T18:14:01-07:00 | `223124b7` | [Level 2] Accounting rules: deterministic, explainable policy and rule selection (#4080) | 2 |
| `src/Meridian.FinancialOperations/Ledger/AccountingPolicyService.cs` | Accounting preparation, reconciliation, and close | 2026-12-10T18:14:01-07:00 | `223124b7` | [Level 2] Accounting rules: deterministic, explainable policy and rule selection (#4080) | 2 |
| `src/Meridian.FinancialOperations/Ledger/AccountingPostingCandidateService.cs` | Accounting preparation, reconciliation, and close | 2026-12-10T18:14:01-07:00 | `223124b7` | [Level 2] Accounting rules: deterministic, explainable policy and rule selection (#4080) | 2 |
| `src/Meridian.FinancialOperations/Ledger/ConfiguredLedgerAccountResolver.cs` | Accounting preparation, reconciliation, and close | 2026-12-10T18:14:01-07:00 | `223124b7` | [Level 2] Accounting rules: deterministic, explainable policy and rule selection (#4080) | 2 |

