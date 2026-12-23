# Roadmap sync ledger

Task: weekly roadmap-sync. Reads `ledger/roadmap-truth.md` as the work list (missing as of 2026-12-23, so focused self-check performed).

## Applied corrections

| roadmap-truth ID | File | Item | Field | Old value | New value | PR | PR state |
|---|---|---|---|---|---|---|---|
| self-check | docs/roadmap/data/roadmap-items.yml | W9-SAFETY-007 | pr_references | [1, 2, 3, 4, 2945] | [2993] | https://github.com/rodoHasArrived/Meridian-main/pull/4294 | merged 2026-12-14 |
| self-check | docs/roadmap/data/roadmap-items.yml | W9-REPORT-005 | pr_references | [2525] | [2595] | https://github.com/rodoHasArrived/Meridian-main/pull/4294 | merged 2026-12-14 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-STRESS-001 | pr_references | [] | [4151] | https://github.com/rodoHasArrived/Meridian-main/pull/4294 | merged 2026-12-14 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-STRESS-001 | status_note | "Draft implementation; independent human review and hosted checks remain required" | "Implementation merged in PR 4151; independent human review remains required" | https://github.com/rodoHasArrived/Meridian-main/pull/4294 | merged 2026-12-14 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-ALM-001 | pr_references | [4020] | [4020, 4190] | https://github.com/rodoHasArrived/Meridian-main/pull/4294 | merged 2026-12-14 |
| self-check | docs/roadmap/data/roadmap-items.yml | W12-BOOK-001 | pr_references | [4005, 4016, 4087] | [4005, 4016, 4087, 4203, 4224, 4241] | https://github.com/rodoHasArrived/Meridian-main/pull/4294 | merged 2026-12-14 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-STRESS-001, W10-ALM-001, W12-BOOK-001 | last_reviewed | 2026-12-10 / 12-08 / 12-11 | 2026-12-14 | https://github.com/rodoHasArrived/Meridian-main/pull/4294 | merged 2026-12-14 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-ARRANGE-001 | pr_references; evidence; last_reviewed | [4028]; 3 entries+doc; 2026-12-08 | [4028, 4275]; +FinancialArrangementScenarioTests.cs; 2026-12-14 | https://github.com/rodoHasArrived/Meridian-main/pull/4306 | merged 2026-12-14 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-TAX-001 | pr_references; evidence; last_reviewed | [3104]; 11 entries; 2026-10-28 | [3104, 4304]; +LotReliefOptimizerTests.cs; 2026-12-16 | https://github.com/rodoHasArrived/Meridian-main/pull/4411 | merged 2026-12-16 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-ARRANGE-001 | pr_references; evidence; last_reviewed | [4028, 4275]; 6 entries; 2026-12-14 | [4028, 4275, 4295]; +FinancialArrangementObligationTests.cs; 2026-12-16 | https://github.com/rodoHasArrived/Meridian-main/pull/4411 | merged 2026-12-16 |
| self-check | docs/roadmap/data/roadmap-items.yml | W1-DATA-PROVCFG-001 | pr_references | [..., 4057] | [..., 4057, 4344] | https://github.com/rodoHasArrived/Meridian-main/pull/4411 | merged 2026-12-16 |
| self-check | docs/roadmap/data/roadmap-items.yml | W1-DATA-OBS-001 | pr_references | [..., 4103] | [..., 4103, 4361] | https://github.com/rodoHasArrived/Meridian-main/pull/4411 | merged 2026-12-16 |
| self-check | docs/roadmap/data/roadmap-items.yml | W8-WPF-PARITY-001 | pr_references; evidence; last_reviewed | ends 4112; 2026-12-11 | +[4434]; evidence +LoanObligationAgendaPresentationTests.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-ALM-001 | pr_references; evidence; last_reviewed | ends 4190; 2026-12-14 | +[4384, 4388, 4459, 4543, 4545, 4563, 4593, 4600]; evidence +AssetLiabilityFundingStressTests.cs, AssetLiabilityAlternativeServiceTests.cs, LiabilityProfileCsvAndDuplicateTests.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-ARRANGE-001 | pr_references; evidence; last_reviewed | ends 4295; 2026-12-16 | +[4410, 4415, 4421, 4428, 4472, 4568, 4592, 4606, 4608]; evidence +FinancialArrangementPutAndRateShiftTests.cs, FinancialArrangementRevisionTests.cs, FinancialArrangementDelayedDrawTests.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W12-CAPITAL-001 | pr_references; evidence; last_reviewed | ends 3985; 2026-12-11 | +[4570, 4595]; evidence +FundUnitRegisterServiceTests.cs, PostgresFundUnitRegisterTests.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W1-DATA-PROVCFG-001 | pr_references; last_reviewed | ends 4344; 2026-12-15 | +[4368]; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W1-DATA-OBS-001 | pr_references; last_reviewed | ends 4361; 2026-12-15 | +[4518]; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W1-DATA-RETAIN-001 | pr_references; evidence; last_reviewed | ends 4049; 2026-12-11 | +[4396, 4474]; evidence +OrphanCleanupDispositionTests.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W10-VERIFY-001 | pr_references; evidence; last_reviewed | ends 4082; 2026-12-11 | +[4569]; evidence +QlNetFloatingBondScheduleCheckTests.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W12-INTEROP-001 | pr_references; evidence; last_reviewed | ends 4042; 2026-12-11 | +[4349, 4578]; evidence +ExchangeWorkbookTests.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W12-RULES-001 | pr_references; evidence; last_reviewed | ends 4080; 2026-12-11 | +[4424, 4471, 4621]; evidence +PostingRuleScopeTests.cs, AccountingPostingCandidateServiceTests.RuleEvidence.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W13-CONNECT-001 | pr_references; evidence; last_reviewed | ends 4093; 2026-12-14 | +[4506, 4572]; evidence +BrokerFinancingCapacityTests.cs, BrokerAccountStateChangesTests.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/roadmap-items.yml | W13-INTEROP-001 | pr_references; evidence; last_reviewed | ends 4075; 2026-12-13 | +[4427, 4432]; evidence +BrokerScheduleBacktestTests.cs, LeanIndicatorParityTests.cs; 2026-12-23 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |
| self-check | docs/roadmap/data/decision-log.yml | DEC-PRD000-SUPPORT-MATRIX-001 | summary (link only) | archive/docs/plans/next-work-determination-2026-10-20.md | permalink at 9c0c9de4 | https://github.com/rodoHasArrived/Meridian-main/pull/4649 | merged 2026-12-23 |

## Owner questions

| ID | Question | Raised | Status |
|---|---|---|---|
| RS-Q1 | W10-STRESS/ALM/CFSCEN/ARRANGE-001 health still yellow after their PRs merged; return to green or hold until review? | 2026-12-14 | open (PR 4294 merged; questions unanswered) |
| RS-Q2 | W10-ALM-001: is #4190's declared reinvestment path within "declared deterministic parallel or keyed shifts"? | 2026-12-14 | open (PR 4294 merged; questions unanswered) |
| RS-Q3 | W10-MARK-001 last reviewed 2026-09-23; record docs PRs #4199/#4201 (as-built blueprint note) and re-review? | 2026-12-14 | open (PR 4294 merged; questions unanswered) |
| RS-Q4 | Track WPF parity gaps named in #4174 (export rights) and #4190 (ALM) explicitly under W8-WPF-PARITY-001? | 2026-12-14 | open (PR 4294 merged; questions unanswered) |
| RS-Q5 | Anchor #4261 (Alpha Vantage intraday, Batch U) under W1-DATA-OBS-001? | 2026-12-14 | open (PR 4306 merged; questions unanswered) |
| RS-Q6 | Anchor unanchored 2026-12-14 merges (#4252, #4256, #4300, #4225, #4296, #4298, #4297, #4254, #4270, #4288) to existing items? | 2026-12-14 | open (PR 4306 merged; questions unanswered) |
| RS-Q7 | #4251 names a missing WPF cross-basis bridge panel as a W8-WPF-PARITY-001 gap; track it there (extends RS-Q4)? | 2026-12-16 | open (PR 4411 merged; unanswered) |
| RS-Q8 | Anchor unnamed merges: #4347 -> W10-ALM-001; #4351 -> W10-ARRANGE-001; #4352 -> W10-CFSCEN-001 or W10-STRESS-001? | 2026-12-16 | open (PR 4411 merged; unanswered) |
| RS-Q9 | Are #4563 (spread shock), #4388 (reserve breach episodes) and #4593 (trade/new-money tests) within W10-ALM-001's criteria? Extends RS-Q2. | 2026-12-23 | open |
| RS-Q10 | Where to record: #4433 #4466 #4469 #4478 #4511 #4564 #4582 #4619 (STRAT or OMS); #4468 #4477 (OBS or other); #4577 #4630 (CONNECT or PROVCFG); #4588 (JRNL or new); #4437 #4470 (no clear item)? | 2026-12-23 | open |
| RS-Q11 | List desktop gaps named in #4469, #4561, #4563, #4615 under W8-WPF-PARITY-001? Extends RS-Q4/RS-Q7. | 2026-12-23 | open |

## Run log

- 2026-12-14: roadmap-truth.md missing; focused self-check (146 pr_references via API, all registry paths, merges since #4150 naming item IDs). 6 items corrected in draft PR #4294. Validator 0/0; regen converged (optional PlantUML docker step unavailable). Overlap noted with draft #4285.
- 2026-12-14 12:56Z: PR #4294 merged after all required checks (quality-gate) passed; Codex review no findings.
- 2026-12-14 16:32Z run: roadmap-truth.md still missing; focused check of merges after #4294 (12 non-dependabot PRs). Only #4275 named an item (W10-ARRANGE-001); recorded in draft PR #4306. Validator exit 0; regen converged (optional PlantUML docker step unavailable).
- 2026-12-14 19:50Z: PR #4306 merged; Codex review no findings.
- 2026-12-16 04:38Z run: roadmap-truth.md still missing; focused check of 95 non-dependabot merges after #4306 against 87 item IDs. 4 items got PR refs (#4304, #4295, #4344, #4361) in draft PR #4411. Validator 0/0; regen converged (only the optional PlantUML docker step failed). RS-Q1 to RS-Q6 still unanswered.
- 2026-12-16 07:27Z: PR #4411 merged; all required checks green (Codex review not run: usage limit).
- 2026-12-23 17:52Z run: roadmap-truth.md still missing; focused check of 217 non-dependabot merges since 2026-12-16 (by item ID, cited evidence files and subject). 34 PRs recorded under 12 items and one archive link repaired in draft PR #4649. RS-Q1 to RS-Q8 still unanswered. Validator 0/0; regen converged (advisory Docker UML step failed); 52 roadmap script tests passed.
- 2026-12-23 19:58Z: PR #4649 merged. All other checks green; quality-gate was still queued at merge (last seen: queued/null). Ledger API write was refused (HTTP 403), so this file was pushed with git on the owner's approval.
