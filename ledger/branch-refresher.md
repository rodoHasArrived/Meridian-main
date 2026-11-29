# Branch refresher ledger

## Updates

| Date | PR | Reason | Head SHA before | Head SHA after | CI result afterwards |
|---|---|---|---|---|---|
| 2026-11-29 | 3774 | Priority 3: ready, green on head, behind main (base 464f53d) | a1ddcb373d80d784ac0e778d70fc2bca1fe6bb23 | 9c91033c6877c5f12d4994595285de3f294a9f15 (base now b6ea3191) | Pending at 07:14Z; mergeable_state unstable. Re-check next run. |
| 2026-11-29 | 3811 | Priority 3: ready, green on head, behind main (base 7287136) | 22a964ff03ec7bfa52929afe6361317f5fe90a6c | 3f6319baea5f5fe81dd34527888af76071967b00 | Pending at 07:14Z; mergeable_state unstable. Re-check next run. |
| 2026-11-29 | 3733 | Priority 5 (draft): behind main since 2026-11-24, last push 11-24 | fd8b06012e50df1e70d356d773ceb4d326aa024a | not read (update accepted, "in progress") | Pending at 07:14Z. Re-check next run. Level 3, do not merge. |

## Conflicting PRs

Recorded for the author to resolve. A conflict here means GitHub refused the update with "merge conflict between base and head", or mergeable_state read as dirty. Files are not known unless stated.

| PR | Conflicting files | First seen |
|---|---|---|
| 3756 | not known (update refused 2026-11-29 07:13Z with a merge conflict; last push 11-26 11:41) | 2026-11-29 |
| 3758 | not known (mergeable_state dirty; base is claude/meridian-observability-review-r88cxu, stacked on #3739) | 2026-11-29 |
| 3809 | not known (pr-hygiene 11-28: dirty; last push 11-29 03:40; 276 changed files) | 2026-11-28 |
| 3528 | not known (pr-hygiene: dirty; verify-desktop CS1660 also failing) | 2026-11-25 |
| 3523 | not known (draft state not re-checked; pr-hygiene: dirty; archive-only) | 2026-11-25 |
| 3491 | browser source and generated assets (per PR body merge-tree check); last push 11-11 | 2026-11-25 |
| 3586 | not known (pr-hygiene: dirty; all Meridian CI lanes cancelled; last push 11-26 10:17) | 2026-11-26 |
| 3787 | not known (pr-hygiene 11-28: dirty; gates success) | 2026-11-28 |
| 3771 | not known (pr-hygiene 11-28: dirty; gates success; scope-gate report) | 2026-11-28 |

Removed since last run: 3610, 3556 (earlier), and 3762 (no longer in the open list; merged or closed).

## Run log

- 2026-11-25 20:27Z | main 9293ac60 | 58 open PRs from claude/ and codex/ (incl. dependabot); queue depth not counted | updated 0
- 2026-11-26 07:13Z | main 2d3e7fa5 | 61 open PRs in total. Runs in the queue: 19 queued + 16 in progress = 35 workflow runs, many with several jobs each, so check runs are well above the 40 threshold. Queue judged saturated; no update | updated 0
- 2026-11-29 07:13Z | main b6ea3191 | Queue: 0 workflow runs queued, 14 in progress (mostly main push b6ea3191, PR 3757, and claude/fix-moq-stragglers). Below the saturation threshold; budget used 3 of 5. 3756 refused (conflict); 3774, 3811, 3733 accepted | updated 3
