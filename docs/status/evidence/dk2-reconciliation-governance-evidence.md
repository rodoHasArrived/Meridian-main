# DK2 reconciliation and governance evidence

**Status:** active
**Owner:** Governance/Fund Ops
**Reviewed:** 2026-12-10

The governance readiness report checks one reconciliation evaluation and the Trading and
Governance/Fund Ops decisions on that evaluation. The
[historical DK2 criteria](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/summaries/kernel-readiness-dashboard.md#dk2---promotion--export--reconciliation)
place separate requirements on export parity, end-to-end explainability, and buyer workflow
acceptance. This report row covers reconciliation and its owner decisions.

## Retain the audit record and owner decisions

1. Use a retained evaluation written by `JsonlReconciliationGovernanceAuditStore` to
   `<dataRoot>/reconciliation/governance-audit.jsonl`. The ordinary trading-readiness read does
   not write this audit. If no audited evaluation is available, leave the report gap open.
2. In the Git-ignored `artifacts/dk2-reconciliation/<yyyy-mm-dd>/`, where the date is the UTC date
   of the evaluation's `asOf`, retain the selected native JSON Lines row as
   `reconciliation-evidence.json`. Use the row with `evidenceVersion` 1 and preserve its exact
   bytes, including the chosen trailing newline, when computing its SHA-256. The separate
   reconciliation Markdown and PascalCase JSON export are for review, not input to this check.
3. After approval, record the two actual decisions in `dk2-operator-signoff.json` in the same
   directory. Reviewers must confirm the named owner's authority and source of each decision.
   Retain the approval references in the owner's evidence system. If another evaluation replaces
   the record, collect decisions bound to the replacement. Keep historic evidence in its existing
   retention location.

The sign-off file contains these fields.

| Field | Required value |
| --- | --- |
| `contractName`, `schemaVersion` | `dk2-reconciliation-signoff` and integer `1`. |
| `dateStamp` | The selected run directory's UTC date. |
| `strategyRunId`, `reconciliationRunId`, `reconciliationSnapshotFingerprint` | Exact values from the retained audit row. |
| `evidenceSha256` | Lowercase hexadecimal SHA-256 of the audit file bytes, without a prefix. |
| `approvals` | Exactly one approved decision for each `owner` role, `Trading` and `Governance/Fund Ops`. Each object supplies `decision` (`approved`), `approvedBy`, `approvedAtUtc` with a UTC or offset timestamp, and a nonempty `approvalEvidence` reference. |

## Generate the report

```bash
python build/scripts/docs/generate-governance-readiness-dashboard.py --summary
```

The report uses the newest dated directory and leaves a gap if either file is missing or invalid.
It requires an authoritative `Ready` evaluation with no waiver, open critical break, chronology
defect, or recorded breach. Reported counts, observed variance, and break age must agree with
the retained policy limits. Each approval must be dated at or after the evaluation and point to
the same run, snapshot, and file bytes through the sign-off record. The check validates retained
record consistency. The original approval system and reviewers establish signer authority.
