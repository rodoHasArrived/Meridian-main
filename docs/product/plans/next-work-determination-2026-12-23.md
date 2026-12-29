# What To Work On Next — Meridian (2026-12-23)

**Snapshot:** Dated snapshot (latest at time of writing) - the roadmap registry (`docs/roadmap/README.md`) is authoritative for current status.

**Status:** prioritization input; not a governance decision and not a roadmap-status document
**Owner:** core-team
**Reviewed:** 2026-12-23
**Baseline:** `origin/main` at `fda4e38289aaf601587a54f03fcb0373d94cd6ca` (2026-12-23 18:43 UTC)
**Supersedes:** the ranking carried by the
[2026-11-01 determination](next-work-determination-2026-11-01.md), whose bar is **not** met —
`v0.1.0-rc.2` is not tagged, no `Production Certification` run has been dispatched on a candidate,
and the signing secrets have not been refused.
**Method:** parsed `roadmap-items.yml` and `production-readiness.yml` with `yaml.safe_load` at this
baseline and at the 2026-11-01 baseline `7ca57b629b` and diffed the status counts; paged four pages
of `actions/runs` filtered to `Meridian CI` / `branch=main` / `event=push` and grouped 122 runs by
conclusion; opened the jobs list of a cancelled run to confirm zero jobs started; read the failing
job logs of `Meridian CI` runs 11660, 11652, 11579 and 11547 and identified each cause; read
`concurrency:` in `meridian-ci.yml` and `ci.yml`; queried `event=merge_group` run counts for
`Meridian CI`; read the `publish` job condition in `generated-repair-publish.yml` and confirmed the
`skipped` conclusion on a live main-push run; ran `validate-doc-hashes.py --summary` on a clean
checkout of this baseline and counted its errors by class; re-counted
`tempfile.TemporaryDirectory(` and `ignore_cleanup_errors` in `tests/scripts`; ran `npm audit` in
`src/Meridian.Ui/dashboard`; listed all `Production Certification` and `Release Readiness` runs and
pulled the latest readiness failure log; listed remote tags; counted commits and merge commits on
`main` since 2026-11-01; read `check-runs` for the two most recent green main heads; ran
`buildctl.py pr-overlap`.

> This document ranks work. It does not move a roadmap row, accept an item, or certify a release.
> The roadmap registry remains authoritative for status; `docs/product/implementation-todo-list.md`
> remains authoritative for the P0 release gate. Recheck CI results against the live head before
> acting.

## The one-line answer

Implementation throughput is not the constraint and has not been for months. **`done` has not moved
in twelve weeks and no row has been accepted in four, while 978 pull requests merged.** The release
gate requires every P0 on *one frozen release commit*; no commit is frozen, `main` advances 150–480
commits a day, and 58% of main heads are never verified at all. **The next work is to freeze a
candidate, gate what the freeze needs, and resolve the five decisions already waiting — not to write
more implementation.**

## The decisive measurement: the program ships and does not close

Both registries parsed at the 2026-11-01 baseline and at this one:

| Registry state | 2026-11-01 (`7ca57b629b`) | 2026-12-23 (`fda4e3828`) | Change |
| --- | --- | --- | --- |
| Total roadmap rows | 56 | **87** | +31 |
| `done` | 17 | **17** | **0** |
| `accepted` | 9 | 15 | +6 |
| `ready_for_acceptance` | 0 | **5** | +5 |
| `in_progress` | 9 | **38** | **+29** |
| `planned` | 21 | 12 | −9 |
| `health: yellow` | 1 | **8** | +7 |

Against that, the delivery side over the same seven weeks: **2,097 commits and 978 merge commits**
on `main`, 150–480 merges a day for most of December.

Two dates make the point sharper than the table:

- **The last row to reach `done` was `W1-DATA-001` on 2026-09-28** — roughly twelve weeks ago.
- **The last acceptance was `W11-PACK-002` on 2026-11-26** — four weeks ago. December has produced
  **zero** acceptances against roughly 700 December commits.

Retained evidence tracks the same way: `docs/testing/evidence/` holds **17 packets in total**, of
which **three** postdate 2026-11-01 (`runtime-tax-lot-2026-12-10`,
`external-engine-interop-2026-12-11`, `external-engine-interop-2026-12-13`).

The 2026-11-01 determination closed by saying the series should be replaced by "a product-evidence
record, not another ranking … That is a thing to produce, not to prioritize." **It was not
produced.** Seven weeks and a thousand merges later, `in_progress` has quadrupled, five rows have
backed up in `ready_for_acceptance`, the yellow count has gone from one to eight, and `done` is
exactly where it was. That is why another determination is warranted, and why its content is not
another ranking of implementation.

### Four of the eight yellow rows were registered *after* their implementation merged

`W12-EXTGL-001`, `W10-ALM-001`, `W10-CFSCEN-001` and `W10-ARRANGE-001` each carry a status note of
the same shape — "Registered 2026-11-25/2026-12-08 after PR 3703/4020/4017/4028 merged without a
roadmap anchor." `W12-EXTGL-001` is the first write path from Meridian into a third-party ledger
(QuickBooks Online) and it landed unanchored. The in-flight roadmap-sync PR #4649 records **34
merged PRs** needing anchors under 12 items since the last sync at #4411.

The practice of back-filling anchors is working and should continue. The pattern it is cleaning up
after is the finding: at this cadence, implementation reaches `main` ahead of the registry, and the
registry's own note for each row then says "implementation presence confers no acceptance."

## Five rows are waiting on a decision, not on work

| Row | Title | State since |
| --- | --- | --- |
| `W12-ICACCRUAL-001` | Governed intercompany loan-interest accrual from structured terms | 2026-11-19 |
| `W12-ICFLOAT-001` | Floating-rate intercompany loan interest from reviewed fixings | 2026-11-19 |
| `W12-ICFEE-001` | Governed fixed intercompany management fees from declared terms | 2026-11-19 |
| `W12-ICCOMPOUND-001` | Periodic compounding of governed intercompany interest on posted accruals | 2026-11-19 |
| `W12-ICSCHEDULE-001` | Opt-in, reviewed intercompany accrual schedules | 2026-11-17 |

All five are `status: ready_for_acceptance`, `health: green`, `evidence_posture: complete`, with a
retained acceptance pack at `docs/roadmap/snapshots/2026-11-19-w12-ic-acceptance-pack.md` and
development verification recorded across the hosted .NET, browser, workflow and PostgreSQL lanes
plus a Windows WPF run. Each status note ends the same way: "Synthetic evidence only; acceptance is
the owner's decision."

Their sibling `W12-ICCONFIRM-001` was accepted on 2026-11-25. The other five have sat for five
weeks. **This is the cheapest available movement in the entire program and it requires no
engineering** — it requires the single principal to read the pack and accept or refuse. Under
`docs/ai/solo-developer-workflow.md` that decision is explicitly his to make on synthetic fixtures;
it does not need live accounts or a review team.

## `main` is unverified most of the time, and that blocks the freeze

This is the engineering finding, and it is the reason the freeze below is not simply a matter of
picking a SHA.

`Meridian CI` push runs on `main`, 2026-12-21 through 2026-12-23 (122 runs):

| Conclusion | Runs | Share |
| --- | --- | --- |
| `cancelled` | **71** | 58% |
| `success` | 33 | 27% |
| `failure` | **17** | 14% |
| in flight | 1 | — |

**The cancelled runs never started a single job.** Opening one (`51410055859`, run 11704,
`b3905ba4d`) returns an empty job list, with `created_at` equal to `run_started_at`. GitHub retains
only one *pending* run per concurrency group, so during a merge burst each new push displaces the
previously queued run before it can begin.

That directly contradicts the design note those workflows carry. `.github/workflows/meridian-ci.yml`
lines 24–27 read:

```text
# A newer pull request or merge-queue run supersedes the older one. Pushes to main do not:
# every merge's run finishes, so main is always verified, and GitHub keeps only the newest
# pending run per group, so a burst of merges cannot queue unboundedly.
```

`cancel-in-progress` is indeed `false` for pushes, so the first clause holds for a run that has
*started*. The conclusion — "so main is always verified" — does not hold at this cadence, because
the displacement happens while pending. `ci.yml` lines 25–31 carry the same reasoning and the same
gap. **Roughly three of every five main heads this week carry no `Meridian CI` evidence of any
kind.**

### And when main *is* measured, it is red one time in seven

Seven of the eight most recent `Meridian CI` main-push failures fail in `verify-dotnet`. Three
sampled causes, all distinct:

| Head | Cause |
| --- | --- |
| `37901a1f8` (run 11547) | **`main` did not compile.** `error CS0136` at `src/Meridian.Application/SecurityMaster/PostgresSecurityMasterConflictService.cs(597,13)` — a local name clashing with an enclosing scope. Repaired by `b84e0d9bf`, whose subject is literally "Fix the name clash that stops main compiling" |
| `861a15d23` (run 11660) | `no-new-god-file` ratchet: `src/Meridian.Ui.Shared/Services/WorkstationServiceCollectionExtensions.cs` at **2001 lines against a 2000-line threshold**. Now 1,982 on this baseline |
| `fc5571f01` (run 11579) | Test failure: `Meridian.Tests.Risk.MarginStressRunStoreConcurrencyTests.SaveAsync_ConcurrentWritersWithTheSameRunIdentity_PublishesExactlyOneCompleteArtifact` |

The compile break is the one that matters structurally. Neither contributing PR was red on its own
head; the combination did not build. That is a semantic merge conflict, and it is exactly what a
merge queue exists to catch.

### The merge queue is already wired into every gating workflow and has never run once

`merge_group` is a declared trigger in `meridian-ci.yml:16`, `ci.yml:12` and `codeql.yml:7`, and
`ci.yml` even has `merge_group`-specific timeout and step conditions. Querying `Meridian CI` for
`event=merge_group` returns `total_count: 0`. **No merge-queue run has ever executed.** All 978
merges since 2026-11-01 are direct `Merge pull request #…` commits.

The mechanism that fixes the compile break, the 58% unverified share and the inability to name a
trustworthy candidate is already built, already covered by the gating workflows' triggers, and
switched off. Enabling it is a branch-protection change by the repository administrator, which
`docs/engineering/ci-cd-optimization.md` already reserves to human review — so this is a
recommendation to make that decision, not to make the change.

## Reviewed source-hash drift grew eighteenfold and is still ungated — and it blocks PRD-017

The 2026-11-01 determination ranked "Run the reviewed source-hash validator in CI" at P1, on the
strength of **two** drifted modules (`SRC-APP`, `SRC-WPF`). Re-measured on a clean checkout of this
baseline, with `git status` empty:

```text
python3 build/scripts/docs/validate-doc-hashes.py --summary   →  exit 1
documentation hash validation: 66 error(s), 0 warning(s)
```

| Error class | Count |
| --- | --- |
| `source hash drift` (module fingerprint vs. computed) | **36** |
| `README hash drift` | **27** |
| `generated manifest is missing` | 2 |

The two missing manifests are `docs/roadmap/generated/MANIFEST.json` and
`docs/source/generated/MANIFEST.json`, both gitignored at `.gitignore:304-305` and built in CI —
expected locally and not a defect. The other **63 are real drift** against the 46 reviewed
fingerprint files committed under `docs/source/generated/source-hashes/`.

**Two modules became thirty-six.** The mechanism is visible in the git dates: those fingerprints
were last refreshed in bulk on **2026-12-21**, two days before this baseline. Roughly 700 commits
later, 36 of 46 modules are drifted again. A hand-run refresh has a half-life of about two days at
this merge rate.

And the automation that was credited with covering this does not touch `main`. The `publish` job in
`generated-repair-publish.yml` is gated:

```yaml
if: github.event_name == 'workflow_run' && github.event.workflow_run.conclusion != 'skipped'
```

On a push to `main` that condition is false, so the job reports `skipped` and the **run still
concludes `success`** — verified on live run `51410073081`. 78 of the last 100 main-push
`Generated Repair Publisher` runs "succeeded" while doing nothing but refreshing open PR branches.
It is a PR-side repair mechanism; **nothing repairs `main`.** No workflow invokes
`validate-doc-hashes.py` at all: `grep` finds it only in `make/ai.mk`, `make/docs.mk` and four
`build/scripts/` consumers, and `scripts/ci.sh` calls no `make` target.

**Why this is a release blocker and not hygiene.** `PRD-017`'s remaining gate is "Keep local
validators and hosted same-commit documentation evidence green on the final candidate."
`validate-doc-hashes.py` is a local validator and it exits 1 on this baseline. **No current `main`
head can satisfy PRD-017**, independently of the signing secrets and independently of any product
work.

## The frozen-commit arithmetic, which is the actual unlock

`docs/product/implementation-todo-list.md` reports **"Release commit: not frozen"** and **"Open P0
release requirements: 21 of 21"**, and states the rule plainly: "Every P0 row must be complete on
the same release commit … Historical green runs do not certify later changes."

Those 21 P0s break down as:

| Implementation state | Count | What they need |
| --- | --- | --- |
| `implementation_complete` | 11 | Evidence on a frozen commit |
| `evidence_gated` | 6 | Evidence on a frozen commit |
| `in_progress` | 1 | `PRD-002` — code |
| `open` | 3 | `PRD-018`, `PRD-019`, `PRD-020` — code |

Read the six `evidence_gated` gates and the phrase repeats: "same-commit signed installed …
receipts" (`PRD-000`), "Repeat the proven installed-artifact smoke on the frozen release commit"
(`PRD-013`), "Retain release-commit recovery … evidence" (`PRD-015`), "Repeat the full zero-skip
service-backed certification on the frozen release commit" (`PRD-016`), "green on the final
candidate" (`PRD-017`).

**Only `PRD-014` among them depends on the signing secrets.** `PRD-000`, `PRD-013`, `PRD-015`,
`PRD-016` and `PRD-017` need a commit chosen and held still long enough to run the sweep on it. Six
consecutive determinations have reported "nothing moves until the secrets." For five of these six
rows that is not true, and has not been.

The lane itself is healthy. `Production Certification` has been **green on its last four weekly
scheduled runs** — `b45a4eccc` (11-29), `9bf98fce1` (12-06), `518d72c66` (12-13), `e0efe92da`
(12-20) — after failures on 11-15 and 11-22. It is not failing. It has simply never been dispatched
on a candidate, which is precisely the action the 2026-11-01 determination asked for and which was
not taken.

### A concrete candidate, and what it would still need

`059357fae` (PR #4640, 2026-12-23 17:42 UTC) is the most recent fully verified head. Its check runs:

| Check | Conclusion |
| --- | --- |
| `quality-gate` | success |
| `verify-dotnet` / `verify-browser` / `verify-docs-workflows` | success |
| `integration-gate` | success |
| `Secret Scan` | success |

Three gaps a freeze on it would still have to close, all of them actions rather than code:

1. **CodeQL is not per-push on `main`.** `Analyze csharp` and `Analyze javascript-typescript` are
   required contexts but run only on the daily schedule (latest `ccfd4e424`, 09:36 UTC, green). They
   must be dispatched on the candidate.
2. **`Production Certification` must be dispatched** on the candidate ref; its push trigger was
   removed by `ea51dd620` and it is weekly plus on demand.
3. **The source-hash manifest is drifted at that head**, so `PRD-017` fails. The freeze commit must
   carry a `validate-doc-hashes.py --write` refresh.

## Carried forward, closed, and corrected since 2026-11-01

Reported honestly in both directions.

**Closed:**

| Item | 2026-11-01 | 2026-12-23 |
| --- | --- | --- |
| `verify-workflows` temp-directory race (P1) | 380 call sites, **0** using `ignore_cleanup_errors` | 540 call sites across 173 files, **542** uses of `ignore_cleanup_errors`. **Closed** |
| Dashboard npm advisories (P2) | 11 moderate, 0 high | **1 moderate, 0 high**. **Closed** |
| PR queue health | 14 open, conflict tax gone | 23 open, 20 opened today, no aged backlog. **Holds** |
| `Production Certification` reliability | last push run 2026-10-31, failing | **four consecutive green weekly runs**. **Holds** |

**Still open, unchanged or worse:**

| Item | Status |
| --- | --- |
| Run the reviewed source-hash validator in CI (P1) | **Not actioned.** Drift grew from 2 modules to 36 |
| Promote the regenerate-on-merge follow-up (P1) | **Not actioned**, and now better understood: the publisher is PR-side only and skips every main push |
| Re-review `W10-RECON-001` from the merged head (P1) | Partly done — `last_reviewed` moved 2026-09-26 → 2026-11-10, but it is still `yellow` and still the queue's rank 2 |
| Signing secrets (`PRD-014`, P0) | **Unchanged for the eighth consecutive determination** |

### `PRD-014`, restated once more with the current receipts

Still exactly one tag in the repository: `v0.1.0-rc.1` at `c51c5d8d`, the head the readiness tracker
records as permanently uncertifiable. `Release Readiness` now has **eleven runs, every one a
failure** — up from two — and the latest (`50760560759`, 2026-12-21) fails for the same single
reason it always has:

```text
SIGNING_PFX:
SIGNING_PASSWORD:
##[error]Release signing prerequisite failed (signing-secrets-unavailable);
         inspect the protected desktop-release-signing environment.
```

`observe-release-runner-capabilities` succeeds; only `check-protected-signing-readiness` and its
dependent report fail. The lane is a working receipt of the secrets' absence, and it has now
produced that receipt weekly since 2026-10-26. No engineering moves this item, and this document has
nothing to add to the argument beyond the count.

### Stale reviews on the rows the work queue names first

The user-requested queue in `program-state.yml` is `W10-LOT-002` → `W10-MARK-001` → `W10-SEAM-001`
before `W10-RECON-001`. Their review dates:

| Row | Registry rank | `last_reviewed` | Age |
| --- | --- | --- | --- |
| `W10-MARK-001` | 1 | **2026-09-23** | **13 weeks** |
| `W10-RECON-001` | 2 (`yellow`) | 2026-11-10 | 6 weeks |
| `W10-SEAM-001` | 7 | 2026-10-28 | 8 weeks |
| `W10-LOT-002` | 12 | 2026-12-11 | 2 weeks |

`W10-MARK-001` is rank 1 in the registry and its health was last assessed three months and roughly
2,500 commits ago. Every one of these four rows carries a status note of the same shape —
implementation landed, "retained acceptance gates remain open." That uniformity is the signal: the
constraint on all four is acceptance evidence, not source.

## Summary

| Priority | Work | Why now |
| --- | --- | --- |
| **P0** | **Freeze a release candidate commit and run the full evidence sweep on it** — dispatch `Production Certification`, `Analyze csharp` and `Analyze javascript-typescript` on that exact ref and retain the receipts | The tracker says "Release commit: **not frozen**" and "every P0 row must be complete on the same release commit." Five of the six `evidence_gated` P0s (`PRD-000`, `013`, `015`, `016`, `017`) need only that; **none of the five depends on the signing secrets.** The certification lane is green on its last four weekly runs — it has never been dispatched on a candidate. `059357fae` is the most recent fully green head |
| **P0** | **Refresh the reviewed source-hash manifest and put `validate-doc-hashes.py` on the main path** | `validate-doc-hashes.py --summary` exits 1 on a clean checkout of this baseline: 36 modules and 27 READMEs drifted, up from 2 modules on 2026-11-01. **This alone fails `PRD-017` on every current `main` head.** No workflow invokes the validator; `Generated Repair Publisher` skips its repair job on every main push while reporting `success` |
| **P0** | **Decide on the merge queue** — it is declared in `meridian-ci.yml:16`, `ci.yml:12` and `codeql.yml:7` and has **zero runs ever** | 58% of main heads this week have no `Meridian CI` evidence (71 of 122 runs cancelled before starting a job); 14% are measured red; `main` stopped compiling on `37901a1f8` from a semantic merge conflict neither PR carried alone. A candidate cannot be chosen from a branch that is unverified three times in five. Branch protection is administrator-owned and human-reviewed — this is a decision to take, not a change to make |
| **P0** | **Provision `MDC_SIGNING_CERT_PFX_BASE64` and `MDC_SIGNING_CERT_PASSWORD`, or formally refuse them** | `PRD-014`, eighth consecutive determination. `Release Readiness` now has 11 runs, all failures, all `signing-secrets-unavailable`; one tag in the repository and it is uncertifiable. No engineering moves this |
| **P1** | **Accept or refuse the five `ready_for_acceptance` W12-IC rows** | `W12-ICACCRUAL-001`, `ICFLOAT-001`, `ICFEE-001`, `ICCOMPOUND-001`, `ICSCHEDULE-001` — all green, all `evidence_posture: complete`, acceptance pack retained, waiting five weeks. Sibling `W12-ICCONFIRM-001` was accepted 2026-11-25. **Zero engineering cost**; the solo-developer workflow puts this decision with the single principal |
| **P1** | **The four P0s that genuinely need code: `PRD-002`, `PRD-018`, `PRD-019`, `PRD-020`** | The only P0 rows not waiting on a frozen commit or a secret. `PRD-002` (credential ownership across browser/WPF/setup/default-runtime plus migration and rollback proof) is the one in-progress P0 |
| **P1** | **Re-review `W10-MARK-001` and set its health from the current head** | Registry rank 1, `last_reviewed: 2026-09-23` — thirteen weeks and roughly 2,500 commits stale. `W10-SEAM-001` (8 weeks) and the still-`yellow` `W10-RECON-001` follow |
| **P2** | **Keep the roadmap-sync cadence and close the anchor gap at the source** | Four of the eight yellow rows were registered *after* their PRs merged unanchored, including `W12-EXTGL-001` — the first write path into a third-party ledger. #4649 is anchoring 34 more merged PRs under 12 items |
| **P2** | **Stabilize `MarginStressRunStoreConcurrencyTests` and decompose the near-cap god files** | One of three sampled `verify-dotnet` failures. The ratchet output on run 11660 reported 9 of 46 tracked files within 25 lines of cap and `src/Meridian.Ui/dashboard/src/screens/data-screen.tsx` at **2184/2184 — 0 lines spare**, where one added line reddens a required context; the tracked-file count has since been re-baselined to 39, so re-read the current output before acting |
| **Closed since 2026-11-01** | `ignore_cleanup_errors` (0 → 542 uses); npm advisories (11 moderate → 1); `Production Certification` green four weeks running; PR queue healthy at 23 open with no aged backlog | Recorded so the next pass does not re-rank them |

## The bar for the next determination

**The next determination is due when a frozen candidate commit exists carrying a dispatched
`Production Certification` receipt and a green `validate-doc-hashes.py`, or when the signing secrets
are formally refused.**

That is the 2026-11-01 bar with two corrections: it drops the `rc.2` *tag* as the trigger, because
tagging is downstream of the freeze and six passes have shown the tag is not what is missing; and it
adds the hash validator, because `PRD-017` cannot pass without it and no current head satisfies it.

**A second, independent bar, because the release bar has now failed eight times and the release is
not the only thing that has stopped moving:** the next determination is also due if **`done` or
`accepted` has not increased by 2026-01-15.** `done` has been 17 since 2026-09-28 and nothing was
accepted in December. If seven more weeks and another thousand merges leave both counts untouched
again, the constraint is not in any backlog this series can rank, and the finding to record will be
that the program's acceptance step — not its implementation step — is where the work is.
