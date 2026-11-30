# Branch refresher ledger

## Updates

| Date | PR | Reason | Head SHA before | Head SHA after | CI result afterwards |
|---|---|---|---|---|---|
| 2026-11-29 | 3774 | Priority 3: ready, green on head, behind main (base 464f53d) | a1ddcb373d80d784ac0e778d70fc2bca1fe6bb23 | 9c91033c6877c5f12d4994595285de3f294a9f15 (base now b6ea3191) | Pending at 07:14Z; mergeable_state unstable. PR no longer open as of 2026-11-30 (merged or closed). |
| 2026-11-29 | 3811 | Priority 3: ready, green on head, behind main (base 7287136) | 22a964ff03ec7bfa52929afe6361317f5fe90a6c | 3f6319baea5f5fe81dd34527888af76071967b00 | Pending at 07:14Z; mergeable_state unstable. PR no longer open as of 2026-11-30 (merged or closed). |
| 2026-11-29 | 3733 | Priority 5 (draft): behind main since 2026-11-24, last push 11-24 | fd8b06012e50df1e70d356d773ceb4d326aa024a | not read (update accepted, "in progress") | Pending at 07:14Z. Still open as of 2026-11-30 draft, Level 3, do not merge. |
| 2026-11-30 | 3756 | Priority 3: ready, green on previous head, behind main (base 079f1bd0). Last push 02:53, over 3 hours ago. The 11-29 refusal was a conflict; main has since moved, and this update was accepted | e230a33b6f1abb0b81e6af809163b87f07f5d87c | 1deaccf219b3181e1f91af5294b12619bbc16202 (base now 6664e911) | Pending at 07:14Z; mergeable_state unstable. Re-check next run. |

## Conflicting PRs

Recorded for the author to resolve. A conflict here means GitHub refused the update with "merge conflict between base and head", or mergeable_state read as dirty. Files are not known unless stated.

| PR | Conflicting files | First seen |
|---|---|---|
| 3835 | not known (update refused 2026-11-30 07:13Z with a merge conflict; draft, docs-only, last push 04:13) | 2026-11-30 |
| 3765 | not known (update refused 2026-11-30 07:13Z with a merge conflict; ready, last push 11-26) | 2026-11-30 |
| 3840 | not known (mergeable_state dirty 2026-11-30; draft; last push 05:52, not attempted) | 2026-11-30 |
| 3839 | not known (mergeable_state dirty 2026-11-30; draft; last push 05:47, not attempted) | 2026-11-30 |
| 3836 | not known (mergeable_state dirty 2026-11-30; draft; last push 05:59, not attempted) | 2026-11-30 |
| 3749 | not known (update refused 2026-11-30 03:19Z with a merge conflict; draft; last push 11-25 15:04) | 2026-11-30 |
| 3491 | browser source and generated assets (per PR body merge-tree check); mergeable_state dirty 2026-11-30; last push 11-11 | 2026-11-25 |
| 3523 | not known (update refused 2026-11-30 03:19Z with a merge conflict; last push 11-26 10:17; archive-only) | 2026-11-25 |
| 3528 | not known (update refused 2026-11-30 03:19Z with a merge conflict; last push 11-26 10:43; also verify-desktop CS1660 failing on pr-hygiene 11-28) | 2026-11-25 |
| 3586 | not known (update refused 2026-11-30 03:19Z with a merge conflict; last push 11-26 10:17; earlier CI lanes cancelled) | 2026-11-26 |

Removed since last run: 3756 (conflict cleared; update accepted 2026-11-30), 3736, 3787, 3758, 3809, 3771 (no longer open), 3774, 3811 (no longer open), 3762 (no longer open as of 2026-11-29), 3610, 3556 (earlier).

## Run log

- 2026-11-25 20:27Z | main 9293ac60 | 58 open PRs from claude/ and codex/ (incl. dependabot); queue depth not counted | updated 0
- 2026-11-26 07:13Z | main 2d3e7fa5 | 61 open PRs in total. Runs in the queue: 19 queued + 16 in progress = 35 workflow runs, many with several jobs each, so check runs are well above the 40 threshold. Queue judged saturated; no update | updated 0
- 2026-11-29 07:13Z | main b6ea3191 | Queue: 0 workflow runs queued, 14 in progress (mostly main push b6ea3191, PR 3757, and claude/fix-moq-stragglers). Below the saturation threshold; budget used 3 of 5. 3756 refused (conflict); 3774, 3811, 3733 accepted | updated 3
- 2026-11-30 03:19Z | main 079f1bd0 | Queue: 0 workflow runs queued, 11 in progress, all on PRs 3833, 3826, 3771 and 3756 (pushed within 3 hours, so excluded). Below the saturation threshold. Candidates 3523, 3749, 3528, 3586 attempted; all four refused with "merge conflict between base and head". 3736, 3765, 3787, 3491 read as dirty and skipped. No PR met priority 1 or 2 (phase-fixer PRs 3728, 3729, 3730 are no longer open) | updated 0
- 2026-11-30 07:13Z | main 6664e911 | Queue: 1 workflow run queued and 7 in progress (Dependabot PRs 3843, 3790, 3830, plus main run "nuget in /."), well below the saturation threshold. Attempted 3835 (refused, merge conflict), 3756 (accepted, now 1deaccf2), 3765 (refused, merge conflict). Skipped: 3837 (pushed 04:39, under 3 hours), 3733 (updated 11-29, within 3 days, Level 3 do-not-merge), 3841 (already on main 6664e911), 3833 (base is this ledger branch, not main), 3840/3839/3836 (dirty and pushed within 3 hours), 3523/3528/3586/3749/3491 (conflicts on record) | updated 1
