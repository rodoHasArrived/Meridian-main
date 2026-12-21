# Publication overlap refresh

**Latest follow-up:** 2026-12-20 21:06:27 America/Phoenix. Main is now `7570ddb87d4b286593cb4a8fc9286053e81e7339`; see [final publication refresh](#final-publication-refresh). The original 20:40 review below is retained as a dated snapshot.

**Reviewed:** 2026-12-20 20:40:33 America/Phoenix (2026-12-21 03:40:33 UTC).
**Mode:** read-only independent support for the root publication gate.
**Evidence:** [github-publication-snapshot.json](github-publication-snapshot.json).
**Local baseline remains:** `ead94e5918cab13d6f59a82480c7d6f9a6380a7e` on `codex/open-source-financial-verification`.

## Findings

Live GitHub main is **`814e5b34700d98d46848c6b93c7eb8b67596b645`**, three commits ahead of the unchanged local baseline. The advance is the two branch commits and merge of **#4480**, with **25 changed files**. The live-main delta contains **no exact file overlap** with the prospective publication set and no changes in `src/Meridian.Optimization/` or `src/Meridian.QuantScript/`. [Commit comparison](https://github.com/rodoHasArrived/Meridian-main/compare/ead94e5918cab13d6f59a82480c7d6f9a6380a7e...814e5b34700d98d46848c6b93c7eb8b67596b645)

There are **15 open PRs**. Actual changed-file lists were retrieved for every one. **No open PR changes either selected source directory, the corresponding Optimization/QuantScript test or optimization-probe directories, or the compared central build/package files.** There is **one exact open-PR file collision**: **#4396** changes `docs/source/data/source-modules.yml`, which this batch also edits. Four other PRs only share the broader documentation area.

The source-catalog collision is limited to different inspected module entries: #4396 adds retention-roadmap references to Contracts, Strategies, Backtesting, UI Services and WPF; this batch updates QuantScript and Optimization descriptions, reviewed dates and test commands. No overlapping edited module entry appears in the reviewed patches. **No merge was attempted**, and this observation does not waive the root's overlap gate or independent review.

#4396 itself reports `mergeable=false` and `mergeable_state=dirty` at head `ce34b68524c13393a318387f622ebe0609e6d4af`. That is its pre-publication relationship to current main; it is not attributed to this unpublished branch. Its head has **zero check runs and zero legacy status contexts returned**, which is unverified rather than passed. [Exact PR metadata](https://api.github.com/repos/rodoHasArrived/Meridian-main/pulls/4396) · [Reviewed changed files/patch](https://api.github.com/repos/rodoHasArrived/Meridian-main/pulls/4396/files?per_page=100)

## Comparison scope and freshness

The prospective publication set contains **47 paths**: 45 observed tracked/untracked paths relative to the unchanged baseline, plus these two new overlap outputs. Exact matches are case-sensitive repository-relative paths.

The compared primary directories are Optimization and QuantScript. Related implementation scope includes their two test projects and the optimization probe. Central files include Directory.Packages.props, Directory.Build.props/targets, global.json, solution files and NuGet configuration. Documentation-area comparison covers docs/engineering, docs/examples and docs/source. Sharing one of those broad documentation directories is not an exact-file conflict.

GitHub retrieval ran from 03:36:25 to 03:40:33 UTC. The open list was refreshed after file retrieval; all 15 head SHAs and memberships were unchanged. Main's ref was independently re-read and remained the SHA above. Check-run responses contained their complete reported counts without pagination truncation. Results are a time-stamped snapshot; new commits/checks or locally generated files after capture require the root's final gate.

No git fetch, ref update, rebase, merge, push, GitHub mutation or financial operation was performed.

## Open PRs: file overlap and observed checks

Titles are retained in the JSON for identification. The overlap classifications below are based on returned filenames, not titles.

| PR | State | Head SHA | Changed files | Overlap with this batch | Observed check state |
|---|---|---|---:|---|---|
| [#4428](https://github.com/rodoHasArrived/Meridian-main/pull/4428) | Open | `8471cd9e1305` | 23 | None in compared scope | 11 in progress/queued |
| [#4482](https://github.com/rodoHasArrived/Meridian-main/pull/4482) | Open | `d492d7efad37` | 33 | None in compared scope | 4 in progress/queued |
| [#4443](https://github.com/rodoHasArrived/Meridian-main/pull/4443) | Open | `861589940d56` | 35 | Documentation area only (1 paths) | Failed/non-success: `schema-control` |
| [#4383](https://github.com/rodoHasArrived/Meridian-main/pull/4383) | Open | `283b58b4f439` | 7 | None in compared scope | Failed/non-success: `quality-gate`, `verify-docs-workflows` |
| [#4408](https://github.com/rodoHasArrived/Meridian-main/pull/4408) | Open | `88a93d56ebb7` | 14 | None in compared scope | Failed/non-success: `quality-gate`, `verify-docs-workflows` |
| [#4479](https://github.com/rodoHasArrived/Meridian-main/pull/4479) | Open draft | `af1d2614eb55` | 18 | None in compared scope | Failed/non-success: `quality-gate`, `verify-docs-workflows` |
| [#4448](https://github.com/rodoHasArrived/Meridian-main/pull/4448) | Open | `fd8c6f297f1c` | 20 | Documentation area only (2 paths) | Failed/non-success: `quality-gate`, `verify-docs-workflows` |
| [#4470](https://github.com/rodoHasArrived/Meridian-main/pull/4470) | Open | `339331f65748` | 35 | None in compared scope | No check runs returned; unverified |
| [#4469](https://github.com/rodoHasArrived/Meridian-main/pull/4469) | Open | `ea2479b1679f` | 14 | Documentation area only (1 paths) | Failed/non-success: `verify-desktop (build/test WPF)` |
| [#4466](https://github.com/rodoHasArrived/Meridian-main/pull/4466) | Open | `0890c29403fd` | 61 | Documentation area only (1 paths) | Failed/non-success: `verify-desktop (build/test WPF)` |
| [#4427](https://github.com/rodoHasArrived/Meridian-main/pull/4427) | Open | `0bce97835d3b` | 30 | None in compared scope | Failed/non-success: `quality-gate`, `verify-docs-workflows` |
| [#4396](https://github.com/rodoHasArrived/Meridian-main/pull/4396) | Open | `ce34b68524c1` | 86 | Exact catalog file: `docs/source/data/source-modules.yml` | No check runs returned; unverified |
| [#4410](https://github.com/rodoHasArrived/Meridian-main/pull/4410) | Open | `647c0a5b8554` | 25 | None in compared scope | No check runs returned; unverified |
| [#4377](https://github.com/rodoHasArrived/Meridian-main/pull/4377) | Open | `3e5521fdbc6d` | 21 | None in compared scope | No check runs returned; unverified |
| [#4382](https://github.com/rodoHasArrived/Meridian-main/pull/4382) | Open | `7f2a21696a59` | 61 | None in compared scope | Failed/non-success: `quality-gate`, `verify-docs-workflows`, `verify-dotnet` |

Documentation-area-only paths:

- **#4443:** `docs/engineering/plans/wpf-web-ui-alignment-plan.md`.
- **#4448:** `docs/engineering/blueprints/README.md`, `docs/engineering/plans/design-system-adoption-wave-2.md`.
- **#4469:** `docs/engineering/strategy-builder-research-evidence.md`.
- **#4466:** `docs/engineering/strategy-builder-research-evidence.md`.

#4396 also changes generated source hashes and source-roadmap traceability under docs/source/generated. Those were not exact matches in the captured working tree. Regeneration may expand this branch's touched-file set, so the final root gate must compare the final generated outputs as well.

## Outstanding checks and publication limits

**Live main:** `verify-desktop (build/test WPF)`, `integration-gate`, `verify-dotnet` are still in progress. No completed failure was returned for this main SHA at capture. Completed success/skipped counts are retained separately in the JSON; skipped work is not represented as executed validation.

Open-PR checks still running:

- **#4428:** `Analyze javascript-typescript`, `verify-browser`, `verify-docs-workflows`, `integration-gate`, `verify-desktop (build/test WPF)`, `Analyze csharp`, `verify-dotnet`, `Pilot Acceptance Harness`, `Seeded Demo Smoke`, `Validate Web Workstation Screenshots (pull request)`, `pipeline-budget`.
- **#4482:** `verify-browser`, `integration-gate`, `verify-dotnet`, `verify-docs-workflows`.

The table retains completed failures by exact check name. The JSON includes every incomplete or completed non-success check ID and URL. PRs #4470, #4396, #4410 and #4377 had no returned check runs. All inspected legacy combined-status endpoints had zero contexts; their aggregate `pending` value is not evidence of a named pending job.

This review did not establish which checks are required by the effective branch-protection/ruleset policy, inspect every failure log, resolve reviewer decisions or certify other PRs for merge. Check status is evidence about the specified head only. This branch's own compilation, financial regression, package, documentation and platform validation remain in [validation.md](validation.md).

The root still needs to:

1. Run its established `buildctl pr-overlap` gate against final paths and live heads.
2. Review the shared source-catalog file, preserve both sets of module metadata if #4396 lands, and recheck generated source documents.
3. Refresh main/PR status if publication is delayed. Any decision to update the baseline belongs to the root; this review left it unchanged.
4. Retain independent human review and draft status. No passing-check or merge-approval inference follows from low file overlap.

## Recently merged implementations

The latest **50 closed PRs** sorted by update were scanned; all were merged at capture. Their update window runs from 2026-12-16T14:45:07Z to 2026-12-21T03:13:43Z. Actual filenames were retrieved for all 50, then filtered against exact publication paths, selected source/central scope and related acquisition domains. This is a bounded recent-history scan, not an exhaustive history claim.

Only **#4480** is newly incorporated into main after the recorded baseline. The baseline itself is the merge commit for #4481. The seven other relevant rows below are confirmed ancestors of the baseline using commit comparisons, so their functionality must not be counted as new work in this branch.

| Merged PR | Relationship to baseline | Merge SHA | Source-grounded relevance |
|---|---|---|---|
| [#4480](https://github.com/rodoHasArrived/Meridian-main/pull/4480) | New after baseline | `814e5b34700d` | Validated Polygon round-lot backfill and explicit quoted-round-lot DTO field; 25 changed files. No file/source-directory overlap with this batch. [Source/files](https://github.com/rodoHasArrived/Meridian-main/blob/814e5b34700d98d46848c6b93c7eb8b67596b645/src/Meridian.Infrastructure/Adapters/Polygon/TradingParametersBackfillService.cs) |
| [#4477](https://github.com/rodoHasArrived/Meridian-main/pull/4477) | Already included in baseline | `f83cbcb26414` | QuantScript TradesAsync applies amendments to a restated UTC day; ScriptTrade.Size becomes decimal with optional ExactSize. Shares QuantScript source area and its README, already incorporated. [Source/files](https://github.com/rodoHasArrived/Meridian-main/blob/f83cbcb26414000774c0a6b439d761113820998a/src/Meridian.QuantScript/Api/QuantDataContext.cs) |
| [#4451](https://github.com/rodoHasArrived/Meridian-main/pull/4451) | Already included in baseline | `c272bbcc97c4` | Changed MmfSearchRules, in-memory/PostgreSQL fund services and engineering index. Filenames reviewed; this lane did not certify their full financial behavior. [Source/files](https://api.github.com/repos/rodoHasArrived/Meridian-main/pulls/4451/files?per_page=100) |
| [#4472](https://github.com/rodoHasArrived/Meridian-main/pull/4472) | Already included in baseline | `3224c055d698` | Contractual engine applies reference floor/cap before effective spread; spread-step dates enter the accrual timeline. [Source/files](https://github.com/rodoHasArrived/Meridian-main/blob/3224c055d69850f341093d62136b925b2f9a888f/src/Meridian.Contracts/CashFlows/ContractualCashFlowEngine.Walk.cs) |
| [#4415](https://github.com/rodoHasArrived/Meridian-main/pull/4415) | Already included in baseline | `60852e333cdf` | Adds explicit hypothetical holder-put scenario projection and non-option-value/no-authority flags. [Source/files](https://github.com/rodoHasArrived/Meridian-main/blob/60852e333cdf8f3adf59f2fc1c8b32cd0a53664a/src/Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementPutScenarios.cs) |
| [#4445](https://github.com/rodoHasArrived/Meridian-main/pull/4445) | Already included in baseline | `cf14e5e2843c` | Adds Ledger USD and exchange-calendar differential scripts, including independent expected balances and an altered balanced-correction fixture. [Source/files](https://github.com/rodoHasArrived/Meridian-main/blob/cf14e5e2843cc2da93cb60ebdf3398435cb8d746/build/scripts/verification/ledger-differential.py) |
| [#4378](https://github.com/rodoHasArrived/Meridian-main/pull/4378) | Already included in baseline | `e0505ecd4015` | Changed cash-forecast projection/service/impact source. Path-level review only here. [Source/files](https://api.github.com/repos/rodoHasArrived/Meridian-main/pulls/4378/files?per_page=100) |
| [#4436](https://github.com/rodoHasArrived/Meridian-main/pull/4436) | Already included in baseline | `6c27622c67f1` | Changed documentation entrypoints, including docs/engineering/README.md; no financial implementation claim. [Source/files](https://api.github.com/repos/rodoHasArrived/Meridian-main/pulls/4436/files?per_page=100) |

For #4480, the inspected backfill patch validates the resolved active instrument, provider ticker, currency, listing/FIGI evidence and positive round-lot value; it fills a missing `roundLotSize` through amendment and readback verification while leaving conflicting observations explicit. The DTO documents shares per quoted round lot separately from execution quantity increments. These are source observations, not a claim that this overlap lane ran its tests. They do not introduce a dependency from the selected expected-shortfall calculation onto Security Master.

The #4477 QuantScript changes are already in the baseline used by the new helper. They affect trade-data interpretation and decimal quantity retention, while this batch adds a separate allocation helper under Compilation/QuantScriptGlobals.cs. Their historical README overlap is already incorporated, not an open-PR conflict.

## Evidence validation

The JSON retains all 15 open PR file lists, exact head/base identities, check outcomes, the 25-file main delta, the shared-file patch assessment, all 50 scanned closed-PR identities/counts and source-reviewed relevant merges. Ancestor comparisons distinguish already-baseline work from the new main advance. Empty/missing checks remain explicit.

This document is independent review support. It does not replace the repository overlap command, merge-conflict resolution, implementation validation or human approval.

## Final publication refresh

The [final snapshot](github-final-publication-snapshot.json) retains current heads, file lists, main comparison, check outcomes and source references.

At 21:06:27 America/Phoenix on December 20, live main was
`7570ddb87d4b286593cb4a8fc9286053e81e7339`. [PR #4482](https://github.com/rodoHasArrived/Meridian-main/pull/4482)
had merged at 03:45:22 UTC on December 21 (20:45:22 Phoenix on December 20), adding three commits and
33 changed files after `814e5b34700d98d46848c6b93c7eb8b67596b645`. Its source changes concern recorded/valid-time
trading-parameter queries and tick-size replay. The [comparison](https://github.com/rodoHasArrived/Meridian-main/compare/814e5b34700d98d46848c6b93c7eb8b67596b645...7570ddb87d4b286593cb4a8fc9286053e81e7339)
has no exact intersection with the captured 60-path implementation set, and no selected Optimization
or QuantScript source-directory overlap. Root incorporated this main update into the implementation
branch at `d233966ed1f247909c7a21f07fd1fee9d1c372d9` without source conflicts.

There are now 14 open PRs: #4482 is the only removal, no PR was newly opened, and the remaining head
SHAs are unchanged from the original snapshot. Their actual file lists were refreshed. The sole
exact open-PR collision remains #4396 in `docs/source/data/source-modules.yml`, on the different module
entries described above. #4428 now has 21 completed checks with no failing or incomplete check returned;
current main still has `verify-dotnet` in progress at capture. These observations do not establish
the protected branch's required-check subset or substitute for checks on this implementation branch.

The final overlap command uses the refreshed 14-PR file-list input. The assessment's initial source
baseline and the earlier snapshot remain historical evidence; their previously open #4482 entry
must not be interpreted as still open.
