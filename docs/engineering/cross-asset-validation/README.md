# Cross-asset integration review for Waves 1–5

**Level 2 · Draft only · Synthetic · Release blocked**

Baseline `cd95281157acd4c0156d8938a407f48f24b29b8b`. Production diff and initial probes at `108157b5a`, extended xUnit evidence at `15a20382a`, final probe at `27e5da271`. No wave branches imported. [Wave 1 #4937](https://github.com/rodoHasArrived/Meridian-main/pull/4937) is a separate dependency. [#4733](https://github.com/rodoHasArrived/Meridian-main/pull/4733) also edits the bond guide and Instruments README. Reconcile those docs after either change lands.

[Case register](cases.csv) records 245 requirements. The 26 passes cover the named domain or isolated calculation only. Fifteen cases have incomplete evidence and 204 were not run. None of X01–X24 has end-to-end signoff. [Workloads](workloads.csv) identifies seven partial workloads and 21 unrun workloads. Runner counts are separate. Empty observations mean no evidence.

## Capability register at the baseline

Treat each row as a handoff requiring verification. The ALM route uses account oversight and an exact tenant/company/account/book/base currency scope. Test-only inputs have no production storage, permissions, execution path or operator authority. No new database tables, broker submissions, postings or live data. Scope limits describe this investigation, not a claim that a capability is absent everywhere.

| Batch | Source or nearest inspected boundary | Destination and remaining owner work |
|---|---|---|
| E | Contracts PreferredDividendDimensions | Corporate actions must reconcile declarations and substitute claims to F/L/O. |
| F | Contracts BondSettlementConsideration.Round and synthetic allocation | Accounting must verify clean lot lineage, accrued amounts and revisions into I/R/S. |
| G | Synthetic dated mortgage receipt | Loan servicing must supply actual scheduled debt and evidence into N. |
| H | Ledger CapitalCallPlanBuilder and synthetic outstanding call | Private capital must reconcile executed notices and funding to authorized S obligations. |
| K | AlternativeService oversale refusal | Custody must prove disjoint reservations and executable inventory through L/S. |
| I | CrossAssetEvidenceTests recovery allocation | Servicing must authorize default, priority and transfer to a different J exposure. |
| J | BondWorkflowPricing.PresentValue on expected amounts | Quant review must verify survival curves and transferred recovery before S use. |
| L | No verified agreement-to-inventory adapter | Financing must reconcile recalls, returns and margins with K before S. |
| N | ContractualCashFlowEngine.PrepaymentFraction | Cash flows must reconcile default and recovery IDs, lag and revisions with G/M. CPR uses actual days over 365 here. Do not assume an equal twelfth for N2. |
| M | Runoff.Project principal-only probe | Structured credit must prove triggers, interest, fees and residual authority into Q/S. |
| O | SwaptionAssetValidationModule registers terms | Rates must provide verified payoff, reset and exercise evidence to S. |
| P | BondWorkflowPricing.TrySolveSpread | Signed continuous spreads tested. Rates must reconcile settlement curves, margin and OAS across O/S. |
| Q | CrossAssetDecision supplied amounts | Exposure team must expand the authorized graph with unknown weights and cycle handling. |
| R | Synthetic tier on a separate legal base | Insurance reporting must reconcile admitted bases and versioned rules to S. No statutory claim. |
| T | StructuredNoteAccountingTemplate and isolated entitlement paths | Accounting and pricing must verify claims against retained payments and independent marks before Q/R/S use. |
| S | Instruments AssetLiabilityAlternativeService → LedgerEndpoints → account-alternatives-panel | Stress comparisons now use both rebuilt portfolios. Production ranking, intraday settlement and portfolio-wide eligibility remain unresolved. |

## Defects and operator replay

1. **High, funding risk.** The previous alternatives calculation omitted retained stresses. Reopen a USD 1,000 face 5% holding with 540 due after year one, no opening cash and a default stress. Sell half at 102. Verify the ordinary shortfall changes from 490 to 5, while stressed closing cash changes from −540 to −30. A sale produces 510 once. A stress may cease to affect a sold security. Inspect the notes and completeness flags before comparing. The new v3 comparison is funding only. Check delayed cash, missing accrual, changed retained headroom and changed stress evidence in AssetLiabilityAlternativeServiceTests. The old DTO lacked the comparison, so no pre-change green/red test pair is claimed.
2. **High, identity.** A copy under another filename could cause the history list to open the canonical file twice. BondWorkspaceSnapshotStoreTests.SummaryList_VerifiesEachFileAndRejectsCopiedIdentity requires rejection. Verify schema, exact scope, kind, ID, canonical path and payload digest before projecting a summary. This still scans history and decodes one full payload at a time. No pagination claim.
3. **High, stale display.** The alternatives panel checks account, book and run identity. Test mismatched scope and changed selected run in account-alternatives-panel.test.tsx. Server permission revocation and export races still need independent validation.

From a permitted account's asset-liability workflow select a retained base, enter the alternative and compare each named stress by currency. Check first shortfall and closing liquidity separately. Reopen the same run ID and compare the base before and after. Preserve older results with no stress detail as historical. An absent comparison cannot prove stress resilience. If a retained basis fails reproduction, retain it and make a new analysis with a new ID. Never overwrite it.

## ZZSYN-WAVES-DECISION

Use CrossAssetDecision.cs and CrossAssetDecisionTests.cs under tests/Meridian.Tests/SyntheticFinance/Treasury. Start 2026-01-30. The three known-at dates are January 26–28 at noon UTC. USD opening 25 already reflects 20 funded. Day 1 owes 10, day 2 receives 10. At one year receive 103 if kept or 33/29 per replacement before the 90 benefit. A sale of 100 realizes 2 on basis 98. Purchases cost 30 each. PV excludes common flows and gain. Compare settlement plus incremental maturity cash discounted by 1.05. No fees or implicit reinvestment.

| Units | Day 1 | Day 2 | Final base / adverse | Exposure | Capital | Base / adverse incremental PV |
|---|---:|---:|---:|---:|---:|---:|
| 0 | 15 | 25 | 38 / 38 | 5% | 0.50 | 0 / 0 |
| 1 | 85 | 95 | 38 / 34 | 8% | 0.80 | 3.333333 / −0.476190 |
| 2 | 55 | 65 | 41 / 33 | 11% | 1.30 | 4.761905 / −2.857143 |
| 3 | 25 | 35 | 44 / 32 | 14% | 2.20 | 6.190476 / −5.238095 |

Buy two wins base and keep wins worst case. Buy three misses the day-1 reserve by 5, issuer limit by 3 percentage points and capital limit by 0.90. Increasing indirect exposure by 5 changes the two-unit exposure to 11.5% and selects one without changing legal capital. Raising the call to 15 reduces day-1 cash for one unit to 80 and both terminal balances by 5. Replaying the first inputs returns 41 for two in base. This is fixture replay, not a persisted recommendation. The first attempted monthly observation overstated day-1 liquidity by 10. A second attempt using the horizon minimum also failed because later balances can be lower. The corrected fixture runs a separate one-day horizon.

## Measurements and reproduction

Linux x86_64, SDK 10.0.100 Release with four logical processors exposed to .NET, Node 24.24.0, local temporary files, synthetic deterministic loops, no network or database in the benchmarks. Use `bash benchmarks/CrossAsset/run.sh` with the base commit available. Rebuild dependencies first if passing `--no-dependencies`. Offline runs used cached packages with an empty NuGet source list and reported dependency version warnings. The original store is compiled from the pinned baseline with the candidate dependencies. This isolates the store change, not a comparison of two deployed servers.

[Measurements](measurements.jsonl) include first call, median of 20 warm calls, nearest-rank p95, total warm time (all milliseconds), items per median second, mean allocated bytes, process high-water bytes and generation counts including first call. First call is not a cold machine. No isolated SQL or UI timings. Run 5 is the final harness. Earlier probes 1–4 retain noisy results. Runs 1–2 stopped after IT5 because of the day-1 errors above. A subsequent discarded draft overflowed integer throughput for large grids. Run 5 uses floating-point throughput only for timing. Financial arithmetic is unchanged.

| Probe | Median ms | p95 ms | Evidence and limit |
|---|---:|---:|---|
| IT1 | 986.87 | 1207.48 | 1,000 worlds × 3 revisions × 4 choices × 2 scenarios, two entity labels. Day-1 and final checks. No persisted incremental cache comparison. |
| IT2 | 17.46 | 18.36 | 2,000 × 120 × 3. Correction, fully defaulting remainder, two-period recovery lag and two debt classes plus residual. No interest or triggers. |
| N / M | 129.21 / 84.26 | 142.13 / 92.78 | 5,000 × 360 and 10,000 × 120 across three speeds. Reverse-order parity and 100-row materialized check. Nominal grid counts include terminated cohorts. No full allocation trace. |
| IT3 / B1 | 40.42 → 12.95 | 229.95 → 18.23 | Reference and reversed incremental synthetic enumeration agree on ID 91, size 15, worst 164. 4,635 rejected, zero unknown, 10,000 replacements, 30,000 scenarios, 360,000 tenor checks. Keep and sale are fixed outside scores. No production solver claim. |
| IT5 | 21.55 → 12.72 | 28.34 → 16.41 | 100 rows × 8 readers with one reopen each. Allocation 17,298,138 → 12,059,960 bytes. Also 25 rows and 1/4 readers. Two scopes for multi-reader runs. No browser export or process restart. |

False denotes original listing or full enumeration. True denotes projected listing or incremental search. Run 3 at 100 × 4 showed 49.40 → 55.00 ms median. Runs 4 and 5 did not reproduce that slowdown. Timings are diagnostic on shared hardware. IT4 and remaining workloads require versioned source adapters, retained dependency invalidation, and operator harnesses. Do not infer performance for them.

## Verification and rollback

Run the repository test project in Release with filter `FullyQualifiedName~AssetLiability|FullyQualifiedName~SyntheticFinance.Treasury|FullyQualifiedName~BondWorkspaceSnapshotStore|FullyQualifiedName~BondWorkflow`. In the dashboard run `npx --no-install vitest run account-alternatives-panel account-asset-liability`. The isolated linked-source run focus7.trx returned 202 passed, zero failures or skips. It uses production assemblies and the changed store source. The dashboard returned 26 passed. The initial full repository test build ran out of disk in dependency copies and the subsequent full test compilation exited 137. The focused build is a separate result. See the draft for final checks.

No schema migration. Revert the consumer and service together, preserve v3 evidence and use the matching reader for stress detail. Older readers cannot display the added field. Do not rewrite retained data or downgrade a recommendation. Retain existing branch rules. Require independent human review for portfolio and actuarial assumptions, accounting, servicing, custody, quantitative methods, authorization and persistence. PostgreSQL, Windows, operator E2E and outstanding wave-specific checks remain release blockers.
