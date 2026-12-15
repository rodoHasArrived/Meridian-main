# Meridian product development review, 6 December 2026

**Status:** dated investigation and implementation rationale
**Owner:** core-team
**Reviewed:** 2026-12-06

## Decision and evidence

Use the existing security worksheet to let an investor inspect long and short entries separately. Financial source inspection, prior review comparison and the independent discovery pass all support an incremental change. There is no user research or measured adoption evidence. The canonical design charter describes a governed operational-finance platform with trading and fund specializations. Its most distinctive potential is to connect an amount or decision to the records that explain it.

The investigation used implementation traces, independent opportunity discovery and a review of active work. Reviewed baseline: b50e6d0f8ce8b2e17ce8a0f75137e5fb74083483. Source and roadmap claims below have different evidentiary weight. Runtime claims are limited to the validation record in the PR.

## Capability map and scenario traces

| Job and beneficiary | Entry, owner and dependency | Evidence, maturity and remaining handoff |
|---|---|---|
| Install and acquire a first dataset (new investor) | Launcher, setup, seeded demo, provider connection | W9 demo accepted in roadmap. First real entitlement and provenance through to research remain unverified. |
| Recover an interrupted backfill (operator) | ProviderSdk, application EventPipeline, Storage WriteAheadLog | Implemented queue and durability stages. A queued event alone cannot establish replay position. Test an interruption across append and flush before promising recovery. |
| Interpret an empty option chain (researcher) | OptionsChainService.DiscoverExpirationsAsync, provider selection and DTE filtering | Distinct acquisition and screening stages. Validate unavailable provider and genuinely empty eligible population separately. |
| Investigate an instrument correction (data steward) | Security Master event history, FinancialRecordExplorerReadService.SecurityRows, BuildSecurityProofActions | Evidence actions depend on retained inputs. Cross-period impact and re-entry with identical historical cut require proof. |
| Compare strategies (quant) | Strategy Builder, BacktestStudioRunOrchestrator, retained run, promotion review | Run orchestration exists. Main already includes retained-run comparison. #3945 and #3946 further develop revision and data-source evidence. |
| Explain order rejection or unknown outcome (trader, risk reviewer) | FatFingerRule, GrossExposureRule, IOrderGateway and execution reports | Admission and external acknowledgment have different owners. Reconnection cannot establish a fill or license a new submission. Replay a synthetic disconnect before expanding recovery. |
| Reconstruct account holdings (accountant) | Custodian statement, AccountBondHoldingsSource, PortfolioRecords | Scoped statement population and knowledge date matter. Zero holdings require an eligible complete statement. Competing or absent evidence needs explicit treatment. |
| Inspect offsetting local entries (investor, portfolio manager) | Security details, LotsTrackerPanel, browser storage, buildLotTotals | Implemented personal worksheet. Signed aggregation can yield zero average cost for 10 units long at 100 and 10 short at 120. No disposition or account assignment is recorded. |
| Plan liquidity (treasurer) | Security terms, account snapshot and fund cashflow read service | #3948 changes attribution of recurring payments. Currency, payment identity and account scope constrain analysis. |
| Explain a changed report (fund operations, accountant) | FinancialOperations close, Reporting, retained statement control pack and restatement | Separate preparation and release contracts. User navigation between the same line in two immutable reports needs validation. |
| Automate inspection (developer, power user) | CLI, API and Meridian.Mcp/Program.cs session-scoped ledger client | Read integrations exist. Check the authorized session and data scope at the API. Scripts are consumers. |
| Work across displays and modalities (designer, accessibility specialist, maintainer) | Browser dashboard, native WPF, shared UI services | Both active; #3894 merged WPF status/theme cleanup. Windows scaling, assistive technology and multi-monitor workflows require runtime evaluation. |

## Ranked development proposals

Ranks reflect strategic importance. Immediate selection also accounts for parallel work, evidence quality and the cost of delivering an independently useful increment.

| Rank / beneficiary | Proposed journey and acceptance | Alternative, dependencies, cost and rejection condition |
|---|---|---|
| 1. Compare pinned research inputs (quant) | From two retained runs, inspect dataset revision, periods, capital, parameters and execution assumptions before interpreting deltas. Unknown inputs remain visible. | Extend comparison already merged in #3938. Another comparison screen duplicates #3945/3946. Medium cost; coordinate those branches first. |
| 2. Follow a discrepancy to its source (steward) | From one reconciliation exception open observations for the same identity and period, inspect revisions and return with filters intact. Acceptance requires a missing-source case. | Contextual proof drawer reuses SecurityRows actions. A global inbox requires stable cross-domain case ownership. Medium; defer when no retained evidence ID exists. |
| 3. Identify the first divergent simulated fill (researcher) | From comparable runs inspect earliest divergent fill and its input observations. Show unavailable lineage explicitly. | A notebook export is cheaper until immutable manifests and event identities exist. High; reject unsupported causal claims. |
| 4. Resume an interrupted acquisition (operator) | From a failed job inspect last durable segment and resume missing segments. Crash/replay test must show one sink effect per event. | A status badge cannot establish durable progress. Medium to high; depends on stable checkpoints and deduplication. |
| 5. Explain a restated report line (accountant) | Select two released artifacts for the same book and currency, follow contributing journals and retain unexplained residual. | Export and compare is adequate for infrequent work. High; block subtraction across incompatible populations. |
| 6. Inspect native-currency liquidity (treasurer) | Select accounts and settlement horizon, distinguish cash, credit, projected receipts and liabilities. Reproduce each amount at the source. | Extend existing treasury detail. Consolidated buying power requires assumptions beyond account-native analysis. Medium/high; coordinate #3948 and #3928. |
| 7. Inspect long and short worksheet entries (investor) | In the existing local lot worksheet inspect quantity, entry economics and manual-mark result by side. Equal opposing quantities must keep both sides visible. | A warning beside a blended average preserves a meaningless denominator. Governed tax-lot import requires account, book, basis and posting decisions. Low recurring cost, directly demonstrable, independent of active branches. |

## Implementation contract

Use existing browser-local records keyed by security; preserve identifiers, dates, and storage format. Default to existing worksheet entry path. A positive quantity contributes to long entry cost, a negative quantity to short proceeds. Fees increase long cost and reduce short proceeds. Display missing manual marks explicitly. A net quantity of zero may represent gross positions on both sides. No matching, realized gain, account assignment, currency conversion, multiplier, financing or tax treatment can be inferred from these entries. Scope and valuation assumptions must remain discoverable. Reopening the worksheet must read existing records without re-executing any action. Verify a long-only example, offsetting entries, unequal prices, positive fees and missing marks. Use semantic text and keyboard-accessible controls. Reuse current visual tokens, stable routes and the supported WPF/shared-contract division. No new governed service or migration is needed for this derived view.

## Additional portfolio and implementation horizons

Each candidate below has a bounded observable outcome. Advance it when source evidence supports the stated result. Reject proposals that need another financial system of record for presentation alone.

- **Now, acquisition and operator trust** — distinguish filtered-empty chains from failed discovery; surface one verified durable checkpoint; identify an observation gap in exchange time; compare raw and adjusted bases before overlaying prices; export a redacted capture manifest. Reuse pipeline, provider and storage evidence. Medium effort; recovery needs an interrupted-write fixture.
- **Now, worksheet and investigation** — inspect opposing entries; restore one validated investigation deep link; retain the exact filter on return; keyboard-navigate chart annotations; page large evidence populations. Browser first where personal context suffices. Retain accessible textual evidence. Low to medium effort; test stale references and viewport overflow.
- **Next, accounting and liquidity** — trace NAV change to journals with a residual; compare statement revisions at a fixed knowledge cutoff; separate unsettled cash by currency; flag possible overlapping obligations for human investigation; trace a corporate-action amendment to affected periods; open a close blocker at its source. Medium to high; owners must define scope, effective dates and completeness. Exercise synthetic multi-book fixtures.
- **Next, research and orders** — compare pinned effective parameters; identify incomplete delisting coverage; carry promotion blockers back to run evidence; explain one blocked order rule; compare executed and proposed units; expose stale approval evidence. Start from existing run/order context and test a permission-denied case. Coordinate with active strategy work.
- **Later, operational and financial controls** — compare tolerance policies over the same retained population; verify released export digests offline; compare restatements; reconstruct broker reconnect from retained events; retire duplicate provider settings after reader migration. Medium/high cost; require replay, compatibility and independent domain review.
- **Experiment** — bisect a divergent simulation; rerun with one alternate licensed provider; offer read-only MCP triage over existing authenticated routes. Establish retained dataset identity, scope and authorization first. Reject if inputs or sensitivity cannot be explained.

## Interaction architecture and what to preserve

A contextual inspector keeps entity identity and any conflicting evidence beside the decision. It has lower navigation and migration cost than a separate exception workstation. A queue becomes worthwhile when operators must prioritize cases across accounts and durable case ownership exists. A saved multi-panel workspace offers useful return paths for power users but introduces private-state retention, reference validation and focus-management costs. Prototype restoration of a single read-only deep link first.

Preserve the seven top-level work areas, browser and WPF as active workstations, existing booking and execution authorities, append-only evidence, stable identifiers and shared read services. Use the CLI and MCP for recurring, inspectable reads. Do not infer agreement from a score, sum currencies without explicit FX methodology, convert a worksheet into a book, or expand remote transaction authority for convenience.

The next independent batch should connect one reconciliation exception to source observations and restore its original list context. Acceptance requires source, period, revision, missing evidence, keyboard return, scope enforcement and no resolution side effect. Coordinate with W10-RECON-001 and W10-PROV-001. Unknowns include representative case frequency, historical ID coverage, Windows assistive-technology behavior and the cost of loading the largest retained population.

## Visual and interaction map

| View and user | Financial question | Information and interaction | Decision and state |
|---|---|---|---|
| Local worksheet, investor | What did each side cost or receive? | Signed entries, fees and cached manual mark; select a side, inspect entries | Verify which entries explain an estimate. Selected implementation. |
| Discrepancy evidence, steward | Are the observations economically comparable? | Identity, basis, period, recorded revisions; select a break and drill into observations | Escalate or request correction. Proposed extension of existing proof drawer. |
| Run comparison, researcher | Did execution assumptions or source data change? | Compare retained runs and parameters, then inspect fills | Identify a candidate explanation. Partial with parallel work. |
| Account liquidity, treasurer | Where is cash available at settlement? | Account balances, dated settlement and native currency; identify an obligation | Locate a funding gap. #3949 now implements part of the reporting workflow. |
| Restatement comparison, accountant | Which records changed a released figure? | Compare the same line across two artifacts and inspect journals | Distinguish supported contributions from residual. Proposed. |

### Prior findings and technical anchors

The November value review identified ambiguous local-lot ownership. The December opportunity review records that #3893 already supplied a visible local-only badge. The current finding concerns aggregation after that change. The latest WPF hygiene merge supersedes the December review's then-open status for #3894. W10-LOT-002 tracks governed open lots, W10-PROV-001 tracks shared proof and W10-RECON-001 tracks run-over-run lineage. [Value review](value-proposition-review-2026-11-01.md) · [Opportunity review](recurring-opportunity-review-2026-12-03.md) · [Roadmap summary](../../roadmap/generated/ROADMAP_SUMMARY.md)

The local worksheet has two real consumers. Accounting shows it beside SecurityOpenLotReadModelPanel. Asset Detail renders it within Holdings and accepts the older details-lots tab alias. The security identity scopes entries across these two browser views. The manual price comes from cached Security details overrides and can be stale. [Accounting](../../../src/Meridian.Ui/dashboard/src/screens/accounting-screen.tsx) · [Asset Detail](../../../src/Meridian.Ui/dashboard/src/screens/asset-detail-screen.tsx) · [Worksheet](../../../src/Meridian.Ui/dashboard/src/components/meridian/security-details-tracker.tsx)

The recent connectivity review traced brokerage discovery, independent read and transaction permissions, snapshot currencies and statement selection. Main already includes same-account camt.053 selection. Open #3949 now overlaps the account-native liquidity proposal. The proposed residual and restatement work should also be coordinated with reporting issue #2754. Chart annotation and browser accessibility work already has issues #3509 and #3511. [Connectivity review](financial-connectivity/financial-connectivity-review-2026-12-05-statement-selection.md) · [Strategy and OMS review](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/strategy-oms-governance-brainstorm-2026-12-03.md)

### Decisions across the design passes

- **Navigation and restoration.** Stay with the selected security in both workstations. Restore records using their existing key. A filter and a pending removal belong to the current interaction. Never carry a pending removal to a different security.
- **Evidence, comparison and financial meaning.** Compare within a security at one mark. Preserve the two denominators, original lot identities and entered fees. A local note cannot establish a governed investment record.
- **Analytical depth.** Net units answer the overview question; side totals support comparison; filtering identifies contributors; the row detail exposes the lot ID and note. A chart of two aggregates cannot supply the last two answers.
- **Visual design, progressive disclosure and accessibility.** Retain the dense numerical table and labeled controls. Give sign conventions where the quantities and fees are entered. Keep both directions legible independently of color. Explicitly identify an unavailable mark.
- **Continuity and automation.** Reading a local worksheet is repeatable. Provider reconnect and order resubmission have different side effects. Keep retry and approval with each authoritative service.
- **Development economics.** A shared browser component serves both consumers. Cross-device synchronization would introduce scope, conflicts and retention decisions. A generic comparator would still require domain-specific rules for revisions, currencies, bases and admission.
- **Scope of evidence.** Source and roadmap traces outside the selected worksheet are investigation evidence. Human demand, first-run usability, live-account compatibility and production capacity require distinct evidence.
