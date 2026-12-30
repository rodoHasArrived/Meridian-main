# Ledger Journal Store

The Postgres ledger journal store persists double-entry journal entries and accounting-period state
for fund-ops workflows that need durable lineage back to commands, correlations, periods, and
domain aggregates.

## Configuration

Use `Meridian.Storage.Ledger.LedgerJournalStoreOptions`:

| Option | Default | Purpose |
| --- | --- | --- |
| `ConnectionString` | empty | Postgres connection string. Required before store methods open a connection. |
| `SchemaName` | `ledger` | Schema that owns journal and period tables. |
| `EnablePeriodLocking` | `true` | Adds `FOR UPDATE` when period records are saved inside serializable transactions. A hard close is refused when it is `false`. |
| `ChartEnforcement` | `Report` | What an append does with a line whose account neither the book's configured chart nor the standard posting chart knows: `Report` logs and accepts it, `Enforce` refuses the journal, `Off` skips the check. |
| `PostingAuditCheck` | `WholeLedger` | How much of the audit chain each posting checks. `WholeLedger` checks all of it; `NewestLink` checks the newest event and relies on full checks. Production composition selects `NewestLink`. See [Ledger audit checks](#ledger-audit-checks). |

Production composition also recognizes these environment variables:

| Variable | Purpose |
| --- | --- |
| `MERIDIAN_LEDGER_CONNECTION_STRING` | Enables PostgreSQL ledger journal persistence and PostgreSQL-backed Operations Continuity workflow/audit storage. |
| `MERIDIAN_LEDGER_SCHEMA` | Overrides the schema used by ledger and Operations Continuity tables; defaults to `ledger`. |
| `MERIDIAN_LEDGER_ENABLE_PERIOD_LOCKING` | Enables or disables explicit period row locking; defaults to `true`. It does not change whether a period is open or closed. |
| `MERIDIAN_LEDGER_POSTING_AUDIT_CHECK` | Sets `PostingAuditCheck`; defaults to `NewestLink`. See [Ledger audit checks](#ledger-audit-checks) for this and the two schedule variables. |
| `MERIDIAN_LEDGER_CHART_ENFORCEMENT` | Sets `ChartEnforcement`; defaults to `Report`, and an unknown value also means `Report`. By default an unrecognized account is therefore a log warning, not a refusal. |

`LedgerStoreExtensions.AddLedgerJournalStore(string connStr)` registers
`ILedgerJournalStore`, `ITransactionalLedgerJournalStore`, `PostgresLedgerJournalStore`,
`LedgerMigrationRunner`, `ILedgerBookService`, `PostgresLedgerBookService`, and a default options
instance with the provided connection string.

## Migrations

Migration scripts live in `src/Meridian.Storage/Ledger/Migrations/` and are copied with the Storage
assembly. `LedgerMigrationRunner` applies them through the shared `PostgresMigrationRunner`:

- **Order.** Every `*.sql` file in the folder runs in case-insensitive filename order. Applied
  scripts are recorded by **filename** with a SHA-256 checksum in
  `<schema>.ledger_journal_schema_migrations`. Concurrent starters serialize on a
  transaction-scoped PostgreSQL advisory lock.
- **Ordinals are not unique keys.** The ledger runner does not track ordinals, so the historical
  pair `V_ledger_008__closing_entry_posting_kind.sql` and `V_ledger_008__operations_continuity.sql`
  both apply. Gaps such as `044`–`049` are pending reservations, not missing files.
- **Changed scripts are refused.** The ledger set uses `MigrationDriftPolicy.Throw`: startup stops
  when an applied script no longer matches its recorded checksum, because running an old script again
  can restore a posting guard that a later one replaced. Put every change in a new migration. Two
  exceptions apply to recorded content. Line-ending differences alone are skipped. When a database has content
  from before this rule, `LedgerEarlierMigrationVersions` must recognize both the recorded checksum
  and the bundled replacement for that filename. The lists are closed and cover LF and CRLF.
  Inventory any null checksums and verify the installed schema against a known backup before startup.
  For pre-checksum receipts the runner records the bundled checksum without replaying the script.
  `V_ledger_038__audit_safe_tenant_attribution.sql` is the one script that runs on every start.
- **If startup reports a changed script,** start a build that contains the original file. Never edit
  the recorded checksum to get past the check.
- **New migrations.** Do not pick an ordinal by hand. Scaffold with
  `python build/scripts/schema-control.py new-migration --migration-set ledger --name <slug>`; pending
  claims live in the [migration reservation register](../../database/migration-reservations.json)
  and are listed in the [Plans and Blueprints Register](../engineering/blueprints/README.md#ledger-migration-ordinals).

The complete, generated table and column list is the
[PostgreSQL schema catalog](../generated/database/schema-catalog.md). The table below groups the
scripts by what they add, so a reader can find the migration behind a behavior without reading
all of them.

| Ordinals | Area | What the scripts add |
| --- | --- | --- |
| `001`–`008` | Journal, periods, books, basis | `journal_entries`, `journal_legs`, `accounting_periods`, `period_close_events`, `ledger_books`, `accounting_policies`; basis, policy, rule, source-event and posting-kind lineage; adjustment approval metadata; closing-entry posting kind; Operations Continuity workflow snapshots and hash-chained audit |
| `009`–`012`, `015`–`017`, `090` | Tax lots and accounting configuration | Tax-lot persistence; accounting configuration, rule payloads and rule test cases, scoped to ledger book, tenant and company; retained configuration revisions (`090`) |
| `013`, `025` | Posting idempotency | Unique indexes on `(aggregate_id, command_id)`, `(aggregate_id, source_event_id)` and the lower-cased `metadata ->> 'idempotencyKey'` (`013`); global posting-command identity (`025`) |
| `014`, `023`, `026`, `029`, `075`, `079` | Journal detail and query support | Leg dimensions; as-of hydration indexes; leg transaction currency and its governed backfill; execution-lineage indexes; chart codes and journal memos |
| `018`–`022`, `038` | Tenancy | Fund-profile ownership registry, tenant partition columns and read indexes (SEC-005); `038` re-runs audit-safe tenant attribution on every start |
| `030`, `031`, `083` | Database-level journal integrity | See [Database-enforced journal integrity](#database-enforced-journal-integrity) |
| `032`, `036` | Audit chains | Hash-chained accounting-configuration audit (`032`) and a separate ledger-event audit chain (`036`) |
| `098` | Audit check results | Append-only `ledger_audit_checks`, one row for each retained full check of the ledger-event audit chain |
| `024`, `027`, `028`, `033`–`037`, `039`–`043`, `050`–`053`, `085`, `086` | Canonical lots | Average-cost relief; atomic journal-and-lot posting; wash-sale activation; face terms; open-lot acquisition, backfill and basis adjustment; proceeds allocation; amortization and its reversal; current-basis disposal; successor lots; return of capital; current factor and factor paydown; case-insensitive and security-ID account keys and re-keying |
| `054`, `089` | Private capital | Commitment authority, immutable call and posting receipts; commitment approval review |
| `055`, `071` | Income and fees | Bond coupon recognition receipts; fee economic identity, so a pending execution fee and an approved reconciliation correction cannot both book one fee |
| `057`, `061`–`066`, `073`, `076`, `078`, `087`, `088`, `081` | Entities, intercompany and consolidation | Intercompany account bindings, proposals, balance confirmations, accrual schedules, close policies and obligation horizons; entity controls; consolidation FX rate sets, transitions and dedicated book slots; cross-book FX settlement receipts |
| `067`, `068`, `080` | Close | Period balance checkpoints and immutable close snapshots committed with the close; fiscal-year close receipts |
| `069`, `070`, `074`, `077` | Automation and drafts | Automated-posting grants (inactive by default) and their policy snapshot; recurring-journal state; manual journal-entry drafts |
| `072`, `082`, `084` | Onboarding and external GL | Onboarding workspaces; external general-ledger posting evidence; security-revision workflow scope |

### Database-enforced journal integrity

Application validation is not the only guard on posted journals. From `V_ledger_030` and
`V_ledger_031` on, PostgreSQL itself refuses:

- `UPDATE`, `DELETE` and `TRUNCATE` on `journal_entries` and `journal_legs` (`trg_*_immutable`,
  `trg_*_truncate_guard`). The legs' foreign key no longer cascades an entry delete. Corrections
  are reversal and rebook entries, never edits.
- An entry whose legs do not balance. A deferred constraint trigger
  (`ctrg_journal_legs_entry_balanced`) compares total debits with total credits at commit and
  raises SQLSTATE `23514`.
- An entry committed without legs, and any leg inserted into an entry that is already posted. A
  same-transaction open marker admits the initial leg set; at commit
  `ctrg_journal_entry_complete` validates the entry and writes an append-only row to
  `journal_entry_integrity_seals`. Later leg inserts against a sealed entry fail.

One governed mutation remains: the currency backfill may fill currency columns on a leg whose
currency is null, leaving every other column unchanged, and only inside a transaction that sets
the transaction-scoped `meridian.ledger_currency_repair` setting. `V_ledger_083` extends truncate
guards to the external-GL evidence tables.

**Upgrade consequence.** `V_ledger_030` does not re-check existing rows. `V_ledger_031` does: it
locks `journal_entries` and `journal_legs` against writes (reads continue), refuses to continue if
any retained entry has fewer than two legs or does not balance (`cannot seal retained journal`,
SQLSTATE `23514`), and otherwise seals every existing entry. A database that fails this step needs
its offending entries investigated and corrected by reversal before the host can start; the
migration does not repair them.

`journal_entries` and `journal_legs` both carry `aggregate_id`, `period_id`, `command_id`,
`correlation_id`, `accounting_basis`, `accounting_policy_id`, `accounting_policy_version`,
`rule_id`, `rule_version`, `source_event_id`, and `source_journal_entry_id` lineage columns.
`journal_entries` has `UNIQUE (journal_entry_id)`.

`ledger_books` scopes accounting periods to fund-structure nodes. `accounting_periods` uses
`optimistic_version` for period updates and carries nullable `ledger_book_id` for compatibility
with periods created before book scoping. `period_close_events` records the close audit event and
the period version produced by that save.

`operations_continuity_workflows` stores one JSON snapshot per workflow plus query columns for fund
account, period, derived status, and version. `operations_continuity_audit` stores the append-only
workflow audit timeline with `previous_hash` and `current_hash` uniqueness guards.
`PostgresOperationsContinuityStore` also takes a transaction-scoped PostgreSQL advisory lock keyed
to the workflow id before reading the tail hash, so concurrent audit appends serialize the hash
chain even when competing commands target the same workflow. When the store handles `ledger/post`,
it opens one serializable transaction, appends the ledger journal candidate through
`ITransactionalLedgerJournalStore`, appends the workflow audit event, touches the workflow version,
and saves the workflow snapshot before commit.

Basis-aware books use `Primary`, `Gaap`, `Cash`, `Tax`, or `Statutory` as the configured accounting
basis. Existing books migrate as `Primary` with the `legacy-v1` policy. New books are unique by
fund profile, fund-structure node, and basis, so a fund node can carry parallel books for different
accounting policies without reclassifying historical primary evidence.

### Ledger audit checks

A full check compares every journal and period change with the ledger-event audit chain. It finds rows
that were edited directly in the database. `ILedgerAuditCheckStore.RunLedgerAuditCheckAsync` runs one
and retains the result in `ledger_audit_checks`. It reads a single snapshot, so postings continue
while it runs.

| When | What is checked |
| --- | --- |
| A posting, with `PostingAuditCheck = WholeLedger` | The whole ledger |
| A posting, with `PostingAuditCheck = NewestLink` (production default) | The newest audit event, the chain head, and that the latest full check did not fail |
| A period is created, closed, reopened or changed | The whole ledger, whatever the setting. The result is retained |

With `NewestLink`, an older row edited in the database stays unnoticed until the next full check.
`LedgerAuditCheckWorker` runs those checks:

- at least every `MERIDIAN_LEDGER_AUDIT_CHECK_INTERVAL_HOURS` hours (default 24);
- earlier, once `MERIDIAN_LEDGER_AUDIT_CHECK_NEW_JOURNALS` journals were posted since the latest check
  (default 1,000; `0` turns this off).

A user with `AdminMaintenance` can run one at any time from **Accounting → Configuration → Full ledger
check**, or with `POST /api/ledger/audit-checks`. `GET` on the same route returns the latest result,
the number of journals posted since, and whether the check is overdue. A check is overdue one hour
after it was due. That warns in the panel and the log, and does not block posting.

`MERIDIAN_LEDGER_POSTING_AUDIT_CHECK=WholeLedger` returns to the full check on every posting. A host
graph that does not run process-wide workers always uses it.

**A failed check blocks postings made with `NewestLink`** on every host that shares the database. To
unblock posting, investigate the difference, restore the affected rows from a trusted copy, and run a
check that passes, or wait for the next scheduled one. A period change that passes also counts, because it makes the full check. The check
that started last decides, so a slow check that began before the failure cannot unblock posting.
Results cannot be updated or deleted. A check that could not run, for example because the database
was unreachable, retains nothing and blocks nothing.

## Store Contract

`ILedgerJournalStore` exposes:

| Method | Behavior |
| --- | --- |
| `AppendAsync` | Appends one balanced `JournalEntry` plus basis/policy/rule/source lineage in a serializable transaction; rejects entries whose basis does not match the period's ledger book. |
| `GetByPeriodAsync` | Reads journal entries ordered by occurrence and sequence for one period. |
| `GetByAggregateAsync` | Reads journal entries ordered by occurrence and sequence for one aggregate. |
| `GetPeriodAsync` | Loads one accounting period by `period_id`. |
| `ListPeriodsAsync` | Lists periods, optionally filtered by ledger book, status, fund profile, or fund-structure node. |
| `SavePeriodAsync` | Inserts or updates one period using an expected-version guard and optionally writes a close audit event. |
| `GetLedgerBookAsync` | Loads one ledger book by `ledger_book_id`. |
| `ListLedgerBooksAsync` | Lists ledger books, optionally filtered by fund profile, fund-structure node, or node kind. |
| `SaveLedgerBookAsync` | Inserts or updates one ledger book record. |

The write path rejects unbalanced journal entries before opening a connection. Period saves use
bounded single-row reads and updates; the store does not buffer beyond the requested result set for
period or aggregate journal reads.

## Recovery, reconciliation, and journal access

PostgreSQL remains the authoritative posted journal. Paper fill handoffs and financing assessments
use durable source outboxes with the existing WAL and atomic snapshots; they are independently
replayable source evidence, not additional accounting books. Financing assessments have their own
source identity, exact book/period scope and changed-content refusal. Session recovery confirms
pending assessments before exposing rebuilt cash and journals. An unresolved assessment blocks
further fills, settlements and close. Account-level charges have no inferred strategy allocation.

### File-backed trade-fill journal (no Postgres)

Set `Execution:TradeFillLedgerPosting:Store` to `File` to post paper fills without Postgres.
`Postgres`, the default, keeps the behavior described above. File mode needs `Enabled`,
`AggregateId`, `PeriodId`, `LedgerBookId` and an `ExpectedPeriodVersion`; use `0` when there is no
Postgres period. Fills still flow through `LedgerPostingConsumer`, the WAL handoff store and the
same `DurableLedgerPostingTarget` → `GovernedTradeFillLedgerPostingTarget` chain, so
posting-identity collisions, equivalent retries and replay comparison behave as they do on
Postgres. `FileTradeFillLedgerJournalStore` keeps each posting scope under
`{DataRoot}/execution/trade-fill-ledger/file-ledger/{sha256(scope)}/` in two parts:

- `journal/` is a hash-chained `FileLedgerJournalLog` of the journal entries.
- `envelopes/` is an fsynced WAL holding each entry's aggregate, period, command, policy, rule and
  source identities. Each envelope is bound to its entry by the SHA-256 of the entry's journal
  JSON. The envelope is written first, so a crash between the two writes leaves only an orphan
  envelope. The orphan is superseded when the fill is replayed.

Before the host starts, `FileTradeFillLedger.VerifyBeforeHostStartupAsync` rebuilds and verifies
the journal and its envelopes. A broken chain or a missing or mismatched envelope stops startup.
File mode has these limits:

- It supports only the journal-only protocol (v1). `CanonicalAccounting` is refused at
  configuration time.
- It posts to an unbound ledger: journals must balance and have unique IDs, but no per-line currency
  detail is required. This matches what the Postgres store accepts for v1.
- Paper financing accruals are not posted, because they validate against Postgres periods and books.
- Each posting scope is bound to the backend that first acknowledged its fills. The binding is
  recorded in `ledger-backend.json` in the scope's handoff directory. Handoff data written before
  this binding existed is treated as Postgres. Switching `Store` for an existing book, period and
  aggregate is refused at startup, because fills already acknowledged by the other backend would be
  missing from the new journal. Use a new scope, or migrate the journals explicitly.
- Paper sessions still record the posting scope without a financing service, so after a book or
  period rollover, sessions from the prior scope stay read-only.
- The store is not registered as the host `ILedgerJournalStore`. Book, period, tax-lot and scoped
  query features stay Postgres-only, and so do the run-ledger read APIs below.

`POST /api/portfolio/import-runs` retains an immutable broker snapshot before subscription effects
and optionally prepares one opening-balance draft. Reusing the run ID resumes its checkpoints;
different content under that ID is refused. Opening balances require complete cash, quantity,
currency and cost evidence. The supported opening slice is unit-priced equities in one currency;
derivative multipliers and missing tax-lot history are not inferred. Review, approval and posting
remain ordinary journal-workbench actions. The atomic posting boundary rechecks the opening
cutoff and rejects overlapping originating activity. The cutoff is a calendar date: same-day
post-snapshot trading requires a future timestamp-cutover treatment.

### Daily broker-to-ledger comparison

`Ledger:DailyReconciliation` configures `UtcHour`, `RetryMinutes` and explicit `Targets` containing
tenant, company, fund and account identities. The shipped host loads it from the config file or from
`Ledger__DailyReconciliation__*` variables at startup. With no targets, no account is compared. The
same worker checks retained paper sessions once a day, with or without targets, and `UtcHour` sets the
start of both.

**Listing targets starts scheduled comparisons at the next restart.** Earlier builds ignored
this section, so check for targets that were configured earlier. An out-of-range hour or retry
interval, or an incomplete or duplicate target, stops startup.

Each daily run reauthorizes retained ownership, uses a stable operation ID across restart, and
compares through the existing persistent break queue. It never resolves or signs off a break. When the
retained broker observation is older than `ProviderStaleAfterMinutes` (30 by default), or the last sync
returned no portfolio, the worker first syncs the linked broker account as the fund's owner. If that
sync fails, the target is retried at each `RetryMinutes` until the last attempt of the UTC day, which
compares the older observation and reports it as stale. An attempt whose next retry would fall within
about two minutes of midnight UTC counts as the last one. An account with no saved broker link that has
never synced is not synced: Meridian could only guess its broker account from the fund account's own
details. An activity-only source such as a FIX drop copy never returns a portfolio, so its activity
alone counts as current: the comparison runs without waiting for the last attempt and still reports
that the broker balance is missing. Posted cash and canonical lot quantities/costs are separate
comparison evidence; missing or unsupported lot history is shown as unavailable rather than becoming
a zero position.

A comparison reports a match only when independent evidence was compared:

- Balances written by brokerage sync or Plaid come from the institution, so they never stand in for
  the internal ledger. When no other balance exists for the latest recorded date, the run is blocked.
  An older internal balance is not substituted.
- A posted cash, quantity or cost line that cannot be compared blocks the run. Today that
  includes any position that was partly or fully sold, and any option, bond or crypto holding, so an
  account with one of these stays blocked and gets two review cases for it on each as-of date.
- A break gets its own case for each as-of date, because hard close selects cases by exact date. A
  changed amount on either side, a changed dividend or other event amount, or a break found by a later
  sync after its case was resolved also opens a new case. Earlier cases are never edited, so a break that persists for five dates leaves five cases to
  resolve.

A failed daily attempt retries against the evidence available at that time. A failed ownership or
ledger-book read, and a journal posting that lands during the comparison, are retried too. A blocked
result is final for that UTC day and is logged as a warning. An operator-supplied operation ID still
refuses changed evidence.

These limits remain:

- **A missed day is not caught up.** The worker looks only at the current UTC date, from `UtcHour`
  to midnight. That is one hour at the default. Retained broker evidence is the latest sync, not a
  historical position.
- **A manually entered balance counts as independent**, whatever its true origin.
- **Balance and broker-sync dates are not checked against each other.**
- **A break with only one known side keeps its open case** when that figure changes on the same as-of
  date, so the case can show an earlier amount.
- **A broker cannot change an amount under an activity ID the sync already accepted.** The sync refuses
  the new data and the run reports stale evidence. A correction under a new ID gets its own case.

An `UtcHour` before the market close also makes the paper-session check log a retry warning at each
`RetryMinutes` interval until the close.

### Run-ledger reads

Run journal queries are available under `/api/workstation/runs/{runId}/ledger`: `entries`,
`accounts`, `trial-balance/as-of`, `running-balance` and `symbols/{symbol}`. Paper/live reads can
rebuild from authorized posted journals carrying the exact `strategy.runId`, strategy and account
provenance. An unspecified book selects only a unique primary book; parallel accounting bases
are never added together. Existing WPF run-ledger views consume the shared summary.
In-memory ledgers filter on the same tag through `LedgerQuery.RunId` (exact match on
`LedgerQuery.StrategyRunIdTag`); the run stays a tag, not a metadata field, so retained journals
compare unchanged on replay.

`POST /api/workstation/runs/{runId}/ledger/export` and
`POST /api/ledger/periods/{periodId}/journal-export` produce CSV or Parquet journal lines.
Requests select the format and may supply a complete account-name mapping. Missing mappings
refuse export. Original accounts, IDs, metadata, dimensions and currency envelopes remain in the
output; external mapping does not modify the source journal. Monetary columns use invariant
decimal text in both formats to preserve precision. JSON audit envelopes use generated contexts.
The MCP ledger tools use these authenticated, scoped read APIs.

The read-only completeness control at
`GET /api/ledger/books/{ledgerBookId}/periods/{periodId}/completeness` compares independent,
explicitly selected source populations with their required journal purposes. A fill can require
both a trade and a commission receipt. Missing, duplicate, unlinked and wrong-scope journals are
reported separately. Unsupported source versions or absent ownership bindings leave coverage
incomplete; an empty journal never proves an empty source population.

## Close snapshots and subsequent corrections

Migration `V_ledger_068__period_close_snapshots.sql` adds immutable close snapshots. Hard close
captures the ordered posted journal population and content hash in the same transaction as the
period transition. History fences, the accounting audit chain and temporary-account balance
checks remain in force. Retrieval verifies the stored hash and declared scope; reopened periods
retain their earlier close versions. `GET /api/ledger/periods/{periodId}/close-snapshot` exposes
the authorized snapshot without changing period state.

`POST /api/ledger/period-adjustments/prepare` prepares a source-linked inverse in an explicitly
selected current open period, preserving the closed source journal. Native-currency period-end
marks can opt into next-period reversal preparation; the default carrying-value-delta policy
remains available. `/api/ledger/period-adjustments/schedule-mark-reversal` retains the exact
source/target policy before its due date and uses the existing automated-journal scheduler to
prepare the draft. A prepared or scheduled draft grants no approval or posting authority.
Foreign-currency correction preparation and automatic rerouting of an unposted late fill are
outside this treatment and fail closed; they must not silently lose FX or source evidence.

Declared journal lines must share one functional currency and match the retained book currency.
A fully declared single-transaction-currency journal must also balance its original amounts.
Legitimate FX exchange journals retain their differing original currencies and recorded rates;
unlike nominal amounts never satisfy the functional balance check. Legacy currency-blind history
retains its explicit compatibility path and governed backfill workflow. Lending now supplies
explicit currency envelopes through the shared journal boundary.

Basis-aware postings are still policy-engine evidence, not certified GAAP, tax, cash, or statutory
reporting. Operator-facing reports should describe balances as "basis per configured policy" until
reviewed by a qualified accountant.

## Acquisition and Disposal Reference Authority

New `AtomicTaxLotJournalCommand` acquisitions and disposals require positive
`AtomicLotReferenceVersions.SecurityMasterVersion` and `BookPositionVersion` assertions.
`AccountingPostingCandidatePostService` derives them from the retained approved event spine,
not from caller defaults or descriptive journal tags. The immutable atomic fingerprint binds
both values; the approved spine retains their source evidence.

After resolving exact replay, the serializable posting transaction holds the ledger book and
period, then locks the Security Master and book-position rows before selecting or changing lots.
Both reference providers must be PostgreSQL stores in the same database as the ledger. A governed
journal effective date is required for the position check. The versions, Active/effective reference
state, Long or Asset position and complete ledger-book context must match. Position status uses
ordinal case-insensitive equality with `Active`, matching candidate validation; inactive and other
statuses remain refused. An acquisition may state a `Face` quantity basis only when the locked
security's catalog lot unit is `FaceValue` (`LotQuantityBasisRules`); a `Units` basis is accepted
for every class, so a face-value class posted without face-value terms is unaffected. The acquisition currency
must match Security Master; a disposal may retain
the existing supported transaction/functional currency distinction. These checks and locks
remain in force until the journal, lot mutations and audit record commit together. Rejected or
cancelled postings leave no new batch and do not reserve the retry identity.

The nullable field is omitted from JSON and the fingerprint when absent. Existing receipts
therefore keep their exact identity, including after restart or reference changes. The posting
service can reconstruct that historical shape only when its complete fingerprint matches the
retained receipt. A new receipt cannot remove or change its versions under the same identity.
When a separately composed journal store does not support the optional atomic receipt read, the
service forwards the complete versioned command to the atomic writer. An unavailable receipt never
authorizes omission of the reference versions: historical replay requires a readable exact receipt,
and the atomic writer still rejects changed fingerprints or stale authority. Other read failures and
cancellation propagate normally.
Other mutation kinds continue to use their existing typed reference instructions and reject an
extraneous acquisition/disposal version assertion on a new posting.

No schema migration or browser/WPF request change is required. Deploy the producer and storage
guard together and drain older writers: newly submitted commands without the retained versions
are refused. Short opening/cover authority and consumer cutover remain separate LOT work.

## Canonical Lot Direction

`OpenLotDirection` separates position direction (`Long` or `Short`) from non-negative
lot quantities and carrying basis. `OpenLotAcquisitionDto.Direction` defaults to `Long`;
the default is omitted from JSON so historical long-lot payloads and atomic-command
fingerprints retain their existing shape. A non-default direction participates in the
immutable command fingerprint. Relief calculations require a single direction per pool.

This contract does not enable short accounting. New canonical postings and direct lot
saves currently admit only `Long`; acquisitions also require an asset ledger account.
The event spine and legacy-lot backfill reject short or liability positions before they
can be interpreted as long acquisitions or disposals. Exact committed long-lot replay
continues to resolve before new-posting admission checks.

Short lots are refused by the current long-lot disposal, amortization, capital-return,
successor and realized-tax paths. Opening journals, cover economics, position authority,
tax evidence and certified Execution/Backtesting consumer parity remain prerequisites
for enabling short posting.

Legacy-lot backfill accepts reviewed source facts only while the ledger book, Security Master,
book position and lot remain locked in the same PostgreSQL transaction. Both accepting evidence
and applying it require PostgreSQL reference stores in the ledger database. A missing provider,
different database or stale version blocks the new operation without enriching the lot or
reserving its receipt identity. Previously committed exact receipts replay before current
reference checks; later reference changes do not rewrite historical acquisition evidence.
Canonical posting uses the same book-before-reference lock order even when tenant enforcement
is disabled for compatibility. Exact committed posting replay remains ahead of that new lock.

## Ledger Book Service

`ILedgerBookService` is the application-facing contract for the multi-ledger workflow. The
Postgres implementation is backed by `ILedgerJournalStore` and supports:

- Creating, loading, and listing books scoped to fund-structure nodes.
- Creating parallel books for `Primary`, `Gaap`, `Cash`, `Tax`, and `Statutory` basis policies.
- Creating and listing accounting periods, including open-period enumeration.
- Soft-close and hard-close period transitions with optimistic-version persistence.
- Completed-period summaries containing trial balance rows, debit/credit totals, net income,
  period-on-period variance, open reconciliation break count, and sign-off status.
- Period-close operator work items routed to Accounting with the `FundReconciliation` page tag,
  machine-readable required sign-off role, tolerance profile reference, and sign-off status.

The UI host maps:

- `GET /api/ledger/books`
- `GET /api/ledger/books/{ledgerBookId}`
- `POST /api/ledger/books`
- `GET /api/ledger/periods`
- `POST /api/ledger/periods`
- `POST /api/ledger/periods/{periodId}/close`
