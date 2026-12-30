---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-WPF
path: src/Meridian.Wpf
status: active
owner_lane: Workstation Shell and UX

last_reviewed: 2026-12-26
---

# src/Meridian.Wpf

`SecurityMasterConflictSectionViewModel` owns the selected security's conflict
preview. `AccountingChartAccountViewModel` owns the chart draft and save command.
The parent view models keep the public bindings. See the [scope and recovery
guide](../../docs/architecture/modularity-presentation.md).

## Workspace status and shortcuts

The seven workspace shells show their own context, warnings and evidence. The shared
status banner with a fixed timestamp has been removed. In the **More** menu, Trading
keeps **Choose Context** and Data keeps **Open Quality**. The Portfolio decision
queue and the other command bars retain their existing destinations.

Provider diagnostics show available credential and provider checks. Endpoint,
sample quote and sample backfill checks stay hidden until a service supplies results.

## Review financial evidence and recover interrupted work

These desktop workflows support `W8-WPF-PARITY-001`. The shared contracts cover
provider selection and quota (`W1-DATA-PROVCFG-001`), observation agreement
(`W1-DATA-OBS-001`) and order controls (`W13-OMS-001`).

- **Backfill** lists providers and intervals from the current host. If a saved
  provider is missing, choose one explicitly. **Add configured symbols** merges
  unqualified stock symbols from the local list with your draft. For a repeated
  symbol or a specific currency, venue or contract, type the provider’s exact
  symbols to avoid losing that distinction. **Prepare latest** uses entered symbols first
  and reads local configuration only for an empty list. Each leaves the request
  for review. Quick fill uses a daily window ending on the current UTC date and
  requests missing coverage through the same backfill endpoint.
- **Backfill → Preview request** shows the host estimate, file dates and quota for
  the selected provider, interval, symbols and range. File dates cannot prove that
  every session is present. Host checks can pass without an exchange calendar.
  Review the receipt and session gaps before relying on the data.
  The host controls provider fallback. **View schedules**
  opens the schedule reader. **Recent executions** shows earlier attempts.
- **Backfill** keeps host status separate from the submitted request. Resume asks the
  same host to fill gaps for unconfirmed symbols with the saved interval, provider
  and dates. Start a new request to refresh retained bars. A cancelled wait can leave
  durable host writes. **Stop waiting** requires confirmation from the button or the
  command palette. Inspect coverage before retrying. Recovery lists only local
  requests saved for this operator and company. Saved form fields use the same
  scope. For older unscoped files, verify
  coverage and prepare a new request. The original files remain on disk.
- **Advanced Analytics** and **Data Quality** compare retained trades or quotes by
  symbol and UTC date. Agreement depends on sampling and tolerance. Acknowledge
  only the visible anomalies and check the remaining rows after partial completion.
  Acknowledgement leaves the underlying observations unchanged.
  Review the exact provider, UTC interval and dashboard revision before repairing
  gaps. The first changed row or unconfirmed receipt stops the remaining requests.
  A completed backfill leaves the reported gap visible for verification. Only a
  subsequent dashboard snapshot can remove it.
  Stopping the batch or signing out cannot undo a request already received by
  the host. Check coverage before trying again.
- **Aggregate Portfolio** distinguishes contract-adjusted exposure at cost from
  market valuation. On older hosts, or when monetary evidence is incomplete, use the
  scoped position quantities. An unavailable amount cannot be treated as zero.
  Signing out stops position polling and clears portfolio rows and provider
  comparisons while the sign-in dialog is open.
- **Trading** presents the Stop breaker state separately from the cancellation sweep.
  Stop displays aggregate evidence. Cancel All can show authorized order and incident
  references. After an unconfirmed response, verify working orders and fills with the
  broker and review the incident before deciding whether to try again.

The Fund Accounts inspector includes the [decision study editor](../../docs/reference/decision-studies.md#connected-workstations). Its account-specific templates use decimal fractions and the shared host for valuation and confirmation.

Archive Health composes the shared `AuditChainService` for its configured storage root and
preserves requested cancellation through the audit action. The verifier streams a finite retained
chain generation while checking every source hash and predecessor. File-backed service tests cover
a valid chain and exact second-source tampering; native interaction still requires Windows.
See the [runtime audit review](../../docs/engineering/runtime-audit-performance-review-2026-12-10.md).

The existing Security Passport editor includes **Bond position valuation and accounting
explanation**. It loads retained positions, requires one exact book/account/state selection and an
explicit valuation settlement date, and consumes the same authorized market-valuation endpoint as
Asset Detail in the browser. The desktop displays clean value, settlement accrued interest, dirty
value, principal carrying, recorded accrued-interest carrying amount, comparable carrying and the market-over-book
difference as server-returned decimal values. It does not calculate a principal-only dirty-value
P/L or combine native currencies. Missing values remain unavailable. Retention pins the selected
price receipt and calculation identity; reopening shows the original evidence and accounting
contributions after later source corrections. Position/settlement changes cancel and invalidate
pending reads. Financial-account ownership uses the shared `BondIncomeAcquisitionOwnership`
resolver over the retained Account owner node and account dimension; missing or conflicting
ownership disables calculation and history. `PrimaryAccountId` remains a carrying GL mapping.
`BondPositionValuationViewModelTests`, `WorkstationAssetValuationApiClientTests` and
`BondPositionValuationViewTests` cover presentation, transport and native bindings. Native execution
requires Windows; the non-Windows WPF test target is an empty stub and is not runtime evidence.

Posted Ledger offers a complete-period journal CSV download over the shared journal-export route.
The returned bytes are saved without local accounting conversion, and superseded book/period reads
cannot open a save dialog. Strategy run replay evidence shows retained data-quality warnings,
affected-fill counts and source assessments; missing assessment coverage stays explicitly unknown.
Strategy reconciliation queues and detail preserve typed quantity and cost-basis units, tolerances,
as-of values and unavailable reasons. Run and fund monetary totals require comparable currency
evidence; quantities and mixed currencies remain unavailable as monetary totals. Focused view-model/service tests cover
these projections and stale downloads; native rendering and save dialogs require Windows.

`IntercompanyAgreementWorkQueueControl` exposes the shared lifecycle queue in Fund Operations:
explicitly track findings, assign owners, retain notes/evidence and update follow-up state against
case/source versions. It shares `IntercompanyAgreementWorkQueueWorkspace` with the host API and
shows guarantee caps separately from unavailable measured exposure. See
[lifecycle casework](../../docs/operators/intercompany-entity-controls.md#tracking-agreement-lifecycle-work).

Provider Accounting exposes host quota settings for Twelve Data and Alpha Vantage, adapter-managed
FRED limits, and seven UTC days of retained throttling and rotation totals. Saved and running quotas
appear together. A pending restart remains visible after a successful save.

Protected production and packaged/customer configuration persistence uses the shared provider-secret
scanner before writing either the primary file or last-known-good copy. Startup also refuses a
secret-bearing or unparseable retained generation before creating backups, recovery receipts or
replacement files. Reviewed migration and purge of both generations precedes retry; unflagged
development keeps its existing invalid-configuration recovery behavior. Owned provider credentials
remain in the protected vault. Windows persistence, refusal and purge/retry fixtures live in
`DesktopConfigurationRecoveryServiceTests`.

Desktop OAuth refresh initializes retained credential metadata at startup. It holds a per-provider
file lease through the exchange and publishes the access token, refresh token, and expiry in one
atomic DPAPI-encrypted vault generation. Legacy token pairs and sidecar metadata remain readable.
A response can change credentials only if the vault still contains the pair and endpoint settings
used for that request. Cancellation applies through response parsing. A validated rotation can finish
its local commit during shutdown because the provider may already have revoked the former token.
If the connection is interrupted before a rotating provider's reply arrives, the operator may need to
reauthorize.

The desktop permits refresh at the exact HTTPS TradeStation token endpoint for the public-client
PKCE grant. Requests have a 10-second deadline, a 64 KiB response limit, and redirects disabled.
Other destinations are refused before sending the credential. The Windows `CredentialServiceTests`
use synthetic exchanges. Live TradeStation compatibility remains unverified.
[TradeStation refresh token documentation](https://api.tradestation.com/docs/fundamentals/authentication/refresh-tokens/).

The existing agreement and entity controls expose native structured terms, date previews,
external-review attestations, advisory obligations and reviewed legacy coverage successors.
They consume shared APIs and preserve drafts on failed commands. WPF runtime verification requires
Windows; cross-compilation alone does not establish that proof.

`KeyboardShortcutService` reapplies the operator's saved shortcut overrides at startup
(`App.xaml.cs` attaches the shared desktop shell preference store) and saves only differences from
the defaults after `UpdateShortcut`, `SetShortcutEnabled`, `TryResetShortcut` or `ResetToDefaults`.
Loading skips an override for an unknown action, an unparseable key or modifier, a collision with
another shortcut, or a binding that would leave Start/Stop Collector, Toggle Connection or Delete
Selected without Ctrl or Alt. Collisions are judged against the whole saved set, so a saved swap of
two chords applies both halves; when two saved rebindings claim one chord the earlier entry keeps it.
`KeyboardShortcutsPage` (backed by `KeyboardShortcutsViewModel`) is the in-app rebinding editor:
each row captures a new key chord (bare modifier presses are ignored and global shortcuts are
suspended while capturing), toggles the shortcut on or off, and resets it to its default. A chord
that fails `IsBindingAllowed` or collides per `HasConflict` is refused with an inline reason before
`UpdateShortcut` runs; a per-row reset is refused while another shortcut has been rebound onto that
default chord. `KeyboardShortcutServicePersistenceTests`, `KeyboardShortcutServiceRebindingTests` and
`KeyboardShortcutsViewModelTests` cover this on isolated instances and require Windows.

The shell theme and density follow the operator's host preferences, the same set the browser
workstation uses: `App.xaml.cs` starts `DesktopOperatorPreferenceSync` after the theme service is
initialized (not in fixture mode) over `WpfDesktopPreferenceSurface`, which marshals host-applied
theme changes onto the UI thread. It reports theme and density changes and shortcut override
changes on separate events, so each save replaces only what changed. Shortcut overrides follow the
operator too: host overrides are applied through `KeyboardShortcutService.ApplyOverrides` (entries
it cannot apply are skipped) and written to the local desktop preferences, which stay the cache when
the host cannot be reached. The Settings page Notifications card (`SettingsViewModel.Notifications.cs`)
edits the live `NotificationService` settings: the pop-up switch, the five types and quiet hours
(`HH:mm` in the display zone, applied once both times read). Each change applies at once and is
saved with the operator's preferences, not the configuration file, so the configuration's
`NotificationsEnabled` is no longer read into the page. **Send Test Notification** says when pop-ups
are off or quiet hours hold them. Desktop timestamps that used to be
labelled UTC now go through `FormatHelpers.FormatDisplayTimestamp` (or `DisplayTimestampConverter` in
XAML) and follow the operator's display time zone: "UTC" when unset, otherwise the local time with a
`UTC±hh:mm` label. Open screens pick up a changed zone on their next refresh. Unlabelled local
clocks (such as console line prefixes) are unchanged. `WpfDesktopPreferenceSurfaceTests` require
Windows.

Settings workspace and Preferences include a shared activation-status banner reading the host's
`GET /api/config/changes` contract. It refreshes on entry, every 15 seconds, on demand and after
successful desktop configuration saves. Page unload cancels reads; stale responses cannot restore
prior status. Pending reconnect impacts require host restart while in-process recycling is
unavailable. Desktop file saves are explicitly unverified by a host-only receipt and remain marked
for verification/restart through this desktop session. The banner never restarts the host or enables
execution. `ConfigurationChangeStatusViewModelTests` covers shared impact projection, local-save
honesty, failures, cancellation and superseded responses. Native rendering still requires Windows.

Data Sources and Backfill Provider Settings save through the host and show activation evidence
for each running surface. The activation panel lists pending paths before a supervised restart
and refreshes when a new host session reports readiness. Symbol Mapping edits and CSV exchange use
the host's canonical registry. Failed saves keep the source or mapping draft available for retry.
Manage provider credentials under Settings. Alpaca feed changes apply across the host after restart.

Ordinary desktop configuration saves strictly
re-read the current file under the shared write lease and run the shared whole-document guard
before atomic persistence. Empty, malformed or null documents cannot be replaced by load defaults;
provider tiers, profiles/audits, tenancy, credentials and live-gateway changes retain the same guard
as browser saves. Automatic configuration recovery runs at desktop initialization, not ordinary
settings reads. First-run defaults use the supported offline `Synthetic` provider and leave the
storage profile unset, so the initial document passes host validation and remains editable through
the shared save guard. Unchanged legacy credentials may round-trip; new plaintext credential writes
are refused. `UiConfigurationSaveGuardTests` covers the portable JSON validation boundary.

The retained run ledger page offers an inclusive UTC date filter through the shared strategy-run read service. Clearing the picker restores the complete retained run. Delayed reads from an earlier run or date cannot overwrite the current selection. Journal, trial balance and posting counts use one economic-time cut.

Intercompany accounting profiles link to the canonical legal registry through exact approved
GUID/version/payload-hash pins. Legal terms and independent legal approval remain in that registry;
profiles own operational templates, party-book/account mappings and bounded validity only. Native
legal line dimensions and accounting-profile dimensions remain separate through storage, review,
source evidence and both workstations. See [the implementation plan](../../docs/engineering/plans/intercompany-entity-controls.md).

Accounting Configure includes **Entities & consolidation**, backed by the shared entity timeline
and governed consolidation HTTP projections. It keeps gross, proposed eliminations, posted
eliminations, actual consolidated and preview amounts separate, with matching breaks, translation
reserve, rate fingerprints and source-journal identities. Creating a draft never approves or posts
it. The review handoff opens the retained server draft in Manual Journals, whose operator surface
now prefers `IWorkstationManualJournalApiClient`; background services retain their existing seams.
The older summed Fund Ledger surface is labeled **Gross Fund View**. Native visual and interaction
verification requires Windows; pure view-model and transport checks do not prove native rendering.

`EntityConsolidationViewModel` and its Accounting control consume shared workstation APIs for
entity timeline, ownership, agreements, books and consolidation preview/drafts. The desktop does
not recompute financial balances; legacy summed views remain gross. Current Windows build/runtime
proof must be recorded separately from Linux source inspection or cross-target compilation.
See [versioned consolidation scope](../../docs/domain/intercompany-consolidation.md).

`SecurityMasterPresentation` and `AccountingWorkbenchPresentation` own stateless display and
readiness projections formerly embedded in their large workspace view models. View models retain
selection, asynchronous commands and mutable workflow state; the presentation helpers retain the
same financial labels, evidence links and authorization-independent formatting. Existing view-model
tests exercise these projections through the operator-facing properties and commands.

The Evidence Workbench reads the shared single-principal declaration and retained preparer-assertion
history through `EvidenceWorkbenchApiClient.GetAttestationsAsync`. Its scope panel preserves
"Attested by preparer — not independently reviewed", source provenance, actor, exact subject revision
and hashes, and reasoned revocations after declaration withdrawal. Current support is explicitly
unassessed; these rows never grant approval, posting, close or release authority. Permission failures
clear prior rows and remain unavailable rather than reading as zero assertions. Native interaction and
`EvidenceWorkbenchViewModelTests` require Windows. The desktop also offers the browser's explicit
declaration enable/withdraw, exact-source inspection, preparer acknowledgment and corrective
self-revocation commands through the same endpoints. Reasons and the canonical responsibility
confirmation bind an inspected document; changing document or scope clears confirmation. Uncertain
responses retain the same command identity for retry, while a definite refusal requires fresh
authority and source inspection. These controls stay default-off and never alter economic approvals.
Focused command coverage lives in `EvidenceWorkbenchAttestationActionTests.cs`.
The workbench and amount-proof drawer also display the shared packet-specific preparer-evidence
projection: receipt/task counts, exact original disclosures, source provenance and dated applicability
remain separate from amount readiness and Verified Coverage. Unsupported projection versions remain
unavailable. A selected history row can read its original retained JSON proof after withdrawal or
revocation; current correction state remains visibly separate from those frozen operands.

The Security passport cash-flow scenario panel offers a separate `ATTEST-DRAFT-CHECK` over an
explicitly retained or loaded Security run. It reads the server's exact run revision, hash,
original preparer and listed checks; preview calculations and edited scenario parameters are never
attestation operands. Recording requires the dedicated draft capability, a current v2 declaration,
a reason and the canonical non-posting confirmation. Own corrective revocation uses the separate
Security modification capability and remains available when recording is disabled or source support
is unavailable. Original receipts and revocations stay visible. Declaration administration opens the
existing Evidence Workbench. `PreparerDraftCheckViewModelTests` covers retained-target isolation,
v2 reaffirmation, action-specific permissions and exact uncertain retries.

Security Master's Corporate Actions tab also exposes the bounded C2 workspace for regular mandatory
USD cash dividends. An operator selects an existing processing case, explicitly inspects the exact
server projection, manages its separate book declaration with the returned account-role binding,
records a preparer attestation, then separately confirms governed posting. The server owns the
related-event and calendar-month limits, eligibility, selected book, permissions, period/evidence
checks and journal calculation. Native controls send the exact returned case version, projection,
declaration revision and evidence hash; they never calculate amounts or substitute ordinary approval.
Default-off policy and missing capabilities disable new actions. Stale refusals require refresh;
uncertain outcomes retain the original command for exact retry. `CashDividendAttestationViewModelTests`
covers these contracts and delayed-response isolation. The amount-proof drawer renders the shared
accounting preparer classification separately from task history, preserves its canonical disclosure,
and shows unknown or foreign support as unavailable without granting ordinary approval or coverage.
Native compilation can be checked with Windows targeting on another OS; executing the WPF controls
and Windows test assembly still requires the Windows Desktop runtime.

Fund Operations includes an Agreements tab over the shared `IntercompanyAgreementWorkspace` and
API client. It supports entity/date filters, draft terms, evidence, independent review, revision
comparison and advisory source-line drill-through. Server capabilities control mutations and stale
responses preserve local edits. The desktop surface does not maintain its own agreement store or
posting authority. Native WPF interaction validation requires Windows; Linux checks do not establish
native acceptance. See [intercompany agreements](../../docs/domain/intercompany-agreements.md).

Fund Operations adds a Management fee tab (`Views/IntercompanyManagementFeeControl.xaml`) over the shared
`IntercompanyManagementFeeWorkspace`; the agreement editor declares the fixed-fee basis. See
[governed fixed management fees](../../docs/domain/intercompany-agreements.md#governed-fixed-management-fees).

Fund Operations adds a Rate fixings tab (`Views/IntercompanyRateFixingsControl.xaml`) over the shared
`IntercompanyRateFixingWorkspace`; the agreement editor declares the fixing lag and the Interest
accrual tab shows each slice's fixing. See [floating rates and reviewed fixings](../../docs/domain/intercompany-agreements.md#floating-rates-and-reviewed-fixings).

The Interest accrual tab shows a Compounded interest column for compounding loans. See
[periodic compounding](../../docs/domain/intercompany-agreements.md#periodic-compounding).

A Counterpart proposals tab (`Views/IntercompanyCounterpartProposalsControl.xaml`) binds the shared
`IntercompanyCounterpartQueueWorkspace`: delivery records and aged booking breaks for a source
book, retained source lines and provenance, delivery retry, explicit FX repricing with a
before-and-after preview, and linking an existing counterpart journal. The source book and the
existing counterpart book are chosen from lists rather than typed. Since 2026-11-18 the counterpart
journal is also chosen from a list, as in the browser: the shared
`/api/ledger/intercompany/proposals/{id}/counterpart-candidates` read returns only posted journals that
the server's link check would accept, and linking re-checks the choice. "Open journal" on a delivery
record opens the Fund Ledger Journal tab for that book's fund profile with the entry selected. The
desktop holds no proposal state and never posts; the same Windows-only validation boundary applies.

Fund Operations adds a Balance confirmation tab
(`Views/IntercompanyBalanceConfirmationControl.xaml`) over the shared
`IntercompanyBalanceConfirmationWorkspace`. See [reciprocal balance confirmation](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#reciprocal-balance-confirmation).

An Interest accrual tab (`Views/IntercompanyInterestAccrualControl.xaml`) binds the shared
`IntercompanyInterestAccrualWorkspace`: preview the server-computed fixed-rate interest for a
loan-interest profile, its loan principal profile and a window, review the slices, proposed lines
and evidence, then create the source-book draft for ordinary journal review. The book and both
profiles are chosen from lists. The desktop enters no rate, principal or amount and never posts;
the same Windows-only validation boundary applies. The entity timeline on the consolidation page
names a lifecycle state's successor entity, as the browser timeline does.

An Accrual schedules tab (`Views/IntercompanyAccrualSchedulesControl.xaml`) binds the shared
`IntercompanyAccrualScheduleWorkspace`: list a book's opt-in accrual schedules with their history,
propose one for a LoanInterest profile and its same-agreement Loan principal profile, approve,
reject or disable the exact version shown, preview due periods and run an active schedule now. A
schedule only drafts for ordinary journal review; the desktop never posts, the proposer cannot
approve, and the same Windows-only validation boundary applies.

Security Master's Schedule Book evidence includes the shared typed declared call/put outcome,
evaluation date, retained security version, window count, coded blockers and notice diagnostics.
It also displays the host's effective governance profile, source, restart latch, enforced edit and
review requirements and ignored contradictory configuration from the trust snapshot. Missing host
governance evidence is shown as unavailable. `SecurityMasterViewModelTests` covers this composition;
Windows execution is required to verify the native view.
An independent typed cash-flow calculation blocker appears alongside schedule-date evidence, so a
resolved call/put schedule cannot hide unsupported signed interest.

Direct Lending refresh resumes on the caller's context after its two reads, so the loan collection and status notifications are updated on the UI thread. Fund Operations awaits the whole dispatcher-run load (`InvokeAsync(...).Task.Unwrap()`), so the method no longer returns, or loses an exception, while that load is still running.

Data Quality "Acknowledge All" removes only alerts the server acknowledged and reports partial failures; its action continuations stay on the UI thread. Data Browser CSV export writes the whole filtered result with RFC 4180 quoting and invariant-culture numbers.

The credential vault moves an unreadable vault file aside (`credentials.enc.unreadable-*.bak`) before the next save and writes through a flushed temp file plus atomic rename. The environment designer rejects drafts missing `definition`/`name` and reports save failures instead of crashing.

Fund Ledger defaults and resets to all reconciliation cases, includes explicitly fund-scoped statement cases without strategy runs, and shows retained source observation and occurrence age separately from case status. Exact lineage evidence is available in the source-observation disclosure. Missing strategy comparison detail preserves the selected case and reports unknown counts.

The Security Master passport editor offers the browser's bond analytics and convention-migration
review for Bond/CD passports (`ViewModels/SecurityMaster/`): server-calculated, explicitly dated
analytics shown as exact decimals, and a hash-bound migration preview that stages an ordinary
governed draft. The desktop never prices locally and resubmits digests, not displayed amounts.

The analytics model selector defaults to `bond-analytics-v2` for fixed/zero-coupon bonds and retains
legacy v1; explicitly select v3 for a typed floating bond with a named index. V3 shows projected-flow
yield (not discount margin), yield DV01 and coupon-spread `SpreadDv01` separately, and a reset-evidence
table with observed/forecast fixings, source, rates and spread units. Missing fixing/forward-curve
refusals clear calculated values; no request falls back to another model. Model changes also discard
pending or prior results. `BondAnalyticsViewModelTests`, `BondAnalyticsFloatingViewTests`, and
`WorkstationBondAnalyticsApiClientTests` cover the selection, transport, display and refusal paths.
Windows execution is required to verify the native WPF view.

Credential management offers the browser's ownership administration (`ViewModels/Settings/
ProviderOwnershipAdministrationViewModel` over `WorkstationProviderOwnershipApiClient`): create an
owned connection, preview the non-secret vault status, migrate only with the previewed credential
generation, roll back the exact retained receipt, and bind the host runtime credential. Tenant and
actor are server-resolved; the section is hidden when the host registers no workstation API client.

Admin maintenance carries the bond calculation cutover console (`ViewModels/Settings/
BondCutoverConsoleViewModel` over `WorkstationBondCutoverApiClient`): load the complete active-bond
inventory on demand, give every undeclared bond a reviewed block bound to its retained version and
content hash, confirm the review, and submit the inventory hash (echoing the current receipt hash
when amending). The reviewer is the server-resolved actor.

The passport editor (every security) and the Direct Lending Evidence tab (selected facility) carry
the browser's cash-flow scenario workbench (`ViewModels/CashFlows/ContractualCashFlowScenarioViewModel`
over `WorkstationContractualCashFlowApiClient`): hypothetical valuation date, knowledge cutoff,
horizon, rate shock, eligibility-driven exercise selections and one prepayment assumption; the event
ladder, blockers and evidence hashes as exact server decimals; retained runs under a client-generated
identity that any edit renews; and replay verification of a loaded run by output hash.

The Security Master conflict lane routes each open conflict by
`SecurityMasterConflictFieldCategories` (Contracts): whole field-path segments are matched against
declared identifier, trading-parameter, lifecycle, corporate-action, classification, currency and
display names, so a profile field such as `transferRestrictions` is no longer misread as a RIC
identifier conflict.

The Security Master page's "Bond Ladders" tab (`ViewModels/SecurityMaster/BondReferenceLadderViewModel`)
pages issuer and maturity ladders through the bounded keyset routes behind an explicit "Load more";
the opaque cursor stays bound to its query and a changed query discards accumulated rows.

Strategy composition registers the canonical Security Master resolver and position adjuster, then
exposes narrow query ports and legacy aliases through `AddSecurityMasterContractAdapters()`.
The adjustment-service factory selects its canonical query and resolver constructor explicitly,
so registering the retained legacy aliases cannot make desktop dependency injection ambiguous.

The fund-account projection adapter counts active reconciliation results through the same batched
service query as the browser, while retaining historical run totals. Its bank snapshot adapter uses
retained statement revision and source sequence; conflicting evidence stays unavailable. These plain
.NET adapter contracts are also compiled into the cross-platform shared regression suite.

In Fund Operations → Banking, **Review bank balance** reads evidence for the selected bank
account through the same account-scoped API as the browser. The review leaves the shared bank
summary and reconciliation runs intact. [Plaid operations](../../docs/operators/plaid-provider-operations.md)

Offline retention recognizes market JSONL/parquet files only from explicit event-type names and supported storage layouts. Unknown files and the workstation Evidence Vault remain retained and appear as skipped in the dry run, even when aged evidence shares the market-data root. Depth files use their own policy cutoff.

The loan summary lists principal amounts by their recorded currency; mixed, unspecified, and
unavailable amounts cannot become a dollar-denominated scalar summary.

Accounting Configure shows recurring occurrences beside retained journal drafts through
`WorkstationRecurringJournalQueueClient`, using the same server contract as the browser.
The operator selects an exact entity scope; rows show schedule/template versions, the retained
draft and approval status, source references, blockers, period lock owner and governed reopen
path. Shared-state failures remain unavailable, and late responses cannot replace a newer scope.
`RecurringJournalQueueViewModelTests` and `WorkstationRecurringJournalQueueClientTests` cover
retained identity, scope checks, lock remediation, unavailable reads and retry recovery.

Accounting Configure also carries the on-demand Audit Chain Integrity card, the desktop twin of
the browser Configuration panel (W9-GOV-008 verification tooling). `AccountingAuditIntegrityApiClient`
calls `GET /api/ledger/audit-integrity` and returns `403`, `409` (a run in progress) and `429` (the
shared rate limit) as distinct refusals rather than failures; `AuditChainIntegrityViewModel` shows
each chain's server verdict without rolling an unchecked chain into a passing one, clears the
previous verdict when a new check starts, and the page cancels a running check when it unloads so
the server releases the chain locks. `AuditChainIntegrityViewModelTests` and
`AccountingAuditIntegrityApiClientTests` cover verdicts, refusals and cancellation.

The desktop workstation is installed as part of the single Meridian product and opened
on demand from the browser workstation. It is not a separate end-user package or Start
Menu product.

## Shared close and lot convergence

The Accounting feature registers the same durable manual-journal mutation recovery store as
the browser host. Draft, posting and correction commands keep their original actor and audit
identities across restart; an unresolved handoff remains blocked in the shared service. The
`.mutations` directory beside the draft snapshot must be retained with accounting backups.
The editor retains new-draft IDs and client timestamps across failed saves, so retrying the same
edit reaches its original intent. Later edits still carry the advanced draft version.

Credential management saves, removal and verification use the shared authenticated service. Secret
editors start blank; this page no longer reads or writes environment secrets or a separate local vault.
Legacy environment values are not automatically erased or migrated. Server verification capabilities
still bound the assurance available from these operations. Credential rows represent explicit owned
connections with account and environment labels. Commands recheck the complete retained provider,
connection, tenant, account and environment before save, removal or verification; changed ownership
clears the selection and secret editors. A foreign provider status cannot supply an editor schema. Status, save, removal and verification carry that
connection ID; incomplete or ambiguous ownership cannot become an editable row. A save the service
records as partial closes the editor and warns that required fields are still missing instead of
reporting a failed save.
Credential commands expose asynchronous completion. Desktop regression tests exercise late status
responses, selected-account saves, blank secret editors and loss of editable rows after refused discovery.
Credential view-model fixtures use independent notification instances so production deduplication
and rate limiting do not inherit another test's notification history.
Conflicting credential commands are disabled during persistence or verification. Refused saves restore
command availability and retain the current editor values for an explicit retry. Saves submit only the
fields the operator filled in, because the vault treats a blank value as a deletion; rotating one secret
keeps the other retained fields.

The Add Provider wizard starts with the shared connection template catalog. An authorized operator can
review reusable settings and the verification checklist, open the credential vault, test, and save a
new connection. **Manage connection templates** saves an owned connection's portable settings and imports
or exports versioned JSON. See [provider connection templates](../Meridian.Ui.Shared/README.md#provider-connection-templates).

The existing connection path requires explicit selection of an owned connection for managed credentials.
It loads that connection's retained schema and uses its `connectionId` for status,
save, verification and confirmed removal. Ownership is rechecked before mutations; missing, changed,
foreign or unavailable selections cannot fall back to provider-wide credentials. An empty owned
connection list gives an onboarding/unavailable state. Connection changes
clear secret editors, verification and save state, cancel old requests and ignore delayed responses.
Only unchanged submitted secrets are cleared after a confirmed save, so newer edits survive and
require another test. Subscriptions and runtime routing have separate activation workflows. Credential-free providers show that no managed
credentials are required. The wizard and credential management use the service's vault field schema,
not local catalog field names, and never read secrets back into editors or write environment variables.

The desktop close publication guard also resolves the optional book-of-record guard lazily, so a shadow
onboarding book cannot hard-close. The Accounting Configure page's **Onboarding parallel run** tab
(`Views/OnboardingShadowControl.xaml`) binds the shared `OnboardingShadowWorkspace` from
`Meridian.Ui.Services`. Only the opening-file picker is in code-behind. Creating workspaces, criteria,
comparison capture and reviews remain browser-only.

Provider badges and selections join canonical IDs, including retained aliases. Credential management
retains a selected connection's field schema when a status read finishes during or after verification,
without replacing the newer verification result with an older status label.
Initial setup and Backfill route credential management to that same owned-connection editor.
They no longer read user-environment secrets, render secret inputs, or save/delete environment keys.
Legacy environment values remain untouched for explicit migration or rollback; configuration-only
setup does not establish provider verification or runtime activation.

Credential status in the settings shell, settings vault, credential management page and add-provider
wizard is loaded asynchronously from the shared authenticated API service. Failed reads stay
unavailable; environment credentials do not establish configured status. View-model refreshes reject
older responses after a newer load starts. Scoped default-runtime adoption remains separate from workstation credential editing.

Fund Ledger carries its explicitly selected book/account/entity/period context to the shared command-center service. Both the queue and private-capital close headline consume the shared decision; clear local lane inputs cannot establish close readiness. The browser and WPF use the same contributor manifest and blocking rules.

Account, aggregate, strategy-run, and trading position presentations use `MarkFreshnessPresentation` over the shared assessment. Observation date, age, and review reason remain visible in rows and inspectors. An absent mark date is unknown evidence, even when the enclosing position snapshot is recent. Close acceptance exercises recovery using the shared decision and authoritative subject scope.

Operations Continuity and Accounting Close require explicit fund, book, account, entity, and period selections for close evaluation. Preparation remains available without close scope. The desktop shared publication guard reads the current authenticated session; missing tenancy, sign-out, or unavailable authoritative evidence blocks publication. Changing the selected subject or workflow invalidates prior readiness and pending results.

Operations Continuity displays the shared close blocker's type, count, severity, owner,
contributor, code and causing record IDs separately from workflow gate blockers. Counts and
ownership come directly from the shared projection; missing owners and record IDs remain explicit. The
repair instruction names the owning lane, and Evaluate close reloads the selected workflow
detail and shared decision after repair. The workflow list, detail and shared decision must
agree on the workflow version, account, period and nullable ledger book. The detail and shared
decision must also agree on report-pack identity/readiness and the retained evidence identities
used for publication, including source, route and full-precision capture time. Publication
checklist approvals must also match each task, actor and timestamp identity sent by the close
command, including maker/checker decisions and acknowledged checklist items. Task/actor
normalization and first-occurrence precedence follow the shared publication guard. Labels and link
ordering do not identify retained evidence; duplicate IDs use the same first-link precedence as
the browser publication command. Unlisted workflows, mismatched scope or evidence, and superseded
selections cannot establish readiness or contribute blocker records. Selection completion,
refusal and cancellation replace the loading status without clearing other panels' errors.
`OperationsContinuityViewModelTests` covers structured fields, stale-version recovery,
wrong-workflow/scope refusal, same-version evidence and approval-identity changes, and delayed-response isolation,
plus a Windows-only rendering test for
the shared blocker template and repair refresh. A Linux stub build does not execute these tests
or certify WPF rendering; the joint live acceptance session still runs SEAM before MARK and
retains the designated operator's actual verdicts.

Accounting Close resolves `IWorkstationAccountingCloseApiClient` to
`WorkstationAccountingCloseApiClient` in the Accounting feature module. Its plan reads and
governed commands use the server HTTP endpoints; the server resolves authenticated authority
and applies the shared close guard before locking or publication. The registered-screen
recovery scenarios in `AccountingCloseHttpRecoveryTests` retain the selected workflow across
evidence refusal and refresh after repair. Close-readiness acceptance remains in progress
pending the required hosted integration checks.

The Accounting feature registers the same retained report-package authority as the browser.
Close publication revalidates scoped report support through the shared guard; a client readiness
flag cannot stand in for the retained package. Windows execution remains a separate acceptance gate.
Desktop-local certification evidence uses the shared `AddEvidenceArtifactStorage` registration,
so `EvidenceVault:StorageQuota` configures the same package, tenant, and disk-headroom limits as
the browser host. Standalone feature-module consumers without host configuration retain defaults.

## Purpose

WPF workstation is the Windows desktop operator workstation. New work on it is paused under
`DEC-UI-LANE-004`: it keeps building and being tested, and gets fixes for breakage, security and
shared-contract changes, but no new surfaces until `W8-WPF-PARITY-001` resumes (see
`docs/engineering/plans/wpf-web-ui-alignment-plan.md`). It projects the seven canonical workspaces
over shared contracts and read models without forking product state.

## Layer responsibility

This module owns the retained desktop shell, WPF pages, route hosting, and desktop workstation view models.
Keep shared contracts and read-model logic in shared UI services when browser and desktop both need
the behavior. The seven operator workspaces now register through feature modules under
`src/Meridian.Wpf/Features/` so new workspace-level navigation and shell ownership lands in the
matching module before it expands through the older flat page folders.
`ProviderDataProjectionViewModel` requires the signed-in tenant and company on every refresh and
uses the shared scoped provider projection. It has no unscoped fallback, so missing desktop session
scope fails before any provider rows are read.

## Key folders and files

- `Features/` - workspace-owned module registration for Trading, Portfolio, Accounting, Reporting,
  Strategy, Data, and Settings.
- `ViewModels/` - desktop operator workflow view models.
- `Views/` - WPF pages and controls.
- `Shell/` and `Services/` - navigation, route, launch, and desktop service seams.

## Important workflows

**Retention Assurance** scans the configured desktop root for a local selection. Offline results
are for planning only. Cleanup requires a signed-in operator with Manage storage permission on a
loopback host using that same root. Desktop age thresholds, the per-batch file ceiling and legacy
holds can narrow the selection. Encoded or ambiguous symbol paths stay in place. The compression
option selects existing gzip partitions. The trading-hours preference is informational.

Review the exact files before confirming. The desktop never removes them directly. The
[host retention workflow](../../docs/architecture/storage-design.md#2a-dependency-aware-market-data-disposal-implemented)
checks its configured policy, holds, dependencies and file contents. If a response is lost or the
host reports incomplete evidence, inspect the host disposition receipts before a new dry run.
A desktop audit copy includes the host receipt ID when returned. Native workflow tests live in
`RetentionAssuranceServiceTests` and `RetentionAssuranceViewModelTests` and require Windows.

Time Series Alignment compares selected providers or discovers providers in the stored archive.
Operators choose symbols, dates, frequency, archived record type, calendar, price basis, gaps and
fields. Preview shows coverage and observed close differences. Run uses that preview's content
hash when one is present and exports CSV, JSON Lines or Parquet locally under
`Documents/Meridian/Alignments`. A changed result requires a fresh preview.


Desktop diagnostic logging uses named placeholders and string tuple properties through the
shared `LoggingServiceBase` formatter. `LogWritten.Message` remains rendered for the Activity Log,
while structured properties and exception objects remain available to subscribers. The focused
cross-platform `LoggingServiceBaseTests` in `Meridian.Ui.Tests` cover that contract; native desktop
compilation and interaction checks still require the Windows validation lane.

Desktop startup asynchronously initializes `ConfigService` before constructing the host.
Synchronous Strategy and Accounting DI factories consume its `ConfiguredDataRoot` snapshot;
they must not reload configuration from disk or block on an async read. Embedded desktop hosts
must also await `ConfigService.InitializeAsync()` before resolving data-backed services.
Ticker refreshes serialize pending timer polls, and stopping the strip cancels pending requests.

The desktop's independent host registers the shared tenant-enforcement setting through
`AddDesktopTenantScopeServices`. An omitted setting selects strict enforcement, and the identity
registry receives that same posture. Direct tenant-scoped reads resolve authority from the live
authenticated desktop session; missing company scope or sign-out cannot borrow background-worker
authority. The local fund-account and entity-setup services have no retained tenant attribution:
strict enforcement refuses their reads and writes with a migration-required message while keeping
the existing JSON files and the server-backed shell available. All account query and mutation
aliases share this gate. A configured company cannot silently become the owner of old snapshots.
The explicit deployment-boundary setting retains isolated single-company migration/demo access;
the existing graph guard still refuses multiple configured companies in that posture.

After authentication and the cheap composition preflight, `DesktopTenantStartup` prepares the
registered ledger, fund-account, and fund-structure databases, including their existing legacy
imports, then awaits retained-data tenant inspection. Only a successful result activates navigation,
creates the strategy workspace, constructs `MainWindow`, and shows the shell. Preparation and
inspection share a five-minute deadline; inspection keeps its own 60-second limit. Refusal,
unavailable inspection, failed preparation, or shutdown cancellation prevents activation. Subsequent
host startup reuses the cached result without repeating inspection. Unrelated workers still start
after shell activation.

**Startup refusals are fatal.** `App.StartHostServicesAsync` deliberately tolerates a hosted service
that fails to start -- a database-backed projection or worker that cannot reach its store leaves the
desktop running with reduced processing rather than not running at all. That tolerance does not
extend to a governance guard. When `Meridian.Ui.Shared.Services.HostStartupEscalation.IsRefusal`
matches the fault -- any `Meridian.Application.Composition.StartupRefusedException`, including one
wrapped in an aggregate -- the shell reports it in a modal dialog carrying the guard's remediation
text and shuts down, because continuing is precisely what the guard forbade. A toast is not used: an
application that is closing does not show one. The guards that reach this path today are ADR-019's
`ProductionRegistrationGuardService` and W9-GOV-008's `InMemoryFundStructureTenancyGuard`; do not
reintroduce a blanket catch around host startup that swallows them.

Both are registered by `App.ConfigureServices`, and the ADR-019 one has to be: this desktop composes
its own graph and never calls `AddMarketDataServices`, the only other caller of
`AddProductionRegistrationGuard`, so leaving it out meant the lane whose tolerant catch this posture
exists to close had no final-graph guard at all. It is a no-op on an ordinary launch — without a
`MeridianDeploymentPostureDeclaration` or one of the posture environment variables, its `StartAsync`
takes neither the production nor the supported-local branch — so it costs nothing until a posture is
actually declared.

`App.ConfigureServices` also calls `AddSecurityMasterTermsCapability` (ADR-025) for the same reason.
Server hosts get it from `StorageFeatureRegistration`, which this desktop never runs, yet
`StrategyFeatureModule` composes an in-process Security Master writer whenever
`MERIDIAN_SECURITY_MASTER_CONNECTION_STRING` is set. At host start the desktop logs one line per
business-day calendar under `<dataRoot>/calendars` (the root `Meridian.Application.UI.ConfigStore`
reports) and the Security Master terms capability line, as a server does. These go through `ILogger`
to the generic host's default providers only (console, debug and EventSource; the Windows event log
takes warnings and above), because the desktop host adds no file logging provider.

**Refusals are decided before the shell exists, and only refusals.**
`App.RunStartupRefusalPreflightAsync` runs every registered
`Meridian.Application.Composition.IStartupRefusalGuard` in `OnStartup` *before* `MainWindow` is
resolved or shown, and a refusal returns without constructing it. Keep that order. A guard that
*fails* rather than refuses counts as a refusal here: `StartupRefusalPreflight` converts it, because
"I cannot tell whether this composition is safe" is not "it is safe", and the ordinary
hosted-service tolerance behind the window would otherwise let the rejected posture serve.
`MainWindow.OnWindowLoaded` navigates to the fund-profile page, starts the shell view model, and
loads workspaces as soon as the window is shown, so showing first would leave the operator an
interactive shell backed by exactly the posture the guard rejects for as long as the guard and the
teardown behind it take. Checking the refusal flag afterwards only suppresses the later visibility
recovery; it cannot un-serve what was already on screen.

The preflight deliberately does **not** start the host. `IHost.StartAsync` returns only once every
hosted service has started, and this composition starts a symbol-registry initializer and a
canonical-registry migration that read the configured data root -- a slow or unreachable root would
then hold the shell back indefinitely, which is a worse outcome than the one the preflight exists to
prevent. Host startup therefore stays in `SafeOnStartupAsync`, behind the window, alongside theme,
tray, connection monitoring, and background services; that method keeps its own refusal catch as
defence in depth. The guards run in both places, which is why `IStartupRefusalGuard` requires
implementations to be safe to run twice: a guard must ask a question about the composition, never
act on it. It also requires them to answer without unbounded work, since they run with nothing on
screen -- which is why ADR-019's `ProductionRegistrationGuardService` is *not* marked, despite being
a refusal guard: in a production posture it resolves every factory-registered singleton, and that
belongs behind the window. Its *static* half is marked, as the separate
`StaticProductionRegistrationGuardService`: `ProductionServiceRegistrationPolicy` resolves nothing,
so the descriptor scan answers immediately, and postponing it too left a prohibited production graph
interactive until hosted-service startup shut it down. Register a new guard against the interface as well as `IHostedService`
-- mapping one singleton to both -- and the preflight picks it up without this shell being edited;
if the guard cannot answer cheaply, do not add it to this synchronous composition preflight.
The retained-data tenant check instead uses the separately awaited `DesktopTenantStartup` gate
described above, because serving retained workspaces requires its successful completion.

Application startup now shows `StartupWindow` before the main shell. After authentication, the main shell defaults to `HomeWorkspace`, a source-backed WPF launch checkpoint that groups provider health, data freshness, reconciliation, approvals, accounting/reporting readiness, and recent activity before operators enter deeper task workspaces. The startup view model validates
credentials through the Identity-owned `UserProfileRegistry` and `LoginSessionService`, keeps the
desktop session in `DesktopAuthenticationSession`, and opens `MainWindow` only after a configured
operator signs in or an unconfigured optional-development session is explicitly accepted. WPF reads
`MDC_USERS` password hashes first and then the legacy `MDC_USERNAME` / `MDC_PASSWORD_HASH` bootstrap
fallback through Identity; it does not persist login credentials in desktop config files. The main shell shows the active operator
session in its header and the `Log out` command signs out the in-memory session, hides the shell, and
returns to the startup login screen with a fresh startup view model.
Manual desktop secret entry uses `SecretInputControl`, which keeps values hidden by default, exposes
an explicit reveal toggle with non-secret automation names, and clears masked and revealed values
together when a flow resets the input.

Reusable value-adjacent confidence badges use `DataConfidenceIndicator` and `DataConfidenceIndicatorModel` so Portfolio, Accounting, Reporting, and Data screens can display the same Current, Stale, Partial, Reconciled, Unreconciled, Estimated, and Provider Degraded labels with source/provider metadata, freshness, reconciliation status, fallback notes, and click-through explanations sourced from shared evidence or provider read models where available.

Desktop configuration is preflighted before the generic host parses `appsettings.json`. Invalid
configuration is moved to a timestamped retained backup, a valid last-known-good copy is restored
when available (otherwise safe defaults are written), and a recovery receipt is retained beside the
configuration. The Data Sources page remains navigable, displays the recovery outcome and retained
artifact path, and exposes a retry command after the operator corrects file access or syntax; a
configuration failure no longer terminates the entire desktop process.

The Accounting workspace includes a dedicated `FundStructureSetupPage` and `FundStructureSetupViewModel` for operator entity setup. It uses the shared `FundStructureSetupWorkflowService` so desktop setup validation, graph preview, review-and-create, and account handoff behavior match `/api/fund-structure`.
Desktop entity setup starts with empty business and account fields. The requester starts with the Windows username.
Choose the business kind, client or fund, legal classifications, lifecycle, and account type before reviewing the preview.
Client setup also creates an operating fund. For a named owner, choose whether the owner is a control person.
A blank ownership percentage stays unknown. Only an explicit zero records 0%. Creation uses the current time
and stores the result on this workstation.
Security Master open-lot rows show Long, Short, or Unknown alongside the always-positive quantity. A legacy lot whose direction cannot be recovered from its scoped position shows Unknown.
`FundAccountingConfigure` now routes to `AccountingConfigurePage` and `AccountingConfigureViewModel`
instead of a generic ledger page. The page opens on compact action chrome instead of a duplicate
hero, preserving status, storage posture, active-fund context, and command readiness beside the
primary configure actions. The workbench reads and mutates shared accounting configuration DTOs,
surfaces selected ledger-book setup readiness, chart accounts, templates, posting rules, validation, and audit rows, saves manual journal
entry drafts through the shared workbench service with selected ledger-book scope on save,
validation, submit, and lifecycle actions, shows the shared Rules Studio projection for
effective-dated rule versions, generated posting readiness, saved regression tests, and promotion
approval queues, runs saved rule-test suites, and approves promotion-gated posting-rule versions
through the shared accounting configuration service, authors promotion-gated posting-rule drafts
with active ledger-book scope, template validation, priority, retained evidence, and audit rows
through that same shared configuration service, renders the shared accounting production-readiness
assessment across ledger books, Rules Studio, posting execution, dimensions, external GL,
close/reporting, and tenant-admin blockers, renders tenant-admin control/evidence progress from the
shared readiness DTO, persists tenant-admin setup controls and retained evidence through the shared
accounting tenant administration profile store with independent WPF accounting admin-studio, chart
administration, rule-test/promotion setup, close setup, provider mapping,
tenant/company/report-group setup, ledger-book administration, posting-rule authoring, approval
queue, dimension mapping, implementation sandbox, audit review, bulk import/export safeguard,
performance validation, and disaster-recovery runbook controls plus editable approval queue setup
for queue id, workflow kind, role/count, segregation policy, and evidence requirement plus editable
dimension mapping setup for mapping id, provider id, Meridian/provider dimension rows, and evidence
requirements. Desktop save readiness and command execution now block chart, posting-rule,
provider-mapping, production-certification, approval queue, and dimension mapping saves until
required operator evidence and typed payloads are complete, matching the shared stores'
fail-closed invariants, renders
the shared ledger-book-native workflow control count and retained ledger-book-scoped
workflow evidence for posting rules, JE lifecycle, close/reporting, external GL, reconciliation,
close-plan setup, direct-lending projections, and strategy ledger reads, renders
dimensional ledger/query/report/export control counts with retained ledger-book-scoped evidence, renders
and saves retained tenant/company/fund/book-scoped production-certification controls through the
shared Accounting System profile store, adding scoped retained evidence markers for checked
book-native workflow and dimensional controls before persistence,
authors retained external-GL provider mapping profiles through the shared Accounting System service
with provider/profile identifiers, account mappings, editable Meridian/provider dimension maps for
fund/book plus customer/vendor/project-style scope, human-origin certification evidence, retained
profile rows, and production-readiness refresh, authors retained chart account nodes through the
shared accounting configuration chart service with active ledger-book scope, parent path, financial
account id, and retained setup evidence,
retains selected-ledger-book implementation-sandbox, sandbox-validation, fixture-validation, and
implementation-fixture proof through the shared tenant administration profile store,
retained migration-run evidence plus generated migration rollout plan rows with ledger-book scope,
latest retained run, blocking issue codes, required actions, and canonical dimensions from the shared
production-readiness payload, renders retained migration worker plans from the shared accounting
system store with source/migrated row reconciliation, tenant/company/fund/book scope, evidence, and
canonical dimensions, renders the shared production-gap checklist for configurable
multi-ledger accounting, enterprise configuration studio coverage, guarded external GL integration,
dimensional ledger and reporting coverage, and production-control hardening with service-owned issue
messages beside stable blocker codes, surfaces
shared ledger-book setup candidate guidance, loads the active open ledger period through the shared ledger-book service for
manual journal draft validation, and can create the ledger book through the shared ledger-book service when book-scoped
configuration targets a missing registered book, renders a shared-workspace ledger-book
administration grid with selected/available books, fund-structure scope, basis, currency, policy,
description, and update timestamps, and adds selected-`ledgerBookId` tenant-admin evidence when
desktop operators save book-administration setup controls without already naming that book, and offers type-specific
draft presets for accrued
balances, accrued expenses, prepaid expenses, expenses, amortization, deferrals, reclassifications,
reversals, capital calls, distributions, subscriptions, redemptions, LP transfers, and management
fees, builds governed posting-rule journal draft candidate previews through the shared posting
candidate service without posting to the ledger, exposes approve, post, reverse, rebook, and
close-lock lifecycle buttons over the shared journal-entry lifecycle service, shows read-only
external GL evidence and retained package readiness from the shared QuickBooks, Xero, and NetSuite
fixture/import-first provider registrations, projects
close/evidence/reconciliation posture from shared operations continuity when available, and creates
fund-scoped accounting-basis policy records and multi-basis ledger-book projection candidates
through Financial Operations services.
`FundAccountingClose` routes to `AccountingClosePage`, a dedicated WPF close workbench over the
HTTP-backed `IWorkstationAccountingCloseApiClient`, which implements the shared
`IAccountingCloseManagementService` contract. Operators can load a close-period plan by workflow id,
edit desktop draft fields for materiality thresholds, currency, review role, late-adjustment
approval posture, select the retained checklist task being edited, and update task owner, due date,
required approval role/count, required evidence, role-scoped sign-off matrix rows, dependencies, and dependency reasons, then retain task/dependency, sign-off, required-evidence, and
late-adjustment evidence metadata through the same governed close-plan configuration request used by
browser close setup, including the loaded configuration timestamp so stale desktop setup edits fail closed
when a newer retained setup version exists. Dependency reason text can use keyed predecessor entries such as
`task-pricing: Pricing package must clear`, so desktop setup can preserve a distinct audit rationale for each retained dependency edge.
Sign-off matrix text uses retained `role | count | evidence` rows and carries unedited task matrices forward in the shared configuration request.
The workbench exposes governed close-task sign-off, selectable late-adjustment review, selectable blocker/evidence review, and
period-lock commands over the same shared service, carrying human actor, correlation, workflow,
period, ledger-book, task, close-package, report-pack, and retained evidence context while reloading
the returned plan instead of applying desktop-local approval rules. Desktop sign-off administration
now lets operators select the close task, sign-off role, Approved/Rejected decision, and retained
notes before calling the shared sign-off service, so WPF can administer matrix rejections as well as
approvals. Desktop late-adjustment review now lets operators select the retained request id,
Approved/Rejected decision, and review notes before retaining approval or rejection evidence.
Desktop blocker/evidence review now lets operators select the active issue code, target id, and
notes before calling the shared close-management evidence-review command with workflow, period,
issue, target, ledger-book, correlation id, and human-origin retained close-review evidence;
returned review rows are displayed beside the blocker without clearing the service-owned validation issue.
The workbench also renders an ordered close workflow control sequence over setup retention,
checklist sign-off, late-adjustment request, late-adjustment review, blocker review, and period
lock, with each step's command, status, evidence, and disabled reason derived from the same loaded
shared close plan and governed desktop command state.
The page binds close-plan
materiality, period-lock, task, dependency, sign-off matrix, late-adjustment, retained-evidence, and
validation-blocker rows directly from the shared close-plan DTO so desktop review uses the same
server-owned close-management state as browser. Desktop setup retention now also fails closed before
calling the shared service when materiality thresholds are negative, materiality currency is
malformed, review role is blank, the selected close task is missing or unknown, due-date text is not
`yyyy-MM-dd`, approval count is non-positive, approval role is blank, or required sign-off evidence
is blank. Desktop operators can now request retained late adjustments from the same close workbench
with journal-entry id, amount, currency, reason, human-origin stamping, and workflow/period/ledger-book
evidence before the shared service applies materiality approval rules.
Accounting Configure implementation-sandbox proof now uses the same retained tenant-administration
setup payload as the main save path: approval-queue and dimension-mapping configurations are
validated and preserved with the sandbox evidence before readiness refresh.
Desktop close-support queue projections consume
`FinancialOperationsCommandCenterDto.CloseSupportDecision` directly, so period state,
lock/reopen posture, NAV/report dependencies, unresolved exceptions, approvals, and retained
evidence gaps stay aligned with the browser command center and shared endpoint decisions. The
desktop Financial Operations queue grid also renders the shared queue-row severity, SLA, blocker
type, and close/report impact labels instead of deriving those operator fields locally.
Private-capital presets attach the shared
treasury ledger context expected by the approval service, including effective date, idempotency,
fund-event, capital-account, investor, payment, and settlement references.
Accounting composition supplies the complete Security Master store to the shared event spine
for reviewed successor hash validation. Economic-date and retained-lot-label checks remain
shared service rules, including when desktop composition runs independently.
The module also registers the shared `IWorkstationFiscalYearCloseApiClient`; no WPF close-plan
screen consumes it yet.
Registration stays feature-owned in `Features/Accounting/AccountingFeatureModule.cs`; the
desktop fallback stores configuration/audit state in `workstation/accounting/accounting-configuration.json`
manual journal drafts in `workstation/accounting/manual-journal-drafts.json`, and retained migration
run evidence in `workstation/accounting/migration-run-artifacts.json` plus retained migration worker
plans in `workstation/accounting/migration-run-worker-plans.json` under the configured workstation
data root.

`FinancialRecordExplorerPage` is the generic WPF consumer for the shared Financial Record Explorer
DTO. `LedgerExplorer`, `PortfolioExplorer`, `SecurityInstrumentExplorer`, and
`ReportLineProvenanceExplorer` page tags resolve through the shell registry without adding new root
workspaces; the page maps shared columns and rows into `WorkstationTableInspectorControl` and
projects selected-record proof actions, `Used In`, and `Impacts` relationships into the inspector.
Empty or blocked source DTOs remain visible as disabled action states with server-provided reasons
rather than desktop-local placeholder balances.
Saved-view cards on the WPF explorer apply the shared Financial Record Explorer `viewId` query and
reload the source DTO from the workstation endpoint, so desktop ledger/report-line review uses the
same server-scoped rows, selected record, summary counts, and proof graph as the browser workstation.
Proof actions that carry shared Financial Record Explorer API hrefs map back to `LedgerExplorer`,
`PortfolioExplorer`, `SecurityInstrumentExplorer`, or `ReportLineProvenanceExplorer` page tags so
report-line drill-throughs stay route-compatible with the browser workstation. Report-line
provenance rows also carry shared instrument, position or transaction, reconciliation, journal,
report-line, evidence, and audit-link actions that WPF maps through the same view-model route
resolver instead of desktop-local lineage rules.
The generic selected-record field and relationship surfaces also carry factor evidence, holder
role/book position, economic projection, posting command, approval, immutable journal, and
ledger/report evidence identities resolved by UI Shared. WPF registers the shared factor projector
for independent desktop composition but does not calculate factor economics or query the journal in
the view model.

The desktop shell includes a first-launch and Settings entry point for a sample-data Demo / Sample Tour. Starting the tour enables `FixtureModeDetector` demo mode, selects the connected sample scenario, and walks operators through Data/provider status, Portfolio records, Accounting reconciliation, retained evidence/audit context, Reporting readiness, and Settings. The global demo banner and the tour banner label the workflow as demo/sample data only so sample records remain visually distinct from provider-backed operational data.

Keep desktop support aligned with shared contracts and governance posture.
Remote workstation calls should migrate through `IRemoteWorkstationClient`, which centralizes the
configured service URL, host health checks, and typed API calls for deployable WPF clients instead
of letting pages or services create their own HTTP clients or bind directly to the shared API
singleton. Watchlists are persisted only to a local desktop file, which is their source of truth: the
host maps no watchlist route, so `WatchlistService` has no backend sync. Activity Log makes no server request: the host maps no log feed, so the page shows the
desktop's own `LoggingService` entries live, matching the browser's client-side activity log. Service
Manager health checks also use the same seam for deployable desktop clients. Lifecycle status,
readiness checks, latest receipts, restart, and shutdown use the typed `ILifecycleControlClient`;
the WPF process neither stores a raw shutdown token nor infers backend process ownership.
Setup Wizard backend readiness checks also use the remote seam, so first-run workstation setup
validates the configured remote host instead of issuing a page-local direct HTTP health probe.
The Symbols page Security Master bridge also resolves selected tickers through the same remote
client and shared workstation Security Master route instead of issuing page-local HTTP calls.
Ticker Strip quote polling also uses the remote client. Each poll reads every symbol on the strip
with one `/api/data/quotes-snapshot` request and applies the quotes in one dispatcher call. A
non-success response, or a symbol the snapshot leaves out, keeps the last display.
Before login is enabled, the startup window queries the host lifecycle projection and requires a
Ready or Degraded snapshot that is accepting work. Closing WPF ends only the desktop client; it does
not implicitly stop the persistent installed host or its dedicated database. The compatibility
`BackendServiceManager` delegates start/stop/status operations to
`Meridian.LifecycleSupervisor.exe` and refuses direct process termination.
After local credential validation, WPF establishes a cookie-and-CSRF session with the host using the
same stored account; the desktop account store resolves the installed `MDC_DATA_ROOT` so the WPF and
browser workstations authenticate against one operator identity source.
Convention-based view-model wiring is handled by `Services/ViewModelViewResolver.cs`; shell pages
that follow the `*Page` to `*ViewModel` naming convention can receive a DI-constructed DataContext
without page-specific registration, while pages that set their own DataContext remain authoritative.
Runtime desktop capability toggles are declared by feature modules and surfaced in Settings through
the feature capability gate. The Security Master page projects the workstation trust
snapshot's `scheduleBook` and `openLotReadModel` payloads into operator-visible schedule, factor,
provenance, and open-lot review sections. For a Bond that declares a call or put schedule the
schedule grid shows the server's `Call`, `Put`, `CallNoticeDeadline` and `PutNoticeDeadline` rows with
their reason text, and a blocked declared schedule is reported in the schedule book's Summary and
Source fields.
Security Master create, edit, deactivate, and file-import commands require an active desktop actor
with `ModifySecurityMaster`; trading-parameter backfill requires `TriggerBackfill`. WPF resolves
actor and permission together again at the in-process application-service boundary, and configured
anonymous roles use the shared `RolePermissions` mapping rather than inheriting unrestricted
local-development access.

The same page now loads the shared Instrument Passport endpoint for the selected security so desktop operators see provider-confidence, pricing, trust, downstream usage, operations-readiness, and handoff evidence in parity with the browser Accounting workstream.
The Direct Lending loan inspector shows prepaid interest and unapplied cash (PRD-115) from the shared
`LoanSummaryDto`, the same values the browser loan book shows; both are owed to the borrower and are
listed beside the receivables, not in exposure.

The Direct Lending page consumes the shared `DirectLendingOperationsReadModelDto` for servicer
statement batches as well as collateral, status, exceptions, evidence, and close blockers. The WPF
panel is read-only over imported position/remittance batches; preview, validation, evidence
retention, and apply decisions stay behind shared Direct Lending endpoints and services.
The Settings page also surfaces governed Security Master asset profiles for WPF operators. It lists
approved profile definitions from the shared `/api/security-master/asset-profiles` route, drafts and
approves profile variants through the shared governance endpoints, loads lineage, supports rollback,
and creates profile-backed `CustomAsset` records with `customProfileId`, `profileVersion`, typed
`profileFields`, and approval metadata. WPF stays thin here: profile governance, mutation
permissions, and custom-asset validation remain owned by the shared Security Master API.
Settings also includes a read-only Operations Control tab backed by the shared Operations Continuity
approval-policy matrix and close-calendar routes. The tab gives desktop operators visibility into
approval thresholds, evidence requirements, independent-review controls, close due dates, blockers,
checklist posture, and approval counts while leaving policy and calendar mutations owned by the
shared Operations Continuity endpoints and browser control-center workflow.
Run Cash Flow consumes `StrategyRunContinuityService` when the desktop shell provides it, so the
cash-flow drill-in presents the same run, portfolio, ledger, cash-flow, reconciliation, and warning
posture used by shared workstation continuity endpoints.
The drill-in uses compact action-strip chrome, shared dense cash-ladder and cash-flow event tables,
and right-side inspectors for the selected event, ladder bucket, continuity posture, and run actions;
Security Master remains disabled until a symbol-linked cash-flow event is selected.
Shared dense workstation grids centralize keyboard behavior in `DenseGridKeyboardCommands` and
`DenseDataGridControl` rather than per-page key handlers. Grids and table-inspector compositions
now expose reusable command hooks for Ctrl+F filter focus, Enter selected-row details, Escape detail
closure, Ctrl+C selected-row copy, Ctrl+Shift+F filter clearing, and Ctrl+J related-record
navigation; row traversal remains the virtualized list's native Up/Down/Page/Home/End behavior.
Desktop single-run, batch, and walk-forward backtests use the Backtesting-owned
`AddMeridianBacktesting` factory, shared with the browser workstation host. Each run reads from
its request's data root and uses the host's registered Security Master ports, corporate-action
services, and preflight checks. Runs with an explicit journal scope retain journals under the
configured workstation storage root. The desktop singleton manages active runs, cancellation,
progress and result notifications.
Fund Ledger trial-balance and journal grids project the canonical ledger dimension envelope from
shared DTOs, including fund, entity, sleeve, strategy, investor, capital-account, instrument,
tax-lot, cost-center, counterparty, organization, portfolio, book, account, customer, vendor, and
project scope, while detail inspectors continue to show external-GL dimensions for selected rows.
Fund Ledger → Reconciliation provides statement import and manual matching. Load authorized accounts,
choose a file and period, then preview. The reviewed commit uses those same bytes and scope.
Eligible CSV mapping failures require explicit quarantine confirmation. Retained clean rows wait
for a new preview of the original file with the corrected profile and prior review ID before matching.
The re-run previews current ledger matching without replacing the original result. Manual matches
select whole versioned cases on both sides, require exact amount and quantity balance and an operator
rationale, and display retained groups and any pending handoff. The original operator can retry
a pending handoff from its retained selection and reason.

Fund Ledger reconciliation actions call the shared workstation reconciliation endpoints and inspect
the returned verified outcome before displaying
success. Assign, resolve, waive, and supersede commands therefore surface blocked prerequisites,
failed persistence, retained evidence, and recovery guidance instead of inferring completion from an
HTTP response or compatibility message. `CompletedWithWarnings` retains the successful mutation,
refreshes the shared queue, and keeps its issues and recovery guidance visible; only `Blocked` or
`Failed` suppresses the success path. Reconciliation reads distinguish a confirmed missing run
record from a failed detail request: partial reads render a degraded notice, a complete detail-read
outage renders an unavailable notice, and only a successful read with no known runs uses the
verified empty state. Break-queue and calibration failures are also retained as unavailable instead
of producing zero-count metrics or a synthesized `Ready` posture; overview and security-coverage
counts are suppressed or marked as lower bounds whenever their detail population is incomplete.
Strategy workspace composition resolves the durable
strategy-run store and operational case-history store; lifecycle state, attempts, input hashes,
artifacts, exceptions, and recovery events survive desktop restart rather than falling back to an
in-memory production history.

The desktop does not queue failed operations for replay. A `pending-operations.json` left by an earlier
version is neither read nor cleaned, so it can still hold operator notes; delete it if it is not needed.

After mutation, the desktop refreshes the queue from the shared break read model after
review/resolve/dismiss and keeps the selected decision
note, audit event, pending close sign-off posture, and contract-owned "Explain the Break" summary
visible in the retained detail panel. The WPF queue projection carries the same source systems,
probable cause, ledger impact, suggested next action, and evidence links as the browser Accounting
detail so desktop operators do not rebuild reconciliation narratives locally. Statement-originated
break rows also render the retained case SLA label and escalation posture from the shared
`StatementBreakDto`, keeping desktop exception triage aligned with source-backed case ownership.
The retained reconciliation detail also exposes a Match Items tab with side-by-side selectable
ledger-entry and source-data grids; the desktop view model keeps those checkbox selections as
presentation state and submits matched items through the same shared resolve endpoint with an
audit-note summary.
Shared close-workflow target tags stay explicit in desktop routing: `OperationsContinuity` and
`OperationsClose` are WPF aliases for the Fund Operations page, with navigation parameters that
land on the overview and report-pack readiness tabs while the browser resolves both tags to
`/accounting/operations-continuity`.
The browser `AccountingApprovals` approval route also resolves in WPF to the Fund Audit Trail
surface, so the design-document approval step has a route-compatible desktop target for approval
history, retained evidence, and accounting audit references.
Shared evidence workflow target routing is also explicit: `EvidenceWorkbench` resolves to the WPF
Evidence packets page (`EvidenceWorkbenchPage`, Reporting workspace) while the browser resolves the
same shared tag to `/reporting/evidence`. Parameterized desktop targets such as
`EvidenceWorkbench:accounting-record/{recordId}` preserve the canonical evidence subject: direct WPF
navigation and embedded page-content creation canonicalize those parameterized targets before
resolving page content and pass the `{subjectKind}/{subjectId}` subject string through the page's
navigation parameter, so the Evidence packets view model focuses the same shared subject carried by
browser routes, workflow rows, and saved presets.
The route-registry parity test covers all built-in workflow entry and action target tags so shared
workflow catalog updates cannot silently become browser-only or desktop-only.
The WPF workflow library also projects the shared v0.15 `Accounting Records Evidence Review`
workflow, preserving the source-record, normalized-activity, reconciliation-case, ledger-evidence,
approval-history, report-lineage, export-evidence, and restatement-lineage action sequence from the
shared catalog.
The Accounting Configure manual-journal tab consumes the shared private-capital activity projection
from `ManualJournalEntryWorkbenchDto`, exposing capital-account activity, fund-event, ledger-impact,
and report-output readiness grids plus subledger movement, posted fund-event, and published
report-output counts from server-owned treasury context instead of deriving private-capital ledger
rows, GL-impact rows, or stakeholder-package state in desktop code. Posted ledger-backed fund events
and published governed report outputs use the explicit shared source-state flags for desktop row
labels instead of inferring those states from approval or readiness text, and report-output rows
show shared report-pack workflow state, publication manifest identity, and provenance counts when
the shared projection provides them. The shared projection also carries event-level ledger records
that group each fund event with its subledger rows, GL impacts, evidence, approval state, and
report-output posture. The desktop grid reads promoted memo, gross/net activity, and child-count
fields plus capital-account opening/ending net activity, the canonical activity route,
evidence-packet route, approval id/route, the direct private-capital report-output route,
primary report-output workflow/provenance, readiness reason, and next action from that record
without introducing WPF-local accounting aggregation.
Manual journal lifecycle buttons build shared lifecycle requests with a distinct desktop controller
actor for approval, posting, close-lock, reversal, and rebook decisions, leaving the shared service
to enforce preparer-independence, evidence, period-lock, idempotency, and correction-draft controls
instead of letting the desktop view model promote entries with the draft preparer identity.
Report-output rows also consume the shared report-output readiness label, reason, next action, and
next-action route, so the desktop grid explains missing evidence, approval, posting, publication,
and published states without parsing validation issue codes.
Accounting Configure also renders account-level capital-account subledger rows from
`PrivateCapitalCapitalAccountSubledgerDto`, including the shared subledger route,
opening/ending roll-forward, net activity, contribution/distribution totals, approval queue,
posted/published counts, validation issues, contract-owned readiness label/reason, next action,
and evidence-category readiness.
The Capital Account Workbench tab consumes `ICapitalAccountWorkbenchService` and keeps investor
capital-account evidence, allocation-rule readiness, statement/restatement lineage, audit-support
drill-throughs, and live-versus-planned capability rows in the shared DTO shape used by the browser
workbench.
Manual Journal payment-intent rows now surface the shared payee, account scope, business purpose,
approval policy, and retained source-evidence count beside approval-chain, bank/cash evidence,
retaining-operator attribution, reconciliation, audit-history, and execution-deferred posture,
keeping the desktop cash-evidence view source-backed instead of deriving request metadata in WPF.
The Accounting feature module also registers the Financial Operations-owned
`IPrivateCapitalCloseCockpitService`, so desktop composition can resolve the same private-capital
close proof projection for partner capital tie-outs, NAV support packages, approval history,
close-package evidence, and period-lock readiness without introducing WPF-local rules.
Fund Ledger now consumes that shared close cockpit in its Report Pack side rail, projecting close
lanes, evidence package rows, NAV support packages, approval history, blocker text, retained
evidence counts, and readiness sign-off posture into read-only WPF rows that stay source-backed by
the Financial Operations service.
The Accounting shell's Financial Operations checkpoint now also renders the shared workflow
evidence badges and primary blocker detail from `WorkstationWorkflowSummaryService`, giving desktop
operators a source-backed compact view of core-flow stage, break pressure, approval posture,
retained evidence, and close-package state before they open the deeper Operations Continuity or
Fund Audit Trail surfaces.
That desktop surface remains a reviewer for the unified fund-event ledger and capital-account
subledger model: evidence-category readiness covers source support, capital-account subledger,
ledger impact, approval state, and report output, while readiness reason/action copy comes from the
shared DTOs. Do not add WPF-only cap-table administration, broad LP portal, native live-payment
execution, full forecasting, or Backtesting Studio behavior to this slice.
The desktop diagnostics surface reads colocation profile state through
`Meridian.Platform.Performance.ICoLocationProfileActivator`, keeping runtime-performance ownership
in Platform while WPF remains a presentation surface.
Cluster Status now uses `WorkstationTableInspectorControl` for coordination ownership review,
keeping the cluster summary above the selected-node inspector and the action inspector below it.
Mesh-disabled or missing lease-manager sessions fail closed with a blocked refresh posture, while
enabled sessions expose read-only node rows, selected-node lease freshness, and manual refresh
readiness without mutating coordination leases from WPF.
When shared workflow actions carry parameterized evidence targets such as
`EvidenceWorkbench:accounting-record/{recordId}`, the workflow library keeps the raw target tag for
navigation and filtering but presents the operator action target as `EvidenceWorkbench` so route
syntax does not leak into desktop workflow copy.
Shared workstation affordance primitives under `Workstation/Models` and `Workstation/Controls`
standardize action posture, readiness tone, evidence links, recovery actions, and sign-off
requirements for W4 close/report surfaces. Fund Ledger reconciliation and Report Pack handoff
surfaces consume these primitives so blocker, evidence, recovery, and sign-off signifiers stay
visible without creating desktop-only business rules.
Portfolio cockpit decision items include the shared multi-asset coverage route
`/api/workstation/portfolio/multi-asset-coverage` so desktop operators can review asset-class
readiness, provider evidence, ledger coverage, reconciliation posture, close blockers, and
contract-owned drill-through targets through the same read model used by the browser Portfolio and
Accounting screens.
The same cockpit now advertises the shared Asset Operations detail route
`/api/workstation/assets/{securityId:guid}/operations`, pointing operators to the contract-owned
`AssetOperationsDetailDto` subject, projected-cash-flow, reconciliation-result, and ledger-projection
sections for any Security Master asset instead of rebuilding direct-lending-only drill-ins in WPF.
The Reporting cockpit keeps the desktop entry point aligned with the shared reporting engine by
refreshing its decision queue and summary tiles from `FundOperationsWorkspaceReadService` reporting
telemetry. It surfaces report writer datasets and retained grids, branded report packs, scheduled
PDF/XLSX/CSV delivery, secure-portal and email-link distribution, Top-N/contribution analytics,
custom-formula grid validation, cross-fund consolidation roll-ups with shadow-NAV, regulatory and
warehouse exports, user/group/company access posture, and audit lineage through registered WPF
targets (`FundReportPack`, `ReportRunStatus`, `EvidenceWorkbench`, `Dashboard`, `AnalysisExport`,
`ExportPresets`, `ReportLineProvenanceExplorer`, `FundAuditTrail`, and `DataQuality`) rather than
desktop-local reporting logic. The Reporting shell default pane set and command surface now include
`ReportLineProvenanceExplorer`, and the Evidence packets page (`EvidenceWorkbench`) provides the
canonical desktop parity surface for the browser `/reporting/evidence` evidence workbench alongside
report-line evidence and provenance review. Its home chrome stays compact: the Daily Reporting Cockpit strip
puts the shared summary text, writer, approval, and delivery posture beside direct report-pack, run
status, evidence, and export routes before the decision queue instead of rendering a separate
page-level hero.
The Reporting governance detail also reads the selected run's retained trial-balance amount catalogue
through `ReportingGovernedRunAmounts`. Amount IDs, contributor journal/line IDs, tenant/company,
fund/book/period and source-checkpoint hash must match the retained run before inspection is enabled.
The existing amount proof drawer handles `report:{runId}:{amountId}` subjects and preserves each
historical contributor's original posting-period scope when opening a guarded source manifest.
Missing, legacy, unverified or foreign support remains review-required or blocked; no live balance
or label-based fallback is used. Run/revision changes, refresh and navigation discard old proof and
late responses. Windows runtime and operator acceptance remain separate from source implementation.

The same Reporting shell now hosts a thin canonical governance workbench over shared reporting
contracts and API routes. Desktop operators can round-trip exact template/version, fund/entity,
book, period, as-of, accounting-basis, currency, consolidation, output, finality, schedule,
evidence, dimension, and template-parameter inputs; inspect server-owned readiness blockers; and
advance retained runs through `Draft -> Validated -> InReview -> Approved -> Released`. The WPF
view model enables lifecycle commands only from caller-specific server `ActionAvailability` entries
and submits their server-owned expected versions. Secure delivery similarly uses the server transport
catalog and its explicit queue, grant-issuance, grant-revocation, and per-transport readiness decisions;
the desktop keeps no transport allow-list and fails closed when either projection is unavailable. The
one-time recipient link is accepted only when its bearer is fragment-scoped, is kept in memory only
until the next distribution or run action, and never appears in retained delivery or grant-history
rows. The
server continues to own tenant scope, maker-checker authorization, certified snapshot and access-policy
hashes, immutable artifact references, restatement-as-new-revision behavior, and release-gated secure
distribution receipts.
Before approval, the desktop now reads the current server comparison and enables approval only when
that review matches the loaded run version and snapshot; the approval request binds the exact review
identity. After approval, it reopens that identity through the retained, hash-verified review route
and displays its basis, baseline, materiality, unavailable reasons, parameter and certified-dataset
changes, changed report lines, and evidence references. A missing or unreadable approved review is
never replaced with a newly computed comparison. The desktop presents server-returned decimal strings
without recalculating report variances; native interaction still requires Windows.
Fund Ledger Report Pack handoff also renders the shared Operations Continuity accounting-record
summary, including retained source records, normalized activity, reconciliation history, ledger
evidence, approvals, report-pack lineage, export evidence, restatement lineage, measured
audit-pack timing, and 60-second target status. The WPF view model maps contract-owned category
status, required evidence labels, evidence links, route hints, readiness warnings, and timing into
desktop rows and readiness state instead of deriving audit readiness in XAML or desktop-only
services. It also renders the shared Financial Operations reconciliation lane coverage for cash,
position, trade, income, MBS factor, bank, and GL support, preserving lane status, break counts,
required actions, route targets, and retained evidence subjects from the active Operations
Continuity workflow. The same side rail now renders a source-backed Financial Operations operator
queue from shared Operations Continuity break cases, close-checklist tasks, approvals, evidence
packages, reconciliation lanes, and private-capital close blockers, keeping exception management,
close support, and approval history visible without WPF-local workflow rules. It also surfaces the
shared reviewed-automation posture, allowed/prohibited automation guardrails, retained evidence, and
human-review requirement as a read-only WPF signifier before the queue. Each accounting-record
evidence row now carries both the desktop shell target and canonical `accounting-record/{recordId}`
subject target so WPF operators can reconcile the row with the same Evidence Workbench subject used
by the browser and shared evidence endpoints.
Desktop evidence read-model parity includes the shared Evidence Vault document queue contracts:
retained document entries carry classification, source hash, source channel, actor, tenant/scope,
extraction status, reviewer state, linked close/report/accounting objects, open support-request
count, retained manifest route, and the shared uploaded/local/imported intake-source descriptor
without giving document intake authority to post or approve accounting records. WPF serialization
also preserves `EvidenceVaultIdentityDto.ManifestSnapshot` so desktop close, report, tax, and audit
package views can consume the same frozen document/request/object-link snapshot as the browser.
`MainPage` remains the route-compatible desktop shell entry point, but shell chrome is now composed
from reusable WPF primitives: `InstitutionalShellFrameControl`, `ShellRailControl`,
`ShellMastheadControl`, `WorkspaceEvidenceStripControl`, `WorkspaceCommandSurfaceControl`,
`InstitutionalCommandPaletteControl`, and `WorkspaceInspectorHostControl`. Workspace shell posture
is WPF-only and resolved through `ShellNavigationCatalog.GetWorkspaceLayoutDescriptor`: Trading and
Data use `Terminal`, Portfolio, Accounting, Reporting, and Settings use `Cockpit`, and Strategy uses
`Workbench`. Legacy workspace names continue to resolve as aliases to the seven canonical roots.
Desktop launch surfaces, setup completion, environment starter lanes, and operating-context defaults
emit canonical page tags (`StrategyShell`, `DataShell`, and `AccountingShell`) so new persisted state
does not reintroduce legacy `Research`, `Data Operations`, or `Governance` root names.
Catalog-backed operator pages, including Accounting entity setup, are registered exactly once
through `AddMeridianWpfShell`; the App bootstrap keeps only non-catalog supplemental pages in its
extra page-registration block.
Shell coordinator, pane-host, and direct `NavigationService` paths accept compatibility aliases as
inbound route requests but store and execute canonical page tags in active pane state, restored
content creation, navigation history, navigation events, and pane-drop results.
Normal shell commands, forwarded `--page` requests and restored operating-context pages render workspace homes, including
`HomeWorkspace`, in the active split pane and leaf workflows in the main content frame.
Updating an existing pane preserves its layout and the other pane instances.
Frame selection occurs before command or workspace-body navigation creates content, and pane layout
or selection changes retain the main content frame as the target while a leaf workflow is visible.
The shell routes only its own docked frames; explicitly initialized detached frames keep their target.
Preparing a home route updates its pane assignment without preloading the same content, so one
navigation adds one entry to the native frame journal.
Direct navigation and split-pane content creation resolve scoped presentation services through the
registered workspace's retained scope when no caller scope is supplied; explicit scopes take precedence.
Desktop capture readiness compares the shell tag with the visible active frame's `ItemStatus`,
which is derived from the created page content after navigation rather than from shell labels.
`MainPageLaunchNavigationTests` covers home/leaf transitions, aliases, rendered identity and retained panes;
these native checks require Windows.
Workspace id compatibility normalization and the canonical legacy-alias list are centralized through
`WorkstationNavigationDefaults` instead of repeated shell-local switch expressions.
The shared context-strip service normalizes legacy workspace titles before rendering owner copy, so
old callers cannot reintroduce `Research`, `Data Operations`, or `Governance` as visible workspace
labels.
The workspace layout page also renders built-in active workspace chips from canonical root names,
not from retained legacy category enum names, so Portfolio, Reporting, and Settings do not appear as
Accounting categories.
Operator-inbox attention badges use the same canonical workspace-title normalization before
rendering owner labels, while retained API payloads may still carry legacy workspace names for
compatibility.
The two-pane workstation layout keeps the retained `ResearchData` compatibility identifier but
renders the operator-facing label as `Strategy + Data`.
`WorkspaceLayoutManager` is the shared bridge from `WorkspaceShellDefinition` and preset pane
definitions into both the split-pane model and the AvalonDock host. `FloatWindow` opens detachable
pane windows inside the same single desktop shell, records floating-pane metadata in
`WorkstationLayoutState`, and docks the pane back when reopened with a dock action instead of
creating separate top-level workspace applications.
WPF icon resources and SVG source filenames keep retained identifiers such as `IconResearch`,
`IconDataOps`, `IconGovernance`, `research.svg`, `data-operations.svg`, and `governance.svg`, but
the icon asset documentation maps those compatibility names to canonical Strategy, Data,
Accounting, and Settings operator labels.
`WorkspaceService` uses that same seam for persisted session and layout restore while keeping only
older template aliases such as monitoring, storage-admin, and analysis-export local to the service.
Strategy shell presentation defaults also emit the canonical `strategy` workspace id while retaining
legacy research aliases for restored workflow summaries.
Workspace shell copy and automation names use canonical Strategy/Data shell constants instead of
legacy Research/Data Operations constant names.
Accounting shell workflow summary selection prefers the canonical `accounting` workspace id while
retaining `governance` as an inbound compatibility alias. Desktop workflow-summary calls forward the
active account-scoped operating context as `fundAccountId`, so the shared Financial Operations
summary can load source-backed reconciliation, approval, close, and evidence posture even when the
fund profile id is a human-readable desktop profile key.
Accounting shell visible copy, accessibility names, queue summaries, and presentation-service
handoff text use canonical `Accounting` wording. The shared presentation service now uses an
`Accounting*` name, and Accounting shell page types, state providers, view models, page bases, and
automation IDs use canonical `AccountingWorkspace*` names. Remaining `GovernanceShell` and
`GovernanceWorkspace` names are route aliases only.
The Accounting shell also projects the design-document Financial Operations workflow
(`Receive Activity`, `Match Records`, `Resolve Exceptions`, `Approve Results`, `Produce Evidence`)
from `AccountingWorkspacePresentationService` into a compact current-checkpoint row instead of a
multi-step strip, so operator workflow state is derived from shared fund, reconciliation, approval,
and audit posture without crowding the queue workbench.
Fund Ledger and Fund Accounts drill-in surfaces use Accounting wording for route banners,
report-pack preview, account queues, and reconciliation guidance while preserving compatibility
type names where needed. Fund Ledger now reduces its duplicate hero to a compact action strip and
uses a shared dense account table plus selected-account inspector for the Accounts tab, with account
portfolio drill-through blocked until a row is selected. Its local fund-ledger read service now
populates the shared `LedgerDimensionSetDto` on fund trial-balance, journal, and reconciliation
snapshot rows, and the Fund Ledger dense trial-balance and journal tables plus selected-row
inspectors surface fund, entity, sleeve, account-scope, portfolio, external-GL, and canonical
dimension facts so desktop Accounting review matches the shared reporting/export contract. Fund
Accounts now opens on a compact action strip and combined dense account table plus
selected-account inspector, with provider binding and route-preview evidence kept as supporting
workbench panels below the primary account queue.
Fund Ledger report-pack handoff preview copy also names the Accounting workspace so downstream
board, investor, compliance, and fund-ops packets do not surface the legacy Governance root label.
`WorkspaceCommandSurfaceControl` and `WorkspaceEvidenceStripControl` take explicit automation ID
properties from the active workspace layout descriptor so shell chrome can be reused without
depending on ambient `MainPage` bindings.
Modal surfaces should migrate through `WorkspaceDialogChromeControl`; provider API-key setup,
watchlist saving, and scheduled-job editing now use that shared dialog chrome with stable title,
subtitle, body, input, and action automation IDs. The control projects its chrome automation ID and
title onto the reusable control itself so UI automation can address both the control and template
parts consistently.
Standalone command-palette chrome should use the same shell tokens and stable automation IDs instead
of page-local colors or shadow effects.
High-value workbench pages should migrate through the shared workstation controls before broad
page sweeps; Strategy Runs now opens on compact action chrome instead of a duplicate hero, uses
`DenseDataGridControl` plus tabbed inspector panes for run, evidence, comparison, and artifact
context, and surfaces selected-run or comparison guidance as disabled-action tooltips while
preserving existing page tags and navigation commands. Account Portfolio and Aggregate Portfolio
now use `WorkstationTableInspectorControl` with custom empty-state content for recovery guidance;
Aggregate Portfolio also uses the table-header slot for its concentration strip. Both keep compact
action strips, shared dense position tables, selected-position inspectors, and disabled-action
tooltips for refresh/Security Master readiness while preserving their existing account and
aggregate API read paths. Run Portfolio follows the same drill-in
pattern: the duplicate hero is replaced by compact run actions, retained positions render through
`WorkstationTableInspectorControl`, the selected position drives an inspector rail, and Security
Master/run drill-in commands expose their disabled reasons through view-model-owned tooltips. Run
Detail now uses the same focused drill-in contract: compact run actions stay fail-closed until
retained detail loads, run evidence is projected through the shared inspector, and retained
parameters render through the shared dense table with selected-parameter inspection. Run Ledger now
uses the same compact drill-in treatment for Accounting review: retained trial-balance and journal
rows render through dense shared tables, the selected trial-balance line owns the inspector rail, and
Security Master actions fail closed unless the selected line carries a security or symbol. The Run
Ledger dense tables and selected-line inspector now surface the shared `LedgerDimensionSetDto`
scope, including fund, entity, sleeve, strategy, investor, capital account, instrument, tax lot,
cost center, counterparty, organization, portfolio, book, account, customer, vendor, project, and
external GL dimension values, with legacy scope labels used only when canonical dimensions are
absent. Run Risk
now follows that focused attribution pattern: the oversized hero is replaced by compact run actions,
retained symbol attribution uses the shared dense table, and the selected symbol owns the inspector
rail plus Security Master lookup readiness.
The desktop shell visual system now targets a light institutional workstation frame with a
graphite global app bar, paper page bands, compact filter bars, and dense table chrome. Colors in
`Styles/ThemeTokens.xaml` follow the Meridian Design System 4.3.0 palette shared with the browser
workstation: graphite (`ConsoleActionPrimary*`) fills primary buttons, `ConsoleAccentBlue` and
`ConsoleBorderFocus` are the interaction blue for focus and selection, and terracotta
(`ConsoleAccentCyan`) is the brand signal only. Paper simulation uses slate (`ModePaperColor`),
independent of live red and fixture amber; actual chart traces use graphite. `OnAccentTextColor` is
the dark ink the package puts on a terracotta fill (4.7:1; white is 4.0:1). Brand art in
`Assets/Brand/` is copied from `Meridian Design System/assets/brand/` (identity v1.0); the startup
window shows `meridian-mark-light-256.png`, a transparent raster of `meridian-mark-light.svg`, because
the package reserves the light mark for graphite surfaces and WPF does not load SVG directly.
Retained SVG text declarations follow the package's IBM Plex Sans identity; canonical asset
copies stay byte-aligned with the package.
IBM Plex Sans now supplies display and body text; IBM Plex Mono supplies financial values, code,
identifiers, and keyboard labels. All ten package faces and both OFL licenses are embedded from
`Assets/Fonts/`, so no installed fonts or network access are required. Window and Page roots set
an inherited body default; existing mono declarations use `MeridianDataFontFamily`. Symbol glyphs
retain Segoe MDL2 Assets. `ThemeTypography.xaml` loads before `AppStyles.xaml` so shared families
resolve before their consumers, with existing font sizes, weights, and density retained.
`DesignSystemResourceTests` verifies embedded face resolution, canonical binary/license parity,
body inheritance, preserved symbol fonts, primary control rendering, and selection/environment roles.
These tests require Windows; Linux builds of the WPF projects are stubs and do not validate fonts
or XAML. Workspace overhauls should prefer `WorkstationPageBandStyle`, `WorkstationFilterBarStyle`,
`WorkstationFilterChipStyle`, `WorkstationTablePanelStyle`, `WorkstationInspectorRailStyle`,
`WorkstationDockStripStyle`, `DenseDataGridControl`, `WorkstationTableInspectorControl`, and
inspector host primitives before adding page-local cards or dark terminal styling. The Data shell is
the reference implementation for this professional table-plus-inspector composition, including
bounded dock height for stable repeated operator use.
Settings/Admin cockpit work uses `WorkstationStatePanelControl` for schedule and cleanup readiness
state so maintenance blockers, confirmation posture, and evidence summaries reuse the same
`WorkspaceTone` semantics as other operational pages.
Data Quality terminal work uses `DenseDataGridControl` for the symbol-quality table with
view-model-owned selected-row drilldown and provider-comparison command state, keeping the Data
workspace on shared dense-table behavior without changing data-quality service contracts.
Data terminal provider, backfill, and storage decision queues now use
`WorkspaceDecisionQueueControl` while retaining existing queue-region empty/loading/error state
templates and view-model-owned action resolution.
Data shell state providers and XAML page bases use canonical `DataWorkspace*` names; retained
`DataOperationsShell` and `DataOperationsWorkspace` tags are inbound route aliases only.
`DataWorkspacePresentationBuilder` projects the design-document Data Integration workflow
(`Connect Source`, `Acquire Data`, `Validate Data`, `Normalize Data`, `Store Data`, `Publish Data`)
into a compact current-checkpoint status in the filter bar and operations summary instead of a
dedicated workflow card, so desktop operators keep provider-to-publish progression visible without
crowding the queue workbench. Retained `DataOperations` route and smoke-test names are
compatibility shims only, not the canonical presentation-model taxonomy.
`MainPageViewModel` retains the design-document primary operator workflow route map
(`Import`, `Validate`, `Reconcile`, `Investigate`, `Approve`, `Report`), while the shared
`WorkspaceEvidenceStripControl` keeps compact next-action and evidence summaries on workspace home
pages only. Data terminal and deep workflow pages collapse that shared summary chrome and the
split-pane layout bar so the page-owned workbench remains the primary surface.
Provider Health now follows the same focused workstation composition: the page-level hero is reduced
to compact freshness controls, provider management centers the shared dense table plus inspector,
and provider-specific diagnostics are disabled until a row is selected. Affected-workflow labels use
canonical workspace names such as `Strategy` and `Data`; retained provider DTO and page-tag
compatibility names must not leak `Research` or `Data Operations` into operator-facing recovery
tables.
The legacy Provider page is limited to backfill-specific tuning: provider enablement, priority,
rate limits, fallback preview, dry-run planning, and audit history. It now uses compact action
chrome plus shared dense table/inspector workbench tabs for provider settings, fallback chain,
dry-run plan, and audit trail. Save/reset mutations are selected-provider commands with disabled
tooltips; provider status, credentials, routing, diagnostics, and recovery actions belong in
Provider Health and Settings via shared provider metadata instead of hand-authored desktop provider
cards.
System Health now uses the same compact support-console treatment: the duplicate hero is replaced by
a health action strip, provider and recent-event lists render through shared dense tables, the triage
briefing is projected through the shared inspector model, and refresh/diagnostic commands expose
their disabled reasons through view-model-owned tooltips.
Service Manager uses the same compact workstation treatment: the duplicate page-level hero is
removed, the first visible band is the service posture strip, and lifecycle controls remain paired
with runtime/action inspectors for service-dependent workflow recovery.
Data Export now opens on export readiness instead of a duplicate hero. Quick export and scheduled
export actions surface their existing view-model readiness details as disabled-action tooltips, so
operators see the missing symbol, date, time, or destination requirement at the command surface.
Data Sources now opens on configuration controls instead of a duplicate hero. The source edit
readiness card remains view-model-owned, and the disabled save action exposes the same readiness
detail as its tooltip so missing source names or invalid priorities are visible at the command.
Data Quality now uses a compact freshness strip plus the shared workspace command bar instead of a
duplicate hero. Refresh and quality-check actions stay in `WorkspaceCommandBarControl`, while the
symbol-quality table remains on the shared dense-grid surface with selection-owned drilldown state.
`WorkspaceCommandItem` carries `DisabledReason` separately from `Description`, so "what this command
does" and "why it cannot run right now" no longer share one string; commands that leave it blank
still fall back to `Description` when mapped to `WorkstationCommandModel`. Both command bars surface
that reason on disabled actions — `WorkspaceCommandBarControl` through a tooltip marked
`ShowOnDisabled`, and `WorkstationCommandBarControl` inline beneath the label for primary commands
and through a `ShowOnDisabled` tooltip for overflow commands. Both bars build their overflow
`ContextMenu` in code-behind, so each menu item carries the same tooltip and automation metadata as
the primary buttons. Strategy's `Promote to Paper` and `Open Trading Cockpit` publish state-specific
reasons when no eligible run is selected, rather than repeating their descriptions. Command buttons expose
`AutomationProperties.AutomationId` from the command's stable `Id`, falling back to a normalized
label via `WorkspaceCommandAutomation` only when a command ships without one, so UI automation stays
anchored to identity rather than to display copy.
Activity Log now uses compact action chrome instead of a duplicate hero. Export and clear remain
guarded by view-model state, and disabled-action tooltips explain when retained or visible log
entries are missing before support traces can be exported or cleared.
Order Book now keeps the depth ladder as the first-order screen element: symbol, depth, and
connection controls live in compact action chrome, and the empty ladder state reuses the
view-model-owned order-flow posture instead of static XAML instructions.
Watchlists now use the shared dense table plus inspector pattern instead of repeated cards. The
filtered library stays virtualized through `WorkstationTableInspectorControl` composing
`DenseDataGridControl`, selected-row actions are disabled until a watchlist is selected, and
disabled-action tooltips explain the missing selection at the command surface.
Direct Lending now follows the same focused portfolio workbench pattern: the header card is replaced
by a compact action strip, loan/accrual/cash evidence renders through shared dense tables, the
selected loan owns the inspector rail, and accrual posting fails closed until a retained loan row is
selected and detail loading is idle.
Analysis Export now opens on compact canonical-backend availability instead of an embedded header.
Recent export history renders through `DenseDataGridControl` but remains empty until backend-confirmed
history is connected. Run and preset-save commands fail closed because this desktop screen's
destination, metric, chart, summary, and preset options are not yet represented by the canonical
analysis-export service; disabled-action tooltips state that no export or preset was created.
RunMat Lab is a Strategy workspace tool; its visible page descriptions and code comments use
`Strategy` wording while retaining the existing `RunMat` page tag and automation IDs.
QuantScript run-history handoffs use `CompareInStrategyCommand` for Strategy Runs comparison
routing while preserving the existing button automation ID and run-detail navigation targets.
`StrategyWorkspaceShellPresentationService` owns Strategy shell briefing, workflow, degraded-state,
command, and promotion presentation state. Strategy shell page types, state providers, view models,
page bases, automation IDs, and hero/workflow bindings use canonical `StrategyWorkspace*` and
`Strategy*` names, while `ResearchShell` and `ResearchWorkspace` remain route aliases only.
Promote to Paper opens `Views/StrategyPromotionReviewControl.xaml` in the shell. It evaluates and approves
through the shared `/api/promotion` endpoints (`StrategyPromotionApiClient`), never through an in-process
`PromotionService`. The reviewer confirms each item with its evidence, acknowledges warnings and writes the
rationale; refusal reasons are shown as the server wrote them. An approval the server did not confirm must be
evaluated again before it can be resent.
Strategy shell fallback briefing summaries, deterministic workflow guidance, degraded-state recovery
copy, and promotion notes also use canonical `Strategy` wording while retaining legacy research
DTO/interface names for API compatibility. The desktop briefing client requests the canonical
`/api/workstation/strategy/briefing` route while the shared host still serves the retained research
briefing route as a compatibility alias.
Backfill terminal work opens on compact action chrome instead of a duplicate hero, and the disabled
start command surfaces the view-model readiness detail as its tooltip. Gap-analysis and
per-symbol-progress tables use `DenseDataGridControl`, with table descriptors owned by
`BackfillWorkbenchSectionViewModel` so long-running provider catch-up workflows reuse the shared
dense-table/empty-state surface.
Trading terminal work uses `DenseDataGridControl` for active positions and view-model-owned
selected-position inspector state so paper/live desk review keeps row selection, P&L, mode, and
next-action context in the shared dense table surface. `WorkspaceInspectorHostControl` owns
empty, selected, loading, and error inspector states with caller-supplied automation IDs so
workspace pages can migrate selected-row detail without changing route/page tags. The desktop
Trading hero now treats active live runs as ready only when the shared `ReadyForLiveOperation`
posture is true, so paper-ready evidence cannot present a live desk as operator-ready. When the
shared readiness payload includes `LiveOperationRequirements`, the desktop live-run hero uses the
first non-ready W7 requirement to name and route the missing evidence item, such as governance
sign-off, broker execution reconciliation, rollback/kill-switch, or audit-retention proof, instead
of falling back to a generic readiness review.
The desktop position blotter also stamps the active account-scoped operating context onto
close/upsize action requests when the context resolves to a fund-account GUID, so generated broker
orders evaluate the same account-scoped W7 readiness gate as browser trading actions.
The blotter refreshes every 5 seconds while its page is visible and updates its rows in place.
`PositionBlotterRowKeys` identifies a position from one poll to the next, because `PositionKey`
changes with every broker read. `KeyedCollectionSync` then changes only the rows that differ, so
selection, collapsed groups and scroll position survive a refresh. A position that flips direction
is a new row and is not selected, and a close or upsize clears the selection. A row that a filter
hides is deselected, so an action only ever covers rows the page shows as selected. A timer tick is
dropped while a refresh is in flight. Leaving a docked blotter tab stops the refresh, and returning
to it reads again at once; a close or upsize batch that has started still finishes. When a read
fails, the last rows stay with a notice of when they were read, and close and upsize are disabled
until a read succeeds. A 401 or 403 clears the rows. The page binds one flat list, `DisplayRows`, so its list
virtualizes; do not wrap that list in a `ScrollViewer` or `StackPanel`.
Trading shell fallback and context-handoff copy routes reconciliation and kill-switch handoffs
through Accounting wording while preserving retained `GovernanceShell` target tags for route
compatibility.
Accounting, Portfolio, Reporting, and Settings/Admin cockpit home decisions bind to view-model-owned `WorkspaceQueueItem`
collections through `WorkspaceDecisionQueueControl`, preserving existing page tags while reusing
`WorkspaceTone` queue-card and badge semantics for summary, approval, exception, and delivery
decisions, including primary, secondary, and blocked cockpit actions.

The Security Master edit view labels the `LoanX` and `Clip` identifier kinds and the regulatory
derivatives kinds (`UTI`, `UPI`, `Markit RED entity (RED6)`, `Markit RED pair (RED9)`), and the Strategy
feature module registers the canonical write scope next to the Security Master service.

The desktop passport editor loads the asset-class registry definition and offers a term picker,
a choice list for vocabulary and convention terms, and the shared `SecurityAssetTermFormModel`
pre-check; the free-text field path remains available.

**Scope options (P4 parity, 2026-11-14).** The operating-context page (`Views/FundProfileSelectionPage.xaml`)
has a Scope Options card with entity, fund and fund-account pickers fed by the shared
`GET /api/workstation/scope-options` seam (`WorkstationScopeOptionsDto`), read through
`Services/WorkstationScopeOptionsApiClient`. Picks narrow by the browser scope picker's rule
(`Services/WorkstationScopeOptionsNarrowing`): an entity keeps the funds holding it and the accounts
booked to it or held by those funds, a fund keeps its own accounts, and accounts with no stated
fund or entity are left out of a narrowed list and counted in a note. On a 404 (a host older than
the route) the client falls back to the in-process fund-structure graph and says that list is not
filtered by grants; any other failure, 403 included, leaves the lists empty with a status message
saying why. "Use Scope" selects the matching operating context (account, else fund, else entity)
when the desktop context catalog has one; it does not create contexts or change the scope model.

## Security Master governance controls (2026-11)

The passport editor shows the published version and the server's restatement decision beside
the approval actions. A required restatement still needs review in Reporting when no candidate
packs were returned. A missing decision appears as unavailable. A failed or mismatched receipt
does not clear the working revision. Publication does not restate reports.

- **Desktop honours governed term amendments.** The desktop binds the `SecurityMasterWorkbench` configuration section and calls `AddSecurityMasterGovernanceRequirements`, which registers the shared requirements seam, `IGovernedTermAmendmentPolicy` over it, and the startup guard that refuses a configuration contradicting the governance profile ahead of the shell. When governed term amendments are required (`RequireGovernedTermAmendments` on, `GovernanceProfile` set to `Institutional`, or a production composition of the desktop's own service collection; once Institutional, the desktop stays Institutional until it restarts), `SecurityMasterEditViewModel` refuses a direct amendment with the shared guidance instead of bypassing the gate the web API enforces. The service enforces the requirement too, and the editor reports that refusal, so a desktop composed without the policy still cannot write directly.
- **Desktop honours governed creation.** The create form and the bulk import go through `ISecurityMasterCreationGate`, which the same registration composes. Under the Institutional profile the desktop composes no workbench command service, so both refuse a new security with `GovernedCreationRequired` and name the browser route that stages a draft. If a host composes one, the draft is staged and shown as awaiting approval; `SaveCompleted` is raised only for a security that exists.
- **Historical identifier window proposal.** The passport editor (`SecurityPassportEditorViewModel.HistoricalWindow.cs`, an expander in `SecurityPassportEditorView.xaml`) mirrors the browser's "Propose historical identifier" form. It pre-checks with the server's `SecurityMasterHistoricalIdentifierWindow.Validate`, posts through `IWorkstationSecurityMasterApiClient.ProposeHistoricalIdentifierWindowAsync` with dates pinned to UTC midnight and no client actor, and stages the Draft that the existing Submit, Approve and Publish commands govern. A new proposal waits while another revision is in progress; window inputs count as unsaved work. `SecurityPassportEditorViewModelTests` (Windows) covers staging, the shared rules and a refused proposal.
- **Trading readiness.** `SecurityMasterViewModel` shows the server's `TradingParametersStatus` and `TradingParametersComplete`. It has no rule of its own about which parameters a class needs, so a warrant or commodity contract without a multiplier is incomplete on the desktop as in the browser. Until the trust snapshot loads, it says readiness is not confirmed.

See the [Security Master extensibility review](../../docs/architecture/security-master-extensibility-review.md) (D5–D8) for status and open decisions.

**Event-handler failures.** `async void` handlers that do not carry their own whole-body
try/catch run their bodies through `AsyncHandlerGuard`: a
failure is logged and shown as a notification (at most one per handler per minute), cancellation is
ignored, and fatal runtime exceptions still propagate. **Blocking calls.**
`FeatureCapabilityGateService.SetEnabledAsync` applies an override in memory and persists it off the
UI thread; `WorkspaceService` writes the workspace file and reads and saves state tokens outside
its state gate, and preloads the workspace file before taking it. A preload that failed, or that
was read before a change made in the meantime, is not applied: the load then reads behind the
persistence gate, under the state gate, so a reload cannot roll back a concurrent change. **Live data routes.** Order book, ticker strip, quote float, live data
viewer and corporate-action recording call routes built from `UiApiRoutes`;
`DesktopClientRouteContractTests` fails on any desktop `/api/` literal the server does not map; its
known-exception list is empty. Archive Health calculates its status locally from the configured data
root and makes no server request, because the host maps no archive health route.

## One refresh control, plain shell copy (2026-11)

The shell Refresh button and F5 are the one refresh control. Both reload the active page in place,
with no extra Back entry: `PageRefreshResolver` finds the page's refresh command through
`IPageRefreshTarget`, or by convention a public `RefreshCommand` on the view model, and executes
it. Workspace shell pages are refresh targets that also reload their docked panes, and every
visible split pane reloads with the active one. A page with no refresh command falls back to
re-navigation. A view model whose refresh does more than re-read (for example plugin loading)
implements `IPageRefreshOptOut`. Pages no longer carry a "Refresh" button bound to their main
refresh command; a "Retry" button appears only in an error state. Sub-panel reload buttons
("Refresh Statements", "Refresh Queue" and similar) are unchanged.

Each of the seven workspace shells states one plain description and one title, held once in
`Copy/WorkspaceCopyCatalog.cs`. The empty operating scope reads "All authorized scopes" where the
page still shows everything the operator may see, and "No scope selected" where the page shows
nothing until a scope is chosen (`WorkspaceCopyCatalog.Scope`). The position blotter shows the
market value the execution source reports, and labels the cost column "Avg cost".

## Prior-period comparisons and NAV trend (2026-11)

The desktop shows the browser's Phase E comparisons from the same shared contracts.
`ViewModels/Comparisons/PeriodComparisonSectionViewModel` loads a `PeriodComparisonDto` from a
delegate and renders it through `PeriodComparisonProjection` (in `Meridian.Ui.Services`), with
`Controls/PeriodComparisonPanel.xaml`: the windows compared, the table with material variances
flagged, why it is empty, a retry after a failure, and the notes.
- Fund Operations → Portfolio: NAV against a prior date (`NavBaselineDate`, empty means the end of
  last month) and `NavTrendSectionViewModel` with `Controls/NavTrendPanel.xaml` (NAV and
  long/short/gross exposure at the last 12 month-ends, with a table). Both read
  `FundOperationsWorkspaceReadService` in process.
- Run Risk: the run's last month against the month before (`AttributionComparison`).
- Run Cash Flow: "Vs end of last month" loads the portfolio cash ladder comparison over the API
  (`PeriodComparisonApiClient`), because its providers are composed only in the host.

## Security Master review queues (2026-11-25)

The Security Master page's "Review queues" card gives the desktop the browser's three review
queues, read through `SecurityMasterReviewQueueApiClient` and labelled through
`SecurityMasterReviewQueuePresentation` (both in `Meridian.Ui.Services`). The desktop keeps no queue
state of its own.

- **Pending revisions** (`ViewModels/SecurityMaster/SecurityMasterReviewInboxViewModel`): drafts,
  submitted and approved revisions, oldest first. Open loads the revision into the passport editor,
  including a proposed security that has no record yet, which is submitted, approved and published there;
  Discard is offered only for states the server will discard.
- **Held amendments** (`SecurityMasterHeldAmendmentsViewModel`): amendments held by source
  precedence, with Discard and Open security.
- **Exception queue** (`SecurityMasterExceptionQueueViewModel`): open cases with SLA breach and age,
  Sync, and Assign. The assignee defaults to the signed-in operator when one is known.

Before a decision the editor (`SecurityPassportEditorViewModel.Review.cs`) creates impact evidence, whose
receipt goes with the approval, and shows when a correction stops applying (ADR-034). Approve and Publish
stay disabled until the reviewer confirms having seen that date.

`SecurityPassportEditorViewModel` gains `DiscardRevisionCommand`, shows the 409
`field-already-staged` refusal through `SecurityMasterWorkbenchFailure` instead of a generic error,
and adopts the `pendingRevisionId` that a "Use B" conflict resolution returns, so the staged draft
opens in the editor rather than the conflict reading as resolved.

The desktop daily mark-to-market composition (`AccountingFeatureModule`) passes the registered
`ISecurityResolver` to `LedgerMarkToMarketCarryingValueSource`, as the browser host does, so a holding
renamed since its legacy ticker-keyed postings keeps that balance in its carrying value.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-WPF -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-RETAIN-001` | Dependency-aware market-data retention and sealed research working sets |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W9-GOV-008` | Route-level authorization, fail-closed tenancy, and hash-chained accounting audit |
| `W4-RECON-001` | Portfolio ledger reconciliation readiness |
| `W4-RPT-001` | Governed report pack readiness |
| `W5-ACCT-001` | Accounting records and operational evidence |
| `W5-MASSET-001` | Multi-asset operational coverage proof lane |
| `W8-WPF-PARITY-001` | WPF desktop workstation reactivation and web-UI parity |
| `W10-MARK-001` | Fail-closed stale-mark policy and mark-age surfacing |
| `W10-RECON-001` | Durable break lineage identity and run-over-run break diff |
| `W10-PROV-001` | Ledger-amount evidence subject and shared proof drawer |
| `W10-RECON-002` | Break clustering and bulk-resolution activation |
| `W10-JRNL-001` | Durable recurring journal schedules and draft runner |
| `W10-TAX-001` | Tax character, wash-sale, and lot-relief operator surface |
| `W10-SEAM-001` | Unified close-readiness projection behind one shared contract |
| `W10-RECON-003` | Unified tolerance model and what-if replay workbench |
| `W10-RECON-004` | Operator-taught match rules with promotion gate |
| `W10-PERF-001` | Portfolio and investor return measurement |
| `W10-CONSOL-001` | Intercompany elimination on consolidated ledger views |
| `W12-ENTITY-001` | Effective entity lifecycle and audited book-control migration |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-WPF -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```powershell
dotnet test tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true --logger "console;verbosity=normal"
dotnet test tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj --filter "FullyQualifiedName~AppServiceRegistrationTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true /p:NodeReuse=false
```

## Change rules

Keep WPF views declarative and move loading, disabled, preview, empty-state, and status-copy
behavior into view models. Do not duplicate product logic that belongs in shared UI services.
When telemetry, latency, order-flow, or preview data is unavailable, show an explicit unmeasured or
unavailable state rather than seeded sample numbers or plausible-looking derived metrics.
Use `Controls/EmptyStatePanel` for reusable missing-data states; it supports title, explanation, severity, and up to two actions for provider setup, import, selection, freshness, reconciliation, reporting, and fixture-data recovery paths.

### Intercompany journal drafts, counterpart picking and confirmation close policy

The Balance confirmation tab includes the book's confirmation close policy (ADR-032) through
`IntercompanyBalanceConfirmationWorkspace.ClosePolicy`: choose the findings that block close, propose with a reason,
and approve, reject or disable. The close-readiness advisory text points to the separate `intercompany-confirmation`
requirement when a policy applies.

## Related docs

- `docs/status/wpf-screen-development-tracker.md` - generated WPF screen Gantt chart and automated per-screen TODO checklist derived from the shell registry, desktop screenshot index, and WPF test references.
- `docs/screenshots/desktop/README.md` - maintained desktop screenshot evidence index consumed by the generated screen tracker.
- `src/Meridian.Ui.Shared/README.md`
- `docs/development/wpf-implementation-notes.md`
- `docs/reference/accounting-report-packs.md`
- `docs/operators/governed-reporting-operations.md`
- `docs/source/generated/source-module-index.md`

### Factor paydown review (W10-LOT-002)

Accounting Configure includes a modular factor-paydown review over the governed HTTP preparation
and draft-intake routes. Operators supply the factor observation, exact retained evidence identities
and chart paths; the server derives lots, principal, basis relief and realized amounts. Any input,
book/fund refresh or navigation invalidates the preview and explicit confirmation. Draft intake binds
the reviewed preparation fingerprint and retains the real workbench draft with immutable asset context.
The factor-paydown panel alone reloads retained drafts and submits the exact selected server version
through authenticated HTTP. Existing desktop-local journal workbench records remain available in their
original lane. The server draft can be selected and submitted for review; its lines and context cannot be edited through the
manual editor. Generic journal approval, posting and corrections remain blocked. The factor panel
loads versioned server authorization before offering independent approval or atomic asset posting;
missing or older capability responses leave those actions read-only. It displays retained approval
bytes and their verified digest, independent reviewer, exact retry command/version, and actual
canonical posting receipt. A server-retained pending post command is replayed unchanged for recovery. Refusals remain visible and uncertain draft requests
instruct the operator to inspect retained history before retrying. Windows runtime proof is required
before claiming live desktop acceptance.

### Posted amount proof (W10-PROV-001)

The Posted Ledger page reads the selected period's posted journal lines alongside its trial balance.
Debit and credit buttons use immutable journal/line/side IDs and exact fund/book/period scope to
request `EvidencePacketDto.LedgerAmount`. `LedgerAmountProofDrawerViewModel` renders the same status,
retained identity, source digest, and warnings as the browser. It opens only the selected retained
vault manifest through the authenticated client and checks its returned subject and scope.
Selection, scope, refresh, navigation, and dismissal invalidate pending proof reads. Missing or
stale source support requires review; ambiguous and foreign evidence is blocked. Trial-balance
aggregates and simulated strategy-run amounts are not activated by this first slice.

Accounting bases come from the union of posted journal and trial-balance responses, regardless
of arrival order. An open period's GAAP-only journal remains selectable when its summary is not
available. Later responses preserve an available basis selection; book and period changes reset
that selection. Replacing projected journal rows closes their proof drawer before clearing the
rows and invalidates any pending evidence read. `PostedLedgerBasisArrivalTests` covers delayed
summary/journal arrivals, missing summaries, basis preservation, scope resets, and loaded or
pending proof invalidation.

Acceptance and commands: [W10 posted amount provenance](../../docs/testing/w10-amount-provenance.md).

### Posted-ledger account postings

`PostedLedgerViewModel.SelectedTrialBalanceRow` loads the selected account's postings for the
period into `AccountPostings` through `ILedgerReportsApiClient.GetAccountRunningBalanceAsync`,
the same shared running-balance route the browser workstation uses. A response for a row or period
that is no longer selected is discarded, and reloading the trial balance clears the selection.
The request carries the selected row's symbol, financial account and dimension set, so the postings
and ending balance are those of that row only.

Fund Ledger, the trading workspace capital panel and the accounting workspace queue show financing
as "Unavailable" when the shared summary reports it as `null` (any contributing run's financing
coverage is unavailable), rather than a measured-looking $0.

## Security Master change history (PR #3757)

The History grid on `SecurityMasterPage` adds Valid from and Valid to columns. `Models/SecurityMasterChangeHistoryRow`
wraps the shared change-history item and formats valid time: an end date, "open", or "superseded by vN";
entries with no valid time show a dash. Tests: `Models/SecurityMasterChangeHistoryRowTests`.
