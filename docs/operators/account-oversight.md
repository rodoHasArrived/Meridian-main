---
title: Bounded account oversight
status: active
owner: core-team
reviewed: 2026-10-17
audience: operators
---

# Bounded account oversight

Use the shared ledger API for the first account cash-balance continuity, reviewed close-price
set and cash-forecast workflows. These are bounded evidence workflows; they do not post journals,
approve period close or execute payments. Live operator acceptance remains separate from tests.

## Prerequisites and provisioning

Run the existing Meridian host against its durable data root. Authenticate with explicit tenant
and company scope. The selected ledger book must be owned by the exact Account structure node,
and its profile must already have retained matching tenant/company ownership. The API does not
claim an unowned profile on first use. A broader entity/fund book cannot stand in for this slice's
account-owned book.

The route prefix is `/api/ledger/books/{ledgerBookId}/accounts/{accountId}` using canonical GUIDs.
An administrator sends `POST oversight/provision` under that prefix to provision the two local
history stores before capture. Provisioning initializes empty stores only; missing/corrupt initialized
state requires restoring retained history. Retrying provisioning after an interrupted first attempt
completes it only when the store holds no retained history. Corrupt or missing history and a store
lock held for more than 30 seconds return 503. Back up the complete configured data root, including
`reconciliation/account-cash-continuity`, `asset-operations/account-cash-forecasts` and Evidence Vault.
Close-price snapshots require the existing PostgreSQL Security Master and migration 037; migration 043 hardens its approval guard against payloads missing `Blockers` or `CreatedBy`.

Both file stores partition retained history per exact account scope. Each store directory holds the
`initialized` provisioning marker, a `scope-index.json` registry of retained scopes, and one
`scopes/<sha256>.json` history file plus `scopes/<sha256>.lock` per scope, where the hash is the
canonical scope identity (tenant, company, account and ledger book, plus base currency for forecasts).
A corrupt or missing scope file blocks only that scope's reads and captures; other accounts continue
to read and capture. Provisioning is store-wide: `POST oversight/provision` validates every registered
scope file and migration baseline in both stores, so it answers `503` for any account while any
scope's retained state is corrupt or missing, until that scope is restored.
The `scope-index.json` registry and the `initialized` marker are read before any scope is selected,
so a corrupt or missing index or marker blocks every account in that store until it is restored.
These stores live on the host's local data root and are not shared between hosts: run the account
oversight API on a single host against one data root. Multi-host deployments are a known constraint
and the planned follow-on is a PostgreSQL-backed store.

The per-scope migration is automatic and one-way. The first provisioning or scoped operation served
by a per-scope binary renames the legacy `state.json` or `snapshots.json` to `.migrated` while
keeping the same `initialized` marker, and a pre-partition binary then accepts the marker but fails
every cash-continuity and forecast operation because its state file is absent. Before deploying:
back up both store directories, stop every process that uses the data root, and never run
pre-partition and per-scope binaries against one data root, including during a rolling restart.
Rolling back to a pre-partition binary requires restoring that pre-migration backup; records captured
after the migration live only in the per-scope layout and are lost to the older binary.

## Shared routes

| Workflow | Routes under the account prefix | Expected result |
| --- | --- | --- |
| Access context | `GET oversight/context` | Verified account/book/base currency, session actor and current read/write/review/provisioning capabilities |
| Provisioning | `POST oversight/provision` (administrator only) | Explicit durable store initialization without resetting retained history |
| Cash balance comparison | `POST cash-reconciliation/runs` | Immutable complete two-source comparison and stable cash case history |
| Case oversight | `GET cash-reconciliation/cases`; `POST cash-reconciliation/cases/{caseId}/assignments` | Retained owner, version, aging and source resolutions; stale assignment versions refuse |
| Exact replay | `GET cash-reconciliation/runs/{runId}/replay` | Reproduced retained source/tolerance evidence; unrelated account scope refuses |
| Price preparation | `POST close-price-sets/{valuationDate}` | Immutable retained observations, units, supported overrides and blockers |
| Price history | `GET close-price-sets/{valuationDate}` | All retained versions and approvals for the exact account/book/date after restart |
| Price review | `GET close-price-sets/{valuationDate}/{snapshotId}`; `POST .../{snapshotId}/approval` | Independent reviewer and rationale bound to the exact unblocked snapshot |
| Correction investigation | `GET cash-forecasts/{snapshotId}/impact?versionId=…` | Read-only dependencies of one retained instrument revision or factor observation |
| Account forecasting | `POST cash-forecasts`; `GET cash-forecasts`; `GET cash-forecasts/{snapshotId}` | Replayable forecasts, cash reconciliation and linked earlier predictions |

Use the shared request contracts in `AccountCashReconciliationModels`, `SecurityMasterClosePrices`
and `AccountCashForecastDtos`. Authenticated identity supplies reviewer/assignment actor and
tenant/company authority. Price preparation/review additionally requires Security Master write
permission. Read and write access otherwise follows existing ledger permissions.
Price reads also require Security Master view or write permission.

HTTP forecast bodies use `0` (Expected) or `1` (Actual) for `flows[].status`, and
`0` (Observation), `1` (Projection) or `2` (DeclaredFx) for `provenance.role`.
Reconciliation source types use `0` (Prime), `1` (Custodian), `2` (Administrator)
or `3` (InternalLedger). Price quote units use `"CurrencyPerUnit"` or `"PercentOfPar"`.
Date-only fields use `YYYY-MM-DD`. Observation and recording timestamps cannot exceed
the server's current UTC time. The reviewed source JSON format below uses enum names.

## Browser workbench

Open **Accounting → Reconciliation → Account oversight**. Explicitly select an account-owned
ledger book; the workbench does not select an unrelated account by default. Account and book
identities remain in the URL for reloads. Current server capabilities determine read-only and
independent-review controls. Administrators can initialize empty history from this workbench.

Use **Cash cases** to inspect stable case identity, source state, owner, aging, resolutions and
executed tolerance versions. Select an observation to replay its original rows and evidence.
An owner handoff requires a rationale and the retained case version; after a conflict, refresh
before retrying. Import a complete comparison handoff, inspect its structured preview, then
capture it explicitly. A failed capture retains the imported run identity for a safe retry.
Save or discard an owner assignment draft before capturing a comparison.

Every price on **Close prices** names its quote currency, or says that the source stated none; a price in another
currency than the security's blocks approval. Use **Close prices** to prepare an explicit security population at elapsed UTC cutoffs, review
selected and competing observations, and inspect units, overrides and blockers. Select retained
history after restart. An independent reviewer supplies a rationale for an unblocked set;
corrections retain the same security population and link the latest version. After an uncertain
capture outcome, reload the original valuation date's history, then use **Verify retained price
capture** or **Retry same price capture** to submit the unchanged command with its retained
request identity. New captures and approvals stay locked until that command is confirmed.
After an uncertain approval outcome, return to the approval's valuation date and reload its
history; the workbench verifies that the retained review carries your reviewer identity and
rationale before unlocking further actions. If another reviewer's approval was retained for that
snapshot instead, the lock stays and the banner states that your decision was not recorded.
When Security Master is not configured, close-price routes report unavailability rather than
empty history.

When a line reports no supported retained source observations, open **Maintain pricing sources**
and load the security. Below the source hierarchy, **Source prices and selection preview** lets an
operator with Modify Security Master permission retain a dated source observation with an
explicit quote unit and optional quotation evidence (basis, status, settlement date and basis).
Observations are never replaced: a different value for the same source and time is refused, and
after an uncertain write only the unchanged observation can be retried. **Load latest
observations** lists each source's latest observation and whether this account's hierarchy
consults it. **Evaluate and retain selection receipt** applies the hierarchy in force at an
explicit UTC pricing cutoff (and optional knowledge cutoff) and shows the selected source, price,
unit, freshness or stale fallback, hierarchy version and deviation of every comparable source.
Each evaluation retains a receipt that **Replay retained selection** returns unchanged. When
nothing qualifies, the panel shows the server's reason; a host without a pricing store says so.
The preview neither prepares nor approves a close price; prepare a close-price input at the same
cutoffs to retain it for review. The routes are `POST /api/security-master/{securityId}/raw-price`,
`GET .../price-comparison` and `GET .../price-golden-copy?accountId=&asOf=&knownAt=` (or
`&receiptId=` to replay).

Daily closes can be recorded for you. In **Maintain pricing sources**, add a source ID of the form
`<provider>-<feed>-close` to the security's hierarchy, for example `alpaca-iex-close` or
`alpaca-sip-close`. That entry is the opt-in: securities without one are never fetched. From four
hours after each US session closes, the workstation host checks every hour and records the raw,
unadjusted close at the session's closing time. It also fills gaps in the last five sessions, for
example after downtime. The IEX feed is one exchange, so its close can differ from the official
close; the source ID keeps the two feeds apart.

The feed records a price only for active equities and investment funds in USD, and only when the
provider and feed that answered match the hierarchy's source ID. Other asset classes, and securities
whose recorded listing market is outside the US, are skipped. A simulated price, or
a close that an independent provider contradicts, is not recorded either; the host log gives the
reason and the source evidence reference.

Each close is fetched by the ticker that was valid at that close, using the security's current record.
Enter ticker changes with their true effective date: a security with no ticker valid at the close, or
whose ticker another security also held then, is skipped. A change entered after the close was already
recorded does not correct it, and neither does a correction the provider publishes later. Prices belong
to the security, not to one account. A close recorded because one account's hierarchy names the source
is therefore also compared in other accounts' close-price sets, and can take them over their dispersion
limit and hold up approval.

The feed never prepares or approves a close-price set, and
never replaces a recorded price. A manual entry under the same source ID and time therefore wins.

Use **Cash forecast** to import a scoped forecast handoff, inspect its opening/closing cash,
expected and actual flows, three dates, declared FX, source reviews and factor revisions, then
capture it explicitly. The downloadable template leaves required amounts and reviewed evidence
incomplete. Complete them from retained sources rather than inventing settled cash or approval.
Certification and its blockers come from the server. Prior predictions remain in history.

Comparison and forecast handoffs use the corresponding shared request shapes. Monetary fields
must be plain decimal **strings** in browser handoffs so importing cannot round them through
JavaScript numbers. Original source payloads remain unchanged strings. The browser accepts named
or numeric shared enums and submits numeric request enums. These handoffs are distinct from the
independently reviewed source documents below. Source bytes and review authority are still
verified by the server. Changing account scope aborts old requests and requires confirmation
before discarding unsaved observations. Errors remain unavailable or blocked rather than empty
or certified, and these workflows confer no posting or payment authority.

## Cash-balance continuity

Choose one account and the cash-balance break class. Supply exactly two independent source IDs
and types, complete populations, capture times, source versions and retained evidence references.
Each source supplies at most one native-currency balance per currency with its original payload,
exact account and business date. This slice refuses undeclared FX, duplicate balances, unrelated
accounts and partial captures. Assign an initial owner and retain the full executed tolerance profile.

The two sources must reference different retained evidence and must not reuse original row
payloads. Matching balance amounts from independently identified observations remain valid.
Within the exact account/book scope, reuse a source version only with its unchanged capture,
provenance, rows and original payloads. Corrections require a new source version even if an
intermediate run omitted the old revision or compared that source with a different counterpart.
Rejected submissions do not append a run or change an existing case.
Reuse a tolerance profile ID and version only with the same complete rules in this account/book
scope. Changed thresholds, date windows or rules require a new version. This also applies when
the next run compares a different source pair. Owner assignment timestamps must be no earlier
than the latest case observation and prior assignment; equal timestamps are permitted.
Previously retained runs with shared evidence references or copied original payloads fail replay
and retry under these controls. Their stored case state and history are not rewritten; investigate
any prior `SourceCleared` result and submit a new run with independently sourced observations and
new source versions where the retained source content changes.

Run again after a source correction with a new run ID, later observation time and a business
date no earlier than the retained head; new run IDs cannot contain whitespace or `/ \ ? # %`, at
least one cash tolerance rule is required, and reformatted or reordered copies of a source payload remain
dependent evidence. These rules apply only to new runs: runs retained before them still replay
and re-submit under their original IDs and tolerance contents. The amount,
row ID, business date and tolerance version do not create a different case. The case retains its
original first-seen time and owner. Equal or tolerated balances mark `SourceCleared`; missing
balances cannot clear an existing case. Recurrence reopens the same case while earlier resolution
observations remain in history. Source clearing does not dispose of governed close casework.
Aging is measured through the retained last observation or resolution time; it does not
advance without a new observation.

## Price snapshots

Prepare the explicit account/book/UTC valuation-date security population and close cutoff. Prices
come from the existing hierarchy and retained selection receipts. Stale, unsupported, nonpositive,
mixed-unit and excessive-dispersion inputs remain visible blockers. Overrides require supporting
evidence and rationale; they cannot conceal unsupported source inputs. An independent reviewer
approves the frozen set. Later quotes leave it unchanged. A correction names the predecessor
snapshot, retains the same security population and appends a version with correction rationale.
Both the price evaluation and knowledge cutoffs must have elapsed when the set is created.
If dispersion exceeds the supported decimal range, the set retains its exact source prices and
an explicit `SourceDispersion` blocker; correct the inputs before requesting approval.
Identical concurrent approval retries return the same retained review and timestamp. A different
reviewer or rationale cannot replace an existing approval.
API callers can supply a nonempty UUID `requestId` and must preserve it with the complete
unchanged command across retries. Its retained snapshot identity is the same UUID; exact scoped
retry returns that immutable snapshot and any approval even after later quotes or corrections.
A changed command needs a new identity. Omitting `requestId` keeps the original new-capture
behavior and does not provide identified retry recovery.

## Forecast source format and review

HTTP forecast capture accepts only supported typed source JSON retained in Evidence Vault for the
exact account subject. Unsupported formats remain explicit source-authority blockers. The schema
is `AccountCashForecastSourceDocument`, version 1, with camel-case fields and string enum values.
A balance source has this shape:

```json
{
  "schemaVersion": 1,
  "kind": "balance",
  "sourceDomain": "custodian",
  "sourceEntityId": "opening-cash-record",
  "evidenceVersion": 1,
  "accountId": "00000000-0000-0000-0000-000000000001",
  "bookId": "00000000-0000-0000-0000-000000000002",
  "effectiveDate": "2026-10-13",
  "role": "Observation",
  "balance": { "asOfDate": "2026-10-13", "amount": 1000, "currency": "USD", "isSettled": true }
}
```

Use actual authoritative IDs and source observations. A `flow` payload retains stable flow/version
IDs, type, amount, currency, expected/actual status, all three dates and optional projection/terms
lineage. An `fx` payload retains currency, base currency, conversion date and base units per native
unit. Duplicate or unknown JSON properties refuse. Evidence Vault's accepted independent review
must confirm the exact `sourceContentHashSha256`; provenance must match the retained document,
review identity/time, original source, version and account subject. The API verifies retained bytes
and compares every economic field before capture.

In provenance, `evidenceId` is the retained document ID (`doc:ev-...`), and `evidenceUri`
is its canonical `evidence://evidence-vault/ev-...` URI. Subject type is `account` and
subject ID is the exact account GUID. Copy the accepted review's reviewer and UTC timestamp
into both `reviewedBy`/`reviewedAtUtc` and `retainedBy`/`retainedAtUtc`; retention here
identifies the durable review commit. Record the review through the document-review API so
its `DocumentReviewRecorded` audit event exists. Confirm the exact field name
`sourceContentHashSha256` with the complete source-byte digest. Source JSON is limited
to one MiB. An unsupported or mismatched source returns HTTP 409 with
`CASH_FORECAST_SOURCE_AUTHORITY_REQUIRED`.

Opening means start-of-day settled cash; closing means end-of-day settled cash over the inclusive
period. Retain separately identifiable observations for both boundaries, even when a single-day
period has equal opening and closing amounts. Reusing source bytes or the same retained evidence
identity/version for both boundaries blocks certification. Receipt date changes cash; economic
and settlement dates explain the obligation. Linked expected and actual flows must retain the
same security identity; an identity present on only one side blocks certification. Actual
cash replaces its corresponding expectation in the forecast and is counted once. A dated declared
FX rate is required for each selected foreign cash observation or flow. Missing account scope,
source authority, FX, unsettled expectations or unexplained closing variance blocks certification.
Linked revisions retain prior predictions, including factor restatements.
Each flow `versionId` identifies one immutable source revision throughout the retained
account/book/period history, including snapshots that temporarily omit the flow. Changed
economics, status or identity require a new version and the applicable supersession link.
Valid older receipts replay unchanged, except those affected by the
[CLF, UYW and BYR rounding correction](#forecasts-saved-with-the-former-clf-uyw-and-byr-rounding). Previously certified receipts violating the boundary or
security-link rules fail replay closed. Preserve those receipts, review their source observations
and append a linked correction with the required independent evidence; never rewrite old history.
If a run temporarily omitted a flow, `supersedesVersionId` still names its last retained revision
with the same expected/actual status. `previousSnapshotId` names the latest snapshot for the
account/book/period. Reintroducing an unchanged revision preserves its original supersession link.

## Investigate a correction

In **Cash forecast**, select the original retained run. Choose a terms revision or factor
observation and select **Investigate impact**. Accounting operations can inspect the projection
run, engine, expectation, source review and position version under each result. The investigation
uses the book calendar at the economic date. An unresolved period needs investigation even if
later periods are known. A closed period stays closed.

The MBS restart fixture holds 1,000 face. The original factor of 0.7 gives 700 face and 100
expected principal. The restated factor of 0.6 gives 600 face and 200 expected principal.
The first affected period is October 2026. The proposed replacement references the separately
retained correction. Repeating that revision does not create a second proposal.

Calculation evidence services retain `factorReceipt` on new factor flows. The reviewed source
flow and handoff must agree on `positionId`, `positionVersion`, `heldFace`, `priorFactor`,
`currentFactor`, `currentFace` and `occurredAtUtc`. Older forecasts can lack this receipt.
Do not infer a position or a face amount from cash alone.

The coverage count measures confirmed expectations with projection, position, review and
period evidence divided by all confirmed and possible expectations in this account and book.
It excludes proposed replacements. The HTTP `Server-Timing` investigation duration measures
history retrieval, period lookup and dependency analysis in milliseconds. It excludes operator
review time. Neither metric establishes coverage of consumers outside retained cash forecasts.
Review possible dependencies and obtain explicit accounting approval through the governed
workflow before taking action. This view cannot recalculate, post or approve.

## Recovery and evidence

Preserve the original run/snapshot ID and response. Conflicting input under an existing run ID
requires a new correction, rather than replacement. On missing/corrupt durable state, stop capture
and restore the complete history from backup; provisioning is not a history-reset operation.
A corrupt or missing scope file answers `503` for both forecasts and cash continuity on the affected
account's scoped reads and captures only; provisioning for any account answers `503` while it exists,
because provisioning validates every registered scope and baseline before completing. A corrupt or
missing `scope-index.json` answers `503` for every account in that store, because the index is read
before any scope is selected. Unprovisioned retained history answers `409`,
including a `.migrated` legacy file left without its marker, index and scope files: provisioning never
recreates an empty layout beside retained evidence. While the marker and index survive, every scope
the `.migrated` file retains must stay registered with its scope file; a lost file for such a scope
answers `503` for that scope and fails provisioning until it is restored, so the migrated history can
never be restarted as new.
Migration also retains per-scope baseline envelopes in `migration-baselines/<sha256>.json`.
Scoped operations compare only their active file and baseline; provisioning cross-checks the full
`.migrated` artifact and all baselines before writing recovery state. Older partitioned layouts
materialize these baselines during provisioning, or once per scope under the store lease on first
access after verifying the active prefix. A corrupt baseline affects its scope; a corrupt global
artifact refuses provisioning and cold bootstrap while existing scoped baselines remain usable.
A nonempty baseline proves its active file previously existed: if that file is missing, migration
refuses reconstruction even if its index entry was also lost. Restore the scope files, baselines,
index and marker from the complete backup set; retained baseline-only history cannot be provisioned
as empty, including beside an empty unmarked legacy file. A baseline is committed only beside its
scope's active file (first-time use after migration validates the scope but persists no baseline until
its file exists), so any baseline whose scope file is missing is lost history, even an empty one:
provisioning answers `409` beside a lost marker and index, and `503` while the marker survives.
Both provisioning and scoped reads/writes compare active history with the retained migrated evidence.
Forecast snapshots and reconciliation runs must preserve that evidence as an exact ordered prefix;
case observation and assignment histories must preserve their prefixes and immutable case identity.
Later appends, owner assignments, source resolution and reopening remain valid. A separately valid
replacement file with missing or conflicting migrated records answers `503` until restored.
Moving the migrated file back to its legacy name cannot repair a registered scope whose file is
missing: migration refuses before writing files or changing the index, because the old snapshot
cannot establish whether post-migration records were lost. Restore the complete backup set instead.
Restore the affected `scopes/<sha256>.json` file together with `scope-index.json` and `initialized`
from the same backup; never delete a scope file to clear a failure, because a registered scope
without its file also fails closed. A scope file without its index entry is an interrupted first
write (the file is committed before its registration): the next provisioning or scoped use registers
it, so no manual recovery is needed, while a file whose content does not name its own scope is refused. On first use after upgrading from the single-file layout, each
store validates its legacy `state.json` or `snapshots.json`, writes the per-scope files, and renames
the legacy file to `state.json.migrated` or `snapshots.json.migrated`. Keep the `.migrated` file with
the backup set. A corrupt legacy file is never split or renamed; restore it before retrying. Do not
leave both a legacy file and its `.migrated` sibling in place; that state also requires restoring one
retained history.
Acceptance proof is in `AccountCashReconciliationContinuityTests`,
`SecurityMasterClosePriceServiceTests`, `PostgresSecurityMasterClosePriceTests`,
`AccountCashForecastTests` and the account oversight endpoint/source-adapter tests.

## Forecasts saved with the former CLF, UYW and BYR rounding

Forecasts used to round CLF, UYW and BYR cash to 2 decimals. They now use the ISO 4217 minor unit:
4 decimals for CLF and UYW, and none for BYR. No other currency changed.

Saved forecasts are never rewritten. Reading a forecast history replays every snapshot in it and
requires identical output, so one affected snapshot makes every read of that scope's history answer
`503`: the list, a single forecast, funding preview, receipt delays, arrangement overlay, correction
impact and bond performance. The scope is the tenant, company, account, book and base currency, so a
USD book with one CLF flow can be affected. Other scopes are not. A snapshot is affected when it
contains:

- a CLF or UYW amount with more than 2 decimals, including trailing zeros such as `1.230`;
- an amount converted into CLF or UYW whose unrounded product has more than 2 decimals, again
  including trailing zeros; or
- a BYR amount with decimals, including `100.00`, because replay compares the saved text.

The `503` text says to restore the evidence. Here the evidence is intact, so there is nothing to restore.

The scope file keeps its original bytes. Capturing the same run ID again is refused as changed content.
A linked correction can still be saved, but it does not make the history readable again, because the
affected snapshot stays in it. Keep the scope file as evidence and escalate; do not edit or delete it.

## Compare receipt delays

1. Open **Reconciliation casework → Account oversight → Cash forecast** for an owned account book. Select an open v4 forecast recorded within its inclusive period. Inspect recording time, source versions, corrections, settlement dates and cash receipts. Use the latest applicable evidence for a current investigation. Older selections reproduce historical assumptions.
2. Under **Funding by currency**, choose **Compare receipt delays**. This sends an authenticated read to `GET cash-forecasts/{snapshotId}/receipt-stress` under the book/account prefix. Ledger report read permission suffices. The comparison starts after observed movements, including receipts already observed on the recording day. The retained ladder below spans the full period and may include earlier deficits.
3. Read each currency separately. The reserve is the retained minimum in the book currency and zero elsewhere. The funding gap is the positive shortfall at the lowest projected balance, including the opening point. The increase is relative to the forward baseline. Inspect the first breach even when the peak gap stays unchanged. A joint increase can occur when either credit alone would suffice.
4. Expand individual rows to match the source version to retained inputs. Confirm disputed dates and any further deductions with the source. Enter plausible dates in **Preview funding** for a separate full-period scenario. The scan keeps the original evidence and ignores manual edits.

This hypothetical calculation withholds positive included residuals through the end date. All obligations stay fixed. Already allocated gross cash reduces the claim, actual cash enters net once, and remaining gross cash assumes no further deductions. Overdue or out-of-window credits excluded by v4 remain excluded. A missing close blocks certification and missing FX blocks translation. Neither is required for native scenarios. Other evidence blockers, closing observations, unsupported precision, more than 2,000 flows or more than 250 included credits prevent analysis. Resolve evidence or choose an appropriate retained period. Never omit obligations to fit a limit.

The comparison gives no assurance about unreported movements, current freshness, intraday order, transfer rights, restricted cash or available borrowing. It cannot certify, post, trade or initiate payments. See the [synthetic example](../product/receipt-dependency-review.md).
