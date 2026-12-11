# Retained evidence

These compact receipts support the [assessment](../README.md) and [validation record](../validation.md).
They describe synthetic/local execution and source inspection; none is human approval or a
production-readiness certificate. Historical inputs and outputs are not silently relabeled.

| Receipt | Scope |
| --- | --- |
| [generation-validation.json](generation-validation.json) | Full maintained generation converged in two passes with no required failures; browser compilation/build included; advisory Docker/PlantUML availability recorded. |
| [test-summary.json](test-summary.json) | Counts, raw TRX hashes and failure details for the baseline negative control, implementation runs and final focused suite. Raw TRX/log files were local execution artifacts; the structured summary is retained here. |
| [interop-validation.json](interop-validation.json) | Actual native C# output read through its generated loader with PyArrow 23.0.0/pandas 2.2.3; 13 assertions including deliberate financial discrepancy detection. |
| [measurements.json](measurements.json) | Synthetic workloads, exact fixture checksums, five raw timings/allocations per size, runtime and whole-process memory. |
| [release-recheck-measurements.json](release-recheck-measurements.json) | Final rebased packaging/setup-wording rerun, including native fixture checksums and resource recheck; original measured sample remains the reported baseline for this after-only assessment. |
| [arrow-provenance.json](arrow-provenance.json) | Exact package hashes/signature verification, upstream commit and hashes of source/license/test files inspected. No reproduced source-to-binary build. |
| [storage-dependency-audit.json](storage-dependency-audit.json) | Successful scoped NuGet known-vulnerability query on resolved Storage dependencies. Feed/scan scope is limited to this receipt. |
| [pr-overlap.json](pr-overlap.json) | Open-PR head/file-list snapshot used for overlap decisions. Historical snapshot, not a claim of perpetual current status. |
| [pr-overlap-publication.json](pr-overlap-publication.json) | Refreshed 22-open-PR head/overlap summary after #4158 merged; full inspected file-list input hash retained. |
| [arrow-independent-loader-review.json](arrow-independent-loader-review.json) | Separate agent's numerical/schema/consumer review and independently authored Python IPC cases. |
| [verification_review.json](verification_review.json) | Separate agent review findings, resolution and source hashes at review time. |
| [verification_loader_checks.json](verification_loader_checks.json) | That reviewer's 12 independently executed current-loader consumer checks. |

The review receipts predate the final generated setup wording and notice packaging additions;
those small release-readiness changes were separately inspected and the final production/consumer
execution was repeated. Review hashes identify the precise source each reviewer inspected; they
must not be presented as hashes of a later commit. The root validation records the final tested
production file hashes independently.

The full upstream fetch material remains research input; this PR retains exact source URLs,
versions, findings and selected-package evidence rather than copying third-party source into
the repository. A candidate's upstream tests were inspected only where its record says so.
No upstream project's complete test suite was executed for this assessment.
