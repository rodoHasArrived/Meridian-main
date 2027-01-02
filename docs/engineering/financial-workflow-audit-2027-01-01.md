# Inspecting retained evidence from opening balances to month close

Reviewed 2027-01-01 and refreshed 2027-01-02. The initial origin/main baseline was `5e0aac67a3fa4e960311f2983a46a8536db45e26`.
The follow-up review includes `a4a112350bef9ae0bb7c0767342d048ecc3624f4` after #5137 (retained research
inputs) and #5135 (CI evidence). Neither changed the month reader, the lock store or the browser path.
The first implementation used `ecb0945c27d3e6a6093a9f1e712e168f6403d3bb`. It includes the migration inventory
in #5140, booked and available cash in #5141, balance snapshot sweeps in #5142, historical coverage
in #5139 and principal paydown terms in #5134. Those five merges did not touch this workflow.

The latest reviewed origin/main is `53c17e75172fceb08ee919cfc1ad38d03cc27fd8`. I compared the 269 changed
paths across 11 merges, including #5136 on tenant reader rollout and #5147 on physical recovery. The changes
to stock prices (#5148), price selection (#5149) and storage measurements (#5143) do not change the
configured-symbol contract. The explicit brokerage capabilities in #5146 do not supply an independent
match between an external account and an opening file. The earlier operator evidence uses synthetic
records from the preceding build. The draft PR distinguishes reruns on the updated branch.
Level 2, synthetic data only.
The review samples high-value paths under W15. It does not certify every screen or provider.
[Opening balances](../operators/account-opening.md#review-and-post) · [Month procedure](../operators/monthly-close.md#inspect-a-locked-month) · [Entity books plan](plans/entity-books-plan.md) · [Close model](../ai/context/accounting-context.md)

## Decision

A controller could see a locked month and totals, but could not inspect what was frozen without an API request.
The workflow now starts from the Close hub or month selector and ends with inspectable retained lines and a
separate route to the current posting. This uses an existing immutable population. It needs no new financial
calculation, approval rule, write permission, export or local copy of the ledger.

The investigation also found a broken symbol lookup in the operating scope bar above the month. The
picker now shares the command palette's configured-symbol reader. A subject can travel to a quotes
investigation. It never changes the population of a whole-book lock or establishes a security ID.

The same problem appeared at the start of the books. The opening used a retained file that an operator
could only inspect by finding it again. Returning to a pinned file could export a different account's lots.
The review now links to the selected file, keeps the active stage and downloads together and links a
confirmed opening to the cash and acquisition journals. Blocked reviews distinguish missing
evidence and provisional amounts from a confirmed opening. The service now refuses an opening
if there is insufficient preparer evidence for either form of attestation. This changes eligibility
for incomplete records. It leaves financial calculations and month-lock policy unchanged.

The alternative with the largest reach is enabling the first lock for books without outside investors. It needs an
authoritative declaration of which controls apply. Inferring an exemption from missing records would silently
weaken close controls. Keep that work in the planned entity-books slice 5b. A book that cannot lock yet cannot
produce new lock evidence here.

## Evidence and scope

- The principal-office charter and roadmap rank reconciled holdings and entity books first. DEC-UI-LANE-004 pauses
  desktop expansion. The review includes the desktop as a consumer. The change keeps the current WPF capabilities and the
  seven existing browser workspaces. Proposed ADR-021 informs the distinction between an operation and verified evidence.
- The baseline [route report](../status/ui-route-wiring-report.md) counted 2,098 mappings, 1,198 referenced
  and 673 potentially actionable. These are scanner categories. For example, the report misses the real
  `AccountBondTools → bond-workflow.api.ts` risk calculation and reopen paths. Conversely it credits MCP
  with the close snapshot, but `LedgerApiClient.ReadPeriodAsync` accepts only journal entries, trial balance
  and running balance. Neither route strings nor a feature flag prove a usable journey.
- Reviewed the month checklist in #5127 and the merge history of #5128 (research retention), #5125 (execution
  replay and optimization) and #5126 (backfill revision binding). Active work included #5114 on statement
  trades, #5106 on proposed sales, #5057 on research comparison and #5058 on historical requests. This batch
  leaves those financial rules alone. A later file comparison against #5150 (handoff export), #5151
  (asset and liability inputs), #5152 (general ledger differences) and #5153 (execution costs) found no
  shared files. All four have since merged. The payment precision work in #5151 still requires a
  second retained run ID for comparison (16). The general ledger offset review in #5152 concerns the
  reconciliation investigation. It does not expose the export package manifest (17). #5149 shared the
  generated dependency manifest. #5145 updated the shell, Strategy and browser tests.
- The browser is the lead client. `src/Meridian.Wpf/Views/AccountingConfigurePage.xaml` wires the separate
  audit-chain check through `ViewModels/Accounting/AuditChainIntegrityViewModel.VerifyAsync` and
  `Services/AccountingAuditIntegrityApiClient`. Its amount proof drawer shows a comparative digest.
  Checking the audit chain does not retrieve the close population. `Meridian.Ui.Services` also has
  `WorkstationFiscalYearCloseApiClient`. These findings are based on source review. No interactive
  Windows walkthrough was performed. The draft PR reports Windows test coverage separately.
- `src/Meridian.Application/Commands/LedgerCliCommand.cs` reads a supplied text journal with
  `LedgerTextJournalReportService` for accounts, balance, print and register. It has no session-scoped
  close store. `src/Meridian.Mcp/Tools/LedgerTools.cs` uses the authenticated API client for posted
  reads, policy and completeness explanations. Neither needs a financial write command for this change.
  The compiled CLI produced all four local reports on a synthetic receipt. It rejected an unbalanced
  file and a missing file. The analyst MCP process listed 51 tools. It refused an unconfigured session,
  then read the current posting from the loopback API with a synthetic login. Its close readiness tool
  addresses an account, separate from the whole-book snapshot.
- Configuration matters. The desktop feature catalog in `Meridian.Core/Config/FeatureCapabilityCatalog.cs`
  does not establish ledger readiness. `WorkstationServiceCollectionExtensions.StatementAccounting.cs`
  resolves the month reader from the ledger, account query, statement trades, drafts, workflow, source coverage
  and security resolver. The snapshot store is a separate dependency. Missing services or denied access
  must not become an empty balanced month.
- Production and simulation were reviewed separately. `strategy-run-ledger-screen.tsx` labels run evidence as
  simulated. `settings-owned-provider-credentials.tsx` distinguishes unavailable verification from a verified
  credential. Keep those distinctions. Preserve raw snapshot reads and existing deep links for existing consumers.
  Document ingestion, live trading and production records were excluded.
- Before #5145, Strategy disclosed that the fixture lacked full history. Retry sent another GET and
  kept the four displayed results. The merged fixture now supplies empty history and an empty receipt
  queue for the test book. The updated branch preserves the Strategy library check and drops the temporary
  exception for that 501. The command palette test waits for both debounced searches and supplies empty
  read-only results for the exact keyboard scenario. No production Strategy behavior changed here.
- A synthetic login with market-data access used a real `ConfigStore` containing `ZZAUTO` and `XXTEMP`.
  On the compiled workstation before the lookup fix, entering `ZZA` and retrying sent `?query=ZZA`.
  `SymbolEndpoints.cs` reads `q`, so it echoed an empty query and returned both configured symbols in
  `results`. The picker expected an array and reported a failed search despite HTTP 200. The command
  palette sent `?q=ZZA` and displayed only `ZZAUTO`. Neither path queried a market provider.

- On the opening route, `LedgerEndpoints.AccountOpening.cs` separates an authorized book read from
  posting as a signed-in administrator. `AccountOpeningService.ReadAsync` finds the selected stage by
  tenant and company. The [lot exchange](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs)
  independently requires AdminMaintenance or ManageFundStructure. The link confers neither permission.
  The operator guide skipped **Valuation and period operations**. The generic link to upload lots
  did not preserve the file being reviewed.
- A same-route history probe suggested a stale selection. It was then reproduced in Chromium using
  normal controls. Pin first.csv, open second.csv from the retained list and choose the pin from the
  command palette. The address selected the first file while both the displayed account and downloaded
  CSV belonged to the second. Reloading the address read the correct first file. All files were synthetic.
- A separate test placed an intact retained record at the wrong path in a disposable directory. The
  list counted an unreadable file and the original download returned HTTP 422. Repeating the upload of
  first.csv through the signed-in browser returned second.csv with HTTP 200. Its CSV contained 125 units
  costing 1,650 USD instead of 110 units costing 1,105 USD. This test required the deliberately misplaced
  file. The ordinary pin failure above required no damage to the store.
- The signed-in Tax lots screen displayed 110 units in both columns of a comparison while flagging
  a difference of −0.000000000000001. The JSON and CSV contained the exact lot quantity,
  110.000000000000001. The discrepancy arose when the browser converted the token to a number.
  A component test also reproduced an incomplete HTTP 200 that could enable downloads. The real
  store did not return such a partial response during the walkthrough.
- The file list stops at 25 recent records before filtering by the statement date. With 28 synthetic
  files the older first.csv could still be reviewed by ID, but the choices omitted it. A review could
  therefore be ready while the dropdown no longer identified its source. The new response signals
  an incomplete list and includes the verified selection. Availability of a file never establishes that
  its external account number corresponds to the account in the book. The operator must check that match.

### What each investigation found

| Pass | Evidence and decision |
| --- | --- |
| A · Unexposed services | Compared registered readers with consumers. Duplicate source audits, event coverage and recognition declarations have operator GETs. Combine them with relevant investigations if authorized, without exposing administrative commands. |
| B · Wiring | Followed links from the running Close hub. A documented month entry was missing. The trial balance and posted journal detail were real readers. The scope picker used a different search contract from the palette, confirmed by HTTP traces. |
| C · Endings | On a locked month the browser stopped at a completion message and totals. Independent download and correction paths still required prior knowledge of journal identity. |
| D · Beginnings | Both the hub with no selected workflow and a verified workflow need a start. Only verified workflow scope supplies a canonical replacement for a legacy period label. |
| E · Presentation | An unconditional completion message could hide the distinction between a retained close event and open current checks. A blocked opening also used a past-tense posting attestation and could show an incomplete cost as zero. |
| F · Readiness | Inspected the month registrations, book membership rules, control contributors and snapshot interface. The compiled browser stopped at Loading Accounting when the overview returned 503. Its ledger services were available. The month now reads independently. |
| G · Continuity | Reloading the general checklist after selecting June returned the July default. A version-specific link now reopens June and refuses a replacement lock. Finding 18 traces navigation and CSV contents through a real palette pin. |
| H · Domain boundaries | Traced the same snapshot into `LedgerReportingAuthoritativeSource.StatementControls.cs`, `FiscalYearClosePlanService.cs`, `PrivateCapitalUnitRegisterPreview.cs` and `LedgerEndpoints.GeneralLedgerExport.cs`. Those consumers keep their own certification, scope and export controls. |
| I · Surfaces | Browser and API own interactive inspection. CLI file analysis, MCP posted reads and maintained WPF clients have distinct contracts. No parity work is implied. |
| J · Refusals | Checked session identity separately from the permission bitset. The server resolves fund ownership, book, period and current version before projection and confirms the lock after projection. |
| K · Explanation | Trace the journal and line IDs, accounting date, recording time, basis, policy and both currency amounts. Never label all non-selected periods as opening balances. |
| L · Compatibility | Preserve the legacy operations anchor, workflow period label, linked posted detail and raw snapshot route. A prior version can still be read through the authorized historical API after reopening. |
| M · Regression gaps | Storage capture tests alone did not prove browser access. Added HTTP, PostgreSQL, component and Chromium scenarios at those boundaries. |
| N · Leverage | Reuse the already retained population and its digest. A per-book query and links unlock inspection without introducing another ledger, balance calculator or financial action. |

## Opportunities at the baseline

Paths below use `screens/`, `components/meridian/` and `lib/` under `src/Meridian.Ui/dashboard/src`.
Endpoint partials are in `src/Meridian.Ui.Shared/Endpoints`. Each row describes what was found in the named
path. API-only means no corresponding supported browser interaction was found in that path. Unverified denotes
a test hypothesis. Effort is small (S), medium (M) or large (L). Upkeep is low (L), medium (M) or
high (H). These are qualitative engineering estimates.

| ID and classification | User outcome, existing evidence and missing step | Workaround | Proposed surface and acceptance test | Financial consequence | Effort / upkeep |
| --- | --- | --- | --- | --- | --- |
| 1 · API-only | Inspect locked journals. `LedgerEndpoints.CloseSnapshots.cs` returns a versioned envelope with nested payload JSON. `accounting-screen.month-close.tsx` stopped at current checks. | Authorized raw GET and decode | Month panel shows exact retained lines, actor, event, digest and version. Reject a stale, foreign or corrupt snapshot. | Separates retained and current amounts | M / M |
| 2 · Disconnected | Start a month review. The guide named Close, while `operations-continuity-screen.tsx` only linked to the broader operations page. | Navigate through Valuation and period operations | Close hub opens the selector even before choosing a workflow. A verified locked workflow opens the canonical month and returns to its original account. With the overview down, permit authorized read-only inspection. | Avoids reviewing another period | S / L |
| 3 · Partially implemented | Investigate a difference. `journal-entry-detail-screen.tsx` accepts posted IDs, but the month had no journal source to carry there. | Locate a journal separately in the ledger | Link from a retained journal using its own period, book and ID. Keep the original open and label the second view as current. | A live correction cannot replace historic evidence | S / L |
| 4 · Limited scope | Identify adjustments outside the selected period. `PostgresLedgerJournalStore.CloseSnapshots.cs` captures book history through cutoff, including overlapping periods. | Inspect every raw record's period ID | Filter by assignment, page and search both populations. A matched line returns the full journal. | Prevents treating all other activity as opening balance | S / L |
| 5 · Partially implemented | Resist stale selections. `MonthClosePanel` aborts obsolete requests but the checklist lacked a version to bind evidence. | Refresh the month separately | Offer a bookmark with the exact version as text and no search filters. Reject reopens during a read, replacement locks, changed hashes across pages and partial responses. | No implicit latest-version substitution | S / L |
| 6 · Intentionally unsupported | Lock a principal-only book. `MonthCloseReadService` identifies private-capital requirements that such a book cannot satisfy. | Soft close only | Implement the approved book classification in the shared decision first. Check both investor and principal-only cases and deny unknown classifications. | Prevents inappropriate exemptions | L / H |
| 7 · Limited scope | Make statement agreement a condition of lock. `StatementAgreementService` informs the page, while the lock does not require that check. | Manually resolve agreement before locking | Consider a versioned shared contributor after policy review. Test a new mismatch between preview and lock. | Stops a lock with unreconciled quantities or cash | L / H |
| 8 · Partially implemented | Resolve failed checks in context. `nextStep` in the month screen sends agreement, journals, trial balance and controls to generic destinations. | Reselect scope | Define per-destination scope contracts. Test two books with the same period label, including legacy workflow labels, and refuse fallback. | Wrong-book investigation risk | M / M |
| 9 · API-only | Find repeated source events. `LedgerEndpoints.SourceEventDuplicateAudit.cs` lists groups for one book with elevated read rights. | Maintenance GET | Offer authorized reviewers a read-only exception list with journal links. A repeated event is a lead, never automatic reversal authority. | Possible duplicate recognition | M / L |
| 10 · API-only | Check economic-event coverage across books. `LedgerEndpoints.EconomicEventCoverage.cs` needs a cutoff and explicit required books for missing-event findings. | Operator constructs GET | Reporting scope picker shows the required set separately from observed books. Missing required book must be visible. | Distinguishes silence from complete recognition | M / M |
| 11 · API-only | Understand which events should post. `LedgerEndpoints.EventRecognition.cs` lists declarations and separately accepts commands. | Authorized API inspection | Read declarations alongside coverage, including policy version and source types. No inference of exemption from absence. | Protects basis-specific completeness | S / M |
| 12 · Limited scope | Explain a book's policy change. `LedgerEndpoints.BookIdentity.cs` retains revisions and `LedgerEndpoints.AccountingPolicyResolution.cs` compares policies. | API history plus MCP policy comparison | Show read-only effective policy and version differences from a journal. Deny comparisons outside the fund. | Makes policy drift investigable | M / M |
| 13 · Limited scope | Trace source omissions. `LedgerEndpoints.Completeness.cs` and `LedgerTools.GetCompletenessAsync` require aggregate and financial account plus optional session. | MCP or HTTP with IDs | Offer scoped drilldown only when identities exist. Test fill, asset and separately permissioned loan populations. | Avoids a misleading all-sources verdict | M / M |
| 14 · Limited scope | Prepare an adjustment. `accounting-screen.period-adjustments.tsx` requires several hand-entered IDs even after investigating a posting. | Copy IDs from the ledger | Select an eligible target and source in context. Validate again on the server and require deliberate draft submission. | Wrong-period reversals | M / H |
| 15 · Limited scope | Reopen risk runs. `account-bond-tools.tsx` can calculate and load by retained ID. `LedgerEndpoints.BondWorkflows.cs` has no equivalent scoped risk list. | Save and re-enter run ID | Add scoped history like `LedgerEndpoints.AssetLiability.cs`. Reopening must preserve the original dates without recalculation. | Reproducible risk assumptions | M / M |
| 16 · Limited scope | Compare two asset-liability runs. `account-asset-liability-panel.tsx` lists history but asks for a second run ID. | Copy ID | Let users select the second retained run from the scoped history. Show changed inputs and reject foreign runs. | Fewer incomparable forecasts | S / L |
| 17 · Limited scope | Inspect an accounting export's provenance. `reporting-screen.general-ledger-export.tsx` tells the user to open the ZIP manifest. | Inspect downloaded manifest | Display the actual manifest identity and report availability with the download. Retain the independent ExportData gate and do not claim the file was saved. | Clear export cutoff and provenance | M / M |
| 18 · Partially implemented | Inspect and export the intended tax lots. `portfolio-tax-lots-screen.tsx` read only the initial file. After pinning A and opening B, the pin showed A in the URL but exported B. `LotExchangeService.cs` also skipped the normal identity check on repeat uploads. `portfolio-tax-lots.view-model.ts` displayed rounded values. `LotExchangeReconciliation.cs` put file IDs in human-readable labels. An opening could lose a file outside the recent 25. | Reload the full address and check the external account. There was no browser recovery for older opening choices. | Link the selected file. Test A → B → pinned A across comparison, tie-out and export. Reject partial or mismatched files, including a different file restored at A's path. Reopen an older choice by link. Keep exact decimal text and verify both file IDs, matching method and source count before showing a comparison. | Wrong-account costs and quantities | M / L |
| 19 · Limited scope | Recover a decision study confirmation. `trading-screen.decision-studies.tsx` resets the review and reports a message. `WorkstationEndpoints.DecisionStudies.cs` consumes a scoped review. | Check orders and approvals manually | Link to attributable status using retained identity when available. Exercise lost-response recovery without resubmitting. | Duplicate execution risk, sensitive review required | L / H |
| 20 · API-only | Review scheduled journal work. `LedgerEndpoints.JournalAutomation.cs` lists monthly schedules separately from run-due and re-arm commands. | Authorized schedule GET | Consider a read-only overdue list in period operations. Prove that opening it cannot run or re-arm anything. | Separates automation from posted results | M / M |
| 21 · Disconnected | Carry a subject from the workstation scope bar to instrument research. `scope-picker.tsx` used the wrong query key and response shape in `market-data.api.ts`. `command-palette.entity-search.ts` understood the service. | Type a known symbol or open quotes through the command palette | Use one configured-symbol client for both. Test selection, cancellation, denial, retry, legacy lists, provider retention and reopening the same whole-book lock. | No accidental change to a symbol, market source or book population | S / L |
| 22 · Partially implemented | Distinguish a draft opening from an actual posting. `AccountOpeningService.cs` used a posted attestation on blocked reviews. `accounting-screen.account-opening.tsx` showed draft subtotals, stopped at a journal count and could keep stale results. Posted positions copied journal quantities into the statement column. | Check blockers and look up posted journals separately | Describe prospective attestation. Withhold unconfirmed totals. Require a consistent receipt and open each posted journal from `PostedAccountOpeningReader.cs`. Test cash, cashless, split-lot, unknown preparer, competing operators, missing receipt and lost access cases. | Avoids false confirmation and unsupported zero balances | M / L |

### Ranking and selection

Relative priority balances reach, existing implementation, financial trust, reuse and effort.
Findings 1–5, 18, 21 and 22 form four complementary groups. For a close, the book, period and version
fix the journal population. For an opening, the selected file and the eventual journal have separate identities.
A subject in the workstation remains separate from a reference filter within that population.

Readiness rates the share of required implementation already present. Trust rates the benefit to financial
interpretation or control. These qualitative ratings compare batches, with financial policy dependencies
called out explicitly.

| Rank and IDs | User value | Readiness | Trust | Reuse | Effort | Reason |
| --- | --- | --- | --- | --- | --- | --- |
| 1 · 1, 4, 5 | High | High | High | High | Medium | A versioned, verified population exists. Reading it eliminates manual decoding and ambiguous period attribution. |
| 2 · 2, 3 | High | High | High | High | Small | Entry, return and the separate posted journal complete the same investigation. |
| 3 · 18, 22 | High | High | High | High | Medium | Normal navigation exported a different account. The existing lot readers, opening receipt and posted journal let the operator verify both ends of the workflow. |
| 4 · 21 | High | High | High | High | Small | The same configured-symbol endpoint already works in the palette. The scope bar should preserve context without silently changing the subject or narrowing a book. |
| 5 · 8 | High | Medium | High | Medium | Medium | Reuse the destinations once each proves it can honor the supplied scope. |
| 6 · 6 | High | Medium | High | Medium | Large | The largest structural blocker for principal books needs a governed declaration of applicability. |
| 7 · 7 | High | Medium | High | High | Large | Policy and concurrency semantics must be decided at the lock boundary. |
| 8 · 10, 11 | Medium | Medium | High | High | Medium | Coverage depends on a declared set of required books, distinct permissions and clear completeness semantics. |

**Next bounded batch.** Carry the selected book, period and account from a failed month check to its
investigation (8). Start with statement agreement and prepared journals. Verify that each destination
recognizes the scope before advertising the link. Test two books with the same month label, an inaccessible
account, stale workflow state and a return to the same checklist. Keep applicability and changes to
lock policy separate until their financial rules are approved.

## What the operator can verify

| Before | After |
| --- | --- |
| In the synthetic June book, **This month is locked** ended with **Nothing is left to do** and 4,120.55 USD on each side. | **Check the month → Inspect lock evidence** shows the retained contribution, exact cash debit and capital credit, currency, rate and event identity. |
| A user needed the period ID and raw snapshot payload to investigate the total. | The hub carries the canonical period. The service reads that exact version, and a reference search preserves the whole journal. |
| A generic completion state did not separate evidence at lock from outstanding checks today. | Current check warnings open the same book and month. A separate tab loads the current posted journal from its own period. |
| In an intermediate build the signed-in browser reached Loading Accounting after an overview 503. It never queried the ledger. | The same profile and unavailable overview allow a read-only month review. Ledger authorization still applies. |
| A symbol search failed even after a successful server response. | The picker reads the returned matches. The operator can select a draft and apply it without changing the provider. |
| A manual month choice lasted only until reload. | A bookmark for June version 3 reloads that lock. When the service reports version 5, the browser asks for a new review without reading any replacement journals. |
| Pinned first.csv reopened the address but displayed SYNTH-2 and exported second.csv. | The pin re-reads first.csv. The displayed account, CSV request, filename and contents identify SYNTH-1's file. |
| Decimal conversion could show 110 in both columns even when the service found a difference. | The file preview and comparisons retain source digits. A browser without decimal token support warns of rounding and offers a CSV check. |
| A blocked opening could say “Posted by a different user” before an accepted statement existed. | A blocked review explains the blockers, withholds unconfirmed amounts and supplies no posting receipt. A ready preview explains the possible attestation. |
| A retained file could fall outside the 25 recent files. The selection and the statement could also disagree after an error. | The review explains an incomplete list and accepts an older file from its saved address. A failed switch hides the prior choices and preserves the attempted selection for retry. |
| An existing opening could look like the result of a later request. The posted quantity doubled as the statement quantity. | A same-date repeat identifies the existing receipt. The receipt shows only the journal-backed quantity, cost and number of posted lots. A stale confirmation removes the preview and keeps the selection for review. |
| A posted opening showed a journal count. The broker file and the opening journals required separate searches. | A pending opening links to its selected lot file. The posted receipt links to cash or, with zero cash, the first lot. Each linked lot opens its own acquisition, including a part of a split cost. |

**Demonstrated end-to-end with synthetic data.** The baseline and paired browser captures use controlled
HTTP responses in Chromium. `scripts/e2e-month-lock.mjs` exercises keyboard opening, absence, permission
denial, retry, current posting, applying a subject, reload and a changed lock. It checks the expanded panel with axe and layout at four workstation
widths. Run it with the [dashboard instructions](../../src/Meridian.Ui/dashboard/README.md).

A second controlled browser probe started on an account workflow with period label `2026-06`. Both
entry links included the canonical period ID. Opening the whole-book inspector and returning to Close
restored the label, account, book and workflow version and fetched the workflow again. Another probe used
43 journals in the selected period and two in other periods. It traversed three pages, went back, searched
by instrument, verified both sides of the matched journal and followed a different period's posted link.

A manager probe supplied a legacy June label without a canonical period and a July default. The first version
offered a July soft close after a warning. The corrected view withholds preparation until an explicit choice
reloads the selected July ID. No save was attempted. This protects the operator's selection. The existing
server-side permissions and posting controls remain authoritative.

A separate loopback test used a temporary Kestrel host with the actual ledger routes, PostgreSQL store,
book service and month reader. It supplied synthetic identity, ownership, posting authorities and supporting
account services. A disposable book held a balanced 4,120.55 USD capital receipt and a retained June close.
The browser shell used fixture mode for unrelated services. A test adapter forwarded ledger requests
with session cookies issued by the local login endpoint for two synthetic roles. The browser opened Close,
inspected the lock, searched for an absent ID and the retained ID, and opened the current posting. A reader
without ledger permission received 403. The journal disappeared and the reference survived for an authorized
retry. Restarting the host and reloading the direct link reproduced the stored digest.

A third check served the production bundle from the local workstation host. Chromium submitted the real
login form in two separate profiles. The host served the session, first-run, Accounting and ledger routes.
The broader Accounting response requires strategy and reconciliation services that the test host lacked.
It returned 503 to the reporting analyst. The analyst still reached the permitted ledger month from Close,
inspected both sides, reloaded the bookmark and opened the current posting. The optional posting rule
returned 501 and appeared as unavailable. The restricted profile received 403 on the month and saw
no journals. No browser request wrote to the ledger. These checks cover reading a
retained close. They exclude hosted deployment, live providers and authorization to create a new hard close.

A second migrated schema held 1,001 June journals, 21 May journals and one adjustment dated June 30
assigned to an overlapping period. A signed-in HTTP probe read all 53 pages and searched by five line IDs.
The traversal found 1,023 distinct journals and 2,046 distinct lines. Each functional amount equaled the
retained EUR amount times 1.125 USD per EUR. The selected period alone had 56,419,144.03125 USD on
each side. The probe calculated this independent check with decimals. The browser shows the ledger's
line amounts. The adjustment appeared only under other periods. After the host restarted, all 58 reads
reproduced the digest, population and amounts. In the compiled app Chromium paged both populations,
found the last June receipt by ID and followed the adjustment to its own current posting.

The same sign-in flow exercised the picker against a real configured-symbol search. The analyst selected
the single `ZZAUTO` match by keyboard, applied it, reloaded a pinned lock and retained both the subject
and the whole book. An empty result could be cancelled. The palette opened Quotes for the same subject.
A restricted session received 403 on lookup and retry with no matches exposed. Retry returned keyboard focus
to the field. No quote provider was connected.

Two interaction checks exposed problems after a successful response. First, the four-second route fallback
could take focus from the dialog even though its lock target had already mounted. The shell now observes
the destination across workbench replacement and respects modal focus. Second, applying only a symbol
discarded the expanded journal and its draft filter. Both month routes now retain them. A change of account
still removes the previous evidence and checks access again. Reloading a bookmark clears temporary filters.

The opening check used a fixture workstation shell with authenticated Kestrel responses for the ledger
and file reads. The ledger returned blockers for an absent accepted snapshot and an absent accounting
period. Inspecting first.csv preserved the original account and statement date. The file's 225-byte
CSV matched the staged bytes. The synthetic account query supplied the available date. This check
exercised a blocked review without posting.

A separate compiled workstation session used the real file-backed lot and holdings readers. The tie-out
found 110 units in lots and 110 held, with no comparable holdings cost. The second lot source showed
111 units at 1,120 USD against 110 at 1,105 USD. Pin, Back, Forward and reload restored the source and
comparisons. The CSVs matched the expected files byte for byte. The workbook contained SYNTH-1,
110 units and the 1,105 USD cost. A restricted session received 403 on all three initial reads and both
direct exports. The fixture staged files in an isolated directory. No holding was accepted or changed.

Another signed-in run used Meridian's compiled client, account-opening and lot endpoints, a synthetic
account feed and a disposable PostgreSQL book with an accepted statement and an open period. A browser
fixture supplied the surrounding accounting overview. With 28 files the list reported its limit and
included the selected older file. The restricted role received 403 for opening review, submission,
file detail and both exports. An authorized session received 409 on invalid review tokens and a
missing opening file. File detail returned 400 for a malformed identifier and 404 for a missing
record. These refusals left no opening receipt.

For June 30 the operator inspected the original CSV and returned to the same review. One explicit
submission opened the books on July 1 with 10,895 USD cash and 1,105 USD holdings at cost. The receipt
linked to the cash journal and both acquisition journals. The links showed 100 units costing
1,004.54546 USD in total and 10 costing 100.45454 USD. A new signed-in session retrieved the same
receipt without posting. After the journal store restarted it still reported three journals, 110 units
and exactly 12,000 USD each in debits and credits. The test host could not provide a posting rule
(HTTP 501). This exercise did not establish independent human approval or verify a live custodian.

Two deliberate faults tested recovery. Removing one lot part from a successful review response
withheld the figures and posting action until a fresh read. In a fresh disposable book the server
posted once, then the driver delivered an incomplete response (HTTP 206) to Chromium. The form
preserved the choices, disabled posting and offered Reload opening. That read recovered the recorded
receipt. The log showed one submission and the restarted store confirmed the same balances and counts.

### Completion model for the selected journey

| Check | Implementation and acceptance evidence to inspect | Subject in the operating scope bar | Opening balances and retained tax lots |
| --- | --- | --- | --- |
| Discoverability | Check the month from Period close. Verified locked workflows have a second contextual link. | Operating scope is available above the month. The command palette also searches symbols. | Valuation and period operations links to Opening balances. Portfolio also lists Tax lots. |
| Entry | `PeriodCloseWorkspace` preserves workflow label and canonical period separately. `MonthClosePanel` accepts the explicit lock anchor. | Choose Subject symbol or open the command palette. | Choose Review opening balances. The selected file opens in a separate tab. Pins can reopen the same file. |
| Configuration | Existing month prerequisites plus `IAtomicLedgerPeriodCloseStore`. Missing scope, storage and absent records have distinct recovery guidance. | Reads the configured symbols. Live prices are unnecessary for selection. | PostgreSQL and account, statement, security and period records for an opening. The preview needs the retained file store. |
| Permissions | Session, ledger read permission, tenant, company, retained fund ownership and book scope are checked server-side. Preparation controls also require the overview. | The server requires ViewMarketData. Suggestions confer no other rights. | Ledger read and lot access are independent. AdminMaintenance or ManageFundStructure is needed for lot exchange. Posting requires an administrator session. |
| Inputs | Book and period selection supply version. Optional ID and population filter never change the ledger. | Enter two characters in the picker. Choose a match by mouse or keyboard. | Select book, account, closing date and file. Tie-out and comparison have their own optional targets and matching basis. |
| Validation | Positive version, valid identifiers, nonnegative offset, current hard-close state and verified period boundaries. | Reject a mismatched query or invalid records. Prevent saving or applying a symbol that would be altered. | Match the response to the book, account, date and selected stage. Refuse ambiguous file IDs, mismatched payloads, partial transfers and incomplete receipts. |
| Application | `MonthCloseReadService` supplies version text. `LedgerEndpoints.MonthCloseEvidence` reads the exact version and `MonthCloseEvidence` projects it. | `searchSymbolsQuery` uses `SymbolEndpoints` with the q parameter and reads results or a legacy array. | `AccountOpeningService`, `PostedAccountOpeningReader` and `LotExchangeService` supply the evidence. No new financial writer. |
| Behavior | Uses `JournalAccountingDate.For`, retained policy, source, basis and currency evidence. No browser calculations or posting commands. | Only Apply changes the active scope. Selecting a symbol leaves the provider untouched. | An inspection reads the selected stage. The existing posting service checks the review token and posts cash and lot journals together. |
| Persistence | The PostgreSQL snapshot survives restart. An optional bookmark binds book, period and version. Reopening invalidates that view. No journals or filters are saved in the bookmark. | Uses existing workstation scope storage. No automatic default save. | Retained files and posted journals stay in the existing stores. The original opening tab keeps its selection. A pin stores identifiers and read parameters. |
| Presentation | Exact strings, separate populations, drilldown, full balanced journal even for line matches, explicit missing FX evidence. | Display configured venue and currency when supplied. No invented price or monitored status. | Show external account, date, units, costs, comparison results and missing values. A blocked subtotal cannot stand in for opening capital. A posted receipt reports the journal quantities. |
| Failure | Missing, mismatched, partial, changed and unauthorized responses never become verified totals. | Access refusal and search failure differ from zero matches. Typed input remains. | A denied, missing or changed stage never leaves the previous export active. Incomplete or mismatched comparisons are withheld. Unconfirmed posting results require a reload. |
| Recovery | Retry retains the applied filter. Recheck reloads the month. Changing scope aborts an outstanding read. | Retry focuses the field and issues the same lookup. Cancel keeps the existing scope. | Reopen a file by list or saved link. Reload failed reviews with the attempted account and date. Navigation never resubmits. |
| Downstream | Current posting opens separately. Existing statement certification and general ledger exports continue to apply their own controls. | The palette opens quotes with the symbol. Whole-book evidence still uses its own ledger identifiers. | Inspect the initial journal or a specific lot in its recorded period. The complete opening supplies the original lots to the fill reader. A comparison changes no records. |
| Regression | `LedgerPeriodCloseSnapshotTests.Evidence.cs`, `StatementTradesTests.MonthClose.cs`, browser component tests and `scripts/e2e-month-lock.mjs`. See the draft PR for commands and actual execution results. | `SymbolEndpointTests.cs`, `subject-symbol-search.test.tsx`, scope and palette suites, and the bookmark scenario. | `AccountOpeningTests.cs`, `LotExchangeTests.cs`, opening and lot screen tests, HTTP client tests and `scripts/e2e-retained-lot-file.mjs`. |

The API returns pages of journals. The store still loads and verifies the complete snapshot for each page. Large-book latency
and memory use still need production-scale measurement. A final version read detects reopens during the read. A lock may still change afterward. Check again after
any change. The raw historical endpoint remains available for prior versions. Ordinary workflow links follow
the current lock. Links with `lockVersion` display journals only if that version is still current.
