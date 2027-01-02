# Retained quality scoring — 2026-12-29

Baseline `a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`.
See the [complete review](../../../docs/engineering/runtime-performance-review-2026-12-29.md)
for the contract, five-case results, memory qualification, 22 opportunities and validation.

- `controlled-*.json`: 20 accepted process blocks, each two warmups and seven timed observations.
- `comparison.json`: validated pooled and per-round summaries; no p95 or production capacity claim.
- `environment.json`: exact commands/settings/affinity, binary and source identities, interrupted-run history.
- `baseline-initial-*.json`: exploratory observations; different tiering/affinity, not pooled.
- `interrupted/`: incomplete 500k comparison retained, excluded wholesale; one process exited -9.
- `memory-2000000-*.json`, `memory-comparison.json`, `memory-commands.json`: separate four-block diagnostic;
  final forced GC happens only after all scored operations and cleanup, never in official timing samples.
- `validation.json`: actual TRX counters/outcomes and hashes, including failed/aborted attempts and 12 static checks.
- `overlap-review.json`: original-baseline and 31-open-PR filename review, with same-project overlap disclosure.
- `integration-validation.json`: separately recorded rebuilds and 56 passing tests after integrating
  `9b13a1c6d7d45b96d8508b7ada872642e0d01472`, plus the refreshed 26-open-PR overlap review.

At two million clean rows the complete scoring call improved from 7,348.130 to 4,133.922 ms
(43.74%); process allocation fell 33.87%. The official median sampled RSS increased 12.35%.
The follow-up finds no enduring row-sized managed retention, but RSS/peak neutrality is not established.
Full Storage runtime validation is resource-limited: 1,426 of 1,428 cases passed, two existing
long-line fixtures exhausted memory and larger-heap retries aborted. The 51 directly relevant
candidate tests pass without skips. After integration, those 51 and five new upstream checkpoint
cases pass without skips. The frozen measurements retain their original assembly identities;
they do not quantify the rebuilt integrated binaries. Keep the PR a draft pending hosted checks and human review.

Fixtures are synthetic market observations, filesystem-warm on tmpfs. The retained input and
full scoring/history invariants remain checked. These are not SSD, native Windows, browser,
PostgreSQL or real-account measurements. Do not combine their gains with other open optimization PRs.
