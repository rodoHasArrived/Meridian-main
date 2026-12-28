# Arrangement analysis API

Use the [financial arrangement builder](../domain/financial-arrangement-builder.md#saving-and-replaying-a-study) for examples and method restrictions. All operations below use POST under `/api/financial-arrangements` with ViewSecurityMaster or ViewDirectLending permission.

| Operation | Body | Response |
| --- | --- | --- |
| `study/export` | `ArrangementStudyRequest` | Complete study file |
| `study/replay` | Original file text in `packageJson` | Reproduced study file |
| `value/export` | `ArrangementValuationRequest` with pinned Discount curve | Valuation file |
| `value/replay` | Original file text in `packageJson` | Reproduced valuation file |
| `interim` | `ArrangementInterimRequest` | Signed amounts and diagnostics |

Keep the original JSON bytes, including decimal strings. Each export recalculates the supplied terms. Handle a 400 refusal by inspecting the terms or obtaining the complete original file. A successful replay establishes reproducibility only.

## Calculation and replay boundaries

- `ArrangementStudyRequest` pairs an optional funding schedule with one recorded history, or requires funding for a simultaneous ladder. `FinancialArrangementEvidence` produces `ArrangementStudyContent` and checks the digest on the surrounding `ArrangementStudyPacket`. The request and all outputs must survive recalculation before the caller can download the packet.
- `FinancialArrangementWorkbenchService` assembles the pinned projection and delegates discounting to the existing valuation engine. The internal `ValuationEvidenceContent` binds the request, projection, method version and result in a separate `ValuationEvidencePacket`.
- `ArrangementInterimRequest` supplies preview terms and an inspection date. `FinancialArrangementInterim` checks schedule eligibility and returns an `ArrangementInterimResult`. On refusal the amounts are unavailable. A consumer must check `IsCalculated` before interpreting zero interest.
