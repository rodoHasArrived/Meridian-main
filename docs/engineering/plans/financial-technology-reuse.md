# Financial technology reuse plan

**Status** — proposed delivery order, December 12, 2026
**Baseline** — Meridian `8bd80e5217` with subsequent verification work described below

Keep bond verification and continuous optimality first. Move generated accounting histories from eighth to third. They can expose duplicate postings and replay errors using tools already in the test suite. They also give the team a reliable ledger baseline before it uses lot balances or joins financial records.

This sequence assumes no imminent broker onboarding. If a broker connection is scheduled, move TLS and recovery together immediately after the first two items. Require both before live connectivity. The original list left recovery's strategic value blank. This plan assigns it **high** because a missing correction can change reported holdings.

## Ranking and feasibility

Rank reflects the consequences of an undetected error, readiness of the existing code and dependencies between changes. Effort is a rough estimate for one engineer including synthetic tests, excluding broker certification and external approvals. The [December 10 assessment](../open-source-acquisition-2026-12-10/opportunity-portfolio.md) supplies ranges for the six rows with portfolio IDs. The other three estimates are planning judgments. The [roadmap registry](../../roadmap/README.md) retains product status.

| Rank (was) | Opportunity and value | Evidence from this checkout | Feasibility and effort |
|---|---|---|---|
| 1 (1) | Bond schedules and lags · Very high | `ScheduleSpecFactory` and `ScheduleGenerator` resolve and apply calendars. `QlNetBondScheduleCheck.TryMapContract` now checks supported adjusted and lagged pricing. | High for dates, medium for full valuation. OA03, 1–2 weeks |
| 2 (2) | Continuous optimality · Very high | `Meridian.Optimization/SolutionVerifier.cs` recomputes primal feasibility and objective. The continuous verifier now checks the duals returned by `HighsOptimizationBackend` in original objective units. | Medium. Verify dual extraction and units first. 1–2 weeks |
| 3 (8) | Posting and replay histories · Very high | `LedgerIntegrationTests` uses FsCheck for line permutations and duplicate IDs. Extend from single journals to histories spanning restarts. | High. REL-OP-01, 4–7 days |
| 4 (3) | Tax-lot allocation · Very high | `LedgerTaxLot` and relief projectors supply lot evidence. HiGHS supports mixed-integer linear models. Meridian rejects mixed-integer quadratic models. | Medium. OA09, 2–4 weeks |
| 5 (6) | Cross-domain views · Very high | `DuckDbQueryService` exposes a file catalog and restricts reads. `RetainedDataQueryStore` preserves results. Financial joins still need explicit grain and as-of rules. | High for a bounded view. REL-OP-15, 6–10 days |
| 6 (5) | Exchange calendar discrepancies · High | `TradingCalendar` models sessions and half days. Exchange Calendars needs a reviewed, versioned snapshot importer. A trading session calendar cannot establish a contractual payment holiday. | Medium. OP-P01, 2–4 weeks |
| 7 (4) | Native FIX TLS · High | `Meridian.Connectivity.Fix` uses QuickFIX/n 1.14.1 for read-only drop copy. Its README documents external transport protection. | Medium. Certificate policy and negative tests required. 1–2 weeks |
| 8 (7) | FIX recovery and resend · High (assumed) | `FixDropCopyLoopbackTests` already recovers a trade and bust across downtime. Expand the failure matrix. | High for synthetic conformance. 3–5 days |
| 9 (9) | Curve calibration and repricing · High | `BondWorkflowService` resolves and pins discount curves. Local QLNet calibration also needs governed quote sets, conventions and residual limits. | Medium. OA04, 2–4 weeks |

## Delivery milestones

### 1. Establish correctness checks (ranks 1–3)

1. **Bond dates.** The [new QLNet comparison](../../../tests/Meridian.Contracts.UnitTests/IndependentVerification/QLNetQuarterlyBondScheduleDifferentialTests.cs) runs eight declared quarterly bond cases through Security Master. An independent QLNet grid and bespoke calendar check raw boundaries, adjusted accruals, stub placement and payments. The fixtures cover weekend and holiday closures, zero through two business days of lag and short initial and final stubs. Only synthetic inputs are shared. Run `dotnet test tests/Meridian.Contracts.UnitTests --filter FullyQualifiedName~QLNetQuarterlyBondScheduleDifferentialTests`.
   The [runtime suite](../../../tests/Meridian.Tests/FixedIncome/QlNetBondScheduleCheckTests.cs) checks adjusted boundaries, delayed coupon and principal dates, accrued interest, clean and dirty prices, yield and sensitivities. Calendar coverage failures and unsupported mappings return `NotComparable`. The check stays opt-in.
2. **Optimality.** [Continuous optimization tests](../../../tests/Meridian.Optimization.Tests/ContinuousOptimalityTests.cs) cover original-unit row and bound duals, stationarity, primal and dual feasibility, complementary slackness and offset-free objective gap. Missing or inconsistent duals withhold the continuous solution. Integer optimality remains solver-reported.
3. **Ledger histories.** Generate seeded posts, reversals, retries and interrupted writes. Compare uninterrupted and restarted balances by book and currency, enforce balanced entries and exactly-once effects, and retain minimal failing seeds. Exercise durable restart against PostgreSQL before claiming persistence coverage.

### 2. Deliver bounded analytical outputs (ranks 4–6)

4. **Lots.** Pass immutable lot snapshots into a separate linear allocation model. Bound sales by available units and eligibility, apply a gain budget and reconcile quantities, proceeds and basis in decimal. Compare small cases with exhaustive enumeration and require explicit infeasibility. Return proposals only. Rank 2 helps validate relaxations. A MIP still requires separate incumbent, bound and gap evidence.
5. **Views.** Start with one read-only position-to-ledger reconciliation by book, instrument, currency and as-of date. Pre-aggregate each side, preserve unmatched rows and reconcile totals to both sources. Test duplicate keys, revisions, exact decimals and denied paths. Retain input versions with results.
6. **Sessions.** Review the Exchange Calendars release, data rights and venue mappings before importing offline snapshots. Compare regular closes, early closes, holidays and daylight-saving transitions in venue time and UTC. Emit reproducible differences for review without updating any authoritative calendar.

### 3. Qualify read-only connectivity (ranks 7–8)

7. **TLS.** Test QuickFIX/n on loopback with a synthetic certificate chain. Accept the intended endpoint and reject a wrong hostname, expired certificate, unknown issuer and plaintext fallback. Keep secrets out of diagnostics and verify the outbound application-message prohibition.
8. **Recovery.** Repeat reconnect tests over TLS with overlapping resends, duplicate executions, gap fills and a crash around journal append. Require the same fills and corrections as uninterrupted processing, and surface unresolved gaps. Broker-specific certification remains separate.

### 4. Add curve diagnostics (rank 9)

9. **Curves.** Start with one currency and a pinned set of quotes, instruments, settlement conventions and interpolation rules. Reprice each calibration instrument, persist residuals and reject stale inputs, duplicate pillars and non-convergence. Require reproducible replay and a deliberately perturbed quote test before expanding coverage. Preserve the approved valuation curve.
