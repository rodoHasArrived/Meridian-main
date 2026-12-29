# Can a researcher find the difference that mattered?

**Status:** draft
**Owner:** core-team
**Reviewed:** 2026-12-14

Product investigation · 14 December 2026 · `origin/main` at `316eed0dc3ec9a5970f56f9d7bdcf171eb00cbdf` · `codex/product-investigation`

Meridian earns a place alongside a broker and a research notebook when a user can challenge a number, see what evidence survives and decide whether to use it. A single self-hosted installation can serve an investor without a fund or a team with formal accounting responsibilities. The opportunity is to carry the question across these domains without carrying permissions or silently changing the meaning of a number.

## Evidence and scope

The initial clean `work` checkout was at `86a1689f20`. Git fetch advanced the cached main from `b8360e682e`. Main includes execution mode consolidation (#4242), worktree tooling (#4193), agent gates (#4240) and portfolio valuation work (#4231). Of 26 open PRs reviewed, several cover adjacent research, accounting, brokerage and trading flows. None proposed this change to provider evidence. Open issues PRD-101, PRD-106, PRD-205 and DS-4.3 make reliability, research orchestration, automation support and rendered accessibility important verification questions. They do not establish defects in this workflow.

Four parallel source passes provide the capability map, 12 scenario traces, owners, maturity, tests and 28 candidate experiments with acceptance and rejection conditions.

- [Acquire, inspect and correct financial inputs](data.md)
- [Develop, hold and execute investments](investments.md)
- [Account for balances, restrictions and obligations](finance.md)
- [Start, navigate, automate and recover](experience.md)

These are engineering judgments, with no measured frequency, adoption or demand. A new user needs an attainable first read. A frequent user needs to carry scope through repeated reads and a reviewer needs to reproduce the basis. Investment accounting and treasury require separate settlement and book evidence. A developer and a solo maintainer benefit from one projection shared across clients. For designers and accessibility reviewers, a good test is whether a user can find, interpret and leave an exception with the keyboard alone.

The current architecture fits those jobs. ADR 017 keeps a modular monolith. ADR 034 separates effective and recorded terms. ADR 037 gives personal state its own boundary. C# and F# on .NET 10, ASP.NET and the shared contracts support WPF and the React 19, TypeScript, Vite workstation. The seven navigation domains already have relevant entry points. UWP and older collector names are not evidence of additional supported clients. The roadmap registry records W1-DATA-OBS-001 and W8-WPF-PARITY-001. This assessment does not change their status.

## Independent design questions

| Pass | Finding and decision |
|---|---|
| A, B, C · What should persist? | A steward starts with an exception, a researcher with an instrument. Use the same evidence inside both. Keep the dossier URL, table preferences and transient detail separate. Saving just a timestamp would suggest a reproducible historical record that this monitor cannot provide. |
| D, E, J · What does the evidence prove? | The monitor can compare a pair more than once and several fields can differ. It retains trigger time. Neither a provider ranking nor an inferred pair of event timestamps is warranted. A limitation belongs beside the count and in the export scope. |
| F, G · What comparison helps? | Compare counts by hour and classification, then inspect paired values and the threshold in force. A line chart across missing hours would imply continuity. A disagreement rate needs comparable checks by hour, which the daily counter cannot provide. |
| H, I · What needs attention? | Mark the exception start, keep the day visible and disclose the method on demand. Avoid turning a difference into an incident or assigning urgency from a raw count. |
| K, L, M · Can a value cross domains? | Reported cash, retained research inputs and comparable observations each need a dated scope. Carry provenance into analysis. Never substitute current ticker observations for an earlier run's dataset or a cash observation for settlement. |
| N, O · Who can act? | A source discrepancy may warrant rechecking a proposal. It cannot cancel an order, repair a statement or grant a permission. Keep approval, release and external confirmation with their owners. |
| P, Q, R · Which parts should converge? | Use the existing evidence component, quiet ink selection, tabular counts, named controls, familiar tables and typed trigger scope. Reuse the interaction across two callers. Avoid a universal financial comparison engine. |
| S, T · Which surface works best? | Forced UI parity doubles state and keyboard testing. Web-only consolidation loses native workflows. Keep common reads with separate interaction models. Validate native keyboard and scaling before extending desktop. |
| U, V · What if the service changes under us? | Up to 24 buckets and 250 detail rows per response. Abort superseded reads, replace the answer atomically in the view and reject an unconfirmed scope. Different reads can observe different retained populations. |
| W, X · Can scripts use this? | An authorized GET can select the same hour. It needs an echo check, explicit date and local handling for host restart. A scheduled agent cannot turn a quiet read into evidence of clean history. |
| Y, Z, AA · What should disappear or wait? | Investigate retiring the dormant tour and unsupported trend selector. A shared-upstream check for apparently independent corporate-action votes is a stronger experiment than a new alert dashboard. Concentrate maintenance in existing domain owners. |

## Ranked decisions

The order weighs decision consequence, repeat work, reliability of evidence, proximity to usable functionality and ongoing cost. The first is immediately useful in two workflows. The next three address possible financial misinterpretation. Later items have higher dependencies or less certain demand. Costs below give initial effort and recurring maintenance.

1. **Recover earlier provider differences** · Financial investigation, medium / low. The [December 12 review](../provider-investigation-2026-12-12.md) connected the queue and added pair filters. Day-only ranking still hides early evidence. A larger response burdens every reader. A separate timeline loses exception context and introduces new navigation. Select one hour in place, reread through the same permission guard and return. Require the earlier detail to survive 250 higher-ranked rows, preserve daily totals and refuse an ignored query. Reject any reconstruction of expired history.
2. **Separate reported cash and settlement coverage** · Financial clarity, low / low. A treasurer currently sees cuts limited by the reporting screen and must inspect external reporting dates. Make every returned cut reachable, then show oldest and latest dates, currency and independent coverage beside each account-based amount. Reuse TreasuryCashBasis and report rows. A single freshness badge hides omissions. Show missing coverage even for zero, support keyboard selection and clear stale rows when scope changes. Require 2/3 cash and 1/3 settlement in the partial fixture. Defer any cut with unknown basis.
3. **Bind watch verdicts to their evaluated revision** · Governance, medium / low. A manager edits a threshold and may see the last verdict beside a newer rule. Match evaluation revision to the current definition, label older results in history and offer an explicit preview. Hiding history loses evidence. Check a previously clear watch after an edit and a concurrent revision. Require a visible unevaluated state and no automatic run. Stop if revision identity cannot be verified.
4. **Compare replay evidence across selected runs** · Research, medium / medium. The [prior strategy study](../strategy-source-risk-2026-12-12.md) already covers rerunning alternative inputs. Instead of rerunning, let a quant expand a source hash into retained symbol, provider, revision, quality and recorded assumption differences. Read authorized packets independently and keep the successful side if the other is unavailable. Preserve selection on retry. Verify mismatched scope rejection, unknown provenance, and no return attribution. Defer if the packet cannot be bound to a selected run.
5. **Inspect collateral shortfalls in Margin control** · Risk, medium / low. Move from a separate API read to a current counterparty and currency table with server requirement, haircut and breach detail. A trend graph needs history. Reject a synthetic series. Verify two currencies, no netting, empty and forbidden states, and no issuance of a call. Requires tenant review.
6. **Preview interrupted acquisition** · Operational resilience, medium / medium. A scheduler operator can see schedule configuration but needs to infer the restart range. Share the planner with a read-only preview listing skipped occurrences and expanded UTC days. A confirmation after scheduling is too late. Verify missed-window and iteration limits, no checkpoint write and an explicit stale preview after schedule edits. Defer if preview would duplicate scheduling logic.
7. **Align the first operational exception** · Navigation and accessibility, medium / low. Desktop shell and inbox may pick different work. Keep severity separate, select using one priority rule and expose the host explanation where available. A second queue splits attention. Require matching first target for equal severity, keyboard return, and a safe missing-target fallback. Check Narrator and scaling on Windows before retiring either path.

## Delivery contract and evidence

The daily projector orders by alert classification then time. All client-side filters previously ran after the 250-row limit. In the synthetic baseline, 250 later alerts excluded the 13:59:59.1234567 UTC difference. No rearrangement of those rows could recover it. The bounded change below reuses the existing API and monitor. See [operator steps](../../../operators/operator-runbook.md).

| Selected item | Implementation and observable result | Boundary |
|---|---|---|
| Count retained differences before sampling | SourceAgreementProjector.Project → SourceAgreementResponse.Hours → SourceAgreementHours. Ordered sparse counts distinguish alerts from information and preserve ties. | Retained, repeated field differences only. Daily provider summaries and comparison counts stay daily. |
| Investigate the exception hour | QualityComparison marks the UTC start. SourceAgreementEvidence also serves the instrument dossier. DataQualityEndpoints accepts utcHour. An authorized read returns the earlier row, preserving precise time and pair direction. | One UTC hour, inclusive start, exclusive end. The limit still applies inside the hour. No inference about cause, economic equivalence or financial correctness. |
| Recover and return | getSourceAgreement validates scope and counts. Keep pair, field and classification on hour changes, clear on entity change, retry, restore the day and leave via Escape. TableWorkbench receives scoped export context and blocks partial exports. | Fresh reads, no snapshot pin or new personal storage. Old hosts retain daily behavior. Existing desktop defaults are unchanged. |

Level 2 review applies to the shared financial read model. The stable status codes and day request remain supported. No new tables, package versions, events, financial commands, ADR changes or permissions. Roll back the UI before the optional query extension. An older server ignoring an in-flight query must fail the browser scope check. The host can discard records before the comparison tally expires, so the new view says **No retained alerts** when only the count remains.

[Before](before.png) · [After](after.png) · [Selected hour](hour1366.png). These are isolated Chromium renders of the actual quality dialog using a controlled HTTP response, synthetic ABC and the dashboard styles. The fixture does not serve personal saved views. The browser check used keyboard activation and a return action at 1366×768, 1024×680 and 683×384. Narrow viewport testing is only a proxy for scaling. Endpoint tests separately exercise the in-process host. There is no claim of a live feed, full workstation integration, assistive technology certification or a Windows run.

## Sequencing after review

- **Now** · Deliver proposal 2 in Reporting using existing cut contracts. Verify account scope and mixed missing values before adding more cash aggregates. Follow with proposal 3 in Portfolio.
- **Next** · Pair proposal 4 with recorded-versus-inferred assumptions in Strategy. Coordinate with active strategy PRs and test missing or inaccessible inputs. Develop proposal 6 with scheduler ownership and interruption tests.
- **Later** · Add proposal 5 after tenant checks, then link term revisions to impacted research where exact revision pins exist. Require product and financial review for new eligibility, valuation or authorization rules.
- **Experiment** · Trial receipt comparisons and shared upstream detection on a small set of fully identified records. Stop when identifiers cannot support the comparison.
- **Keep** · Preserve existing financial domains, the native workstation, the browser queue, direct read APIs and independent transaction controls. Keep external settlement confirmation and arbitrary notebook execution outside the evidence inspector.
