# Margin stress: minimum cures and hypothetical proposal previews

**Reviewed:** 2026-12-15 (UTC)

**Baseline:** `origin/main` at `b0934d86` (merge of #4338)

**Branch:** `ccr-6ae343f3-qec73n` (session-assigned)

**Classification:** Level 2 financial/risk; draft and independent human review required

**Roadmap:** adjacent to `W10-STRESS-001`; implements S12 (partly) and S13 (generalised) from the
[financial scenario opportunity portfolio](financial-scenario-opportunities.md)

## Executive assessment

Meridian already answers "what does this scenario do to my margin account?" through
`LinearAccountStressModel`: linear price shocks on retained broker statements, modeled
maintenance, constant-principal financing, an exact uniform reverse-stress move and a break-even
financing rate, with write-once retention and verification. Earlier batches delivered joint bond
rate/spread stress (#4151) and the economic-scenario CLI (#4295 lineage).

The investigation found that the margin workflow stops at diagnosis. It tells an operator a
scenario breaches modeled maintenance, but not **how much** cash or de-leveraging would close the
gap, and it cannot **compare a proposed change** (deposit, withdrawal, trim, margin purchase)
against the current account under the same scenarios. Operators would otherwise rebuild the
account in a spreadsheet and re-derive the linear model by hand. Both gaps are closed-form within
the existing model, reuse its evaluator unchanged, and need no new pricing, portfolio, cash or
accounting engine.

## Baseline, concurrent work and limits

- `git fetch origin main` established `b0934d86`. The checkout was clean.
- Open PRs at selection time: #4343 (CI ledger), #4342 (MCP portfolio reads), #4341 (brokerage
  aliases), #4340 (brokerage tests), #4339 (production-readiness docs), #4337 (kill-switch), #4311
  (treasury settlement evidence), #4229 (decision studies). None touches `src/Meridian.Risk/`,
  the margin stress DTOs, endpoints or browser panel. #4229 and #4311 touch
  `UiApiRoutes.cs`/`api-reference.md`; this batch changes neither.
- WPF has no margin-stress surface today; parity remains under `W8-WPF-PARITY-001`.
- No live accounts, external data or production stores were used. All fixtures are synthetic.

## Calculation ownership (unchanged)

| Owner | Role in this batch |
| --- | --- |
| Margin Control Center read (`MarginControlCenterReadService`) | Authoritative retained statement snapshot; read only |
| `LinearAccountStressModel` | Scenario evaluation; now also solves the minimum cure per scenario |
| `MarginStressProposalModel` (new, Risk) | Applies hypothetical adjustments to a copy of a baseline, then calls the same evaluator |
| `MarginStressScenarioService` | Orchestrates scenarios and proposals against one baseline set, retains, verifies |
| `MarginStressRunStore` | Write-once retention under `risk/margin-stress-runs/` (unchanged) |
| Ledger / execution / treasury | Untouched; no proposal becomes an order, transfer, borrowing or journal |

## Opportunity portfolio considered

Twenty-eight opportunities (S01–S28) were already catalogued in the
[opportunity portfolio](financial-scenario-opportunities.md); S01–S04 were delivered by #4151.
This pass re-ranked the remainder against fresh evidence and added four candidates:

| Id | Opportunity | Verdict |
| --- | --- | --- |
| N1 | Solve the minimum cash deposit that restores zero headroom per scenario | **Selected** — closed form, exact within model |
| N2 | Solve the pro-rata long reduction that restores zero headroom | **Selected** — piecewise closed form |
| N3 | Compare named deposit/withdrawal/trim/add proposals against current under the same scenarios (S13 generalised, Pass O) | **Selected** |
| N4 | Keep verification of v1/v2 runs reproducible after adding outputs | **Selected** (compatibility requirement) |
| S12 | Headroom curve and issuer-group reverse threshold | Deferred — curve is a line under the uniform model; issuer mapping has no retained source |
| S07–S11 | Native cash ladder exposure, rounding, receipt delays | Deferred — #4311 is active in treasury evidence |
| S16 | Atomic no-overwrite margin retention | Deferred — run ids are random GUIDs; no reproduction of a collision |
| S20 | European option stress | Deferred — multipliers and dividend/exercise inputs not retained on statement rows |
| S26 | FX shocks on foreign positions | Deferred — needs an explicit, retained FX baseline contract |
| S28 | Monte Carlo distributions | Experiment — no calibrated dependence data |
| S24 | WPF margin stress parity | Next — after the shared contract settles |

Ranked strategic priorities after this batch: (1) native liquidity visibility and receipt-delay
overlays (S07–S11), (2) WPF margin stress parity on the v3 contract (S24), (3) explicit FX baseline
and currency shocks (S26), (4) issuer-group thresholds once Security Master issuer mapping is
available to statement rows (S12), (5) bounded European option stress (S20). Leave unchanged:
reported equity as the starting point, provider maintenance as the authoritative figure, the
write-once store, and the informational authority of every scenario result.

## Methodology (model version 3)

Notation per scenario: `H` stressed modeled headroom; `L` reported margin loan; `f` stressed
annual rate × horizon days / day-count basis; for revalued longs `v` reported value, `c` scenario
change, `r` long maintenance rate; `V = Σv`, `G = Σ(v·c − v(1+c)·r)`.

- **Basis.** After financing (`H − L·f`) when the loan is positive and the stressed rate is set;
  otherwise before financing. `Unavailable` when headroom is unavailable (unvalued or
  other-currency rows, unknown regime) — never zero.
- **Deposit cure.** A deposit `D` raises equity, has no maintenance, and repays the loan first:
  `H + D − max(L − D, 0)·f = 0` gives `D = (L·f − H)/(1 + f)` when `D ≤ L`, else `D = −H`.
- **Pro-rata long reduction.** Selling fraction `k` of every revalued long beforehand at reported
  value (no costs) leaves equity unchanged and repays `k·V` of the loan:
  `H − k·G − max(L − k·V, 0)·f = 0`, solved on the loan piece then the repaid piece.
  `ExceedsLongHoldings` when `k > 1`; `ReductionDoesNotHelp` when the scenario makes longs add
  headroom (`G ≥ 0`) and no loan saving offsets it; `NoLinearLongs` when there are none;
  `PrecisionUnrepresentable` when the solved `k` is the only curing point (selling past full loan
  repayment lowers headroom again) and no six-decimal percentage reaches it. The rounded percentage
  is always re-checked against both pieces before it is reported. Shorts, options and unvalued rows
  are unchanged.
- **Rounding.** Reported cure amounts round toward curing: the deposit up to the cent and the percentage up to six decimals, with the sale value computed from that reported percentage, so applying either reported figure closes the deficit.
- **Proposals.** Deposits (repay loan first), withdrawals and purchases (positive reported cash
  first, remainder assumed borrowed; refused for cash-regime accounts or when no loan is
  reported), percentage reductions (long proceeds repay the loan; short covers draw cash) and
  signed additions (short-sale proceeds held as cash). Options, other-currency and unvalued rows
  cannot be adjusted; ambiguous symbols are refused. Provider maintenance and excess liquidity are
  cleared on the hypothetical baseline. The adjusted baseline gets its own fingerprint and keeps
  the source fingerprint.
- **Comparison.** Proposed minus current for stressed equity, stressed headroom, headroom after
  financing, stressed financing cost and the uniform move to zero headroom; breach before → after.

## Independent acceptance fixtures (worked by hand)

| Fixture | Inputs | Expected |
| --- | --- | --- |
| Cure, no financing | XYZ 150,000, loan 50,000, equity 100,000, Reg T, −60% | H −5,000; deposit 5,000; k = 5,000/105,000 = 4.761905%, sell 7,142.86 |
| Cure with financing | as above, 10%, 365/365 | Deficit 10,000; deposit 10,000/1.1 = 9,090.91; k = 10,000/120,000 = 8⅓%, reported rounded up as 8.333334%, sell 12,500.01 |
| Deposit beyond loan | loan 2,000 | Deficit 5,200; deposit 5,000 (loan fully repaid); k 4.761905% |
| Short squeeze | short 20,000, +100% | H −32,000; deposit 32,000; `NoLinearLongs` |
| Pair blow-out | long 50,000 −10%, short 30,000 +50% | H −69,750; `ExceedsLongHoldings` |
| Rally, low long maintenance | long 10,000, short 50,000, +50%, 25% | `ReductionDoesNotHelp`; deposit 81,250 |
| Deposit 10,000 proposal | −20%, 7.5%, 365/365 | Headroom 40,000 → 50,000; financing 3,750 → 3,000; uniform move −55.555556% → −64.444444% |
| Sell 40% of XYZ | −20% | Loan repaid, cash 10,000; headroom 64,000 (+24,000); equity unchanged |
| Buy 50,000 ABC on margin | −20%, 7.5% | Loan 100,000 (borrowing assumed); headroom 20,000 (−20,000); financing +3,750 |
| Property | apply the solved deposit or sale as a proposal | Headroom after financing ≈ 0 (±0.01) |

## Compatibility and reproducibility

`ModelVersion` moves from 2 to 3. New fields are optional: `MarginStressAccountResultDto.Cure`,
`MarginStressRunRequestDto.Proposals`, `MarginStressRunDto.Proposals` and
`MarginStressRunSummaryDto.ProposalCount`. Retained v1/v2 runs are read unchanged and never
enriched. Verification strips cure fields before comparing a pre-v3 run, so v2 figures still
report `Reproduced` when unchanged (tested by rewriting a retained run as v2). Retained proposals
are re-evaluated from the retained baseline during verification. No migration; rollback leaves
retained v3 files readable by older code as long as it ignores unknown JSON members.

## Governance

Results are hypothetical model estimates. A cure is not a broker cure requirement, a proposal is
not a recommendation, and nothing creates orders, transfers, borrowing, collateral movements,
journal entries, certifications or limit changes. Endpoints, permissions, tenant scope and rate
limits are unchanged. Tests assert that retained evidence bytes are unchanged and that the next
run still reads the unadjusted account.

## Explicit exclusions

Repayment of the loan from existing cash (equity-neutral; only financing changes) is not a
separate kind; transaction costs, taxes, borrow availability, house/concentration add-ons, FX
conversion, options and multi-account transfers are not modeled. WPF, MCP and CLI surfaces are not
added in this batch.
