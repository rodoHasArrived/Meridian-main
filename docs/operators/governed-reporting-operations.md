# Governed Reporting Operations

**Status:** active
**Owner:** Accounting / Fund Operations
**Reviewed:** 2026-12-28

This runbook is the production operator procedure for certified reporting runs, hard-close evidence,
immutable reporting state, schedules, access grants, and secure delivery. Contract fields and wire
formats are defined in [Governed Accounting Reporting](../reference/accounting-report-packs.md).

## Scope

- production persistence and authoritative-source prerequisites
- preflight checks for run certification, governance, and distribution
- recovery of a hard close whose reporting evidence handoff is pending
- restart and corruption recovery across PostgreSQL, auxiliary reporting state, statement
  workflows, and the canonical reconciliation queue
- HTTP relay, receipt, access-grant, and secret-handling procedures

This runbook does not make legacy report-pack mutation routes authoritative. Those routes remain
retired, and fixture or caller-supplied rows are not a production recovery mechanism.

## Frozen general-ledger interchange export

The Reporting export surface can download
`GET /api/ledger/books/{ledgerBookId}/periods/{periodId}/exports/general-ledger`. The authorized
download captures one ledger population and returns CSV, XLSX and Parquet journal detail together
with an agreement/evidence manifest and symbol P&L evidence. Amounts preserve decimal precision;
the neutral `general-ledger.v1` layout claims no accounting-vendor import compatibility. Another
Meridian book can import the CSV as governed drafts through [Journal File Import](./journal-file-import.md).
The response exposes its snapshot hash for verification. Missing historical lot or approved mark
evidence remains unavailable in symbol P&L rather than becoming a zero profit.

The session needs ledger-report read authority and `ExportData`, plus retained tenant/company
ownership of the exact book. Read access alone does not permit downloading this package.

The ZIP contains `general-ledger.v1.csv`, `.xlsx` and `.parquet`, `account-summary.v1.csv` and
`.parquet`, `symbol-pnl.v1.csv` and `.json`,
and `manifest.json`. XLSX amount cells are text so Excel cannot round away decimal digits; CSV
neutralizes formula-looking source text. Check the manifest's row count, debit/credit totals,
variance, currency-evidence gaps, and artifact hashes. The account summary totals each account's
debits, credits and net for the period from the same journal lines; it is period activity, not an opening or
closing balance. A balanced journal export alone does not
prove complete broker coverage, valuation or tax results.

Unrealized P&L requires an Account-node ledger book, canonical historical open quantity and basis,
dated Security Master identity, and an independently approved close-price snapshot for that exact
account/book/period-end date. The supported calculation uses long unit Equity positions, per-unit
marks and the book's currency throughout; other assets, multipliers and FX conversions remain
unavailable. Security Master view/modify permission is required to read the marks. Without a pinned
`closePriceSnapshotId`, the newest close revision must be approved; an unapproved correction does
not authorize fallback to an older approval.

Historical quantities and basis come from immutable lot mutation snapshots captured with the
journals. Missing or discontinuous history and a carrying balance that cannot be explained by
canonical cost basis produce blockers. Posted valuation adjustments without a supported bridge
can therefore block this calculation even when a current price exists. Review the row's reason;
do not replace missing values with zero or current holdings. Source-backed dividend receivables
and loan subledgers keep their distinct roles, and inventory coverage failures apply to their
financial account and symbol. Treating a position as closed requires retained canonical closure
evidence; a supported open position can have zero unrealized P&L when its mark equals basis.
Realized results labelled `AvailableForRetainedDisposals` cover the cited disposal
journals and their retained lot relief; they do not declare tax finality or all-trade completeness.

This read-only interchange package is distinct from governed financial-statement release. Retain
the downloaded package when later journals, mappings or price selections may change; each new
download captures its own declared source population. Existing release and approval controls remain
required for certified delivery.

## Execution context and access

Start the intended host and establish the PowerShell 7 `$operatorSession` and `$meridianBaseUrl`
using [authenticated preflight](preflight-checklist.md#authenticated-evidence-collection). For an
installed release, use the existing supervisor-managed loopback URL. Run API checks in the second
terminal while that host remains running; repository-root context is needed only for source-host
commands. The session must carry the intended company/tenant and Reporting group membership.
An API key alone cannot supply workstation tenant scope.

The Reporting workspace read requires `ViewReporting` or `AdminMaintenance`; run readiness
requires `ManageReporting` or `AdminMaintenance`. The distribution transport catalog requires
`ViewReporting`, and queueing delivery requires `DeliverReporting`. Certification, approval,
release, and recipient scope have their own governance checks; passing one read does not authorize
the remaining actions.

These initial checks are read-only:

```powershell
$reportingWorkspace = Invoke-RestMethod "$meridianBaseUrl/api/workstation/reporting" `
    -WebSession $operatorSession -ErrorAction Stop
$reportingWorkspace.deploymentCapability
Invoke-RestMethod "$meridianBaseUrl/api/fund-structure/reporting/distribution/transports" `
    -WebSession $operatorSession -ErrorAction Stop
```

Require HTTP `200` and inspect capability/transport fields as described below. For `401`, restore
the operator session; for `403`, correct permission or scope through account governance; for `503`,
preserve the component blockers and restore their dependencies. Do not substitute local files or
create a new reporting run to bypass a deployment failure.

## Reporting capability gate

`GET /api/workstation/reporting` is the independent Reporting workspace capability. It returns a
typed `WorkstationReportingPayload`; it does not reuse an Accounting payload or a fixture fallback.
The route returns `503 Service Unavailable` unless the deployment capability proves every component
below:

- PostgreSQL reporting governance and its maker-checker coordinator
- the exact PostgreSQL accounting-period consistency gate shared by Final release and governed reopen
- PostgreSQL artifact bytes, catalog, access audit, and artifact vault
- PostgreSQL close/reconciliation evidence and its immutable database controls
- one integrity-verified reconciliation queue shared by statement casework, Operations Continuity,
  hard close, and Final certification
- PostgreSQL certified run manifests and run audit
- PostgreSQL reporting schedules
- running server-owned schedule and secure-delivery workers with valid worker options
- PostgreSQL access grants, delivery jobs, and retained receipts
- atomic PostgreSQL grant-use and download-receipt accounting for every released package artifact
- an exact-scope recipient destination directory
- the canonical client PDF/XLSX renderer, deterministic certified-artifact producer, and durable
  checkpoint-bound ledger presentation source
- a complete reporting schema probe plus the current process's successful checksummed-migration
  receipt
- an exact application/schema compatibility marker for migration
  `012_reporting_access_grant_artifact_consumption.sql`; a missing or mismatched marker blocks
  delivery
- successful ledger, fund-account, and fund-structure migration receipts for the authoritative
  source graph

The same capability is exposed in a successful Reporting payload as `deploymentCapability`,
including a top-level durable-reconciliation-evidence signal. The schema probe verifies required
tables, immutable-control trigger bindings, operational columns, the checksummed migration-ledger
key, and immediate predicate-compatible unique/idempotency keys. Local file run, schedule,
custom-template, and starter-kit stores are development compatibility only and deliberately leave
this gate blocked. Legacy file workflow and delivery-history repositories are never registered by
the default host composition and are accepted only when an explicit compatibility caller supplies
them. Do not infer
Reporting availability from Accounting workspace health, a configured connection string alone, a
rendered preview, or the presence of retained JSON files.

## Production prerequisites

Before enabling governed reporting, confirm all of the following:

1. Authentication supplies a server-resolved actor, tenant, company, permission set, and reporting
   group membership. Do not use a client-supplied actor or global override to repair access.
2. `MERIDIAN_LEDGER_CONNECTION_STRING` enables the durable ledger, accounting-period, book,
   tenancy, and hard-close source graph. Configure `MERIDIAN_LEDGER_SCHEMA` when it is not `ledger`.
3. `MERIDIAN_REPORTING_CONNECTION_STRING` points to the production reporting database, or its
   documented fallback to the ledger connection is intentional. Configure
   `MERIDIAN_REPORTING_SCHEMA` when it is not `reporting`.
4. An authenticated `GET /api/workstation/reporting` returns `200` with
   `deploymentCapability.isReady = true`. Preserve its component summaries with deployment
   evidence. A `503` is a deployment blocker, not an empty Reporting workspace.
5. The resolved `DataRoot` is durable and backed up for the authoritative reconciliation files and
   queue snapshot/sidecars. Production statement workflows use PostgreSQL document mappings,
   revisions, and artifact blobs; their process runtime workspace is disposable cache. Include
   local Reporting and statement directories only when the environment explicitly uses their
   development compatibility authority. Follow the [recovery inventory](#backup-and-recovery).
6. Production does not run fixture or in-memory governance, or file-backed run, schedule,
   custom-template, starter-kit, workflow, or delivery compatibility stores, in place of the
   durable ledger, fund-structure, reporting, and fund-account dependencies.
7. If external notification is enabled, all relay, recipient-directory, external-access, receipt
   HMAC, and delivery-grant HMAC settings pass the
   [HTTP relay contract](../reference/accounting-report-packs.md#http-relay-contract).

Production service registration fails when neither `MERIDIAN_REPORTING_CONNECTION_STRING` nor its
documented ledger fallback is configured. With a database configured, the host applies checksummed
Reporting migrations under a schema-scoped advisory lock before it starts the HTTP listener or
constructs hosted workers. Startup also discards process cache and integrity-reloads the canonical
reconciliation queue before accepting Reporting work. An unreachable database, migration failure,
checksum mismatch, or corrupt queue snapshot fails
startup; do not bypass the migration ledger or edit an applied migration.

### Migration 012 application-version barrier

Migration `012_reporting_access_grant_artifact_consumption.sql` changes the access-grant
consumption write contract. It is not safe for DB-first rolling deployment while any pre-012
process can exchange or consume reporting grants. The database's retained `NULL`-to-`NULL`
consumption fence rejects a pre-012 use-count update instead of losing artifact identity, and the
insert fence rejects a new grant that omits tracked artifact state. Those failures are safety
stops—not mixed-version compatibility. Migration `012` also replaces the pre-012 access-grant
trigger name with a versioned trigger, so the pre-012 deployment probe reports the upgraded schema
as incomplete instead of returning a legacy green readiness result.

Use this sequence:

1. Stop new reporting delivery and drain active delivery work to an operator-reviewed boundary.
2. Drain and stop every pre-012 host. Confirm no prior binary can reach the reporting database.
3. Start one 012-aware host and let its checksummed migration runner apply `012`; do not apply the
   SQL manually or in advance of the binary cutover.
4. Confirm `/api/workstation/reporting` reports both `application-schema-compatibility` and
   `delivery` ready. The compatibility component verifies the exact migration filename/checksum
   pair and its consumed-artifact column, trigger, and constraint shape.
5. Start the remaining 012-aware hosts, then resume delivery with a controlled released-package
   canary.

If cutover fails after `012` is applied, keep delivery stopped. Do not restart a pre-012 binary
against the upgraded schema. Deploy a corrected 012-aware binary or execute the approved
coordinated database restore procedure.

After migrations succeed, a missing recipient binding, client-document dependency, schema-probe
requirement, or other noncanonical authority leaves the production reporting lifecycle
`Required/NotReady`. Reporting reads and mutations, including run creation and schedule commands,
return `503`; the host does not fall back to file authority. Local/development can start on file
run/schedule compatibility stores with a `Degraded` reporting lifecycle, but the same authoritative
Reporting routes stay blocked until every deployment component is ready.

## Preflight

Use an authenticated operator in the intended tenant and company scope.

1. Open the Reporting workspace and confirm the canonical run-detail surface loads without fixture
   banners or service-unavailable state.
2. Evaluate `POST /api/fund-structure/reporting/runs/readiness` for the exact template, fund, book,
   period, as-of date, basis, currency, consolidation, output, and finality to be used. Preserve the
   returned blocking reasons and evidence references with the deployment evidence.
3. Confirm Draft and Final eligibility separately. A Draft-ready result is not proof that a Final
   report can be certified or released.
4. For Final, verify the period is `HardClosed`, the exact close/reconciliation receipt is retained,
   the evidence appendix is selected, the presentation currency needs no unavailable FX source,
   and the exact fund/book/period/as-of source contains ledger rows.
5. Read `/api/fund-structure/reporting/distribution/transports`. Treat `isInfrastructureReady`,
   `isReady`, and the disabled reason codes as the transport truth; do not infer availability from
   a retained delivery-mode label.
6. If external delivery is enabled, use an approved released canary package and controlled recipient
   binding. Confirm one durable job, a non-secret grant record, relay acceptance with a bounded
   provider message id, and an authenticated terminal receipt. Do not paste the one-time link into
   logs, tickets, screenshots, or retained notes.

## Explain retained investment-income movements

Open **Explain investment-income movement** from the Reporting run or governed run detail. Choose the baseline
explicitly, then select the retained grid and income measure shared by both runs. Candidate labels
distinguish originally published and restated published results using governed release receipts;
there is no automatic substitution of the latest run for the selected baseline.

Review period, population, accounting basis, currency, and book differences before reading the
movement bridge. Journal contributions open the exact retained journal lines. Population changes
require evidence of exclusion by the opposite run's scope. A retained metric/filter definition
change opens both definitions and the quantified effect on continuing unchanged journal lines;
it does not represent a separate human methodology approval. Unsupported changes remain visible,
including offsetting positive and negative amounts with a zero net residual. An incompatible
comparison cannot appear reconciled.
Displayed comparison amounts preserve all retained decimal digits, including large balances and
very small nonzero residuals.

The comparison link identifies an immutable retained artifact. Reopening it or a contribution uses
the saved manifests, explanations, and support, even after source data changes. Access requires
current authorization for both retained report scopes. The shared API is:

- `GET /api/fund-structure/reporting/comparisons/candidates`
- `POST /api/fund-structure/reporting/comparisons` with `baselineRunId`, `currentRunId`, `gridId`, and `metricColumn`
- `GET /api/fund-structure/reporting/comparisons/{comparisonId}`
- `GET /api/fund-structure/reporting/comparisons/{comparisonId}/contributions/{contributionId}`

Formula, Top-N, and cross-tab measures without an additive retained mapping stay unexplained.
New or removed journal lines under a changed methodology also remain unexplained until their
combined effect can be supported separately. A zero residual is insufficient when any unsupported
line, rendered cell, missing parameter, or compatibility blocker remains.

## Explain a financial statement movement

Choose two retained **financial statement control packs**. Select the original and replacement
explicitly for a revision, or choose earlier and later non-overlapping periods. A revision needs
the same cutoff. The book, population, basis, currency and control method must agree. Use
`GET /api/fund-structure/reporting/movements/candidates` to find authorized runs. Request
`GET /api/fund-structure/reporting/movements/measures?baselineRunId=…&currentRunId=…` for
account, income, balance sheet, cash flow and partners’ capital measures common to both runs.
Book net assets equal ending assets less liabilities. This measure covers the retained book
population and does not estimate market prices or investor unit values.

Send the selected `baselineRunId`, `currentRunId`, `statement`, `rowKey` and `measure` to
`POST /api/fund-structure/reporting/movements`. Amounts are exact decimal strings. For compatible
inputs, baseline plus explained movement plus residual equals current. A period contribution
shows activity entering or leaving the reporting window. Reclassifications, adjustments and
FX revaluations are separate. Changed FX treatment uses the two retained control elections.
A changed posting under one journal identity needs review even if its net effect is zero.
An incompatible pair has no monetary movement. Preserve the returned comparison ID to reopen
`GET /api/fund-structure/reporting/movements/{comparisonId}`. Use
`GET /api/fund-structure/reporting/movements/{comparisonId}/contributions/{contributionId}`
to verify exact lines, including prior-period postings, original currency detail and evidence IDs.
Both saved access policies apply on every read. Support comes from the frozen journals.

## Trace correction dependencies

Send a retained `runId` and a `source` with `kind` and `id` to
`POST /api/fund-structure/reporting/impact/dependencies`. Use `Journal` or `Line` with a canonical
GUID, `FinancialTransaction` with the stable economic ID, `ClassificationRule` with a versioned ID,
or `Security`, `Lot`, `Evidence` or `ReconciliationCase` with the recorded identity. The selected
run fixes fund, book, tenant and company. Every other retained run must pass its own access policy.

**Exact** means the source was in the retained population. **Potential** means a related lot or case
needs investigation. **Unverified** means the available evidence cannot safely exclude that run.
An empty result never establishes that no exposure exists. Follow versioned journal and amount
references into reconciliation, disposal schedules, book net assets, investor allocations and
released artifact hashes. Legacy security matches are listed separately for book verification.

Reporting migration 015 creates the derived `reporting_financial_dependencies` table. Discovery
verifies snapshot identity, checksums and membership counts. A damaged or unavailable index
falls back to replay of visible retained reports. An operator with reporting management authority
can issue the same request to `POST /api/fund-structure/reporting/impact/dependencies/rebuild`
to repopulate every visible snapshot in that book. Rerunning is safe. Preserve all original
snapshots and evidence during recovery. The cache can be regenerated from those sources.

## Preview a correction

Select a retained financial statement control pack that contains the complete original journal
in the selected period. Reporting managers and approvers can send `runId`, `journalEntryId`,
`operation`, `proposedAmount` and `reason` to `POST /api/fund-structure/reporting/impact/simulations`.
Use a canonical decimal string in functional currency. `Reverse` takes a null amount.
`ReplaceAmount` replaces one native debit and credit pair. `SalePrice` takes a unit sale price,
`ShortCoverCost` a total functional cover cost and `Amortization` a single positive premium
or discount movement. Keep the simulation ID to reopen the retained inputs and result via
`GET /api/fund-structure/reporting/impact/simulations/{simulationId}`.

The preview posts inverses and replacement entries to an isolated ledger. It reproduces account
balances, the accounting equation, cash, income, book net assets and partners’ capital. A simple
acquisition can flow into a uniquely matched partial disposal when its retained security, quantity,
unit cost, acquired date and selection order reproduce. Confirm later lot activity separately.
Foreign-currency reversals retain the original rates. Foreign replacements, ambiguous matches,
pooled basis, wash-sale deferrals, new pricing and projected future yield schedules require
specialist review. **Unmodeled** means no supported estimate was produced for that component.

**Stale** means a selected source, period, visible dependency population or release changed.
**Unverified** means current certification authority was unavailable. Refresh the preview before
using it for a decision. A preview writes only retained analysis and the rebuildable dependency
cache. It never posts or approves a correction, reopens a period or releases a report.

## Review affected publications and restatements

A reporting manager can open a review for a retained preview. Use a stable correction reference
from the adjustment workflow, name an owner and describe the required action. Registration
discovers the latest affected release of each accessible series. It checks the original source,
release manifest, scope and permissions before writing any review. Review the discovery gaps as
well. A report outside the caller's access requires a separately authorized review.

1. Submit `simulationId`, `correctionReference`, `owner` and `requiredAction` to
   `POST /api/fund-structure/reporting/impact/register`. An exact retry reuses the original receipt.
2. Read `GET /api/fund-structure/reporting/impact/register/{runId}`. Each history retains its
   publication revision, original artifact hashes, journal, proposal, actor, note, evidence and
   predecessor hash. Use the actions offered for the latest version.
3. Submit `runId` of the **affected publication**, `impactId`, `expectedVersion`, `decision`
   and `note` to `POST /api/fund-structure/reporting/impact/register/decisions`.
   Use `Confirm`, then `Remediate`. Correct the ledger through the normal approval workflow,
   obtain any required close authority and prepare an approved replacement report.
4. Use `SubmitReview` with `replacementRunId` for the approved next revision. An independent
   approver checks that exact snapshot and can `Complete` or `Return` it. Completion permits
   the ordinary release authority to proceed if every other release check also passes.
5. When a current preview fully models this exact publication, the maker may instead use
   `SubmitDisposition` from Potential or Confirmed. The server applies the configured scope,
   template and currency policy. Every changed measure needs a matching threshold, with the
   statement as grid ID and the exact label as column. Missing thresholds, uncertain effects,
   an undefined relative change or a stale preview require investigation. An independent
   reviewer must `Document` the disposition or `Return` it for further action.

On a concurrent update, reload the register before retrying. If the evidence, checkpoint,
replacement or materiality policy changed, use `Reassess` with the retained `simulationId`
for the same original journal and source run. This opens a new potential-impact revision
and clears obsolete review approvals. A superseded publication retains its full history.
Repeated restatements advance one revision at a time.

Apply reporting migration `016_reporting_financial_impact_register.sql` before enabling this
workflow. Check the readiness result for governance, including the impact table, key,
scope policy and append-only trigger. If the policy is missing or row-level security was
disabled during a restore, the probe reports the impact table as unavailable and release stops. Restore the **entire** history alongside its original governance, artifact
and preview evidence after failure. A missing, damaged or unresolved register must be
investigated before releasing a replacement. Never clear reviews to bypass the release gate.

Run reporting with a PostgreSQL role that has neither superuser privileges nor `BYPASSRLS`.
Migrations 015 and 016 enforce row-level security even for the table owner. The repository
binds the tenant and company for dependency lookups, or the tenant and report series for
impact reviews, within each transaction. An unbound transaction sees no rows. Keep the
application authorization and scope checks in place. Only the trusted reporting service
should have access to its database credentials or be allowed to set this context.

## Follow a change in the workstation

1. Open a governed financial statement control pack in Reporting. Expand **Explain financial
   statement movements**. The open run is current. Choose a specific baseline publication,
   statement and measure available in both retained packs. A missing measure cannot be treated
   as zero. Review the input checks and residual, including any offsetting unsupported lines.
2. The waterfall and table show the exact signed amounts. Select **Inspect lines** for
   the journal, posting policy, currency, retained source and valuation references.
   Save the **Reopen this retained bridge** link to reproduce the same comparison later.
   **Trace a financial source across reporting periods** also accepts a source transaction,
   rule revision, case, journal, security, lot or other retained ID. Use the original ID and
   preserve its case. A classification rule revision takes the form `<rule-guid>@<revision>`.
3. Open the posted journal. Expand **Preview a correction and trace affected reports** and
   choose a retained pack from the original period. Enter the proposal and reason. Inspect
   original, reversing and replacement lines, modeled effects, limitations and close actions.
   Save the preview ID shown under **Retained preview and source versions**. Editing the
   proposal clears its displayed result. A new preview is required for changed inputs.
4. A reporting manager can expand **Register affected publications for review** and submit
   a correction reference, owner and required action. Follow an affected publication into
   **Correction and restatement register**. Inspect the retained simulation, decision history
   and original publication before recording an authorized action. The governed download
   link retrieves exact released bytes. Table exports are working analyses.
5. Refresh the register after a concurrent action or when another operator has completed
   review. Complete and release each replacement in its governed report workflow.

### Verify a registered correction before release

For a corrected publication, keep the original approved journal in the ledger. Post
the full approved reversal and any replacement against that journal in its original
period under the applicable posting and reopening controls. A governed rebook can
carry both sets of lines in one entry. Its cash-flow evidence distinguishes the
inverse from the replacement. A net difference alone cannot prove the correction.

Capture a new certified report **after** posting and select the approved replacement
for the affected publication. At submission, independent completion and release,
Meridian replays the saved preview and the retained populations. It checks source
journal IDs, approval, period, policy, split lines, dimensions and currency. It also
replays the replacement without the selected corrections to measure their effect.
The retained proof names the posted journals and binds both populations and the
financial effect to the review. A new checkpoint, changed approval or correction to
a similar journal cannot substitute for that proof.

If replay fails, check the exact preview, affected publication, journal lineage and
approved replacement. Restore missing retained artifacts before retrying. Reassess
a changed proposal and obtain fresh review. An older completion without a reproducible
proof needs reassessment before a pending release. A simulation with unresolved lot
or fiscal-close effects cannot establish a completed correction. Keep the item open
until its accounting treatment can be verified. The separate documented disposition
path requires an applicable materiality policy and independent review.

## Canonical statement-to-delivery handoff

The [Statement Reconciliation Report](./statement-reconciliation-report-operations.md) is the
authoritative intake adapter into Meridian's existing casework and close spine. Its JSON/CSV output
is reconciliation support evidence, not a governed Reporting run. Keep the full chain on these
existing authorities:

1. Before retaining input, the server verifies the active fund account and statement source, fund
   tenancy, one primary ledger book, one exact matching open accounting period, and its period-end
   as-of date. Missing, ambiguous, closed, or mismatched scope fails closed.
2. The coordinator retains the statement, committed import, and Evidence Vault lineage. The
   `IStatementReconciliationIntakeAuthority` then starts or reuses the one non-closed Operations
   Continuity workflow for the exact fund-account, ledger-book, and accounting-period scope,
   attaches stable statement evidence, and publishes every source break/case obligation into the
   canonical reconciliation queue.
3. Governed queue commands remain the casework authority. Terminal dispositions synchronize back to
   the statement-owned break/case and append the same evidence to Operations Continuity without
   advancing posting, approval, or close gates. The statement workflow remains
   `AwaitingReconciliation` until every source obligation has exactly one scoped queue item and its
   source/Operations handoff is complete.
4. Accounting posting, ledger evidence, approvals, close readiness, and the committed
   close/reconciliation receipt remain owned by Operations Continuity and its established bridges.
5. Start a separate governed Reporting run through the canonical readiness and certification
   services. Final certification requires the committed close/reconciliation receipt; a completed
   statement workflow does not substitute for it.
6. For a capital-account `Pdf`, `Xlsx`, or `ClientPackage`, use the deterministic
   certified-artifact producer and canonical client-document renderer. The verified
   checkpoint-bound `LedgerFinancialReportPack` passes through the existing
   `LedgerClientReportExportService`/`FinancialReportDocumentRenderer` seam once; do not reconstruct
   partners-capital tables in a Reporting-specific renderer. A standalone format retains only its
   corresponding canonical document. `ClientPackage` must retain exactly one `<runId>.pdf` and one
   `<runId>.xlsx`; release fails closed if either primary artifact is missing or duplicated.
7. Before release, confirm what the approval was bound to. An approval made from the workstation
   retains the exact review comparison the checker saw (hash-verified, SHA-256 identity). The run's
   `approval.reviewEvidence` names that review, the reviewed version, the materiality outcome and
   policy; `approval.operatorNote` is the checker's own note without the receipt line. On the run
   page, **Open approved review evidence** reads that retained comparison back from
   `GET /api/fund-structure/reporting/runs/{runId}/review/{reviewId}`; it is never recomputed, and
   a missing, unauthorized or unverifiable review is reported as such. An approval with no
   `reviewEvidence` (for example one recorded before review binding, or from the desktop client,
   which does not yet send a review) has no approved comparison to reopen.
8. After independent maker-checker approval and release, use secure Reporting distribution. Retain
   the durable delivery job, scoped grant state, provider receipt, and audited download receipt as
   applicable. A `ClientPackage` distribution must select both released primary documents; it may
   include additional released artifacts but cannot deliver a PDF-only or XLSX-only subset.

Statement workflow `Completed` proves the bounded intake, reconciliation-casework handoff, and
hash-verified support artifacts. It does not mean posted, closed, certified, approved, released, or
delivered.

### Resolve discrepancies before shared-book close

1. In [statement accounting](statement-accounting.md), compare provider activity
   codes, descriptions, allocations and posting details as well as amounts. A change
   from commission to withholding on the same provider ID needs review even when
   cash agrees. An accepted batch resolves only the specific earlier imports it
   examined. A later conflicting single file requires a fresh assessment.
2. Reconcile each supplied interim closing balance and the next opening against the
   selected activity. Offsetting differences in two segments still block acceptance.
   Dividend declarations establish accruals. Only settlement moves cash. Replace
   an older batch if its retained exclusions or balances fail the current checks.
3. Select the actual book and period. For an entity, fund, vehicle or sleeve book,
   reconcile the effective member list with account records. Declare coverage for
   **every** member, including accounts with no activity. Resolve inactive or
   ambiguous membership through the account authority. A unique period label can
   identify the same ledger period as its ID.
4. Clear each account's imports and classification work, all existing member
   workflows, and the book-wide journal and [external ledger](external-gl-providers.md)
   checks. Use whole-book report support. After a backdated journal or a report
   rebuild, refresh each affected member’s report and repeat its approvals,
   even if the package ID is unchanged. Meridian rechecks the reviewed revisions
   and the member roster before locking the period.
5. Finish the other member workflows against the same locked period. One committed
   workflow owns the reporting receipt for that exact checkpoint. Meridian verifies
   its approval, checklist, close package and audit record on handoff. If the owner
   was reopened or changed, resolve that workflow before trying again.

## Recover a pending hard-close evidence handoff

Hard-close finalization commits the ledger-period state before it retains the exact reporting
reconciliation receipt. If the close commits but the second step fails,
`ReportingCloseEvidenceHandoffException` reports that final-reporting evidence retention is pending.
The period is intentionally left `HardClosed`; Final reporting remains blocked.

Recovery is idempotent:

1. Keep the exact tenant, company, fund, ledger book, period, and close context unchanged.
2. Preserve `<DataRoot>/workstation/reconciliation-break-queue.json`. Its retained close-scope
   record contains the immutable queue head and checkpoint hash frozen before the ledger commit.
   Do not clear the `Closing` state, edit a disposition, or reconstruct the head from current queue
   rows.
3. Restore authoritative ledger reads and correct any reporting dependency outage that prevented
   checkpoint sealing or receipt retention.
4. Invoke the same governed **Finalize hard close** command again for that period. Recovery acquires
   the exclusive `reconciliation-break-queue.lock` fence, rotates the retained lease token, and
   preserves and re-hashes the exact frozen scope/items; it never rereads the live queue head.
5. The bridge rereads the authoritative ledger while holding that lease:
   - `HardClosed` seals or reuses the exact checkpoint and retries the reporting-evidence receipt.
   - A confirmed non-hard-closed postcondition explicitly abandons the pre-commit freeze, durably
     reopens scoped casework, and surfaces the original close failure.
   - An unreadable or ambiguous ledger outcome leaves `Closing` retained. Restore ledger authority
     and retry; do not infer whether commit occurred.
6. Re-evaluate Final reporting readiness and confirm the close/reconciliation check now names the
   retained receipt and evidence references.

Dispose and process death deliberately leave an ambiguous `Closing` freeze in place. Do not delete
it, reopen a `HardClosed` period, generate a replacement completion id, hand-insert a receipt, or
switch to a Draft and later relabel it Final. Any of those actions would break the retained
close-to-report lineage.

## Delivery and receipt triage

- `Queued`, `Dispatching`, and `RetryScheduled` are active durable states. Let the hosted worker use
  the retained lease, attempt number, idempotency key, and access-grant id.
- `Sent` means the transport accepted the notification; it does not prove recipient delivery.
  `Delivered` requires retained delivery evidence.
- `Blocked` is not permission to create a replacement notification. Inspect the exact disabled or
  last-error code first. An unknown relay outcome can retain a live grant and must be reconciled by
  the same provider callback or exact retry.
- `RELAY_OUTCOME_UNKNOWN`, `PROVIDER_MESSAGE_ID_INVALID`, a relay timeout, or cancellation after the
  provider call may mean the notification was accepted. Do not issue a new distribution id or a new
  grant; the worker reuses the same attempt identity and credential.
- A verified terminal `Bounced` or `Rejected` provider receipt is committed first to the append-only
  receipt inbox and moves the job to `Failed`; grant exchange then fails closed. Meridian revokes the
  linked grant idempotently. If revocation cannot converge, the callback returns retryable `503` and
  the hosted reconciliation worker retries from the retained receipt. Do not delete/repost the job
  or manually mark it delivered. Retryable attempt-level `Failed` evidence such as
  `RELAY_OUTCOME_UNKNOWN` is not a terminal bounce and does not revoke a link that later succeeds.
- Artifact-integrity failures return an unavailable response and append evidence. Quarantine the
  affected run/package from release, download, and distribution until the authoritative reporting
  state is recovered; never regenerate bytes under the same artifact id.

The provider callback must use the exact job-specific callback path, provider message reference,
timestamp, and signature described in the reference contract. Query parameters and Authorization
headers are deliberately rejected on that endpoint.

## Backup and recovery

The coordinated reporting recovery set crosses the production authority and auxiliary local state:

- the configured PostgreSQL reporting schema, including governance, artifact, run, schedule,
  access-grant, delivery-job, and receipt state, plus statement-reconciliation document mappings,
  append-only document revisions, and all referenced `reporting_artifact_blobs`
- any explicitly enabled local/development `<DataRoot>/workstation/reporting/` compatibility
  directory, including custom templates, starter-kit state, and retained compatibility history;
  production does not register those file repositories
- the immutable reconciliation match artifacts, statement-run recovery records, and source
  casework retained by their durable file stores; use the same configured paths and recovery point
  as the [statement workflow](statement-reconciliation-report-operations.md#executable-postgresql-workflow-evidence)
- `<DataRoot>/reporting/statement-reconciliation-report/` only when the environment intentionally
  uses local/development file authority, including retained legacy statement-workflow directories
- `<DataRoot>/workstation/reconciliation-break-queue.json`, whose current integrity-validated
  snapshot includes queue items, audit and idempotency receipts, plus the durable `Closing` or
  `HardClosed` close-scope checkpoint
- the adjacent `reconciliation-break-queue-audit.jsonl` legacy migration sidecar and
  `reconciliation-break-queue.lock` service-owned mutation-coordination file when present; neither
  is a substitute for the current queue snapshot and neither may be edited or replayed independently

Production run and schedule authority does not come from `FileReportingRunStore` or
`FileReportingScheduleStore`. Do not restore their local snapshots as a substitute for the
PostgreSQL `reporting_run_snapshots` and `reporting_schedule_snapshots` state.

Capital-call notice generation additionally relies on PostgreSQL run-create claims for its stable
operation UUID. Configure `MERIDIAN_REPORTING_CONNECTION_STRING` (or the documented ledger
fallback) and preserve the run snapshots and create-claim tables together. The POST body contains
`operationId` and the selected `commitmentId`; retry an uncertain result with the same UUID and
exact call/investor/commitment target and body. The
server checks current permissions and returns the original certified run without recertifying
current source data. Deliberate regeneration uses a new UUID. Each notice covers one complete
posted commitment installment. Select each commitment separately when an investor has multiple
commitments in the same call. Legacy omission of `commitmentId` is accepted for new generation
only when the investor has a single call installment. Recover an older omitted-selector request
with that original body; adding a selector under its existing UUID changes the request identity.

If recovery confirms that exact retained operation is Failed, it returns
`409 {code: "notice_operation_failed", runId: "<original run ID>"}`. Inspect the failed attempt,
then explicitly generate a new notice if appropriate; the original failure and audit remain
retained. Other errors leave the outcome uncertain and require recovery with the original UUID.

Production statement workspaces under
`<DataRoot>/runtime/statement-reconciliation-authority-workspace/<process-id>/` are hydrated from
verified PostgreSQL authority bytes. They are not a backup source or a way to repair missing
statement authority; recovery must preserve document mappings, revisions, and referenced blobs
together.

Back up those locations at one approved recovery point. Encrypt the backup and restrict it as
financial-reporting evidence: the files contain certified rows, parameters, scope, schedules, and
recipient metadata even though plaintext access bearers are not retained.

If a reporting file is unreadable or fails integrity validation:

1. Stop the host so workers cannot advance schedules or deliveries during recovery.
2. Preserve the critical error type and affected path, without copying report contents or recipient
   data into a ticket.
3. Restore the affected state from the coordinated recovery set. Restore only one persistence
   component when retained run, package, schedule, handoff, checkpoint, and content-hash evidence
   proves it agrees with every other component; otherwise restore the PostgreSQL schema and
   applicable local directories from the same recovery point. Do not hand-edit JSON, delete a
   corrupt file to force an empty state, or mix files from unrelated recovery points.
4. Restore the original service-account ownership and least-privilege file permissions.
5. Start the host and confirm migrations complete without drift, PostgreSQL run and schedule reads
   succeed, immutable run/package identities agree, `/api/workstation/reporting` reports a ready
   deployment capability, and the transport catalog is truthful.
6. Re-evaluate readiness for one retained run and observe one controlled schedule or delivery retry
   before reopening normal report operations.

There is no supported reporting-state repair endpoint or reconciliation CLI. If no coordinated
known-good recovery set exists, keep material reporting operations stopped and escalate rather than
constructing replacement state.

## Pre-hardening v1 state

Migration `008` and the local file-store v2 envelopes distinguish committed pre-hardening state
from corruption. Before deploying them, take the coordinated PostgreSQL and reporting-directory
backup described above. Existing PostgreSQL governance rows are stamped v1; an older application
that omits an explicit format version is rejected. Structurally valid unversioned run and schedule
files can be inventoried as v1, but legacy schedules are frozen and never enter the hosted worker.
This compatibility procedure does not make file-backed run or schedule state a production
authority.

When a verified-legacy/read-only exception is reported:

1. Preserve the exact database row or file payload and its reported raw/canonical hashes. Do not
   add missing fields, recompute its authority, or relabel it v2.
2. Use only the approved recovery authority for the exact tenant, organization, and nullable
   company scope. Company-scoped operators cannot export company-null or cross-company evidence;
   tenant administrators do not bypass those boundaries.
3. Retain or archive the v1 payload with the authorized actor, reason, timestamp, and integrity
   receipt. A mixed store must preserve every v2 entry byte-for-byte and archive only legacy entries.
4. Create a newly certified v2 run, or recapture a schedule with canonical parameters, immutable
   access policy, execution principal, and explicit typed delivery targets. Do not promote the v1
   object or reuse its lifecycle approval as current authority.

The repository currently has no end-user API or CLI for legacy inventory/export/archive. Escalate
the controlled recovery operation to the reporting storage owner; do not edit PostgreSQL or JSON by
hand. A checksum, archived-payload, or raw/index tenant/organization/company mismatch is corruption
and must follow coordinated restore, not the legacy recertification path.

## Secret handling and rotation

- Store the relay bearer, receipt HMAC secret, and delivery-grant HMAC secret in the deployment
  secret manager. Do not put them in repository files, local reporting JSON, logs, or support
  packets.
- Keep both HMAC secrets stable across in-flight jobs and retries. The receipt secret authenticates
  callbacks; the grant secret deterministically recreates the same recipient credential after a
  crash without storing plaintext.
- The current host accepts one active receipt secret and one active grant secret. It has no dual-key
  rollover window. For rotation, use a maintenance window: stop new external queueing, reconcile all
  unknown/retry states, allow in-flight callbacks to settle, revoke or expire outstanding grants as
  policy requires, update the relay and host together, restart, and run a controlled canary.
- Treat a recipient destination as deployment-owned identity data. It may be an address or provider
  handle, but it must not contain `token=`, `#token`, or bearer-shaped material.

## Current residual limitations (P1)

- Statement intake automatically starts or reuses the exact Operations Continuity workflow and
  publishes scoped reconciliation obligations, but posting, human close gates, certified Reporting
  runs, release, and delivery remain separate governed actions.
- Coordinated PostgreSQL/file backup drills and state-reconciliation tooling are manual; there is no
  automated repair command.
- Receipt and delivery-grant HMAC rotation is single-key and maintenance-window based.
- Dedicated Evidence Vault and Internal Route transport adapters are not registered; those retained
  mode labels resolve through the local secure-portal path unless a future server capability says
  otherwise.
- Worker SLOs, alerts, retention/purge policy, and high-availability leadership remain
  deployment-owned follow-up work. Do not represent them as built-in reporting controls.

## Related references

- [Governed Accounting Reporting](../reference/accounting-report-packs.md)
- [Database Schema](../reference/database-schema.md)
- [Ledger Journal Store](../reference/ledger-journal-store.md)
- [Reconciliation Operations](./reconciliation-operations.md)
- [Statement Reconciliation Report Operations](./statement-reconciliation-report-operations.md)
- [Failover and Recovery](./failover-and-recovery.md)
- [Operator Preflight Checklist](./preflight-checklist.md)
