# Ledger: operator-day (Simulated operator day)

Simulation only. These findings come from simulated personas and static code reading, not from real user research.

## Open findings

| ID | Persona | Friction point | Route or files | First seen | Last seen | Status |
|---|---|---|---|---|---|---|
| operator-day-001 | Quant researcher | WPF "Promote to Paper" calls PromotionService.ApproveAsync in-process with no EvidenceReferences, so the server's GetMissingEvidenceRequirements always refuses it. The failure reason is dropped: the shell just navigates to Run Detail. It also has no evaluation preview, no acknowledgement, a canned reason, ApprovedBy=Environment.UserName, and it bypasses the shared /api/promotion seam. No test covers PromoteActiveRunAsync | src/Meridian.Wpf/Services/StrategyWorkspaceShellPresentationService.cs:161-207; ViewModels/StrategyWorkspaceShellViewModel.cs:527-543; PromotionService.cs:520 | 2026-12-22 | 2026-12-22 | closed (PR #4619 merged 2026-12-23) |
| operator-day-002 | Quant researcher | Browser paper promotion learns that no Evidence Vault reference is retained only after evaluate, acknowledge and approve. The reason is plain text with no link to Evidence Workbench | dashboard screens/strategy-screen.view-model.ts:1027-1072, 1557-1585 (buildPaperPromotionApprovalRequest) | 2026-12-22 | 2026-12-22 | closed (PR #4619 merged 2026-12-23) |
| operator-day-003 | Quant researcher | The approval rationale is canned: approvalReason and reviewNotes are fixed strings. One checkbox stands for every required checklist item, and every item cites the same single vault reference, so the record cannot say what the researcher actually reviewed | strategy-screen.view-model.ts:1574-1583; Strategies/Promotions/PromotionApprovalChecklist.cs | 2026-12-22 | 2026-12-22 | closed (PR #4619 merged 2026-12-23) |
| operator-day-004 | Quant researcher | Backtest-to-Paper evaluation does not consider the run's replay data-quality warnings (GapFilled, Repaired, LowQuality, or "coverage not retained"). These show only in the replay provenance panel | PromotionService.cs EvaluateAsync policyInput (~182-207); dashboard strategy-screen.replay-provenance.tsx | 2026-12-22 | 2026-12-22 | closed (PR #4619 merged 2026-12-23) |
| operator-day-005 | Quant researcher | The Builder sweep shows counted trials and deflated Sharpe, but promotion evaluation still uses the raw Sharpe of the selected run. Same root cause as backtesting-008 | strategy-builder-trial-count.ts (3d0a7fbf7); PromotionService.cs | 2026-12-22 | 2026-12-22 | closed (PR #4619 merged 2026-12-23) |

## Run log

- 2026-12-22 | main 82e7c596d | Quant researcher promoting a strategy to paper (ISO W52, mod 6 = 4) | code only, UI not run | Tasks: start-of-day review queue, sweep trial check, replay provenance check, paper/backtest parity, evaluate and approve paper promotion (browser), same promotion from WPF, Evidence Vault interruption, hand-off of the paper session in Trading | First recorded run. The browser promotion gate fails closed correctly, but the WPF one-click promote cannot succeed and hides the reason (001). Parity now measures slippage against the assumption (backtesting-005 partly addressed, f6db740fa). The Builder counts trials, but promotion ignores the count (005 / backtesting-008).
