# Product review and decision record for retained strategy positions

**Reviewed main** `e6a5f794be583abea1ecffafd88c94f31b9f84e2` (11 December 2026). This is a dated product judgment. The roadmap registry owns delivery commitments. The evidence below comes from code, repository tests and GitHub PR metadata. Runtime results for the change belong in the PR. Product demand, task frequency and time savings remain hypotheses.

## Positioning and decision

Meridian's most distinctive promise for a small investment team is being able to follow a number back to the specific record and assumptions under which it was produced. The code supports this in ledger comparisons, strategy runs, statement lineage and Security Master previews. The December 9 financial-intelligence review selected explanations for **posted book movements**. That work landed in #4102. A retained simulation has different evidence and ownership. A researcher comparing two runs can see unchanged total P&L even when realized and unrealized P&L both changed. On the reviewed baseline, such a change alone yields **zero position changes**, directly from the comparison predicate. Another researcher can see a modified row after an average-cost-only change but get no changed cost values in the row.

Deliver a read-only explanation inside the existing run diff. Its measurable benefit is whether the user can identify the changed fields from the compared snapshots. Causal attribution of a change to a trade, exchange rate or financing event requires separate evidence. A researcher should still be able to use a notebook for bespoke modeling. The platform earns its place by preserving and explaining the inputs that notebook would otherwise have to reconstruct.

## Capability and journey map

The following are source traces. “Implemented” means at least the named path exists in source. Working-condition or installation-specific behavior needs a separate demonstration. Endpoint filenames below live under `src/Meridian.Ui.Shared/Endpoints` unless otherwise indicated.

| Journey, user and immediate decision | Entry → evidence owner → result | Maturity, remaining handoff and validation anchor |
|---|---|---|
| Resume first use, new individual investor | Setup → `SetupAssistantEndpoints` → readiness, recheck and progress | Implemented. #4128 recently changed saved progress and sample activation. Validate a clean install followed by restart before proposing another wizard. |
| Diagnose first institution connection, operator | WPF `AddProviderWizardPage` or provider configuration → `ProviderConnectionEndpoints` and diagnostics projection → provider status | Implemented, provider dependent. A usable credential alone cannot establish account authority or data freshness. Exercise revoked synthetic entitlements. See `ProviderConnectionDiagnosticsProjectionTests`. |
| Recover a historical dataset, data steward | Data backfill receipts → `BackfillBatchReceipt` and checkpoint service → inspect covered dates and affected request | Implemented elements. Confirm checkpoint and receipt refer to same acquisition before offering resumption. Missing market sessions already have an active proposal in #4113. Streaming ingestion has different continuity requirements. |
| Investigate a provider disagreement, operations professional | Data quality/statement casework → `WorkstationEndpoints.ReconciliationBreaks`, casework and statement lineage → underlying evidence | Implemented, source-specific. Agreement is no guarantee of accurate economics. Check separate conflicting values and unavailable evidence with `WorkstationStatementLineageEndpointTests`; market-price and bank-statement cases need different comparability rules. |
| Review an instrument correction, financial data steward | Security Master revision → impact-preview receipt → cash-flow diff endpoint | Implemented preview/read flow. Effective and recording times matter for research history. `SecurityMasterImpactPreviewTests` and PostgreSQL publication tests provide focused coverage. Consequences outside the preview need explicit coverage. |
| Compare retained research, quantitative researcher | Strategy → run pair → scoped `StrategyRunReadService` → `StrategyRunComparisonService` → selected diff row | Implemented with verified information loss at baseline. Compare 10/30 vs 25/15 realized/unrealized and a cost-only change. Historical metrics and snapshots have separate completeness. |
| Understand blocked investment intent, trader and governance reviewer | Strategy lifecycle → promotion/OMS endpoints → execution and risk decisions → retained traces | Implemented domain seams. A valid strategy or successful research run cannot authorize submission. Test synthetic blocked decisions, preserve order state, verify absence of dispatch. `DesignerDecisionTraceTests` addresses one trace boundary. |
| Explain a balance movement, accountant | Accounting period comparison → posted comparison → journal support → statement lineage | Implemented posted read path. A matching statement and an internally balanced journal answer different questions. Prior work #4102 explains contributions. Try missing supporting evidence and differing book bases. |
| Assess liquidity and financing, treasury manager | Portfolio cash ladder → `PortfolioCashLadderEndpoints` → dated projections, scenarios and comparison. Financing costs have their own scoped endpoint | Implemented bounded ladder and conditional comparison (501 for unsupported service). Rehearse two currencies, missing opening cash and constrained collateral. `PortfolioCashLadderComparisonTests` targets prior-period behavior. |
| Reconstruct a report, portfolio manager/auditor | Reporting → `WorkstationEndpoints.ReportingAuthority` → certified snapshot and `ReportSnapshotDiffEngine` → inspect export basis | Implemented records. Determine whether contributing records remain accessible after a later correction and permission change. Preserve source cutoffs when following evidence links. |

ADR 017 establishes a modular operational monolith. Roadmap entries W8-WPF-PARITY-001, W13-STRAT-001 and W13-OMS-001 keep desktop parity, strategy lifecycle and governed orders active. The design charter specifies Programmed Institutionalism. The selected change fits its preference for restrained emphasis and precisely labeled financial tables.

The common stack comprises .NET 10/C# with F# domain projects, shared workstation endpoints, a TypeScript/React/Vite browser application, WPF and specialized storage services including PostgreSQL. API, CLI and MCP support different jobs. In particular, `Meridian.Mcp/Tools/StrategyRunTools.cs` already provides scoped run history and research comparison via authenticated workstation reads. The WPF Strategy Runs comparison calls `StrategyRunWorkspaceService.CompareRunsAsync` → `GetRunComparisonDtosAsync` for run summaries. The browser Strategy diff follows a separate, existing field-detail path. Extending that path leaves the WPF comparison usable and avoids introducing a second financial comparison implementation. A new assistant-only evidence store would add maintenance and a second authorization boundary. The current vision and domain dictionary describe fund operations as a specialization. Neither source nor this review establishes real-world adoption by any investor segment.

## Investigative passes and interaction alternatives

- **Financial reconstruction.** Trace included fields, missing inputs and authoritative ownership from stored snapshot to diff. The backend tests one summed P&L measure and average cost while the old output carries only quantity and summed P&L. This yields a reproducible product gap even without usage analytics.
- **Navigation and working context.** The web view model already chooses a selected row and distinguishes a missing snapshot from an empty diff. Preserve the selected pair, row and return path. A separate page would require rehydrating identity and permissions. A persistent multi-panel workstation could support parallel comparisons, but would require versioned state, more keyboard navigation and layout testing.
- **Financial comparison and visual reasoning.** A short side-by-side table supports exact base/target inspection and text labels survive high contrast. A waterfall might suggest causal attribution and still require a table for exact values. The selected question needs no chart.
- **Control and failure.** Read each run with its existing scope. Missing or ambiguous evidence limits the explanation. Reading a diff, following a link or restoring a selection must have no effect on promotion, trading, accounting or retention.
- **Surface and maintenance.** Co-equal WPF and browser lanes share financial contracts. Implement presentation where there is a verified consumer. A developer extending the service should be able to read one financial definition. The accessibility specialist needs sensible focus and names, the expert needs keyboard traversal, and the solo maintainer needs one narrowly testable service.
- **Overlap and subtraction.** Existing reviews cover strategy governance (December 6), lot direction (December 6) and posted variance explanations (December 9). Retain their controls and evidence boundaries. Open work covers use of retained OMS fills (#4115), shared treasury projections (#4112), equal construction of backtest engines (#4110), discovery and holdings (#4058, #4083), point-in-time FRED/EDGAR inputs (#4106, #4107), bank evidence (#4127, #4129) and design-system governance (#4116). A general dashboard, parallel bank connector or third backtest engine would duplicate active investment.

The evidence traces answer different product questions. Workspace continuity and first-run guidance already have dedicated shell logic (`app-shell.workflow-continuity.ts`, `app-shell.onboarding.ts`). Before saving new investigation state, test restoration against denied and retired records. Exception handling has existing operator inbox and triage endpoints. Grouping items by receipt merits testing only where a group leads to an actual recovery step. Connecting accounts, freezing datasets and previewing corrections each have a responsible financial domain. Reusing those domains through evidence links preserves their independent authority.

Bulk operator work and agent reads can share a request shape where scope and pagination are bounded. A command palette or automation tool still needs explicit feedback for unavailable or incomplete results. Comparing navigation options favors the current seven destinations for discoverability, keyboard commands for repeated reads, and per-record detail for field inspection. Another global destination adds little to the selected job. On the dense Strategy screen, test wrapping long identifiers and labels at laptop widths before adding more columns. For large position sets, prefer a keyed grouping pass over scanning the target list once per baseline position. Any performance benefit needs measurement on synthetic workloads.

## Priority proposals

Ranks reflect financial consequences, evidence, completeness achievable in one increment and likely maintenance. They do not express observed demand. Effort includes implementation, negative-path fixtures and review.

| Rank and proposed user experience | Alternative and tradeoff | First outcome, decision rule and cost |
|---|---|---|
| **1. Explain position changes between runs.** Start from the current diff, inspect one position, read retained quantity, average cost and separate realized/unrealized components. | Client formatting cannot recover an omitted row. A new comparison workspace duplicates selection. Extend existing service and in-place detail. | Equal totals with offsetting components are inspectable. Suppress unsupported deltas and ambiguous pairing. No new financial storage. Medium implementation, low ongoing cost. |
| **2. Trace a corrected term into retained research.** From an impact receipt, identify dataset/run revisions built with the former terms. | A security-level list is simpler but ticker coincidence does not establish dependency. | Prototype with one instrument and two revisions. Require stable input revision in both receipt and run. Otherwise present coverage as unknown. Medium/high, depends on retained provenance. |
| **3. Reconstruct a cash shortfall.** From the first breached date, inspect opening resources and contributing contractual or assumed flows by account and currency. | An aggregate stress graph is easier to render but cannot locate the obligation or prove funding availability. | One scenario, one account, retained flow references, independently computed closing amount. Defer until shared treasury work #4112 is reconciled. Medium. |
| **4. Explain changes in exception populations.** During statement reconciliation show whether a previous break disappeared because evidence matched, a statement was replaced or scope changed. | A lower unresolved count is cheap but cannot distinguish resolution from exclusion. | Compare two explicitly identified statement runs with one replacement and one still-open case. Reject if identity/cutoff cannot be established. Medium. Reuse `StatementRunComparisonEvidence`. |
| **5. Reopen a scoped evidence investigation.** Store run-pair identifiers and selected field as personal context. Re-read permissions on restore and explain missing records. | Browser history costs less and should be tested first. A global workspace snapshot includes sensitive state and creates cross-version complexity. | Restart with a known pair and restore read-only selection, including deleted/denied target. Proceed only if existing URL/session state fails this scenario. Low/medium. |
| **6. Rehearse interrupted acquisition.** From a batch receipt, preview only remaining eligible sessions for the original request and explain differences in calendars/inputs. | Blind retry is cheaper but can duplicate work or hide changed assumptions. | Interrupt twice and demonstrate identical remaining scope with zero financial mutations. Reassess after #4113 and provider reliability #4125. Medium. |

## Further opportunities and rejection gates

Each line names a smallest useful experiment. Costs are relative. Test one synthetic case before expanding coverage. These are candidate workflows, including proposals already under development, rather than commitments.

| Horizon and owner | Candidate, first observation and rejection condition | Cost |
|---|---|---|
| Next · research | **Compare provider populations** for one retained screen. Explain one membership difference. Defer to #4083 if already served. | M |
| Next · research | **Reproduce a run from an input manifest.** Verify dataset/version/parameter identities. Stop when inputs cannot be pinned. | H |
| Next · research | **Flag incompatible research windows** at selection time. Test disjoint dates. Skip if existing warnings already explain them. | L |
| Next · instruments | **Locate a historical ticker across renames.** Resolve one dated alias; leave collisions unresolved. Reject symbol-only cross-market matching. | M |
| Next · institutions | **Explain account synchronization coverage.** Show last successful observation per account. Coordinate with #4127/#4129. | M |
| Next · institutions | **Distinguish reads from authorized actions** in one connection capability view. Check expired entitlement. Reject inferred trade permissions. | M |
| Next · operations | **Group exceptions by acquisition receipt.** Inspect a single outage group and retain individual cases. Stop if receipt identity is missing. | M |
| Next · reporting | **Reopen one certified report's evidence cutoff.** Resolve exact source versions. Reject silent fallback to latest. | M |
| Later · financing | **Explain realized financing cost** for one loan period using contractual rate and retained accruals. Reject combining incompatible currencies. | H |
| Later · treasury | **Isolate encumbered collateral** in available-resource inspection. Require dated restriction evidence. Reject inferred availability. | H |
| Later · execution | **Replay an unresolved broker acknowledgment** read-only. Display last confirmed state; reject automatic retry without verified idempotence. | H |
| Later · governance | **Relate a denied intent to its policy revision.** Reconstruct one historical denial, preserve authority. Reject using current policy as history. | M |
| Later · accounting | **Distinguish revised classifications from new activity** in one book movement. Require posted evidence and comparable fiscal cuts. | M |
| Experiment · operators | **Export an exception handoff** with scope, evidence links and as-of time. Verify authorized recipient resolves links. Reject portable private account snapshots. | M |
| Experiment · development | **Compare one scoped MCP read with its web result.** Exercise same tenant and denial. Skip a new tool if existing endpoints suffice. | L |
| Experiment · accessibility | **Traverse one investigation on a compact laptop** with keyboard and zoom. Record focus and clipped columns. Coordinate with issue #3511. | L |
| Experiment · production | **Explain partial archive coverage at query time.** Show requested and retained intervals for one backfill. Reject extrapolating calendar completeness. | M |
| Experiment · power users | **Repeat a scoped read via CLI.** Emit a reproducible query for a permitted selection. Reject secrets or implicit mutations in commands. | L |
| Experiment · design | **Validate numeric comparison precision** across desktop and browser with a sub-cent pair. Prefer one formatting convention and existing tokens. Reject blanket rounding that hides a change. | L |

## Release sequence and evidence gaps

**Now** complete proposal 1 with a scoped endpoint fixture and browser interaction. Reuse the current Strategy entry point, table and detail. Exercise field-only changes, missing or ambiguous positions, and unavailable financial units. Verify the old response shape and independent expected values. Level 2 review is warranted by financially consequential interpretation.

**Next** start proposal 2 with a dependency-coverage query over synthetic retained revisions. Produce a read-only path from a correction preview to the affected research run only where both IDs are provable. If the relationship is absent, cost the ingestion-side provenance addition first. Review serialization and old artifact compatibility before introducing it.

**Later** sequence cash contributors and exception population explanations against the actual merged treasury/statement contracts. **Experiment** with personal context restoration and keyboard access before introducing shared persistence. **Preserve** the seven product work areas, scoped server reads, distinction between simulation and execution, and authoritative ledger/report controls.

No user interviews, screen reader sessions, Windows WPF interaction, production provider responses or live trades informed this strategic assessment. Broad UI parity, measured performance, causal attribution and end-to-end readiness across every domain remain open. The PR's validation record is the source for the implemented batch's concrete outcomes.

## Investigation and visualization map

| Surface and status | User and question | Evidence and interaction | Decision enabled |
|---|---|---|---|
| Strategy position diff, selected batch | Researcher · What changed when total P&L stayed flat? | Select two runs, inspect base and target position observations, read separately reported realized and unrealized values | Decide which position warrants a trade-level investigation |
| Strategy position diff, unresolved matches, selected batch | Researcher · Can I compare these values? | Expand a symbol, read the reason and inspect the unpaired observations | Identify missing identity or financial basis before interpreting the change |
| Security Master correction impact, proposed extension | Data steward · Which research used these terms? | Follow a retained correction receipt to an identified input revision and dependent run | Choose a run for reproducibility review |
| Treasury projection contributors, proposed extension | Treasury manager · What creates the shortfall on this date? | Select an account, date and currency, inspect opening resources and dated flows | Review obligations and assumptions underlying that day's projection |
| Statement exception comparison, proposed extension | Accountant · Did the break resolve, or did the statement change? | Compare two retained reconciliation populations and inspect the contributing evidence | Distinguish a matched item from one removed from scope |

The selected interaction reuses the Strategy table and keyboard detail pattern. Its financial definition belongs to the scoped run read path. Both the comparison and its inspection are reads. Reopening the browser selection carries no authority to promote a run or place an order. CLI, MCP, WPF and browser responsibilities can continue to differ where their users need different interaction depth.

The captured Chromium detail below uses controlled synthetic HTTP responses. Both runs show total P&L of 40. The selected position exposes the change in its composition.

![Position comparison for SYN. Base realized and unrealized P&L are 10 and 30. Target values are 25 and 15. Both quantities are 4 and both average cost bases are 100.](assets/strategy-position-evidence.png)

For comparison, the reviewed baseline browser was served a synthetic empty diff, reproducing the response shape expected from its summed-P&L predicate. The old backend was inspected in source. This capture verifies how the old client rendered that response.

![Baseline position change table showing zero rows in the synthetic comparison.](assets/strategy-position-evidence-before.png)
