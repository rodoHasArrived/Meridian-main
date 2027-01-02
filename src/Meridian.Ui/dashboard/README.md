---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-UI-DASHBOARD
path: src/Meridian.Ui/dashboard
status: active
owner_lane: Workstation Shell and UX
last_reviewed: 2027-01-01
---

# src/Meridian.Ui/dashboard

Accounting → Close → Check the month opens the [monthly close review](../../../docs/operators/monthly-close.md#inspect-a-locked-month).
The Close hub passes the canonical ledger period for a locked workflow to `/accounting/workflow#month-lock`.
The read-only inspector uses the selected lock version and keeps the current posted journal in a separate tab.
`AccountingMonthRoute` mounts the ledger review independently of the strategy and reconciliation overview.
The `#month-close` checklist withholds preparation commands until that overview loads. `#month-lock` always
shows just the selected lock and its return links. An unresolved workflow period or a book change requires
a fresh read of the selected period before preparation commands appear.
A bookmark carries only `ledgerBookId`, `periodId` and `lockVersion` on that route. Version digits stay
as text. A changed lock requires explicit review. Existing links without a version follow the current lock.
The lock actor identifies who closed the period. Check the [book approval policy](../../../docs/operators/one-person-approval.md)
and the server's self-attestation labels separately before describing a review as independent.

Run `MERIDIAN_DEV_MODE=fixture-only VITE_MERIDIAN_DEV_MODE=fixture-only npm run dev -- --port 5164 --strictPort`
from this package. In another terminal run `node scripts/e2e-month-lock.mjs 5164` with Playwright Chromium
installed or `MERIDIAN_CHROMIUM_PATH` pointing to a local Chromium. Set `MERIDIAN_EVIDENCE_DIR` to an existing
directory to capture the expanded synthetic journal. The browser test supplies synthetic HTTP responses.
It also checks that applying a suggested subject and reloading a bookmark preserves the book, period
and lock version without filtering the retained journals. Changing only the subject leaves an expanded
journal and draft reference in place. Changing the account, book, period or version resets the review.
`LedgerPeriodCloseSnapshotTests` covers the server, including a PostgreSQL restart scenario when configured.

In [Opening balances](../../../docs/operators/account-opening.md#review-and-post), the link to Tax lots
uses the stage confirmed by the ledger reader. It carries only the retained ID to a separate tab.
For a ready review or a receipt, the client checks the effective date and compares the server's
lot costs, position costs, cash and total in exact decimal text. Missing parts can invalidate a
review even when the source lot count still agrees. Only the service calculates the posting.
On a posted opening, each linked lot uses its own acquisition journal ID in the receipt's period.
The Tax lots route reloads a different stage on navigation and keeps each download tied to that stage.
The review checks the returned file, profile revision and row counts. Quantities and costs keep
their decimal text from the HTTP response. Browsers without JSON source text support display a
rounding warning and point to the CSV. Posted holdings use journal quantities, with the original
statement comparison available during review.
Tie-outs and lot comparisons check the returned source and destination IDs, basis, as-of date and
population against the operator's choices. A retry requests only the comparison.
Run `node scripts/e2e-retained-lot-file.mjs 5164` on the same fixture server to check the opening,
pin one lot file, open another, return through the palette and verify the downloaded CSV contents.
It also checks an older file from a saved link and separate cash and acquisition journals from a posted receipt.
The test uses synthetic HTTP responses and refuses writes on the ledger and lot routes.

Use Accounting → Security Master for duplicate review, file preview, independent batch
decisions and restatement cases. The reference tab on a pool shows its factor history.
The [operator procedure](../../../docs/operators/security-master-repairs-and-evidence.md)
covers failed requests and activation order. Run `node scripts/e2e-security-integrity.mjs`
with Chromium available for desktop browser checks against controlled responses. The script
uses synthetic records and verifies the reviewer link, four batch writes for 500 rows,
factor recovery and the staged identity action at both supported test widths.

The Accounting screen keeps conflict review and chart account setup in their
existing views. `SecurityMasterBulkReview` shows the server's decisions and
`AccountingChartEditor` owns the configuration form. See the [scope and recovery
guide](../../../docs/architecture/modularity-presentation.md).

Strategy Designer uses the shared multiline input for rule source. A submitted order
shows its recorded time in the selected display time zone, including milliseconds.
Missing or invalid times are labeled unavailable. Editing the starting cash still
withdraws proof for the previous request.

The hosted Strategy Designer validates the trend rotation draft before saving.
Changing starting cash clears the prior run evidence. The order list shows
submissions from the saved revision. See [execution semantics](../../../docs/architecture/strategy-builder-integration.md#executable-rules).

## Follow a strategy

Open **Strategy → Strategy library** at `/workstation/strategy/library`. Search or combine
field filters and select a saved definition, Designer draft, registry entry or run history.
For a Builder definition choose the revision, project and experiment in the header. Use
**History** to inspect retained inputs and **Experiments** to inspect the exact attempt
and its lineage. An interactive run uses editor inputs. A saved experiment uses frozen
inputs. Use **Run and record evidence** on matching saved parameters without a benchmark
to request a new Builder history record. The ordinary experiment action keeps results
with the project. **Deploy** shows the technical boundary or opens an existing run's preparation.

The [workspace feature](src/features/strategy-workspace/) owns selection and read models.
The shell provides the existing Builder, deployment and monitoring panels. Legacy links
continue to open the native tools. Keep the portable selector list in
[strategy-investigation.ts](src/lib/strategy-investigation.ts) free of account details,
credentials and notes. Research dates have their own keys to preserve the global period.

Run `npm run dev` and then `npm run verify:strategy-workspace` with Playwright Chromium
available. See the [validation record](../../../docs/engineering/plans/research-execution-validation.md)
for the synthetic boundary and the other workstation checks.

Import the [research project client](src/lib/api/research-projects.api.ts) directly for
[Strategy Builder project operations](../../../docs/engineering/plans/research-execution-modernization.md#workstation-operations).
Reuse a submission UUID after a network failure. Aborting an HTTP request does not cancel
a stored job. Use `cancelResearchAttempt` for that. Read `sourceEvidenceId` separately from
output evidence and keep unknown progress and deployment links nullable.

## Investigate a financial result

Evidence reads for saved Plaid connections, statement reports, retained ledger figures
and correction previews require a direct, uncached response from the authorized API.
Check the configured host and sign-in state after a redirect. An empty response,
a partial response or a development fixture cannot establish that a list is empty.

- **Data → Providers** shows saved Plaid connections, consent and sync evidence. Inspect
  the accounts for one connection. A unique mapped depository account can open bank
  balance review. A link alone provides no assurance about available funds or authority
  to transact. Other connections can still conflict at synchronization.
- **Accounting → Reconciliation → Import statement** can reopen a retained workflow at
  `/accounting/statement-import?statementReport=<workflowId>`. Check the institution,
  period, generation and artifact digests. Follow the scoped cases and close workflow
  separately. A workflow link follows the current comparison. An earlier receipt or
  a link pinned to another run cannot display the replacement as its own. A pending,
  inaccessible or mismatched report cannot certify a close.
- **Reporting → Retained amounts** shows the cash movement components, residual and
  any comparable earlier amounts supplied by the same report. Select a figure to
  inspect its evidence. An unavailable flow or FX amount stays unavailable.
- **Portfolio → Asset detail** lets you inspect the terms behind a published correction.
  Rate repair uses the same evidence at review. Check the effective date, coverage,
  book locks and released reports. Missing, null and zero have distinct meanings.
  Browsers without raw JSON number support flag uncertain numerical precision.
- **Strategy Builder → Studies → Data sources** separates the first close, entry, exit,
  fill and equity differences. The [methodology](../../../docs/engineering/strategy-builder-research-evidence.md#investigating-identical-exits-with-different-risk)
  explains how to save and reopen a comparison.
- **Portfolio → Cash ladder** links daily projected breaches, minima and recoveries
  to contributing flows inside the selected bucket. Use **Show full bucket** to
  restore the wider context. The projection excludes bank cutoff and withdrawal checks.

Related [roadmap items](../../../docs/roadmap/data/roadmap-items.yml) cover connectivity
(`W13-CONNECT-001`), statement onboarding (`W5X-STMT-ONBOARD-001`), ledger proofs
(`W10-PROV-001`) and retained studies (`W6-BTSTUDIO-001`).

Portfolio → Run attribution evidence can compare a selected run's historical month with its
prior month. The date is local to the selected run and resets when the run changes. The service
owns the comparison and may clamp the requested date to the last retained snapshot; the browser
shows the returned window and any partial-period labels. Summary-only runs remain unavailable.
This is run-equity attribution, not an investor return or a ledger balance.
## Lint warning baseline

The reported baseline was 98 warnings. On 2026-12-18, `npm run lint` reported 79 warnings and
zero errors, all from `react-hooks/exhaustive-deps`. The lint command caps warnings at 79 so the
count cannot return to the reported baseline; hook dependencies should be fixed individually and
covered by the affected screen's tests.

Bond opportunity research shows per-candidate quote input coverage and allows explicit retained
market-observation selection for peers. This is not valuation readiness; the shared calculation
validates inputs. See [the bond workflow](../../../docs/operators/bond-workflows.md#compare-quotes-and-supply-market-inputs).

`BrokerStatementCash` loads only for the active statement run's Cash tab. Operators can
filter unresolved differences, inspect native amounts and source identifiers, compare again
create a case from a finding, and reopen earlier investigations. Read-only users see retained reviews. Accounting case
shortcuts stay within the accounting queue. See the [operator procedure](../../../docs/operators/reconciliation-operations.md#broker-cash-against-a-statement).

Trading → Positions offers [decision studies](../../../docs/reference/decision-studies.md#connected-workstations) for the selected account. Changing inputs clears the result and any outstanding confirmation in the browser.

**Import statement → Period batches** supports scoped source inspection, duplicate review,
exact decimal control inputs and publication into reconciliation. The scheduled fetch view
shows retained retry progress. See the [operator procedure](../../../docs/operators/reconciliation-operations.md#reconcile-a-period-from-multiple-deliveries).
Run `node scripts/e2e-financial-batches.mjs` with `MERIDIAN_CHROMIUM_PATH` set to a local
Chromium executable for the synthetic HTTP-edge browser exercise.

The [reconciliation workflow](../../../docs/operators/reconciliation-operations.md#work-an-open-break)
uses scoped case commands for assignment, review and sign-off. The Match page records settlement
groups separately from the original statement evidence. Re-running the automatic matcher returns
a comparison preview, while repairing a quarantined CSV creates the complete run.

Data → Storage assurance distinguishes age previews from automatic writer capacity enforcement.
A capacity receipt displays the host byte limit. An unavailable dependency source blocks both
host checks. See [market-data disposal](../../../docs/architecture/storage-design.md#2a-dependency-aware-market-data-disposal-implemented).

Use `isFinancialValue` and `formatFinancialValue` to consume optional workstation financial
evidence. The caller specifies money or quantity. The formatter preserves the original decimal
digits and never uses a legacy display label to recover an amount.

Phase 0 regression cases run with
`npm --prefix src/Meridian.Ui/dashboard run test -- integrity financial-value use-workstation-data.test`
from the repository root. In fixture mode open `/workstation/portfolio?scenario=integrity.partial`
for the unpriced holding. The other scenarios are `integrity.large`, `integrity.failed`,
`integrity.denied`, `integrity.orders` and `integrity.quality-failed`. The test harness
`installScenario` rejects undeclared requests by default. Its optional `expectedRequests`
checks the method, path, query, order and count. The [integrated browser tests](../../../scripts/dev/phase0/README.md)
exercise all 16 Phase 0 workflows against a production bundle and simulated services.

Trading shows the connected gateway's routing mode and keeps unknown connectivity visible.
It preserves sub-cent execution prices. In the trade journal, filter by **Interrupted** to find
local paper orders that stopped working on restart. Open an order to see its original time,
origin, filled quantity and the interruption record. The simulator never resubmits the balance.
Portfolio withholds a positive risk assessment when
the underlying risk metrics are unavailable. A current loss alone cannot establish drawdown.

Data quality gap and anomaly menus open a read-only provider comparison. The instrument dossier
and this inspector share `SourceAgreementEvidence`, with the existing permissions and personal
table view IDs. The host supplies the UTC-day outcome. Filters cover returned differences only.
See the [operator runbook](../../../docs/operators/operator-runbook.md) for interpretation and recovery.

`AccountBondTools` authors the opt-in combined rate/spread scenario through the existing account
risk API. `AccountBondRiskResult` displays executed assumptions, native-currency covered totals,
rate/spread/interaction effects and unmodeled holdings directly from the server. Legacy results
without analysis metadata remain inspectable. Account/book/date changes cancel and discard the
previous request; the browser does not calculate monetary scenario results. See
[bond stress workflow](../../../docs/operators/bond-workflows.md#compare-simultaneous-rate-and-spread-stress)
and roadmap `W10-STRESS-001`. WPF authoring is sequenced under `W8-WPF-PARITY-001`.

The Margin Control stress workflow can restore all assumptions and optional proposals from a
saved run, explicitly use its frozen baseline for a revision, and compare two saved scenarios.
The source ID and account dates remain inspectable. The comparison component renders server
compatibility reasons and candidate-minus-reference deltas; it calculates no financial results.
Incompatible baselines suppress every delta, unavailable values stay unavailable and model
coverage remains visible. Account/operating-context changes invalidate pending work. See
[the operator procedure and model limits](../../../docs/engineering/plans/retained-margin-scenario-exploration.md).

Shared Security Master schedule detail interfaces live in `src/types/security-master-schedule.ts`.
The root type barrel exports that leaf module directly; `workstation-6.ts` retains its named
compatibility re-export. Each interface still has one declaration and no runtime behavior changes.

The arrangement builder exports the previewed terms as portable JSON. Account asset-liability
analysis accepts the source definition with decimal precision intact, displays projected borrower
payments by component and reopens the retained analysis. See [the methodology](../../../docs/domain/financial-arrangement-builder.md#account-asset-liability-analysis).

In Data → Storage assurance, Quality Watch shows declarative connector health from retained
acquisition receipts. Operators with provider configuration access can inspect the receipt and
revision associated with a signal. These reads do not consume vendor quota.

The options chain explorer retains independent quote/trade/underlying source times, collection and
contract receipt times, and date-only open interest in an accessible per-contract evidence disclosure.
Feed and entitlement labels come from retained observations; indicative data is not presented as OPRA.
Exact timestamp text/nanoseconds stay strings, missing values stay unavailable, and price multiplier,
exercise style, currency and classification remain inspectable. The chain's oldest quote time is
labelled separately from receipt time; component ages are shown at receipt in whole seconds and
the collection is explicitly non-atomic. Failed or incomplete
refresh keeps the prior collection visible with the service's failure explanation. A confirmed-empty
receipt matching the requested symbol, expiration and strike range clears the old chain and shows
the provider's empty returned population; generic 404s cannot establish that outcome. Focused tests:
`options-screen.chain.test.tsx`.

## Portable arrangement evidence

Portfolio → Loan book's financial arrangement builder recalculates the submitted terms, downloads
complete calculated evidence and reopens it through the shared replay endpoint. The download preserves server-issued bytes;
opening a file sends its original JSON text without converting financial numbers in JavaScript.
The inspector displays reproduced principal, interest and fees, component cash flows, capabilities,
methodology identity, source calculation culture and the complete retained terms. Contract diagnostics, calculation warnings,
assumptions and the explicit or default UTC knowledge-cutoff policy remain visible beside the amounts.
Imported definitions remain separate from
the limited authoring form, so explicit schedules, conventions, fixings, calls and revisions cannot
be silently dropped. A changed form cancels stale downloads; switching files cancels stale replay
results. Refused evidence never supplies verified financial amounts. Reproduction establishes
internal consistency, not source authenticity, contractual approval or financial authority.

Accounting's existing posted-period comparison includes **Explain change** for a selected account.
The panel presents server-calculated drivers, exact source entries, unclassified amounts,
arithmetic residual and separate evidence limitations. Source changes invalidate the explanation;
scope changes discard pending reads. Journal links lead to existing amount proof, and JSON export
retains the selected scope, source fingerprint and calculation. The journal investigation retains
a scoped return target with the resolved baseline, cutoff, account and expected population;
returning requires explicit refresh if that population changed. Current amount-proof evaluation
remains distinct from the comparison's historical cutoff. No financial calculation or action
authority moves into the browser. See [posted balance explanations](../../../docs/operators/posted-balance-explanations.md).

The adjacent posted trial-balance detail explicitly labels **Selected-period movement**, excluding
opening balances. Its debit/credit movement label respects the account's normal side; it does not
infer an asset or payable from the amount's sign. Cumulative closing amounts remain in the existing
closing-balance comparison. Missing explanation metadata uses the shared value-state vocabulary.

The synthetic rendered acceptance command is `node scripts/e2e-posted-balance-explanation.mjs`
from this directory. It launches the real Vite app, mocks only the HTTP edge and exercises the
comparison, source inspection, complete export, journal amount proof, pinned return, stale recovery and keyboard
focus at 1440×900 and 1366×768. Set `MERIDIAN_CHROMIUM_PATH` when using a separately installed
Chromium. Server financial/authority expectations are covered independently by
`PostedBalanceExplanationEndpointTests`; browser fixtures do not establish a connected deployment.

In Data → Storage assurance, a low-completeness row opens a read-only drawer with the selected score snapshot and separately loaded detector intervals. The drawer retains symbol and UTC date through retries. A valid empty result reports the limits of currently retained evidence.

## Financial investigation visualizations

The browser provides read-only investigation views alongside existing records and commands:

- Trading audit events support a selected chronological execution trace with explicit object
  relationships, correlation, result limits and retained event detail. Event order does not
  establish causality or service latency. Margin comparisons separate provider excess liquidity
  from shadow maintenance estimates, with independent currency/regime scales.
- Covered Call provides a DTE/delta screening map synchronized with candidate selection and the
  applied chain filters. The returned chain remains a snapshot, not point-in-time backtest data.
  Live Quotes provides a separate displayed-depth illustration for an illustrative order size;
  book coverage and staleness remain explicit and no order is submitted by the illustration.
- Live Quotes takes the selected symbol's quote, trades and order book from one frame of the quote
  stream. It polls every two seconds when a frame carries no detail for that symbol, and when no frame
  has arrived for five seconds: heartbeats alone do not vouch for a price. Pop-out
  panes receive quotes alone and keep polling. `live-quotes-screen.market.ts` builds each market panel
  separately, and `reuseUnchanged` keeps unchanged data identical so memoized panels are not redrawn.
  The quote matrix and watchlist identify delayed feeds even when the response just arrived.
  Quote age measures time since the source timestamp. The dashboard can respond with an older
  quote while the underlying subscription is still unconfirmed.
  Live Quotes preserves pair separators and displays fractional base-asset sizes or contract
  counts when supplied. A fractional quote can have a whole-unit projection of zero.
  Recent trades and the price chart distinguish FINRA reports by the supplied sub-market
  or, when absent, the finer source clock. In Alpaca SIP reports the single-space facility
  code denotes the ADF. A missing facility leaves only the participant. The reporter does
  not identify the execution venue. Select a print to inspect its native ID and source time.
  An amendment can change the ID while retaining the original sequence. When a sequence
  exceeds JavaScript's safe integer range, the API also sends its exact digits as text.
  Session statistics use the observed trades for the displayed trading date. The last sale can
  predate that session. Historical charts apply known corrections and cancellations to stored
  trades. Provider bars can use different populations for prices and volume. For example,
  [Alpaca counts odd lots toward volume](https://docs.alpaca.markets/us/docs/market-data-faq)
  while excluding them from stock minute prices and VWAP.
- Loan Book renders server-supplied principal by contractual maturity quarter and currency, with facility
  drilldown. This display aggregation is not an amortization or cash-repayment forecast. Bond
  analytics visualizes supplied exercise yields, notice dates and per-100 projected payments;
  calculation support and blockers remain server-owned.
- Family Office exposes supplied directed ownership relationships and per-vehicle private-capital
  lifecycle amounts. Legal edges do not imply beneficial exposure, look-through valuation or
  consolidation. Amount comparisons stay within their retained denominations.
- The corporate-action calendar distinguishes ex, record and payable dates. A deadline appears
  only when supplied as a deadline. Tax-parcel investigation uses retained holding days, character,
  economic/recognized results and deferred losses; visualization never reclassifies or settles a
  provisional tax result.

All visual encodings preserve exact source readouts and existing evidence access. Selection is
keyboard accessible; essential values are available without hover. Missing or invalid chart inputs
remain explicit rather than becoming zero. Selections retain their existing scope and URL contracts, and reset or become
unavailable when the selected source no longer exists. No new financial command, calculation
authority, provider dependency or visualization library is introduced.

Focused component tests accompany these views. Run `npm run build`, `npm run typecheck:strict`,
`npm run lint` and the affected component/screen suites from this directory. Browser QA uses
deterministic synthetic fixtures at desktop and smaller-laptop sizes.

The existing Accounting Security Master route opens governed rate-unit repair on demand
(`?rateRepair=queue`): paged live discovery exposes source gaps, compatible evidence cohorts preserve
exact scalar strings, and freeze/stage/submit/review/publish are separate real server commands with
no development fallback. The picker requests summaries alongside discovery. Selecting a batch or
opening its retained link loads evidence and current actions. History navigation cannot apply a late
acknowledgement to another selected batch. Each approval requires inspection of the matching retained impact receipt; server
assignment/version/action refusals remain visible. No AI suggestion or automatic publication is
added. See the [operator procedure](../../../docs/operators/security-master-repairs-and-evidence.md).

The Security Master passport editor requires an explicit fund profile before staging a draft and
freezes it with the draft. It can create a retained impact receipt for the working revision and
shows its books, periods, before/after projections and typed gaps. Approve and Publish stay disabled
until the receipt matching that security, revision and fund has been loaded and inspected. A
displayed identifier does not establish inspection, and the server rechecks canonical and dependency
authority. Server `Impact*` refusals render as an impact-review banner.

The review inbox and passport editor show the restatement decision returned for the published
security and revision. A required restatement stays visible even when the server names no report
packs. An omitted decision is unavailable. Review the affected period in Reporting before taking
any further action. Publishing a correction does not restate a report.

## Cancel-all incident history

Trading → Risk includes account-scoped retained cancel-all history, with recent incident selection
and an exact-ID lookup for older records. Each incident shows all attributed orders, observed fills,
possible remaining quantities, cancellation outcomes, unconfirmed replacements and valuation
coverage. Evidence completion does not imply a fully cancelled book. Broker coverage, interrupted
retention, missing quantities, empty history and unavailable reads remain distinct.

Financial quantities retain the server's exact decimal text; unknown exposure is never zero-filled.
Scope and incident changes abort pending reads and discard late responses. Order observations keep
their timestamps and do not claim current exposure. The panel uses the standard table workbench,
including scoped export context and keyboard-operable observation disclosures. The authoritative
incident API disables development fallback. Focused tests: `trading-screen.cancel-incidents.test.tsx`.

## Asset Detail

Asset Detail separates reference data, holdings/local lots, event evidence, trading parameters,
governed Passport editing, and cash-flow scenarios. The selected tab is URL-backed; the legacy
`tab=details-lots` selects Holdings & Lots. Same-asset form inputs remain mounted across visited
tabs; switching assets resets inputs, aborts supported reads, and rejects stale responses. Search and bounded, clearable recent
history keep the tab and route scope. Security Master links carry the exact security ID.

The Passport tab's editor can also propose a governed historical identifier window
(`security-passport-historical-window.tsx` with its pure view-model): identifier kind, value,
provider, valid from/to, Evidence Vault reference and justification, checked against the same rules
the server applies. Staging it sets the editor's working revision, so Submit, Approve and Publish
carry it through the maker-checker gate; a second proposal waits until that revision is published or
discarded. `npm run e2e:historical-window` (`scripts/e2e-historical-identifier-window.mjs`) drives
this flow end to end in Chromium against the Vite dev server, mocking only the API edge; set
`MERIDIAN_CHROMIUM_PATH` when the installed Chromium does not match the dashboard's Playwright.

A `field` query parameter (`?tab=passport&field=assetSpecificTerms.couponRate`) preselects that term in
the Passport editor. The Security Master exception queue links findings that name one term there
(`security-master-finding-links.ts`: MA001 maturity, MA002 coupon), so "missing coupon" opens the coupon
field ready for a governed edit (review Priority 3).

The Security Master record header lists the snapshot's `validationReport` (`security-validation-issues.tsx`):
each issue, its suggested action, and the same field link for a term the editor can select. Fields it
cannot select are named without a link.

## Browsing the Security Master

A blank search lists every active security by name, optionally one asset class (`SecurityBrowseControls`).
Pages hold 25 rows; one more is requested, so the status line says "Showing the first 25 … There are more"
instead of calling a full page the total. "Load more securities" reads the next page.

## Bond workflow readiness

In Asset Detail → Passport, or in the Accounting Security Master passport, open a fixed or
floating rate bond. Set the economic time and knowledge cutoff in UTC and run the readiness
check. Compare contractual income projection and quoted valuation independently. A dated
fixing can satisfy one check while the other still needs a fresh price. The server supplies
the governing version, reasons, evidence dates and model versions. Changing inputs clears
the assessment. No receipt, trade or journal is created. Class coverage remains separate.

Run `node scripts/e2e-security-bond-readiness.mjs` with Playwright Chromium or
`MERIDIAN_CHROMIUM_PATH` to exercise both the Passport and Events tabs with synthetic API
responses. Optional `MERIDIAN_EVIDENCE_DIR` captures the panels for visual inspection.

## Contract notices and revision usage

`SecurityContractNoticesPanel` reads `GET /api/security-master/contract-notices` when opened and always shows
which dates are covered, which are not, and which call or put schedules could not be read. The list can be
limited to the account in the operating scope; with **Held** selected and no account, it reads nothing and asks for
one. A missed notice deadline stays listed, marked "Notice deadline passed", until its contract date. A schedule
date links to the asset, because the passport editor cannot select a schedule.

`SecurityRevisionUsagePanel` is available in Asset Detail → Events and under the Accounting
Security Master change history. Choose a version or enter a version missing from the list.
The panel reads `GET /api/security-master/{securityId}/revisions/{version}/usage` and keeps
untraced evidence visible alongside the matches. Expand valuation references to compare a
retained calculation with its selected price. Expand posting references to compare lot
openings, relief and journal lines by book, batch, period and journal. A correction can
require review of several uses of the same lot or price. The list never recalculates or posts.

In **Inspect published corrections**, a verified receipt also offers a lookup of its reviewed
canonical version. This current lookup spans the caller’s authorized funds. It appears separately
from the captured impact and cannot change the retained receipt or count as an approval.

## Structured credit factor drift

The Accounting screen's Security Master area mounts `SecurityFactorDriftPanel`
(`security-factor-drift-panel.tsx`, review Priority 5). Opening it reads `GET /api/security-master/factor-drift`
and lists each StructuredCredit factor date where the terms schedule disagrees with a paydown, the current
factor or a recorded observation, with the largest gap and a link to the record's passport. It says when the
scan stopped at its limit, and a load failure implies no drift-free result.

## Coupon and factor correction impact preview

`SecurityImpactPreview` shows `SecurityCashFlowDiff` (`security-cash-flow-diff.tsx`) for a retained impact
receipt (review Priority 4, C3). It reads `GET /api/security-master/impact-previews/{receiptId}/cash-flow-diff`
and shows comparable bond and structured-credit schedules in instrument currency. Inspect the
earlier, same-day and later changes and the first largest cumulative principal difference. Expand
factor differences for observed inputs. Show unchanged dates to audit the full comparison.
Use the unchanged-cash filter to isolate dates whose accrual evidence changed despite equal
interest and principal totals. Expand **Review interest by window** for retained coupon amounts
and earning balances. A missing window differs from zero interest. The factors on each segment
are opening and post-event fractions of original principal. No ownership or posting is inferred.
The footer covers all dates even while filtered.
Payment dates provide no settlement evidence. For an unavailable comparison inspect the reason
and raw calculations, then refresh the preview after resolving missing inputs. An older server
without timing evidence requires an update before this panel will display comparison amounts.

The table pairs interest and principal before and after each correction by payment date.
Accounting decides whether to restate. The preview neither posts nor changes a report.
Retained released-run IDs and current visible report lines have separate sources. The latter
come from `GET /api/security-master/impact-previews/{receiptId}/report-references` under
Reporting and Security Master permissions. They identify a security dependency only.
**Unknown impact** includes missing or conflicting evidence. Never extrapolate this list to
all reports, positions, funds, or lots.

Choose **Start investigation** before reviewing the evidence. Paste independently calculated
changes in the instrument currency, one line per changed date in YYYY-MM-DD, interest, principal
order. **Finish investigation and compare** measures elapsed seconds, including idle time.
Agreement counts dates with both decimal changes equal over the union of supplied and changed
dates, regardless of display filters. Include zero changes for dates with only accrual changes.
Record the receipt ID, elapsed time and agreement before leaving. This session-only check does
not affect approval. A missing comparison has no score.

The synthetic quarterly coupon case pays 625 more per quarter on 1,000,000 face at 5.25%
versus 5%. In the monthly pool case, the October factor changes from 0.874 to 0.861. This
moves 13,000 of principal from January to October and reduces each of the next three
monthly coupons by 65 at 6% on a 30/360 basis. See `SecurityCashFlowReceiptDiffTests` and
`SecurityFactorObservationKnownAtTests` for the independent checks.

## Governed security creation

`SecurityCreateDraftPanel` (`security-create-draft.tsx` with its pure view-model) stages a new security as a
governed creation draft through `POST /api/security-master/workbench/create` (review Priority 3). Term
fields come from the served asset-class schema and are pre-checked with the shared schema-field validator;
the review step shows `buildEconomicSummary` (`security-economic-summary.ts`), a plain-language term
sheet that names each rate's unit, reads spreads in basis points, and flags a rate whose unit the record
does not declare instead of guessing. The Data screen's Security Master coverage card offers "New
security", and a "Master this" proposal can be staged prefilled. The picker comes from the served
asset-class registry: only classes that support schema-driven creation and whose required terms all have a
control (a swap's legs do not). A refusal's structured issues are shown on the fields they name.
"Start a similar security" on a selected record copies its terms (`createDraftFormFromSimilar`). The name,
identifiers, every date, any price and the terms of one contract, holding or deal (contract month, cost basis,
valuations, commitments, notional, address, ownership share, round, tranche) stay blank, and a copied value is marked
until it is edited. Every other recorded term is named under "Not copied", including common terms such as the lot size,
which this form has no field for. A bond's coupon rate brings its unit, shown in its own **Coupon rate unit** control
and staged as `scheduleConventions.couponRateUnit`; the server accepts that only with an issue date and a payment
frequency, so the form asks for both. A number with more digits than JavaScript keeps is sent as its exact text
(`lib/exact-json.ts`). A record defined by an approved profile, or whose terms cannot be interpreted, is refused.
Staging creates nothing canonical: the
draft is submitted, approved (independently under the Institutional profile) and published from the
review inbox.

The Instrument Dossier embeds the same asset panel with path-owned instrument identity. Its
outer tab remains in `tab`; embedded asset tabs use `assetTab` and retain book/account/date scope.
The dossier owns instrument switching and recovery navigation. Delayed reads for an earlier
instrument cannot replace the current panel, and each embedded resource retains its retry path.

The overview exposes retained Passport trust/readiness and source timestamps, and exact-security
Asset Operations book positions. Multiple positions require a choice; quantities and amounts are
not aggregated across accounts/books. Currency, position/source-event identity, and explicit
book/account/date filters must match. Fund-account scope cannot be mapped by this contract and
withholds holdings. Quote snapshots remain symbol-level observations with missing currency
explicit; they do not establish book valuations. Market valuation now comes from the exact-security `market-valuation` endpoint, with position,
book, account, date and economic-state identity/version. It returns exact decimal text, selected
price/receipt evidence, registered-model provenance, freshness and metric-specific blockers.
Unrealized P/L is labelled as an unposted market-value-minus-carrying comparison, not realized,
tax-cost, or total-return P/L. Unit/share positions without a multiplier can use typed quoted
prices; original-face DCF market values retain their dirty-value basis and withhold the comparison
when carrying accrual basis is unknown. Unsupported or stale evidence does not supply amounts.

For a supported positive same-currency fixed-rate bullet bond, the same panel now requires an
explicit **Valuation settlement date** and displays the shared clean, accrued and dirty market
values beside principal carrying, compatible accrued carrying, comparable carrying and the
market-over-book difference. A dirty value is never compared with principal alone as comparable
P/L. Missing measures remain unavailable; zero remains a measured value. Each position retains
its native currency with no nominal combined total. Calculation evidence includes quotation and
settlement basis, the selected receipt and observation revision, accrual dates/day count, declared
rounding and actual accounting contributions. **Retain calculation** pins the preview's selection
receipt and expected calculation identity. **Load retained valuations** and **Reopen** read the
original retained result; later price corrections cannot replace its displayed inputs or amounts.
Scope changes cancel reads, and historical reopening does not substitute the current economic state.
Bond financial-account scope comes from one unambiguous retained Account owner node or account
dimension. Missing, invalid or conflicting ownership withholds valuation. `PrimaryAccountId` is
displayed separately as the carrying GL mapping and never supplies bond financial ownership.
Focused coverage lives in `asset-market-valuation.test.tsx` and `asset-market-valuation.api.test.ts`.
`node scripts/e2e-bond-position-valuation.mjs` drives the real security-detail screen and HTTP
adapters in Chromium using a deterministic synthetic HTTP edge. It exercises the seven USD
acceptance amounts, explicit settlement, receipt-pinned retention, corrected-current versus
original-retained results, missing carrying evidence and responsive layout. Use
`--screenshot-dir <directory>` to retain visual evidence, and `MERIDIAN_CHROMIUM_PATH` when
supplying an installed Chromium executable. This browser check complements the server's
arithmetic, PostgreSQL and restart tests; it does not replace them.

Canonical instrument terms load from `/api/security-master/{securityId}/instrument-terms` in the
overview and Reference data. Complete raw common/asset-specific JSON and schema-guided nested
fields remain inspectable, including schedules and unknown retained fields. Numeric lexemes stay
exact strings; units are displayed only when explicitly declared. Missing, null, invalid and
ambiguous values remain distinct. Terms bind to the loaded economic-definition version; Reload
asset refreshes that identity and clears unsaved form inputs. These read models grant no edit,
valuation approval or posting authority.

Sections load and retry independently, distinguishing empty, unavailable, and HTTP-404 states.
Corporate actions group remaining dates separately from retained lifecycle state; past payment
dates never imply payment/posting. Reference field inspectors compare loaded source, operator
override, and effective panel value with override-set attribution. The local lot worksheet under Holdings and the Security Master detail panel reads the same
browser records per security. Long lots show entry cost including fees. Short lots show gross entry
proceeds less fees. Unit amounts divide each side by its own absolute quantity. Filter the table
by side to inspect contributing entries. Net units can be zero while both sides have open entries.
A manually entered unit price supplies each side's estimated P/L. Missing marks remain unavailable.
These local entries have no account or book scope, matching, borrowing cost, or ledger posting.

Focused tests: `asset-detail-screen`, `asset-detail-events`, `asset-financial-summary`,
`asset-passport-summary`, `asset-switcher`, `asset-market-valuation`, `security-instrument-terms`,
`security-details-tracker`, and Security Master
route-identity regressions in `accounting-screen.test.tsx`.

## Workstation workflows

Reconciliation queues, case inspectors, Today readiness and the Close break list retain the
source decimal precision and declared currency or unit. Exact zero, absent values, unavailable
comparison evidence and multiple measures remain distinct. An explicit null exact companion
does not fall back to a legacy numeric value; legacy numbers beyond safe integer precision are
unavailable without exact text. Conflict reviews compare each measure and unit independently.
External-GL comparison rows consume the invariant
`*Exact` response companions and subtract exact operands; formatted labels are never parsed back
into amounts. Each external-GL side uses its own declared currency, including explicit unknowns;
mixed or undeclared currencies do not produce a common-currency total. The existing
numeric tie-out is withheld with a reason when it cannot represent the exact comparison faithfully.

Attention links carry their source fund account using the shell's record-scope contract, so
remembered scope does not replace the record's account. Replay and promotion links open their
existing Trading sheets; execution-control and broker-reconciliation work items reach their
corresponding Trading surfaces. General diagnostics redirects remain available.

The legacy approval inbox counts and lists only `Submitted` and `ReviewerAssigned`, matching the
server's pending-review definition. `Pending` is an unsubmitted approval. A missing approval feed
is shown as **Not supplied**, a supplied empty queue as zero, and unknown statuses or missing plan
feeds qualify the confirmed count. All supplied close plans contribute. Record links retain their
workflow and approval identity when available; unavailable or historical requested approvals cannot
silently select a different actionable approval. This inbox still depends on the optional `closePlans`
extension; the authoritative approvals workflow remains the live decision surface.

Record identity panels retain internal record IDs in the expandable Technical identity details;
operator identifiers remain visible. Cash Ladder keeps its engine version in Projection details.
Reconciliation case evidence retains exact source, scope, and policy IDs in Evidence identifiers
and groups missing comparison context into one explicit notice. Screenshot readiness checks
exercise the current Match Workbench's retained case evidence.
Financial value groups show missing condition evidence once while keeping each value's condition,
reason and matching Amount passport accessible. Known conditions keep their own labels. Instrument
positions identify their source, and raw case, report-run and mark-policy IDs remain in technical details.

Designer run proof follows the account and complete document, date and evidence request submitted
by the browser. Context changes withhold earlier proof and late responses while retaining unsaved
drafts. This local receipt records the request; retained account ownership and posting permissions
come from server evidence and governance.

`FinancialValue.conditionContextId` links unavailable data conditions to one visible shared
notice in Trial Balance, case comparisons, and instrument positions. Each value keeps its exact
amount, currency/unit, individual reason, and scoped proof control; the focused proof control
references the notice through `aria-describedby`. Other conditions remain visible inline.
An explicit condition context takes precedence over an inherited `FinancialValueConditionGroup`
notice; the inherited context remains a fallback for existing grouped callers. Both paths preserve
the value's own reason and the focused proof control's accessible description.
Primary summaries use business labels while immutable IDs stay in technical disclosures and
continue to drive requests, record identity, and evidence links. Reporting review and income
comparison panels use distinct per-run keys so form updates retain stable review evidence.

In Data → Providers, **View diagnostics** opens the selected provider's evidence. Credential
verification requires permission to manage credentials and a specific owned connection. When
several connections belong to the same provider, choose one before opening its Settings editor.

From an anomaly or coverage row, **Backfill symbol** opens the provider and date-range preview.
Review that scope before running or queuing the job. For a specific gap, the request pins the
gap ID and dashboard revision. An accepted request is pending. A completed backfill still needs
verification. The dashboard lists a bounded set of recent gaps, so a missing row alone cannot
establish recovery. The result and activity entry identify both the target and the outcome.

Data → Backfills previews the historical adapter's quota, observed budget, and expected cost.
The same dialog queues, schedules, or previews a provider administrator-approved equivalent.
Workstation backfill receipts show the submission estimate, waiting states, observed providers,
and execution variance from the shared API. Inspect sessions shows the retained dates for the selected revision. Intraday receipts separately report whether every expected regular-session interval was observed. See [provider backfill operations](../../../docs/operators/provider-backfill-operations.md#workstation-quota-and-receipts).
Native intercompany agreement editors capture structured terms without calculating charges.
Externally reviewed attestations retain the operator and external reviewer separately. The entity
workspace presents advisory obligation monitoring and reviewed legacy coverage corrections or
revocations; close advisories stay outside blockers. See [intercompany controls](../../../docs/operators/intercompany-entity-controls.md).

The Obligation monitor includes the shared lifecycle case queue: explicit tracking, owner assignment,
notes/evidence, awaiting-review/resolved/reopened history and current-versus-retained findings.
Updates pin case and source versions. The guarantee register displays approved legal caps with
measured exposure explicitly unavailable. See
[lifecycle casework](../../../docs/operators/intercompany-entity-controls.md#tracking-agreement-lifecycle-work).

The Providers route also includes on-demand backfill tier/priority controls, a read-only routing
preview, and bounded quota history. The server catalog supplies tier defaults and ceilings.
Choosing a paid tier records the operator's declared subscription.
Numeric priority and Move up provide keyboard alternatives to dragging. Preview accepts symbol,
daily date range and proposed priority/availability without saving or fetching prices; unavailable
vendors, fabricated selections and unverified coverage remain explicit. Quota history distinguishes
an observed throttle from the next provider attempted. Recent events remain process-lifetime
evidence, and daily throttle and rotation totals are retained for seven UTC days.

Each provider detail opens Data quality rules with effective values, deployment defaults, and
retained before/after evidence. Authorized operators can review an edit or reset. A relaxation
requires a reason and confirmation of the affected future jobs. The panel displays saved live
thresholds alongside the startup values while activation is pending.

The provider editor reads the host's effective order for new jobs. Save feedback explains when a
routing change is active and when pacing or tier changes require a restart. The Backfills route
uses the same runtime provider list for ordered schedule preferences, and shows serving-provider
counts and attempt outcomes in the backfill result and schedule history.

Provider Accounting shows saved and running account quotas and request pacing. Paid presets
require a finite Meridian daily cap. Provider activation is read from the host and includes
pending changes, start failures, and restart confirmation on a supervised host. The Alpaca feed
editor verifies the selected account's SIP access before saving a change to SIP.

Settings and Providers share the setting-activation banner. Save receipts distinguish `Live`,
`ReconnectProvider` and `RestartHost`; pending field names remain inspectable until host activation.
No control in these panels edits credentials, deployment tenancy, storage paths, provenance stamps,
IB pacing or live execution. Focused tests use the corresponding `data-screen.*` panel suites and
`settings-change-impact.test.tsx`; browser acceptance uses synthetic responses, never live credentials.

Canonical symbol registry includes an on-demand mapping editor over the shared CRUD and CSV
import routes. Operators can correct provider aliases, inspect retained Compare mismatches and
stage Compare → Canonical independently for IB, Alpaca, Polygon and Yahoo. Promotion requires
review, a recorded reason and explicit acknowledgements that existing archives are not rewritten
and raw/adjusted series remain separate. Active and saved mode are displayed separately; mode
changes require host restart. Authoritative failures disable writes while preserving the draft.
Focused coverage: `data-screen.symbol-mapping-editor.test.tsx` and existing canonical registry tests.

The Data provider workspace includes an on-demand streaming failover editor. It reads authoritative
saved settings, distinguishes unavailable runtime state, and refreshes the active provider after a
committed switch/reset. Settings and rule create/edit/delete use shared guarded API saves and show
the exact saved revision's collector status. The shared Data and Settings activation banner updates
after a save and on refresh and shows saved, applied live, deferred, failed or unknown application.
Operators can inspect the current revision and its matching, active collector evidence. Relaxed rule
thresholds require an audited reason. Focused coverage lives in `data-screen.failover.test.tsx`,
`settings-change-impact.test.tsx`, and the shared `FailoverEndpointTests`.
Deleting a rule also requires an explicit operator reason and retains the removed protection snapshot.

Data-quality watch includes an on-demand Cross-provider tolerances panel
(`data-quality-watch.cross-provider-policy.tsx`, API in `lib/api/cross-provider-tolerance.api.ts`):
bounded tolerances, volume mode, asset-class overrides, a required reason when loosening, audit
history and a preview of what the draft would have flagged over the last 30 days for one symbol,
with its provider-call cost shown first. Preview shows the symbol registry class or base
tolerances when the class is unknown, plus the daily-close and volume thresholds it applied.
See `data-quality-watch.cross-provider-policy.test.tsx` for focused coverage.

## Posted journals and retained input quality

Ledger Explorer counts the posted journals matching the search and all posting lines in those journals.
It offers **Download journal CSV (complete period)** for the selected book period through the shared
`POST /api/ledger/periods/{periodId}/journal-export` route. The download preserves the server artifact;
its complete-period scope is independent of the table's filters. A changed book or period aborts a
pending download, and authorization or storage failures remain visible for retry.

Reconciliation queue labels, accessible descriptions and tolerance details preserve the retained
quantity or monetary unit. Unavailable comparisons do not fall back to a dollar residual.

Strategy run **Replay data sources** shows retained repaired, gap-filled, low-quality and unknown
input warnings with affected-fill counts and expandable source assessments. Missing assessment
coverage remains distinct from an assessed run without warnings. Focused coverage lives in
`PostedJournalCsvButton.test.tsx`, `ledger-journal-export.test.ts` and
`strategy-screen.replay-provenance.test.tsx`; these tests use synthetic responses.

## Fixed-income workflow access

Asset detail and selected bond holdings link to the existing Security Master analytics and
convention-migration workflows. Symbol-only holdings resolve an exact Security Master identity;
ambiguous matches require selection. `securityId`, `tab=evidence` and `bondAction=analytics|migration`
retain the requested action on reload. Explicitly linked instruments control the explorer selection;
an absent row never substitutes the default instrument. Initial action focus is applied once, and
manual record selection updates the link. The explorer's initial automatic selection replaces the
current history entry, so Back leaves Security Master in one step. Subsequent explicit selections
create history entries; Back and Forward restore their exact instruments. Instrument reads disable
development fallback.

Issuer and maturity ladders are browsable before selecting a security. Keyboard-accessible row
actions open authoritative instrument detail. Command search includes analytics, convention
migration, ladders, account forecasts and reviewed close prices. Account oversight is visible in
Reconciliation with account-owned book selection and explicit access/configuration blockers.

Cash-ladder contributions link instruments and Security Master evidence. Their inline inspector
reads the exact Asset Operations projection identity, engine and retained terms version/hash;
unavailable original evidence remains a blocker. Asset Operations and contractual scenario run
identities are distinct. Contractual scenarios expose multiple prepayment intervals, contract-derived
stream selection and separate explicit hypothetical notice dates. Account forecasts already support
dated FX: preparation can reuse a selected retained snapshot's observations, flows and dated FX with
unchanged amounts/evidence, then capture a reviewed linked correction. First-capture preparation
in this account-oversight workflow still requires reviewed source inputs; the separate account/bond
planning workflows below do not assemble that forecast command automatically.

`lib/workstation-features.ts` exports `WORKSTATION_CAPABILITY_TRACES`, mapping the ten fixed-income
capabilities through service, API, client, screen/action, permission and browser acceptance evidence.
Missing seams and input-preparation limits stay explicit; catalog metadata never grants access.
The current journeys below include curve/version management and selection, pricing-source controls,
settlement previews, canonical amortization draft handoff and provider discovery. Remaining work
includes browsable contractual run history, account-oversight first-capture preparation, contextual
factor-paydown launch, account/evidence selectors and supported amortization reversal/FX coverage.
These limits and pending complete-workflow browser acceptance remain in the
[access plan](../../../docs/engineering/plans/bond-capability-expansion.md#existing-capability-access-next-delivery-priority).

Focused validation includes the changed screen/component tests, `fixed-income-capabilities.test.ts`,
and `node scripts/dev/verify-fixed-income-access.mjs` from the repository root against a running Vite
server. Browser evidence uses deterministic synthetic API responses, not live provider certification.

The Data provider-accounting table labels quota usage and remaining capacity with the runtime's
actual unit (weighted credits or requests), and shows declared daily limits and reset policy.
Legacy responses without daily evidence remain unavailable. Capacity does not imply entitlement
to a paid endpoint, and current quota state does not claim retained history.

## Fixed-income and accounting journeys

Security Master exposes **Curves: definitions, pillars and historical versions** before security
search, including an empty master. Operators create immutable definitions, publish multiple dated
pillars, and inspect or compare retained versions with their source, timestamps and content hashes.
Bond Evidence includes yield analysis with an explicit terms version and separate curve valuation
with exact retained Discount and optional Forward:index versions. Curve values and settlement
economics arrive as decimal strings; the browser does not recalculate them.

Portfolio holding inspection links to Asset Detail. Its **Trading Parameters → Prepare bond
settlement** action exposes the existing preparation service for bond acquisitions. Explicit terms,
dates, face, booked factor, clean price, fees, observed cash, retained evidence and distinct accounts
produce a reconciliation review or named blockers. Preparation creates no trade, journal or lot.

An approved loan-interest accounting profile exposes **Accrue interest**: the operator selects the
loan principal profile of the same legal agreement and a window, previews the server-computed
interest with its slices and evidence, and creates the source-book draft bound to that preview's
evidence digest. No rate, principal or amount is entered, and nothing is approved or posted there.

An approved management-fee accounting profile exposes **Accrue fee** (rule `intercompany-fee-v1`):
the operator selects only the window, previews the server's amount, slices (period, basis, declared
fee, fraction, unrounded amount and per-annum day count), direction from the agreement's declared
roles and proposed lines, then creates the source-book draft bound to that preview's evidence digest.
Structured management-fee terms declare **Fixed fee covers** (`fixedFeeBasis`: each schedule period,
or per annum with a declared day count); without it, and for percentage fees, nothing is calculated.
Nothing posts; each side reviews its own books and the counterpart is proposed only after posting.

The journal workbench's **Review statement activity** panel provides scoped classification,
rule simulation, draft preparation and retained decision history. Period close links carry
the same account and ledger period into [statement accounting](../../../docs/operators/statement-accounting.md).

Accounting's journal workbench exposes **Accrual schedules** with reviewed fixed amounts, cadence,
dates, accounts, source evidence, authoritative period preview, occurrence generation and the
retained journal queue. Account-owned and sleeve-owned books accept a reviewed fund-account
identity, checked against retained book membership before configuration. Ledger Explorer exposes
**Canonical lot amortization** using acquisition
policy and retained lot economics, schedule previews and an explicitly reviewed occurrence. Draft
handoff recomputes the preparation fingerprint and enters the existing immutable journal workflow;
the reviewed occurrence is retained on its authoritative position, preserving all journal dimensions.
Independent approval and posting authority remain there. Missing scope, permissions, required
services, closed periods, changed inputs and uncertain writes remain explicit blockers.
The canonical amortization handoff accepts matching acquisition/functional currencies at unit
acquisition FX; unsupported FX lots stop before calculation or retained source/draft writes.

The account oversight **Close prices → Maintain pricing sources** action maintains that exact
account/security's ordered source hierarchy, staleness limits and effective UTC version. Unknown
save outcomes retry the same reviewed command. Existing retained price sets keep their evidence.

Asset Detail and Loan Book cash-flow scenarios support multiple nonoverlapping per-stream
`[start, end)` prepayment assumptions, PSA seasoning and recast policies, plus immutable benchmark
curve pins. Preview, retention, retrieval and replay preserve the exact decimal inputs and manifest.

Security Master's **Discover provider bonds and stage candidate imports** action searches the
configured Alpaca fixed-income provider, exposes missing services or provider failures, and requires
candidate review before staging an identity-only asset-information upload. It does not infer coupon
or maturity terms or create approved security economics. Staging uses the existing retained upload
review path and requires Modify Security Master. Provider evidence is synthetic-verified;
live-provider compatibility remains live-untested.

Workflow tests live beside each feature: `security-curve-workbench`, `security-curve-valuation-panel`,
`bond-settlement-panel`, `accrual-schedule-workbench`, `accounting-screen.canonical-amortization-panel`,
`pricing-source-hierarchy-panel`, `contractual-cash-flow-workbench`, and `bond-discovery-panel`.

Shared `ExactCurveInputs` rows pair a calculation role with a definition and an explicitly selected
immutable version. Changing the curve clears its version; loading, empty and retry states stay
visible. Use these rows only in calculations that consume curves, and validate role semantics in
the owning workflow. Never silently select the latest version. Structured retained-evidence fields
keep identity, source, custody, dates and digest/version separate and labeled. Recurring source
references and reviewed canonical accounting identities have different contracts and must not be
interchanged. Preview edits invalidate prior results; consequential handoffs require review, retain
one command through uncertain outcomes, and expose the exact retained draft rather than a generic
journal destination.

Strategy grid cells, maturity bars and ownership-map nodes include the same displayed text and
word boundaries in their accessible names, retaining coordinates, currency and full record
identity. Margin SVG labels inherit the current foreground in light and dark themes.

Execution notifications retain an accepted stream snapshot when an older snapshot request finishes.
Execution-alert preference loading and save feedback stay bound to the current account and attempt;
account changes and unmounting retire older callbacks. The preference, journal and server-preview
controls use the shared keyboard-focus and target-size contracts. The journal's **Before date**
filter uses an exclusive UTC end boundary, matching the execution summary.

Financial visualization panels extend the existing Loan Book, Bond Analytics, Margin Control,
Trading order inspector, Market Data desk, Family Office, corporate-action inbox and disposal tax
details. React owns SVG/HTML rendering and table/inspector selection; monetary aggregation and
financial decisions remain shared-service responsibilities. The Options tab supports contract
screening and arbitrary listed-option/equity baskets with dated imported broker assessments.
Private-capital observations use the separate `private-capital-records.api.ts` consumer owned by
`src/features/private-capital-lifecycle/` with its panel, view-model and tests; the
issuer-side `private-capital.api.ts` workflow retains its existing call/funding authority.
Authoritative imports have explicit permissions, source evidence, preview/acceptance, correction
history and replay identities. See `docs/operators/financial-visualizations.md` from the repo root
for meaning, entry paths and recovery. Focused tests live beside the panels and API consumers.

Bond details retain the existing analytics panel and add original-face purchase previews,
all-model cash flows, retained quote selection, separate provider and Meridian yields,
partial metric coverage, rate/spread shocks and account-owned saved comparisons. All amounts
come from the shared workflow API; decimal input text is preserved, and edits abort stale
calculations. Purchase/comparison economics use an explicit UTC date and time, captured in
the input for repeatable retries; retained quote selection leaves economic and knowledge
cutoffs unchanged. Settlement and reference screening retain their date-only meaning.
Combined bond screening uses bounded server pages and agency-specific ratings;
reference knowledge-time limitations remain visible. The Security Master overview opens the
screen without a preselected bond, can restore browser-local filters and passes a fixed selection
of canonical IDs and exact cutoffs into bond comparison. Account retention stores the selected
request and researcher-supplied criteria. See [bond workflows](../../../docs/operators/bond-workflows.md).
Retained market observations can be
inspected or imported with source evidence, and capability checks separate configuration,
entitlement and verification evidence.
Portfolio Cash Ladder adds account/book/date income planning, separate native-currency ladders,
collection/watch history, reviewed-staging holdings acceptance and portfolio risk coverage.
Missing opening cash and FX remain explicit. US GAAP income previews read the server-owned
lot and book election; previews, imports and saved comparisons create no journals or payments.
In Bond income, load collection and watch history for the account and ledger book. Select a
coupon to see gross collections, deductions, net receipts, outstanding cash and payment versions.
Use Compare with to check a correction against an earlier snapshot. Enter the version and
allocation IDs from accepted source documents. Advanced JSON import replaces only the selected
arrays. Review the proposed evidence and rationale before confirming. A newer parent blocks
retention and leaves the draft available for comparison. After a lost response, check scoped
history for the run before retrying. Monitoring creates no accounting journal or bank receipt.
Historical performance keeps observed mark/cash changes, model attribution and accounting
income separate, with missing transaction coverage and unexplained residuals visible.
Coupon recognition keeps retry-stable requests and reviewed fingerprints; preparing a canonical
Income source continues through governed review without posting a journal or initiating payment.
Contractual scheduled-principal treatment is offered only after an authoritative GAAP preview
confirms adopted bond-income facts on every lot, and requires a new preparation after selection.
Retained risk scenarios can be reopened with their original calculation context. Performance
transaction imports accept reviewed source identifiers only; coverage is resolved by the server.
Coupon reversals name the posted receipt and correction rationale and follow the same preview
and governed preparation flow, preserving the original journal and receipt.
The retained market-input panel exposes bond-specific OpenFIGI discovery and typed FRED intake
through the shared APIs. Discovery keeps ambiguous candidates unresolved and does not amend
identity; FRED intake derives series units from an independently accepted provider binding and
keeps missing observations and live verification status explicit.
Focused coverage is in the `bond-workflow`, `account-bond-planning` and `bond-income` tests.

The Strategy Run Ledger Explorer supports an inclusive UTC as-of date, retained in its URL and applied to both trial balance and journal. An invalid, empty or repeated date blocks the ledger and downloads until the operator chooses a valid date or Run end. Only successful reads show counts, including a genuine zero. Retry ledger preserves the selection. Downloads require both reads and final-run proof must match the run scope and every row. Historical mode omits the final-run generic proof explorer so final balances and links cannot appear under a historical scope. Accounting package downloads preserve run, date and selected CSV/Excel/Parquet/Arrow format; packages declare missing lot snapshot evidence explicitly.

Accounting's entity and intercompany view uses shared host contracts for authorized entity history,
accounting profiles, source-linked proposals, breaks and versioned consolidation. Each accounting
profile pins a canonical approved legal agreement ID, integer version and payload hash; operators
configure book/account mappings without copying or editing legal terms. Legal authoring and
independent approval remain in Accounting Configure's canonical agreement registry. Financial amounts and
capabilities come from the host. Current draft scope must match the preview before mutation;
loading, stale, blocked and unavailable states remain visible. See
[intercompany operations](../../../docs/operators/intercompany-entity-controls.md).
Guarantee mappings and FX options use shared keyboard-focus and target-size controls; disabled
commands explain their existing blockers. Controlled-close receipt navigation retains the server
response's journal, book, profile and version even when the next request is edited; incomplete
receipt identities provide no journal link. Active FX edits retain their as-of scope until save or
explicit cancel, and pending saves retain the mounted editor.
Floating-rate loan interest (rule `intercompany-accrual-v2`) uses the entity view's Rate fixings
tab: operators load an index and inclusive date range, propose an exact decimal fraction with its
source and justification, and a different person approves or rejects (with a reason) the exact
pending value; read-only operators only inspect values and history. Only approved fixings set
accrual rates; a missing fixing is never inferred and nothing is fetched from a market feed. The
accrual preview's Fixing column shows each slice's index, fixing date, index rate and spread as exact
text (`Fixed` otherwise), and structured Floating loan terms declare a whole-number fixing lag in
business days before each period start. Focused coverage: `accounting-screen.entity-rate-fixings.test.tsx`,
`accounting-screen.entity-interest-accrual.test.tsx` and `intercompany-agreement-editor.test.tsx`.

The Balance confirmation tab (`accounting-screen.entity-confirmations.tsx`) loads one book's
advisory confirmation summary, pins current balances and confirms, disputes or resolves only this
book's side; focused coverage is `accounting-screen.entity-confirmations.test.tsx`. See
[reciprocal balance confirmation](../../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#reciprocal-balance-confirmation).

The interest accrual preview shows a Compounded interest column for rule `intercompany-accrual-v3`; see
[periodic compounding](../../../docs/domain/intercompany-agreements.md#periodic-compounding).

The entity view's Accrual schedules tab lists the selected book's opt-in loan-interest accrual
schedules from `/api/ledger/intercompany/accrual-schedules` (status, version, active-from date,
profiles and event history). Ledger managers propose a schedule from an approved LoanInterest
profile and its same-agreement loan principal profile, approve or reject a proposal, disable an
active schedule (reasons required except to approve) and run an active schedule on demand; the
proposer cannot approve it. A schedule only drafts completed periods ending on or after its approval:
every draft still needs its own journal review, nothing posts, and refused periods are retried on
the next run. Read-only operators see schedules, history and the due-period preview only. Focused
coverage: `accounting-screen.entity-accrual-schedules.test.tsx`.

Settings provider runtime evidence and integration setup components are owned by
`settings-provider-integration.tsx`; the Settings screen composes them without changing routes
or mutation authority. Presentational Settings sections live beside the screen:
`settings-screen.profile-sections.tsx` (profile authentication, system posture, appearance),
`settings-screen.brokerage-sections.tsx` (Alpaca and Robinhood), `settings-screen.diagnostics-section.tsx`,
and `settings-screen.capability-sections.tsx` (runtime and backend capabilities), with shared chips and
tone helpers in `settings-screen.section-primitives.tsx`. The state-heavy sections pair a private
`useSettings<Section>SectionState` hook with their component in `settings-screen.scoped-access-section.tsx`,
`settings-screen.operations-section.tsx`, `settings-screen.asset-profile-section.tsx`, and
`settings-screen.provider-section.tsx`; draft-state shapes shared with the screen live in
`settings-screen.section-state.ts`. The screen keeps shared state, the effects that reconcile it with
incoming props, the mutation-confirmation dialog, and the route-driven section gates. Accounting Security Master selection/search state belongs to
`accounting-screen.security-master.ts`, while schedules, corporate actions, open lots and
instrument-passport projections belong to `accounting-screen.security-projections.ts`.
The Accounting screen composes its larger panels from sibling modules:
`accounting-screen.external-gl-panel.tsx`, `accounting-screen.approvals-workstream.tsx`,
`accounting-screen.case-workbench.tsx`, `accounting-screen.manual-journal-panel.tsx`, and
`accounting-screen.configuration-panel.tsx`, with `accounting-screen.accounting-value.tsx` holding the
shared label/value cell.
`src/lib/api.ts` is the stable import facade for the workstation API client: it re-exports the
transport in `src/lib/api/http-client.ts` and the domain endpoint modules in `src/lib/api/*.api.ts`
without widening the public surface. Import from `@/lib/api`; endpoint modules import the transport
from `@/lib/api/http-client`, never from the facade.
The existing view-model entrypoint re-exports their public contracts for current callers.
The design-system source contract checks the projection owner, those re-exports and the screen's
schedules-view binding together.
The existing four fixed-number and one signed-money formatting ratchet allowances follow their
unchanged declarations into the projections module; aggregate ceilings remain unchanged.
The typography-floor baseline is empty: no source file sets text below 12px, so any new
occurrence fails `node scripts/check-typography-floor.mjs`.
Fund-structure setup transport types live in `lib/api/fund-structure-setup.contracts.ts`, with
`lib/api.ts` retaining its public type exports. Promotion form normalization, keyed evidence validation
and checklist presentation live in `trading-screen.promotion-evidence.ts`; the existing view-model
entrypoint retains its public exports, React gate state and command transport. Payloads, evidence-token
rules and approval semantics are unchanged. Three fixed-number formatting allowances follow their
unchanged checklist declarations; the original aggregate allowance of six remains unchanged.

Order authority presentation lives in `trading-screen.order-authority.ts`: working-order Origin
labels, ticket text for an `OrderResult.authorityDecision` refusal (checkpoint and reason code), and
the manual-entry verdict. When `TradingWorkspaceResponse.manualOrderEntry.available` is false (a live
routing path), the order ticket shows the server's reason up front and disables submission; the
browser never decides live availability itself.

Strategy overview composition lives in `strategy-overview-hub.tsx`; equity-path comparison state,
load results and presentation live in `strategy-screen.equity-paths.view-model.ts` and
`strategy-screen.equity-paths.tsx`. The existing Strategy
view-model entrypoint retains its public exports while both screen entrypoints stay within their
file-size limits. Curve sampling, reported returns and promotion selection behavior are unchanged.

Trading promotion form normalization, keyed evidence parsing and request validation live in
`trading-screen.promotion-evidence.ts`; the existing trading view-model entrypoint re-exports its
public contracts. Gate criteria, retained evidence requirements and command transport are unchanged.
Reference Data probe payload classification lives in `lib/reference-data-probe.ts`; probe
orchestration lives in `lib/api/system-overview.api.ts`, and the `lib/api.ts` facade keeps the
established public type exports.

Entity setup starts blank. Enter the organization, business, fund, legal entity, vehicle, portfolio
and account details from your records. Registration and ownership are optional. A named owner
requires an explicit control-person decision. A blank percentage stays unknown and zero stays zero.
Validate the current draft and review the graph before creating records. Edits invalidate the
preview. The server records the signed-in operator. If creation is unconfirmed, check the existing
records before validating again.

Fund Structure setup contracts live in `lib/api/fund-structure-setup.contracts.ts` and the setup
request functions in `lib/api/fund-structure-setup.api.ts`; `lib/api.ts` re-exports both. Pure order-ticket form,
validation and control-state helpers live in `trading-screen.order-ticket-state.ts`.
`trading-screen.view-model.ts` retains service and hook orchestration and re-exports the public
helpers and types. The extracted declarations and function bodies preserve the existing request
shapes, validation, acknowledgement and status behavior.

The Evidence Workbench's retained-document panel reads shared single-principal declaration,
source-snapshot and receipt endpoints without development fallback. Evidence acknowledgment is
default-off and uses explicit grants, a current declaration, a reason and an exact confirmation.
It leaves document Accept/Reject unchanged. Retained receipts show the preparer disclosure,
source provenance and unassessed current support separately; unknown schemas or decision types
display classification unavailable. Withdrawal preserves history, self-revocation appends a
correction, and uncertain writes retain one command for retry. Focused coverage lives in
`single-principal-attestation-panel.test.tsx`, `single-principal-attestation-api.test.ts` and
`evidence-workbench-screen.view-model.test.tsx`.

Evidence packets and scoped amount Number Passports show the server's separate preparer-evidence
projection with task counts, exact-source/stale/revoked applicability, synthetic or unclassified
provenance, and an explicit boundary against financial approval and Verified Coverage credit.
Unknown projection or receipt versions remain unavailable. Original receipt downloads preserve
the authenticated artifact bytes and check receipt identity without rewriting financial JSON;
permission failures never fall back to fixture data. Reconfirming an offered policy requires an
explicit reason and records a new declaration revision. Focused projection/export coverage lives
in `preparer-attestation-evidence.test.tsx` and the existing attestation API/panel tests.

Native corporate-action cases with a bound accounting book expose a separate cash-dividend
attestation panel. It reads the server's one-USD-book policy and capabilities, keeps declarations,
preparer attestation and posting as explicit reasoned commands, and never posts after an attestation
automatically. Read-only monetary operands and retained eligibility hashes stay server owned.
Enabling the book declaration separately confirms the preview's exact existing receivable/income
accounts and promoted rule binding, requires the server's accounting-role binding capability, and
retains those original operands for command recovery. Withdrawal preserves the retained binding.
Uncertain commands retain one identity in session recovery bound to actor, tenant, company, book
and case; restoration strips any locally injected authority/context fields. Amount passports show
compact native accounting-decision disclosures separately from evidence-task receipts and ordinary
approval, including exact contributing journal identity. Full book entitlement JSON is not exposed
through the amount renderer. Coverage: `cash-dividend-attestation-panel.test.tsx`,
`cash-dividend-attestation-api.test.ts` and `accounting-preparer-attestation.test.tsx`.

Accounting Configure includes a tenant-scoped Intercompany Agreements registry using shared
FundStructure contracts. Operators can save proposals, submit for independent review, inspect exact
approved versions/evidence and retain local input across conflicts. Journal source drill-through
keeps transaction and functional amounts separate and labels agreement coverage as advisory.
Selected-line agreement authoring requires the server's explicit compatible-writer capability;
historical agreement/version references remain visible when that capability is unavailable.
The new-draft control explains registry loading, an open draft, unavailable authority and access
restrictions through the shared button's accessible disabled reason.
Focused coverage: `accounting-screen.intercompany-agreements.test.tsx`, `intercompany-agreement-editor.test.tsx`,
`intercompany-journal-reference.test.tsx`, `intercompany-agreement-journals.test.tsx` and
`intercompany-agreements.api.test.ts`.

Run the focused checks from the repository root:

```bash
cd src/Meridian.Ui/dashboard
npx vitest run src/screens/accounting-screen.intercompany-agreements.test.tsx src/components/accounting/intercompany-agreement-editor.test.tsx src/components/accounting/intercompany-journal-reference.test.tsx src/components/accounting/intercompany-agreement-journals.test.tsx src/lib/api/intercompany-agreements.api.test.ts
```

Floating analytics distinguishes `Select observed fixing` for already-reset coupons from `Select
forward curve` for future resets. The observed-fixing panel verifies and retains exact-date source
evidence, then explicitly selects its immutable receipt for the mounted calculation. Returning keeps
the model, dates, quote receipt or manual amount and cutoff. Existing receipts remain selectable if
the provider is unavailable; a cutoff preceding retention still blocks until deliberately reviewed.

Bond ladder selection loads authoritative Security Master detail even outside current search results
and opens the existing Evidence tab. Return to bond ladder preserves its query, loaded rows and
scroll position. Analytics offers Use retained observation with source, time, freshness, quote status,
clean/dirty quotation and settlement evidence. Calculation submits the immutable receipt identity,
not a copied quote. Blocker actions focus convention review, source selection or rates/fixings while
retaining calculation inputs. Decimal text stays exact through parsing and formatting.
Reference-data probes wait for authoritative selected detail and retain its currency and identifiers
even when the bond is absent from the current search. Loading, failed or mismatched detail issues
no probes with invented selection context. Injected callers without a detail loader can use an exact
search row. Coverage is in `accounting-screen.view-model.test.ts`.

Command search finds these existing fixed-income workflows by task: `bond analytics`, `bond ladder`,
`floating coupons`, `observed fixings` and `rates ingestion` open Security Master. Ladders can be
browsed before selecting a security; selected-bond analytics uses its Evidence tab and reference
probes retain its authoritative identity. `cash-flow scenarios` opens Asset detail;
`coupon income` and `bond maturities` open the portfolio cash ladder. `account oversight`,
`account cash forecast` and `close prices` open Reconciliation casework. `MBS paydown` opens Factor
paydown, and `bond calculation cutover` opens Accounting Configure. These aliases use existing
routes and preserve their permissions and context; they do not assert provider availability or
add support for an unsupported calculation model. Regression coverage is in
`command-palette.view-model.test.ts`.

Integration dry-runs show provider market value, normalized bond consideration and variance together,
with an explicit sample-payment preview for fixed-income conventions. Retained source and derived
normalization remain inspectable side by side.

Trading and Live Quotes send the same exact decimal text for preview and submission.
The gateway declaration controls which stop types Trading can offer. Stop Market uses
`stopPrice` alone. Stop Limit needs both `stopPrice` and `limitPrice`. Incompatible fields
are cleared on type changes. Live Quotes continues to offer Market and Limit only.
Both tickets compare the returned account, instrument and terms with the current draft.
They display the server's exact impact when supported. An unknown position stays unknown.
Tests in `lib/api.execution-integrity.test.ts` and `ExecutionWriteEndpointsTests.OrderTickets.cs`
share wire examples from `tests/fixtures/execution/browser-order-requests.json`.
Pure ticket control and invalid-field projections live beside their wording in
`trading-screen.order-ticket-text.ts`. Definitive order-refusal classification lives in
`api-errors.ts`; the existing `api.ts` facade retains its named export.

The supported USD-equity order flow also requires a current shared-server preview and operator
acknowledgement before submission. Material changes and expiry invalidate the review.
The browser repeats the client order ID and sends the reviewed revision in
`X-Meridian-Preview-Revision`. The server rechecks the evidence and admission.
An unconfirmed outcome holds the submitted account/client identity. **Check journal** shows
progress, lookup failures and nonterminal status. Only a matching terminal outcome releases the
hold and resets the draft. Orders exposes that journal, notifications link to its evidence,
Settings Preferences holds account-scoped execution alerts, and Strategy shows retained run
comparison. These surfaces consume shared services: unknown costs and incomplete comparison remain
explicit, and agreement grants no promotion authority. See
[execution workflows](../../../docs/engineering/execution-workflows.md). Focused browser coverage
lives in `trading-screen.server-preview.test.tsx`, `trading-screen.journal.test.tsx`, and
`lib/notification-center/execution.test.ts`.

Native capital-call previews accept the server's canonical case-normalized call identity while
retaining the reviewed plan hash; a preview for another call is rejected before retention.

Security Master's Schedules tab renders the shared declared call/put outcome, including stable
blocker codes and reasons, evaluation date, retained security version, resolved window count and
notice diagnostics. An absent outcome keeps the undeclared distinction. The same panel shows the
host's effective governance profile, its source and restart latch, edit/review requirements and
ignored configuration. Missing governance evidence is explicit. Put and call/put notice-deadline
rows use operator-facing labels. Focused coverage: `security-master-policy-evidence.test.tsx`.
An independent cash-flow calculation blocker (including `NegativeInterestUnsupported`) stays visible
even when the record's declared exercise dates resolved successfully.

Data overview leads with provider health and scoped retained verification events before backfill
work. A provider card's "Latency" is a reported duration or "Latency not reported", never a
response time; the provider table's "Trust / last good" column (`latencyOrLastGoodText`) falls back
to the last successful or verified time. Verification probes are discrete observations, not uptime;
absent, pending or malformed history is explicit. Backfill coverage cells retain execution state and requested dates without
asserting that every market session is complete. Settings overview is a setup checklist based on
loaded connection and session evidence, with default browser preferences counted as valid.
Shared chart alternatives retain exact source values through the table workbench. Complete server
exports read their authorized source before filtering. Upload and workbook downloads explicitly
export all filtered preview records, with preview-only metadata; they do not claim whole-file coverage.
Account history keeps cash and securities
components separate by currency and source; it does not substitute strategy-run equity or derive
an unprovided account net-equity total.
Close burndown renders only retained canonical workflow snapshots and breaks the line across
missing snapshots or workflow-version gaps. Legacy histories and one-point observations remain
explicit. Metric payloads may carry a version-1 Number Passport reference to the existing
subject-addressed evidence API; missing references remain unverified, and this additive contract
does not grant W10/W11 roadmap acceptance.
Accounting Reconciliation includes an explicit account/book/period three-way comparison of
ledger, OMS and broker evidence. Source timestamps, age at cutoff, coverage failures, cash,
position/basis operands and tolerances stay inspectable; missing values display as unavailable.
Stable break links select the original retained case so its first-seen age and correction workflow
remain available across later comparison runs. Only a server-supported, independently evidenced
fee explanation offers explicit draft preparation. The request retains the frozen comparison,
period version and evidence hash across uncertain retries; the returned draft opens in the existing
journal workbench. Insufficient evidence offers no preparation command, and this surface never
approves or posts an adjustment. Source and comparison provenance remain visible separately from
the workstation's demo status. Configure exposes synthetic-only automatic fill
posting grants: authenticated operators inspect, activate and revoke exact scoped authority against
the current retained policy/mapping. Grant identities survive uncertain responses for inspection
and retry; tenant, company and actor are server-owned. These reads never use development fallback.

Accounting Reconciliation also includes a book receipt queue for coupon, interest and principal.
It reads immutable daily runs from authoritative holdings, accepted projections, retained cash receipts
and posted journals. Only **Run daily check** creates a run and synchronizes linked exceptions;
book and history selection perform reads. Expected, received, posted and remaining amounts retain
their exact decimal strings and individual currencies. Filters expose due, overdue, partial, disputed,
received-but-unposted, reconciled, scheduled and incomplete-evidence states. Source details preserve
earlier terms expectations, split allocations, reversals, owner and aging. Missing provider coverage
remains visible even for an empty queue. Book changes cancel pending UI reads and commands; server
scope and ledger permissions remain authoritative. No development fallback supplies receipt evidence.

Reporting Exports downloads the server's single-snapshot general-ledger ZIP for the selected
book/period with the session's explicit ExportData permission, without rebuilding financial rows in JavaScript. Quant Lab's corporate-action selector
edits the visible executed source with `Backtest.WithCorporateActionMode(...)`; Legacy preserves current automatic stored-action behavior; custom/multiple mode overrides require
explicit source editing. Raw mode's restrictions
are enforced by the engine. The run-ledger link opens the existing Strategy simulation explorer;
it does not claim that a script execution has been retained as a fund journal. Focused integration
coverage is in `accounting-integrations.test.tsx` and `quant-lab-screen.test.tsx`.

In Accounting → Security Master, a failed identifier conflict check shows **Not available**
and keeps the selected record under review. Use **Retry conflicts** in the identifier
conflicts panel. Only a successful check can establish that there are zero open conflicts.

Bond records in Security Master expose calculated analytics and a convention-migration preview
under the existing Evidence detail tab. Operators supply dates and a clean price or annual yield;
the browser displays server-calculated per-100 values, annual-fraction yields, projected payments,
input hashes, operation support, and blockers separately from imported Pricing & Risk fields.
Authoritative reads prohibit development fallback. Changing inputs or security selection clears
prior results and aborts pending requests. Migration preview requires the loaded terms version and
an explicitly selected coupon unit; it compares prior and candidate payments without publishing
terms or changing journals. Staging requires an explicit review justification and submits the
request and opaque fingerprints; displayed financial projections are never round-tripped into a
command. The server recomputes the preview before creating a governed draft. Stale or uncertain
outcomes require inspection and refresh; approval and publishing remain in the existing workflow.
Focused coverage: `bond-analytics.api.test.ts` and `bond-analytics-panel.test.tsx`.

Settings provider runtime evidence includes a side-by-side identifier matching table. Conflicting
CUSIP, ISIN, provider, ticker and internal identifiers require an explicit active security choice
and resolution reason. The server retains the authenticated operator and exact matching hash;
changed evidence requires review again. Source records and all conflicting matches stay visible.
Focused coverage: `provider-identity-evidence.test.tsx`.

The Calculation version selector defaults to v2 and retains explicit v1 replay. Choose v3 for a
typed Floating bond with a named index; the shared service verifies eligibility. V3 shows projected
coupon payments with observed/forecast reset evidence, index/coupon annual fractions, spread in
basis points, retained curve identities, projected-flow yield, and separate DV01/SpreadDv01 units.
Yield is not discount margin. Model changes clear pending/results state; incompatible or missing
inputs remain typed refusals with no metrics, payments or model fallback. See the
[synthetic SOFR walkthrough](../../../docs/engineering/plans/bond-capability-expansion.md#workstation-floating-analytics).

**Data > Provider health > Add provider** opens the connection template catalog. The review shows the settings,
required capabilities, and verification checklist before opening the credential vault. **Manage connection
templates** imports and exports versioned JSON and saves portable settings from an owned connection.
See [provider connection templates](../../Meridian.Ui.Shared/README.md#provider-connection-templates).

Existing provider credential editors require explicit selection of an owned connection. Status,
save, verification and deletion use the same retained connection; account and environment come
from authenticated ownership. Missing or changed ownership blocks changes without provider-wide
fallback. Refresh or session changes clear secret drafts and invalidate delayed responses. This
client increment does not create ownership, migrate legacy secrets or bind host runtime providers.
Family matching uses only the server's explicit provider aliases and preserves each retained
connection's raw identity, tenant, account and environment.
Live/production acknowledgement also recognizes case and surrounding whitespace in retained
environment labels without changing the environment sent to the server.

Accounting → Factor Paydown (`/accounting/factor-paydown`) provides the governed paydown workbench.
Ledger Explorer links to it and to `/accounting/consolidation`, preserving book and period scope. Exact factor text and
existing retained evidence identities go to the shared preparation endpoint; the server supplies
principal, basis relief, realized results and per-lot allocation as exact decimal strings. Creating
a review draft requires an explicit description and confirmation of the preview. The shared draft
adapter rechecks its fingerprint and retains the accounting-event candidate plus its exact journal
workbench draft. The scoped link selects that exact draft for validation and review submission.
Asset-linked drafts remain immutable. The journal lifecycle panel loads authenticated protocol-1
capabilities for the exact draft, book, period, version and authenticated actor; old, absent or
mismatched capabilities keep approval and posting unavailable. Supported decisions require explicit
review and a rationale.
The server retains the real independent approver, candidate fingerprint and receipt bytes; the
browser checks their SHA-256 digest before offering the receipt download. Uncertain outcomes retain
one exact command and UUID in session recovery; session changes and actor mismatches clear prior
operator retry state. Pending posting resumes the server's original command unchanged, even when
the recovery version advances, and blocks all other mutations.
Canonical posted journal links come only from the returned durable posting receipt. Editing, Save,
reversal, rebook and close-lock remain unavailable. The browser submits reviewed decisions to the
shared governed workflow and never calculates financial amounts or roundtrips numeric lot instructions. Book,
period and tab changes discard preparation, stale responses are ignored, and uncertain writes keep
the same reviewed request for retry. Focused tests are in
`accounting-screen.factor-paydown-panel.test.tsx`, `factor-paydown.api.test.ts`,
`accounting-screen.asset-workflow.test.ts` and `asset-accounting-workflow.api.test.ts`.

## Registry-owned headline figures

Workspace `StatStrip` and `MetricCard` accept typed IDs from `lib/kpi-registry.ts`,
not caller-supplied labels or values. Each definition records its owning read model,
computation, applied scope dimensions, and currency rule. `KpiProvider` supplies shared
read models; unavailable owners stay unavailable rather than borrowing a different
workspace's summary. Feature-local, non-headline presentation uses `MetricTile` or
`SnapshotMetricTile`; these are not substitutes for registry-owned workspace KPIs.

`portfolio.open-positions` counts the Portfolio projection's positions on Portfolio
and Today. Live total exposure sums the same holdings' supplied exposure
amounts. Missing or mixed denominations withhold the aggregate; no FX rate, market
value, or missing component is invented. The current Portfolio read model is an
all-holdings projection: retained account/run/symbol URL scope is not claimed as an
applied financial filter. Trading metrics remain owned by the Trading read model.

Portfolio defaults to Live holdings. The source selector reveals retained run records
with their own market-value and record-count definitions; exposure and market value
are distinct measures. Compare position sources is a collapsed disclosure.

Portfolio → **Losses on past market days** (`portfolio-loss-study.tsx`) posts to
`POST /api/portfolio/loss-study` and shows the host's loss figures, their drivers, the worst days and
the provider comparison. Inputs live in the `loss*` query keys, so an address reopens a study; the
shell ignores those keys when deciding whether the page changed. The order ticket links to it in a
new tab with the draft as a trade to try. See the
[operator guide](../../../docs/operators/holdings-loss-study.md).

Portfolio → **What if the market moves** (`portfolio-scenario.tsx`) posts to
`POST /api/portfolio/scenario` and shows the host's change in value, its causes, the price and
volatility grid and the move that reaches a chosen loss. Inputs live in the `scenario*` query keys. It
and the loss study share `hooks/use-addressed-study.ts`, which runs, cancels and reopens a study from the
address. The browser parses text and does no pricing. See the
[operator guide](../../../docs/operators/holdings-scenario.md).

Portfolio → **What could these holdings lose?** (`portfolio-risk-studies.tsx`) shows one of four studies at
a time: the loss study, the period replay, the scenario and trades side by side. The `riskStudy` query key, or a link to a
study's section, says which. Hidden studies keep their inputs and send no request.

`portfolio-kept-studies.tsx` keeps a result and lists, reopens, compares and deletes kept ones, and clears when
the account changes. `portfolio-kept-scenarios.tsx` and `portfolio-kept-replays.tsx` give it their routes and
wording (`/api/portfolio/scenario/records`, `/api/portfolio/period-replay/records`). `portfolio-choices.tsx` posts to
`POST /api/portfolio/scenario/choices`; its rows live as one JSON value in the `choicesInputs` query key,
and an address that cannot be read whole is ignored. See the
[operator guide](../../../docs/operators/holdings-choices.md).

The period replay (`portfolio-period-replay.tsx`) posts to `POST /api/portfolio/period-replay`. Inputs live
in the `replay*` query keys. The loss study's worst days link to it, and it links to the scenario with
each symbol's own move filled in. See the
[operator guide](../../../docs/operators/holdings-period-replay.md).

Portfolio → **Rebalance plan across strategy sleeves** (`portfolio-rebalance-plan.tsx`) posts typed
sleeve targets, holdings, prices, working orders and settled cash to
`POST /api/fund-structure/sleeves/rebalance/preview` and shows the host's netted proposal, what
settled cash covers and the findings to read first. The browser parses text and does no sizing.
Empty cash is sent as unknown, never zero. Loading from the execution account copies outright
equity rows and says what it left out. Settled cash comes only from the broker's own settled figure for
that account and currency; otherwise the field stays empty with a reason. An account with no positions
cannot be matched to a report. The report date stays beside the figure, with a warning when the server calls it stale. The panel has no submit action;
editing any input clears a prepared plan.

Every registered figure also has a fixed population and comparison basis (`KPI_DEFINITIONS`),
mirrored by the shared catalog at `/api/workstation/kpi-definitions`. A strip states one shared
population once ("Covers: …") and mixed populations under each figure, and publishes it as
`data-kpi-population`. Provider health on Today, Data and Settings is the shared cross-screen count;
Data counts its own cards only when the shared count is withheld ("Providers visible to you").
Position tables name their source through `lib/position-source.ts` (`data-position-source`), and
Compare position sources lists symbols that differ between live holdings and the Trading session.
The status bar's Freshness starts from `resolveShellFreshness` (masthead provenance and provider
items); a page can make it worse but never clear it.

A value missing on every row is said once. A `TableWorkbenchColumn` with `hideWhenEmpty` is left
out when no loaded row has a value, and its `emptyNote` is shown once in the toolbar. A single
missing value is "—" with its reason on hover. Panels that read one backend report their load
status (`lib/combined-load-state.ts`), so a shared failure shows one notice with one Retry. Journal
Entry uses this for accrual schedules and recurring journals, below the editor.

Accounting grids follow general-ledger conventions:
- `DenseDataTable`/`TableWorkbench` accept `footerCells` for a sticky totals row keyed by column.
- Accounting dates go through `formatAccountingDate`, so date-only or midnight-UTC values print
  without a time.
- `AccountingValue` keeps figures on one line in the data face.

`StatusBadge` takes its colour from a status-word label (`badgeSeverity`).

Labels use the body face, and the `monospaceCapsLabels` ratchet stops new uppercase-monospace
labels.

Media queries use the breakpoint tiers documented at the end of `styles/index.css` and checked by
`styles/breakpoints.test.ts`.

Navigation and overviews (UX Phase D):

The masthead's **Compact workspace navigation** button switches the desktop rail between
the full page tree and labelled workspace shortcuts. The shortcuts keep the same scoped
destinations and attention counts. Expand the rail to restore the open page groups.
The choice lasts until reload. At 980 CSS pixels or less, use **Open workspace navigation**
to reach the full tree in a drawer. Zooming back restores the desktop choice.
- Expanding Accounting in the sidebar adds one row per group (`railSubItems`). The group's pages
  appear as a secondary menu under the page header (`components/meridian/workspace-section-nav.tsx`,
  built by `buildAccountingSectionNav`), carrying the same fund, book, period and status query.
- The command palette lists pinned and recent pages first (`lib/recent-pages.ts`). They are kept
  in this browser's storage as a per-viewer convenience; every read and write is guarded.
  "Pin {page}" and "Unpin {page}" are palette actions.
- Everyday questions such as "what do I owe" or "where did this number come from" find the page
  that answers them. The phrases live in `lib/workstation-task-words.ts`; their pages are added
  after the direct matches. Record search covers instruments, positions, orders, accounts, strategy
  runs, journals, report runs, reconciliation cases, statement runs and close workflows.
- Ask for confirmation with `requestConfirmation` (`lib/request-confirmation.ts`), never
  `window.confirm`. The shell mounts one `ConfirmationHost`; Cancel has the first focus, and
  Escape or leaving the page answers no. Consequential decisions keep `DecisionReviewDialog`.
- Screens add their own palette actions while mounted through `useScreenPaletteActions`
  (`components/meridian/command-palette.actions.ts`). Today offers bulk Acknowledge and Snooze,
  Reconciliation offers "Assign selected breaks to me", Approvals and Reporting offer refresh.
  Each action opens the screen's existing confirmation or dry run; approval decisions are never
  registered.
- Journal and ledger cells that do not apply (the other side of a single-sided line) are blank,
  not `0` or `$0.00`.
- Close Calendar opens on a month grid (`components/meridian/month-calendar.tsx`); its list is the
  "List view" alternative. Items due before today and not ready read as overdue.
- Charts carry a table alternative marked `data-chart-table`. Close Cockpit's task progress and
  Reconciliation's break aging are shown open. Provider evidence age picks one unit (hours, days or
  months) and lists every provider in use, untimed ones as "No timestamp".
- The provider capability matrix has a Freshness column (Current, Stale or No evidence, with the
  age), joined by provider id from the provider rows (`buildCapabilityFreshnessIndex`).
- The Strategy overview ranks up to five runs by retained Sharpe when they share a documented
  method. Runs without a supported ratio remain visible and unranked. Mixed methods prevent
  ranking. The inspector identifies the method used for each available ratio.
- Run history, linked Portfolio runs and operator readiness keep monetary P&L and fractional
  return separate. The browser renders the exact decimal text supplied with each metric and
  identifies an unknown denomination. Legacy percentage labels and proxy ratios are withheld.
  The full-population CSV labels its return column as a fraction. The browser displays percentages.
  The comparison panel omits monetary differences for conflicting denominations.

Workflow features (UX Phase E):
- `lib/due-urgency.ts` and `components/meridian/due-chip.tsx` turn a due date into urgency in UTC
  calendar days. Today ranks overdue items first and says so in "Why ranked here".
- `lib/since-last-visit.ts` serves "new since you last looked" for `today-queue`, `approvals` and
  `reporting-triage` as well as the break queue; `SinceLastVisitBadge` is shared.
- The triage inbox offers bulk Acknowledge and Snooze: one command per confirmed item, with per-item
  results (`use-operator-triage-inbox.ts`).
- `TableWorkbench` exports as shown (`exportDisplay`, `exportNumberFormat`, `footerExport`) through
  `lib/table-export.ts`; XLSX uses `write-excel-file`, imported only on export.
- Strategy comparison lives in `screens/strategy-screen.comparison*.ts(x)`: up to four runs, a
  tray, and overlaid curves.
- `lib/variance.ts` is the exact-decimal variance rule (matching `PeriodChange` on the server);
  `components/meridian/variance-columns.tsx` adds Prior, Variance and Variance % with materiality
  flags; `components/meridian/period-comparison-panel.tsx` renders any `PeriodComparisonDto`
  (NAV at `/portfolio/nav`, run attribution, cash ladder) from `lib/api/period-comparison.api.ts`.
- `/portfolio/nav` explains the change (`nav-comparison-screen.movement.tsx`) when the fund has exactly
  one legal-entity ledger book. With none or several it says so and links to the unit register.
- Portfolio → Brokerage sync reviews returns by method (`portfolio-screen.return-figures.tsx`) and what
  moved an account's value (`portfolio-screen.value-bridge.tsx`). The server does the arithmetic.
- `cash-forecast-guide.tsx` says which question each of the four cash forecasts answers and links them.
- At `/portfolio/nav` the ledger comparison precedes observed account snapshots and history.
  Choose a prior date or use **Compare from** in ledger history to select an available earlier
  observation. The request uses the last tick of the UTC date. Both windows, the source note,
  partial periods and incompatible comparisons stay visible. Account balances never fill NAV gaps.
  **Show ledger NAV data** and **Show securities exposure data** expose the shared chart tables
  to keyboard users. Missing components or exposures stay unavailable.
- NAV and report review show lifecycle, freshness and completeness separately. A published
  workflow can still have incomplete evidence. A snapshot identifies a review, while amount
  inspection requires an authorized reference matching the retained ledger scope and checkpoint.
- In bank statement delivery history, select a published receipt, choose **Compare revisions**
  and select another published revision for the same account, date and currency, including on
  another page. The read-only comparison shows retained metadata and the exact change in closing
  balance. The receipt contract does not expose authoritative row differences.
- `components/meridian/nav-trend-chart.tsx` shows prior month-ends and the latest as-of date
  returned for ledger NAV and securities exposure. Incomplete exposure series use a table
  with missing amounts marked "Not available". Reporting P&L slices tagged `no-prior` show "—" for Prior and Change.

Rendering (UX Phase F):
- The SVG charts measure their box with `useChartSize` (`components/charts/use-chart-size.ts`) and
  draw at that size, so axis text is never stretched. `components/charts/axis-ticks.ts` spaces time
  ticks at least 72px and value ticks at least 24px apart (`fitValueTicks`), reads ISO dates as
  "Aug '25" (or "Aug 5" within about two months), and sets axis text in the body face with tabular
  figures. `EquityCurve` puts its value axis on the left.
- `historical-chart.tsx` keeps its stretched plot but draws its labels in an HTML layer
  (`components/charts/stretched-chart-labels.tsx`).
- Evidence charts with fewer than `CHART_MIN_CATEGORIES` (3) categories show the figures and a
  sentence instead of bars.
- The workbench inspector shows a fade and a "More below" button, and sets `data-more-below`, while
  it has content beneath its visible area (`components/meridian/use-more-below.ts`). Route focus on
  `#workbench-content` draws no frame around the page.
- `formatRelativeTime` keeps hours to 48h and days to 60d, then reads "since May 8, 2026"; Live
  quotes and the provider capability matrix use it. Reconciliation case dates go through
  `formatAccountingDate`. NAV's prior date and the journal-entry date use `DatePicker`.
- The screenshot harness adds `detail-rail-clipped` (a detail panel hides content with neither its
  own scroll nor the cue) and `chart-label-overlap` (two labels in one chart overlap).
- For the dedicated synthetic shell matrix, start `npm run dev` and run
  `npm run verify:shell -- /tmp/meridian-shell` in another terminal. Set `PORT` to match a
  nonstandard Vite port and `PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH` for system Chromium.
  This separate check enforces at most 180 px to content including padding and at least 560 px
  of working height for routine 1366 × 768 views. It writes screenshots and `geometry.json`.
  Smaller CSS viewports approximate zoom. Native Windows zoom, scaling and assistive technology
  still need platform testing.
- The screenshot harness and `scripts/smoke-workstation.mjs` measure shell geometry (masthead
  height, `#workbench-content` top, workbench scroll-region top and document horizontal overflow)
  against the shared budget in `scripts/shell-geometry.mjs` (unit tests in
  `scripts/shell-geometry.test.mjs`). The budget is report-only until it has been calibrated against a
  browser run (`SHELL_GEOMETRY_BUDGET_ENFORCED`): breaches are recorded in the manifests as
  `budgetBreaches`. Once enforced, a breach is the `shell-geometry` capture issue kind and fails
  the smoke (the smoke can opt in early with `--enforce-shell-geometry`). Misses against the
  routine target (scroll region at or above 180px) are measured only at 1366x768, recorded as
  `targetMisses` and never fail a run. The smoke measures every viewport in
  `SHELL_GEOMETRY_VIEWPORTS`. A capture can override the budget with a `shellGeometry` object in
  `web-screenshot-routes.json`; a page without the shell sets the masthead and workbench limits
  to null.

The holdings table, headline figures and holding detail panel read `lib/holdings-model.ts`.
The portfolio source supplies the signed exact market value with quotation and multiplier
already applied. Mark freshness appears separately. A row needs both a supplied weight
and its basis to display a weight. Currency comes from the three-letter currency field.
Missing figures show a dash with an explanation. The browser cannot infer dollars from a
currency symbol or use simulated study P&L to fill gaps in holdings.

The screenshot harness independently reads `[data-kpi-rendered-value]`, checks it
against the registry display annotation, then compares KPI ID + applied scope across
routes within each scenario (and explicit source revision, when supplied). Both raw
and formatted discrepancies fail the run and remain in `manifest.kpiConsistency`.
Fixtures must be consistent within the same scenario; differing sources need distinct
registry IDs/scopes, not cosmetic labels that hide discrepancies.

The harness also runs `checkHoldingsTotals` per page: where `[data-holdings-table]` shows every
loaded row, the `[data-holding-exposure]` amounts must sum to the table total and to the page's
`portfolio.total-exposure` headline. Conflicts fail the run and remain in
`manifest.holdingsTotals`. Its `article-before-vowel` copy rule flags "a" before a vowel sound;
generated sentences use `withIndefiniteArticle` from `@/lib/format`.

Focused verification: `kpi-registry.test.ts`, `stat-strip.test.tsx`, registry card tests,
Portfolio/Settings suites, and `node --test scripts/dev/capture-web-screenshots.test.mjs
scripts/dev/web-screenshot-scenarios.test.mjs` from the repository root.

## Financial visual evidence

Report-writer chart previews are explicitly labeled **Signed value summary** beside the configured
chart type. They use a symmetric scale around a visible zero baseline; missing, non-numeric and
non-finite observations remain unavailable. Reported values, series labels, warnings and the
underlying grid stay inspectable. The summary does not claim to render the configured chart type.

The retained income comparison adds a baseline → journal → population → methodology → unexplained
→ current waterfall. Exact decimal strings are summed and checked with integer arithmetic before
only bounded drawing coordinates become numbers. Missing, incompatible or inconsistent bridges
withhold the plot. The server residual is included once; unexplained records remain separate, and
nonzero unsupported records cannot produce a reconciled success banner through netting. Each
contribution opens the existing retained-support sheet, preserving URL state and keyboard return.

Open-position exposure and P&L cells retain their original financial strings with small relative
bars. A strict presentation adapter accepts only the source's demonstrated invariant dollar formats
(including grouped values and K/M suffixes). These are rounded display comparisons, not concentration
calculations or an inferred ISO currency. Each column uses its own largest absolute supported value
across all loaded positions before filters, grouped by source currency. Rows without a currency stay
in a separate, explicitly unavailable-currency group; no currency conversion is applied. Unsupported formats retain
the original amount and say Graphic unavailable. Losses extend left of a visible zero marker;
the largest displayed exposures with the shared mark-review assessment receive a textual cue.

Focused coverage: `report-writer-grid-format.test.ts`, `report-writer-chart-preview.test.tsx`,
`income-movement-waterfall.test.ts`, `reporting-income-comparison.test.tsx`,
`position-value-graphic.test.ts`, `position-value-graphic.test.tsx`, and the existing position-control
and Portfolio view-model tests.

## Portfolio Open positions controls

Open positions supports case-insensitive symbol search, exact Side filtering from loaded rows,
and shared-assessment Current/Review required filtering. Filters combine with AND. Symbol, Side,
and Mark readiness headers sort stably; no sort retains source order. Financial strings and totals
are not sorted or recomputed. Counts explicitly describe filtered versus loaded positions.

The toolbar remains available for both no-data and no-matches states. Filtering never changes
holding selection or row identity: a selected holding outside the results retains its evidence and
shows Clear filters, which preserves sorting. Reset controls also removes sorting. The existing
row cap and Show all control remain in place for large result sets.

Controls round-trip through the optional `positionsTable` member of the existing v1
`portfolio-workstation` view envelope. Search updates the URL after 250 ms with replacement;
blur flushes it before Copy link/Save view. Discrete filters and sorts create history entries.
Back/Forward or external navigation cancels pending writes and restores URL controls. Scope,
other query parameters, hash, and existing same-screen envelope fields are preserved. Old or
invalid controls default safely without rewriting the URL on load. Link-budget failures are
explicit, and controls stay applied locally. No new selection persistence is introduced.
Saved layouts accept internal table-state routes beyond 512 characters while retaining the existing
complete-envelope size limit. An invalid or oversized layout reports failure and keeps the save
dialog open; it cannot claim success with an empty route or an unrestorable persisted record.

Focused coverage: `portfolio-positions-table.test.ts`, `use-portfolio-positions-table.test.tsx`,
`portfolio-screen.positions-table.test.tsx`, and existing Portfolio/a11y suites. Brokerage positions
and Trading blotters retain their existing interaction models.

## Shared workstation header

Workspace KPI strips belong on overview routes. Accounting and Trading subroutes start with
their working surface; Settings has no trading or storage metric strip. The masthead keeps
confirmed SEEDED/SAMPLE/SIMULATED provenance visible once, with its explanation and unverified
source recovery in the shared status control.

Use `SectionDescription` only for instructional copy, with a stable `descriptionKey` and an
accessible label. `ScreenLayout` and `WorkspaceSection` opt in using `descriptionKey`; dynamic
financial state, warnings, source evidence, and scope must never use remembered help. The shell
scopes browser-local reading preferences to the session environment, signed-in username and role.
Descriptions show as a line of text on every visit. One operator setting, "Page descriptions"
under Settings > Preferences (`useSectionDescriptionsHidden`), moves all of them behind an
information icon instead; there is no per-section "Hide" link and a description no longer
collapses after it has been seen once. The icon opens with Enter/Space; Escape closes it and
returns focus. Storage failures leave help usable. The setting does not change financial data
or authorization and does not synchronize between browsers.

Workstation-global shortcuts (`lib/keymap.ts`: command palette `Mod+K`, keyboard help `?`) can be
rebound from the keyboard help sheet. Each row offers Change, which captures the next chord through
a window capture-phase listener that stops it reaching the shell's global handler (Esc cancels
instead of closing the sheet), and Reset when overridden; "Reset all to defaults" clears every
override. `setKeyBindingOverride` refuses, with a reason shown in a polite status line, a combo in
use by another global binding (named), Esc/Tab/Enter/Space, browser-owned `Mod+W/T/N/Q/R/L`, and
bare letters, digits and named keys other than F1–F24 (punctuation such as `?` may stay bare).
Overrides persist per browser under `meridian.workstation.keymap.v1`, follow other tabs through
`storage` events, and are decoded defensively: malformed, unknown, default-valued or refused
entries are ignored, while a stored swap of the two bindings is kept. `getGlobalKeyBinding`
returns the effective combo, so the shell and command palette honor overrides without other
changes. Overrides follow the signed-in operator to other browsers through the host preferences
below; they do not reach the WPF desktop.

Operator presentation preferences follow the operator across browsers and machines
(`lib/operator-preferences-sync.ts`, started from `app.tsx` once a non-fixture session is known; its
operator key uses the signed-in username, falling back to the session desk label only without a
named session):
appearance, density, display time zone, the page-descriptions setting and the shortcut overrides are
read from `GET /api/workstation/operator/preferences`. A value the host holds wins and is written to
this browser's store without announcing a change; a value the host lacks keeps this browser's value,
and the merged set is saved back, so the first signed-in visit migrates existing local choices.
Afterwards every operator change saves the whole set (`PUT`, debounced 500 ms). Each preference
writer announces changes through `lib/operator-preference-events.ts`; the theme and density toggles
re-read their store when host values are applied. Host values the browser cannot use (an unknown
appearance or density, a zone missing from its Intl data, refused shortcut combos) are ignored. Once
the host holds a record, missing shortcut overrides mean "none", so a reset in one browser reaches
the others. A failed read (no session, an older host, offline) leaves preferences browser-only and
saves nothing; a failed save keeps the local value and retries with the next change. The sync
publishes its state (`local`, `loading`, `saving`, `synced`, `failed`) through
`lib/operator-preference-events.ts`, and the Appearance and Notifications cards render it with
`screens/settings-screen.preference-sync-status.tsx`: "Saved to your profile" with the save time,
"Saving…", or "Only in this browser" with **Retry now**, which re-reads the host after a failed
read or saves the current set at once after a failed save. Last write wins across browsers. Fixture sessions stay browser-only. The values are display-only.
Settings > Preferences > Notifications (`screens/settings-screen.notification-preferences.tsx`, store
`lib/notification-preferences.ts`) holds the pop-up switch, five notification types (connection,
errors, backfill, data gaps, storage), quiet hours as 24-hour `HH:mm` times in the display time zone
(a window ending earlier than it starts runs past midnight; the end minute is not quiet; equal times
never hold anything), and a test button that says when pop-ups are off or held. The set syncs with
the other preferences. In the browser the switch and quiet hours hold price-alert system pop-ups
(`popUpsAllowed`); triggers still reach the notification center and alert history. The five types
govern the desktop app's toasts.
The host set also carries the WPF desktop's shortcut overrides (`desktopKeyBindings`); the browser
never applies or sends them, and the host keeps them when a browser save leaves them out.

Every workspace overview opens with `PageHeading` (`components/ui/page-heading.tsx`): the page
name, then an optional one-line purpose on its own line, then page actions. Write the purpose as
one sentence in the operator's terms, with no internal vocabulary. The same rule covers every
string the dashboard writes for the operator: say "health", "status" or "readiness" for
"posture"; drop "governed" (or say "approved"/"controlled" where the control matters); say "next
step" or "delivery" for "handoff"; "view" or "summary" for a derived "projection" (a real
forecast keeps the word); "area" for "workstream"; "data" for "read model"; "supporting record
link" for "evidence route". Page names such as "Close Cockpit" are names and stay. Text that
comes from the server, and wording that is sent to the server or stored in audit records, is not
rewritten here. Method notes and chart scaling rules go behind `InfoNote`
(`components/ui/info-note.tsx`), not above the table they explain.

Overview pages follow one order: page heading, headline figures, the page's main list or queue
with its detail panel, then secondary sections collapsed in `TechnicalDetails`. A section is never
a heading with no content. Trading's overview leads with the position book and the order blotter;
readiness checks and session history are collapsed below them.

## Trust, scope and refresh are each stated once

- **Trust.** The masthead owns the environment and the worst open issue. Headline figures carry
  one compact label (`describeCompactProvenance`: data kind, shared as-of time, shared scope); the
  full source sentence is its hover text and spoken form, and each figure's details icon states
  its own source. An unverified figure is marked on the figure (dotted underline, reason on
  hover), not by a sentence under the row; stale figures keep the clock and the word "Stale".
  `OperationalTrustSummary` renders only when the page's own facts differ from the global state
  (pass `showWhenClear` where the row is the only place a page names its source and date).
- **Scope.** The header scope bar is the one scope control. Pages do not restate the scope or
  carry their own scope button. A workspace that works one fund account at a time (Trading)
  gets its account step inside the bar: `ScopeBarAccountPicker`, passed as the bar's
  `accountPicker`, shows while no account is in scope and sets only the fund-account dimension.
  The page itself has no picker; Trading's recovery row points at the bar.
- **Refresh.** The header Refresh is the one refresh button. It reloads the workstation payloads
  and bumps `GlobalRefreshProvider`; a panel that loads its own data subscribes with
  `useOnGlobalRefresh(reload)` instead of rendering a refresh button. A panel shows a local
  "Retry" only inside its error state. An action that starts new verification is named for what
  it does ("Verify credentials", "Run checks again", "Fetch latest prices"), never "Refresh".
  Sub-page panels use `PanelReload` (`components/ui/panel-reload.tsx`): it subscribes to the
  header Refresh and renders one "Retry" only while the panel's last load failed. Two rules for
  the reload a panel hands to it: drive `failed` from a failed load only (not from a failed save
  or command), and never let a header-driven reload discard operator input. Skip the reload while
  a draft, an open editor, a preview under review or a typed reason exists, and keep the last
  loaded data on screen while re-reading. The header is the only control labelled "Refresh".

`TableWorkbench` can opt in to `compactToolbar` on task queues. Search, active filters and match
counts stay visible; Table options discloses Columns, Density, Export and saved-view controls.
Escape closes the options and returns focus. Source errors and command outcomes remain visible.

The notification bell counts unread events, separately from unresolved financial work.
Its operator inbox belongs to the current account scope: changing accounts immediately
withholds old rows and cancels obsolete reads. Polls do not overlap, and reads time out
after 15 seconds so a stalled request cannot prevent recovery. Failed inbox reads
clear prior inbox evidence and show an unavailable message with Retry inbox; independent
system events and price alerts remain available. Loading and unavailable counts explicitly
cover loaded feeds only. Regression coverage is in `use-notification-center.test.tsx` and
`notification-center.test.tsx`.

The browser shell renders `WorkspaceHeader` as one row above every route:

- **Left:** the breadcrumb, ending in the page name as the page's only `h1` (`Trading > Orders`;
  a workspace root reads `Trading`, the front door reads `Today`). The masthead shows only
  `Meridian` and announces the workspace to assistive technology, so the location is stated once.
- **Centre:** the permanent operating-scope bar (`components/meridian/operating-scope-bar.tsx`),
  which lists only the fields that are set (`Scope  Fund … › Period …`, with Subject, Run and
  Provider before Period) and shrinks to `Scope  All authorized scopes` when nothing is narrowed
  (never "None"); set dimensions the current screen does not apply are
  muted and described as retained. Entity and fund ids print as names when the organization graph
  has loaded (`valueLabels`), otherwise as ids. It shows on every route and opens the scope picker.
  The empty scope as a whole reads `All authorized scopes` (`OPERATING_SCOPE_EMPTY_SUMMARY`).
  Today does not repeat the scope.
- **Right:** Refresh, `Views` (saved-layout and save-current-view controls) and an overflow menu
  holding Copy link and the workspace's About text.

The route body carries the task title as an `h2` (`Orders blotter`); routes do not render their
own `h1`, repeat the workspace name, or repeat the breadcrumb's page name (`Accounting > Approvals`
is headed `Approval queue`, not `Approvals`). Accounting and Reporting task modes keep `label` for
the page name and carry the body heading in `title`. The browser tab title and the route-change
announcement name the page first, as the breadcrumb does (`Orders - Trading - Meridian`,
"Orders, Trading loaded."), without the old `Workstation` suffix. `Workflow context` lives in the scope picker, collapsed
under the scope controls; following one of its links closes the picker. Live, simulated/seeded,
unknown-provenance and degraded warnings remain outside disclosures.

The scope picker stages all changes, including Clear scope, until Apply scope. Cancel and Escape
leave the active URL and stored scope unchanged. The run dimension remains inspectable (read-only);
applicability text distinguishes dimensions applied here from those retained for other screens.

Entity and fund (P4) are scope dimensions carried as the `entityId` and `fundId` URL parameters
(`app-shell.operating-scope.ts`), in browser storage, recent scopes, saved layouts, Copy link and
the operator's server-side default scope. Ordinary workspace links carry these dimensions because
they head the scope hierarchy. Record links marked `recordScope=1` use their explicit route scope
without adding remembered dimensions. Entity and fund are applied only where a screen reads them: Accounting reads
`entityId` (close scope, intercompany and payment-approval panels), and the screens below narrow
their fund-account rows by entity and fund. Elsewhere a set fund shows as retained. The picker's entity, fund and account options come from
`GET /api/workstation/scope-options` (`lib/operating-scope/structure-options.ts`, loaded by
`use-scope-structure.ts` when the picker first opens or the scope names an entity or fund). That
read is open to every authenticated operator and lists only the entities, funds and accounts the
caller's own scoped grants let it read (see the Ui.Shared README, "Operating-scope options"); a
fund or entity the caller may not see is withheld as a null relationship, with the account's
`fundWithheld`/`entityWithheld` flag set (read defensively; the graph fallback sends none, so they
read as false). A host without that route
answers 404 and the picker reads the organization graph `GET /api/fund-structure/graph?activeOnly=true`
instead (same field names, gated to fund-structure permissions). Either way it lists entities, funds
with the entities they hold, and accounts with their fund and entity; household brokerage accounts
the payload does not list are added without a relationship. Choosing an entity narrows the funds to
those holding it and the accounts to those booked to it; choosing a fund narrows the accounts to its
own; an account with no recorded fund or entity is left out of a narrowed list and counted, and an
account whose fund or entity exists but is withheld from the caller is left out too but counted
separately ("2 whose fund is not visible to you not shown"), never as having none and never as a
conflict; and a fund or account known to sit outside a new entity or fund is cleared with a status
note. A permission-limited operator (for example trading-only) gets its accounts and empty entity
and fund lists; those fields then take typed ids and the picker says "No entities or funds are
visible to you". When the read fails, the entity and fund fields take typed ids, nothing is
narrowed, and the picker says the lists could not be loaded.

Screens that narrow by fund apply the same rule to rows keyed by fund account
(`lib/operating-scope/fund-scope-narrowing.ts`, fed by the shell's `FundScopeNarrowingProvider` in
`lib/operating-scope/fund-scope-context.tsx`). A row is kept when the graph places its account under
the chosen fund (or, with only an entity chosen, under that entity). A row whose account the graph
does not place is left out and counted in a status note ("Narrowed to fund Growth Fund I: showing 3
of 5 brokerage accounts. 1 with no recorded fund not shown."), never hidden silently. A row whose
account's fund (or entity) is withheld from the caller is counted on its own ("… 2 whose fund is
not visible to you not shown."). Without the
structure read (loading, or the read failed) nothing is narrowed and the note says why. Server
payloads are unchanged; the narrowing is client-side. Current screens (`FUND_SCOPE_NARROWED_ROUTES`):

- Portfolio > Brokerage sync (`/portfolio/brokerage-sync`) narrows household accounts and positions.
  The server supplies household totals by currency and withholds affected totals for potential
  duplicate links or mixed environments. After narrowing, the browser can show a single unflagged
  account's balance for its currency. It never adds balances or clears a duplicate warning by
  filtering out another link. Individual account evidence stays available for investigation.
  Other Portfolio routes keep the whole household.
  **Check broker access** explicitly requests all authorized linked catalogs. Select an account,
  optionally choose **From** and **Through** (both inclusive UTC dates), then choose **Review
  sync and cash flow**. The dates filter retained cash and performance reads only. Changing the
  period clears previous results. Review each currency independently and check the covered and
  missing intervals, whose end instants are exclusive. A complete latest fetch can coexist with
  earlier gaps. For a provisional cash-adjusted change, choose fully covered days with balances
  on both endpoints. The server subtracts all net cash activity, including unclassified cash.
  Late postings can change this figure. It does not certify investment return or settlement.
  See [brokerage sync](../../../docs/operators/brokerage-account-sync.md#review-the-selected-account).
  **Link a broker account** lists every broker and fund account the operator manages, whatever the
  scope, and sends the link once. **Sync now** syncs the retained link of the selected account.
  See [link and sync in the browser](../../../docs/operators/brokerage-account-sync.md#link-and-sync-in-the-browser).
- Accounting > Close calendar (`/accounting/close-calendar`): the close-workflow queue and its counts.
- Accounting > Period close (`/accounting/close`): the workflow list and
  its count, keyed by each workflow's fund account. The selected workflow, its detail and its close
  reads follow the kept workflows. The route also applies `entityId` to its close-readiness read,
  as before; with the graph loaded, Fund is applied alongside it.
- Accounting > Statement import (`/accounting/statement-import`): the saved statement fetch
  schedules on the Scheduled tab, keyed by each schedule's fund account.

The reporting delivery history is not narrowed: its delivery attempts carry a report, distribution
and run id but no fund account, fund or entity, so there is no reliable key to place them by.

On those routes, and only once the graph has loaded, `operatingScopeDimensionsForRoute(route,
{ fundStructureReady })` counts Entity and Fund as in effect, so the bar shows them applied and the
figures-strip scope names them. Everywhere else a set fund stays retained (muted).

The inline account picker (`components/meridian/inline-fund-account-picker.tsx`, used on Trading's
brokerage-recovery step) narrows its suggestions exactly as the scope picker narrows its account
list, prints the same "Showing N accounts under the chosen fund" help, and flags a retained scoped
account the graph places outside the chosen fund or entity. The operator can still use that explicit
selection. The shared searchable `Combobox` offers account names and also searches IDs; typing a
query never applies an account. Confirm a listed choice, then use **Use account**. The current
account is preselected, or the last-used account is offered as a draft if it fits the chosen scope.
The shell retains applied scope across routes and reloads. Empty lists keep **All scope options**
available for recovery; arbitrary references remain an advanced option in that scope dialog.

The picker's Period control sets the window: `All periods`, `Today`, `MTD`, `QTD`, `YTD`,
`Last month` (computed on the operator's calendar day through `LocalDate`,
`lib/operating-scope/period.ts`), `Custom range` on the shared `DateRangePicker`, or `As of` a single
date. Every choice replaces the whole window (`from`, `to`, `date`, `asOf`); a date set by an
originating workflow is shown as such until replaced. The bar prints the window as
`Period 2026-11-01 to 2026-11-14` (a same-day range prints the day once).
Navigating to another workflow disposes nested view-control dialogs and their keyboard listeners
before the disclosure closes; screen-local table URL updates retain the current control session.
The scope picker and command palette share `searchSymbolsQuery`. The picker starts after two characters.
`GET /api/symbols/search` takes `q` and returns the query and configured matches in `results`.
The reader also accepts the legacy list. Suggestions require `ViewMarketData`. They show exchange
and currency when supplied. Selecting a subject leaves Provider unchanged. Apply and Save as my
default reject identifiers that would lose characters during normalization.
Symbol suggestions support arrow keys, Enter, Escape, search progress, no matches and Retry.
Retry returns focus to the input. The fields scroll separately so Apply stays visible. A late route
target or workbench fallback cannot take keyboard focus from an active modal dialog.
Escape dismisses suggestions before closing the dialog. Navigation reveals the active destination
after route changes while respecting manual collapse until the next navigation. Applying a scope
replaces the route's scope query parameters (`appendOperatingScopeToRoute`), so the URL, Copy link
and every scope-carrying link hold it.

Every figures strip (`StatStrip`) prints the scope it was counted over without per-screen wiring
(`lib/operating-scope/figure-scope.ts`): a screen's own `scope` prop wins; otherwise the fund
account the supplying payload was loaded for (`Account …`, or `All authorized accounts`), then
`All authorized scopes` for a payload the shell loads without a scope filter (the selection does
not narrow those figures, so they do not borrow it), then the scope the shell applies on the route
(`OperatingScopeLabelProvider`). Figures that state their own scope keep it. Screens that need one
fund account use `InlineFundAccountPicker`, which sets only the fund-account dimension through the
shell (`FundAccountScopeSelectionProvider`); Trading uses it in place of its "Choose a fund
account" empty state on the overview and in the one-line row on Orders and the other Trading
routes. Live, unknown and failed brokerage states keep blocking while offering the account choice.
Trading account setup precedes headline results. Orders puts its supporting Trade journal after
the blotter; with no account it collapses to “Select an account to see its journal”.

Under Trading → Orders, the journal explains how signed fill cash reconciles to realized
FIFO P&L over fill dates. Execution quality uses dispatch dates and an optional exact run ID.
Enter a total-cost allowance in basis points to inspect covered attempts. Zero is an explicit
budget. Clear the field to remove the comparison. The account and strategy results identify
the number of attempts with complete charges. Inspect a row for its quote, cash and remaining
units. Changing the scope hides earlier results while the new request runs. No result changes
a risk limit or order. See [execution quality](../../../docs/engineering/execution-workflows.md#execution-quality).

Required scope controls precede the results they govern. `FinancialRecordExplorerShell.scopeControls`
provides that position before summaries and record grids. Run Ledger uses it for the searchable
strategy run and UTC as-of date; unselected or superseded run evidence stays hidden. The date
continues to scope trial balance, journal and exports. Trial Balance offers searchable ledger-book
and period choices in the header, including loading/empty/error recovery, instead of duplicate
readonly scope fields. Reconciliation run selection uses the same combobox before run details.
Comboboxes support Arrow keys, Enter, Escape, Tab, linked labels, active-option announcements, and
optional required, validation and help semantics. Choosing a scope never grants trading authority.

The route can carry more context than its dataset uses. `operatingScopeApplicabilityForRoute`
labels symbol and historical date as retained on Orders. An account becomes applied to Orders,
Positions or Portfolio holdings only when the response confirms the requested account and the
relevant data is available. A missing or mismatched account cannot fall back to the whole book.
Clearing scope also clears its persisted selection.

The shell rechecks the signed-in operator on tab focus, page restore and manual refresh. Changing
operator, company or permissions resets the shell. Scoped reads discard superseded responses and
withdraw old rows and confirmations when account ownership changes. A refresh timestamp describes
request completion. Observation freshness comes from the page's own evidence. Today links proof to
the selected issue. Data Assurance retries a failed dataset independently, and only a successful
empty response establishes a zero count.

Focused regression coverage includes `app.test.tsx`, `workspace-header.test.tsx`,
`workspace-views-menu.test.tsx`, `workflow-context-disclosure.test.tsx`, `scope-picker.test.tsx`,
`operating-scope-bar.test.tsx`, `app-shell.operating-scope.test.ts`, the
`lib/operating-scope/*.test.ts` suites (structure options, period presets, persistence, recent
scopes), `workspace-nav.test.tsx`, and `layout-switcher.test.tsx`.

Shared contract change (additive): `OperatingScopeValuesDto` (the operator's default scope) gained
optional `EntityId` and `FundId` members, appended last, so the server keeps entity and fund in a
saved default; the dashboard mirror is `types/operator-scope-preference.ts`. No endpoint was added.
The operator presentation preferences mirror `OperatorPreferencesDto` in `types/operator-preferences.ts`.

### Record identity and related work

Instrument, account, fund, and position inspectors use `RecordIdentitySpine`. The fact band shows
the retained identifiers, classification, entity and book, status, date, and trust evidence the
source supplies. Missing fields are shown explicitly. A position link uses a stable position key
when available, or an unambiguous symbol and side in the originating view. Ambiguous links leave
the detail unselected.

`Related work` opens existing Portfolio, Accounting, Data, Trading, or Reporting routes. The
destination displays the originating record in the workstation header with its captured status and
trust, an `Origin scope` disclosure, and a return link to the source selection. Supported target
selectors, such as a quote symbol or a ledger book and period, travel in the destination's own
query parameters. Other dimensions remain visible in the origin disclosure. The captured context
survives reload and can be dismissed from the header. Destination filters from a handoff stay
local to that visit. Context links carry display facts and identifiers, and each destination uses
its normal permission checks and source reads.

Focused coverage includes `record-workspace-context.test.ts`, `app.test.tsx`, and
`portfolio-screen.positions-table.test.tsx`.

React, React DOM, and their type packages are upgraded together. Runtime support uses the floating
Node major in `.nvmrc` and the minimum declared in this dashboard's `engines.node`; both prerequisite
doctors enforce that minimum. Account names, tab counts, and provider badges retain explicit text
separators so accessible names do not depend on CSS layout. StrictMode regression fixtures enable
the boundary at the rendering root and retain stale-response and financial-command assertions.

Report Run Detail exposes retained trial-balance account balances from the exact run's ledger
checkpoint through `/api/fund-structure/reporting/runs/{runId}/amounts`. Each balance opens the
shared `LedgerAmountProofDrawer` with its immutable `report:{runId}:{amountId}` subject and
retained fund/book/period. The panel validates tenant, company, fund, book, period and checkpoint
identity before exposing amounts; absent, ambiguous or foreign bindings remain blocked.
Exact journal-entry and ledger-entry IDs remain inspectable beside each amount. The drawer verifies
retained source digests and guarded scope links, and hides missing, altered or foreign evidence.
Run or scope changes abort prior requests and discard the previous selection. Reads prohibit
development fallback and never calculate support from current Accounting scope or live balances.
Focused coverage lives in `reporting-retained-amounts.test.tsx` and `report-amount-proof-api.test.ts`.

The reconciliation queue shows source observation and retained occurrence age directly. Clearing is labeled Source cleared and never implies case resolution. Legacy rows explicitly show identity/age unavailable. Queue refresh compares lineage metadata; inspector details include business and comparison scopes.

The Match handoff and Casework render the same retained break evidence. Casework keeps the queue beside
the selected case, with its observed and expected amounts, supplied residuals and lineage next to actions,
affected outputs and activity. An earlier retained comparison travels in the case link. The browser
compares supplied residuals only when the retained comparison scope and units agree. Source clearing,
case disposition and sign-off have separate labels.

Waive, supersede, sign-off and reopen bind the reviewed case version. After a conflict, reload the case and
review a new preview. The browser tab retains unconfirmed command IDs for audit lookup. Statement
decisions also require the paired handoff event. After checking the outcome, the operator can resume
the exact reviewed request while it is available in workbench memory. Filters leave checked breaks selected. **Review selected** shows each visible
and hidden break. Remove individual breaks, remove all hidden breaks, or clear the selection.
The toolbar and palette check the same selection. Confirmation lists every eligible and excluded
case and checks again before submission. The bulk bar retains per-case queue receipts. It reports any outstanding statement handoff
alongside the retained batch result. Match allocations, full run-diff classifications and atomic binding
to the bulk preview versions depend on further service contracts.

Accounting payment approvals provides an explicit entity-ID selection on the ordinary unscoped route. Unapplied scope edits disable decisions; applying a new entity clears the old review session. Cash Ladder retains the same-account scenario catalog through loading and errors while continuing to withhold stale balances and drill evidence.


Payment approvals forward the selected entity on pending-payment, bank-evidence, approval, and
rejection requests. Removing or changing entity scope clears the queue, decision notes and pending
confirmation; aborted reads or decisions cannot restore the previous entity's state. No entity
means no payment request. Fetch-level coverage lives in `banking-payments.api.test.ts`, alongside
scope-switch coverage in `accounting-screen.payment-approvals.test.tsx`.

Cash Ladder treats each account as a separate projection session. Account changes clear projection
balances, scenario, threshold edits, and drill selection immediately. Results and drill selections
also belong to the exact scenario/threshold request, so delayed or failed reads cannot present an
old projection as current evidence. `cash-ladder-screen.test.tsx` covers delayed switches, failures,
account round trips, and return to aggregate scope.

Historical price charts require a complete successful historical query before showing prices
or indicators. Failed and partial queries show an explicit incomplete state with failed source
paths and Retry; incomplete comparison series are withheld and named in an alert. The shared
API retains recovered bars and `fileFailures` for investigation without presenting them as a
complete series. Focused coverage lives in `historical-chart.test.tsx`.

Decision chart inspectors share a selection with the plot. In Strategy, Live Quotes, historical
prices, and Report Writer, keyboard focus and pointer inspection expose the same plotted values,
units, as-of, calculation basis, and source links. Historical studies link the stored input bars.
Live prints link to the selected tape record and depth points to the captured order-book levels. Report
Writer keeps rendered grid-row order, including repeated category labels. Portfolio run charts
link their retained equity and return series, and cash projections link to the contributing flows
for the selected bucket. PlotTool reads the selected study's timestamped sample rows. The current
scatter contract provides only SVG positions without observation identities, so the browser omits
the scatter plot. Distribution buckets retain their source values and order without inferred units.

Loan book accepts numeric and named host enums and preserves unknown values without inventing
USD. Server `currencyTotals` retain their denomination and an explicit no-FX notice; scalar
totals without a currency are withheld. Principal and undrawn amounts group by facility base
currency, while collateral retains its own appraisal currency. Each row also shows prepaid interest
and unapplied cash (PRD-115): amounts owed to the borrower, shown beside the receivables but not in
any total; a host that predates them shows the not-reported marker rather than zero.

The generated `api-routes.ts` catalog includes exact account-owned ledger-book oversight routes
for cash continuity, reviewed close prices and cash forecasts. Regenerate it from shared
`UiApiRoutes` and rebuild the workstation bundle when those routes change; server-owned
scope and evidence verification are described in
[bounded account oversight](../../../docs/operators/account-oversight.md).

Accounting → Reconciliation includes an account-owned book oversight workbench with cash cases,
exact replay and owner handoffs, independently reviewed close-price versions, and dated cash/FX
forecasts. Supported handoff files receive a structured preview before capture. Explicit scope,
server capabilities, immutable history, source evidence and certification blockers stay visible.
API reads prohibit fixture fallback, financial values remain exact decimal strings, scope changes
abort old requests, and failed writes retain inputs or require history reload before retry.
Focused coverage lives in `accounting-screen.account-*.test.tsx` and `account-oversight.api.test.ts`.
Close-price capture retains its request identity and submitted command after an uncertain response.
After an authoritative history reload, the operator can explicitly recover or retry that same
capture; a new command cannot silently replace the unresolved action. An uncertain approval is
verified only on its original valuation date against the submitted reviewer and rationale; a
different retained approval keeps the lock and is reported as not the operator's own decision. A
cash comparison cannot be captured while an owner assignment draft is unsaved.

Accounting → Configuration includes an on-demand audit chain integrity check over
`GET /api/ledger/audit-integrity`. It reports each hash-chained log (accounting actions, ledger
events) as verified, broken with its failure kind and sequence, unavailable, or not kept in this
deployment, and never rolls an unchecked chain into a passing verdict. Leaving the screen aborts a
running check so the server releases the chain locks. Focused coverage lives in
`accounting-screen.audit-integrity*.test.ts(x)`.

Governed Journal Entry Detail exposes retained disposal tax results from the shared period and
journal read model. Operators can inspect mixed parcel character, carried holding-period starts,
economic and recognized gain/loss, deferred loss, and the exact retained policy revision. Settled,
provisional and missing-evidence results retain the server's reason, replacement-window end and
re-evaluation posture. Refresh reads retained evidence only; the browser never derives character,
settles an elapsed window, or recalculates tax amounts. Missing parcel allocation amounts stay
unknown. Reads prohibit development fallback and reject a different book, period or journal.
Focused coverage lives in `journal-entry-tax-results.test.tsx`,
`journal-entry-detail-screen.test.tsx` and `ledger-tax-results-api.test.ts`.

Tailwind and `@tailwindcss/postcss` are pinned to 4.3.3. The stylesheet uses the v4 import
with the retained TypeScript theme configuration, and compiled-style regression tests preserve
the workstation's utility behavior. Dependency updates must keep this pipeline and its built assets aligned.

Trading includes an account-scoped brokerage recovery panel backed by the shared readiness and
execution reconciliation projection. The operator can synchronize and reconcile Alpaca portfolio
evidence through the governed recovery endpoint. Connection health, portfolio currency and cash,
buying power, synchronization timestamps, completeness, impacted strategy runs, and retained-local
versus broker-order discrepancies remain inspectable. Missing, stale, inconsistent, failed, pending,
or wrong-account evidence stays visibly blocked; account changes abort and discard prior responses.
The active account polls shared readiness every ten seconds without overlapping requests.
Portfolio expiry uses the server's observation window and blocks locally even when a refresh fails;
repeated delivery of the same snapshot cannot extend its lifetime. Recovery never resubmits orders
or resumes runs. Focused coverage lives in
`trading-screen.brokerage-recovery.test.tsx`, `trading-screen.view-model.test.ts`, and `api.trading.test.ts`.

Trading's governed approvals panel shows each parked order's economic terms from the shared
escalation contract: routed notional (in place of the quantity for a dollar-sized order), stop and
trail terms, time in force, position intent, option contract, legs, and strategy. A term the server
sends as null gets no row; the fund account ID sits under Technical details. Coverage lives in
`governed-approvals-panel.test.tsx`.

Reporting run status and governed run detail expose an investment-income comparison over two
explicit retained run identities. Baseline options distinguish originally published and restated
results. The shared service retains the manifests, snapshot diff, explanation, and supporting
records; the browser never reattributes from live journals. Period, population, accounting basis,
currency, unsupported residuals, and incompatibility remain visible. Each contribution opens its
retained record in the shared accessible sheet. `incomeComparison` and `incomeContribution`
query parameters preserve the comparison and drill-through across reloads; selection parameters
retain both runs and the measure. Authoritative requests disable development fallback.
Monetary values stay canonical decimal strings from the API through display and residual checks;
the browser groups digits directly and rejects already-rounded JSON numbers.

Provider integration setup retains the server's immutable manifest version and digest after saving
or activating, and forwards that reference on later edits and activation. OpenAPI reimports retain
the same compare-and-set guard. Quarantine replay explicitly uses the original retained mapping;
applying an updated mapping requires an explicit remediation request with a selected version and digest.
Legacy evidence leaves unavailable provenance absent rather than deriving historical mappings in React.

Accounting's draft queue reads retained recurring occurrences through the shared scoped
`/api/ledger/journal-automation/recurring/occurrences` contract. Rows retain schedule/template
versions, draft identity, human approval status and source evidence references. Blocked rows
include period lock ownership and the governed reopen path. Failed reads stay unavailable;
the browser neither falls back to sample state nor infers approval or claims an occurrence.
Changing scope discards previous rows and ignores late responses. Focused coverage lives in
`RecurringJournalQueue.test.tsx` and `recurring-journals.api.test.ts`.

The stable test runner retains eight files per batch, two Vitest workers and process recycling.
`DASHBOARD_VITEST_PARALLEL_BATCHES=2` runs two batches at once (default 1), which needs about four
free CPU threads.
Fresh JSON test evidence is written under `artifacts/test-results/browser/` at repository root.
Missing results, zero passing discovery or missing selected files fail the run. Counts, skips,
durations and stable test identity digests support the manual CI concurrency benchmark.
`npm run test -- --shard K/N` runs a deterministic share of the test files. Hosted CI's
`verify-browser` job runs the complete roster unsharded, and its verdict reads that run as shard
`1/1`. `scripts/vitest-files.mjs` is the single definition of the
test-file roster and of how files are dealt to shards, and `scripts/merge-vitest-shards.mjs`
is the lane's verdict: it rejects a run unless the shard(s) together ran every test file in the
checkout exactly once with no failure.

Tests run under jsdom by default. A test file that needs no DOM (view models, API clients,
formatters, and other pure modules) starts with `// @vitest-environment node`, which skips
building a jsdom window for that file; 181 files carry the marker, and the full suite fell from
550 to 486 seconds locally with the same 7,219 tests passing. Remove the marker when a file starts
to render components or read `window`, `document`, or browser storage.

`AmountPassportTrigger` opens the shared Amount passport rail from Ledger Explorer, posted journal
detail, retained brokerage positions, and retained trial-balance amounts in governed reports. Each
trigger passes its displayed value and the server-issued amount reference. The compact markers pair
text with the proof icon for sourced, calculated, overridden, estimated, unavailable, stale and zero
values. The rail preserves the work surface, supports keyboard resizing and restores focus on
dismissal. Copy stable link uses the subject ID, declared scope, date and revision. Follow a
contributing posting in the rail or open its guarded evidence in a new tab. Pin for comparison
keeps the address of an amount while you open a second period or revision.

The rail displays exact server values and component-level gaps. Metrics, chart readouts,
reconciliation variances and factor previews can use the same interaction when their source only
supplies display context. The rail identifies the missing retained address in those cases.
`EvidenceAmount` still opens entry-level evidence for manual journal drafts.

Statement import links to the exact retained Operations Continuity workflow, book, and period.
An unavailable requested workflow fails closed. Close publication continues to require the full
fund/account/entity/book/period scope and current server readiness; the import handoff alone
does not supply that complete close authority.

Ledger Explorer closes the rail when its tab, book or period changes. A late response cannot reopen
it. A copied link opens the originally declared amount independent of the current table selection.
`finance-standard-pages-screen.test.tsx` covers tab, book and period round trips and late responses.
Posted debits and credits render at the book currency's minor-unit precision (`$500.00`), the
Journal ID column links with the journal ID itself, and posting rows leave Status blank rather than
carrying instruction copy. Entities still show the retained `entityId`: the posted-journal DTO
carries no display name, so showing names needs a shared seam rather than a client-side guess.

Reconciliation break details expose source observation state (New, Aging, Cleared, Recurring),
lineage, occurrence and successful-run clearing independently of governed casework status.

The build lockfile resolves Browserslist 4.28.9, removing the high-severity cache-growth and
custom-stats parsing advisories reported by the September 6 production-certification scan.

Tailwind 4 uses its matching `@tailwindcss/postcss` adapter. The main stylesheet imports Tailwind
once, scoped with `source(none)`, and explicitly loads the existing `tailwind.config.ts` so
Meridian's semantic colors, typography, shadows and utility sources remain part of generated CSS.
Every config font stack ends in a CSS generic family (`monospace`, `sans-serif`),
providing an appropriate fallback if the bundled IBM Plex face is unavailable.
`design-system-contract.test.ts` guards these rules. The lockfile retains
patched `source-map-js` 1.2.2.

Screens share one status component, one formatting module, one table system and one type scale.
`scripts/design-system-ratchets.mjs` holds the remaining legacy uses in `src/screens/` to a
checked-in baseline that may only shrink: `npm run ratchets` reports the counts,
`npm run ratchets:update` lowers the baseline after a migration, and
`src/design-system/design-system-ratchets.test.ts` fails on any growth and on progress that has
not been recorded.

The `rawScreenInputs`, `rawScreenTextareas`, `rawScreenButtons`, and `rawScreenTables`
ratchets count native opening tags per production screen file, including controls that may
need to remain native (such as checkboxes). They are a review inventory, not proof that each
occurrence can be replaced safely. The existing `rawSelects` ratchet also covers screen files.

- **Status.** `StatusBadge` from `@/design-system/status` has five tones (ready, review, action,
  blocked, info), the same set WPF uses. `SeverityBadge` and `DesignSystemStatus` are aliases of
  it. Labels of one or two words are tracked caps; longer labels render in sentence case. Product
  maturity appears in the workspace About disclosure and the navigation tooltip, not as a badge.
  The `adHocStatusBadges` ratchet counts hand-styled chips. `@/design-system/status-styles` is
  the only status-to-look mapping: `toSeverity` reads any status, tone or badge variant onto the
  five severities, and `statusBadgeVariant`, `statusPanelClass`, `statusTextClass` and
  `statusMetricTone` give each severity one style. Screens do not keep local tone maps.
- **Formatting.** `@/lib/format` is the formatting module screens call instead of Intl. It
  provides `formatCount`, `formatMoney` (`accounting` puts negatives in parentheses at the
  currency's minor units, `trading` uses a minus sign at instrument precision, `summary` shows
  whole units), `formatQuantity`, and the timestamp helpers below. `formatDateTime` covers any
  other date layout through a pinned-locale `Intl.DateTimeFormat`. ESLint blocks `Intl.*` and
  `toLocale*String` in every non-test file under `src/screens/`, and the `directIntlFormatting`
  baseline is empty.
- **Timestamps.** One format for an instant: `formatTimestamp(value)` renders
  `Jun 30, 2026, 18:05 UTC` (month, day, year, 24-hour clock, zone label) in the operator's
  display time zone. The zone is UTC until the operator picks another IANA zone under Settings >
  Preferences > Appearance (`getDisplayTimeZone`/`setDisplayTimeZone`, persisted per browser in
  localStorage; an unknown or blocked value falls back to UTC). In a picked zone the label is the
  runtime's short name, e.g. `Jun 30, 2026, 14:05 EDT` or `Jul 1, 2026, 03:05 GMT+9`.
  - `precision: "second" | "millisecond"` adds to the same layout:
    `formatTimestamp(value, { precision: "second" })` gives `Jun 30, 2026, 18:05:07 UTC` (price
    alerts, journal tax results, brokerage recovery) and `"millisecond"` gives
    `Jun 30, 2026, 18:05:07.042 UTC` (live-quote ticks). The default is `"minute"`. There are no
    screen-local time formatters left; reporting schedule times use the default form too.
  - `formatRelativeTime(value, now)` gives `30s ago`, `5m ago`, `3d ago` or `in 2h`. Triage and
    Today queue ages use it through `TriageAge` (`components/meridian/operator-triage-queue.tsx`).
  - `<TimeText value display="absolute|relative" precision>` from `@/components/ui/time-text`
    renders one form inside `<time dateTime>` with the other in `title`, and re-renders when the
    zone changes. Plain-string call sites pick up a new zone on their next render.
  - `formatUtcTimestamp` (which takes the same `precision`), `formatUtcDate` and
    `formatUtcMonthYear` stay fixed to UTC for labels defined on the UTC clock (a UTC cut-off). An
    operator-facing time, including a retained record time such as the close-checklist "Recorded
    at" column, uses `formatTimestamp` or `<TimeText>`; its zone label keeps the header honest.
- **Calendar dates.** A trade, ex-, due, effective, or period date is carried as a `YYYY-MM-DD`
  string through `@/lib/local-date` (`LocalDate`, the native port of the Design System 4.3 carrier)
  and rendered with `LocalDateText` from `@/components/ui/local-date-text`, which emits
  `<time dateTime>`. Do not cut a day out of `toISOString()`: use `utcToday()` where the server
  evaluates the day in UTC and `LocalDate.dayOfInstant` for the operator's own day. Impossible days
  such as `2026-02-30` are null, never rolled into another day.
- **Number style.** One style for a financial figure, wherever it appears:
  - *Signed P&L*: `formatPnl` puts an explicit sign on every non-zero amount with thousands
    separators and fixed decimals (`+$1,234.56`, `-$1,234.56`, `$0.00`); `pnlToneForValue`
    gives the matching green/red tone, so sign and color never disagree. Other signed deltas
    pass `signed: true` to `formatNumber`, `formatPercent`, `formatRatioAsPercent`,
    `formatCount`, `formatAmountWithCode` or `formatMoney` (`+12.5%`, `-3`, `0`) instead of
    prepending a sign in the screen.
  - *Spelling*: profit and loss is "P&L" in every label. `normalizeFinancialLabel` rewrites
    "PnL", "P/L" and "P & L"; the stat strip, metric card, record explorer and proof drawer
    apply it to labels that arrive from a read model.
  - *Currency*: pass the ISO code whenever more than one currency is in scope
    (`formatMoney(value, { currency })`, `formatAmountWithCode` for a code suffix, or
    `formatCurrencyWithCode` for a symbol amount that keeps the code, e.g. `€100 EUR`).
  - *Decimals*: currency minor units for money, instrument precision for prices and
    quantities (`formatMoney`'s `decimals`, `formatQuantity`), whole units for a headline
    figure. Figures render in tabular numerals.
  - *Exact amounts*: `formatMoney` accepts a number or a decimal string. Both go through the
    exact-decimal core in `@/lib/exact-decimal` (`parseExactDecimal`, `toNumber`, `sumAmounts`),
    which rounds half away from zero and groups digits, so a server amount is never rounded
    through a float: `formatMoney("12345678901234.565")` is `$12,345,678,901,234.57`. An amount
    that rounds to zero is shown unsigned.
  - *One money formatter, two conventions*: `convention: "screen"` (the default) uses Intl
    symbols (`$`, `€`, `CA$`) and `-`. `convention: "statement"` uses the statement symbol
    table (`currencySymbol`) and U+2212 `−`, for ledgers, statements and journal grids. `parens`,
    `zeroDash` and `signed` work under either convention. `@/components/accounting/money` is a
    thin statement-convention wrapper: two decimals, no symbol unless a currency is given, and
    unparseable text passed through as is.
  - *Enforcement*: two ratchets keep screens on `@/lib/format`, and both baselines are empty,
    so a new occurrence fails the ratchet test. `handRolledNumberFormatting` counts `.toFixed(`
    in screens, which skips separators and the sign convention: a displayed figure with fixed
    decimals uses `formatDecimal(value, digits)` (or `formatPercent`, `formatRatioAsPercent`,
    `formatMoney`), and an SVG coordinate or CSS length uses the ungrouped `formatFixed`.
    `localMoneyFormatters` counts money and P&L formatters defined in a screen instead of
    imported from `@/lib/format`.
  - *One meaning per value*: an amount is a value, a confirmed zero (`0.00`), or one of the
    `VALUE_STATE_LABELS` states: "Not available" (not loaded or not supplied), "n/a" (not
    applicable) or "No access" (restricted). Missing is never rendered or sent as `0`, and an
    unknown currency is never `$` or `USD`. `formatCurrencyAmount(value, currency)` takes the
    currency as a required argument (`null` renders a bare amount; `showCode` gives
    `1,250.00 EUR`); `formatUnknownCurrencyAmount` gives `1,250 (currency unavailable)`.
    `formatPrefixedCurrency`, `formatSignedCurrency` and `formatCompactCurrency`, which always print
    `$`, are deprecated and have no screen callers; use `formatCurrencyAmount` with `signed` or
    `compact`. The `prefixedCurrency` ratchet counts all three and its baseline is empty, so a new
    caller fails the ratchet test.
    `sharedCurrency(codes)` labels a total only when every line agrees on one currency. The
    `assumedMoneyDefaults` ratchet (`balance ?? 0`, `?? "USD"`) also has an empty baseline: a
    missing currency is required from the operator or refused, never defaulted. The
    `placeholderVocabulary` ratchet's baseline is also empty: screens render a missing value as
    `VALUE_STATE_LABELS.unavailable` ("Not available"), and the shared formatters' default fallback
    is the same text. Ad hoc `"—"`, `"Unavailable"`, `"Not supplied"`, `"Not recorded"` and
    `"Not retained"` literals and JSX text fail the ratchet. Compare a rendered label with
    `isUnavailableLabel(label)`, never a literal. Comparisons and `case` labels are not counted
    (they match server statuses), and a server status value assigned in a screen carries a
    `placeholder-vocabulary-ignore` comment. The accounting `zeroDash` option still prints `—` for
    an exact zero; that is a confirmed zero, not a missing value. The
    `accounting.non-usd` scenario rebooks the accounting payload in EUR for screenshots.
    `FinancialValue` renders each state with its own look and accessible text and exposes it as
    `data-value-state`: a value, a confirmed zero, a dashed "Not available" chip (missing or
    unparseable), "n/a" (`condition="not-applicable"`, read as "Not applicable"), or a lock with
    "No access" (`restricted`, which never displays the supplied value or offers its passport).
  - *Value origin*: Amount passport triggers show worded tags (Source, Calculated, Override,
    Estimate, Zero, Stale, Blocked, No access), never `?` or abbreviations; an unknown origin
    shows no tag and reads "Origin unknown" inside the passport.
- **Headline figures.** `StatStrip` and `MetricCard` apply the rules in `@/lib/metric-trust`
  to every `MetricSnapshot`, so a screen cannot opt out by accident:
  - *Source*: a figure states where it comes from. `provenance` carries source, as-of time
    and scope; the strip prints what its figures share once under the row. When figures in one
    strip come from different sources it names each source with the figures it supplies
    ("Active runs, Open positions from System overview; Providers healthy from Cross-screen
    counts · As of …"). A strip fed by the workstation load passes `source="…"` and
    `figureSource="…"` (the payload that supplies its figures) and takes that payload's evidence
    from the shell (`WorkspaceFigureContextProvider`). Evidence is kept per payload
    (`figureSourceLoadedAt` and `figureSourcesStale` in `useWorkstationData`), never per refresh:
    the as-of time is when that payload last loaded, not the time of the latest refresh, which
    may have reloaded another workspace or nothing. A figure another payload supplies carries
    its own `provenance` and `freshness` (Settings' provider health comes from the cross-screen
    counts, not the overview), and a strip that names no payload states no as-of time. A screen
    with its own freshness evidence stamps its metrics with `withMetricContext`, still dated
    from the payload that supplies the values (`resolveFigureEvidence`): Trading's totals follow
    the Trading payload, not a newer brokerage observation. Their scope is the fund account that
    payload was loaded for (`figureSourceScope`, `resolveFigureScope`), not the selected one:
    after an account switch the previous account's figures stay labelled as that account's, and
    stale, until the new payload loads.
  - *Change*: a bare change (`+8%`, `0%`, `+2`) is shown only with the `baseline` it is
    measured against (`+8% vs prior session`) and is dropped otherwise. A change that names
    its comparison (`3 new since your last visit`) and descriptive captions pass through.
  - *Basis*: a strip prints the basis its figures share once, and nothing when no figure
    declares a basis or an as-of time (`hasMetricBasisDetail`). Cards omit an undeclared basis;
    the figure passport says "Basis not declared by source" (`metricBasisLabel`).
  - *Freshness*: `freshness: "stale" | "unverified"` mutes the figure, adds a clock, marks
    the strip "Stale figures"/"Unverified figures" and explains the age on hover and to
    assistive technology. Staleness is decided per payload: a payload whose own reload failed
    marks just the figures it supplies, while the ones that did reload stay fresh, whatever the
    refresh as a whole reported. It stays stale until that payload reloads; refreshing another
    workspace clears the shell's error map but not this. An unconfirmed session keeps every
    figure unverified, and a screen's own evidence (Trading's broker observation) can lower a
    figure's verdict but never raise it (`combineMetricFreshness`). Portfolio's exposure and
    unrealized P&L are sums over positions, so they are unverified, with a caption such as
    "2 of 5 marks need review", while any position's mark is not accepted as current
    (`withPortfolioMarkEvidence`): a recent load does not make a total better evidenced than
    its inputs. Portfolio's totals go stale when the payload that
    supplies them is listed or its load is past the freshness budget. Outside the shell, where no
    per-payload record exists, the Portfolio poll settling as `partial` is the evidence (its
    Portfolio request was rejected; a failing side feed such as an unconnected brokerage does
    not count).
  - *Disagreement*: when two panels on one page report different values for the same
    quantity, `buildFigureDifferenceNote` and `FigureDifferenceNote` show "Why these differ"
    with both values and each panel's source. Portfolio uses it for the header strip and the
    Portfolio Explorer. Give a figure a `basis` when panels can measure it differently (the
    header's exposure is gross, the explorer's is net): a gross-against-net gap is not reported
    by itself, and is labelled with both bases when listed beside a like-for-like difference.
- **Detail panes.** `DetailPane` (`components/meridian/detail-pane.tsx`) is the pane for a
  selected table row:
  - *One heading line*: object type, name and one status badge. There is no separate
    "Selected from …" pill, "Detail" chip or status eyebrow; the shared stylesheet no longer
    draws the pill for any panel.
  - *Field rows*: `DetailFieldItem` puts a label beside a left-aligned value and lets the value
    wrap under its label once the row is narrower than about 290px, so a value is never squeezed
    into a column too narrow for a word. `DetailFields` renders a list of them from raw
    `{ label, value, tone }` rows; `columns="auto"` flows a wide list into columns.
  - *Typesetting* (`detail-pane.view-model.ts`): figures and identifiers use the data face,
    phrases and written-out dates the body face; figures and dates stay on one line; prose wraps
    at word boundaries only.
  - *Identifiers*: GUID- and digest-shaped values, and rows marked `technical`, move to a
    "Technical details" disclosure with a copy button.
  - *No repetition*: pass `shownInRow` with the column labels the selected row always shows;
    the pane lists what the row does not, plus the next action in `actions`.
  - *Shared panes*: two tables may control one pane (Trading orders and fills do); the pane
    shows the table selected last, and Escape returns focus to that table's selected row.
  `EntitySummary` applies the same heading line and rows, so panels built on it follow the rules
  without changes at the call site.
- **Tables.** `DenseDataTable` (`components/meridian/ui-kit-primitives.tsx`) provides:
  - a sticky header inside a bounded scroll area;
  - `aria-sort` sorting, either built in from a column's `sortValue` (numbers start
    largest-first, text A–Z, missing values last) or owned by the caller through `sort` and
    `onToggleSort`;
  - `numeric` columns, right-aligned with tabular figures;
  - `hideable` and `defaultHidden` columns behind a Columns menu, remembered per `tableId`, or
    owned by the caller through `hiddenColumnIds` and `onHiddenColumnIdsChange` when a link or
    saved view must carry them;
  - a per-table `density` override. Otherwise rows follow the operator density chosen in
    Settings, which `main.tsx` re-applies at startup.

  Grouped tables whose posting lines span columns, such as the Ledger Explorer, keep their own
  rows inside a `dense-data-table` and use `DenseDataTableHeaderCell`, `nextDenseSort` and
  `sortRowsByValue`. Sorting uses only raw values. Tables whose API rows carry preformatted
  figures (trading and portfolio positions, orders) sort on their text columns, and the
  reconciliation queue keeps its own sort control. The `rawTables` ratchet counts hand-built
  tables.
  The `TableWorkbench` toolbar is sized to its table. Density follows the global setting
  (Settings > Preferences), not a control per table. Export and saved views share one "⋯" menu.
  Search appears only above `TABLE_SEARCH_MIN_ROWS` (10) rows or while a query is active. Pass
  `selection` for bulk actions: the bar exists only while rows are selected. Give columns a
  `priority` so a table beside a detail rail drops "low" then "medium" columns instead of clipping
  or scrolling sideways; dropped columns stay in the Columns menu and in exports.
- **Wire values and times in rendered text.** Enum identifiers ("PartiallyFilled") are shown
  through `formatEnumLabel` or a label map in `@/lib/display-labels`, and instants through
  `formatTimestamp`, `formatCompactTimestamp` or `<TimeText>` from `@/lib/format`. The
  `pascalCaseRenderedText` and `isoTimestampsInJsx` ratchets hold the existing occurrences in
  `src/screens/` to a baseline. Method and provenance text goes behind `TechnicalDetails`, and
  `operatorNote` (`@/lib/internal-copy`) drops fixture notes outside the mock-data build.
- **Cross-screen counts.** Open orders, provider health and open breaks come from one selector,
  `lib/cross-screen-counts.ts`. A screen holding the source list (the blotter, the Data provider
  rows, the break queue) counts it with the shared definition; Settings and the shell read the
  server's `/api/workstation/cross-screen-counts`, loaded on every route. Headline cards for these
  counts take the selector's value and drop their basis-less delta, and an unreadable count shows
  "—". Settings, which does not refresh the Data payload, prefers the shared provider count over
  retained Data rows. Provider health counts the providers in use (`selectProvidersInUse`: listed by
  the Data workspace, or with a saved connection, routing connection or trust snapshot), each with
  the worse of its listed and readiness status (`resolveProviderStatus`, the server's
  `ResolveProviderStatus`), capped at review when its newest evidence is older than three days
  (`capHealthyOnStaleEvidence`, the server's `CapHealthyOnStaleEvidence`). The Data overview's health cards and its "Providers healthy" figure read
  that one list, so the figure counts the cards; a provider known only from the readiness catalog
  is available to set up on the Providers page and is not counted. `lib/cross-screen-counts.screens.test.ts` asserts Trading, Settings, Data and Accounting
  agree from one fixture set. Accounting takes open breaks from the payload's `workspace.openBreaks`,
  which the server counts over the whole queue even when it withholds `breakQueue` from a caller
  who may see the count but not the cases.
- **Operator copy.** Records are named by display name. GUID-shaped identifiers stay out of the
  reading path: `lib/identifiers.ts` (`isOpaqueIdentifier`, `withoutOpaqueIdentifiers`) strips
  them from headings, and the identifier lives in a `TechnicalDetails` disclosure, a `title`
  attribute or a read-only scope field. Counts with a noun go through `pluralizeCount` from `@/lib/format`. A
  position with no shared mark assessment shows one "No mark observed" hint (`lib/mark-freshness.ts`)
  instead of a row per unknown field. The screenshot harness checks every route's rendered main
  content for both rules (`findCaptureContentIssues` in
  `scripts/dev/capture-web-screenshots.mjs`) and fails the capture; a route that cannot comply yet
  lists the rule with a reason under `allowedContentIssues` in
  `scripts/dev/web-screenshot-routes.json`. Operations Continuity is the one exception today: its
  shared summary identifies a close workflow by fund-account identifier only.
- **Operator language.** The same harness check fails a route whose main content shows a request
  path (`/api/...`), the words "lane", "payload", "mutation" or "caller-visible", or a slug-shaped
  record identifier (`run-dev-1`, `default-fund`, `entity-fund-alpha`; `isSlugIdentifier` keeps
  ordinary compounds such as "as-of" out). Twelve routes whose read models name records only by
  key, the three Settings diagnostics pages that list backend routes, and Operations Continuity's
  server-written "lane" copy are excused with reasons in the route catalog.
- **Failed requests.** `ApiError.message` is operator copy: the reason the service gave, or a plain
  sentence for the status. It never contains the request path or status code, so the many call
  sites that render `error.message` cannot leak a route. `presentApiError` (`lib/api-errors.ts`)
  returns the sentence, whether Retry can help (408, 429, 5xx and non-HTTP failures), and the
  status, request path and correlation identifier as technical details; `ErrorNotice`
  (`components/ui/error-notice.tsx`) renders them with the technical details collapsed. New error
  states use `ErrorNotice`; the Recurring journals queue is the first.
- **Disabled buttons.** Every `Button` variant shares one disabled look from `styles/index.css`:
  neutral dimmed fill, solid edge and muted label at full opacity (`--ws-disabled-*` tokens; label
  4.8:1, edge at least 3:1 on every surface, asserted in `components/ui/button.test.tsx`). A busy
  button keeps its own colours. Pass `disabledReason` whenever a button can be disabled; the
  harness fails a route that renders a disabled primary button without one.
- **Destructive bulk actions.** `OverflowMenu` (`components/ui/overflow-menu.tsx`) holds actions
  that should not sit beside a primary action. Trading's "Cancel all open orders…" lives there,
  reads the configured manager's scope and eligibility from execution controls, and requires
  another review if the tracked order IDs change. A filter or an empty blotter cannot narrow
  the sweep. The receipt distinguishes cancellation from broker verification and lists every
  reported survivor. The emergency circuit breaker remains a separate control.
- **Status agreement.** One rule (`src/lib/status-signals.ts`) classifies, ranks and summarizes
  every status fact, and one shell attention state (`src/app-shell.attention.ts`) feeds the
  masthead attention pill, every page status row, Today's status row and the status bar. The
  same input therefore gives the same status on each surface; see "Status signals" below. The
  status bar's Sync item reports the workstation's own read of the API. The masthead pill is the
  one shell place that names the worst issue: the status bar and page status rows do not repeat
  it (UX consolidation P1). The Daily Control Tower's
  Evidence line names only the event correlated with the leading decision's queue row; with none
  it says so and cites the latest event as workstation context.
- **Page freshness in the status bar.** The shell attention state covers shell-wide sources; the
  freshness of the data on a page belongs to that page's status row. `OperationalTrustSummary`
  reports the freshness fact it renders to the shell (`lib/page-trust-context.tsx`), and when
  that fact needs review or is blocked the bar says "Sync connected" plus a Freshness item in the
  row's own words instead of "up to date". Trading and Portfolio label a brokerage account
  "Account", so the row does not state a second "scope" beside the header's fund picker. The
  capture harness's `status-contradiction` rule checks every route, reading the `data-trust-fact`
  and `data-trust-tone` attributes `StatusRow` puts on each named issue.
- **Operating scope.** Copy link appends every scope dimension the current route did not write
  into its URL (`buildShareableLink`), so a link from any screen restores the sender's scope in a
  fresh browser. New links mark the full selection with `scopeMode=complete`. Missing values stay
  empty for this visit without changing the recipient's stored preferences. Applying a new scope
  clears the marker. Existing links still merge with preferences and record handoffs keep their own
  scope rules. Copy link rejects ambiguous parameters, sensitive keys and oversized links.
  Share links only with appropriate recipients because they can include financial identifiers.
  The scope picker offers the last five applied scopes (per browser) and the
  operator's default scope from `/api/workstation/operator/scope-preference`; choosing either only
  loads the draft, and Apply stays the one action that changes scope. The default is applied only
  when a session opens with no scope in its link or browser. The header `OperatingScopeBar` shows
  each dimension as a segment on every workspace, marked applied or retained.
- **Saved views.** The positions, break queue and ledger tables keep their filters, sort and
  hidden columns in the URL: positions in the `view` envelope, breaks in `reconciliationSearch`,
  `reconciliationStatus`, `reconciliationSort` and `reconciliationColumns`, the ledger in
  `ledgerSearch` and `ledgerSort` (`columnId:direction`). A saved layout captures the route with
  those parameters, so restoring it restores the table, and the command palette offers each
  saved layout as "Open saved view …". `lib/shareable-view.test.ts` restores each table from a
  copied link with empty browser storage.
- **Bulk break triage.** The break queue's row checkboxes build a bulk selection, limited to the
  breaks the current filters show. Assign to me, Route to owner and Resolve with reason go through
  the governed casework endpoints: a dry run checks the whole selection and lists each blocked
  break with its reason, and the operator then confirms an execute of only the breaks that passed,
  applied all or nothing. The preview shows sampled case versions. Confirming sends the retained
  preview ID, and the server checks every eligible version. The server stamps the actor (Assign to me sets
  `assignToCurrentOperator`, so it names the login user, not the display name) and writes an
  audit entry for each case. Resolve takes a reason, a root cause and a resolution from the
  taxonomy endpoint, plus an optional evidence reference.
- **Retained match evidence.** Casework and the Match Workbench show both statement and ledger
  contributions, exact decimal residuals, and the executed tolerance policy version. The candidate
  rail states the rule basis and requires review. Split and merge labels open confirmed group
  allocations and link the prior cases that participated in the group. Residual amounts open the
  Amount Passport with their exact unit and comparison basis.
- **Since your last visit.** `lib/since-last-visit.ts` records the operator's visit to the break
  queue (`POST /api/workstation/operator/visits/reconciliation-breaks`) once per browser tab. The
  visit it replaces is the baseline: a break detected after it is marked New, a break whose
  activity (`lastUpdatedAt`) moved after it is marked Updated, and the queue states the counts and
  the baseline time. The Accounting open-breaks card reads the same baseline for its delta ("2 new
  since your last visit") without recording a visit, so only opening the break queue advances it. When the visit cannot be recorded, nothing is marked. The tab cache
  keeps the baseline with the visit it recorded; because session storage outlives a sign-out, a
  later page load first reads the operator's last visit (`GET`, which records nothing) and reuses
  the cache only when that is still this tab's visit.
- **What changed in your books.** Below Today's "since your last visit" line, `today-books-brief.tsx` shows a
  closed section when there is an earlier visit. It reads `GET /api/workstation/operator/books-brief` on first
  open, so a normal load of Today makes no extra request. Its rows are links and never count as attention.
- **Queue keys.** `lib/queue-keyboard-map.ts` holds the break queue's key map; the handler, the
  `?` shortcut sheet and this table come from it, and `lib/queue-keyboard-map.test.ts` checks the
  table against the map. Keys work while focus is in the queue and not in a text field. The queue
  claims them before a focused row's type-ahead, so other letters still jump to a matching row.

  | Key | Action |
  | --- | --- |
  | `j` | Move to the next break |
  | `k` | Move to the previous break |
  | `x` | Add the current break to the bulk selection, or remove it |
  | `a` | Assign to me: the bulk selection when there is one, otherwise the current break |
  | `e` | Open the evidence drawer for the current break |
  | `?` | Show these shortcuts |
- **Type scale.** There are three tiers: `type-page-title` (the workspace header's h1),
  `type-section` (CardTitle and region headings) and `type-label`. A label of one or two words may
  add `type-label--caps`. Longer labels render in sentence case: `FormRow`,
  `FormSectionLabel`, `Label`, `ToolbarStrip` and `EntitySummary` decide per rendered label,
  and eyebrows use `eyebrowClassName()` or the `eyebrow-label--sentence` modifier. Prose uses the body face and mono is reserved for figures
  and identifiers; `EntitySummary` values choose a face with `isDataLikeValue`. Each region has at
  most one primary button.

First launch is browser-primary. `/setup` renders the first-run concierge while the
shared first-run API remains the source of truth for starter kits, sample safety labels,
recommendations, and completed activation outcomes. Sample mode stays offline-capable
and visibly labelled `SAMPLE · PAPER` throughout the shell. Until activation status is known, the
normal shell stays closed and a failed status read exposes a retry instead of assuming setup is complete.
The first-run concierge also exposes an accessible error and Retry when it loads status itself;
retry shows loading progress and leaving the screen cancels the pending read. Accounting money
helpers preserve statement trailing-minus signs when formatting and balancing amounts.

After setup the masthead `Getting started n/m` chip opens the activation checklist, which lists
every outcome the host tracks and routes to the surface that completes the next one. Completion is
reported by the surface that did the work -- statement import commit, reconciliation break
resolution, report run, and analysis export each call `recordActivationOutcome` in
`src/lib/first-run/activation.ts` -- so the count never advances on a page visit alone. The first
sync is the exception: the host records it from a sync it retained, and refuses a browser that
reports it. A Plaid sandbox bank does not count. A checklist finished before that step existed stays finished, and a sample workspace
does not show it. Once every
outcome is complete the chip leaves the masthead (it stays while its checklist sheet is open); the
host keeps the completion record, and the sample-workspace badge and desktop launch remain.

`/settings/providers` opens with **Your connections** (`src/screens/settings-your-connections.tsx`):
one row for each broker, bank, market data source, accounting system and scheduled statement fetch
someone set up. It joins existing reads, and its one action renews a bank's access. Reading data and permission to trade are
separate columns, a source that did not load is named, and access that ends within 14 days or has
ended shows on the row. "Synced" means data arrived, not that it was reconciled. A bank row says so
when its latest sync has not finished or its last good sync is more than seven days old. A statement
schedule that is waiting for a ledger period, or has an earlier period to review, is not shown as
failed. Bank access is renewed on the linked bank (`src/screens/bank-access-renewal.tsx`), here and in
Bank activity sync, so its accounts stay with it. **+ Connect** links
to the existing setup for each kind; `/data/providers?setup=bank` opens the bank form.

Strategy Lab displays analytical results only for the matching study with retained evidence.
When observations are missing, both PlotTool tabs explain the limitation and preserve access to run
history. Simulated observations require an explicit `Illustrative` response in a `fixture-only`
development session. The synthetic examples in `src/test/strategy-plot-fixture.ts` exercise the
browser contract independently of the production workspace, which returns no PlotTool payload.

Quant Lab plots preserve the worker's calculated series, including fractional cumulative returns
and drawdowns, without repeating financial transformations in the browser. Notebook execution
forwards the selected symbol, date range and interval using the worker's `context.*` parameters;
cell outputs retain emitted charts and trades alongside console, metrics and diagnostics. The
server-shaped regression fixture lives in `src/test/fixtures/quant-run-response.json`.

## Shared close and lot convergence

Accounting forwards the entity along with fund/book/account/period when requesting the shared close decision. The close headline requires a complete ready server projection. Legacy metrics remain diagnostic and cannot produce Ready when the shared service is absent. Focused proof: `accounting-screen.close-cockpit.view-model.test.ts`.

Portfolio and Trading positions display the shared mark observation date, age, and assessment. Missing assessments remain review required; recorded amounts do not imply current approved support. The valuation preview shows affected positions before a draft is requested. Both workstations retain the server close decision through blocked-to-ready recovery instead of calculating a separate readiness score.

Accounting and Operations Continuity require the shared decision to match all five selected close dimensions and the current workflow revision. Scope changes invalidate prior decisions and in-flight responses. Hard-lock requests forward that explicit scope to server-side close validation; a previously ready response cannot authorize a newly selected subject.

Operations Continuity refreshes the selected workflow detail on every workflow-list refresh and
close-scope change, including repairs that retain the workflow version but replace report evidence.
Publication waits for matching summary/detail revisions and the refreshed shared decision. The
decision's workflow must match the selected report pack and publication evidence identities (ID,
source, route and capture time), including repairs that retain the workflow version. Failed,
mismatched or superseded detail reads remain blocked, and late responses cannot restore old controls
or evidence. Shared services still validate current close-plan and report-evidence versions.
Focused proof: `operations-continuity-screen.test.tsx` and `operations-continuity-screen.view-model.test.ts`.

Operations Continuity submits checklist controls from the shared workflow's explicit acknowledgment actor and time, including the first submission before any close package exists. Missing controls block submission. Rejected or reopened workflows can submit a newly reviewed cycle without reusing old package approvals. Approval decisions carry retained submission evidence; an assigned reviewer is not counted as having approved until the server records the actual decision. Close publication uses the current submission and decision history together with current prerequisite acknowledgments.
Focused proof: `operations-continuity-screen.view-model.test.ts` and `operations-continuity-screen.test.tsx`.

## Task-centered workbenches

See [run investigation](../../../docs/product/run-investigation.md) for retained history, scoped evidence, comparison return links and service-backed browser validation.

The browser workspaces retain the seven root destinations and existing route ownership. Strategy
now leads with retained runs; Data leads with loaded historical repair jobs; Settings leads with a
searchable task directory. Authoring, intake, connections, exports, and analytics tools remain in
labelled disclosures and their existing dedicated routes. These lists are presentation-only; they
do not calculate financial readiness or grant authority.

`WorkspaceTaskWorkbench` composes the existing `WorkspaceWorkbenchShell`, `DenseDataTable`, and
`DenseRowDetailPanel`. Its item contract carries an ID, title, description, destination, action
label, optional context text, and optional supplied facts. Context text is not a readiness claim.
The row action provides direct navigation; the inspector keeps the same action next to its facts.
Use domain-specific workbenches for mutations, approvals, or workflows with specialized selection
semantics. Do not turn this directory into an aggregated financial queue.

Selection and search are URL-backed (`strategyRun`, `dataJob`, `settingsTask`, and the corresponding
`Search` suffix; tool directories use `strategyTask` and `dataTask`). Search replaces history;
selection creates an entry. Filtering preserves the selected inspector. An explicit unavailable
ID stays unavailable instead of selecting another record. Clearing search retains selection.
Destination links preserve query scope, unrelated parameters, and the hash, with explicit target
parameters taking precedence. Existing Portfolio and Reporting selection formats remain unchanged.

The shell's additive `switchInspector` option switches between list and inspector below 1280 CSS
pixels. Inspect selection opens the current inspector; Back to work list returns focus to the
selected row, falling back to the work surface when the row is absent. Enter/Space on a row reveals
its detail target, and Escape restores the list. Existing proof hash links reveal and focus their
inspector target on initial load, history navigation, and repeated activation of the same hash.
Wider screens retain adjacent, independently
scrollable inspection. Use `inspectorRole="region"` inside existing landmarks. Accounting
reconciliation retains its specialized queue/history/scroll and recovery behavior.

Portfolio, Trading positions/orders, and Reporting daily review reuse the shell. Portfolio's asset
action precedes supporting facts. Trading keeps recovery commands, live blockers, and failure
reasons outside the Brokerage recovery evidence disclosure. The shell provenance notice remains
persistent and explicit, using less vertical space by placing its explanation alongside its title
when space allows. Theme and density preferences remain authoritative.

Focused coverage: `workspace-task-workbench.test.tsx`, existing shell/Reporting tests, Portfolio
positions controls, and Strategy/Data/Settings/Trading screen tests. Browser acceptance includes
all seven workspaces at 1920×1080, 1440×900, and 1366×768, plus queue/inspector switching at
1100 CSS pixels. Validate production-connected permissions and writes separately from fixture QA.

## Work-first Portfolio and Reporting

Portfolio opens on selectable holdings before the supporting retained-record explorer and
readiness handoff. Reporting opens on its selectable daily work queue before period production
tools. Their compact data-confidence disclosures keep source, scope, freshness, completeness,
and blockers visible; expanding them reveals explanations and recovery actions. The existing
native disclosure pattern also retains full Portfolio readiness and Reporting production tools.

Reporting queue selection uses `reportingWork` in the URL, preserving other query parameters
and the hash. The selected item owns the inspector's evidence and actions. Removed or unknown
items are explicitly unavailable, and changing financial scope clears the prior selection.
The shared dense-row keyboard contract supports row selection, detail focus, and return focus.
`DenseDataTable` marks its scroll viewport `data-overflow-end` while columns are clipped on the
right and fades that edge, so wide tables show that more columns sit beyond the visible ones.
Short labels (`type-label--caps`, `eyebrow-label`) use light caps in the body face; monospace
stays on figures, IDs and code. Every dropdown uses `Select` from `@/components/ui/select`, and the
`rawSelects` ratchet in `scripts/design-system-ratchets.mjs` (alongside `monospaceCapsLabels`) keeps
hand-styled native selects from growing back.
The shared inbox (Today and `OperatorTriageQueue`) filters by owner (Everyone, My items,
Unassigned; saved views that carry the older `mineOnly` filter still restore). Its queue keys
come from `QUEUE_KEY_BINDINGS` in `src/lib/keymap.ts`, which the `?` sheet lists read-only below the
editable global shortcuts (queue keys are not rebindable): j/k move,
a assigns, c acknowledges and s snoozes; each opens the reviewed dialog that requires a reason,
and a blocker still cannot be snoozed. On Today, workspace signals have no owner, so the "Assigned
to me" choice hides them. The reconciliation break queue keeps its own map in
`src/lib/queue-keyboard-map.ts`.
Trial balance offers two posted-period comparisons through `AccountingPeriodComparison`: "Vs prior
period" (movements, matching the per-period trial balance on that screen) and "Closing balances vs
prior close" (`measure="ClosingBalances"`, cumulative balances against the prior period's full close).
The client and panel refuse a response whose `measure` differs from the request, so movements are
never shown under a balance heading.
Close Cockpit shows a close board (`src/lib/close-board.ts`, `CloseBoard`) built from the loaded
close plan's own tasks: columns are calendar days after the period end (T+0), and each card shows
the task's owner, status, blocker and dependencies by name, with met dependencies struck through.
A task is overdue only when its due date has passed and it is not signed off; a task without a
calendar due date is listed separately, never placed on a guessed day. No plan, no board.
Headline KPIs draw a sparkline only from a producer-supplied `history` (`MetricSparkline` in the stat
strip, `lib/metric-history.ts`): the latest run of established days, at least two, never bridging a
gap, with a screen-reader description. The open-breaks KPI carries the history only when its last
point equals the count it shows. Source-metric KPIs (for example timing drift) show the producer's own
figure and carry its history unchanged; the producer ends the series on that figure.
A posted journal entry recorded from an execution shows its lineage on the journal-entry detail
(`JournalExecutionLineage`): strategy run (Run Ledger link), order (Trading › Orders `?orderId=`),
fill (identifier only; it has no page) and the entry itself. The other way, Trading's order evidence
lists the order's ledger postings (`OrderLedgerPostings`): the book is the one whose fund-structure
node is exactly the order's account, otherwise the operator chooses it; the lookup uses the order id
and each GUID fill id, merged by journal entry.
The Data overview's provider verification history is linkable: `?verificationConnection=`
selects an exact connection and `?providerFamily=` its family's first connection (matched on
`providerFamilyId`, never on display names; otherwise the first loaded connection), anchored at
`#provider-verification-history` (`src/lib/provider-history-link.ts`). A degraded provider item
in Today's queue that carries a `providerId` opens that history; one without an id keeps the
provider trust list.

`src/lib/workstation-features.ts` supplies wired browser destinations to both sidebar navigation
and local command search. Purpose descriptions and search-only aliases expose intents such as
cash forecast, statement import, historical prices, and running reports. Local destinations remain
searchable when remote command or entity search is unavailable; unwired routes stay excluded.
Command search also looks up instruments, retained brokerage positions, journals, governed report
runs, reconciliation cases, statement runs, and close workflows. After the typing pause, the server
checks the session's family permissions, retained ownership, and applicable scoped grants or report
audience. Exact record IDs precede identifier and name prefixes. Each result shows its scope,
as-of posture, status, and a link that opens the selected record in its own scope.
Accounting onboarding searches open the existing External GL surface, which hosts the bounded
onboarding workspace and its retained comparison and readiness evidence. Its shadow-mode section
(`accounting-screen.onboarding-shadow-panel.tsx`) covers shadow-book designation, incumbent
opening-balance upload and the combined multi-source report (per-line source, uncovered kinds),
per-period agreement, explanations for both opening breaks and period differences, the parallel-run
certificate and promotion; tables use the shared `DenseDataTable`. The close command center sends a
`shadow-agreement` close-readiness blocker to the same External GL onboarding route.
From 1200px the masthead is one 48px row: the environment badge leads with the never-shrinking
session environment and adds the data qualifier only when the data is not confirmed real
(`PAPER · SEEDED`; LIVE uses the alarm-red `--live-env` token and follows the resolved session, not
the workspace bootstrap), the attention pill names the worst open issue, and desktop launch is an
icon button with the same accessible name. Between 981px and 1199px operator controls take a second
row so search stays readable.

### Status signals

The shell shows status in four places, all derived from one attention state so they cannot
disagree:

- **Environment badge** (masthead): `PAPER`, `LIVE` or `DEMO`, plus `SEEDED`, `SIMULATED`,
  `SAMPLE` or `UNKNOWN` when the data is not confirmed real. It says what the operator is looking
  at and never changes colour for an issue. A first-run sample workspace is folded into the same
  label, so there is no separate sample-data chip. Build, environment, provenance and provider
  facts are in its disclosure.
- **Attention pill** (masthead): the worst open issue across the workstation with a count of the
  rest, or `All clear`. It always opens Today. The count matches the queue count beside `Today`
  in the sidebar; a provider warning or failed workspace area that is also queued is counted once.
- **Attention count** (`src/lib/attention-items.ts`): the sidebar badges, the pill's count and
  Today's queue count one list of `AttentionItem`s (source, severity, owner, due time, snoozed),
  built from the Control Tower's workspace signals and the shared operator inbox, which the shell
  reads once and passes to Today. The one rule is `needsAttention`: blocked + action, excluding
  snoozed. A work item present in both sources is listed once, as the inbox item. Per-source and
  per-workspace counts are filtered views of that list, so they add up to the total; Today's
  default "Needs attention" view lists exactly the counted rows and "All items" adds informational
  and snoozed ones. Do not count attention with a rule of your own. Part-of-whole KPI values name
  their population through `formatCountOfTotal` ("1 of 2 providers").
- **Page status row** (`OperationalTrustSummary`, rendered by `StatusRow`): one line that reads
  `All sources current` or names only the facts that are not ready
  (`Scope: none selected`, `Freshness: 187d stale`). The per-fact breakdown, with detail and
  recovery actions, is behind `Details`. Shell source issues (provider posture, unverified
  provenance, workspace data that did not load, degraded host) are the pill's to name: the row
  lists them only under `Details` (`contextFacts`), and when the page's own facts are ready it
  reads `This page's sources are current · N workspace issues in the trust strip`, so it never
  says `All sources current` under a warning pill and never repeats the pill's items.
- **Status bar** (footer): Sync and the page's Freshness only; it never repeats the pill's issue.

Rules worth knowing when adding a signal:

- Anything short of `ready` is an issue and is named; `ready` facts are never listed in a summary
  line. Blocked outranks review, which outranks pending/unknown.
- Declared demo data on a Paper or Demo session is not an issue (the badge names it). Provenance
  that was never confirmed needs review; non-real data in a LIVE session blocks.
- LIVE is identity, not a warning.
- Any request failure the status bar's Sync item reports as an error is a blocked `Workspace data`
  signal: a workspace area that did not load, or a bootstrap request (session, host status, shared
  counts) that failed while the workspaces loaded. The pill never reads `All clear` beside a Sync
  error. A missing workflow catalog alone needs review.
- The leading decision is the worst queued item by tone and does not depend on the route, even
  though Today lists its queue finance-first.
- New shell-wide signals belong in `buildAppShellAttentionState`; page-specific facts belong in the
  page's `OperationalTrustSummary`. Do not add a status indicator that computes its own tone.

Workspace routes open on their own job: the route heading leads, the workspace KPI strip follows it,
and the sidebar is the only sub-route navigation (Trading, Portfolio, Strategy and Data no longer
repeat it as an in-page tab strip; Data's Backfill queue has its own sidebar entry, and Options
screening is a sidebar entry rather than a Market Data desk tab: `?view=options` renders it alone and
the sidebar, heading and breadcrumb name that view). Accounting's sidebar lists the seven
`primary` destinations in `src/lib/accounting-navigation.ts`; the rest sit behind a "More"
disclosure that opens itself when the current page is one of them, and every destination stays in
command search. Off the Trading
overview the brokerage recovery panel is one blocked-state row with a Review link to the full panel,
and nothing once evidence reconciles. With no fund account in scope and a brokerage environment that
is known and not live, the panel and row are a neutral setup state with a "Choose account" action;
a live, unknown or failed state keeps the blocked row. The sidebar pins `Today` (the Daily Control
Tower) above the seven workspaces and shows per-workspace attention counts from
`selectDailyControlTowerQueueItems`, the same selection the Control Tower lists as the workspace-signal
rows of its one Today queue grid (shared inbox rows in that grid are not counted); each count is part of its link's accessible name, the badge sits beside
the link so the visible label stays in the name, and the link's tooltip names the unit
(`3 items from Accounting in Today's finance queue`).

## Purpose

Accounting balances and materiality labels format amounts using the supplied currency code, including signed values. Currency codes appear once even when the formatter emits the code as its symbol, and negative zero renders as zero.

Browser workstation dashboard is the active browser operator workstation.

## Layer responsibility

This module owns the browser UI source for operator workflows. Keep shared contracts and read-model
logic in `src/Meridian.Ui.Shared` or `src/Meridian.Ui.Services` when the same behavior is consumed
by desktop or host surfaces.

The PRD-109 contract parity gate enforces portfolio and position ownership scope, portfolio
accounting policy and source provenance, and the execution mode on fill and attribution summaries.
Keep the TypeScript declarations aligned with `StrategyRunReadModels.cs`; nullable source
references remain nullable, while required policy and mode fields must also be present in fixtures.

The browser workstation visual system uses Meridian Design System 4.3.0's
paper/plate/well hierarchy, graphite chrome and primary actions, independent blue
focus/selection/link roles, terracotta brand/scenario signal, and local IBM Plex
Sans/Mono typography. Light and dark appearances resolve through semantic roles. Keep
visual changes on the shared tokens and primitives in `src/styles/index.css` and `src/components/ui/`
instead of introducing one-off screen styling.

## Key folders and files

- `src/` - React/TypeScript workstation source.
- `src/app-shell.command-palette.ts` - app-shell command-palette trigger and keyboard shortcut view models.
- `src/app-shell.development-fixture-notice.ts` - app-shell no-host demo-data notice and evidence path view models.
- `src/app-shell.route-focus.ts` - app-shell route announcement, document title, and hash-target focus view models.
- `src/app-shell.route-target.ts` - focus and scroll for direct links, late destinations and the workbench fallback.
- `src/app-shell.status-panel.ts` - app-shell bootstrap, degraded workspace, and recovery status view models.
- `src/app-shell.trust-strip.ts` - app-shell environment badge plus build, mode, source, and provider posture view models.
- `src/app-shell.attention.ts` - the single shell attention state behind the masthead pill, page status rows, Today, and the status bar.
- `src/lib/status-signals.ts` - the one rule that ranks status tones and summarizes a set of status facts.
- `src/app-shell.workflow-continuity-types.ts` - shell workflow-continuity view model contract.
- `src/screens/operations-continuity-screen.date-format.ts` - retained UTC timestamp and due-date formatting used by the Operations Continuity view model.
- `src/components/ui/` - shared Meridian Design System primitives, including buttons, inputs, selects, badges, tooltips, dialogs/modals, sheets, checkbox/toggle, breadcrumb, form rows/grids, tabs, status banners, context menus, multi-select, toast, and panel surfaces.
- `src/design-system/assets.ts` - dashboard bridge for the checked-in `Meridian Design System/` package, centralizing brand and workspace icon imports before app-shell or navigation components consume them.
- `src/assets/` - browser-bundled brand and icon copies from the `Meridian Design System/assets/` source package, including the app icon and PNG tile.
- `src/types.ts` - compatibility barrel for browser DTO mirrors. Add new domain-specific DTO mirrors under `src/types/` and re-export them from this file instead of growing the barrel directly.
- `src/types/corporate-action-inbox.ts` - corporate-action source proposals, durable case projections and retained election cutoffs; `workstation-7.ts` keeps compatible named type exports.
- `src/lib/dev-fixtures.ts` - compatibility facade for no-host fixtures. Add new screen or domain fixture payloads under `src/lib/dev-fixtures/` and register them through the resolver map instead of adding another large block to the facade.
- `src/scenarios/` - typed response scenarios shared by URL previews, Vitest, and Playwright screenshots. `accounting-payload.ts` owns the accounting payload; `accounting.ts` owns its normal, empty, delayed, forbidden, and failed variants.
- `src/test/scenarios.ts` - strict scenario installation and request coverage assertions for Vitest.
- `package.json` - dashboard build, test, and tooling commands.
- Test files - browser workflow and component coverage.

Legacy `/overview/*` links remain compatibility redirects in the app shell. The retired overview
screen, Today panel, and unrouted Settings admin operations console are recorded as comment-only
tombstones under `archive/code/src/Meridian.Ui/dashboard/src/screens/` until the 2026-09-11 archive cleanup (`982eea2d`) removed `archive/code/`; [the last copies](https://github.com/rodoHasArrived/Meridian-main/tree/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/code/src/Meridian.Ui/dashboard/src/screens) remain in history.


## Financial tables, forms and density

In a `TableWorkbench`, open **Columns** (or **Table options** in a compact queue).
Use the arrows to move a field with its values and totals. Checkboxes control optional
fields. The width list sets a minimum in pixels. Drag a header divider for a custom size,
or enable **Tab through column dividers**, focus a divider and press Left or Right to
adjust by eight pixels. Shift changes the step to
32 pixels. Escape cancels a drag. Home or a double-click restores automatic sizing.
A wider financial value can still expand its column. Explicit sizes favor horizontal
scrolling over hiding lower-priority fields. The first column unpins when it would
cover more than 55% of the viewport inside the table.

**Reset columns** restores the table defaults. Saved table views keep the visible field
order. Width and pin choices apply while the table is mounted. Exports retain the
existing distinction between the complete authorized source and the displayed values.

Choose Compact, Default or Spacious in **Settings → Preferences**. Select **Use for this
session only** before trying another spacing. Clear it to restore the saved preference.
Temporary spacing lasts until a reload or a preference update. Virtualized tables
retain their row-height limits. Shared forms and chart headers follow the spacing.
`FormRow` associates a single supported field with its label, help, error and disabled
reason. In rows with multiple controls, supply individual accessible names and descriptions.

With the Vite server running, use `npm run verify:financial-ui -- /tmp/financial-ui`
with the same port and Chromium environment variables as `verify:shell`. The check
uses synthetic holdings and a separate component sample for themes, validation feedback,
and a chart with a missing observation. The accessibility scans cover the sample and a
column control. They do not certify the entire application.

## Chart accessibility contract

`ChartCard` labels a figure with its title and pairs each readout label with a value.
A missing readout displays the shared unavailable label and a zero remains visible.
`TimeSeriesChart` pairs a wrapping key with line patterns for comparisons. Explicit
line styles take precedence. Null and non-finite observations interrupt the line.

Strategy equity-path comparison is composed by `strategy-screen.equity-paths.tsx` and
`strategy-screen.equity-paths.view-model.ts`; the run-library view model retains its existing
exports. The chart set remains separate from Compare, Diff and Promote selection.

The SVG charts in `src/components/charts/` (`EquityCurve`, `TimeSeriesChart`,
`Histogram`, `DepthChart` and the bar charts) render through the shared `ChartSvg` frame in `chart-a11y.tsx`, draw at
their measured size (`useChartSize`) so text is not stretched, and share these props:

- `ariaLabel` names the graphic. Each chart defaults to a generic type label, so screens should
  pass a specific one (run, symbol, or study) and must not wrap the chart in their own
  `role="img"` element.
- `ariaDescription` carries the takeaway (range, extremes, final values) as the accessible
  description.
- `accessibleData` (`{ caption?, columns, rows }`) is required and renders a visually hidden table
  beside the graphic. Pass a memoized reference for long series. Pass `"shown-in-page"` instead
  when the same values are already on screen as a table or list.

Charts with crosshair callbacks render the keyboard slider from `chart-interaction.tsx` as a
sibling of the image inside a `role="group"` svg, never inside `role="img"`, and the slider shows
the `--focus-ring` outline on keyboard focus. Coverage lives in `charts.test.tsx` and the
Portfolio, covered-call, Live Quotes, and Strategy screen tests.


## Dense row detail accessibility contract

Dense row lists that drive an adjacent detail panel must use the shared contract in
`src/components/meridian/dense-row-detail-accessibility.tsx` through `DenseDataTable` and
`DenseRowDetailPanel` instead of screen-local keyboard or ARIA implementations.

The contract standardizes:

- Arrow Up/Down, Home, and End as row focus plus selection movement.
- Enter and Space as row activation that selects the focused row and hands focus to the controlled
  detail panel.
- Escape from a detail panel as the return path to the selected controlling row.
- `aria-selected`, `aria-expanded`, and `aria-controls` on selectable rows, with labelled,
  programmatically focusable detail regions that announce updates politely.
- A table-scoped live region that announces selection changes and panel refreshes.

Current dense-row detail consumers covered by regression tests include Portfolio positions,
Portfolio run evidence, Trading recent fills, Data backfill queue rows, Data export rows, and
Security Master lots. The Daily Control Tower's Today queue uses the same table/inspector contract,
including row selection, focus handoff, and Escape return behavior: a workspace-signal row opens its
evidence rail and a shared-inbox row opens its triage rail.

The Data backfill workstream reads `/api/backfill/executions` as the durable remediation evidence
source. Its remediation SLA queue keeps server-owned tier, deadline, status, provider, workflow,
owner-assignment, outcome, and compatibility-derived provenance visible, with operator sorting on
SLA tier and deadline. Live provider-attempt progress remains a separate bounded projection so a
dropped transient notification cannot erase the retained execution/SLA record.

The workbench owns its scrollport and the containing block for absolute accessibility text.
Off-screen table captions stay available to assistive technology without expanding the outer
document into a blank page. Desktop workstations retain internal scrolling; the existing zoom
layout retains page scrolling.

## Important workflows

From the repository root, use `npm run dev` for the seeded backend with watch/restarts and Vite
hot reload, or `npm run dev:fixtures` for explicit fixture-only responses without a backend.
Backend-connected errors never fall back to fixtures. See the
[browser development launcher](../../../docs/engineering/web-development.md) for prerequisites,
port options, readiness, shutdown, and manual acceptance checks.

For a deterministic accounting preview, open
`http://127.0.0.1:5173/workstation/accounting/reconciliation?scenario=accounting.normal`
in a fixture-only session. The [shared browser scenario guide](../../../docs/development/browser-scenarios.md)
lists all five selectors and explicit HTTP statuses, strict test behavior, and screenshot commands.
Changing the first reconciliation queue row's `strategyName` in `src/scenarios/accounting-payload.ts`
updates the preview, production-component Vitest expectations, and screenshot readiness from one edit.
Screenshot scenario selection keeps the selected route's headings and selector checks; populated
Close plan approvals captures keep approval readiness instead of waiting for reconciliation strategy names.

The browser workstation exposes `/accounting/entity-setup` for the shared fund-structure setup wizard. The feature posts drafts to `/api/fund-structure/setup-drafts/validate` for validation and preview, then `/api/fund-structure/setup-drafts/create` for review-and-create instead of reimplementing setup orchestration in React.


This is the active operator UI lane; keep shared contract compatibility with retained WPF consumers. Security
Master Governance detail uses the workstation trust snapshot's `scheduleBook` and
`openLotReadModel` projections for cash-flow schedules, factor provenance, and open-lot exposure
review. For a Bond that declares a call or put schedule the server sends `Call`, `Put`,
`CallNoticeDeadline` and `PutNoticeDeadline` schedule rows; the last three have no label entry and are
shown by their type name, and a notice-deadline row has no pay date, so its effective date is shown.
Open-lot rows render explicit Long/Short direction in the table, detail panel, and accessible
row description rather than inferring direction from the positive lot quantity.
The Settings workspace also owns the browser asset-profile governance surface for custom Security
Master assets: it reads approved profiles, drafts profile variants from starter templates, submits
approval/rollback lineage actions through the shared Security Master endpoints, and creates
profile-backed `CustomAsset` records pinned to the approved profile version. React should keep this
as a thin orchestration surface over shared DTOs and API validation; do not add browser-local
scripted validation rules.
Settings also renders the scoped-access assignment console over the shared Auth API. The browser
lists active or revoked assignments, grants principal authority with role, optional profile, scope,
permission names, effective dates, approval-limit metadata, segregation-of-duties rule text,
rationale, and correlation metadata, and revokes assignments with the current assignment version so
optimistic-concurrency and audit evidence remain server-owned.
Settings also exposes the Admin Ops task console over shared maintenance, storage, retention,
cleanup, schedule, and data-package endpoints. React renders returned posture, command results, and
typed package/schedule evidence without inventing local maintenance policy or retention decisions.

Evidence Workbench consumes the shared Evidence Vault request-list and document queue endpoints. The
same intake queue is reachable from the Accounting and Data workspace subnavigation, while the
legacy Reporting evidence route remains a compatible evidence-packet entrypoint. The
browser renders retained documents with classification, source hash, typed channel/source, actor,
tenant/scope, extraction status, reviewer state, linked operational objects, open support-request
count, support-only authority posture, and manifest links, while keeping intake and readiness policy
in shared contracts/endpoints.
When the statement-run service returns nothing, the reconciliation desk derives run rows from the
reconciliation queue. The queue carries break and case counts but no match totals, so derived rows
report match counts as not reported (`—`, with the reason on the row) rather than printing the
placeholder zeros, and the Positions, Cash, and Transactions detail tabs drop their badge and say
the totals were not reported instead of crediting the reconciliation service for them. A
service-reported run that genuinely matched nothing still reads `0`: zero and unknown are different
facts in a reconciliation.
Statement import previews an uploaded file against the fund account and reporting period from the
Commit import form, so the panel cannot parse anything until those fields are complete. That
dependency is stated on the panel: selecting a file with the form still blank names the outstanding
fields instead of silently doing nothing, and the commit control reports the same fields rather than
asking for a preview it is holding back. Picking a connector fills Source institution from that
connector's display name when the field is still blank; fund account and period are never guessed.
Statement import accepts either a bounded file upload or a remote fetch through a fetch-capable
provider connection. The scheduled-fetch tab previews remote activity with the same canonical
column-confidence and per-kind breakdown as file import, then lets operators create, edit, pause,
delete, refresh, or run persisted schedules with an explicit broker/custodian classification without
collecting credentials in the browser. Run-now
results render the shared Evidence Vault and reconciliation routes. File-import commit results also
render Evidence Vault identity, the Evidence Workbench route, reconciliation route, and structured
account-margin, activity-completeness, option-lifecycle, tax-lot, and borrow evidence retained beside
the canonical CSV. `/accounting/margin-control` projects that retained evidence across accounts and
prime brokers, compares provider-authoritative values with a labelled Meridian shadow estimate, and
permits durable end-of-day certification only through the shared permission-checked endpoint.
reconciliation case links directly from the commit response, including status, priority, reason,
and suggested next action. The browser blocks file commit while preview errors remain, so operators
can move from imported custodian/broker source to retained proof and exact casework without
browser-local routing rules or avoidable server rejections.
The request-list queue renders typed close, audit, tax, report-package, and operational-event family
badges beside each frozen support list so operators can distinguish close binder blockers from audit
or report-support package gaps without parsing manifest JSON.
Selecting a retained document opens a read-only review panel with reviewer notes, source metadata,
immutable source-record receipt, extracted fields for human confirmation, human-confirmed field
counts, authority boundary, object links, audit events, support-request context, and manifest access
without introducing browser-owned approval or accounting mutation.
Operators can also retain an uploaded document, local-file path, or imported-file reference from
the selected evidence subject, classify it, record actor and tenant/scope metadata, set extraction
and reviewer state, and attach one linked operational object before the shared vault intake
endpoint copies the payload and computes the source hash. The intake form exposes the v1
document-classification vocabulary, `Pending` extraction posture, and linked fund, account, period,
close, reconciliation, journal, report, instrument, and portfolio object targets; it leaves `Accepted`
review out of first-pass intake because accepted evidence must pass through the shared review
endpoint with human-confirmed fields.
When an operator accepts a retained document from the browser, the shared review endpoint receives
human-confirmed extracted fields plus the immutable source-hash field so accepted evidence is not
represented by a status-only transition; the retained document authority still cannot approve,
post, certify, or release.
The TypeScript contract also mirrors `EvidenceDocumentIntakeChannelDto` and
`EvidenceDocumentIntakeSourceDto` so uploaded, email, SFTP, API, portal-download, local-file, and
imported-file reference intake use the same shared channel/source vocabulary. Browser intake keeps
email, SFTP, API, and portal-download as upload-backed adapter seams in v1: operators retain the
document bytes and typed source URI now, while later connector implementations can fetch from those
channels without changing the retained source-record shape.
The TypeScript vault identity mirror includes the public `manifestSnapshot` so browser close,
report, audit, and tax package views can inspect frozen package documents, support requests, object
links, typed request-list family, typed frozen package family, and content hash without parsing
retained manifest JSON.
Manifest export results surface that typed frozen package family directly, so operators can tell
whether the retained package is a close binder, audit packet, report support package, tax support
package, or operational-event support package before opening the manifest file.
The browser DTO mirror also preserves `documentSnapshots` on Operations Continuity close-package
requests and publications so close binder documents can be frozen by Financial Operations instead
of recomputed in React.
The browser route catalog, endpoint helpers, DTO mirrors, and API client also expose the shared
v0.19 provider-integration runtime for template catalog/detail, OpenAPI import, setup-save,
activation-readiness, dry-runs, activation, monitor, sync-run history, sync planning, due-sync
execution, schema-drift checks, staging review, identity resolution, promotion readiness,
reconciliation handoff, quarantine review, quarantine resolution, and quarantine replay. Browser
screens should consume those shared endpoints when binding setup and review panels instead of
deriving provider runtime state locally.
The Settings Provider Connection Center now loads the shared provider-integration monitor,
sync-run history, sync plan, staging review, identity-resolution preview, promotion readiness,
reconciliation-handoff history, and quarantine review on demand per routed connection. Retained
staging, identity, quarantine, promotion, and handoff evidence stays service-owned while the browser
surfaces the operator review posture beside credential and routing status. The runtime panel can
seed an OpenAPI draft manifest, run due read-only sync capabilities, create reconciliation handoff
evidence for unhanded promotion-ready staging rows, record retained quarantine-record decisions for
review-only, replay-after-mapping, ignore-provider-record, and mark-as-cash-position actions, trigger
the shared quarantine replay endpoint for the currently retained quarantine batch, and show the
backend-computed pending, decisioned, replay-requested, ignored, and cash-position posture counts
after evidence reload.

No-host browser previews must keep fixture data visibly labeled as demo data. The masthead's compact,
non-dismissable provenance strip routes operators through the typed demo evidence path: watchlist,
live quote evidence, trading readiness, and provider setup, while keeping retry-to-live behavior
available. Do not add a second full-width seeded-data warning below the masthead.
The masthead environment badge carries the visible provenance label, so `DataProvenanceBanner`
renders as a 4px top-edge stripe with the same status role and full text for assistive technology
(`labeledInMasthead`). LIVE sessions, unresolved sessions and `unknown` provenance (it carries the
retry) always keep the full-width banner.
The app-shell data-provenance badge combines the server-owned `/api/demo/mode` response with actual
fixture usage. Explicit demo or fixture data always wins over a nominal live posture, and a missing
or malformed mode response fails closed to simulated/unverified rather than being presented as real
provider data.

Refresh-capable browser modules use the shared `useRequestLifecycle` hook for request versioning,
stale response discard, unmount-safe state updates, AbortController handoff, and retry/backoff status
metadata. Keep overview bootstrap, live quotes, backfill preview/run, trading readiness handoffs, and
command-triggered refresh paths on that lifecycle instead of adding ad-hoc revision refs.

Shared workflow targets must land on the same operator lane as WPF. `FundTrialBalance` resolves to
the browser accounting ledger route (`/accounting/ledger`) so Lane B/W3 continuity actions from the
shared workflow registry do not collapse to the accounting root.
Browser workflow target routing accepts the desktop compatibility page tags
`ResearchShell`, `DataOperationsShell`, and `GovernanceShell`, but materializes them as canonical
browser routes under `/strategy`, `/data`, and `/accounting`.
Trading readiness work-item actions consume shared route metadata when it is specific enough to
resolve locally. Execution-control and promotion-review items carrying the shared
`/api/workstation/trading/readiness` route land on `/trading`, while paper-replay items keep the
session replay panel hash target so replay verification remains directly actionable. This is the
browser PaperSession route handoff covered by `DIA-BROWSER-WORKSTATION` and
`DIA-PAPER-SESSION-REPLAY`; keep route changes aligned with those diagram records.
Broker execution reconciliation readiness from the shared Trading payload is rendered as a
broker-order checkpoint in the readiness console and a Trading summary row when present; critical
broker/OMS parity work items route back to the Trading readiness surface instead of being treated as
anonymous inbox rows. The browser also renders shared live-operation readiness as its own Trading
summary row and Operator Readiness Console checkpoint, using `LiveOperationBlockers` instead of
promoting paper-ready posture into live readiness. When the shared payload carries
`LiveOperationRequirements`, Trading summary rows also show each W7 requirement from the
service-owned matrix so browser copy names the exact trusted-data, reconciliation, governance,
rollback, retention, or broker-parity evidence gap. Eligible live promotion evaluations also
project the full W7 checklist instead of the paper baseline alone, including broker execution
reconciliation evidence before the approval request can carry a live-ready checklist. The browser
promotion form keeps retained evidence references as an explicit operator-entered field and
validates live approvals against the checklist tokens instead of fabricating evidence from the
checklist alone. Live evidence references must include retained evidence after each `TOKEN:` prefix,
and the live-override reference must name the active override id before the form can submit.
The Trading order ticket also carries the active normalized `fundAccountId` into order-submit
mutations so the execution-layer live-readiness gate evaluates broker sync and broker/OMS
reconciliation against the same account scope shown in the browser readiness payload.
Close-position confirmations use the same normalized `fundAccountId` for keyed position action
mutations, while non-GUID broker labels are omitted so account scope is not inferred from display
text.
Accounting reconciliation break detail preserves shared queue metadata such as exception route,
tolerance profile, priority, SLA badge label/tone, age band, root cause, resolution code, last
comment excerpt, comment/evidence counts, related-case counts, required sign-off role/status,
source origin/fingerprint, and decision note so browser recovery posture matches the WPF desktop
Fund Ledger detail panel without reimplementing casework rules.
Accounting reconciliation casework actions now consume the server-owned verified outcome on every
assign, resolve, waive,
supersede, comment, and lifecycle transition. The queue exposes item-level value, quantity, and
cost-basis measures, exact fund/book/period/as-of scope, continuity blockers, immutable evidence and
approval lineage, and conflict-safe replay receipts. Browser success UI is driven only by
`Succeeded` or `CompletedWithWarnings`; `Blocked` and `Failed` retain recovery guidance and do not
optimistically mutate local state. Material waiver or supersession remains unavailable when the
server cannot resolve independent approval evidence.

Accounting reconciliation narratives use canonical Accounting review language while retained
Governance view-model names remain compatibility seams.
Accounting reconciliation statement runs now use the shared statement-run endpoint/client seam for
broker or custodian, account, period, status, validation, match, break, case, and import timing
read models; React components only render these values and do not reimplement matching, tolerance,
validation, or case-state rules.
The Accounting external-GL panel renders the shared accounting-system reconciliation evidence
packages for external import, Meridian ledger support, and GL tie-out posture when the API returns
them, keeping package readiness and required actions service-owned rather than deriving package
state from browser table rows.
The panel also renders provider-by-provider import posture from the shared AccountingSystem provider
catalog, so QuickBooks, Xero, NetSuite, and fixture providers show read-only import capabilities,
credential state, retained mapping-profile coverage, and live-posting-disabled posture before an
operator prepares a guarded export package.
The same panel now reads external GL mapping profiles from the shared AccountingSystem endpoint,
shows certified account and dimension coverage beside the reconciliation, and posts guarded export
package requests with mapping, reconciliation, fund, period, and evidence context. It can also post
the retained export package id, reviewer notes, and evidence to the shared export certification
endpoint. The returned package is retained as a review artifact with generated mapped export lines,
certification, validation state, and a controlled manifest hash; certification evidence must
identify the retained export package id or exact export period before Financial Operations will
certify it. The browser also renders export
safeguards for balanced reconciliation, certified mapping coverage, critical package blockers,
manifest hash/line retention, and disabled live-posting posture while shared policy remains
authoritative. Live external GL posting remains disabled by shared policy and is not inferred in
React. The same panel queries retained guarded export package history for the selected provider,
fund, and ledger book, then renders certification state, evidence count, validation issue count,
period, created timestamp, and disabled-posting posture so operators can review prior export
artifacts without re-entering package ids.
The Accounting screen also carries a stable Investment Accounting Transaction Lab panel view model
so the browser renders the Books Before Broker preview entry point without crashing while endpoint
request wiring remains a follow-on workflow.
The Accounting workspace workflow launch strip is derived from the Accounting view model and shared
route catalog, covering setup, journal entries, ledger review, reconciliation, exception casework,
Security Master readiness, approvals, and retained evidence packaging without browser-local close
state.
The Accounting Configure workstream at `/accounting/configure` renders the shared Accounting Rules
Studio from `AccountingRulesStudioDto`, `PostingRuleDto`, `RuleDryRunResultDto`, and rule-test suite
DTOs: server-computed rule counts, promotion queues, activation readiness, effective dates,
priority, dimensional scope, event predicates, grouped `All`/`Any` predicates, formulas, allocations, generated posting metadata,
retained versions, promotion approvals, dry-run preview results, saved regression cases, and
regression test-case results are browser projections over the shared configuration service rather
than client-local rule logic. Operators can duplicate the selected posting rule into a
promotion-gated draft through the shared posting-rule upsert endpoint; the browser clears carried
approval state, retains browser evidence links, selects the returned draft rule, and lets service
validation/audit own the canonical workspace state. Rule mutation, promotion approval, and
regression-test actions carry the active `ledgerBookId` so book-scoped configuration changes do not
fall back to fund-level rules while the operator is working inside a selected ledger book. Operators
also see setup-readiness rows from shared validation; a missing registered ledger book is surfaced
as the critical `configuration.ledger-book-missing` activation blocker instead of being hidden in
the generic validation list. Retained migration run artifacts render their canonical fund, book,
entity, cost-center, counterparty, and external-GL dimensions so dimensional backfill proof is
visible in the same browser control plane that consumes the shared readiness blocker codes.
Tenant-administration setup in this browser workstream retains structured approval-queue and
dimension-mapping configuration in the shared accounting tenant-administration profile, including
provider id, Meridian/provider dimension rows, and evidence requirements instead of a checkbox-only
readiness claim.
Operators
can apply the selected dry-run source
event as a required predicate through the same shared upsert route, replacing stale event-kind
predicates, clearing stale promotion approval, and requiring fresh promotion before activation.
Operators can apply the selected dry-run amount as a required amount-threshold predicate through the
same shared upsert route, which updates the retained rule definition, clears stale promotion
approval, and requires fresh promotion before activation. Operators can also apply the selected dry-run date as the retained rule effective start,
with stale promotion approval cleared before the updated effective window can activate. Operators
can capture dry-run generated posting lines back onto the selected rule through that shared upsert
path, turning template-derived previews into retained multi-line generated posting definitions that
require fresh promotion. Operators can also apply a dry-run generated posting amount back onto the
matching retained rule formula through the same upsert path, clearing stale promotion approval before
the recalibrated formula can activate. Operators can apply unambiguous generated posting dimensions
onto retained allocation targets when formula-linked generated postings produce deterministic target
scope, again clearing stale promotion approval before activation. Operators can apply unambiguous
fund, entity, instrument, counterparty, cost-center, tax-lot, and external GL dimensions from
generated posting metadata back onto the retained rule scope through the same upsert path, with stale
promotion approval cleared before the scoped rule can activate. Operators can raise the selected
rule priority through the same retained upsert path, clearing stale promotion approval before the
reprioritized rule can activate or be duplicated into a draft. Operators can also archive the selected posting rule through the same
upsert route so obsolete rules leave active matching without deleting retained history or bypassing
audit evidence. Operators can save the selected dry-run preview as a retained regression case through
the shared test-case endpoint, including browser evidence links, the selected rule version, and expected generated posting-line
assertions copied from the dry-run preview, and the refreshed workspace becomes
the source of truth for saved cases. When saved cases exist, the browser lets the shared service
execute the persisted workspace suite instead of rebuilding temporary cases locally. Promotion
approval controls use the shared promotion-approval route so stale rule versions, missing approver
notes, weak evidence, missing saved current-version regression coverage, and failing saved dry-run
assertions are rejected by the service before the retained version snapshot is updated;
the Accounting Rules Studio toolbar updates from the returned workspace rather than fabricating
approval state locally. The selected-rule detail also renders a promotion readiness checklist for
version history, approval evidence, saved regression coverage, latest suite result, generated
posting lines, dimensional scope coverage, and the activation gate. Activation controls surface the
shared readiness blockers for promotion-gated rules, including missing approved promotion evidence,
missing current-version saved regression coverage, and the latest failing rule-test suite. Direct
Rules Studio callbacks for duplicate draft, archive, promotion approval, and activation now return
the same disabled reasons before shared-service mutation when no active rule is selected, promotion
is already approved, or activation blockers remain.
When shared validation reports a missing selected ledger book and the workspace includes a
server-derived setup candidate, the browser Accounting Configure surface can create the ledger book
through the shared `/api/ledger/books` endpoint and then refresh the workspace; React does not infer
fund-structure node ids, accounting basis, or policy ids locally.
The same surface now renders a ledger-book administration catalog from the shared configuration
workspace, showing the selected book, available books, fund/entity scope, basis, currency, policy,
description, and update timestamp before production-readiness review so operators can inspect
which book is being certified without relying on hidden fund-level context. When operators save tenant-administration controls with book
administration enabled, the browser adds a retained tenant-admin evidence reference for the selected
`ledgerBookId` unless the operator already supplied one, keeping the setup editor aligned with the
shared production-readiness gate for multi-ledger administration. The browser tenant-admin setup
editor persists chart administration, Rules Studio test/promotion, close setup, provider mapping,
tenant/company/report-group setup, audit review, bulk import/export safeguards, performance
validation, recovery runbooks, ledger-book administration, posting-rule authoring, approval queues,
dimension mapping, and sandbox validation as independent shared profile controls, and its
implementation-sandbox proof action retains selected-ledger-book implementation-sandbox,
sandbox-validation, fixture-validation, and implementation-fixture evidence while carrying the
current approval-queue and dimension-mapping setup payloads before refreshing readiness; the sandbox
action is disabled until any configured approval-queue or dimension-mapping setup is complete.
The same Configure surface also calls the shared `/api/accounting-system/production-readiness`
assessment for the active fund and ledger-book scope, then renders the service-owned control-plane
posture for ledger books, Rules Studio, posting rules, JE lifecycle, dimensions, external GL,
close/reporting, migration rollout, and tenant administration. The panel displays returned blockers, suggested
actions, evidence counts, retained migration run artifact posture, explicit ledger-book-native
workflow control counts and retained ledger-book-scoped workflow evidence for posting rules,
JE lifecycle, close/reporting, external GL, reconciliation, direct-lending projections, and
strategy ledger reads, dimensional ledger/query/report/export control counts
with retained ledger-book-scoped evidence, certified external-GL mapping coverage, and the disabled live-posting stance without deriving
production-readiness policy in React. Tenant administration uses the shared
`AccountingTenantAdministrationReadinessDto` to render
tenant, company, admin-role, scoped-access, reporting-group, aggregate operator-surface, browser
accounting admin-studio, WPF accounting admin-studio, chart administration, rule-test/promotion
setup, close setup, provider/external-GL mapping setup, tenant/company/report-group setup, audit
review tooling, bulk import/export safeguards, performance validation, disaster-recovery runbooks,
ledger-book administration, posting-rule authoring, approval queues, dimension mapping, implementation sandbox validation,
and retained-evidence controls instead of treating setup readiness as a generic component row, and the
dashboard route catalog exposes the retained tenant-administration profile endpoint. The Configure
surface can load, edit, and save that retained profile with browser accounting admin-studio,
enterprise configuration studio lane coverage, approval queue setup fields for queue id, workflow
kind, required role/count, segregation policy, and retained evidence requirement, and setup evidence
before refreshing production-readiness posture from the shared Accounting System service. The browser
save model blocks configured approval queue or dimension mapping studios until the typed setup
payloads are complete, and its save callback now rejects missing retained tenant-admin evidence
before any shared-service submission, matching the shared store's fail-closed profile invariant. The shared browser
contract also carries structured tenant-admin dimension mapping rows with mapping/provider ids,
Meridian dimensions, provider dimensions, and evidence requirements for parity with retained
Accounting Configure profile data. The Configure surface also
loads, edits, and saves the retained production-certification profile for ledger-book-native
workflow controls, including reconciliation, direct-lending, and strategy-ledger-read
certification, plus dimensional ledger-line, trial-balance, reporting, provenance, and export
controls, preserving tenant/company/fund/book
scope plus retained evidence through the shared Accounting System store rather than request-only
flags. After the operator supplies retained evidence, checked-control saves augment that evidence with
scoped per-control markers for posting candidates, journal lifecycle, close/reporting, external GL,
reconciliation, direct lending, strategy ledger reads, and dimensional query/export coverage so the
shared store can enforce category-specific certification evidence. Production-certification saves also
retain typed workflow, dimensional, and tenant-administration certification artifacts so enterprise
configuration studio controls can feed readiness through executable lane rows instead of broad flags.
The same Configure panel can author retained external-GL provider mapping profiles, including
provider/profile identifiers, account mappings, editable Meridian and provider dimension maps for
fund/book plus customer/vendor/project-style scope, human-origin mapping certification evidence,
and readiness refresh through the shared Accounting System mapping profile endpoint; disabled saves
fail locally when required identifiers, mappings, or retained evidence are missing.
The Configure panel also exposes a chart account setup editor that saves chart nodes through the
shared accounting configuration chart endpoint with the active fund/book scope, parent path,
financial account id, and retained setup evidence, so browser operators can add operational chart
accounts without using raw JSON or direct endpoint tooling; required chart identifiers and account
path/name/type are guarded before endpoint submission.
It also lists retained migration run artifacts from
`/api/accounting-system/migration-run-artifacts`, including run kind, certification status,
fund/book scope, migrated-record and issue counts, and evidence reference counts, so operators can
inspect migration proof retained in the shared Accounting System store rather than re-entering
request-only evidence. The dashboard API layer also exposes the retained guarded external-GL export
package list query so Accounting surfaces can review package history by provider, fund, book,
certification state, tenant, and company before loading a specific manifest. The same
production-readiness panel renders the generated migration rollout
plan for ledger-book scope, historical journal backfill, dimensional backfill, configuration
promotion, and close/reporting evidence migration, including latest retained run, blocking issue
codes, and required actions for each lane.
It also renders the shared production-gap checklist so configurable multi-ledger accounting,
enterprise configuration studio coverage, guarded external GL integration, dimensional ledger and
reporting coverage, and production-control hardening remain service-owned review items in the
browser Accounting Configure surface, including the issue messages supplied by the shared
production-readiness service rather than only stable blocker codes.
After a dry run selects a rule, operators can build a governed journal draft candidate through the
shared posting-rule candidate endpoint. The browser carries the selected event, amount, dimensions,
policy, counterparty, source evidence, tenant/company context, and browser correlation metadata to
the service, then renders the returned generated lines, retained evidence count, candidate issues,
and pending approval-gated posting command without appending ledger entries or bypassing
journal-entry lifecycle controls.
The Accounting Manual Journal Entry workbench also exposes the shared lifecycle-action endpoint for
evidence attachment, approve, reject, post, reverse, rebook, and lock-after-close. Browser evidence
attachment posts the retained draft version, typed attachment metadata, actor, correlation id, and
evidence links to the shared evidence endpoint, then refreshes from the returned draft instead of
fabricating retained evidence locally. Browser lifecycle commands pass the retained draft version
and evidence links, render the returned transition audit rows with transition id, correlation id,
and retained evidence routes, and show generated reversal/rebook drafts as separate entries instead
of mutating posted entries. The workbench also renders a lifecycle checklist for draft version,
validation, evidence, submission, approval, posting, reversal, rebook, close-lock, and transition
audit posture so operators can see which server-owned gate is ready or blocked before acting.
The Accounting close/report package cockpit reads the shared close-management period plan and
accounting report-package history endpoints, showing checklist dependencies, sign-offs,
materiality, close-calendar milestones, period-lock posture, late adjustments, package
certification, investor statement counts, realized gain/loss, NAV, statement-line provenance,
export artifact certification state, restatement state, validation issues, and retained evidence
counts. It renders service-owned close/report readiness rows from the package bundle when present,
and it scopes retained package history by the loaded close plan's fund, period, and ledger book so
book-specific close packages do not blend into fund-level history.
The cockpit now also renders the close plan's service-owned operating coverage rows for close
setup, dependency graph, sign-off matrix, late adjustments, blocker review, and period lock, showing
the backend readiness state, evidence count, blocker count, required action, and blocker issue
labels before the older task/dependency/matrix detail sections.
The cockpit also renders an end-to-end close workflow control sequence for setup retention,
checklist sign-off, late adjustments, blocker review, report package build, certification, export
manifest inspection, and period lock, with each step's action and disabled state derived from the
same shared close plan and selected report package state. Pending late-adjustment review and active
blocker review steps now surface their own review gates in the sequence, while row-level controls
retain the specific approval/rejection or issue-review commands required by the shared endpoints.
Its certification safeguard rows cover close checklist sign-off, period-lock posture,
late-adjustment review, report evidence, export-artifact certification, restatement workflow state,
blocker counts, and retained package evidence; older payloads still fall back to the browser's
display-only safeguard aggregation. Its package-build
command posts workflow, fund, period, package-seed, and evidence context
to the shared accounting report package endpoint, and its certify command posts the selected
retained package id, reviewer notes, and evidence links to the shared certification endpoint. Its
task sign-off administration lets operators select the ready checklist task, retained signer role,
Approved/Rejected decision, and reviewer notes before posting correlation id and evidence links to
the shared close-management endpoint. Its close setup editor lets operators adjust
materiality thresholds, currency, review role, late-adjustment approval requirement, and the primary
checklist task's owner, due date, required approval role/count, evidence requirement, multi-role
sign-off matrix rows, and dependencies
with retained dependency reasons before posting ledger-book evidence and correlation context to the shared close-plan configuration
endpoint, including the loaded configuration timestamp so stale browser setup edits fail closed instead of
overwriting newer retained setup. Dependency reason text can also use keyed predecessor entries such as
`task-pricing: Pricing package must clear` so each retained edge can carry its own audit rationale. The setup editor exposes retained checklist tasks, predecessor candidates, and sign-off
role candidates from required roles, retained sign-offs, task owners, and the materiality reviewer;
the matrix editor accepts retained `role | count | evidence` rows and preserves unedited task
matrices in the shared close-plan configuration request;
it blocks invalid materiality thresholds, malformed currencies, blank materiality review roles,
missing task ids, non-positive approval counts, blank approval roles, and blank evidence before
calling the shared endpoint. Its period-lock action posts the
current workflow version, selected report package, checklist-control approvals, close-package
manifest context, ledger-book-scoped evidence, and human-operator origin to the shared
close-management lock endpoint, rendering returned service blockers without attempting a local
close transition. The late-adjustment request form
posts the journal entry id, amount, currency, reason, controller actor, correlation id, and retained
late-adjustment/materiality evidence links to the shared close-management endpoint, then refreshes
the cockpit from the returned close plan. Late-adjustment approve/reject buttons post the retained
request id, decision, reviewer notes, correlation id, and evidence links to the shared
late-adjustment review endpoint; close transitions, dependency validation, materiality review
validation, certification state mutation, rendered statement artifacts, and restatement execution
remain service-owned.
Late-adjustment rows render retained approval or rejection actor, timestamp, evidence counts, and
materiality-threshold posture from the shared close-management DTO instead of deriving decision state
or approval blockers in the browser.
Close task sign-off rows likewise display retained approval counts, actor, notes, and evidence from
the shared close plan; React does not decide checklist completion locally, and dependency ordering
is enforced by the shared task sign-off endpoint.
The setup editor exposes a retained close-task catalog before the task authoring fields, so
operators select the task whose owner, due date, approval count/role, evidence requirement, and
dependency ids are being edited; unknown task ids are blocked in the browser before the shared
configuration endpoint is called. Dependency authoring also projects known predecessor candidates
from the loaded close plan as selectable rows, keeping dependency graph edits tied to retained
task ids while still submitting the shared close-plan configuration contract, and keyed entries in either the dependency-id text or reason text are preserved as per-edge reasons.
The close cockpit also projects dedicated dependency-graph, sign-off-matrix, and evidence/blocker
review rows from the loaded close plan and selected report package so operators can audit
predecessor coverage, required approval roles, retained evidence, and service-owned validation
blockers without re-deriving close state in React. Active blocker rows can now post a retained
close evidence-review command with workflow, period, issue, target, ledger-book, notes, and
close-review evidence; returned review rows are displayed beside the blocker while the underlying
validation issue remains service-owned.
Close-calendar rows display milestone due dates, owners, dependency counts, sign-off counts,
evidence counts, blockers, and period-lock state returned by the shared close plan instead of
rebuilding calendar posture from checklist rows in React.
The accounting production-certification editor also carries a separate close-plan setup control so
materiality policy, checklist/dependency, and sign-off configuration evidence is retained by
ledger book instead of being implied by generic close/reporting certification.
Accounting report package history rows also display the shared export artifact certification count
from the package bundle, while artifact generation, content hashes, and certification state remain
owned by Financial Operations. Operators can inspect the selected package's retained controlled
export manifest from the close cockpit; the browser displays artifact id, format, file name,
generation time, content hash, route, evidence count, certification state, and disabled external
posting posture while Financial Operations remains responsible for artifact generation and
certification mutation.
An empty holdings table on the Portfolio desk offers the step that actually fills it rather than
only stating that it is empty: a loaded workspace with no holdings routes to statement import, and
an empty paper session routes to the trading desk. The offered step follows the same branch as the
sentence printed beside it, so the two can never disagree, and a workspace that failed to load gets
no button — that is a load failure, not an empty desk, and routing elsewhere would hide it. The
multi-asset coverage presenters live in `portfolio-screen.multi-asset-coverage.ts`; the row and
group types stay owned by the view model and are imported type-only.
`FinancialRecordExplorerShell` is the browser presentation for the shared Financial Record Explorer
DTO. Accounting loads the `ledger` and Accounting-hosted `security-instrument` explorers from
`/api/workstation/financial-record-explorers/{explorerId}`, Portfolio loads `portfolio`, Reporting
renders the shared `report-line-provenance` explorer from the reporting payload, and Data links to
the existing Security Master lane instead of restoring the old static Data workbench. Reporting
renders the server-provided report-line chain for instrument, position or transaction,
reconciliation, journal, report line, evidence, and audit links; React must not rebuild that
lineage locally.
Saved views post back through the shared saved-view endpoint only when an operator supplies a
stable view name for the current filter/search state; browser code does not generate timestamp-only
saved-view labels. Shared explorer links also round-trip explicit `frexFilter` values alongside the
selected saved view, search text, and proof record, so a discussion URL can restore the exact
evidence state even when the filter is not encoded in a durable saved view. Blocked or empty DTOs
keep proof actions disabled with the server-provided reason.
Operations Continuity close-checklist fields mirror the shared workstation DTO, including required
approval counts, expiration dates, and close-readiness blockers, so the browser reads the same
approval gate state enforced by the API and WPF clients. The browser checklist summary is also
derived from those shared task fields: ready, blocked, acknowledged, approval, evidence-pointer,
and next-due counts are display projections only and must not become client-local close state.
Operations Continuity also renders the shared close-calendar read model from
`getOperationsCloseCalendar`, scoped by the selected workflow fund account and period, so due task,
owner, readiness, blocker, checklist, approval, and route posture stay server-owned workflow-control
evidence rather than browser-local calendar state.
Checklist rows also display shared acknowledgement command posture and the expected workflow
version guard beside retained acknowledgement evidence, keeping close-control acknowledgement
available through the operations-continuity command API instead of browser-local checklist state.
When a checklist task is command-ready, the screen posts acknowledgement through the same shared API
with the workflow version guard, browser operator actor, rationale, and correlation id, then
refreshes from the server-owned workflow payload.
Operations Continuity break assignment and escalation rows likewise render owner, due date,
SLA state/due time, materiality, root cause, approval posture, blocked downstream outputs,
escalation, variance, suggested action, retained evidence counts, and the first local retained
evidence route from the shared workflow payload. They also route operators to the Accounting
exception casework lane with workflow and break context while assignment/escalation and resolution
commands stay on the shared operations-continuity API instead of browser-local break state.
The same rows expose guarded assignment and resolution commands: unassigned breaks can be assigned
to the browser operator with the workflow version, escalation, due-date, and rationale carried to
the shared API, while assigned breaks can resolve only when retained evidence links are present.
The browser API client exposes the same shared operations-continuity command spine for workflow
start, broker import/normalize, gate posture refresh, Security Master resolution, ledger
draft/validate/post, reconciliation run, and approval submission so browser surfaces can call
server-owned workflow transitions without adding local Financial Operations rules.
The Operations Continuity screen projects that spine from shared dashboard metrics as read-only
Receive Activity, Match Records, Resolve Exceptions, Approve Results, Produce Evidence, and Close
Support rows with server-owned guard, evidence, and route labels. The Approve Results row also
exposes a guarded approval-submission command when the selected workflow has no open breaks,
report-pack readiness includes a retained report-pack id, and reviewer ownership can be resolved
from the shared workflow payload. The Produce Evidence row exposes a guarded close-package
publication command only when the shared close-readiness payload is ready and the workflow supplies
retained report-pack evidence plus checklist-control approvals for the close request; permission,
transition, and evidence-hash enforcement remain server-owned.
The Operations Continuity screen also renders the shared Financial Operations operational
dashboard. Receive Activity, Match Records, Resolve Exceptions, Approve Results, Produce Evidence,
and Close Support metric state, retained evidence, route hints, and required actions come from the
workflow detail payload, so the browser dashboard is a display projection rather than a local
workflow engine. The same screen now renders the workflow detail `Reviewed automation` summary as
read-only stage, review-state, allowed-use, prohibited-action, retained-evidence, required-action,
and reviewed-output artifact posture so automation review remains visible without browser-local
automation policy.
The Financial Operations operator queue on that screen is also derived from workflow detail, the
shared close-calendar projection, and the private-capital close cockpit: reconciliation break cases,
non-ready reconciliation lane posture, workflow blockers, close checklist tasks, close-calendar due
items, non-ready private-capital proof lanes, NAV support packages, workflow approvals,
private-capital close approvals, reviewed-automation outputs, workflow evidence-package readiness,
accounting-record evidence categories, close-cockpit evidence-package readiness, and non-ready Receive
Activity, Match Records, Resolve Exceptions, Approve Results, Produce Evidence, and Close Support
command stages stay source-backed while React only groups the active work items for review. If the
close-calendar or private-capital close cockpit projection cannot load, the queue adds a blocked
unavailable item so workflow control fails closed.
The same workflow approval payload also feeds the approval-history table with submission timing,
reviewer/operator attribution, rationale, status, and retained approval evidence routes. Pending
rows expose guarded approve/reject commands only when the selected workflow supplies version,
reviewer, report-pack, and checklist-control evidence required by the shared operations API; the
server still owns permission, transition, audit, and evidence validation.
It also renders the shared evidence-package table from the workflow detail payload: accounting
record evidence, report-pack evidence, close-package manifest, and audit-support package rows show
server-owned readiness, category completeness, retained evidence counts, local routes, and required
actions instead of stitching package state together in React.
The Accounting approvals workstream at `/accounting/approvals` reads the same operations-continuity
workflow list/detail payload and posts approve/reject decisions through the shared approval
endpoints, keeping signer, report-pack, blocker, and audit-trail evidence server-owned.
The bootstrap hook also fetches the shared workflow-summary endpoint and passes the active
`fundAccountId` from route or stored shell scope when that account scope is present, allowing the
Accounting Closeout strip to project source-backed Operations Continuity exceptions, approval
history, close readiness, and evidence package posture instead of overloading profile identifiers.
For Trading, the hook and screen refresh paths pass the active account scope to the shared trading
workspace, trading-readiness, and operator-inbox endpoints only when it is a GUID, preserving
account-scoped brokerage sync and broker-execution reconciliation evidence without sending display
account labels into GUID-bound API parameters.
The app shell consumes the shared Financial Operations `Reviewed automation` evidence badge as an
operator-focus item only when the badge requires review. React may route the operator back to the
source-backed workflow step, but it must not approve, post, publish, release payments, erase
evidence, or invent autonomous automation state outside the shared summary. Browser DTO typings now
carry `OperationsReviewedAutomationSummary` plus optional material-command `actionOrigin` fields,
while the shared endpoints force authenticated human origin before Financial Operations accepts
ledger posting, approval, payment release, report publication, report delivery package creation,
close-package publication, or governed reopen commands.
The close-package panel is likewise a read-only projection of the shared operations-continuity
publication metadata: signer, sign-off rationale, retained manifest route, evidence hash, report
pack id, retained evidence links, and checklist control approvals come from the server workflow
payload rather than browser-local publication state.
The browser API client also exposes `getPrivateCapitalCloseCockpit` for the shared v0.18
private-capital close cockpit endpoint, keeping fund/book/period/entity close lanes server-owned
instead of rebuilding close readiness, delivery, report, or period-lock posture in React.
The Operations Continuity screen renders that private-capital cockpit as a compact read-only lane
and scoped-workflow panel, including shared readiness, blockers, fund-event counts, report-output
delivery, capability labels, server-routed next action state, and a Financial Operations proof-lane
summary for partner capital tie-outs, expense/fee allocation review, NAV support, evidence packages,
and period-lock evidence. It also renders shared approval history from workflow approval decisions
and checklist-control approvals, private-capital evidence package rows for fund-event accounting,
partner capital tie-outs, NAV support, and close approval/audit evidence, plus NAV support package
rows for positions, cash, pricing, shadow NAV, and retained evidence links so approval,
evidence-package, and NAV-support evidence are visible without browser-local timeline or
report-output reconstruction. Approval-history and evidence-package rows preserve the first local
retained evidence route alongside the workflow or package route so audit evidence remains directly
reachable from the close cockpit tables.
The period lock and reopen evidence panel stays read-only as well: locked/open/reopened posture,
close audit hash, close package hash, reopen incident correlation, rationale, and retained reopen
evidence are derived from the shared workflow status and timeline. The panel can submit a governed
reopen packet only when the selected workflow is closed and an operator enters incident id,
approval reference, justification, and impact summary; the shared endpoint still owns actor,
governed-admin permission, close-lock, and transition enforcement.
The Operations Continuity detail view also renders the shared accounting-record summary from the
workflow payload. Retained source records, normalized activity, reconciliation case history, ledger
evidence, approvals, and report-pack lineage are displayed as server-owned evidence categories, not
browser-local audit-readiness rules. Each row also displays the contract-owned required evidence
labels, including document attachments, export manifests, and restatement lineage for report-pack
evidence. Browser evidence clients also carry the shared vault lookup and export linkage contract,
including `accountingRecordId`, so retained accounting-record manifests can be rediscovered through
the same API shape used by WPF and host endpoints.
The same detail view renders contract-owned reconciliation lane coverage for cash, position, trade,
income, MBS factor, bank, and GL support. Lane readiness, break counts, retained evidence counts,
first local retained evidence routes, lane route hints, and required actions come from the
Operations Continuity payload rather than browser-local reconciliation heuristics.
No-host browser previews include the same accounting-record evidence subject, packet, validation,
manifest export, and vault-search fixture path so operators can inspect the evidence workbench demo
without a live Meridian API host.
Shared workflow targets that carry `EvidenceWorkbench:accounting-record/{recordId}` resolve to the
browser evidence workbench with the accounting-record subject query intact, matching the WPF
desktop route-parity rule while keeping the browser page tag catalog explicit. Evidence Workbench
packet actions use the same subject-aware route while displaying the operator target as
`Evidence Workbench` instead of leaking parameterized page-tag syntax. Saved workflow presets use
the same route helper, so pinned accounting-record evidence commands preserve subject and operating
scope when launched from the command palette.
Evidence Workbench also renders the shared v0.18 Operational Evidence Graph proof-chain coverage
for Source, Normalization, Reconciliation, Ledger, Capital accounts, Close, Reporting, Delivery,
and Audit layers before the existing lineage and node inspectors. Keep this panel driven by the
packet `proofChain` contract rather than browser-local node classification. Manifest export results
also render the shared vault request-list groups and support request rows beside retained artifacts,
including target kind, target id, highest severity, evidence kinds, missing or blocked evidence,
source system, work item, and blocked output metadata from the server contract instead of rebuilding
audit, tax, close, or report-package request lists in React. The workbench also calls the shared
`/api/workstation/evidence/vault/request-lists` endpoint to show open frozen request lists for the
selected subject, or the latest open vault request lists when no subject is selected. Retained
artifact rows also surface server-provided capture channel/source metadata and extracted-field
validation summaries so the browser does not infer document intake, confidence, or reviewer state
locally. Evidence nodes may also carry optional metadata for typed proof identifiers such as
report-pack delivery package ids; React treats that metadata as server-owned context and does not
parse node summaries to rebuild vault linkage.
Operator readiness console API source identifiers use the canonical workspace roots
`strategy`, `data`, `accounting`, and `reporting`; legacy payload type names and retained
compatibility routes must not reintroduce visible `Research`, `Data Operations`, or `Governance`
root keys. Demo fixtures, trust-gate owner lists, affected-workflow labels, and Security Master
evidence packet distribution labels follow the same canonical root naming.
The app-shell trading continuity title uses `Trading Controls` so cross-workspace recovery copy
does not reintroduce `Governance` as a visible workspace label.
Reporting workspace status rows consume shared template metadata and recent run projections for investor statements, SEC filing packets, and shadow NAV packs; React renders approval status, retry attempts, audit actions, and lineage completeness rather than reimplementing report orchestration rules.
The Reporting workspace also renders the shared `AccessAudit` summary from `WorkstationReportingPayload`,
showing matched user/group/company scopes plus aggregate visible/hidden counts for templates, report
packs, schedules, deliveries, and structured exports. React displays the service-owned denial
reasons without probing or naming hidden report objects.
On the daily Reporting landing, React renders `starterKits` and `starterKitState` from the shared
Reporting payload as the "Set up your reporting desk" chooser. Selecting a kit posts to the shared
starter-kit provisioning endpoint, then shows the server-returned enabled template ids, layout id,
default period, and draft schedule ids; the browser does not locally decide which templates or
schedules belong to an archetype.
Report-pack delivery history rows link delivered packages to the shared `report-pack-delivery`
Evidence Workbench subject using the backend `reportId:attemptId` identity, so React does not build
delivery evidence packets or audit graph state locally. Publication review and delivery package
panels render retained line provenance with the server-provided Financial Record Explorer hrefs
rather than constructing ledger, portfolio, or Security & Instrument routes in React. The delivery
history also renders backend-owned access, channel, and download summaries for retained legacy
email-link, secure-portal, evidence-vault, and internal-route package labels instead of deriving
recipient-facing copy or transport capability from a label or URL shape. When the shared package
includes an access-expiry timestamp, React displays it
beside the token-gated delivery link so operators can see when email-link or portal access closes.
Schedule delivery-plan cards render the latest retained delivery access expiry, access/channel summary, and entitlement
scope from the shared plan payload beside artifact integrity, retained download summary, notification proof, report-writer
dataset/grid summaries, branding, and retained access links, so operators can verify private or restricted scheduled packages without
opening the package manifest first.
The Reporting workspace also renders shared `portfolioCuts` rows for fund, strategy, and tag
reporting views. The browser shows exposure, cash, P&L, shadow-NAV, variance, source-count, and
version stamp from the backend payload instead of recomputing those cuts in React.
Structured export cards render regulatory, data-warehouse, and investment-decision rows from the
shared `structuredExports` payload, including retained paths, retained manifest paths, schema
version, source counts, integrity summaries, raw SHA-256 hashes, data-dictionary links, evidence
links, and classification tags before exposing JSON/CSV/XLSX downloads. Operator-facing XLS or
Excel requests use the shared route's `format=xls`/`format=excel` aliases and receive the same
canonical `.xlsx` workbook artifact. The shared download routes stamp JSON, CSV, and XLSX responses
with export id, generated-at, actor, company, report group, version, and integrity headers while
keeping browser tables read-only over backend-owned export state.
Cross-fund consolidation cards follow the same rule: fund/entity counts, gross/net exposure, cash,
P&L, shadow-NAV, variance, source counts, readiness, and drill-through routes are rendered from
`crossFundConsolidations` without browser-local roll-up math.
Report-pack delivery cards render branding evidence from the shared package payload, while the
canonical artifact-vault downloads keep styled artifact generation in shared services. PDF output
applies the selected theme colors, firm, logo, footer, and disclaimer server-side, and XLSX packages
retain a Branding worksheet, so the browser exposes retained branding evidence without recreating
presentation rules in React. Email-link and secure-portal recipients use server-issued, scoped
access-grant exchange links with a single opaque fragment token. The browser rejects cross-origin,
query-credential, and legacy raw-package routes and does not turn retained manifest paths into
recipient downloads.
It also renders shared `livePortfolioViews` rows for tick-linked portfolio reporting. React shows
the backend-owned live/source-backed/stale/blocked state, gross/net exposure, cash, pending
settlement, P&L, shadow NAV, liquidity and telemetry copy, source/cut freshness stamps, and links to
the portfolio-summary and cash-ladder routes rather than deriving live freshness locally. The rows
also render contract-owned market tick timestamp, tick age, safe tick sequence, provider label,
tick freshness summary, freshness-policy thresholds, policy reason, and live-link flag so operators
can distinguish true live-linked portfolio telemetry from retained source-backed snapshots. The
Reporting route participates in the same portfolio refresh lane as Portfolio so the server-owned
`livePortfolioViews` payload is refreshed with the source portfolio evidence while preserving
backend freshness classification. The Reporting live-views panel exposes that shared refresh action
directly and also schedules a bounded 60-second auto-refresh only when at least one live view is
`LiveLinked` or marked with `isMarketTickLinked`, so tick-linked reporting views follow the shared
portfolio route without introducing browser-local market-data state. It shows success or failure
feedback from the portfolio refresh lane instead of asking operators to leave Reporting.
`LiveLinked` is rendered only when the shared backend marks the source snapshot inside its freshness
window; otherwise the browser preserves the emitted `SourceBacked`, `Stale`, or `Blocked` state and
renders any contract-owned readiness blockers instead of inventing browser-local live-data copy.
It also renders shared `pnlSlices` rows for daily, weekly, monthly, and yearly P&L. React shows
date windows, realized/unrealized/current/prior/change values, source-backed or blocked posture,
readiness text, version stamps, and backend routes from the payload instead of fabricating browser
period bridges.
The Reporting workspace reuses the shared private-capital activity projection and readiness state
already carried by the manual journal workbench. React projects fund-event ledger records,
capital-account subledger references, ledger impacts, retained evidence categories, approval state,
and report-output posture into a read-only reporting panel, including the shared distinction between
published output and report-ready output when report-specific evidence is missing. It must not
invent browser-local fund-event eligibility, capital-account roll-forward, ledger-impact, or
report-ready rules.
It also renders shared `analyticsRows` rows for Top-N winners, Top-N laggards, and contribution
breakdowns. React shows security/strategy/asset-class scope, rank, P&L, contribution percent,
heat-map intensity, source counts, readiness text, version stamps, and backend routes from the
payload instead of recalculating portfolio contribution analytics in the browser.
It also renders shared `crossFundConsolidations` rows for company, fund, and legal-entity rollups.
React shows source counts, exposure, cash, P&L, readiness, version stamps, and backend routes from
the payload instead of aggregating multi-fund state in the browser.
It also renders shared `structuredExports` rows for regulatory, warehouse, and investment-decision
outputs. The browser displays readiness, format, row/field/source counts, schema version, retained
path, retained manifest path, row-lineage count, SHA-256 integrity summary, raw SHA-256 hash,
dataset id, as-of timestamp, version stamp, exact backend API route, and direct backend links from
the contract. Each ready export exposes JSON, CSV, and XLSX download actions by normalizing the
shared retained route's `format` query instead of building browser-local export payloads. Blocked
exports stay visible with validation copy, but the browser renders contract-owned readiness blockers
and disabled download controls without anchor `href` values until the backend marks the descriptor
ready.
It does this instead of deriving export inventory from report-profile labels.
The Reporting workspace also renders shared `brandingThemes` rows with firm identity, built-in or
custom posture, color swatches, logo URI, footer text, and disclaimer copy. Operators can stage a
custom branding override for schedule or run configuration, but the browser does not call the
retired pack preview or generation endpoints. Preview, certified artifact production, lifecycle
creation, and release now proceed through the canonical governed-run parameter and run-detail
workflows, where readiness and retained evidence remain server-owned.
It also renders shared `scheduleDeliveryPlans` rows for scheduled report packs, including recipient,
channel, delivery mode, PDF/XLS/CSV formats, readiness, retained package links, access-expiry
timestamps, retained download summaries, latest artifact counts, checksum integrity summaries,
schedule/package branding theme, and version stamps from the backend payload. Each ready
delivery-plan row can also run its owning schedule through the shared schedule-run endpoint and
reports the returned run id, delivery count, recipient-specific delivery count, and target
delivery mode in the common schedule status lane.
Those rows render typed drilldown links and retained next-action references from the shared payload.
Browser-safe evidence routes remain inspectable, while legacy pack actions are presented only as
historical context and route operators to the canonical governed-run detail. React does not post
caller-supplied signers, hashes, manifest ids, retention paths, approvals, publication, archive,
restatement, or delivery commands to retired pack lifecycle endpoints.
The run cards also surface exact audit metadata from the shared run projection, including run id,
template id, as-of date, trigger, status, attempt count, section count, linked-lineage count, and
retained artifact names, so version-control review does not depend on parsing a prose lineage
summary.
The report-run parameter workspace mirrors the full optional `LedgerDimensionSet` through a JSON
editor. React validates supported scalar fields, UUID-shaped book/instrument/position identifiers,
fund and ledger-book consistency, and the `externalGlDimensions` string map before calling the
authoritative readiness endpoint. The run command then posts the server-returned normalized
parameters, including non-empty dimensions, so readiness and generation operate on the same exact
projection. A code-only ledger selection may omit the dimension `bookId` for server resolution.
Governed run responses consumed by React require canonical `normalizedParameters` and
version-bound `actionAvailability` entries with `expectedVersion`. Any retained legacy parameter
or action aliases are adapted only at the reporting-governance API boundary; screen components do
not infer permissions or versions from those aliases. The same run detail requires the immutable
access snapshot as `allowOwnerAccess` plus typed `User`, `Group`, or `Company` principals. React
renders those values as policy evidence only; flattened principal ids are rejected at the API
boundary rather than assigned a client-inferred principal kind or used to infer authorization.
The Reporting workspace also renders operator-managed schedule rows from the shared schedule
payload and wires schedule save/upsert, run-now, pause, resume, disable, and delete (with an
inline confirm step) controls through the shared schedule endpoints. Cadence presets cover daily,
weekday, weekly, twice-monthly, first and last day of month, quarterly, and annual runs, and a
time zone select sends the schedule's IANA `timeZoneId` (default `UTC`). Due schedules are leased and executed only by the hosted reporting worker; the
browser has no public batch `run-due` control or API helper. Schedule drafts default from the current schedule, approved template, and
distribution payload before posting back to the server. Retained delivery attempts render from the
shared delivery-history payload, so browser Reporting shows actual
recipient delivery state and retry history instead of static status chips. The delivery panel is
read-only: durable dispatch state and provider failure receipts are produced by the server-owned
distribution worker, not a client-recorded failure mutation. Delivered attempts retain package
mode, requested formats, manifest and publication evidence, canonical opaque-fragment access-grant
links, notification proof, artifact integrity, and governed run ids. Runs with retained ids link to
the governed run detail for release and distribution controls. Query-token package builders and
the retired legacy package/delivery API helpers are not exposed by the browser. When a schedule targets a custom report-writer
template that has not produced a published report-pack workflow record, those package rows still
render because the backend now falls back to the generated reporting run and includes its retained
manifest/report-writer artifact provenance on the delivery package; the browser renders the
reporting run, template, schedule, report-writer dataset source, source-artifact provenance, and
generated-run evidence-packet package contents, support evidence IDs, delivery evidence links,
access entitlement, recipients, approval chain, request history, amendments/restatements, audit
references, and blocked downstream outputs beside the package links.
When the package carries generated report-writer grid metadata, the delivery panel also shows the
grid title, kind, dimension/metric/formula counts, and validation summary counts from the shared
package manifest instead of parsing source-artifact strings. If the package also carries rendered report-writer grids, the same
panel shows rendered row/column counts, retained data-dictionary fields, generated-field counts, and
backend validation checks so operators can distinguish descriptor-only packages from source-backed
pivot, Top-N, contribution, and formula output delivered by the backend.
Operators can also save or update schedule records
from Reporting by choosing a template, cron, as-of date, due timestamp, recipient distribution,
delivery mode, PDF/XLSX/CSV formats, and an explicit recipient principal id plus User/Group/Company
kind, then staging multiple delivery targets before save so a single governed schedule can retain
separate typed recipient targets. The browser blocks staging or saving a delivery target until both
recipient fields are present; the server validates the target against immutable access and the
recipient directory, then binds the ordered declarations under `deliveryTargetsSnapshotHash`.
Email Link uses the configured
`http-relay`; retained Evidence Vault and Internal Route mode labels use the local `secure-portal`
path and do not imply separate transport adapters. The browser renders the caller-specific server
transport catalog as the availability authority. It posts the shared
`ReportingScheduleUpsertRequestDto` instead of maintaining local schedule rules, including a
server-owned `datasetSourceId` and the current custom branding override. It never posts governed
dataset rows; the server resolves certified report-writer input. Recurring generated-run packages
therefore retain the selected firm styling without accepting client data as accounting evidence.
Schedule cards also show configured delivery targets
and the run-now status reports returned delivery counts or warnings from
`ReportingScheduleRunResultDto`, keeping generated report runs distinct from packaged
client/internal distributions. The backend applies the same governed template access policy to
schedule saves and manual schedule runs as it does to ad-hoc report runs, so browser controls cannot
schedule or execute user-locked custom templates outside the authorized owner, group, or company.
Schedule records also mirror `releaseDeliveryHandoffs` and `accessPolicySnapshotHash`. The browser
uses those server-owned fields to show whether post-generation delivery is blocked, awaiting
governance release, or enqueued, plus a compact token-free handoff history of durable identifiers,
formats, states, and timestamps. Package creation and bearer-grant issuance remain server-owned and
occur only after release; React does not enqueue a handoff or render retained destination, subject,
or body fields from this schedule history.
The Reporting payload also omits schedule rows, schedule-delivery-plan rows, and delivery attempts
whose template or report-pack workflow is not visible to the current user, so browser state cannot
reveal locked recipients, cadence, package links, or delivery status for another user or group.
Approved accessible report template rows, including governed custom report-writer templates, expose
an on-demand `Run report` command that posts to the shared
`/api/fund-structure/reporting/runs` endpoint and reports the generated ad-hoc run id back to the
operator. Draft, in-review, rejected, superseded, or inaccessible template rows stay disabled for
this command so browser Reporting cannot bypass shared template approval and access policy gates.
When the backend generates an approved custom no-code template, retained
`report-writer://.../grids/{gridId}` artifacts flow back through recent-run rows so browser
Reporting can show that pivot, Top-N, contribution, and custom-formula grids were part of the
actual run evidence, not just a preview-only authoring state. Recent-run cards and delivery
package metadata expose JSON, CSV, PDF, XLS, and XLSX links for each retained grid through the shared
`reportingRunReportWriterGridEndpoint` helper, keeping grid download URLs contract-derived. The
browser XLS link uses the shared `format=xls` compatibility alias and receives the canonical
workbook artifact from the backend, while the browser PDF link uses the shared `format=pdf` route
for allocator-ready retained-grid previews.
The Reporting workspace also exposes `/reporting/operations-record` as the polished W1-W5 release
path. It stays under the canonical Reporting root and projects the loaded Data provider posture,
Operations Continuity accounting-record evidence, close-package state, and report-pack publication
metadata into one fail-closed demo path from source data to accounting record to report pack.
Report-pack distribution UI consumes shared `reportPackDistributions` recipient records, not
static target strings, so the browser surface shows recipient, channel, shared delivery state,
owner, pending item count, due/last-sent posture, route, and pending summary for each governed
package delivery lane.
The Reporting report-pack task also renders publication metadata from the shared backend workflow
record, including signed-off-by, evidence hash, retained manifest path, publication time, and
retained evidence-link count instead of using browser-only publication aliases. Publication evidence
links render as their own retained list, so sign-off manifests and approval packets remain
inspectable even when they are not attached to a specific report line.
The Reporting template panel also renders the shared template authoring lifecycle: built-in versus
custom source, draft/in-review/approved state, latest-approved posture, approval summary, and the
server-owned authoring route for drafting or reviewing a version. No-host fixtures include both an
approved built-in template and an in-review custom revision so the browser surface demonstrates the
version-approval workflow without adding browser-local lifecycle rules. Custom draft/rejected rows
post submit-for-review decisions to
`/api/fund-structure/reporting/templates/{templateName}/versions/{version}/submit`, and in-review
rows post approval or rejection decisions to the matching `/approve` and `/reject` shared
In Report Builder mode a `New custom report` control adds a blank, unsaved report-writer grid whose
field palette comes from the first retained dataset source (or the preview fixture fields). Saving it
posts a new `CustomReport` template draft with no base version; its preview renders the inline grid
against an approved built-in template because the render endpoint requires an approved template.
governance endpoints. When the shared payload marks a template with report-writer grids, the browser
summarizes those grid counts from `reportWriterGrids` and renders a no-code grid designer with
source fields, row/column zones, metrics, formulas, grid-type and Top-N controls, sort posture, and operator-authored
custom formula name/label/expression fields plus filter controls for field/operator/value
slicing. Every saved filter is loaded into the draft as its own row, operators can add or remove
rows, and all complete rows are sent on preview and save (the engine keeps a row only when it
matches every filter). The access-policy principal ID field and the
schedule recipient principal ID field use `PrincipalIdInput`, which suggests role and role-profile
names for `Group` principals and usernames for `User` principals (when the caller may list
accounts) on first focus, while still accepting typed IDs. Source fields come from the shared report-writer field catalog when present, so the browser
palette can include source-backed portfolio, analytics, consolidation, and generated contribution
fields even when a saved grid has not already placed those fields. The designer also renders a live layout summary from the current draft zones so operators
can confirm dimension, metric, formula, filter, and Top-N posture before preview or save. Auto preview is on by default for each grid:
after an edit the last preview stays visible but dimmed, and the grid re-renders through the same render endpoint 600 ms after the
last change, cancelling any older in-flight render. A polite live-region badge reports the preview state; failures show a quiet
error row with Retry (held back while the operator is typing a formula or custom dataset), and datasets over 200 rows pause auto
preview until the operator previews manually. The per-grid "Auto preview" checkbox turns it off; the Preview button keeps the global
status panel. Operators can save the current grid layout as a
governed template draft through
`/api/fund-structure/reporting/templates/drafts`, including company-wide, restricted group/company,
or user-locked access policy metadata. Placed row, column, metric, and formula tokens can be
reordered, moved between zones, or removed individually before preview or save, so operators can
correct a draft without resetting the whole grid. The designer renders the computed draft policy beside the
controls and locks private drafts to a user owner before save. The designer Preview action posts the current unsaved layout
plus an explicit preview dataset profile and bounded sample rows to
`/api/fund-structure/reporting/templates/render`, then renders the returned grid rows, columns,
column roles, data-dictionary fields, backend validation checks, labelled warnings, and audit trace
before publication. Operators can switch previews across combined retained reporting rows, dedicated
portfolio-cut rows, Top-N/contribution analytics rows, cross-fund consolidation rows, and the
certified operational data-mart source from `reportWriterDatasetSources`, representative
portfolio-position, ledger-fact, cash-ladder, and pasted custom JSON/CSV row shapes while the
shared renderer still owns pivot, Top-N, contribution, filter, and formula output. Each
source-backed option posts the selected payload-owned rows to the render endpoint; the browser also
renders the source-owned field catalog with role and data-type metadata before preview. Formula
preview row generation recognizes brace references, bare identifiers, `total(...)`, and shared
formula functions such as `abs(...)`, `min(...)`, `max(...)`, `median(...)`, `stdev(...)`, `safeDivide(...)`, `percent(...)`,
`basisPoints(...)`, `round(...)`, and `if(...)`, so local sample rows include the same formula source fields
the shared renderer will evaluate. The
certified operational data-mart option is server-projected with row-lineage keys, lineage manifest
pointers, evidence-index links, source run ids, validation/reconciliation posture, certification
state, and permitted consumers; the browser should display those payload fields instead of deriving
mart metadata locally. The browser uses bounded fixture rows only for the explicit fixture preview
profiles. When an operator changes a draft to a
Contribution grid, the browser preview request prefers the P&L metric as the contribution base,
sorts by `contributionAbsPercent`, and omits generated contribution fields from sample rows so the
shared renderer remains the source of truth for signed and absolute contribution percentages. That trace displays input/output and
filtered-input row counts, source fields, metric source mappings, formula expressions/dependencies,
and filter lineage from the shared renderer. Grid calculation, formula evaluation, filter application,
approval, and retained template truth remain server/shared-service owned.
Approved report-writer template runs and schedules can also choose one of those retained dataset
sources; the browser sends `datasetSourceId` for on-demand and scheduled report-writer automation
instead of embedding raw source rows in every request. Recent-run cards render the resolved source
label and row count returned by the shared run projection, so operators can see which retained
dataset powered the generated grids without parsing artifact names.
Reporting → Run starts with an advisory check of reconciliation breaks and unposted journals.
A failed read leaves that count unavailable. Select a runnable template or clone an accessible
run to request a server preflight. The decision applies to that template version, scope,
period and finality. Changing the parameters requires another check. Setup no longer offers
example configurations as saved views.

Template cards also show a shared access-governance panel with company-wide, user/group, or
user-locked mode, resolved scope, runnable versus blocked posture, and the backend access summary;
inaccessible template rows stay disabled instead of allowing browser-local report runs. Template
cards also render shared audit and version-control metadata: based-on template version,
latest-approved posture, retained audit-event count and last transition, validation issue count,
reviewer, decision rationale, and approval reference all come from the Reporting payload. Recent
generic Reporting run cards use the shared audit drilldown route
`/api/fund-structure/reporting/runs/{runId}/audit` for browser-navigable audit links, so operators
can inspect retained actor/timestamp/action/notes rows directly from the run card.
Portfolio run drill-ins consume the shared attribution, equity-curve, cash-flow, and fill payloads
and project browser view state for run comparison, realized/unrealized P&L bridge rows, and recent
trade evidence. Keep those projections in the Portfolio view model so the React screen renders
shared run evidence instead of recalculating attribution, drawdown, or fill semantics.

Portfolio now includes `/portfolio/family-office`, a family-office route that keeps route metadata,
summary labels, empty states, disabled reasons, and ownership graph/table accessibility labels in the
Family Office view-model seam. The screen view model now derives summary panels and ownership graph
rows from a family-office entity structure shaped like the shared `FamilyOfficeOverviewDto`/
`FamilyEntityDto` contracts, so React renders entity, asset, commitment, reconciliation, and stale
valuation projections instead of carrying a separate graph fixture. The route is **deliberately
withheld from discovery**: it is listed in `UNWIRED_WORKSTATION_ROUTES`, so neither the workspace
navigation nor the command palette offers it while the screen still renders a permanent
not-connected state. It stays mounted, so existing deep links and bookmarks resolve rather than
404. Restore it to both seams — which still read their labels from the route-catalog/view-model
seams, so discovery labels remain centralized — when the family-office endpoints are wired.
### Trace a Security Master correction into retained research

Open the instrument's Passport and inspect published corrections, or open a governed revision's impact
preview. Select its retained receipt, then **Inspect retained research**. For each match the application
shows the exact definition revision and evidence ID, the field and instrument alias used by the
backtest, the stored decimal value and the numeric input supplied to the strategy engine. Open the
record to inspect the research window and outcome fingerprint. Continue to the next page when offered.
Published history lists accessible reviewed receipts in pages of 20, newest first.

Coverage includes retained Strategy Builder backtests that evaluated a versioned preferred dividend
rate, redemption price, convertible conversion ratio or conversion price. A matching ticker, a field
overridden by the strategy or an unevaluated operand cannot establish use. Older research can lack
input receipts. Unknown coverage and scan continuations are displayed separately. A match identifies
use of the pre-correction input. Determining the effect on returns requires a separate research run.
Opening a match does not rerun research or change the governance state of either record.

In Strategy, select a base and target run and load the run diff. Inspect a position to see
the retained quantity, average cost basis, realized P&L and unrealized P&L for each run.
Offsetting changes in realized and unrealized P&L can leave total P&L unchanged.
Use the changed fields to identify which observations differ. Attributing those changes to
particular trades requires supporting transaction evidence. An absent position, a recorded zero,
and an unavailable portfolio snapshot have distinct meanings. When matching is unresolved,
review the retained observations before drawing conclusions. Ledger currency describes the
ledger context and does not establish the denomination of every position field.

Strategy workspace navigation uses canonical Strategy labels for subroutes, including the retained
`/strategy/lab` route, so browser discovery does not expose `Research` as a visible root or
lane name while compatibility routes continue to resolve.
Strategy run-library live-region announcements and command failure messages also use canonical
Strategy wording while retained `Research*` DTO and component names remain compatibility seams.
Strategy Builder promotion-review warnings use risk/control wording in the browser view model,
matching the shared strategy-service validation copy while retained cell kinds remain compatibility
inputs.
Quant Lab treats runtime-parameter extraction as a launch prerequisite for the exact editor source.
While extraction is pending or unavailable, Run stays disabled; a failed refresh may retain the
last usable descriptors and overrides for reference, but those values cannot be submitted for the
new source. Successful refresh replaces removed descriptors and preserves only matching overrides.
This fail-closed behavior and deterministic replay hardening support
[`PRD-106`](../../../docs/product/implementation-todo-list.md) without changing the bounded
`W6-BTSTUDIO-001` Covered Call evidence-loop completion claim.
The host-composed W6 browser path is the Covered Call form in
`covered-call-screen.view-model.ts`. Before calling the Covered Call API it requires operator
acceptance text as a future review requirement and at least one bounded, strict
`evidence://evidence-vault/{vaultId}` reference. The server resolves the retained manifest inside
the authenticated tenant/company scope before queueing and records the pre-execution entry through
the shared strategy-run repository. Covered Call results deep-link to that exact strategy run and
Vault artifact. The browser treats `PersistenceDegraded` as a terminal run phase, stops status
polling, and tells the operator that no Completed, Failed, or Cancelled lifecycle outcome is
authoritative when a durable lifecycle append fails.

The Strategy screen sends Paper promotion through the governed promotion endpoint. Its four
read-only acceptance checks are ready only when the server projects a durable operator/audit
decision, keyed evidence matching the source run, and the exact same-scope Paper child lineage;
metric eligibility, acknowledgement, or a caller-created paper session cannot satisfy them. The
corresponding UI contract proof lives in `covered-call-screen.view-model.test.ts`,
`covered-call-screen.test.tsx`, `strategy-screen.view-model.test.ts`, and
`strategy-screen.test.tsx`;
Strategy Designer and the uncomposed Backtesting Studio orchestrator are not evidence for this
bounded browser path.
The browser `DataScreen` owns the canonical Data workspace module under `src/screens/data-screen*`.
Retained `DataOperations*` DTO, endpoint, and fixture names are compatibility seams only. Data
workspace navigation and command-palette discovery surface `/data/providers` as the canonical
provider catalog and onboarding lane. `/data/operations` is the Ingestion Operations Center for
durable job state, checkpoints, retries, failures, transitions, and Evidence Vault receipts;
`/data/backfills` is a compatibility redirect. `/data/assurance` combines storage health, quality,
canonicalization parity, capacity, and guarded maintenance. Maintenance stays shared-service owned:
React can request a short-lived preview and submit rationale plus exact typed confirmation, but it
cannot choose arbitrary paths or bypass candidate fingerprint revalidation.
The same screen renders the shared data-upload intake panel from the `WorkstationDataPayload`
template catalog. React builds CSV downloads and submits selected files to the shared preview
endpoint only; validation, retained source evidence, and any downstream reconciliation or approval
handoff remain server/shared-service owned.
The provider setup dialog includes Plaid with client-id/secret labels and bank account, identity,
and investment evidence capabilities. Treat Plaid as a server-owned account-evidence connector from
the browser: React submits credentials through the shared provider setup API and links operators
back to `/data/providers` rather than creating browser-local bank-link or market-data routing state.
The Settings Provider Connection Center also captures QuickBooks Online client id, client secret,
refresh token, company realm id, and optional company name through the same shared provider setup
API. React never handles access-token exchange directly; the shared provider service uses that
local config to mark the selected QuickBooks company ready for read-only GL evidence import. Its
inline credential editor renders provider fields and environment choices from shared
provider-connection metadata rather than hard-coded browser provider forms.
Provider setup also projects the design-document Data & Integration flow from its view model:
`Connect Source`, `Acquire Data`, `Validate Data`, `Normalize Data`, `Store Data`, and `Publish Data`.
React renders that flow as status copy only; credential validation, routing, storage, and publication
state remain server/shared-service responsibilities.
The Data provider cockpit consumes the shared `/api/providers/readiness` model as its primary
command-center source, then enriches rows with existing provider connection, routing, trust, and
workspace evidence. React renders provider health, broken credential state, degradation/fallback
evidence, credential field metadata, allowed environments, and the next recovery action from that
shared model instead of recalculating provider readiness locally.
The app shell workflow-continuity view model, shown by `WorkflowContextDisclosure`, also projects
the design-document primary operator workflow as a browser-wide strip: `Import`, `Validate`,
`Reconcile`, `Investigate`, `Approve`, and `Report`. Route-specific trails such as Market Data To
Paper, Research To Paper, or Accounting Closeout remain intact, while the primary strip anchors
every workspace to the financial-operations flow.
Accounting Closeout keeps the design-document Financial Operations lane in the app-shell workflow
context with Receive Activity, Match Records, Resolve Exceptions, Approve Results, Produce Evidence,
and Close Support while the browser `AccountingScreen` focuses on the owned ledger, reconciliation,
approvals, exceptions, security coverage, and reporting evidence panels. Retained `Governance*` view-model, DTO,
endpoint, and test fixture names are compatibility seams only; new browser component routing should
use Accounting naming.
The Accounting ledger workstream includes a GL account inquiry surface: operators can filter
trial-balance ledger rows by General Ledger account text, select a narrowed account row, inspect
attached ledger-line support when the shared payload includes journal references, and open linked
review packets, source events, journal references, and approval evidence without moving posting
logic into React. Missing journal, source-event, or approval references remain explicit empty states
instead of browser-derived support rows.
Trial-balance rows also render and search retained dimensional scope when the shared payload carries
`LedgerDimensionSetDto` data, including fund, entity, sleeve, strategy, investor, capital account,
instrument, tax lot, cost center, counterparty, and external GL dimensions; dimensionless legacy
rows remain explicit rather than being inferred from account names.
The browser type mirror for retained ledger journal rows carries the same dimensional fields, and
the Accounting view-model exposes a reusable journal-evidence dimension projection for rows returned
by `/api/workstation/runs/{runId}/ledger/journal` so journal review surfaces do not discard scoped
fund/entity/sleeve/cost-center or external-GL evidence.
The browser API helpers for run ledger trial-balance and retained journal reads also accept the
canonical ledger dimension filter set plus external GL dimension keys, so Accounting workstreams can
request server-scoped fund, entity, sleeve, strategy, investor, capital-account, instrument, tax-lot,
cost-center, counterparty, and external-GL results instead of relying on client-only filtering.
The same `/accounting/ledger` route is the first browser implementation of the shared Financial
Record Explorer pattern from the design document. It wraps the existing shared trial-balance,
ledger-line, reconciliation, evidence-packet, audit-packet, and report-usage read models with
explorer scope, saved-view labels, filter chips, summary signals, and proof drill-through actions
without creating a separate browser ledger state or adding new root navigation.
That shared explorer shell also wraps `/portfolio` and `/accounting/security-master`: Portfolio
anchors open holdings, selected run evidence, brokerage posture, and coverage proof to the existing
Portfolio view model, while Security Master anchors instrument search, identity evidence, conflicts,
schedules, lots, and trading controls to the Accounting-owned Security Master view model.

The Accounting Security Master workstream also renders the shared Instrument Passport provider-confidence evidence from /api/workstation/security-master/securities/{securityId}/passport, keeping provider mapping confidence, pricing posture, trust summary, and downstream usage endpoint-owned. The same passport now renders the endpoint-owned operations workbench panels for identity, provider evidence, terms, readiness, and handoff so browser code does not calculate valuation, ledger, reconciliation, close, or report readiness locally.
The Accounting journal-entry workstream at `/accounting/journal-entries` is a thin browser surface
over the shared manual journal entry workbench endpoints. React renders draft headers, GL account
selection, selected-line Security Master search/picker results, line validation badges, typed source
evidence attachments, treasury-context readiness, save draft, validate, attach-evidence API wiring,
and submit approval commands
from the shared DTOs while versioning, validation, persistence, private-capital fund-event context,
evidence gating, dimensional accounting normalization, period-lock enforcement, selected
ledger-book mutation checks, authenticated tenant/company scoping, and approval handoff remain
server-owned. Browser route `fundProfileId` and `ledgerBookId` values now flow into the shared
manual journal workbench query and are preserved on save, validate, submit, evidence attachment,
and lifecycle transition requests so scoped Accounting work cannot silently fall back to fund-level
manual JE drafts. The journal composer adds a sticky health and command bar, keyboard-oriented
line navigation with insert and duplicate actions, debounced governed draft autosave, and a scoped
local recovery snapshot for changes that have not reached the server. Selecting or clearing a
security also updates the line's instrument dimension. Attach and Validate finish saving edits
first. Submission uses the saved version that passed validation. A late save or validation
response cannot replace another open entry. Each draft keeps its own recovery snapshot.
Reselecting the original security cancels the local edit. If a save is in progress, the
editor retains that selection against the returned version even after switching entries.
The editor locks during approval submission. Recovery state is explicitly
labelled as non-authoritative and can be discarded back to the loaded server draft. Validation
issues retain their shared target identifiers and navigate operators to the affected header or line,
while the selected-line inspector edits the existing line entity, allocation, tax-lot, Security
Master, and shared journal dimension fields without moving accounting rules into React. The same
workstream renders the shared
private-capital activity projection as fund-event rows, capital-account aggregates, signed net
activity, ordered capital-account subledger movements with running net activity, posted fund-event
counts, ledger-impact readiness, published report-output counts, report-output readiness
candidates, report-pack workflow/publication/provenance metadata, per-event ledger-record counts,
and projection warnings rather than deriving capital-account, GL-impact, or stakeholder-package
state in React. The browser
API catalog also exposes `/api/ledger/private-capital/activity`,
`/api/ledger/private-capital/fund-event-record`,
`/api/ledger/private-capital/fund-event-command-center`,
`/api/ledger/private-capital/capital-account-subledger`,
`/api/ledger/private-capital/report-output`, `getPrivateCapitalActivity`,
`getPrivateCapitalFundEventRecord`, `getPrivateCapitalFundEventCommandCenter`,
`getPrivateCapitalCapitalAccountSubledger`, `getPrivateCapitalReportOutput`, and the Settings
backend-capability diagnostics so operators can verify the first-class private-capital review
endpoints outside the manual journal editor. Accounting fund-event ledger rows and Reporting
private-capital readiness rows expose the shared fund-event command-center route so operators can
reconstruct evidence, workflow, ledger, capital-account, treasury, reconciliation, report,
delivery, tax, and audit support from either workspace. The activity API helper accepts fund, ledger-book,
fund-event, capital-account, investor, and payment-intent filters for report-pack and cash-evidence
drill-throughs, while the direct record helpers resolve one fund event, one capital account, or one
report output to the same server-owned DTOs the aggregate projection carries. Payment-intent rows
render the shared `/api/ledger/private-capital/activity?paymentIntentId=...` route supplied by the
backend so operators open the filtered proof-chain projection instead of an ignored manual-journal
query. They also render the shared approval chain, retained bank/cash evidence with retaining
operator attribution, reconciliation links, audit events, payee, account scope, business purpose, approval policy, and retained source
evidence counts as a read-only cash-evidence drilldown while preserving the v0.18
execution-deferred posture. `/accounting/capital-accounts` consumes
`getCapitalAccountWorkbench` from the shared capital-account workbench endpoint so React renders
investor-level capital-account evidence, governed allocation policy traces, approval and replay
inputs, statement/restatement changed-line lineage, audit drill-through rows, and
live-versus-planned capability labels without browser-local accounting rules. The same workbench
now promotes source-backed fund-event command-center rows from the investor-account records, keeping
command-center, activity, and evidence routes visible beside partner capital tie-out posture.
Browser report-output rows prefer the server-built direct report-output route before falling back to
the aggregate report route. The React view model preserves
posted-event and published-output labels from the shared DTOs and renders server-owned fund-event
ledger records as the primary event-level table before the account-level capital-account subledger,
decomposed movement, GL-impact, and report-output tables. The account-level subledger table renders
the shared subledger route, opening/ending roll-forward, activity totals, approval/posting/report
counts, validation issue count, account-level readiness label/reason, next-action route, and
evidence-category readiness from
`PrivateCapitalCapitalAccountSubledgerDto`. Event-ledger rows display promoted
memo, payment/settlement reference, gross activity, capital-account opening/ending net activity,
row-count, canonical activity route, evidence-packet route, approval route when an approval id is
present, primary report route, workflow, provenance, readiness badge/reason, and next-action route
from the shared event record rather than reopening nested arrays for basic posture. The same table
renders the shared evidence-category readiness set for source support, capital-account subledger,
ledger impact, approval state, and report output so operators see the retained-evidence gaps behind
the event posture. The browser type model treats those projection arrays as non-null shared-contract
collections, so an empty private-capital state renders as empty tables instead of client-local
fallback counts.
Report-output rows also display the server-projected readiness label, reason, next action, and
next-action route from `PrivateCapitalReportOutputDto`, rather than reducing report posture to a
browser-local ready/review boolean.
This browser slice is deliberately a read/review surface for the unified private-capital event
ledger and account subledger model; React must not grow cap-table administration, broad LP portal,
native live-payment execution, full forecasting, or Backtesting Studio behavior from these rows.
The Accounting entry screen now includes a CFO / Controller close command center that derives
ready, blocked, and at-risk close posture from the latest operations-continuity workflow, retained
accounting-record evidence, reconciliation breaks, approvals, external GL provider warnings,
multi-asset valuation readiness, report-pack readiness, and close-package sign-off state. React
renders the shared status, metrics, blockers, and action rows without adding browser-local close
rules. Shared FINOPS queue rows preserve server-owned status, owner, due/SLA, severity, blocker
type, close/report impact, evidence, action, and local route labels in the browser blocker panel.
External GL provider warnings compare read-only provider evidence against Meridian-owned
ledger truth; they must not make the external GL the source of ledger authority. When QuickBooks
Online local config is ready, the Accounting GL evidence panel previews the selected company
instead of the deterministic fixture; without that config it remains on `quickbooks-fixture`.
Route-provided `fundAccountId`, `ledgerBookId`, `periodId`, and `workflowStatus` now scope the close command center's
operations-continuity lookup before workflow detail is loaded, preventing a newer unrelated close
workflow from driving the accounting cockpit when operators open a scoped Accounting route.
Close-source loading and current daily valuation schedule selection live in
`accounting-screen.close-sources.ts`; the screen retains rendering and command handling.
During workstation bootstrap, the shell lets the Accounting route render its own actionable loading
workspace. That loading view shows the route/workstream being prepared, the Accounting payload groups
still loading, and links to continuity, entity setup, provider posture, and retained report evidence
so operators are not left with only generic shell diagnostics.
Workspace navigation and command-palette root commands canonicalize caller-provided workspace
metadata to the design-document root set: `Trading`, `Portfolio`, `Accounting`, `Reporting`,
`Strategy`, `Data`, and `Settings`. Legacy root labels such as `Research`, `Governance`, and
`Data Operations` remain route aliases and internal compatibility concepts only. App-shell overview
event labels also normalize retained source names before entering the visible evidence timeline.
The browser workstation root (`/`) now opens the Daily Control Tower, a read-only shell projection
of workflow continuity, trust posture, linked context, and timestamped evidence. Its landing model
is a shell-level Home location rather than an eighth workspace: none of the seven root workspace
items is marked current (the pinned sidebar `Today` entry is), the breadcrumb heading reads
`Today`, and the operating-context copy identifies the Daily Control Tower instead
of falling back to Trading. It lists one queue grid (`buildTodayQueueRows`) that interleaves the
workspace signals (the items the sidebar badges count) with the operator triage inbox from the
shared host. Rows are grouped by what they ask for (`lib/attention-groups.ts`): Decide, Waiting for
approval, then Not working. Inside a group, overdue rows come first, then severity, then oldest
first. In Decide, breaks of one severity whose amounts share a currency are put largest first among
themselves; currencies are never compared, and a break with no complete amount in a declared currency
says "Amount not known" and keeps its place by age. `lib/today-queue-order.ts` holds both the order
and the "Why ranked here" sentence. Providers the server marks `setupNotStarted` (no credentials, no
attempt, no enabled source or connection in the configuration) sit in a closed "Setup you have not
started" list and are left out of every count, the Data overview and the record release source step; a provider that was set up and then failed stays in Not working. A readiness gate is dropped
when a work item from the same check is listed. Orders parked by a risk check appear under Waiting
for approval for operators who may approve them, and link to the Trading approvals panel; the row
itself approves nothing. A Source column and a
Source filter with per-source counts keep the two populations distinct. The inbox's read, filters,
bulk selection and in-flight or unconfirmed command live in `useOperatorTriageInbox`, above the
filter, so filtering inbox rows out never drops a pending command or its "Retry same command".
The landing model
now prioritizes the finance sequence Today, Exceptions, Close, Reconciliation, Ledger, Reports,
Evidence, and Data Health before non-finance surfaces. Decision drivers emphasize the finance
queue, trust posture, linked context, and evidence events before the queued work, so the first screen
explains why the operator should act, who owns the issue, what output is affected, which action is
next, and which retained evidence supports it. The evidence pane opens on the first row. The headline
follows the worst queued item, which is the one the masthead attention pill names on every route. Below the headline, the `Workstation status` row lists the
shell attention signals (decisions, providers, provenance, workspace data, and host posture when
degraded); each signal's recovery action is in its tile behind `Details`.
Queue evidence association is fail-closed on the stable item/evidence identifier. Similar route,
workspace, severity, or list position never attaches an unrelated proof event; missing correlation
is displayed as unavailable evidence and timestamp posture.
Legacy `/overview` links redirect to that root while suffixed overview routes continue through the
retained workspace alias path.
When the host simulates market data or runs without persistence, one strip under the masthead keeps
`SIMULATED MARKET DATA` and `PERSISTENCE: NONE` in view; "What this means" opens the explanation. Page
setup notices are one line each until opened.
The app shell exposes the active route as a named workbench landmark and marks that landmark busy
during bootstrap or refresh, so skip-link and screen-reader users land on the current operator
workspace with explicit loading posture.
Shared workstation primitives render visual search context as read-only textboxes and shared tab
strips move focus and the active tab stop with Arrow, Home, and End keys, so route-owned filters and
inspector tabs do not need screen-local keyboard handling.
The first-10-minutes coach mark offers task journeys for Financial Operations, Trading and
Portfolio, Strategy and Research, and Administration. Journey progress is route-backed and retained
in the existing versioned onboarding storage record; switching journeys preserves completed work.
Supporting and metadata typography has a 12px floor in the dense setting. Global accessibility
styles retain visible focus, selected/current state, status boundaries, and data-table structure in
Windows forced-colors mode; reduced-motion mode suppresses non-essential animation and transitions.
The app shell keeps cross-workspace ranking and disclosure chrome centralized, while workspace
linked-context builders, workspace operator-focus candidate construction, workspace
evidence-timeline projection, workflow-continuity trail definitions, trail selection, active-route
matching, primary workflow routing, operating-scope route/query helpers, and workspace
workflow-continuity status builders live outside the shell so quote, exposure, close, break,
automation, reconciliation, provider, run, and report-pack recipient state can evolve with their
owning routes instead of accumulating in `app-shell.view-model.ts`.
The shell workflow-continuity view model now lives in
`app-shell.workflow-continuity-view-model.ts`; `app-shell.view-model.ts` imports it as a coordinator
boundary instead of importing each route-specific continuity, linked-context, operator-focus, and
evidence-timeline helper directly.
Workflow-continuity view-model contracts live in `app-shell.workflow-continuity-types.ts`, so the
route coordinator no longer owns the cross-workspace workflow, decision brief, focus, linked
context, and evidence timeline type definitions that are implemented by the workflow-continuity
builder.
The shell command-palette trigger, route-focus announcement model, no-host demo-data notice, status
panel, and trust strip live in `app-shell.command-palette.ts`, `app-shell.route-focus.ts`,
`app-shell.development-fixture-notice.ts`, `app-shell.status-panel.ts`, and
`app-shell.trust-strip.ts`, keeping keyboard shortcut semantics, active-route focus copy, demo
evidence-path steps, bootstrap recovery copy, failed-workspace items, build/mode posture, source
posture, and provider posture out of the route coordinator while preserving the same app-shell
view-state contract for React.
The shell header shows the operating scope as `OperatingScopeBar`; the on-demand workflow detail
(current workflow, decision and step links) is `WorkflowContextDisclosure` in
`components/meridian/workflow-context-disclosure.tsx`, styled by
`src/styles/workflow-context-disclosure.css` and shown inside the scope picker. The former
`WorkflowContinuityDock`, which combined scope chips and that disclosure in one header control, was
removed once the scope bar replaced it.
Workspace navigation rail and drawer styles live in `src/styles/workspace-nav.css`, imported by
`components/meridian/workspace-nav.tsx`, so root-workspace routing, preserved operating-scope chips,
expand/collapse controls, status badges, and responsive drawer variants stay with the navigation
component instead of the global workstation stylesheet.
App-shell frame, skip-link, masthead, command-search trigger, trust-strip, session card, startup
status, status-strip, and workbench scroll styles live in `src/styles/app-shell.css`, imported by
`app.tsx`, so the global workstation stylesheet no longer owns root shell chrome.
The final light-first workspace surface cascade now lives in `src/styles/workspace-surface.css`,
imported immediately after `src/styles/index.css` in `main.tsx`, so `index.css` stays focused on
global tokens, Tailwind layers, and legacy shared rules while the workspace surface overrides remain
order-pinned and reviewable.
Tailwind 4 compilation uses `@tailwindcss/postcss`; the stylesheet imports `tailwindcss` and
explicitly loads `tailwind.config.ts` with `@config`. Automatic monorepo scanning is disabled with
`source(none)` so the config's existing dashboard content globs own utility discovery. Keep the
Segoe UI/Cascadia font stacks, semantic colors, and radius/shadow tokens in that shared config.
Tailwind handles CSS imports and vendor prefixes, so a separate Autoprefixer plugin is unnecessary.
The pre-module startup CSS in `index.html` belongs to the base layer so it yields to the loaded
workstation, and base button cursors and placeholder colors preserve the existing defaults.
Focus utilities use `outline-hidden` to retain forced-colors outlines; `shadow-xs`,
`backdrop-blur-sm`, and `shrink-0` retain their previous visual and flex behavior under v4.
Semantic badges retain their unfilled backgrounds: Tailwind 3's opacity scale stopped at multiples
of five, so the `/8` and `/12` color utilities never compiled and the surfaces naming them have
always been unfilled. Tailwind 4 accepts any percentage, so keeping those utilities would introduce
new tints and reduce text contrast rather than preserve the current appearance. Every other opacity
modifier in the dashboard is a multiple of five and compiles identically under both majors.
Card-title defaults live in the component layer so caller-supplied text-size utilities still win
independently of Tailwind utility ordering.
`src/tailwind-build.test.ts` compiles the real stylesheet through the configured PostCSS pipeline
and checks token-backed components, responsive utilities, typography, opacity, and focus behavior.
Any future separately processed stylesheet that uses `@apply` must first reference
`src/styles/index.css` with `@reference` to access the workstation theme without emitting it twice.
### Meridian Design System 4.3.0 integration

Setup and activation surfaces use the canonical surface, ink, status, radius and chrome
roles. Their provider recovery, cancellation, progress and navigation behavior remains
owned by the existing first-run model.

Native date adapters retain ISO civil dates across time zones, expose labels and validation
on their actual controls, and support calendar keyboard navigation inside dialogs. Selection
controls retain one tab stop and move DOM focus with their arrow/Home/End commands.
Current-view printing preserves the mounted financial rows, selected context, session and
provenance without fetching offscreen records; governed report generation remains a separate workflow.

The root `Meridian Design System/` package is the visual source bundle for tokens,
component references, patterns, templates, and governance scripts. The browser workstation consumes
the package through copied `src/assets/` files and the `src/design-system/assets.ts` bridge, while
`src/design-system-contract.test.ts` keeps the package manifest, canonical token values, asset bridge,
and runtime CSS alignment under test.
Native adapters use complete workstation color values such as `--border-color` and `--ws-border`.
Tailwind role variables such as `--border`, `--primary`, `--danger` and `--warning` contain HSL
channels; direct CSS color values must wrap them in `hsl(...)`. The source contract in
`src/design-system-color-values.test.ts` prevents raw channel values from reaching native CSS or
arbitrary utilities. `node scripts/test-native-adapter-colors.mjs` checks computed native borders,
chart separators, validation colors and keyboard focus in light and dark Chromium appearances.
Set `MERIDIAN_CHROMIUM_PATH` when using a system Chromium installation.

Workstation tokens in `src/styles/index.css` follow the package's 4.3.0 roles: graphite (`#29323A`)
is the primary action and chrome color, terracotta (`#C56343`) is the brand/scenario signal only,
and focus and selection use the interaction blue family (`#2D6FB3` ring, `#E7EDF2` selected
surface). Light, auto-dark, manual-dark, and forced-light scopes take their values from the package's
`tokens/` files.

`main.tsx` loads `src/design-system/fonts.css`, synchronized from the package,
before the workstation stylesheet. The package ships IBM Plex Sans and Mono as TTF; the sync serves
them as WOFF2 under `src/assets/fonts/` (about a third of the size) and rewrites the projected
`fonts.css` sources to match. `woff2-sources.json` records each source TTF and WOFF2 SHA-256, so check
mode stays pure Node while `npm run design-system:sync` reconverts changed fonts through
`scripts/convert-fonts-to-woff2.py` (Python with `fonttools` and `brotli`; set `MERIDIAN_PYTHON` to
pick an interpreter). Their OFL notices ship through `public/licenses/`. Brand
marks, lockups, the identity sheet, and module icons use the canonical copied
assets in `src/assets/` and the typed asset bridge. Vite bundles these local
assets for hosted and offline-capable deployments. Assets linked by `index.html`, including
the favicon, remain emitted files when JavaScript imports them too; the URL does not depend
on which build pipeline processes the shared asset first. Other assets retain Vite's size-based
inlining behavior. `src/vite-config.assets.test.ts` covers the JavaScript-first case.

Asset drift is checked before dev/build and by Vite's build hook. Run
`npm run design-system:check` to verify the copied bytes,
`npm run design-system:sync` after an intentional package asset update, and
`npm run design-system:test-assets` for the synchronization regression suite.
Keep the package, synchronized assets, token bridge, and contract tests in the
same reviewable change.

Token values are checked from the package directory. `python3 scripts/check_token_parity.py`
fails when a token name that `src/styles/index.css` and the package both declare resolves to a
different value in light, auto-dark, manual-dark, or forced-light scope; a deliberate difference
has to be listed in `tokens/parity-manifest.json` (none is). The Review severity chip is the
terracotta signal, distinct from Action's ochre, with `--brand-signal-text` as its text ink.
`python3 scripts/check_contrast.py` checks chip and button contrast, `var()` fallback literals,
brand art in all three tracks, and the WPF runtime palette.

Auxiliary route and primitive styles consume the same roles: `--font-body` /
`--font-display` for interface text, `--font-data` for values and identifiers,
`--interaction-focus` for keyboard focus, `--interaction-selected` and
`--interaction-selected-surface` for committed selection, and
`--interaction-link` for navigation links. Table headers, zebra rows, row detail,
popovers, and shell fields use the active `--ws-*` / chrome surfaces so appearance
changes do not reveal hardcoded legacy panels. Financial and permission states
retain their own severity roles and visible labels.

Primary hover/pressed states remain structural. The Paper environment uses Field
slate, and chart observations/comparisons use graphite/slate/neutral roles. The
host-served distribution also preserves OFL notices under `notices/`, alongside
the compatible `licenses/` path. Canonical workspace SVGs serve as masks so
navigation color remains legible in dark and forced-color modes. Startup and
chart labels use the shared font roles; density remains operator-controlled.

Live shell chrome and Accounting adapters remain dashboard-native TypeScript: `WorkstationTopbar`,
`WorkstationStatusBar`, `TrialBalanceTable`, `AgingTable`, and `ReconciliationComparisonPanel`
adapt the manifest-backed design-system references without importing root JSX or runtime-injected
package CSS into the dashboard build.

Four components new in 4.3 are also dashboard-native ports wired into live screens; each renders
only from data the screen already loads:

- `LocalDate` / `LocalDateText` (`src/lib/local-date.ts`, `src/components/ui/local-date-text.tsx`)
  carry and render calendar dates in the Data corporate-action inbox and the Accounting
  prepare-next-period dates, and `utcToday()` names the UTC "today" default used by the Reporting
  as-of defaults and the Settings asset-profile effective dates. Visible text is unchanged.
- `SelectionCompare` (`src/components/charts/SelectionCompare.tsx`, with `ComparisonPlate` /
  `PlateGrid`) adds a per-row `Chart` toggle, an inline tray capped at six runs, and an inline sheet
  of equity paths on one shared scale to the Strategy run library. The set is chart-only and
  separate from the two-run Compare/Diff/Promote selection. Curves come from the existing run
  equity-curve client when the sheet opens; a run without a curve keeps its plate and says why.
  Paths are rebased to 100 at each run's first curve point, and Total return is the run record's
  figure. The package's overlay sheet and corner-docked tray are not ported.
  Strategy's equity-path component and state live in `strategy-screen.equity-paths.tsx` and
  `strategy-screen.equity-paths.view-model.ts`; the run-library view model re-exports its existing
  equity-path API for compatibility. This keeps chart selection, curve loading, and shared-scale
  presentation cohesive without growing the main screen and command view model.
- `RollforwardTrace` and `TieOutPanel` (`src/components/accounting/`, arithmetic in
  `proof-arithmetic.ts`) are read-only. The Capital Account workbench proves each investor row from
  its subledger entries' net capital activity and reports an account with no entries as
  "Not itemised", never as tied. The Accounting reconciliation band mounts the tie-out as the proof
  of the figures `ReconciliationComparisonPanel` already shows, with status passed explicitly so
  offsetting breaks never read as tied. Accept, resolve, escalate, reopen, and add-item actions and
  the reviewer line are omitted because no endpoint backs them. The external GL reconciliation is read
  on the External GL workstream. After that read, the Reconciliation band shows a numeric tie-out
  only when both sources provide comparable amounts in one declared currency and the proof can
  preserve their exact values and difference; unavailable comparisons or proofs show a reason.
- `OptimisticCell` (`src/components/data/optimistic-cell.tsx`, with `OptimisticProvider`,
  `OptimisticRowBar`, and `EditableCell`) edits provider module priority in place on the Settings
  provider card. The write is the existing provider-module update and always resends the module's
  `enabled` flag. An edit reads Provisional, then Confirmed (saved, not live until the provider host
  restarts); a server refusal reads Rejected with the server's reason; a write with no answer is
  read back and otherwise shown as Unlanded. Revert is a second write of the prior value under a
  reason held in this browser session only, because the provider API has no reason or audit field.
  The edit drawer remains the full-form path.
Cash Ladder uses the shared `Select` for scenarios and `Input type="number"` for the minimum
balance draft. Blank input still requests the service default; Enter and Apply threshold keep
the existing request and account-reset behavior. The provider integration workbench uses shared
`Select` and `TextArea` controls for template/capability choices and JSON/CSV drafts, preserving
the existing labels, disabled states, validation, and service-owned activation workflow.
The shared `Tabs` primitive generates instance-specific tab/panel ids, labels each panel from its
tab, and includes the visible panel in keyboard focus order. Explicit `panelId` links are retained;
reusing tab values across independent groups no longer creates duplicate generated ids.
Market Data's URL-backed tab changes retain tab focus; operating-scope and evidence-hash navigation
still use the shell's route focus handoff.
Metric cards resolve the active workstation surface and border roles, including nested light scopes.
Nonselectable and empty dense tables provide named keyboard stops for scrolling. Cash Ladder's
interactive chart exposes a labelled group and pressed bucket controls with visible keyboard focus.

The merged PR also carries WPF IBM Plex Sans/Mono typography through its native
font resources. That concurrent platform work is preserved. Browser checks here
cover the web workstation; Windows/WPF rendering and identical cross-platform
metrics have not been established by those checks.

Run `npm run smoke:design-system` against a dev server started with
`MERIDIAN_DEV_MODE=fixture-only` to reproduce the rendered integration checks.
The script accepts `--url` and `--output`; `CHROMIUM_EXECUTABLE_PATH` selects a
system Chromium when needed. Its report and screenshots record theme values,
loaded fonts, workspace navigation, proof-dialog keyboard behavior, density,
native Accounting borders/selection, the populated Cash Ladder and Portfolio tools
in light and dark, a forced Cash Ladder failure, and fresh accessibility scans.
Requests the fixture server leaves unanswered are listed in `knownFixtureGaps` with
the reason for each. Any other unanswered request fails the run. The keyboard check
keeps the command palette open until both searches for `portfolio` return. Its
read-only fixture supplies empty results for the exact symbol and record queries.
The signed-in operator is synthetic and has no permissions. These checks establish
navigation and request behavior. They do not verify the backend or any provider.

The full PR #3501 adoption review is recorded in
`Meridian Design System/api/project-compatibility.json`. It covers every browser
screen and shared adapter, including concrete reasons for retaining specialized
accounting tables, native file controls and embedded row actions. The dashboard
keeps its existing React, routes, service contracts and financial semantics.

Provider institution search now uses shared search input and selectable dense
results while retaining explicit server search and exact institution identifiers.
Maintenance history uses a shared filter and the read-only dense adapter through
the governed TableWorkbench. Its default remains service order with a 25-row
limit; concurrent personal-view, search and export controls are preserved. Report-writer token actions
use shared buttons with visible keyboard focus and disabled reasons, preserving
reordering, removal and drag behavior. Other compatible forms and flat tables
use the same adapters; specialized financial tables retain their row/header and
grouping semantics. `DenseDataTable.tableClassName` preserves a screen's existing
minimum table width without introducing a row cap or sort.

Reproduce package-wide offline validation from the design-system directory with
`npm run test:library` and `npm run test:types`; the package's test guide documents
the source-level interaction suites. These synthetic checks establish component
and browser behavior. Live providers, backend writes, native Windows/Edge and
assistive-technology announcement journeys require their own evidence.

`node scripts/smoke-design-system-adoption.mjs --url http://127.0.0.1:5173/workstation --output /tmp/meridian-adoption`
reproduces the institution, maintenance and report-token acceptance matrix against
the fixture-only server. Its defaults run both themes at three desktop sizes and
a 200% desktop zoom layout equivalent, with exact request/selection/cancellation
IDs, keyboard ordering, drag actions and scoped accessibility checks. The optional
`--only` and `--sizes` filters produce explicitly focused evidence.

The final adoption checkpoint passes 5,100 tests across all 455 dashboard test
files, strict types, production build, 31 tooling checks and ratchets. Lint has
zero errors and 98 existing warnings. The maintained browser passes 64 checks
and 15 axe scans; the three adoption journeys pass 24 checks and 24 scoped axe
scans. All use synthetic fixtures; these counts do not certify backend services
or native Windows/assistive-technology behavior.

The routes that walk reads are answered by `src/lib/dev-fixtures/`. Read surfaces
that once returned 501 there (reconciliation readiness, statement-run detail for
the sample run, operator preference reads, ledger books, the provider capability
matrix, and the empty-state answers for escalations, valuation schedules, data
quality and the corporate-action inbox) are served from
`workstation-surface-fixtures.ts`, typed against the shared contracts. The smoke
script lists those paths and fails if one returns 501 again. Three calls stay
unanswered on purpose and are still reported: the financial-operations command
center and the close period plan (large composite projections with no synthetic
fixture yet), and the POST that records an operator visit (a write). The walk
covers a small part of the workstation: other routes, including most of Data and
Security Master reference data, still return 501 in fixture-only mode.

### Workspace-specific styling

Accounting uses one local navigation model in the workspace sidebar. Unique destinations are grouped
under Close, Records, Reconciliation, Review, and Administration; Accounting screens do not repeat
those routes in a horizontal tab strip or task-mode launcher. Governed delivery evidence remains a
Reporting handoff at `/reporting/evidence`, while `/accounting/reporting` is retained only as a
non-navigable compatibility route.
Accounting-specific split-pane, reference-panel, and journal-entry workstation styles live in
`src/styles/accounting-screen.css`, imported by `accounting-screen.tsx`, keeping route styling out of
the shared workstation stylesheet.
Command palette shell, chip, status, and group styles live in `src/styles/command-palette.css`,
imported after shared tokens in `main.tsx`, so the global workstation stylesheet no longer owns the
palette overlay rules.
Workspace filter bar, tab strip, inspector host, and document canvas primitive styles live in
`src/styles/workspace-primitives.css`, imported by `workspace-primitives.tsx`, so the global
workstation stylesheet does not own primitive-specific accessibility surface styling.
`WorkspaceTabStrip` emits stable tab ids from each panel id or an explicit `tabId`, and
`WorkspaceTabPanel` centralizes `role="tabpanel"`, `aria-labelledby`, focus, and hidden-state
semantics for route tabs that expose richer keyboard behavior.
Shared toolbar strip, dense data table, and entity-summary primitive styles live in
`src/styles/ui-kit-primitives.css`, imported by `ui-kit-primitives.tsx`, keeping dense table
keyboard/accessibility behavior and visual ownership in the same component module.
Dense row-detail panel styles live in `src/styles/dense-row-detail-accessibility.css`, imported by
`dense-row-detail-accessibility.tsx`, so row/detail focus handoff, labelled regions, selected-source
badges, and panel chrome stay owned by the accessibility primitive instead of the global stylesheet.
Reporting exposes route-owned task modes as Daily Reporting Cockpit, Report Builder, Run Status,
Delivery Evidence, Exports, and Governance. `/reporting` is the Daily Reporting Cockpit landing
route and stops at the daily decision queue plus focused task-mode links instead of rendering the
full builder surface. `/reporting/report-builder` owns governed output design and schedules,
`/reporting/run-status` owns queue posture, `/reporting/report-packs` keeps the report-pack
approval workflow panel while presenting as Delivery Evidence, `/reporting/exports` owns governed
export artifacts, and `/reporting/governance` owns access, approval, lifecycle, and audit controls.
Each queued daily item exposes blocked status, owner, affected output, next action, and proof or
evidence posture so browser Reporting matches the WPF cockpit decision model.
Report Builder populates the field palette and filter choices from the selected preview dataset.
Choose retained rows, paste JSON or CSV, or select a sample. Drop fields into the grid or add them
with the field selectors. A source change preserves placed fields and flags those missing from the
new dataset. Drafts can be saved independently of preview, and governed runs validate their fields
against the certified ledger snapshot.
The Reporting task-mode resolver, report-pack route detector, and launcher links live in
`reporting-screen.task-mode-view-model.ts`, keeping the daily-cockpit IA out of the broader
reporting view model.
Financial Record Explorer drawers now render the shared Number Passport component for the selected
record, carrying source, freshness, reconciliation, approvals, report usage, blockers, evidence
packet, and audit-trail facts through the Accounting, Portfolio, Security Instrument, and Reporting
provenance surfaces. DTO-backed explorers also restore `frexExplorer`, `frexView`, `frexSearch`,
`frexFilter`, and `frexRecord` query state, emit a `Share state` link whose accessible name names
the selected saved view, search text, explicit filters, and proof record when present, and require
operators to supply stable saved-view names instead of timestamp-only labels, keeping browser FREX
review URLs portable without duplicating saved-view storage in React.
FREX route-query parsing, filter restoration, share-link serialization, and accessible share-state
summaries live in `financial-record-explorer.view-state.ts` so the React shell stays focused on DTO
rendering and Number Passport proof presentation.

The browser type mirrors include additive instrument-role, book-position, economic-state,
economic-event, projection-lineage, authoritative book-context assertion, and existing rule-pack
reference shapes. Candidate, posting-command, and Asset Operations payload fields remain optional
for older JSON. The browser submits posting intent and assertions only; server services resolve
authority, and the same shared contracts remain available to WPF without browser-owned accounting
logic or a new route.

`ui-api-routes.generated.ts` includes `SecurityMasterAssetClasses` and
`SecurityMasterAssetClassDefinition`. `SecurityIdentifierKind` includes `LoanX` and `Clip`, and the regulatory derivatives kinds `Uti`, `Upi`, `MarkitRedEntity` and `MarkitRedPair`.

The passport editor builds its term picker from `GET /api/security-master/asset-classes/{assetClass}`
(`security-master-schema.api.ts`): scalar-editable terms grouped as the registry declares them,
a value control per editor kind, and a client pre-check
(`security-passport-schema-fields.view-model.ts`). The free-text field path stays as a fallback.
The pre-check mirrors the shared `SecurityAssetTermFormModel` and is pinned to it by a parity
contract: `SecurityAssetTermFormParityFixtureTests` (tests/Meridian.Tests) generates
`src/test/fixtures/security-asset-term-form-parity.json` from the registry and form model, and
`security-passport-schema-fields.parity.test.ts` replays it through the mirror — field sets in
declared order, value choices, and every validation verdict over a fixed corpus. The server-side
governed validator remains authoritative.

## Security Master publish outcome

`SecurityMasterPublishResult` in `lib/api/security-master-workbench.api.ts` carries an optional `canonicalMerge`. It says whether publishing the approved edit changed the golden record (`Merged` or `AlreadyCanonical`) or not (`OverlayOnly` or `NotApplicable`). When an approved proposal is stale because its field changed after the draft, the publish route answers 409 with `stale-field-proposal`. The existing classifier reports that as a revision-state conflict carrying the server message.

Statement run detail, capital accounts and the governed-approvals poll ignore a response that
arrives after a newer request was issued. Capital accounts shows its loading banner, never the
previous scope's rows, while a changed query loads.

## Security Master declared exercise outcome

`SecurityMasterScheduleSummary` and `SecurityMasterScheduleBook` (`types/workstation-6.ts`, `types/workstation-7.ts`) carry an optional `declaredExercise`: the typed outcome of a record's declared call and put schedule (`status` of `Resolved` or `Blocked`, `asOf`, `blockers` with a `code` and `reason`). It is absent for a record that declares no schedule. No screen reads it yet; the passport statuses the screens already render are what change when a schedule is blocked.

## Analytical investigation views

These views extend existing workspaces and retain their tables and inspectors. They are read-only
investigation surfaces; chart selection does not grant trading, posting, election or approval authority.

| Existing surface | View and interpretation |
| --- | --- |
| Trading / Risk | Execution journey joins exact order aliases to retained audit decisions and genuine session fill reports. Expand events for source, actor, event/recording-time basis and identity. Source availability, truncation, unknown stages and elapsed gaps remain explicit. Completed-order summaries are not individual fills. |
| Data / Quotes | Market-depth quantity illustration freezes an identified snapshot and highlights the chosen side, partial final level and uncovered quantity. Beyond the returned ladder means **beyond displayed depth**, not exhausted market liquidity or predicted execution. This does not seed an order ticket. |
| Strategy / Covered call | The screening map plots DTE and delta and synchronizes contract selection with the chain inspector. Boundaries describe captured preview filters; other requirements remain visible. Unknown measurements, partial expiry coverage and snapshot times remain inspectable. |
| Accounting / Margin control | Currency-separated paired maintenance-margin dots and provider excess-liquidity bars retain broker/provider authority, diagnostic model names, evidence dates and missing values. Zero is the explicit deficit boundary. |
| Portfolio / Loan book | Contractual maturity buckets show current principal outstanding separately by currency, with overdue/unknown buckets and exact facility drilldown. They are not scheduled repayments, undrawn commitments or a refinancing forecast. |
| Portfolio / Family office | The directed ownership map consumes the supplied graph and effective dates, distinguishes Owns from advisory/custody/registered-holder links, and highlights legal paths for selected assets. Structure-date changes do not relabel current financial balances. Unknown percentages, cycles and missing endpoints remain visible; economic exposure is not inferred. |
| Portfolio / Family office | Private-capital lifecycle rows keep commitment, called, unfunded, distributions and NAV separate, group by strategy/vintage and retain currency, availability, exact amounts and source/activity drilldown. Distributions and remaining NAV are never an additive commitment stack. |
| Security instrument / Bond analytics | The callable-bond horizon uses server-authored maturity/exercise scenarios and governing yield-to-worst ties. Holder puts remain separate from issuer-call YTW. The payment strip separates interest/principal and links exact-value details. Rates are annual fractions and amounts are per 100 face. Notice deadlines do not establish an actual call. |
| Data / Corporate-action inbox | The weekly security/date calendar distinguishes ex, record, payment and actual retained election cutoffs. Select an event to open its exact case. Election timestamps retain offsets/source evidence; ex-date and case SLA dates never become election deadlines. |
| Accounting / Selected journal disposal tax results | The parcel scatterplot uses retained holding days and supplied tax character. Selection preserves exact economic/recognized gain, deferred loss and provisional/settled evidence. This is journal-scoped; it does not imply portfolio-wide tax aggregation. |
| Strategy / Promotions | The robustness landscape compares retained sweep points across two numeric axes and a fixed remaining-parameter slice. Metric/threshold controls expose acceptable regions, missing/failed/repeated cells and selected-run evidence. It is in-sample sensitivity unless separate out-of-sample evidence exists; no new sweep-launch or promotion authority is introduced. |

Each view provides keyboard operation and an inspectable table/detail alternative; color is
supplementary to labels and symbols. Source failures, unsupported calculations and missing values
remain visible instead of becoming zero. Existing tokens, SVG and semantic HTML are used without
new chart dependencies. Scope changes invalidate in-flight reads and selected evidence where applicable.

Explicit fixture-only demonstration routes live in `src/lib/dev-fixtures/analytical-fixtures.ts`.
They demonstrate currency separation, historical relationship filtering, missing depth/evidence and
parameter-grid gaps using synthetic records. They do not replace failed authoritative reads.
The private-capital retained source and election-calendar companion formats are documented in
[`Meridian.Ui.Shared`](../../Meridian.Ui.Shared/README.md#analytical-read-model-evidence).

## Diagrams

See `DIA-BROWSER-WORKSTATION` and `DIA-PAPER-SESSION-REPLAY` in
`docs/source/data/diagram-index.yml`.

## Strategy Builder

`/strategy/builder` (`src/screens/strategy-builder-screen.tsx`, nav label `Builder` under `Strategy`)
edits a strategy definition as data and is a sibling of the Strategy Designer. It talks only to the
`/api/workstation/strategy/builder/*` routes through `STRATEGY_BUILDER_API_ENDPOINTS` and
`src/lib/api/strategy-builder.api.ts`; the wire types are in `src/types/strategy-builder.types.ts`.

- **Editor.** One section per part of the model (basics, instruments, groups, parameters, components,
  series, base allocations, trade rules, rebalances, selections, halts). Every control is addressed by the path the validator
  reports (`rules[0].exits[1].when`), so edits and findings share one addressing scheme.
- **Composition.** Groups, components, selections, trade stages and parameter rules
  (`strategy-builder-composition*`) are optional parts of the definition. They are left out until
  used and removed with their last row, so opening and saving an older definition does not change its
  revision. `strategy-builder-composition.test.tsx` reads a definition the engine wrote and fails if
  the form would lose any of it.
- **Validation.** Each change is checked after a 400 ms pause; only the newest response is applied.
  A finding renders beside the field its path addresses, or on the nearest enclosing row or list
  when that field does not exist; findings with no location are listed in the summary. A result for
  an older version of the definition stays visible but never counts as runnable.
- **Vocabulary.** The catalog is searchable and grouped; choosing an entry inserts it at the cursor
  of the expression field last worked in.
- **Saved definitions.** Save sends the revision the definition was opened at. A 409 is shown as a
  conflict with a reload choice and never retried without it; Save as creates under a new identifier
  and never sends a revision. A definition imported from a file is detached from whatever was open.
- **JSON view.** The definition can be edited as text; unknown properties are dropped and named
  before applying, because the service rejects them.
- **Research backtest.** Run is available only for a runnable, checked definition. The service
  answers 400 with the ordinary response shape when it declines a run; that body is rendered, not
  treated as a transport failure. `totalReturn`, `annualizedReturn`, `maxDrawdownPercent` and
  `winRate` are fractions and are shown through `formatRatioAsPercent`. The response carries no
  currency, so amounts are grouped decimals without a symbol. The run records nothing and grants no
  authority to trade.

- **Background walk-forward studies.** `strategy-builder-study-runs.tsx` lists them above the study
  tabs and polls every 2 seconds while one is outstanding, every 30 seconds otherwise. Null progress
  is worded as unknown, a failed list read never reads as empty, and `?studyRun=<id>` opens one
  study. A retry after a lost response sends the same submission identifier. The page has no
  permission source, so the controls are shown and the server's 403 is rendered.
- **Security Master.** The symbol field searches the Security Master through the existing
  `searchSecurities` client and fills the symbol (and an empty alias); typing any symbol always
  works, and a refused search (401/403) is reported once and not retried. Each instrument shows the
  reference card the latest validation returned (`validation.instruments`): status, descriptive
  facts, identifiers, recorded values and dates, dividend history and corporate actions a backtest
  cannot apply. A recorded value inserts `Alias.name` and a recorded date `Alias.days_to_name` into
  the expression field last worked in. A typed constant overrides a recorded value of the same
  name; the card shows both and can remove the typed one. A card is withdrawn as soon as the alias
  or symbol typed no longer matches it. When `securityMasterAvailable` is false one notice replaces
  the cards. The trailing-365-day dividend total is computed in the browser for display only.
- **Corporate actions.** The backtest form sends `corporateActions` (Security Master by default)
  and, when ticked, `requireSecurityMaster`. Cash events are sent for the first two sources and
  withheld for adjusted prices, which the service refuses them with. `instruments` and
  `securityMasterAvailable` are response-only and never part of a request. `useStoredDividends`
  ("Use imported dividend histories", on by default) is always sent, with the single backtest and
  with every study.
- **Data sources study.** `strategy-builder-source-study.tsx` adds a "Data sources" tab to the
  studies (`/provider-sensitivity`): the backtest rerun on each stored source's bars alone, a row
  per source, and for each pair of sources the disputed closes and the trades only one run made.
  Choose two to six names or leave the default unrestricted. After a source limit or unknown
  name refusal, select names from the returned inventory and run again. The baseline includes
  all stored sources. Editing the selection marks the last result stale. Filter pair detail by
  disputed closes, unequal coverage, changed decisions or a sign reversal. The headline always
  covers the whole result. Recording uses the same settings in a fresh saved-revision run.
  Open a pair for shared equity observations, full-run drawdowns, simulated fill coverage and
  the effect of commissions. **Inspect sources** in retained research reopens these findings on
  the recorded revision. See [measurement and compatibility](../../../docs/engineering/strategy-builder-research-evidence.md#investigating-identical-exits-with-different-risk).
  A pair with disputed closes also offers **Which days mattered?**
  (`strategy-builder-decisive-days.tsx`, `/provider-sensitivity/days`): choose the source to start
  from and test each disputed day, at most 30. The result shows in its own pair, goes out of date
  with the comparison, and is not recorded. No source is called right. See
  [which disputed days mattered](../../../docs/engineering/strategy-builder-research-evidence.md#which-disputed-days-mattered).
- **Studies.** `strategy-builder-studies.tsx` adds a parameter sweep (`/sweep`), a walk-forward
  study (`/walk-forward`) and a cost sensitivity ladder (`/cost-sensitivity`). Each posts the same
  backtest request the single run would send, so the window, cash, costs and cash events are
  entered once; settings errors are marked on the backtest form. Only the definition's own named
  parameters can be varied, as a comma-separated list, a from/to/step range, or both. The
  service's limits are checked before sending and stated beside the run button: 200 combinations
  per sweep, 1,000 backtests per walk-forward (windows × (combinations + 1), with windows counted
  the way the service lays them out), 12 slippage levels of 0 to 1,000 bp, and no step shorter
  than the test period. A refused study (400 in the ordinary shape) is rendered with its `error`,
  validation findings and `warnings`, like a refused backtest. A study runs as the builder's one
  request in flight, so every other command waits for it. Apply writes a sweep row's parameter
  values into the definition being edited; it does not save.
- **Walk-forward evidence.** Both the current result and **Inspect windows** in retained
  research use `WalkForwardAnalysis`. It charts matched training and test scores, shows
  selected parameters and distinguishes missing tests or baselines from measured zero.
  Each omission total holds the other selections fixed. This differs from *By period*,
  which uses one definition instead of selecting anew on earlier training data.
  See [coverage and interpretation](../../../docs/engineering/strategy-builder-research-evidence.md#reading-walk-forward-evidence)
  and [sealed working sets](../../../docs/operators/research-working-sets.md).
- **By period and Combine.** `strategy-builder-portfolio-studies.tsx` adds two more study tabs.
  *By period* (`/periods`) splits the run by calendar year, quarter or month and states whether
  the result rests on one period: the result without the best period, how many periods gained,
  and a table of each period's rule contribution, net P&L, baseline, return, largest fall and
  closed trades. *Combine* (`/combination`) runs the definition in the editor beside saved
  definitions, each on capital entered per sleeve, reusing the window and costs of the backtest
  form. Saved definitions are fetched when the study runs. The results show how much volatility
  holding the sleeves together removed, the combined figures, a chart of the combined value and
  each sleeve, each sleeve's share of capital, risk and net P&L, the correlation of every pair,
  and instruments more than one sleeve names with the shares they traded against each other.
  Two to eight sleeves are accepted; the plan and what blocks it are stated beside the run
  button. When a sleeve cannot run the service combines nothing and each sleeve's error is
  listed. Neither study records a run, proposes orders or grants authority to trade. The single
  backtest's results also list where each instrument's bars came from and flag an instrument
  fed by more than one source.
- **Charts.** `strategy-builder-charts.tsx` draws what `strategy-builder-charts.view-model.ts`
  shapes. The single backtest sends `includeDailySeries: true` (studies never do) and its results
  gain: drawdown from peak for strategy and baseline under the equity curve (computed from
  `equity`); a signal chart of chosen series (by default the first one a rule's entry names) with
  threshold lines at a parameter's value and optionally its negative, a marker on each trade's
  entry and exit day, and each instrument's close beneath on the same day axis; closed trades by
  return and by days held, their running P&L and P&L by exit reason; per rule, entry signals that
  traded against those each reason blocked (`signalBreakdown`); and a per-instrument strip of days
  with and without a bar, by month once a run passes 130 trading days. Long series are thinned to
  each bucket's low and high for drawing; markers and the crosshair stay on the exact day. The
  sweep's two-parameter grid is a heatmap that diverges around zero for every objective but win
  rate, and the walk-forward shows training against test objective per window. A response
  without `daily` or `signalBreakdown` renders with those charts left out or explained. Each
  chart has an accessible name, a description and a table alternative. The data policy's
  `requireFreshPrices` is edited beside the other two fields and normalized like them.
- **Dividend history.** `strategy-builder-dividends.tsx` lists the imported histories
  (`GET /dividends`), shows which of the definition's instrument symbols have one, and imports
  (`PUT /dividends/{symbol}` with `csv`), views and deletes them. A chosen `.csv` file is read in
  the browser and only its text is sent. A refused import (400 with `errors`) lists every problem
  and leaves the form as entered. Reading needs strategy view or manage permission; importing,
  deleting and every study need manage, and a 403 is reported in place.
- **Leg balancing and the regime series.** Each trade rule has a `balanceLegs` checkbox ("Balance
  the legs"), normalized, exported and imported like the rule's other fields (default false). The
  backtest settings add "Split trades by series", an optional select of the definition's series
  sent as `regimeSeries` only when chosen; a choice the definition no longer declares is refused
  on the form, because the service answers 400 for it. Studies and the universe scan reuse
  the same request, so they carry it too.
- **How far to trust a result.** `strategy-builder-trust.tsx` (shaped by
  `strategy-builder-trust.view-model.ts`) adds two sections after trade statistics. "How far
  to trust the trades" prints the service's verdict sentence with the mean return, its 95%
  interval, the t-statistic, the share of resamples above zero and the closed-trade count, and
  draws the interval against zero with the `IntervalBar` chart. "By regime" is a table of the closed trades by the regime they were
  entered in, with bars of trade P&L, and appears only when `regimes` is present. A response
  without these fields renders without the sections.
- **Scans.** `strategy-builder-scans.tsx` is a card of three tabs over the definition being
  edited, with results in `strategy-builder-scan-results.tsx`. One universe editor is shared by
  the first two tabs: a symbol list (comma, space or newline separated, upper-cased and
  de-duplicated; "Use every symbol with stored bars" fills it from `GET /scan/symbols` for the
  window the tab reads) or explicit candidates (optional label and one symbol per instrument
  alias). The candidate count is stated and the limit of 300 checked before sending: n for one
  instrument, n(n − 1) / 2 for two, explicit candidates only beyond two. The browser always
  sends `symbols` or `candidates`, never `allStoredSymbols`, so the count shown is the count run.
  *Universe scan* (`POST /scan/universe`) posts the backtest request with the universe and an
  objective and shows the ranked candidates with the best one marked; "Use these instruments"
  writes a row's symbols into the definition's instruments by alias. *Signals now*
  (`POST /scan/signals`, as-of date defaulting to today UTC and a lookback of 1 to 3,660 days)
  lists candidates by their most advanced rule (entered, blocked, in a trade, quiet, failed),
  flags a last bar earlier than the as-of date, and shows the first three series as columns with
  the rest in the table's Columns menu. *Pair statistics* (`POST /scan/pairs`) does not use the
  definition; its window follows the backtest window until changed, and "Use this pair" fills a
  two-instrument definition's instruments in order. Writing instruments never saves. A refused
  scan (400) is rendered with its `error`, findings and `warnings`; pair statistics carry no
  validation, so their refusal is read from `error` alone.
- **Saved scans.** "Save this scan" posts the signal scan request that produced the result on
  screen (`POST /saved-scans`); the server drops its date. The list in the Scans card runs one as
  of a chosen day (`POST /saved-scans/{scanId}/run?asOf=`), shows new and ended signals against
  the previous run (or says it is the first run) above the full result, and deletes after
  confirmation. Nothing runs on a schedule.
- **One request in flight.** Scans and every save, run or delete of a saved scan go
  through the builder's single command slot (`scanning`, `keeping`), like studies, so the run
  buttons of the other cards wait. Reading the lists and the stored symbols needs strategy view
  or manage permission; everything else needs manage, and a 403 is reported where the command
  was started.

Pure logic is in `strategy-builder-screen.view-model.ts`,
`strategy-builder-studies.view-model.ts`, `strategy-builder-portfolio-studies.view-model.ts`,
`strategy-builder-charts.view-model.ts`, `strategy-builder-trust.view-model.ts` and
`strategy-builder-scans.view-model.ts`; state and requests are in
`strategy-builder-screen.state.ts`, `strategy-builder-studies.state.ts`,
`strategy-builder-scans.state.ts` and `strategy-builder-dividends.state.ts`. There are no development fixtures for these routes, so the
screen needs a running host.

## Vanilla interest-rate swap preview

`previewVanillaInterestRateSwap` in `src/lib/api/contractual-cash-flow.api.ts` calls the existing
Security contractual cash-flow preview with `calculationProfile: "vanilla-irs-v1"`. It is an
analytical read with no development fallback and no posting action. See
[contractual projections](../../../docs/domain/contractual-cash-flow-projection.md).

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-UI-DASHBOARD -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-RETAIN-001` | Dependency-aware market-data retention and sealed research working sets |
| `W10-STRESS-001` | Bounded portfolio rate and credit stress with comparable retained evidence |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W2-PROMO-001` | Paper promotion evidence and operator acceptance |
| `W3-CONT-001` | Research to paper continuity |
| `W4-RPT-001` | Governed report pack readiness |
| `W5-ACCT-001` | Accounting records and operational evidence |
| `W5-MASSET-001` | Multi-asset operational coverage proof lane |
| `W5X-CONNECT-001` | Custodian and broker statement connector library |
| `W5X-EVIDENCE-001` | Evidence Vault productization |
| `W5X-STMT-ONBOARD-001` | Statement reconciliation onboarding wedge |
| `W6-BTSTUDIO-001` | Backtesting studio evidence loop |
| `W12-ENTITY-001` | Effective entity lifecycle and audited book-control migration |
| `W12-ICPAIR-001` | Durable reviewed counterpart proposals and aged intercompany breaks |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-UI-DASHBOARD -->
| TODO | Title | Status | Priority |
| --- | --- | --- | --- |
| `TODO-SRC-UI-DASHBOARD-001` | Add browser workstation route diagram coverage for paper readiness | done | medium |
| `TODO-SRC-UI-DASHBOARD-002` | Wire Accounting Transaction Lab browser endpoint requests to shared API contracts | done | high |
<!-- source-todos:end -->

## Design-system development

Start at the [component registry](../../../Meridian%20Design%20System/api/README.md#find-a-canonical-component) to find the native entry point and supported capabilities. See the [component architecture guide](../../../Meridian%20Design%20System/docs/COMPONENT_GOVERNANCE.md) for ownership and the Data Quality Watch example. Keep feature queries, projections, scenarios, and tests beside the feature. Reusable components receive presentation data and callbacks over their props.

From the repository root, `npm run check:design-system` runs the focused integration
checks without installing dependencies, rewriting baselines, regenerating checked-in assets, or starting
a browser. Use the Node 24 version selected by `.nvmrc`, install both the dashboard and
`Meridian Design System/` dependencies with their committed lockfiles, and provide Python 3
(`MERIDIAN_PYTHON` can select its executable). The command rejects stale direct dependencies
before running consistency, typography, component, asset, gallery, action-contrast, package
freshness, and export-integrity checks. It is a focused development check; the full application
and broader legacy package-governance checks retain their own scope and results.

`npm run ratchets:update` from this directory records reductions in existing screen-level UI
debt. It refuses new offenders or per-file increases and preserves the baseline on failure.

Start `npm run dev:fixtures` from the repository root and open
`http://127.0.0.1:5173/workstation/__design-system` to inspect the native component workbench.
It is available only in fixture-only Vite development, before application data providers mount;
production and backend-connected development do not expose it. The workbench uses the actual
Button, Badge/status, form, table, and inspector adapters with fixed synthetic records. Appearance,
density, explicit-light surfaces, data states, and button states live in its shareable URL, with
a Reset control. It makes no backend requests and does not use operator preference storage.

Browser integration verification is explicit: `npm run check:design-system:browser` from the
repository root runs the maintained design-system smoke profile. Use its `--help` output for
server, URL, and evidence-directory options. The profile exercises real fixture-backed routes
and the workbench, including font loading, selected-state contrast, keyboard focus, appearance,
density, and asset health; failures retain machine-readable results and screenshots.

The exported package's `tests/gallery.html` reads its specimen inventory directly from
`_ds_manifest.json`, with metadata, filters, links, and one optional preview at a time. A loaded
specimen document is not a conformance verdict: some specimens retain their Design Component or
external-runtime requirements. Package conformance and browser regression harnesses remain separate.

## Validation

The C# route and workspace catalog mirrors in `src/lib/*.generated.ts` are local build outputs.
`npm ci` prepares them, and the dev, lint, typecheck, build and test commands regenerate them
before use. Python 3 must be available; set `MERIDIAN_PYTHON` to select its executable explicitly.
After installing dependencies with lifecycle scripts disabled, run `npm run generate:contracts`
before invoking tools directly. CI publishes generated workstation assets from the current source.

TypeScript is pinned to 5.9.3 in the package manifest and lockfile. This stays within the
`typescript-eslint` supported compiler range while updating the previous 5.7 baseline.
After compiler updates, run `npx tsc --noEmit` from this directory and the focused Vite
configuration tests before rebuilding the workstation assets.

Launcher/process ownership coverage runs from the repository root with
`node --test scripts/dev/web-dev.test.mjs`. Focused Vite/API mode coverage is in
`src/vite-config.test.ts` and `src/lib/api.development-modes.test.ts`.
Shared scenario coverage runs with:

```bash
npm --prefix src/Meridian.Ui/dashboard run test:vitest -- src/scenarios/scenarios.test.tsx src/vite-config.scenarios.test.ts
node --test scripts/dev/web-screenshot-scenarios.test.mjs
```

```bash
npm --prefix src/Meridian.Ui/dashboard run lint
npm --prefix src/Meridian.Ui/dashboard run test
npm --prefix src/Meridian.Ui/dashboard run build
npm --prefix src/Meridian.Ui/dashboard run smoke:workstation
```

`smoke:workstation` also audits six task routes (Today, Accounting reconciliation, exceptions and
ledger, Portfolio NAV, Trading) with axe at WCAG 2.0–2.2 A/AA, and focuses each control in the
reconciliation inspector to check nothing covers it (SC 2.4.11 Focus Not Obscured). Serious and
critical axe findings fail unless `scripts/smoke-workstation-axe-baseline.json` lists them as
`route:rule`; that baseline only shrinks (`npm run smoke:workstation -- --write-axe-baseline` locks
in a removal and refuses any addition). `--skip-a11y` skips both checks. Set
`CHROMIUM_EXECUTABLE_PATH` or `MERIDIAN_CHROMIUM_PATH` to use a system Chromium. The helpers are
covered by `scripts/smoke-workstation-a11y.test.mjs` (`npm run test:tooling`). The smoke is not
part of `scripts/ci.sh`. API responses use the same typed Accounting scenario and exact fixture
composition as screenshot capture, without a separate Accounting JSON copy.

Linting is a correctness-only ESLint flat-config baseline (`eslint.config.mjs`): typescript-eslint
recommended, react-hooks rules, and a local kebab-case filename rule with grandfathered
PascalCase/camelCase directories (`components/accounting`, `components/charts`,
`features/accounting`). No stylistic or formatting ESLint rules are enforced. `react-hooks/exhaustive-deps`
stays a warning; treat new warnings in touched files as part of the change. After ESLint,
`npm run lint` runs `scripts/check-typography-floor.mjs`, a ratchet on the 12px type floor. It
counts sub-12px text per file: Tailwind `text-[Npx]` arbitrary sizes and CSS `font-size` below
12px, excluding `*.test.ts(x)` fixtures. A file that gains occurrences, or a new file with any,
fails against `scripts/typography-floor-baseline.json`. Run the script with `--update-baseline`
after a reduction; it refuses any increase, so the baseline only shrinks. Screen-level
accessibility is exercised by the `src/screens/*.a11y.test.tsx` suites plus axe assertions embedded
in the larger screen tests; keep new screens covered by at least one axe render.

## Change rules

Do not create mobile-first workflows or native mobile clients. Prefer shared read models and
endpoint contracts for behavior also consumed by WPF or host workflows.

## Related docs

- `src/Meridian.Ui/README.md`
- `docs/product/meridian-design-document.md`
- `docs/architecture/desktop-layers.md`
- `docs/source/generated/source-module-index.md`
- `docs/reference/accounting-report-packs.md`
- `docs/operators/governed-reporting-operations.md`

Browser reconciliation route helpers include the shared Accounting casework family for assignment, lifecycle transitions, comments, taxonomy, sign-off, reopen, audit, bulk triage, and bulk status/result lookup; keep these helpers aligned with `UiApiRoutes` and WPF consumers.

Browser extensibility route helpers expose the shared core extensibility catalog plus tenant-template activation-readiness, activation, and activation-history endpoints; keep `src/types.ts` aligned with `Meridian.Contracts.Extensibility` instead of adding UI-local workflow or rule shapes.

### Intercompany journal drafts, counterpart picking and confirmation close policy

The counterpart-proposal panel picks the existing counterpart journal from the posted journals the server's link
check would accept (`entityOperationEndpoints.counterpartCandidates`); changing the counterpart book clears the
choice, and linking still re-checks it. The balance-confirmation screen includes
`accounting-screen.entity-confirmation-close-policy.tsx`: propose which confirmation findings block close, then a
different reviewer approves; reject or disable needs a reason. Without an active policy confirmation stays advisory.

## Accounting close browser surface

The External GL route also hosts bounded accounting onboarding for one entity, explicit account
population and date range. Its shared onboarding API retains criteria revisions, exact import and
mapping identities, comparison snapshots, difference ownership, independent reviewer decisions and
frozen readiness packets. Historical comparisons can be reproduced from retained inputs. Readiness
shows unresolved differences across every required date; a later clean period does not clear an
earlier required period. The browser never substitutes fixtures for these authoritative reads or
writes, computes readiness, imports missing sources automatically, or grants accounting authority.
Focused workflow, stale-response and accessibility coverage lives in
`accounting-screen.onboarding-panel.test.tsx`; API boundary coverage lives in
`lib/api/accounting-onboarding.api.test.ts`.

The Accounting route reuses fund-operations ledger views and now includes trial-balance source-event and approval drill-through affordances. Keep browser-only rendering in `src/screens/accounting-screen.tsx` and shared accounting close contracts in `src/features/accounting/accountingCloseModels.ts`.

Accounting Ledger Explorer also includes the first W10-CONSOL-001 consolidation slice. Operators
preview an authoritative effective-dated ownership perimeter, inspect gross/proposed/posted and
consolidated account balances, retain unmatched reciprocal differences, and create drafts for the
existing journal approval workflow. Source disclosures show the exact posting entity, counterparty,
journal, book, line, debit, credit, and effective date; correction links and renewed-review status stay
visible. Changing scope discards prior results, and failed requests require another preview. All
amounts and eligibility are server-owned. This slice supports exactly two directly wholly owned
entities, Primary basis, one shared functional currency, and a dedicated elimination book; it excludes
foreign currency translation, minority interests, and nested ownership. Browser regression coverage
is in `accounting-screen.consolidation-panel.test.tsx`.

The close workspace (`/accounting`) exposes **Prepare next period**. Operators select an
authoritative source plan, capture or reuse a retained template version, specify each task's
calendar rule, select an authoritative target book and period, and resolve owner and policy
changes before previewing. Calendar dates, dependency preservation, fresh evidence and sign-off
requirements, stale-preview checks, and duplicate prevention are owned by shared close services.
The browser never calculates rollover deadlines or copies completed controls. Prior completions,
approvals, reviewed evidence, journal references and locks remain on their original period.

All preparation reads and writes disable development fallback. Target-book discovery uses the
authoritative source book's fund identity; stale or mismatched responses are discarded. A lost or
interrupted creation response is retried with the same preview and idempotency key. A typed stale
or missing preview response requires a new preview. Before creation, the browser saves only the
opaque request identity in session storage. Reload and navigation recover that same request after
fresh authorized source, template and book reads; no cached approval or preview state is reused.
The creation result retains template version and history
and links back to the prepared close scope. Reloaded plans expose their retained preparation
lineage and creation history through the shared plan configuration. Focused coverage lives in
`accounting-screen.prepare-next-period.test.tsx` and `close-preparation.api.test.ts`.


## Reconciliation queue and inspector

Quick filters above the workbench count the loaded cases matching the current search. High
or critical, Unassigned and SLA breached include only open or in-review cases. A team counts
as an assignment. Breaches use the recorded SLA state. These filters can overlap. The counts
are partial while the source is incomplete. A filtered-out selection remains identified in the
inspector. Case navigation, bulk selection and handoff exports follow the visible queue.
The case status selector and saved views use the same `reconciliationStatus` query field.

`/accounting/reconciliation` leads with a reconciliation-run picker, statement-import evidence access, and a break queue beside the selected
break inspector. Assignment, resolve and dismiss controls belong to the selected record, before
its supporting facts. Existing service permission checks, operator identity, rationale validation,
casework outcomes and financial calculations remain authoritative. Exceptions reuses the queue
pattern without constraining its cross-run casework to one run.

Operator identity in the browser is the signed-in username from `GET /api/auth/me`
(`lib/api/auth.api.ts`, `hooks/use-signed-in-username.ts`), never the session `displayName`, which
the host fills with a desk label shared by every operator on the desk. The username keys
per-operator recovery state: reconciliation decision and batch recovery, retained asset-accounting
commands, the journal workbench session identity and the keys that remount per-operator panels.
Request bodies carry no actor; the reconciliation review/resolve, Plaid, Settings governance
(ledger mapping, role profiles, scoped access, approval policy, close calendar, asset profiles,
Security Master create) and provider-integration routes take it from the authenticated session.
`settings-screen.test.tsx` fails any Settings call that puts an actor field in its request.

`accounting-screen.reconciliation-workbench.tsx` owns the work surface.
`accounting-screen.reconciliation-resolve-dialog.ts` owns rationale and confirmation state;
existing view-model exports remain compatible. Supporting account
oversight, calibration/history, readiness, source comparison and run evidence remain available in
labelled disclosures. Statement import IDs and strategy reconciliation run IDs remain distinct;
the UI does not infer a mapping between them.

The cash comparison shows “Can't assess” when cash-flow coverage or a required amount is unavailable.
Measured zero variance can still show “Balanced.”

Statement import links open Match using the source import and break IDs retained on the queue row.
Match checks the current queue when the shell snapshot lacks the requested break. Its casework and
evidence links use the governed queue row's ID. An unavailable target gets an explicit notice.

`reconciliation-view-state.ts` stores `reconciliationRun`, `reconciliationBreak`,
`reconciliationSearch`, `reconciliationStatus` and `reconciliationSort` in the URL, preserving
shared operating scope, unrelated query parameters and the hash. Search replaces the current
entry; discrete choices create history entries. Clear filters clears search/status while retaining
sort. Queue scroll lives on the browser history entry and restores after asynchronous rows arrive.
Screen-local controls retain keyboard focus instead of triggering shell navigation focus.

Filtering preserves the selected inspector even when its row is outside the results. A missing
explicit selection remains unavailable with a notice instead of silently selecting another record.
Scope revisions invalidate old rows and pending results, including A–B–A navigation.
Committed same-scope outcomes update the queue across run changes while obsolete action notices
stay suppressed. Pending or
failed queue reads disable actions; view state never stores financial authority or approvals.
Urgency sorting uses the supplied SLA state and case priority, not displayed amounts or currency.

At constrained browser widths, Inspect selected break and Back to break queue switch between
surfaces. Enter/Space on a break row opens its inspector; Escape restores queue focus. Statement
run activation retains its own detail target. Table overflow stays within the queue.

The shared shell's `WorkspaceStatus` exposes affected areas in a compact disclosure and disables
Retry while recovery is in progress. Scope announcements distinguish applied dimensions from
those retained for other workflows. The seven root workspaces and WPF remain unchanged.

Focused regression coverage includes `reconciliation-view-state.test.tsx`,
`accounting-screen.reconciliation-continuity.test.ts`, `accounting-screen.reconciliation-workbench.test.tsx`,
`app-shell.route-focus.test.ts`, and the existing Accounting, shell and accessibility suites.

## Native commitments and capital calls

Accounting → Capital accounts links to the native commitment-to-cash workbench at
`/accounting/capital-calls`. Select a retained ledger book; the server resolves entity, fund,
currency, tenant and company authority. Reads disable development fallback and explicitly
report unavailable persistence or unsupported book scope.

Commitment revisions retain source terms and evidence before explicit review and approval.
Call previews retain the reviewed server plan hash. The notice date selects one effective
approved revision per commitment; inactive successors are excluded without reviving older terms.
Changing that date clears selection and prior previews.
Issuance and funding only queue governed journal drafts. Posted balances and receipt identities
come from the shared authority. Decimal text is preserved without browser allocation or rounding.
Retained calls and their detail show an overdue receivable only when a posted outstanding balance
remains after the due date, evaluated at the server view's UTC date rather than the local clock.
Funding requires a distinct receipt identity, bank-line identity and retained bank evidence.
The cash-receipt panel imports a reviewed BankEvidence/BankStatement JSON observation through
the native book-scoped authority. It submits only the accepted Evidence Vault reference and
document ID. The returned source fills bank-line identity, exact amount, effective date and
evidence; a fresh match confirmation is required before the separate funding-draft action.
Import conflicts preserve existing cash fields and never create local balances or journals.
The bounded funding workflow uses the call's accounting period; closed-period or different-period
receipts require a separately supported correction or receipt workflow and remain blocked here.
Notice generation creates a Reporting draft; governance and delivery states remain separate.
Each installment has its own notice action and retained status, including when one investor has
multiple commitments in the call. New requests explicitly select that line's commitment.
Each deliberate Generate/Regenerate notice action creates one operation UUID. An unconfirmed
request retains that exact body for retry, recovering the original Reporting run; a deliberate
regeneration creates a new operation and run. The shared mutation lock rejects duplicate clicks.
Before sending, the original operation and exact tenant/company/entity/fund/book/currency/call/
investor/commitment target are retained in this tab's session storage; no amounts or authority are stored.
Reloading the original tab offers Recover original notice without sending automatically. The
record clears only after the response identifies that operation's exact retained run. Missing
storage blocks sending, and malformed records are removed with an explicit review notice.
An earlier investor-level pending intent migrates only when that investor has one call line,
preserving its UUID and original omitted-selector request body. Multiple lines leave that legacy
intent untouched and explain that automatic recovery cannot select an installment.
Browser reload recovery lasts while the original tab session retains its intent; server restart
recovery requires that known operation ID and the authenticated scope to remain available.
Only an authorized terminal-failure response matching the original operation's exact run enables
Generate new notice after confirmed failure. The original intent stays retained until that
explicit action safely retains a new UUID; generic conflicts, denied access, in-flight and unknown
outcomes keep the original. Failure confirmation is not persisted: after reload, Recover original
notice must obtain a fresh server confirmation before a new operation is offered. Failed run
audit history remains on the server.

Changing book selection disables the previous scope until Apply. Scope/session changes discard
old results, input changes cancel pending previews, and unconfirmed writes retain the same request
for retry. Journal and report links open the existing review workflows. The seven root workspaces
remain unchanged. Focused coverage: `capital-call-issuance-screen.test.tsx`,
`private-capital-installment-notices.test.tsx`, `private-capital.api.test.ts`, and the existing pure
capital-call presentation tests.

### Posted-ledger account drill-down

Selecting a trial-balance account in the Accounting posted-ledger panel renders
`LedgerAccountRunningBalancePanel`, which lists the account's postings for the selected period
with a running balance from `GET /api/ledger/periods/{periodId}/accounts/running-balance`.
The panel sends the selected row's accounting basis, symbol, financial account and dimension set,
so the postings and ending balance are those of that row only. Basis and row changes discard the
previous scope's response. Missing book currency remains explicitly unavailable rather than
defaulting to dollars. Legacy API callers that omit accounting basis retain an unfiltered read. The
route helper lives in `src/lib/ledger-reports-api.ts` rather than `workstation-endpoints.ts`,
which is at its file-size limit.

### External GL posting

The Accounting External GL workspace reviews exact journal export packages, mapping versions,
scoped amounts, and provider receipts. The book policy defaults to optional confirmation.
Operators certify and approve the reviewed payload, download its audit snapshot, and prepare
corrective or reversal packages from retained outcomes.

## Today and Close destinations

Use **Blocked** or **Action needed** to narrow Today by severity. These counts reflect
the source, search, visibility and owner filters. The attention total remains the shared
workstation count. **Previous item** and **Next item** move within those results.
When checked inbox items fall outside the visible rows, a notice offers to clear them.
The `todayPriority` query field travels with the source filter and saved table views.

The Close hub keeps the selected workflow, period lock, workflow blockers and recommended
action above the five views. Checklist filters show outstanding tasks, blocked tasks or
tasks eligible for acknowledgement. They use the same task flags and command guards as
the full checklist. The `closeTasks` query field survives reloads and clears when another
workflow is selected. An empty filtered list does not establish close readiness.

Run `npm run verify:investigations -- /tmp/investigations` against the dashboard Vite
server using the same Chromium and port settings as `verify:shell`. The synthetic check
covers Today, Close, reconciliation, keyboard inspection, responsive queue navigation
and scoped accessibility scans. It performs no financial commands.

Run `npm run verify:demo-session -- --host <path to Meridian.dll>` to check the first session on a
real host. It seeds a temporary demo with no credentials and no network access, finishes setup,
opens all seven workspaces inside a minute, starts an investigation and reloads. It fails on a blank workspace, an empty
Portfolio, a refused (401) read or any 429 answer.

Opening a workspace reads that workspace and the shared shell data when they are older than 30
seconds; other workspaces refresh when they are opened. When one read answers 401, the shell asks
for the session again. It clears every figure when the session is refused or gives no answer within
five seconds. When the session still stands, only the refused read is withdrawn.

`/today` and the compatible `/` home render the same ranked queue. Source filtering and the
Queue/Operational readiness view are URL state, preserving the operating scope and anchor.
Readiness is available from Today; the old `/trading/readiness` bookmark redirects to Settings
diagnostics, where the retained readiness evidence console is available in a disclosure.

`/accounting/close` groups the shared Operations Continuity read model into Board, Blockers,
Checklist, Approvals and Evidence. The selected workflow and tab round-trip through the URL.
The previous continuity route redirects with its complete query and hash. Close publication
requires a reviewed reason and confirmation; period reopening confirms the entered incident
metadata. Both retain server version guards. Break cases open the shared case inspector.

The Accounting case landing links to Close instead of repeating its summary panels. Specialized
valuation schedules, retained batch posting and period commands remain available at
`/accounting/workflow`; the Close hub links to this workbench with the active context preserved.

## Financial values and guarded decisions

The shared value inspector exposes the signed source number separately from the rounded
display. **Copy number** copies decimal text without grouping or units. If clipboard access
fails, select the read-only source number. Ledger and Amount passport drawers use the validated
proof payload. Unaddressed reconciliation measures and statement preview cells can open a
source-only inspection with their recorded context. Use `inspectionLabel` on standalone
`FinancialValue` cells outside links or buttons. Restricted, missing and mismatched amounts
do not acquire an inspection action. Legacy numeric responses cannot recover lost precision.

The [Financial value and Amount passport pattern](../../../docs/engineering/financial-value-pattern.md)
defines the shared presentation and provenance contract.

`FinancialValue` accepts exact decimal text (or null), currency/unit, a source-backed condition,
reason, optional basis/freshness, and an exact scoped amount selection. Missing is distinct from
zero. Currency minor units follow the shared ledger policy, including JPY and KWD. A value's
presence never establishes a confirmed condition. Record-level navigation remains an explicitly
unverified Record passport; eligible immutable amounts open the shared Amount passport drawer.
Trial-balance rows bind exact contributor identities and a content-addressed immutable journal
checkpoint. Mutable live Holdings cells have no owner-scoped position/mark checkpoint and do not
claim amount provenance. They retain exact fractional quantities and derivative multipliers.

`CaseInspector` owns one selected case's read, server-permitted commands, in-place rationale,
root cause/resolution, timeline, receipt and conflict review. Scope changes discard pending reads
and decisions; stale outcomes cannot enter another scope. Bulk work binds selected versions to
preview and confirmation, with expanded per-record results. Legacy unversioned adapters remain
compatible; the browser supplies guards. Do not add peer one-click mutation buttons elsewhere.

`JournalLifecycleControls` confirms the exact draft with scope and balance impact. Reverse and
close-lock require entered reasons; cancelling/Escape sends no command and restores focus. An
edited/refreshed draft requires a fresh review. Existing asset approval/posting restrictions remain.

Statement row decisions bind a retained source/mapping/scope preview. Saving an active mapping
under the same id refreshes that preview. Pending commits lock source, scope, mapping and row
choices; exclusions require reasons, and unsupported supplementary projections cannot be excluded.
Accept-as-break requires the shared case coordinator and creates a retained blocking case. All
normalized row outcomes are paged and visible, including exclusions and case references. A missing
physical source line is labelled unavailable rather than inferred from normalized order.

For the coordinated implementation and validation record, see
[Browser workstation UX implementation](../../../docs/engineering/plans/browser-workstation-ux-roadmap-2026-11.md).

## Security Master review inbox

`/accounting/security-master` keeps security search at the top and splits the rest into three views,
named by the `view` query parameter:

- **Needs attention** (`attention`, the default) is `security-master-attention-view.tsx`: four counts that
  move to their queue, then the review inbox, exception queue, identifier conflicts and held amendments.
  Each count is what its queue last read; a failed read shows "Not available", never zero. It chooses no
  security.
- **Securities** (`securities`) holds the explorer, the selected record directly below it, and the command
  deck. The record opens with `security-record-header.tsx`: name, identifiers, status, version, and the
  trust verdict, score and reason from the trust snapshot's `trustPosture`. The server owns that
  assessment; while it is loading or unreadable the header says so and shows no score.
- **Bonds & curves** (`tools`) holds rate-unit repair, factor drift, bond research, ladders, curves and
  provider discovery.

Without `view`, `resolveSecurityMasterView` opens Bonds & curves for `#bond-ladders`,
`#saved-bond-studies`, `#security-rate-repairs` and `rateRepair=queue`, and otherwise Securities for links
that carry `securityId`, `tab` or `bondAction`. A view mounts when first opened and then stays, so typed
input survives a switch.

`components/meridian/security-master-review-inbox.tsx` lists
pending Security Master workbench revisions from `listPendingSecurityMasterRevisions`. An operator
can discard a revision through `discardSecurityMasterRevision`. Both functions are in
`lib/api/security-master-workbench.api.ts` and use endpoint helpers in `workstation-endpoints.ts`.
The passport editor's banner view model names the first stager when the server refuses with
`field-already-staged`.

Beside the inbox, two more panels read the shared review-queue routes through
`lib/api/security-master-review-queues.api.ts`. Their types mirror the C# contracts in
`Meridian.Contracts/Workstation/SecurityMasterReviewQueueDtos.cs`.

- `security-master-held-amendments.tsx` lists held amendments by status. It opens the security and
  discards Held rows.
- `security-master-exception-queue.tsx` shows the server's SLA verdict and breach count, and offers
  sync and assign.
- `describeReviewQueueFailure` turns a refusal into the same sentence the desktop shows.

The passport editor (`security-passport-editor.tsx`, mounted through
`security-passport-editor-launcher.tsx`) gets its conflicts from the trust snapshot's open
`conflictAssessments`. `defaultLoadPassport` makes one snapshot read, then calls
`listPendingSecurityMasterRevisions` with the security's id. `attachPendingDrafts` links each review D3
"Use B" draft to its conflict by `conflictId`. Such a conflict shows "Awaiting draft …", Accept and
Override are disabled, and **Continue draft** makes that draft the working revision.
`classifyConflictResolution` adopts a `pendingRevisionId` returned by a resolution in the same way.

The workbench and review-queue route helpers live in
`src/lib/workstation-endpoints.security-master-review.ts` and are re-exported from
`workstation-endpoints.ts`, which keeps that file under the 2,000-line ratchet.

## Operator identity

The workstation session's `displayName` is a desk label ("Meridian Operator", "<strategy> Desk"), not
the person. `hooks/use-signed-in-username.ts` reads the signed-in username once per page load from
`/api/auth/me` (`lib/api/auth.api.ts`); a failed read is retried rather than cached as nobody.

- **Who acts:** the hook's value keys the Accounting and Data screens' recovery drafts, fills request
  hints such as `requestedBy`, and names the operator in Settings, the masthead, the workspace header
  and the trust strip.
- **Recorded actor:** the server still takes the actor from the session; a name sent in a body is a
  hint only.
- **Unverified actors:** Settings' advanced provider route has an "Unverified actors" panel
  (`screens/settings-provider-integration-actor-flags.tsx`). It lists and scans append-only flags on
  provider-integration records stored under a desk label. A flag with no recorded time shows the shared
  `VALUE_STATE_LABELS.unavailable` label, per the placeholder-vocabulary ratchet.

Financing figures that the host reports as `null` (unmeasured run financing) render as
"Unavailable" in the accounting cash-flow evidence rows, never as $0.

## Security Master change history (PR #3757)

- `SecurityMasterTrustSnapshot.changeHistory` and the history item's `validFromUtc`, `validToUtc` and
  `supersededByStreamVersion` fields mirror the server read model.
- `buildSecurityChangeHistoryViewState` (presenters) maps the history newest recording first; valid to
  reads an end date, "open", or "superseded by vN". A missing valid time, actor or field list shows the
  shared `VALUE_STATE_LABELS.unavailable` label.
- `SecurityChangeHistoryPanel` renders it read-only in the Security Master schedules tab, with loading,
  error and empty states. Tests: `screens/security-master-change-history.test.tsx`.

### Investigate statement financing

Open **Accounting → Margin Control → Financing costs by account**. Apply inclusive UTC event dates
or leave them open. This read spans authorized accounts regardless of the shell's narrower selection.
**Inspect events** shows the three full-window totals and the newest 50 events per account and
currency. Inspect a statement source for retained ID, effective time, retention time and relative
path. The connector may supply defaults. Verify the original before relying on a zero or timestamp.
Search and group selection affect only loaded lines. Escape returns to the row. Narrow the period
to see older activity. Even one day may be truncated. Incomplete provider paging is a separate warning.

**Inspect fees** starts at the check's symbol and latest charged fee day. The fee check uses a
magnitude while events retain cash signs. Accrued and unknown-basis amounts stay outside charged
net. Events without a currency remain individually inspectable. The browser withholds their sums.
No ledger match, rate, certification or payment is produced.

The dashboard requests `includeEvents=true` on the existing financing costs read. An older host
may return only totals. A denied request clears the panel. Other refresh errors leave the previous
window labelled and allow retry. See the [workflow review](../../../docs/product/reviews/financing-events-2026-12-13.md).

### Report lifecycle and provider recovery

In Reporting → Run status, search the loaded history by report, family, run ID or period.
The status counts follow that search and the displayed live or retained status, including
period confirmation warnings. The keyboard queue uses the same results. Opening a run
loads its retained revision. The lifecycle navigator moves focus among review, decisions,
certification, artifacts, distribution, audit and restatements without submitting a command.
The server controls availability, version checks and release authorization.

In Data → Providers, Needs review includes in-use providers with a warning, a blocking
status or stale evidence. The recovery queue shares its selection with the full health
table. Changing the filter keeps the selection and labels it if outside the results.
Inspect and verify opens Diagnostics. Check the verification target before running the
explicit test. Activation, failover, routing and accounting tools have independent targets.
Refresh after a repair to confirm the latest provider evidence.

### Comparing strategy runs

In Strategy → Promotions, compare two to four retained runs. In the shared window,
choose any drawn run as the baseline and switch between levels and differences.
The two plots share a cursor. Use arrow keys to preview and Enter to select, or
use the date slider to inspect a date omitted by plot sampling.

Equity gaps are differences in index points after rebasing each run to 100.
Drawdown gaps are percentage points relative to the baseline’s drawdown.
A positive drawdown gap means the run fell less from its own peak. These measures
include cash movements. They do not adjust currencies, prove comparable inputs,
or change promotion eligibility. Check the compatibility warnings and sources.
The widest gap shortcut compares all dates observed by both runs and chooses the
first largest absolute separation. Carried observations are labeled separately.

Run `npm run verify:strategy-comparison -- /tmp/strategy-comparison` against Vite
with PORT set to the server port. It supplies four synthetic runs, tests keyboard
and baseline changes, checks overflow and accessibility, and captures both themes.

### Personal workstation

Open **Favorites** under Today, or use **Workstation utilities → Personalize workstation**
when the desktop rail is compact. Star the current destination or browse All destinations.
Favorite pages follow the current financial scope through the same links as the workspace rail.
They store the catalog destination without record identifiers, search text or financial filters.

Open a record inspector or a supported instrument, position, account or fund detail to
add its shortcut to Recently visited records. The list keeps the last 20 distinct record
links. Star a record to keep it separate from the recent list. Clear recent leaves starred
records alone. Record shortcuts live in memory for this visit and disappear on reload or
operator change. Opening a shortcut uses the ordinary workspace and its access checks.

Under **Arrange workspace**, select a starting workspace, change the order of all seven
workspaces, reorder pages or Accounting groups, and choose compact navigation. Shared
desktop inspectors can sit beside the work list at standard or wide size, or below it.
Narrow windows retain their existing list and detail controls. Reset arrangement restores
the original order and sizing without clearing favorites or the starting workspace.

The starting workspace applies on a fresh launch at the bare root. Today, direct links,
scoped URLs, bookmarks and browser history still open their requested destinations.
Page favorites, arrangement and startup settings are browser preferences for the signed-in
operator, company, role, environment and workspace. Changes remain temporary when storage
is unavailable. Use **Views → Saved layouts** to name an arrangement with the existing
scope, density and companion panes. Restoring a layout applies the arrangement for this visit.
Earlier layouts leave the current arrangement intact.

Run `npm run verify:personalization -- /tmp/personalization` against a local Vite server
with PORT set to the Vite port. The script uses synthetic data and a fresh Chromium context.

### Investigate a projected cash shortfall

On Portfolio Cash Ladder, apply a scenario and minimum balance. Daily liquidity identifies the
applied projection even while the next threshold is being edited. Projected shortfalls lists
every interval below that threshold, in base currency. Opening comes before the first day's
settlements. Each later observation nets all flows due that day, so the projection cannot
establish intraday order. Equality ends a shortfall. Recovery can occur on the opening date
and a later shortfall can follow. The earliest equal low wins. Peak gaps describe separate
points in the same forecast and must never be summed as a funding instruction.

Choose a start, low or recovery settlement date to inspect all that day's flows, including
offsets. Inspect a retained projection where available. Return to daily liquidity moves focus
back to the date. An opening observation has no settlement link. Changing the account,
scenario or applied threshold clears the selection. No selection persists or initiates funding.

The existing portfolio GET returns optional `liquidityEpisodes` in chronological order.
Cash and gap values are decimal strings. An empty list means no breach, absent detail means
unavailable (including older hosts), and absent recovery means below threshold at horizon end.
Retained account snapshots keep their original shape. Existing projection blockers still apply.

### Receipt dependencies

In account oversight, `accounting-screen.native-funding.tsx` embeds the v4
[receipt delay comparison](../../../docs/operators/account-oversight.md#compare-receipt-delays).
The authenticated read takes only the scoped snapshot identity. The server owns timing, allocation,
rounding, ranking and all currency arithmetic. The component resets with the selected forecast.
