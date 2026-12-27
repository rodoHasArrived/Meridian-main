# Retire unused fund workflow commands

**Status:** canonical
**Owner:** core-team
**Reviewed:** 2026-12-24

- 2026-12-24: Removed `Meridian.Workflow.Workflows.FundWorkflowCommandHandler` and its
  `Meridian.Contracts.Workstation` types, including `FundWorkflowOverallStatus`, `FundWorkflowStage`,
  `FundWorkflowSubStatus`, `FundWorkflowRejectionReasonCode`, `FundWorkflowCommandMetadata`,
  `FundWorkflowState`, and the 15 command records from `StartWorkflow` to `ReopenWorkflow`.
  Source callers should use `OperationsContinuityWorkflowService`. The retired types had no
  HTTP, CLI, host, browser or WPF callers, so the removal takes effect immediately.
  Routes, payloads and approval rules are unchanged. Existing case histories stay readable.
  Reverting the change restores the removed types.
