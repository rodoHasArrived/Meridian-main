---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-STORAGE
path: src/Meridian.Storage
status: active
owner_lane: Accounting and Ledger
last_reviewed: 2026-11-25
---

# src/Meridian.Storage

[Verification of retained pricing decisions](../../docs/architecture/modularity-economics.md)
uses the recorded source hierarchy and evaluation time.

Asset Operations compatibility writes share economic-state version admission rules across
in-memory and PostgreSQL stores; locking and transactional persistence remain backend-specific.
Both require a nonempty subject security ID and reject reuse of a projection run ID with a changed
lineage payload.

[Guarded retention](../../docs/architecture/storage-design.md#2a-dependency-aware-market-data-disposal-implemented)
uses a shared sweep for scoped desktop requests, the writer and scheduled maintenance.
Preserve root-level continuity checkpoints with their owner files and receipt logs. A standalone JSONL sink
without the assessor keeps data even under capacity pressure. The byte target is best effort.
See `HostRetentionCoverageTests`, `MarketDataDispositionTests` and `JsonlAppendStreamTests`.

Factor observations use the append-only table from migration 078. Every PostgreSQL writer must use
the same schema and per-security transaction lock. Deploy all writers together. The recording stamp
is the database clock or one microsecond after the previous stamp, whichever is later. Tied historical
rows keep their UUID order. The recovery query reads a page and looks up the previous observation per
effective date, including predecessors outside the page. Exception inserts share the queue transaction
lock from migration 077 and match the category, security and event UUID suffix even for closed cases.
No schema migration is required. Page sizes bound returned rows, not the cost of sorting one security's
history or locating cases by suffix. Measure these queries before adding indexes.

Archive audit verification streams one captured chain-log generation instead of materializing
the entire log before checking its first entry. It retains every source-file, entry-hash and
predecessor check, preserves first-failure evidence, and treats requested cancellation as an
interruption. The internal `CapturedReadStream` also supplies the catalog's existing finite-read
boundary: growth cannot extend the captured input, and premature EOF fails. Audit readers own
their handle and allow atomic replacement; catalog callers retain their existing ownership.
See the [measured runtime review](../../docs/engineering/runtime-audit-performance-review-2026-12-10.md)
for the synthetic workload, results and platform limits.

Backfill batch receipts optionally retain market-data input evidence. The existing content address
binds repair purpose, repair operation identity and quality snapshot before rows receive that
revision ID. Tampering with those facts invalidates the receipt. Older receipts omit the optional
member and keep their existing content addresses; absent quality or repair status remains unknown.

Historical bar evidence retains the precise OHLC price basis through JSON, batch row digests and
Parquet. Known basis declarations change row identity even when numeric prices coincide; Unknown
keeps the legacy row digest. Parquet historical-bar v2 files retain readable `PriceBasis` plus the
legacy flag, while existing v1 files remain unchanged and discoverable. Catalog date parsing accepts
both filename generations. Structured research exports retain basis companions with exported OHLC;
legacy data is explicitly Unknown. See the [migration notes](../../docs/development/provider-implementation.md#historical-price-bases).

Security Master migrations 085 through 088 add indexed identifier lookups, retained conflict
decisions, file review evidence and withdrawal reasons. Apply the historical cash-flow and
quote currency migrations (083 and 084) first. Governed creation, identifier replacement
and restoration take ordered PostgreSQL transaction locks on normalized identifier
claims. Provider names form part of the key only for provider symbols. The ownership check
runs again after the locks are acquired and before the event and projection commit together.

For a request naming a particular feed, `FindExactIdentityClaimsAsync` checks the normalized
provider across identifiers and enabled aliases. Two active owners prevent a match. A missing
feed stays missing. For a canonical ticker request, `FindIdentityClaimsAsync` considers every
feed. Both paths use the indexed claim set. The dated compatibility lookup can backfill an
identifier before its first recorded assignment only when the assignment has begun and the
entire claim history identifies a single owner. It cannot extend a closed interval or fill
a gap between assignments.

The storage method `GetByIdentifierAsync` preserves the ranked projection lookup for legacy
callers. It prefers identifiers over aliases, primary assignments over secondary ones and
newer start dates over older ones. The lowest security ID breaks ties. Public resolution
and trading check all eligible owners before accepting an identity.

Retiring a security preserves existing lot keys. A disposal, paydown, capital return or
predecessor relief can reduce an existing position after the identity, version, book and
remaining lot checks pass. Purchases and new successor lots still require an active security.
See [Security Master repairs and evidence](../../docs/operators/security-master-repairs-and-evidence.md).

Security Master migration `070_rate_repair_governance.sql` stores immutable rate-repair batch
manifests and versioned per-item progress. Triggers reject manifest UPDATE/DELETE/TRUNCATE and
progress DELETE/TRUNCATE. The scoped schema-control waiver covers only the lexical TRUNCATE in those
rejection triggers.

Security Master migration `069_security_revision_review_context.sql` adds the governed revision's
maker, first submitter, optional repair batch/evidence binding and reviewed impact-receipt binding,
with checks and a trigger that keep them write-once. Legacy rows keep unknown maker/submitter.
`IImpactDependencyGuard` on `PostgresLedgerJournalStore` takes a short, tenant-checked share lock
over ledger dependency tables while a reviewed revision finalizes. `PostgresSecurityMasterMutation`
lets canonical event/projection reads and writes join an active mutation transaction, records the
canonical fence held by a reviewed publication and defers derived work until the outer commit.

Ledger migration `V_ledger_084__security_revision_workflow_scope.sql` replaces the open-workflow
unique index in one transaction: a workflow whose `purpose` is absent or `Close` keeps account/period
uniqueness, and each `SecurityMasterRevision` subject is unique by its revision UUID. A check refuses
unknown or explicit-null purposes and incomplete subject authority, and a trigger keeps purpose,
subject, evidence and a revision workflow's accounting scope immutable. No rows are deleted or
rewritten. The scoped schema-control waiver explains the index replacement; it authorizes neither
live execution nor data deletion.

PostgreSQL `GetCurrentDetailsAsync` accepts at most 256 input IDs before deduplication.
A prepared reference lookup must match an identifier against the terms of the same revision.
At READ COMMITTED, one pooled connection can return old terms and a newly committed ticker.
The four SELECTs now share a REPEATABLE READ snapshot for committed IDs. Separate batches
can see different commits. The active mutation's own ID stays on its serialized READ COMMITTED
lease. Projection and alias writers both update the parent tuple, so the reader compares
its PostgreSQL `xmin` before and after assembly, retries that read once on change, then
reports a mutation conflict on a second change. Other IDs cannot see local writes.

`SecurityMasterPostgresBatchTests` commits an amendment after each of the first three SELECTs
in turn. A single statement with aggregated children would also provide one snapshot but would
require new decoding and ordering logic. A projection version check misses same-version
replacements and independent alias changes, and even an uncontended check adds a fifth query.
The snapshot preserves the existing 48 data queries for 3,000 IDs, with transaction completion
adding a round trip per batch.

Security Master projection storage composes one `SecurityTermsStorageContribution` for each of
the 32 asset classes through `SecurityTermsStorageModules` (`SecurityMaster/AssetPacks/`). A
declarative class contributes its `SecurityTermsProjectionDescriptor`; Option and CustomAsset
contribute their existing hand-written writers with a stated reason. `SecurityTermsProjectionRegistry` keeps its public members and fan-out
order over these contributions. Composition refuses a catalog class without a contribution, a
duplicate, or a disposition that differs from the catalog's `ProjectionKind`. Tables, columns and
migrations are unchanged. `SecurityTermsStorageModuleTests` covers the composition.

The backfill status store exposes a legacy summary only for a raw snapshot written without a
provenance receipt. Reads of retained results continue to enforce tenant visibility.

The `Meridian.Storage` assembly owns storage primitives and does not depend on Ledger or Reporting.
Business adapters whose source remains under `Ledger/`, `Reporting/`, Security Master and other
business folders compile through linked items in `Meridian.Storage.Accounting`. The workflow
notes below cover these retained source paths; they do not move business ownership back into
Storage primitives.

Position snapshots preserve reviewed preparation lineages alongside economic-state history.
Historical reads still exclude lineage effective after their requested date.

`IInstrumentPositionProjectionStore.GetBookAsync` enumerates retained holdings begun by an observation
date, including expired holdings with potentially unpaid receipts. Its in-memory and PostgreSQL
implementations bound economic-state history by that date and isolate the exact book; PostgreSQL
uses a repeatable-read transaction. The shared receipt source separately verifies canonical book
ownership and accepted projection evidence before deriving amounts. These source paths compile in
`Meridian.Storage.Accounting`. See [book receipt operations](../../docs/operators/book-receipt-queue.md).

`FileBondMarketDataStore` retains host-local typed bond market observations in hashed tenant
partitions with process-wide file leases, atomic publication, content validation and immutable
source revision identity. This store does not publish prices or post journals. Signed curves use
the existing PostgreSQL curve authority: each definition's immutable `rate_policy` is included in
identity comparisons and governance evidence; legacy definitions retain their default policy.

`FileBondProviderResponseStore` archives exact provider JSON text as UTF-8, addressed by its SHA-256
inside hashed tenant/company partitions. Immutable atomic publication supports concurrent retries;
scoped reads verify original content and metadata hashes and refuse corruption. Typed FRED inputs
pin their first retained response while later overlapping fetches retain their own response evidence.

Fixed-income stores retain scoped monitoring, saved runs and reviewed performance transaction
populations. Account revision authority and curve-policy migrations preserve earlier rows; coupon
recognition receipts participate in the existing governed journal/lot transaction. Restore retained
evidence on corruption rather than recreating empty history. See [bond operations](../../docs/operators/bond-workflows.md).

Coupon and terminal-principal writers take a history lock before any authority read. Ordinary
journal writers take the compatible writer mode, so unrelated ordinary writes can proceed while
coupon history remains stable through its validation and commit. Both ordinary and atomic entry
paths select the lock mode before reading; stale serializable snapshots still fail explicitly.

`AnalysisExportService.WriteInvariantTextTableAsync` writes schema-preserving text tables as CSV,
XLSX, Parquet or Arrow. It owns format IO, formula-safe spreadsheet escaping and checksums without
interpreting accounting records. Ledger-backed `ExportLedgerAsync` projections are extension methods
compiled by `Meridian.Storage.Accounting`, keeping the primitives assembly independent of Ledger.

The [exact Parquet operator guide](../../docs/operators/research-working-sets.md#exact-parquet-market-data-exports) describes event-specific
artifacts, the DECIMAL(38) admission limit and the manifest-bound Python loader.

The `arrow-feather` analysis profile preserves signed Int64 values and exactly admitted CLR
decimals through Apache.Arrow 23.0.0 Decimal128/Decimal256 arrays. Numeric precision and scale
are inferred from the complete column; a later unknown column or incompatible type fails the
staged export instead of dropping or coercing values. Missing known fields remain null. The
generated PyArrow loader checks schema/component attribution, widens compatible decimal columns
and preserves nullable integers in pandas. Invariant text-table exports retain their supplied
string schema. See the [exact Arrow acquisition assessment](../../docs/engineering/open-source-acquisition-2026-12-11/README.md)
for supported ranges, consumer requirements and executed conformance evidence.

The business adapters in the linked business folders (see the assembly-boundary paragraph above)
compile into `Meridian.Storage.Accounting`; generic storage primitives remain in `Meridian.Storage`.

`Ledger/FileTradeFillLedgerJournalStore` is the file-backed journal for execution trade-fill postings
when no Postgres ledger is configured (`Execution:TradeFillLedgerPosting:Store=File`). It holds
journal entries in a hash-chained `FileLedgerJournalLog`, and each entry's posting envelope (aggregate,
period, command, policy, rule and source identities) in a separate fsynced write-ahead log. Each
envelope is bound to its entry by the SHA-256 of the entry's journal JSON. The envelope is written
first, so a crash between the two writes leaves an orphan envelope that is ignored on load and
superseded on replay. The store implements only the append, aggregate and period reads, and
posting-identity collision lookup that `DurableLedgerPostingTarget` uses. Books, periods, tax lots
and adjustment approvals throw `NotSupportedException`, and the store is never registered as the
host `ILedgerJournalStore`. See
[the reference](../../docs/reference/ledger-journal-store.md#file-backed-trade-fill-journal-no-postgres).

The linked ledger adapter commits immutable native balance checkpoints with governed book
hard-close events and their audited digests. Its as-of balance capability combines the retained
prefix with a verified journal tail in one repeatable-read transaction, preserving reopened and
backdated activity, future-dated postings, exact dimensions and known zero accounts. See the
[accounting adapter guide](../Meridian.Storage.Accounting/README.md#durable-balance-checkpoints)
for the audit boundary and compatibility-store fallback.

Intercompany accounting profiles link to the canonical legal registry through exact approved
GUID/version/payload-hash pins. Legal terms and independent legal approval remain in that registry;
profiles own operational templates, party-book/account mappings and bounded validity only. Native
legal line dimensions and accounting-profile dimensions remain separate through storage, review,
source evidence and both workstations. See [the implementation plan](../../docs/engineering/plans/intercompany-entity-controls.md).

Reporting cutovers retain immutable previews/receipts in ledger migration 065 and fence activation
against the ledger append audit head. Migration 066 preserves ordinary/source book uniqueness while
allowing distinctly named Fund/Primary books only for exact governed consolidation policy pairs.

Intercompany storage retains append-only account-role revisions, atomic source-journal proposal
intent, approved FX revisions and legacy-attribution sidecars over exact immutable journal digests.
PostgreSQL supplies authority leases through financial commit; file stores provide durable local/demo
parity without a production or cross-process fencing claim. Migration keeps old journal/evidence
bytes and refuses unresolved history. See [the operator procedure](../../docs/operators/intercompany-entity-controls.md).

`PostgresIntercompanyBalanceConfirmationStore` (ledger migration `073`, rewrite and truncate refused)
and `FileIntercompanyBalanceConfirmationStore` retain every confirmation version append-only under
an expected-version check. See [reciprocal balance confirmation](../../docs/domain/intercompany-agreements-and-entity-lifecycle.md#reciprocal-balance-confirmation).

`PostgresIntercompanyAccrualScheduleStore` (ledger migration `076`, rewrite and truncate refused) and
`FileIntercompanyAccrualScheduleStore` retain accrual-schedule versions append-only and tenant-scoped. See
[opt-in accrual schedules](../../docs/domain/intercompany-agreements.md#opt-in-accrual-schedules).

Entity lifecycle history uses immutable tenant-bound timeline revisions and authority leases.
Ledger migration 061 initializes existing books in `LegacyWarning` and stamps new books
`Enforced` at insertion. Activation recomputes migration preflight while holding its authority
leases and retains an immutable receipt. Every booked append, including ambient transactions
and atomic lot posting, requires a matching posting-authority scope retained through commit.
Controlled-close authorizations bind an approved draft's economics, evidence and version;
they permit no edits to posted journals. Unmapped historical periods retain explicit warnings.

`JsonlStorageSink.AppendAsync` acknowledges an event once it is buffered: a failed size-triggered
flush is logged and left for `FlushAsync` or the periodic flush to retry and report, so a caller
that retries failed appends cannot write the same event twice. Every failed write (excluding
cancellation) is counted in `mdc_sink_write_failures_total{sink="jsonl"}` and the sink's
`WriteFailures`; `MeridianSinkWriteFailing` alerts on a sustained rise.

JSONL and Parquet sinks retire empty partition buffers after successful flushes. Admission and
retirement share the buffer lock, so a producer holding an evicted buffer retries admission to
the current buffer. Failed flushes restore their batches and retain the buffer. Parquet filenames
and policy directories both use the event's UTC date.

`ParquetStorageSink` flushes append to an hourly part file beside the day file
(`{day file}.h{HH}.{instance}-{seq}.parquet-part`), so each copy-on-write append copies at most an
hour of rows; appending straight to the day file copied the whole day's file on every 5-second
pipeline flush and left thousands of one-flush row groups. When the hour closes, or on disposal,
each part is merged into the one-file-per-day `*.parquet` file as one row group by the same atomic
copy-plus-rename, then deleted. The day file's footer lists merged part names under
`meridian.compacted-parts`, so a crash between merge and delete never merges rows twice. Parts left
by a stopped process are adopted once they are two hours old. The `.parquet-part` extension keeps
query, export, retention, quota and tier services on day files only, so a day file trails the
newest rows by up to about an hour; JSONL remains the real-time copy. Historical bars are backfill
batches rather than a streaming flush, so they append to their day file directly, where the v2 bar
schema's legacy-file handling applies.

The v2 bar file stores OHLC and volume as `DECIMAL(38,18)`. A bar that needs
more than 20 integer digits or more than 18 fractional places uses the existing
`*_historicalbar_v3_*` envelope file, as do bars with non-default window evidence.
The same session can have both files. When reading with DuckDB, include all
versions with `union_by_name = true`. Select the fields present in the dataset.
A single-version glob may have only one representation. For rows with
`PayloadJson`, read that
whole event with `StoredMarketEventJson.Deserialize` and use the bar's `Quantity`.
For typed rows use `Volume`. Merge by session and bar sequence after decoding.
Selecting only the typed columns misses envelope values. If a calculated value
such as notional overflows, the envelope retains the source fields and omits
change percent, typical price and notional. WAL, JSONL, backfill and external
replay sorting use that same fallback. Existing files are unchanged.
Earlier lost digits can only be recovered from retained source evidence.

Typed quote and order-book files are named `*_bboquote_v3_*` and `*_l2snapshot_v3_*`. Their `Spread`,
`BestBid` and `BestAsk` are empty when the market had none. Files without a version in the name store
those as zero; they stay readable beside the new ones and are never rewritten.
Readable files with an incompatible schema stay in place. The sink fails that append and keeps
the batch for retry. Access errors also leave files in place. Damaged files can be quarantined as
`.corrupt-*`.

When a composite sink tracks WAL positions, the same
atomic publication records each historical batch's exact positions in the day footer. A restart
uses the WAL generation and those positions to distinguish a missed delivery from an identical
bar at another sequence. Late standalone appends preserve that evidence. Old files without this
metadata remain readable and cannot prove which uncommitted WAL records they contain.
Writers lock the logical day before taking the seal lease and hold that exclusive `.append-lock`
handle across copying and replacing the file. Each tracked batch has a name in the same footer
list as a compacted part, with matching WAL positions.
The empty lock file is reusable. Cancellation or a five-minute wait limit leaves the batch
buffered for retry. A committed sequence can still be checked for a pending sink backlog.

`CompositeSink` in `FailOnAnyFailure` mode
retains per-child acknowledgements for the same in-process event admission, preventing retries
from re-appending to successful children; this is not cross-process replay deduplication.
With a backlog directory, a failed child flush counts towards that child's circuit breaker while
another child stores the events; a fault shared by every child opens no circuit. Only a successful
flush clears the count: an accepted append says nothing about a buffering sink that cannot store.
Once the circuit opens, the child's unflushed events are recorded in its backlog and the healthy
children keep committing. A child that implements `IReclaimableStorageSink` (Parquet and
JSONL) gives those events up as they are recorded, so writing its buffers at shutdown cannot store
them a second time. JSONL events that reached a file but were not confirmed on disk stay recorded,
and a restart before the next good flush delivers them again. Composites without a backlog keep reporting every failed flush.
`CatalogSyncSink` carries whole-file counts and ranges across flush windows and restarts, with
directory indexes persisted when a file first enters the catalog.

`ListTaxLotAccrualSnapshotsAsync` reads one tenant/book/security/position scope under repeatable
read. It reconstructs daily open shares and pre-paydown interest factors from retained mutations,
including the final interest day of a fully paid-down lot. It preserves same-day disposals and
refuses incomplete quantity histories or missing acquisition face terms. The read does not
change posted journals, lot facts or current concurrency versions.

Ledger-period reopen and shared instrument-role approval validation reject reserved W14 preparer
assertion references before governed writes. Instrument-role validation applies to both in-memory
and PostgreSQL projection stores. A preparer assertion cannot supply ordinary write approval.

`ILedgerSecurityEntitlementInventory` adds a complete, unpaged book/security inventory for bounded
cash-dividend eligibility. The PostgreSQL reader requires exact authenticated tenant/company book
ownership, inspects all book lots for unidentified legacy positions, verifies acquisition journals,
and reconstructs dated quantities with the existing retained mutation-history rules in a repeatable
read transaction. Its retained population and hash include later-disposed lots when held at the
cutoff; missing identity, acquisition or historical quantity facts fail closed. Existing account and
position lot-read APIs keep their behavior.

The separate economic-attestation store also reads every retained processing option and evidence
record for the exact tenant/company case version. That repeatable-read snapshot supports explicit
case-fact exclusions without inferring tax or election terms from freeform document prose. Its
content digest excludes workflow-only case-version increments so recovery after an attestation
stage can reuse unchanged source facts.

The bounded W14 cash-dividend path uses a native PostgreSQL book declaration, separate immutable
capacity reservations, and a sealed invocation lease. Migration 066 preserves ordinary approval
rows and adds distinct preparer receipts and posted proof. Source ex-date fixes the monthly bucket;
provider aliases cannot move a retained event into another bucket. Exact reaffirmation reuses its
reservation, while rollback or withdrawal never releases uncertain capacity. Declaration withdrawal
serializes with the journal, both lifecycle stages and the case receipt in one database transaction.
Posting locks run in this order: economic owner scope, complete-book entitlement advisory lock,
ledger book row, Security Master parent row, canonical security chain, and exact case. Parent-row
share authority freezes current security metadata; the existing chain lock prevents cancellation
or supersession. Ordinary journal, lot, backfill, position and book-specific accounting-configuration
writers take the matching shared lock first, keeping the exact promoted account/rule binding
stable through posting as well as the inventory.
The producer also rereads the retained candidate's dated ticker against the current native
Security Master identity and version in that held transaction; missing, ambiguous or changed
instrument authority refuses before the journal append.
Only that lease permits the native preparer-attested journal and spine append. Host policy defaults
off, and enabling the declaration requires a separately authorized explicit existing account/rule
binding. All receipts retain the original declaration, reviewed projection and evidence digest.
These new economic transactions use ReadCommitted after acquiring the exclusive tenant/company
scope lock: a queued command sees the preceding budget commit rather than retaining a snapshot
from before its lock wait. Exact case versions, the complete-book inventory lock, period-row
locking and the event-stream compare-and-swap remain enforced through the final commit. Ordinary
transaction isolation is unchanged.

Maintenance windows and trading-session checks use the configured `PrimaryTimeZone`,
including the starting weekday of overnight windows and the offset at each window boundary.
The scheduler scans deferred queue entries without blocking other due jobs, and counts running
admissions before case-history writes complete when enforcing scheduled-job concurrency.
Explicit `ExecuteJobAsync` calls retain their existing manual-execution bypass of window admission.

Date-only natural-language search filters use UTC midnight boundaries. Parquet timestamp-column
conversion shares the export timestamp parser, treating date-only strings and unspecified
`DateTime` values as UTC while preserving the instant carried by explicit timestamp offsets.

`PostgresIntercompanyAgreementStore` uses fund-structure migration `006`: a tenant-qualified head
points to immutable command snapshots, approved revisions, audit decisions and command receipts.
One command atomically checks its expected head and retains its result; command identities are
unique within a tenant. Database guards refuse history rewrites and tenant reassignment. Party
reads remain stable under entity authority locks; sorted shared agreement leases survive through
the ledger store's owned commit. Explicit references require that authority, while unsupported
caller-owned append paths refuse them. See [intercompany agreements](../../docs/domain/intercompany-agreements.md).

`PostgresIntercompanyRateFixingStore` (fund-structure migration `009`, rewrite and truncate refused)
and `FileIntercompanyRateFixingStore` retain every fixing version append-only and tenant-scoped under
an expected-version check. See [floating rates and reviewed fixings](../../docs/domain/intercompany-agreements.md#floating-rates-and-reviewed-fixings).

`LedgerOpenLotProjection` uses shared successor quote validation without rounding retained basis.
The exception still requires unit-successor lineage, an originating atomic mutation batch and a
retained basis adjustment; ordinary acquisitions retain exact quantity/price/basis checks.

`StorageCatalogService` publishes content-addressed immutable revisions containing the complete
manifest and directory indexes. Its current manifest remains compatible with catalog readers and
pins the exact retained revision digest. Publication compares the retained current generation under
a cross-process file lease; stale publishers fail explicitly. Restart verifies the referenced bytes
and ignores loose `_index.json` compatibility exports and unpublished candidates. Legacy migration
retains only the surviving complete catalog; corruption or missing revisions require recovery.
Mutations commit a complete generation before one in-memory publication, and file/metadata getters
return detached snapshots. Integrity verification is bound to the generation it inspected.
Compatibility exports rewrite only directories affected by a mutation. Root scans use the same
empty directory identity as updates and rebuilds; trailing root separators preserve containment checks.

`DataLineageService` and `MetadataTagService` fence read-modify-replace across instances and processes,
reload retained state under that lease, and publish only after durable persistence. Corrupt,
unsupported, incomplete or missing previously observed snapshots fail closed instead of erasing
history. Contention and cancellation do not publish unfinished writes. Focused synthetic coverage
lives in `StorageCatalogServiceTests`, `DataLineageServiceTests`, and `MetadataTagServiceTests`.
The catalog and provider-manifest/replay fixtures run in `tests/Meridian.Tests`; metadata, lineage,
and catalog-sink fixtures run in `tests/Meridian.Storage.Tests`. Shared compile ownership includes
both metadata/lineage partial files, so discovery does not split their fixture state across assemblies.

`FileProviderIntegrationManifestStore` stores identity decisions under each sync run's
`identity-decisions` directory. Entity locking protects append-only retention: identical retries
reuse the existing decision, while a changed payload under the same decision ID is refused.
Staged source records remain unchanged.

Security Master migration 065 adds nullable quotation evidence and an unconstrained `price_exact`
column for new CLR-decimal observations. The existing `price numeric(28,10)` column remains a
compatibility mirror, including its limit of eighteen integer digits; new values outside that
range are still refused. Reads and same-timestamp idempotence use `COALESCE(price_exact, price)`
so quotes that share a rounded mirror remain distinct. Existing rows keep null exact prices and
unknown quotation metadata: no missing historical digits are backfilled. Nullable metadata is
omitted from legacy canonical serialization, and retained receipt payloads and hashes stay unchanged.
Security Master migration 084 adds a nullable `quote_currency` to `security_raw_prices`. Null means the
source did not say; nothing is backfilled, and an unstated currency is omitted from serialized receipts,
so their hashes do not change. A retry that restates the currency is refused like any other change.
Curve point JSON can retain typed rate observations and reviewed construction
evidence; only evidence-bearing versions add it to content hashes, preserving legacy curve hashes.
Typed-rate retries compare all retained source and construction facts except retrieval time under
the curve row lock. A retry returns its original immutable version, hash and evidence, including
after a newer distinct publication; it never makes the older observation latest again.

Migration 100 makes PostgreSQL refuse updates, deletes and truncation of the event audit chain, its
genesis rows and the period close events.

Ledger migration 109 stores each change of a book's approval setting (`PostgresLedgerJournalStore.BookOperation.cs`) and
refuses updates, deletes and truncation. The posting guard accepts an adjustment its preparer approved only when the
setting is in force and the journal carries the self-attested tag.

Hard close now retains `LedgerPeriodCloseSnapshot` in the same PostgreSQL transaction as the
period transition, close event and audit fact. Migration 055 adds immutable, versioned snapshots.
The canonical source-generated payload includes the scoped book journal history through the closing
effective date, including opening history, closing entries, currencies, dimensions and source lineage.
SHA-256 verification precedes every read. Earlier-period fences and the audit boundary prevent a
concurrent posting from producing a partly observed close population. An exact lost-acknowledgement
retry returns the original close version; altered close commands conflict. Reopen/reclose retains
earlier snapshots. Pre-migration closes explicitly have no snapshot; they are never fabricated.

Focused coverage: `LedgerPeriodCloseSnapshotTests` includes deterministic hashing, scope/content
corruption, restart replay, immutable retention and rollback when snapshot persistence fails.

Portfolio opening balances recheck their account cutoff inside the journal append transaction,
after the shared ledger audit-head lock. Prior account activity at or before the snapshot date
blocks the opening; once an opening posts, backdated originating activity at or before that
cutoff requires a governed adjustment. Later activity and independently scoped accounts remain
eligible. This protects the approval interval and concurrent postings as well as draft preparation.
`ILedgerAccountOpeningStore` posts an account's opening cash and all its lots in one serializable
transaction. Such an opening names its closing statement date, and activity on the next day, when the
books start, is allowed.
`ILedgerPurchaseSetStore` posts the lots of one purchase in one serializable transaction, so a purchase whose cost
needs two or three lots is never half posted.
Declared line functional currencies must match the retained ledger book's base currency.
Mixed-security prior-period adjustments require the retained hard-closed root, exact same-book
predecessor, approved typed correction and complete native inverse. Rebook replacements balance
separately. The append holds the target update fence and a shared root fence through commit;
ordinary callers cannot enable per-line lineage using a prior-period key prefix alone.

`Export/LedgerJournalExporter` produces CSV and Parquet rows from immutable journal lines. It
preserves audit metadata, dimensional scope and transaction-currency evidence through source-generated
JSON envelopes; exports from retained `LedgerJournalEntryRecord` populations additionally retain
posting policy, rule, source event, period and approval metadata. Monetary columns use invariant
decimal text in both formats to preserve full decimal precision across readers. An optional external
account map must cover every exported source account; it never changes the original journal.

Security Master migration 062 now checks its apply conditions in the runner without changing
the shipped SQL: upgrades require explicit stopped-writer and retired-legacy-writer attestations,
hold source-table write locks through commit, and refuse the usual thirty-second command timeout
above one million identifier rows. Fresh installations and already-applied restarts are exempt
from upgrade attestations. See the [migration procedure](../../docs/operators/security-master-governed-edit-rollout.md#identifier-history-migration-062).

`BackfillStatusStore` keeps a verified coverage sidecar (`_status/backfill-symbol-coverage.json`, atomic write): per symbol, granularity, provider and feed, the session ranges whose bars were written. Backfill resume reads only this sidecar; the date-only checkpoint and bar-count sidecars remain for status surfaces and are not evidence for skipping. An unreadable or newer-format coverage file is treated as no coverage. `BackfillCoverageMath` owns the range merge and missing-range arithmetic.

Fresh fetches reset status checkpoints for the requested granularity and retain verified coverage
and batch receipts.

For a batch interrupted between sink confirmation and receipt publication, the durable dedup
ledger can confirm each exact versioned row while its entry is retained. Replay discovers
market-data files using the storage catalog's reserved-directory exclusions.

Each durable historical response has a content-addressed batch receipt. It records the request,
actual provider, row count, hash, and observed sessions. An identified exchange calendar supplies
expected sessions. Incomplete intervals can resume around already verified sessions, including
interior holes. Backtests retain the consumed revision links and expose incomplete or unknown
coverage in the run disclosure.

`JsonlBackfillBarWriter` gives every granularity its own file prefix (`bar_4hour`, `bar_weekly`, `bar_monthly` alongside the existing ones) and throws for an unknown granularity instead of writing it as `bar_daily`.
It skips a daily, weekly or monthly bar that repeats its source's last values, stores other values as a
version with `ReceivedAtUtc`, and extends a compressed partition through `PublishedJsonlArchive`, the routine
the live sink uses. `HistoricalBarVersions` holds the one rule for choosing a version on read.
As-traded bars use the version received last. Adjusted bars keep the original until one download has fetched
the whole series again: `SeriesDownloads` keeps what each refreshing download returned under
`_status/series-downloads`, and a reader uses it for every session or for none. The download must cover the
series from the reader's first day to the day it ran. A session it did not return is left out with a warning,
because it is still on the old price scale.
A backtest records the receipt time its data reached (`DataReceivedThroughUtc`). Running it again with that
cutoff leaves out everything received later, so it reads the versions the first run read. Data without a
receipt time is still read, with a warning. The cutoff does not cover Security Master records.

It writes each bar as a `MarketEvent`, the record replay reads, naming the bar's own source (the
provider when the bar names none or only an aggregator). Versions before December 2026 stored the
bare bar instead, which replay refused. Those files stay as they are and are read in place:
`StoredMarketEventJson` recognises a record that has every bar field and no event field, dates it by
its session, and still reports anything else as damaged. A later batch for the same session appends
to the same file, so one file can hold both forms.

A `HistoricalBar` carries no granularity, so only the file name (`BackfillBarFiles`) says that a
`bar_weekly`, `bar_monthly` or intraday file is not daily. `JsonlReplayer` and
`JsonlMarketDataStore` leave those bars out, log it and count them (`NonDailyBarsExcluded`).
`JsonlReplayer.IncludeNonDailyBars` returns them for raw file inspection.

`SharedStorageCoordinationStore` accepts an optional `TimeProvider` for lease expiry and takeover decisions (system clock by default).

Maintenance schedule and history stores bound their cross-process lock acquisition (default 30 seconds) and throw a `TimeoutException` naming the lock, instead of retrying forever during construction.

Archive maintenance status counts today's executions from the start of the UTC day rather than a host-offset-shifted midnight.

`CompositeSink` tolerates individual sink failures under `ContinueOnPartialFailure` only while at least
one sink accepts the write. When no sink accepts an append, or no sink can be flushed because every
circuit is open, it throws, so the pipeline never treats an unpersisted event as durable or truncates
the WAL holding it. Under `FailOnAnyFailure` an append also throws while any sink's circuit breaker
is open, instead of skipping that sink and writing to the healthy ones only.

Native capital-call journals require approved commitment/call authority at the final PostgreSQL
append boundary. Posting serializes with commitment amendments, rechecks the effective revision,
unchanged allocation basis and remaining capacity, and commits one receipt with the journal.
Commitment approval, call retention, and final issuance validate cumulative called capital at every
posted issuance and effective-revision date under that same lock. Allocation is measured as of the
notice date while approved future reductions and later posted calls remain binding on the timeline.
External capital-call append transactions must use `ReadCommitted` or `Serializable`; repeatable-read
and other unsupported isolation levels refuse before any capital write because their retained
snapshot can hide a successor approval after the commitment lock is acquired. Ordinary journals
retain their existing transaction contract.
Competing drafts reserve no capacity. Funding additionally locks the retained `CapitalCallFunding`
bank transaction in the same database and enforces unique receipt/bank-line consumption. The
`PrivateCapitalBankingSchema` ledger option defaults to `banking`; absent or separate-database
banking authority refuses funding. Unreconciled historical capital activity blocks native posting.

Ledger migration `054` adds private-capital commitment revisions, immutable call plans, and posting
receipts in the same PostgreSQL database as journals. `PostgresPrivateCapitalStore` checks retained
book/entity/currency ownership and serializes commitment amendments with final posting through the
same commitment advisory-lock identity. Historical capital journals without native receipts require
opening reconciliation. Funding receipt and bank-line uniqueness span the owning tenant/company,
and database triggers protect approved authority, retained calls, and posting receipts from rewrite.

Holder-side private-fund asset observations use the separate `IPrivateCapitalRecordStore`, not
issuer-side `PostgresPrivateCapitalStore` call authority. Fund Accounts migration `009` adds
`private_capital_record`: immutable register entries, original manual/CSV import inputs, reviewed
previews, source-reported snapshots and command receipts, partitioned by tenant and company.
Amounts remain exact decimal strings inside retained JSON; missing source values remain null.
Explicit snapshot supersession records corrections, and the unique correction index refuses a
second successor for the same retained observation. No legacy assignment is promoted to a
measured balance, and no historical monetary digits are invented or backfilled.

`PostgresPrivateCapitalRecordStore` uses the existing Fund Accounts connection, schema and
migration runner. A transaction-scoped partition advisory lock serializes validation against
current correction heads, append and receipt retention; failure rolls back the complete batch.
`FilePrivateCapitalRecordStore` is the durable alternative when that connection is absent. It
hashes the tenant/company identity into the partition path, checks the retained envelope scope,
holds an exclusive cross-process writer lock, reloads current records under that lock and uses
`AtomicFileWriter` to publish the complete replacement. Neither implementation silently replaces
or deletes prior records. Repeating a command with identical reviewed inputs returns its retained
outcome after restart; changed inputs under the same command identity conflict. Focused coverage
is in `PrivateCapitalRecordServiceTests`, `PrivateCapitalRecordAuthorityTests`,
`PrivateCapitalRecordEndpointTests` and `PostgresPrivateCapitalRecordStoreTests`.

`WriteAheadLog` treats a failed write or flush as a fault on the active segment, not on the log:
the next append, flush, commit or delayed-flush tick abandons that handle, opens a new segment and
rewrites the records not yet confirmed flushed. A record can therefore appear in both segments, and
replay stays at-least-once. New WAL segments fsync their header and directory entry (except in
`NoSync`), and `JsonlStorageSink` fsyncs the directory of a newly created day file, and the parents
of directories created for it, at the first durability barrier.

WAL record types containing `|` or a line break, and payloads containing a raw line break, are
refused before they are written, because recovery could not parse them back. `RepairAsync` holds
the truncate lock, and every segment listing sorts ordinally. A WAL directory has one live owner:
`InitializeAsync` and `RepairAsync` take an exclusive `.owner.lock` in the directory and throw
`WalDirectoryInUseException` when another process, or another instance in the same process, holds
it; constructing a WAL takes no lock, and a crashed owner releases with its handles.
`WalOptions.LegacySegmentDirectory` moves `*.wal` segments left in an older shared directory into
the owned one, under that directory's lock, before recovery. `AtomicFileWriter.AppendAsync`
serializes appends to one path within the process, so concurrent copy-on-write appends keep
every line.

Before a WAL repair rewrites a segment it copies the original to `quarantine/` inside the WAL
directory and syncs that copy with `SyncDirectoryOrThrowAsync`, so the corrupt lines stay
available for inspection; if the copy cannot be made durable the segment is left as it was. An
unterminated, unparseable final line is an interrupted, unacknowledged append: repair reports it
as `WalRepairResult.IncompleteTailRecords`, not corruption, and never rewrites a segment for it
alone. A cancelled repair scan throws instead of rewriting a partial record list, and leftover
`*.wal.repair` temp files are removed at the start of a repair.

WAL sequence recovery never reuses a sequence. A segment containing corrupt lines is bounded by
the base sequence in its file name plus its record line count (a foreign-named segment adds its
line count on top), so records that no longer validate still push the next sequence past them;
healthy segments and segments with only an incomplete tail keep contiguous numbering.

`AtomicFileWriter.SyncDirectoryAsync` is best effort for operations that have already committed:
a failed directory open or fsync is retried once for `EINTR`/`EMFILE`/`ENFILE`, then logged at Error
and counted in `mdc_storage_directory_fsync_failures_total` (label `operation`), but not thrown.
`SyncDirectoryOrThrowAsync` throws `DirectorySyncException` instead and guards steps that
acknowledge data or delete the only other copy: WAL segment creation, archiving before truncation
and legacy adoption, `JsonlStorageSink` flushes of new files, dedup-ledger commits, tier migration
and JSONL archiving before deleting the source. Maintenance also uses it before mutating a source:
each compression or repair backup, the published or resumed compression archive and its checksum
sidecar before the source is deleted, and a repair's `.corrupt-lines` quarantine before the
rewrite. Package import syncs moved and identical destination files before reporting success, and
backfill receipts sync before `WriteAsync` records the run. `JsonlAppendWriter` and ETL
audit/reject appends stay best effort, because a retry would append the lines twice. Filesystems
that cannot fsync a directory at all (`EINVAL`, `EBADF`, `ENOTSUP`) are counted as
`fsync_unsupported` and never thrown.

`JsonlAppendWriter` appends lines to an append-only JSONL log in place and fsyncs them, truncating a
torn final line first; `JsonlStorageSink` uses the same torn-tail repair for its day files. Use it
for logs that grow with every event. `AtomicFileWriter.AppendLinesAsync` still copies the whole
destination per call and remains for small, low-frequency artifacts.

The read-only `meridian_recipes` view supplies [decimal recipes](../../docs/operators/research-working-sets.md#decimal-recipes-in-the-sql-workbench) for unit cost, simple average price and VWAP.

Workstation SQL queries retain a completed result once for export. `DataQuery.MaxRows` limits
the preview; SQL-authored limits remain part of the result. Retention defaults are 250,000 rows,
32 MiB per execution, 128 MiB across retained executions and 30 minutes. The optional
`RetainedResultsRoot` must resolve outside the queryable storage tree. The private default path
and owner binding include the canonical source identity; tokens also bind tenant, company and
operator. An incomplete, expired, corrupt, over-quota or foreign result cannot export. Wide decimal
values retain their exact digits; unsupported complex/time types require an explicit SQL cast.

Corporate-action inbox exports read every actionable provider-economic reference observation and
the authenticated tenant/company's processing cases within one repeatable-read cut. The normal
inbox retains its browse limits. The shared export adapter distinguishes global source references
from scoped cases and includes only fields already exposed by the corresponding browse projection.

`Workstation/` retains operator triage metadata separately from financial source workflows.
`PostgresOperatorTriageStore` uses the shared migration runner and a tenant/company/item advisory
lock to commit state, activity and idempotency receipts together. Production triage defaults to the
`operator_triage` schema (`MERIDIAN_OPERATOR_TRIAGE_SCHEMA` overrides it). `FileOperatorTriageStore`
supports deterministic synthetic hosts with cross-process writer leases and atomic replacement;
it is not selected as a production fallback.

Governed short opening/cover now binds explicit direction to the authoritative Short/Liability
position and liability carrying account. Opening debits cash and credits retained proceeds;
cover debits relieved proceeds, credits execution cash cost, and books the exact realized result.
`ShortLotJournalProjector` defines the complete supported shape; extra/inverted lines, missing
cover prices, cross-direction selections and direct short saves refuse. Atomic publication,
period locks, effective relief policy, version checks and exact restart replay remain mandatory.
Short corporate actions and short-sale tax character require separate authority; the existing tax
history projector continues to refuse an inferred opening-age character.

V3 remaining-face amortization verifies each immutable paydown receipt before walking prior
partial-disposal/amortization history. The current/booked factor scales surviving face once;
booked durable quantity and acquisition FX stay retained. V1/v2 keep the historical paydown gate.
The separately adopted US GAAP income model walks only exact scheduled-principal receipts through
that history, without enabling the legacy remaining-face election. Missing, altered or legacy
paydown authority blocks the next income posting; scheduled repayments continue to relieve basis
through their principal workflow.

The Security Master store also answers the ADR-024 decision-5 retirement-gate count
(`CountUntaggedAssetSpecificTermsAsync`): one SQL aggregate over `securities` for rows whose
terms payload is not an object or whose `termsFormat` member is absent or non-string, pinned to
the C# `SecurityTermsEnvelope.GetDeclaredFormat` verdict by `SecurityMasterPostgresRoundTripTests`
— the gauge never loads projections.

Security Master projection writes validate dated economic schedules through Contracts-owned
`SecurityEconomicScheduleParser` before mutation. Invalid schedules raise source/row diagnostics
and roll back rather than deleting prior projections or publishing partial schedules. Principal and
factor child rows bind the same sorted, validated values as cash-flow resolution, including intentional
same-date principal aggregation and governed/common-term source precedence. Retained JSON and
version stamps remain unchanged. Forward migration 058 widens only the two schedule-value columns
to unconstrained numeric, preserving full accepted decimal precision. See
[dated economic schedules](../../docs/domain/security.md#dated-economic-schedule-validation).

Atomic writes retain the existing flushed-temp-then-publish sequence. On Windows, publication
uses one `SetFileInformationByHandle(FileRenameInfoEx)` replacement with POSIX semantics, so
readers that share deletion keep their old generation while every fresh open sees a complete
published file. There is no rename-away interval at the live path. Native rename support is
required; unsupported filesystems fail before the live file changes. Delete-access handles retain
the sharing protection of readers that deny deletion. Sync and async publishers share bounded
gates within this process, keyed by normalized, case-insensitive destination paths; temporary-file
writes and flushes remain concurrent. Local, UNC and extended-length paths use the same primitive.
Existing destination access rules are explicitly copied and persisted before publication, retaining
protected DACLs on the replacement as well as its backup.

Windows diagnostic run `43327730266` passed 2,777 tests and failed one backup descriptor
assertion: the backup retained the same access rules but returned `D:P` instead of `D:PAI`.
The backup now reapplies the original access descriptor after creation and before either
publication. Subsequent manual and pull-request Windows runs on `7798dc2b18` each passed all
2,778 tests, including all 60 atomic-writer cases and both protected-DACL rows; smoke publication
also passed. The earlier failed diagnostic remains historical evidence.

`ReplaceAsync` stages and flushes the previous generation in a recovery file created with the
original DACL, then prepares both live and backup publications. A failure before the live commit
preserves the destination and existing `.bak`. After the live rename commits, the staged snapshot
is promoted to `.bak`. If a later filesystem fault prevents backup promotion, the committed write
still returns successfully and the durable `.atomic-recovery.<id>.bak` snapshot remains beside
the destination. Its `.bak` suffix protects recovery evidence from temporary-file orphan cleanup.
The error log identifies only that generated recovery filename and an error code, without
caller-controlled paths or exception text. Transient Windows sharing/access failures use the
existing ten-attempt, growing 20 ms backoff; async waits release the thread. A handle that stays
open still fails publication, and permission failures remain visible.
`AtomicFileWriterTests` covers the seven overwrite surfaces, concurrent publishers, and failure
retention, including coordinated publishers using equivalent path spellings. These locks do not
coordinate separate processes, add a Windows power-loss guarantee, or make concurrent appends transactional.

Fund Accounts migrations `005` and `006` retain reconciliation replacement/resolution links and
canonical sync-attempt correlation identity. Reconciliation append and supersession share one
account/date advisory-locked transaction; original outcomes remain available. Scoped sync upserts
use a partial unique index and return the retained row while refusing outcome regression. Existing
duplicate attempts stay retained under explicit supersession links; migration `006` keeps current the
attempt the runtime upsert would keep (higher status rank, then later completion, then the newest attempt). Deploy after draining old
fund-account writers so every writer uses the new upsert and lifecycle contract.


Fund-account migration 007 retains bank-statement header revision and nullable source line sequence.
Bank statement reads hydrate header authority with every line. Replays cannot change retained
statement authority or line economics; corrected batches preserve original evidence. Historical
line order remains unknown where no source sequence was retained.

Migration 008 upgrades a retained complete batch to a transaction feed only when every line and
the complete batch reproduce Plaid's historical deterministic identities, with matching account
and count, no running balances, and unique ASCII references whose ordering is unambiguous. A bank
name or actor alone does not prove feed provenance. Balance-free operator imports, missing or
partial identity evidence, case-fold ties, and unsupported references remain complete statements
pending explicit review.

Archive repair completes all required backups before changing any source; a backup failure
aborts the mutation phase. Backups retain source sidecars and distinguish source paths and repair
attempts. Rejected JSONL lines also receive distinct recovery files, exposed by
`RepairResult.RecoveryCopies` and retained in scheduled repair logs. Files with multiple issues
are processed once. Unsupported strategies, unchanged blockers, and failed health readback remain
unresolved instead of counting as repaired; `FilesChanged` separately reports transformations,
and changing compression alone cannot resolve damaged source evidence. Scheduled repair requires
an enabled truncation strategy and never substitutes index rebuilding. Focused regressions are `FileMaintenanceServiceTests` and
`ScheduledArchiveMaintenanceServiceTests`.

Scheduled compression uses `CompressAsync` and its compression-specific result, separately from
repair completion. It selects healthy plain JSONL files within the requested paths, completes all
required backups before mutation, and verifies decompressed bytes against the unchanged source
before publishing a create-only gzip destination and deleting the original. Under the writer fence
it also requires each file's backup to match the source it is about to compress, so a late write
between the backup pass and that file's turn refuses compression rather than leaving a stale
recovery copy. Successful encoding
changes report compressed files and bytes saved with zero repaired issues. `JsonlStorageSink` holds a shared
`JsonlWriteFence` lease while its append stream is open and compression takes the path
exclusively, so an open file is refused and a reopening sink waits until the source is gone. The
sink also holds a shared `JsonlWriterLock` (an open handle on `<source>.write-lock`), for append-stream and copy-on-write writes to a plain source alike, and
compression holds it exclusively for the whole verify-publish-delete window, which extends that
exclusion to writers in other processes sharing the data root. A sink that waited out another
process's compression then appends to the published archive. Readers take neither lock, so a
replay keeps reading a source while it is compressed. The lock file is never deleted, carries no
state, and is not a data extension, so storage scanners ignore it.
Compression selects only files whose partition period (the date or hour encoded in the path) has
closed, so the live append target stays plain. Canonical `yyyy/MM/dd` directories own the daily
period even when a source, instrument or filename contains another date. Open-period and quiet-period files are reported in `FileCompressionResult.Deferred`
as informational entries, not errors, so a live day does not fail the run. A late write to a compressed closed period appends
a gzip member to the published archive instead of recreating the plain file, so each archive keeps
one representation; that copy-on-write append costs a full archive copy, which is acceptable only
because such writes are rare. Each copy-on-write append to an archive holds a per-path exclusive append lease
(`JsonlWriteFence.EnterArchiveAppendAsync`) shared by every sink instance in the process, across
copy, replace and checksum republication, so concurrent sinks never drop each other's members. Its checksum sidecar is republished best-effort after the append
commits: a failure leaves the archive without a sidecar and never reports the committed write as
failed. A partition written directly as gzip (`StorageOptions.Compress`) is itself such an archive:
each append takes the same append lease and the cross-process `ArchiveAppendLock`, retires its
sidecar before the bytes change and republishes it after. Health checks hold that lock while they
read a `.gz` archive and its sidecar, and skip an archive that is being appended at that moment;
compression holds the same lock from publishing an archive until its sidecar exists. Retention
deletes a file only while holding the lock its writer takes and only when
the file is unchanged since it was selected, so it never removes bytes a late append just committed.
Before either archive append path retires a retained checksum, it verifies the existing bytes
against that checksum under the append lock. A mismatch refuses the append and preserves the
checksum evidence. Retention subtracts bytes from its budget only after deletion succeeds, so a
writer-held oldest file does not prevent consideration of other eligible files.
Compression also retires a source checksum orphaned by an interrupted cleanup. The
`RecompressOptimal` repair strategy never re-encodes a file with unresolved health issues: changing
encoding cannot repair content, and re-signing damaged bytes would make the damage read as healthy.
Scheduled runs also defer files written
within the last five minutes, and every run refuses to delete a source whose length or timestamp
changed after verification, withdrawing the new archive instead. Every published gzip archive
gets its own checksum sidecar before the source (and any source sidecar) is removed, whether or not
the source had one, so health checks detect a later truncated or corrupted archive. A sink write
that finds both equal representations left by a crash between publication and source deletion
first completes that cleanup (`JsonlArchiveFiles.TryRetireEqualSourceAsync`, under the write fence
and archive append lease) and then extends the archive; unequal representations fail closed.
Sink retention counts sidecars in `MaxTotalBytes` and unlinks the partition before removing
its checksum. Investigate a leftover sidecar against the retained intent before reusing its path. Unhealthy sources,
failed backups, destination collisions and incomplete transformations remain explicit failures;
their recovery copies are retained in execution history. `FileMaintenanceService.Compression.cs`
owns this operation and the backup helper shared with repair.

Tier migration decodes compressed input with the production JSONL replay decoder before applying an explicitly requested output codec. An unspecified codec preserves source bytes; `None` emits uncompressed bytes with the compression suffix removed. Gzip rollover therefore produces one gzip layer. Deleting a source always requires equal logical-payload checksums through that decoder, including when optional copy verification is disabled; regression coverage also replays migrated events through `JsonlReplayer`. The verified copy is published without overwriting an existing destination. A rerun that finds a destination with the same logical payload (left when an earlier run kept its source) treats it as already published and continues; a destination with different or undecodable content is left unchanged and the migration is refused.
Migration writes JSONL only and compresses with Gzip only; parquet or Zstd tier targets are refused. The built-in `Archival` profile therefore tiers hot (JSONL) → warm, cold and archive (JSONL + Gzip).

`PlanMigrationAsync` chains the tiers with `MaxAgeDays` in ascending age and then the tiers without one
(the archive tier), so the last aged tier now migrates into archive. A tier whose name is not a
`StorageTier` is skipped, not mapped to Warm. `horizon` is a look-ahead: the plan also lists files that
reach their age limit within it, each with a `DueAt`. The maintenance scheduler and scheduled archive
maintenance execute plans, so they plan with a zero horizon. The scheduler moves files
(`DeleteSource`, which deletes only after the target checksum matches); copying left the source in
place, so every run re-copied the same files.
A migrated file keeps its path relative to the tier folder it came from (the most specific
configured tier folder containing it), so `hot/AAPL/x` moves to `warm/AAPL/x`. It used to be taken
relative to the storage root, which nested one more tier folder per migration (`warm/hot/...`, then
`cold/warm/hot/...`). Files already migrated under the old layout keep it.

`PostgresSecurityMasterPricingStore.ClosePrices` extends retained pricing receipts with immutable
account/book/date price snapshots and separate independent-review records (Security Master
migration 037). Source receipts must match exactly; scoped advisory locks fence approvals and
linked corrections. Database guards refuse replacement, deletion and truncation; migration
`043_security_master_close_price_approval_null_guards.sql` replaces the approval guard function so a
snapshot payload lacking `Blockers` or `CreatedBy` is rejected instead of passing a NULL check. The schema
inventory exception records only the lexical false positive from `BEFORE TRUNCATE` rejection
triggers and requires independent schema/storage review.

`FileAccountCashForecastStore` retains append-only forecast history partitioned per exact
tenant/company/account/book/base-currency scope: one content-hashed `scopes/<sha256>.json` file and
`.lock` per scope under `asset-operations/account-cash-forecasts`, a `scope-index.json` registry
rewritten only when a scope first appears, atomic replacement and a 30-second cross-process lease.
Explicit `InitializeAsync` provisioning is required; a missing or corrupt scope file fails closed for
that scope's reads and appends without blocking other scopes (provisioning validates every scope and
baseline, so it fails for the whole store until that scope is restored), a missing or corrupt index
or marker fails closed for the whole store, and neither can silently restart history. A legacy single-file `snapshots.json` is
validated, split losslessly and renamed `snapshots.json.migrated`, never deleted; a `.migrated` file
left beside a lost layout refuses provisioning rather than restarting history, and a scope it retains
is never treated as new while its scope file is missing. Once an append is
validated, the first scope-file write and its registration run under one store lease, file first, and
ignore request cancellation: an interruption between the two leaves a valid unregistered scope file
that the next provisioning or scoped use registers, never an indexed scope without its file; every store read shares delete so a concurrent atomic replacement
(a first registration rewriting the index, or a scope write overlapping provisioning's validation)
succeeds on Windows. The data root remains host-local; multi-host deployments need the PostgreSQL follow-on.
The migration is automatic and one-way: a pre-partition binary fails every operation once the legacy
file is renamed, so stop every process on the data root before deploying, never mix pre-partition and
per-scope binaries on one data root (rolling restarts included), and roll back only by restoring the
pre-migration backup, which drops records captured after the migration.
Financial Operations owns cash-balance case semantics and delegates file replacement to Storage's
shared writer.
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
Retained migrated snapshots must remain an exact ordered prefix, including their outputs, of each
active scope history. Provisioning, reads and appends refuse incomplete or contradictory restored
histories even when the replacement files have valid hashes. Migration refuses any registered scope
whose file is missing before writing recovery state; a stale legacy snapshot cannot replace
post-migration appends. Existing files with a consistent migrated prefix retain their later records.
Forecast corrections resolve a flow's last retained revision across temporarily omitted runs,
separately for expected and actual cash, while retaining the latest snapshot predecessor.
Close-price history uses one exact account/book/date query ordered by version and shares the
snapshot digest, indexed identity and independent approval validation used by single reads.

New acquisition and disposal commands carry `AtomicLotReferenceVersions` from the approved event
spine. The ledger transaction locks the co-located PostgreSQL Security Master and book-position
rows after the book/period and before selected lots. It checks their reviewed versions, active
effective scope, long position, full book context and acquisition currency while retaining those
locks through commit. Missing or stale authority refuses the new posting. Exact receipt replay
precedes this guard; omitting the optional fingerprint field preserves historical receipts.
Position status matches `Active` using ordinal case-insensitive equality, consistent with candidate
validation. Inactive or other statuses still refuse new acquisition/disposal postings without writes.
An acquisition booked with a `Face` quantity basis is refused unless the locked security's catalog
lot unit is `FaceValue` (`LotQuantityBasisRules`); a face-value class may still be booked by units.
See [the posting contract](../../docs/reference/ledger-journal-store.md#acquisition-and-disposal-reference-authority).

Atomic lot commands bind explicit direction to their immutable acquisition facts. Historical
`Long` remains absent from fingerprints; exact receipt replay still precedes new-write admission.
Short opening/cover requires a matching liability position/account and certified journal shape.
Direct short saves remain refused; new long acquisitions require an asset carrying account.
Legacy backfill still requires Long/Asset scope. Tax-history projection refuses inferred short-sale character.

Security Master migration `040_security_master_governance_events.sql` adds the append-only
`security_governance_events` log (streams `OperatorOverrides`, `Aliases`, `ProjectionRebuild`);
triggers refuse update and delete, and migration `041_security_master_governance_events_truncate_guard.sql` adds a statement-level BEFORE TRUNCATE rejection. Override patches and decisions, alias revisions and
projection batch rebuilds append in the same transaction as the change, and an override reviewer
cannot approve values they staged. Migration `051_security_governance_events_underlying_graph_stream.sql`
adds the `UnderlyingGraph` stream: `PostgresSecurityUnderlyingGraphStore` records each declaration,
amendment (with the replaced state) and removal of a declared underlying link, naming the actor,
in the same transaction as the change to `security_underlying_links`. Migration `052_security_curves.sql`
adds stored market curves: `security_curves` (write-once identity, key unique ignoring case) and
`security_curve_versions` (append-only versions with economic `as_of`, knowledge `recorded_at`,
actor, jsonb points and a content hash); one reject function refuses update, delete and truncate on
both tables by trigger (SQL state 23514).
Migration `053_security_governance_events_curves_stream.sql` adds the `Curves` stream, and
`PostgresSecurityCurveStore` appends `CurveDefined` and `CurveVersionPublished` (with a null
`security_id` and the curve id in the payload) in the same transaction as each write; identical
content for the same curve and as-of returns the retained version and writes nothing, the latest
version as of a date is read with the pricing lane's `as_of`/`recorded_at` predicate, and
`GetVersionByIdAsync` reads one version on the primary key, guarded by its curve id.
`ISecurityGovernanceEventReader.GetForStreamAsync` reads one stream by global sequence for subjects
that are not securities. The event store and projection store join
`PostgresSecurityMasterCanonicalWriteScope` when one is active. Equity, FxSpot, Future, Swap,
Commodity and Bond projections are now declarative registry plans rather than hand-written writers;
Bond's `bond_projection` parent and its `bond_lifecycle_projection`,
`bond_accrual_convention_projection` and `bond_issuer_projection` satellites are written by one
`SecurityTermsProjectionRegistry` descriptor. Only the Option writer remains hand-written, because
its tables are keyed by `contract_symbol` and are also written from the quote path.

Projection fan-out is keyed by asset class. `UpsertProjectionCoreAsync` reads the security's stored
`asset_class` under the row lock the upsert takes anyway and runs only the writers that write can
affect: the current class's writer (which publishes, or clears its own rows when a gate fails) and,
when the class changed, the prior class's writer (which clears the rows it left behind). A
projection row for class X exists only while the stored class is X, so the other writers have
nothing to delete; running all of them cost ~28 no-op deletes per record once migration 044 brought
the registry to 25 writers.

The reference-projection read side is shared as well. Every `Postgres*ReferenceProjectionStore`
composes `PostgresReferenceProjectionReader` for its connection, command and row plumbing, and a
store whose table is a `SecurityTermsProjectionRegistry` descriptor (Equity, Future, FxSpot, Swap,
Commodity, CryptoCurrency, Deposit, MoneyMarketFund, CertificateOfDeposit, DirectLoan,
StructuredCredit and their child tables) selects the descriptor's column list rather than
restating it, mapping rows by column name through `ProjectionRow`. The registry is therefore the
single statement of a projection table's columns on the write and read sides. Two stores still
carry their own select lists: `PostgresBondReferenceProjectionStore`, whose registry-written parent
table predates the identity spine and so joins `securities` for display name and primary
identifier alongside its three satellites, and the specialized Option store. The per-class store
interfaces and row records are unchanged, so `*ProjectionService` consumers and DI registrations
did not move.

Security Master migration `045_structured_credit_typed_tranche_terms.sql` widens
`structured_credit_projection` with the typed tranche terms StructuredCredit asset-class terms
version 2 adds (`structured_credit_kind`, `seniority`, `attachment_point`, `detachment_point`,
`weighted_average_coupon`, `weighted_average_maturity_months`, `weighted_average_loan_age_months`,
`reinvestment_period_end`, `non_call_period_end`), all nullable and projected by the registry
descriptor; rows written before the migration keep nulls until their next projection write.

Security Master migration `044_security_master_declarative_terms_projections.sql` gives the twelve
remaining unprojected classes (CommercialPaper, TreasuryBill, Repo, CashSweep, OtherSecurity, Cfd,
Warrant, InvestmentFund, PrivateFundInterest, PrivateCompanyEquity, RealEstateHolding,
CommitmentGuarantee) a relational projection written by the same declarative
`SecurityTermsProjectionRegistry` descriptor path, so every catalog class except the
profile-governed CustomAsset was then projected (25 of 26; migration 064 below closes CustomAsset).
Guid-typed terms project as `uuid`
columns. The tables are created empty; an existing database populates them through
`SecurityMasterRebuildOrchestrator.RebuildAssetClassAsync` per class.

Security Master migration `046_otc_derivative_terms_projections.sql` creates `fx_forward_projection`,
`ndf_projection` and `credit_default_swap_projection` for the OTC derivative classes FxForward,
NonDeliverableForward and CreditDefaultSwap, written by the same declarative
`SecurityTermsProjectionRegistry` descriptor path from the day the classes are modeled (28 of 29
catalog classes projected; CustomAsset remains the deliberate gap). NOT NULL columns are the terms
the contract marks Required; the tables are created empty and populate as records are persisted.
Migration `047_rate_option_and_note_terms_projections.sql` does the same for `swaption_projection`,
`cap_floor_projection` and `structured_note_projection` (31 of 32 classes projected); strike and
rate columns are signed because negative strikes are valid in negative-rate currencies.

Migration `064_custom_asset_profile_field_projection.sql` closes the last gap (32 of 32).
CustomAsset fields are governed per profile, so `custom_asset_profile_field_projection` holds one
row per `profileFields` key, keyed by `(security_id, field_key)`, with `custom_profile_id`,
`profile_version` and the record `version`. `raw_value` (jsonb) keeps the stored value; `value_kind`
is its `jsonb_typeof`, and `text_value`/`numeric_value`/`boolean_value` are derived from it in SQL,
so a date-looking string stays a string and a number keeps full precision. A specialized
`AssetProjectionWriter` (catalog `ProjectionKind.Specialized`, beside Option) replaces the rows on
every write and clears them when the record has no complete envelope (a legacy or unmapped row) or
leaves the class. `ICustomAssetProfileFieldProjectionStore`
(`PostgresCustomAssetProfileFieldProjectionStore`) reads them by security, profile (and version) or
exact string value. The table is created empty and populates as CustomAsset records are persisted
or rebuilt. Migration 064 still needs the repository's independent schema/storage review.

Security Master migration `050_otc_contracts.sql` creates the OTC contract model (master
agreements, collateral agreements, netting sets, bilateral contracts) written by
`PostgresOtcContractStore`. Migration `054_otc_exposure_and_collateral.sql` adds
`otc_exposure_snapshots` (append-only: recomputing a date appends the next version under a unique
`(netting_set_id, as_of_date, version)`, and a trigger rejects update and delete),
`otc_collateral_balances` and `otc_margin_calls` (partial unique indexes keep one open call per
netting set, mover and movement kind, and one uncancelled call per snapshot movement); migration `055_security_governance_events_otc_collateral_stream.sql` admits
the `OtcCollateral` governance stream. Migration `071_otc_decimal_precision.sql` removes the
`numeric(28,10)` typmod from the OTC amount, quantity and exposure columns, as 058 did for the
schedule projections, so values are no longer rounded past ten decimals (a proposed
`alter-column-type` waiver awaits owner review). `PostgresOtcCollateralStore` serializes computations and
calls per netting set with transaction-scoped advisory locks (`OtcAdvisoryLocks` states them and
the one order they are taken in: an issue takes the netting set's snapshot, call and contracts
locks and the collateral agreement's balances lock before any row lock, and every contract or
balance write takes the contracts or balances lock it touches first; the issue also locks the
collateral agreement row for update, so no netting set can start referencing it meanwhile, and
no agreement, netting set, contract or balance the snapshot was computed from can change between
the check and the commit; price and pricing hierarchy writers take no OTC lock, so the market data
check reads what they have committed when it runs). It refuses a call from a superseded snapshot,
from one dated after the current UTC date, from one when a later date up to the current one has
been valued (a stray future-dated snapshot is ignored), from one computed under a master
agreement, collateral agreement or version the netting set no longer has or that another netting
set now also references, from one whose recorded inputs (the netting set, its contracts and the
agreement's balances, each at a version) no longer match the stored rows, from one with a price
observation or pricing hierarchy version for a valued security, bearing on its as-of date,
recorded in `security_raw_prices` or `security_pricing_hierarchy(_history)` after its knowledge
time, and from a replay (knowledge time earlier than the computation). Recorded times are writer
transaction starts on the database clock, compared with a knowledge time on the application clock,
so a price or hierarchy write that began before the knowledge time and committed after the
computation read its market data, or one clock skew places before it, is not detected. It resolves eligible
collateral and currency against the agreement inside the write transaction, stores each
snapshot's jsonb payload with a digest reproducible from the payload, and appends a governance
event (snapshot recorded, balance recorded or amended with the changed fields, call issued,
agreed, disputed, settled or cancelled with the replaced state) in the same transaction, naming
the actor.

Security Master migration `042_security_master_terms_format_column.sql` promotes the terms-payload
family to a queryable `securities.terms_format` column (ADR-024). The backfill never rewrites the
payload: a declared `termsFormat` wins and an untagged row was classified by the historical shape
rule, now kept only in `SecurityTermsLegacyEventClassifier` for decoding untagged event history.
`PostgresSecurityMasterStore` derives the column from the stored payload's declared `termsFormat` on
every upsert and refuses an untagged payload or an unknown declared format before the check
constraints do (ADR-024 amendment 2026-11-13 step 5).
Migration `068_security_master_terms_format_backfill.sql` (ADR-024 amendment 2026-11-13, proposed,
requires human schema/storage review) rewrites current state only: it adds `termsFormat`, copied
from `terms_format`, to every untagged flat and custom-profile `asset_specific_terms` document. No
other member changes; it never adds `assetClassTermsVersion` and leaves `version`, `schema_version`
and `terms_format` alone. Before writing anything it refuses an untagged row that classifies as
economic, a row whose column disagrees with the 042 shape rule, and a non-object document; it then
verifies that no untagged row remains and adds `ck_securities_terms_format_declared` (`NOT VALID`,
then `VALIDATE`), which refuses any row whose `termsFormat` is missing or differs from the column.
`security_events` stays append-only and untouched. `SecurityMasterSnapshotRegenerationService`
re-serializes retained snapshots through the replay decoder. It has no invocation surface yet;
running it is deferred to a follow-up. The runner gates an upgrade on
`SecurityMasterOptions.TermsFormatBackfillLegacyWritersRetired`, an `ACCESS EXCLUSIVE NOWAIT`
lock on `securities` (so open readers are refused as well as writers), and a raised command timeout above one million rows. See the
[migration procedure](../../docs/operators/security-master-governed-edit-rollout.md#terms-format-backfill-migration-068).
Migration `048_security_master_listing_mic.sql` adds the nullable `securities.listing_mic` column
(ISO 10383) beside the free-text `exchange_code`, which is left unchanged. A well-formed
`commonTerms.primaryListingMic` wins; otherwise `exchange_code` resolves through the bundled
`MicReference` codes and exchange names. Routing labels and unknown names stay null. The upsert
derives the column with the same rule (`PostgresSecurityMasterStore.ResolveListingMic`), and
`ListingMicColumnTests` holds the backfill to the `MicReference` tables.
Asset-operations migration `005_asset_operations_write_events.sql` adds an append-only write-event
log for direct projection writes; migration `006_asset_operations_write_events_truncate_guard.sql`
rejects TRUNCATE on it as well.

Security Master migration `039_security_master_event_payload_version.sql` adds non-null
`payload_type`/`payload_version` columns to `security_events`, backfilled from the stored payload
shape, so replay can refuse events written by a newer build.

Security Master migration `036_security_master_workbench_generations.sql` adds the durable
compare-and-set generation used by `PostgresSecurityMasterMutation`. Overlay values, their audit
trail, governed drafts and lifecycle transitions share one connection and transaction. Discard-time
field provenance also enlists; standalone provenance writes retain their prior behavior. Optional
discard lineage and decision-convergence steps use savepoints, so a caught SQL failure rolls back
only that step. Failure to restore the savepoint aborts the command. Failed or cancelled core
mutations roll back the generation and all enlisted writes. The fence uses the same schema case
folding as the migration runner. Parallel passport reads
serialize their commands on that connection. Independent stores and application instances use the
database fence; in-memory compositions retain their local gate. Deploy with all old writers drained,
as described in [the rollout contract](../../docs/domain/security.md#governed-edit-concurrency).

Migration 038 adds append-only alias revisions after immutable generation migration 036 and
close-price migration 037.
Its imported alias baseline retains creation facts and a migration availability timestamp;
recorded-time reads exclude that baseline before this eligibility boundary. Event, revision and
availability timestamps can precede commit. They do not certify historical transaction visibility,
and the same timestamp-cutoff query can change after a pending transaction commits.
Fresh-install and populated through-036 and through-037 upgrade tests cover rollback, retry and
restart receipts, retaining the previously applied migration checksums and close-price evidence.

Migration `062_security_master_identifier_revisions.sql` adds the append-only
`security_identifier_revisions` table; row triggers refuse update and delete and a statement
trigger refuses truncate (SQL state 23514). `security_identifiers` stays the reconstructible
current-state projection, and projection replacement still replaces its rows, but in the same
transaction it now appends one revision per changed row identity (kind, value, valid-from):
`Added`, `Amended`, `Expired` (valid-to first set) or `Removed`; an unchanged replay appends
nothing. Replacement keeps the stored `source`, `confidence` and `manual_override` of an identity it
already held instead of resetting them to `SecurityMaster`/null/false; new rows still get those
defaults. Pre-existing rows become `Baseline` revisions available only from the migration
(`history_available_from`), so earlier cutoffs report unknown history, not an absence.
Every revision one replacement appends carries one recorded time, placed after everything the
security already holds, so a recorded-as-of read never returns part of a replacement. A populated
through-060 upgrade test runs the migration's own Baseline backfill across failure, retry and
restart. Apply conditions from the 2026-11-10 review: stop Security Master writers while 062 runs
(the backfill can deadlock with a writer holding a `securities` row lock), and let no pre-062 binary
write afterwards, because it would change identifiers without recording a revision. The stored
`listing_mic` is resolved by `SecurityListingIdentity.ResolvePrimaryListingMic`, the contract-level
rule the data-quality scan's listing checks share.
`ISecurityIdentifierHistoryStore` (implemented by `PostgresSecurityMasterStore`) reads every
revision at a recorded cutoff and the recorded view of held identifiers with an optional
valid-time filter. Recorded timestamps are transaction-start times kept monotonic per identity;
like alias revisions they establish eligibility, not commit visibility. The economic identifier
values were already retained in `security_events` payloads and replayed by the recorded
identifier lookup; this table adds the row-level metadata and projection-only writes those
payloads do not carry. Revisions name the projection-replacement actor; the authenticated actor of
an event-sourced change remains on its event. The migration requires the repository's independent
schema/storage review before merge.

Governance payloads are typed. Each stream/event type declares a version-1 payload record in
`SecurityGovernancePayloads.cs`, serialized through the source-generated
`SecurityGovernanceJsonContext`; `PostgresSecurityGovernanceEventLog.AppendAsync<TPayload>` accepts
only the declared type and writes `payload_version` explicitly. `SecurityGovernanceEvent.ReadPayload<T>`
and `TryReadPayload<T>` dispatch on the stored version and refuse undeclared event types or
versions this node cannot read; the raw `Payload` element remains available. Every retained row is
version 1. Fixtures captured from the earlier reflective writers
(`tests/fixtures/security-master/governance-payloads/v1-captured.json`) pin that those rows read
unchanged and that new writes reproduce them byte for byte, including the PascalCase rebuild
record entries. A shape change needs a new version and a reader for the old one.

Symbol registry reconciliation persists canonical ownership for new Security Master entries, follows
primary ticker changes, and withdraws names whose remaining authority is exclusively Security Master.
Independent aliases and provider overrides remain retained. When they retain an entry after its
Security Master-owned canonical is withdrawn, persisted `SecurityMasterCanonicalWithdrawn` keeps
that internal storage identity from resolving as a canonical input or appearing in suggestions.
Active reseeding restores its authority; independent exact-spelling registration owns its own name.
The seeder selects the sole currently valid primary identifier. Missing or ambiguous primaries
withdraw that canonical claim through the same hidden state, without dropping separately valid
aliases, standard identifiers or provider mappings. A stable internal carrier avoids reserving
expired or future primary names; it is not accepted as a public canonical input. Independent name
authority remains intact.
Canonical transfers are planned after all withdrawals and applied together, so Security Master-owned
chains and swaps do not depend on iteration order. Independent and unscoped name authority remains
protected; collisions refuse before persistence.
The live registry selects one deterministic representative for each normalized alias/provider/source
identity, preferring the supplied active state so expired or disabled windows cannot hide a renewed
alias. Complete temporal history remains in Security Master's append-only alias revisions.
Resolver rebuilds serialize their read/build/publication step so an
older rebuild cannot restore a superseded alias after a newer reconciliation.

New WAL segments use `MDCWAL02|2` with BLAKE3-256 over length-framed, canonically
PackBits-encoded fields. Existing `MDCWAL01|1` segments retain SHA-256 validation.
Recovery, commit scans and repair support mixed versions; repair keeps original
headers and valid digests. Unsupported recognized formats halt recovery and are
preserved from truncation. Older binaries cannot replay v2 segments, so drain them
before downgrading. The [checksum format and benchmark boundary](../../docs/engineering/pipeline-benchmark.md)
define the encoding and the unchanged portable budgets. Focused proof is
`WriteAheadLogChecksumTests` and `WriteAheadLogChecksumVersionTests`; run
`dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release --filter "FullyQualifiedName~WriteAheadLog" -p:EnableWindowsTargeting=true`
and `python3 build/scripts/ci/benchmark-pipeline.py --local`.

Tax-lot disposal history now returns the atomic batch's exact `PolicyRevision` and `RecordedAt`,
and restores each deferral's retained policy ID, replacement window and scope. These reads do not
consult mutable standing policy rows. A recording timestamp is not evaluation coverage; activation
dates and parcel deferral allocations absent from durable history remain unavailable. No schema or
posting behavior changes are introduced by this W10-TAX-001 inspection slice. Retained deferral rows
must agree on their repeated aggregate matched quantity and match the disposed security, journal sale
date and full disposing account before history can certify finality. Replacement recipients must match
their durable lot, security, book, window and account scope; aggregate matches cannot exceed their
distinct original quantities. Shared recipients require cumulative source claims within capacity;
shared multi-recipient claims without per-recipient quantity allocations remain missing evidence.
Carried dates must copy an unambiguous source holding date through certified policy and recipient
links to retained acquisition evidence. Cycles and traversals beyond 32 links or 1,024 batches fail
closed. Deferral amounts reconcile to the exact recipient account, security and position on the
posted basis debits, as well as the retained cash movement, including journals whose deferral rows
are missing. Exact journal queries retain the existing book,
period and tenant filters while hydrating every journal leg.

Consolidation append validates explicit approval, reviewed lines, currency, correction ancestry and
source evidence. Its owned transaction excludes ledger-book changes and retains an authoritative
ownership/policy validation lease through journal commit. Ownership locks use the configured fund
structure database and schema and exclude new competing claims as well as updates. Missing authority
providers and caller-owned transactions refuse consolidation posting. Under the existing global
ledger audit lock it also rechecks both source books and the elimination book as of the reviewed
date, including earlier periods and backdated journals. Changed authority or sources require renewed review. See
[consolidation scope](../../docs/domain/intercompany-consolidation.md).

Atomic file-write diagnostics retain operation outcomes, byte counts, OS error numbers and exception
types. Paths, file contents, checksum values and exception messages are omitted because they can
contain financial account identities or other private data.

Reporting governance supports bounded run-ID batches within one tenant transaction. Bulk state and
audit reads preserve the same checksum, row binding, audit-chain, and restatement verification as
individual reads, avoiding a separate transaction for every retained comparison candidate.

`ILedgerReportingSnapshotSource` captures the requested accounting period, scoped journal entries and retained disposal lots,
average-cost pools, acquisition backfills, wash-sale deferrals and corporate-action successor batches in one PostgreSQL repeatable-read,
read-only transaction. Strict tenant ownership is verified from that same snapshot without mutation
locks. Certified reporting retains this population for balances, period activity, checkpoint evidence,
and replay; later journal or history commits appear only in a later capture.
`AtomicTaxLotJournalStoreTests.ReportingSnapshot` controls a concurrent period reopen, posting and
history commit between the journal and history reads and verifies that all use the earlier population.

`Archival/AtomicFileWriterAdapter.cs`, `EtlStagingStore` in `Etl/EtlStores.cs`, and `Backfill/JsonlBackfillBarWriter.cs`
implement lower-level persistence ports consumed by Infrastructure. Application/host composition
owns their construction; atomic durability, staging and JSONL naming policies remain in Storage.
`AtomicFileWriter` retains the fsynced-temp publication and Windows overwrite/recovery behavior
described above. `ReplaceAsync`'s backup, final and restore moves retain the same bounded Windows
sharing retries. POSIX renames never wait. The core atomic-writer suite is also linked into the
Windows-only workstation test build, so its platform-specific handle, ACL and publication cases
execute on the existing hosted Windows lane.

`LedgerAccountTaxLotPolicyRecord.EffectiveWashSalePolicy` carries the existing `PolicyId` revision
into wash-sale projection evidence together with the configured window, scope and activation date.
This adds no persisted policy field or schema migration.

New atomic acquisitions require complete canonical acquisition facts before a journal, lot, batch
or mutation is retained. Existing exact receipts are resolved first, so a committed historical
acquisition without those facts still replays after restart or a later period-version change.
Changed fingerprints remain collisions. Legacy enrichment uses reviewed backfill, never replay;
this admission change introduces no schema migration or synthetic acquisition defaults.

Production stores also reject standalone `SaveTaxLotAsync` inserts and updates before opening a
connection, whether the supplied lot has legacy or complete canonical acquisition facts. The
existing `RequireGovernedPostingCommand` production setting requires journal-backed lot mutations
through `IAtomicTaxLotJournalStore`. Explicit compatibility stores retain the historical save
behavior; reviewed legacy backfill and immutable atomic receipt replay use their existing paths.

Partial W10-LOT-002 amortization uses migration `V_ledger_040` and the existing atomic posting transaction. Period, Security Master, book-position and lot locks bind the reviewed state through commit. A CAS open-basis adjustment and zero-quantity append-only mutation preserve acquisition facts, tie exactly to the journal carrying movement, and replay without another journal or mutation. PostgreSQL reference stores must share the ledger database.
Amortization requires the canonical depreciation/amortization source type, the exact reviewed
instruction, and matching acquisition/reference evidence in both the atomic request and governed
journal. Missing or mismatched inputs are refused before mutation. Posting locks the Security Master
parent and its hashed identifiers/aliases through commit; alias writes touch the parent in the same
transaction so a posting with an older serializable snapshot refuses concurrent reference drift.

Later amortization follows a partial discrete disposal's immutable before/after receipts back to
the retained amortization treatment. It checks exact lot identity, acquisition facts, quantity,
versions and both currency remainders before accepting the later period. A reviewed reversal can
restore that same disposal remainder at a newer version; same-date rebooks still require approved
correction lineage. Missing or inconsistent receipts and underlying AverageCost treatments fail closed.
For the separately reviewed one-for-one Reg S/144A continuation, Storage resolves both the immutable
exchange and its immediately preceding ordinary amortization receipt inside the posting transaction.
The complete birth identity, predecessor snapshot and retained instruction must match before a
corporate-action basis adjustment can continue the original schedule. Other corporate-action
treatments remain unsupported. No schema migration is required; the optional continuation travels
inside the existing retained instruction and fingerprint, without rewriting historical receipts.

A reviewed amortization reversal restores the latest original mutation's complete prior basis adjustment and exactly inverts every retained financial journal line in the same transaction. It preserves acquisition facts, increments the lot version, and appends correction evidence. Same-date rebooks require the reversal receipt and approved lineage; intervening mutations, forged snapshots, wrong source journals and changed counteraccounts fail closed. Forward migration `V_ledger_043` permits restoration of a retained null prior adjustment only against the latest exact original amortization snapshot and an approved correction journal in the same scope and effective date; general adjustment removal remains forbidden. Earlier migrations, migration 040 constraints and current calculation/evidence guards remain intact.

An Inactive current reference may support that retained inverse only after the atomic store has
locked its hash/version and verified the original receipt, unchanged lot and inverse lines. The
private append path preserves Inactive journal lineage; standalone journals and new accruals keep
the Active requirement, and request metadata cannot opt into the atomic exception.

Bounded corporate-action successor posting uses `V_ledger_042` and that same serializable atomic
boundary. A cashless Reg S/144A exchange closes one predecessor into one new lot; advance refunding
closes one face lot into exactly two new lots. The transaction locks reviewed Security Master and
book-position authority, checks the predecessor snapshot/version and empty target identities, and
locks any retained target labels under the full book/account-name/type/symbol/financial-account key.
Closed lots still reserve their labels, and the check uses the same trimmed labels as acquisition
persistence. A collision fails through governed validation before any journal write. The transaction
is preceded by an all-status candidate lookup through `GetTaxLotsByLotIdsAsync`, matching the
complete account/book key including null/empty symbol and financial-account equivalence.
Unsupported journal stores reject that lookup rather than certifying labels as available. The
preview does not reserve labels or replace the locked atomic check. The transaction
commits the reclassification journal, predecessor CAS, every successor and immutable mutation
snapshot together. Both currency bases reconcile to the retained allocation while acquisition FX,
holding dates and original acquisition evidence remain intact. Exact retries return the retained
batch before checking later live state. Exact durable journal/batch evidence also permits recovery
of a missing Posted projection after later position revisions; unposted position CAS stays strict.
Recovery compares historical origins through `WithRetainedLineage`, preserving an omitted optional
source-action identity instead of synthesizing a new field into the retained receipt.
`ILedgerOpenLotSuccessorHistory` exposes those immutable
batches to Reporting; unsupported actions, cash components, cross-account transfers, combined
instructions and unrepresentable durable quantity or open-basis precision fail closed. Unit
successors retain exact acquisition and open basis independently of their derived unit quote,
which is rounded to twelve decimals with midpoint-to-even rounding for storage. Projection accepts
that quote only when it matches retained basis divided by original quantity and the lot retains
corporate-action origin, atomic birth and governed basis adjustment. Ordinary acquisitions and
face-successor precision checks remain exact. Successor lines must retain the
predecessor's complete ledger-account identity, including name and symbol when the financial-account
ID is absent; a mapped asset account cannot silently transfer the lot.
Atomic commands require the canonical `AssetAccounting.CorporateAction` type, approved state,
retained approval identity, named actor and complete typed context. Corrected batch/source-journal
metadata, reversal/rebook intents and closing-entry posting kinds refuse before any journal or lot write.
Both public journal-only append paths reject successor instructions. The private atomic lot append
path also refuses consolidation evidence, whose standalone transaction must hold its own authority lease.
Migration 042 leaves earlier batches unchanged. Historical quantity reads open successors on the
corporate-action effective date while preserving their inherited acquisition date. Journal-only
append cannot bypass the atomic successor boundary. Disposal eligibility excludes successors
before their retained corporate-action opening date.
Before a new successor commit, Storage walks immutable birth receipts through every predecessor.
It refuses any wash-sale deferral retained separately for that predecessor or its ancestry,
regardless of the sale or holding-period date, until inherited deferral lineage is supported.
Even an unchanged holding date carries a separate positive basis claim that successors cannot drop.
The successor transaction locks deferral retention before its first snapshot read; deferral writers
take the matching lock and refuse a new claim after the recipient has become a predecessor.
An exact committed successor replay still returns its original receipt before revalidating deferral
authority. No deferral or replacement claim is copied.
An identical historical deferral may also replay after successor posting; every retained field must
match before that exception applies, so a reused disposal/recipient key cannot introduce changed carry evidence.
The retained source-event evidence binds each stable source action, including historical projections
and acquisition origins that omit its explicit source ID, or receipts without acquisition lineage.
Ordinary legacy relief receipts can prove the path back to a pristine retained acquisition; valid
AverageCost disposal batches include both disposal and survivor basis-redistribution rows.
An intervening action or later relief cannot hide a repeated ancestor
action; missing, contradictory, cyclic or foreign-book ancestry refuses the new posting. Exact retries
still return the already committed receipt before new-posting ancestry checks.

Migration `V_ledger_050` adds a nullable retained return-of-capital instruction and admits a
zero-quantity `CapitalReturn` mutation. The serializable posting transaction checks approved
command, period, reference and position versions, exact carrying account, dated holdings and
current canonical basis before committing the cash journal, basis CAS and immutable receipt.
Acquisition currency/FX, quantity and holding date remain unchanged. Duplicate source actions
on the lot or any predecessor refuse a new reduction; exact committed retries retain the original receipt even
after a period lock. Posted-stage recovery requires the exact retained batch and mutation.
Historical quantity reads include the zero-quantity transition, and later disposal uses its
remaining basis. Populated upgrade, migration reapply/restart and injected DDL/transaction
failure tests cover retention and rollback; authoritative execution belongs to hosted PostgreSQL.

Current-basis disposal uses `V_ledger_041`, following amortization migration 040 in its original order.
Migration 042 owns successor posting; migration 043 adds only the approved null-basis restoration guard.
AverageCost reporting certifies each canonical acquisition against its retained pre-relief pool,
including the ordered evidence identities by value. Separately deserialized lists and evidence
records with equal facts are accepted; changed source, hash, review, retention, subject, or sequence
contents block canonical reporting. `CanonicalOpenLotConsumerTests` covers this certification boundary.

The durable replacement resolver excludes relieved lot IDs only within the disposing account's
complete identity. LedgerBook scope retains same-ID acquisitions in sibling accounts. Prior-deferral
basis adjustments use that same full account identity (name, type, symbol and financial account ID),
so a sibling account's same-ID lot cannot change the disposing lot's basis or holding-period start.

Ledger migration `039` adds nullable disposal allocation-version and sale-price evidence to immutable
atomic batches without backfilling existing rows. New disposal inserts retain the current convention
after the exact-replay check, leaving legacy retries and absent-price command fingerprints unchanged.
New disposal validation requires exact disposing-account realized gain credits and realized loss debits
for both aggregate inferred proceeds and explicit quotes; sibling, incorrectly typed/symbol-scoped,
and incorrectly sided result lines are rejected transactionally. Retained exact retries bypass this
new-insert validation without rewriting immutable history or fingerprints.
An explicit original quote must reproduce supported, account-scoped cash journal proceeds; fees and
other unsupported expense shapes cannot supply that assertion. Aggregate-only governed commands
retain the current version with a null price, deriving their canonical price at reporting from the
journal and retained wash-sale deferrals. They do not invent a source execution quote. History replays
an explicit retained quote exactly, while old unversioned batches keep the legacy allocator.
Unsupported versions or inconsistent retained economics block reporting.

Migration `V_ledger_082__external_gl_posting.sql` retains scoped mapping revisions, immutable
packages, decisions and receipt observations. Approval atomically reserves a journal at the
external destination and enqueues it. Worker leases fence receipt writes. Hard close checks
required external-GL coverage under the existing period lock.

Migration `V_ledger_085__security_id_account_keys.sql` adds a nullable `account_security_id` to
`journal_legs`, `tax_lots`, `tax_lot_policies` and `ledger_balance_checkpoint_rows`, and
`disposal_account_security_id` to `wash_sale_deferrals` (Security Master review F2). It is the
account key of a per-security account (`LedgerAccount.SecurityId`); `symbol` is then display-only.
It is named apart from the lot instrument column `tax_lots.security_id`, which legacy accounts also
carry. Lot and policy uniqueness now key on `coalesce(account_security_id::text, symbol, '')`.
Account predicates match SecurityId-keyed accounts on SecurityId and legacy accounts on ticker, and
never match the two forms with each other. Balance reads aggregate a SecurityId-keyed account across
ticker renames into one row, with `max(symbol)` as its display ticker. Existing rows are not
rewritten, so existing journals keep their keys. Account-key columns are appended at the end of
select lists and read by name, so existing ordinals keep their meaning. Null keys are omitted from
checkpoint, fiscal-year-plan and atomic tax-lot fingerprint JSON, so retained digests still verify.
`DurableLedgerPostingTarget` (the `IGovernedLedgerPostingTarget` implementation in
`Ledger/GovernedLedgerPostingTarget.cs`) compares a replay against a journal retained before F2 in
its legacy (ticker) key form.
`LedgerLegacyPostingWindows.ReadAsync` returns the first and last posting instant of legacy
ticker-keyed accounts from `ILedgerJournalStore.QueryAsync`, so `LedgerSecurityKeyMigration` can
resolve each ticker in the era it was posted in (Security Master review Priority 2 step 3); a store
without scoped journal queries yields no windows and resolution falls back to the report instant. Journals come back whole, so legs outside the requested dimension scope are skipped (`LedgerDimensionScope.Matches`).

`PostgresLedgerJournalStore.GetPeriodLockOwnerAsync` reads the retained close actor under the same
tenant guard as the period. Recurring journal generation consumes the existing PostgreSQL period
authority and this actor for blocked-occurrence evidence; its file-backed schedule store never
supplies a competing period-lock registry. Missing historical lock attribution remains explicit.

`DurableLedgerPostingTarget.VerifyRetainedEntry` checks an existing journal against the exact
retained recovery write without posting or appending. It shares the posting target's command
normalization and strict content comparison, and requires the original journal identity. Manual
workbench recovery uses this read-only boundary after an interrupted committed posting.

Posting actor metadata comes from the typed command's `Actor`, with the version marker
`postingActorAttribution=command-v1`. Reserved actor tags on an actorless command are rejected;
unversioned legacy metadata does not establish actor attribution. Normal posting and retained-entry
verification use the same normalization rules.
Parquet conversion derives session dates from paths beneath the configured storage root and from
archive filenames. Dates in the root or its parent directories do not suppress completed-day
conversion. Undated archives retain the existing file-modification-time fallback.

Ledger migration `036` adds a separate ledger-event audit chain. Journal posting (including atomic
lot acquisition/disposal and reversals), period creation, close, and reopen retain an audit in the
same transaction. Verification scans the chain and its retained journal/leg, period, and close-event
facts before further writes; an audit failure rolls back the mutation. A locked head serializes
appenders. `AppendAsync` and `AppendAssetPostingAsync` own their Serializable transaction. They wait in
one queue per schema before it starts (a session advisory lock, for at most five seconds), because a
posting that waits at the head has already fixed its snapshot and would be refused. They first wait for
the barriers of their own book, so a book held up by a dividend entitlement does not hold up the others. They repeat all of it, at most eight attempts with a short random delay, when a concurrent posting makes PostgreSQL
roll it back (`40001` or `40P01`); the last conflict still reaches the caller. Callers that pass their
own transaction retain the existing whole-transaction retry requirement.
A posting's entity, structure and agreement checks open further connections from the same pool. So each
process lets at most one posting per eight connections of the pool (`Maximum Pool Size`, 100 by default)
connect at once (`LedgerPostingAdmission`); the others wait, for at most 30 seconds, without holding a
connection. Loan saves with journals and workflow postings share the limit.
Each append scans all prior events and covered facts: N new writes recheck at least N(N-1)/2
prior events, in addition to existing history. This requires volume validation before production
acceptance. The hashed genesis inventory identifies pre-upgrade facts without claiming their old
contents were protected. A coherent rollback of the audit head, suffix, and corresponding facts
requires an external checkpoint to detect, even when the rest of the database remains unchanged.
The same limitation applies to coordinated rewriting of facts, their event hashes, and the database
head; a locally recomputed chain is not independent authentication of its history.
Coverage permits new SQL columns but compares retained column values, including nested JSON, exactly.
`LedgerEventAuditPostgresTests` exercises these boundaries; hosted PostgreSQL proof is required.
`PostgresLedgerJournalStore` (`ILedgerEventAuditVerifier`) and `PostgresAccountingConfigurationStore`
(`IAccountingAuditChainVerifier`) also expose read-only verification that runs the same full scan
under the head lock and commits nothing; a break is reported, never repaired. It is subject to the
same limits as the append-time scan above.

Audit actors come from validated posting commands or period transitions. Missing legacy attribution
remains null. The period-creation endpoint stamps the authenticated creator; generated candidate
posts retain the actual posting actor in command metadata, preserving old unattributed retries.
The normalizer reserves `postingActor` and `postingActorAttribution`: either tag requires an actor
on the typed command, and retained attribution must carry the supported `command-v1` marker.
Unversioned legacy metadata never supplies an actor; inconsistent or unknown markers fail closed.

Derived lending runs commit their Asset Operations publication message in the same PostgreSQL
transaction as the run and its details. HTTP requests return the committed run without calling
the publisher. The outbox worker publishes retained state and retries failures; missing publisher
configuration for a Security Master-backed loan remains a failed delivery. Identified replays
retain one message per run. Integration tests cover concurrent retries and enqueue-failure rollback.


The lending cash reader uses `cash_transaction_id`, matching both the authoritative operations
migration and the transaction writer; reconciliation exercises that persisted read path.


Migration 009 reconciles the historical `projected_flow_id` column with the cash-flow
identity name consumed by the store. It adds and backfills the current column names while retaining legacy IDs and foreign keys.
A trigger synchronizes writes through either name and rejects conflicting IDs during rollout.

Migration 010 (PRD-115) adds `prepaid_interest` and `unapplied_cash` to `loan_servicing_projection`
as `numeric(24,2) not null default 0`, so existing loans read as 0. They are balances owed to the
borrower, not receivables. The store reads and writes both; the `loan_state` JSON and snapshots
carry them as `OutstandingBalancesDto` members, and state saved before them deserializes to 0. It
is numbered below 011 because 010 was reserved for this blueprint; both are additive and
independent, so their apply order does not matter.


Direct-lending projection and reconciliation persistence serializes matching run identities with
a PostgreSQL transaction advisory lock. A committed identity returns its existing run before any
detail-row deletion, insertion, or superseding update. Concurrent retries retain the first saved
flows and reconciliation results. `DirectLendingPostgresIntegrationTests` covers both paths;
hosted database validation is required before treating this as release evidence.

Audit-chain appends stream and validate retained entry hashes and predecessor links while holding
the cross-process append lock. An unreadable, malformed, empty, or broken retained chain fails
without replacing its history. Payload-file verification remains the separate full verification
operation. `AuditChainServiceTests` covers fail-closed retention; `AuditChainProcessTests` starts
three independent writers together and verifies that all 36 files occur once in one chain.
`WriteAheadLogProcessTests` observes an idle delayed flush, terminates the writer without disposal,
and recovers the single retained record through a fresh WAL instance.

## Shared close and lot convergence

Asset-scoped lot reads reconstruct end-of-effective-date quantities from immutable journal-backed
mutation history, including lots fully disposed after the requested date. Lot and history reads use
one repeatable-read snapshot. Missing dates, inconsistent quantity chains, and legacy relief without
retained history block paydown candidates; current holdings are never rewritten by the read.


Migration `V_ledger_034__open_lot_acquisition.sql` adds nullable retained acquisition facts to the existing tax-lot record, without backfilling legacy rows. Canonical identity and acquisition economics cannot be rewritten; ordinary partial relief preserves acquisition evidence. `LedgerOpenLotProjection` refuses missing evidence or unexplained basis drift and translates the legacy per-100 face convention into explicit face quantity. Atomic fingerprints include populated acquisition facts while absent fields preserve legacy fingerprints. Focused proof: `OpenLotConvergenceTests`, `OpenLotPostgresTests`, and `AtomicTaxLotJournalStoreTests`.

`V_ledger_035__open_lot_backfill.sql` adds immutable source bytes, independent reviews, application receipts, and unresolved lot exceptions. `IOpenLotBackfillStore` surveys a book, retains hashed acquisition facts, checks Security Master and book-position ownership, and applies approved evidence with optimistic versions and idempotency. Only the atomic application receipt can resolve its exception. Existing acquisition facts cannot be replaced through backfill.

Backfill acceptance and application hold the ledger book, Security Master reference rows,
book position and lot in the owning PostgreSQL transaction. Reference stores must use the
ledger database, so versions and ownership cannot change between validation and commit.
Missing, non-transactional or differently located reference authority refuses acceptance
and application. Exact committed receipts still replay before current reference validation.
New canonical postings also lock the book before reference rows in compatibility mode,
after exact replay, so their lock order cannot oppose a backfill holding that book.
`OpenLotBackfillPostgresTests` covers physical row-lock contention, cancellation, stale
reference versions, rollback and restart replay using real reference stores.

`V_ledger_052__tax_lot_current_factor.sql` adds the nullable `current_factor` the lot of record
holds after a paydown: null while the lot is still at its booked factor (every lot until a paydown
posts), never stamped at acquisition so retained digests stay stable, and movable only by a
governed decline (`ck_tax_lots_current_factor`, `protect_open_lot_current_factor`).
`LedgerTaxLotRecord.CurrentFactor` is read at ordinal 26 on every lot path and
`LedgerTaxLotFaceValueTerms.ToFaceValueLot` rehydrates the aggregate at that factor, so
`FaceOutstanding` is the paid-down face. V052 alone had the as-of read and the corporate-action
successor fail closed on a paid-down lot; V053 below replaced that guard with exact factor dating
and successor inheritance. Focused proof: `AtomicTaxLotJournalStoreTests.CurrentFactor`,
`HistoricalTaxLotQuantityTests`.

`V_ledger_053__atomic_lot_factor_paydown.sql` adds the governed `FactorPaydown` mutation that moves
that factor. One batch restates every lot open in the (security, book position) scope as of the
paydown date: `current_factor` is set to the new factor, open basis is relieved pro rata to the
principal repaid (`basis x new / prior`, rounded once per lot in the lot's currency), and the
difference between principal and relieved functional basis posts as realized gain or loss on the
carrying account's exact scoped accounts. The position principal is the lots' held par face x
(prior - new) rounded once and is spread across the lots by largest remainder, so across several
lots the currency rounding of principal and basis is part of the realized result. A partial paydown preserves quantity (face per 100 is
factor-invariant); a new factor of zero is a full paydown that closes the lot (`open_quantity = 0`,
`current_factor = 0`) so it leaves open-lot and as-of reads from that date while its receipt stays
retained. The migration adds the nullable `factor_paydown_instruction`, widens the batch, mutation
and `ck_tax_lots_current_factor` checks to strict supersets (`current_factor >= 0`) and replaces
`protect_open_lot_current_factor` so a factor moves only through a `FactorPaydown` batch of the
same book/security/position that restates the lot's basis in the same batch. A lot may open with a
factor only when its birth batch is a `CorporateAction` batch of the same book; the trigger checks
that birth batch and the typed store (`OpenLotSuccessors`) verifies the inherited value. The
serializable transaction locks Security Master and book-position authority, loads the
instruction's lots, requires every lot at the prior factor with one shared carrying account,
refuses a partial scope ("every lot open in the scope") and lots not stated in the as-of read's
acquired-date, lot-id order (the allocation's rounding depends on that order), refuses a paydown
preceding retained mutations, and asserts each lot after the CAS reproduces the reviewed
projection. The journal must debit cash for the principal, credit the carrying account for
the basis relieved (no line when nothing is relieved) and carry exactly one realized line when the
difference is non-zero; journal-only append refuses the instruction. `HistoricalTaxLotQuantity`
dates the factor from `lot_snapshot_after.currentFactor`, so an as-of read before the paydown
returns the booked factor and full face, and a corporate-action successor inherits and may later
pay down the factor it was born with. Later disposals relieve the reduced basis. A paid-down lot
requires explicit v3 remaining-face policy before amortization. V1/v2 refuse `CurrentFactor`
and a latest `FactorPaydown` adjustment; their premium/discount remains realized through paydowns and disposal. Focused proof:
`AtomicTaxLotJournalStoreTests.FactorPaydown`, `AtomicTaxLotJournalStoreTests.FactorPaydownPublication`,
`AtomicTaxLotSuccessorMigrationTests.FactorPaydown`, `OpenLotFactorPaydownTests`.

Durable disposal now uses the canonical decimal relief guard. Missing identity, quantity basis, or acquisition FX blocks relief and authoritative reporting until repaired. Reporting carries canonical lot evidence alongside retained disposal history; current market FX never substitutes for acquisition FX. Durable AverageCost posting remains refused until remaining-lot basis redistribution has its own atomic proof.

### Reviewed fund tenant backfill

Strict PostgreSQL account operations require caller authority for account creation and retained
ownership for updates, balance and statement ingestion, reconciliation, sync, and margin records.
Child reads check the same account owner. Write transactions retain the owner lock and reject
forged batch, reconciliation, and sync identities. Ordinary writes cannot claim unattributed legacy
accounts; they stay available for reviewed backfill.

`PostgresFundStructureTenantBackfillStore` locks retained ledger ownership evidence, the fund
graph, ledger books and periods, close workflows, and configured fund accounts in a stable order.
It commits reviewed tenant stamps, quarantine, reviewed quarantine releases, and an immutable
receipt together. Apply requires all configured schemas in one database; split databases support
preview only. Legacy Account nodes inferred from retained links/assignments are included in preview
and materialized only with an attributable stamp in that same transaction. Entity kinds match
ledger-book contracts. Retry reads a committed receipt directly before connecting to source
ledger storage or taking mutation locks, then rechecks after locks to handle concurrent attempts.
Explicit unscoped tenant sentinels cannot become ownership seeds. Migration 005 creates receipt
storage and protection. Append-only ledger migration 038 replaces repeatable attribution from
historical migrations 020/021 while preserving those original scripts. It attributes books before
unaudited periods and dependent workflows, leaving audit-covered periods and malformed or
bookless workflow references unchanged for explicit review. Maintenance records protected periods
as `AuditedPeriodRequiresGovernedTenantRepair` instead of changing a fact protected by the ledger
audit chain.

`PostgresTenantCutoverInspector` reads every nullable tenant partition affected by strict reads,
checking missing attribution, mismatched retained ownership references, and unresolved quarantine.
Startup reports table/reason counts and refuses service while migration work remains. It never
invents an owner or treats an unresolved legacy row as an empty successful read. Reporting tables
already require explicit tenant identity and are outside the nullable-column cutover.

Strict fund-structure mutations insert a new ownership link or assignment with its tenant stamp
in the same SQL write. Scoped updates require the retained stamp to match and never reassign
another tenant's edge. This keeps ordinary post-cutover writes ready for the next startup check.
The additive tenant-aware store overloads refuse a supplied tenant unless the implementation
explicitly supports the atomic scoped-write contract; they cannot fall back to an unscoped write.

In fail-closed mode, journal, balance, book history and period reads check the retained
book and fund registry in the same statement as the row stamp. A missing book, a conflicting
owner or a stale period stamp cannot authorize a read. Counts and duplicate groups use only
visible entries. A missing caller is rejected. Deployment-boundary imports keep their existing
legacy visibility. On a mismatch, inspect the ownership chain and run the cutover inspector
before attempting a governed repair. Do not restamp audited periods to restore visibility.

Strict ledger mutations require current caller authority matching the retained period, book,
and fund ownership. Book and tax-lot policy upserts also check retained ownership in their
conflict clauses, so a caller cannot acquire a foreign identifier by racing its first insert.
An existing tax-lot ID retains its original ledger book, including when both books belong to the
same tenant. The retained-book check and the upsert conflict predicate both enforce that identity.
Period loads inside strict writes retain the caller predicate. Tax-lot policy and atomic
posting receipt reads apply the same retained book authority. Explicit deployment-boundary
maintenance keeps the existing import and attribution seams available.
Public tax-lot, historical disposal, and wash-sale APIs also check the retained book owner.
Wash-sale deferrals require their referenced replacement lot and disposal batch to belong to
that book. Global posting-identity collision checks reject foreign authority before returning
any retained journal contents.

## Current-basis lot relief

All supported durable relief methods certify current canonical basis under the locked effective
policy while keeping acquisition unit cost and acquisition evidence immutable. Partial discrete
relief of an adjusted lot stores exact remaining transaction and functional basis on its existing mutation; Reporting
reproduces certified posted basis without rounding it through acquisition unit cost. Migration
`V_ledger_041` follows PR #3048's reserved amortization ordinal 040. PostgreSQL coverage lives in
`AtomicTaxLotJournalStoreTests.CurrentBasis`; see the [lot convergence blueprint](../../docs/engineering/blueprints/security-lot-convergence-blueprint.md).

Corporate-action posting uses the single retained successor instruction and migration 042 for
cashless exchanges, whole-unit forward/reverse splits, stock mergers, non-taxable unit spin-offs
and two-successor refundings. Spin-offs retain one parent in the same security/position and its
unchanged quantity, with separately identified children under the existing reviewed allocation.
Parent closeout, all successor openings, journal and audit share the transaction; stale child
references or a later insertion failure roll back the entire allocation. Exact replay remains
available after restart and period locking. No new migration or mutable acquisition facts are used.
The serializable transaction locks every source/target reference, position and lot; it checks
accounting policy, financial-account and canonical dimension scope before any journal or lot write.
Same-security/same-position splits bind distinct lot labels on debit/credit legs. New successors
retain immutable acquisition origin, while old absent-lineage receipts replay their retained shape.
Only retained projections without the later stable source-ID field receive historical origin
compatibility. Explicit-source receipts require complete origin for ancestry and Reporting.
The populated through-041 migration upgrade/reapply/restart and failure-recovery audit remains in
`AtomicTaxLotSuccessorMigrationTests`.
Ancestry coverage lives in `CorporateActionSuccessorAncestryTests` and
`AtomicTaxLotJournalStoreTests.SuccessorAncestry`; atomic type/approval/correction, competing-command,
open/closed lot-label collision and dimension refusals live in `AtomicTaxLotJournalStoreTests.SuccessorGuards`.
`AtomicTaxLotJournalStoreTests.Amortization` covers migration 043 null-basis reversal/rebook and
ungoverned adjustment-removal refusal. Current validation results are recorded on the canonical PR.

## Purpose

`Coordination/SharedStorageCoordinationStore.ExecuteUnderLeaseAsync` checks the retained owner,
lease version, and expiry under the same file lock used for acquisition, renewal, and release.
It holds that lock until the action returns, preventing transfer between validation and the
side effect. Callbacks must not reenter the same resource's coordination operations.

Catalog reads allow the JSONL sink's append handle to stay open, including on Windows. Reads
are bounded to captured file sizes; size/mtime changes or metadata-read failures reject the
candidate and retain the previous catalog. `StorageCatalogServiceTests` covers live append
handles and mutation before commit, while `EtlCrashRetentionTests` exercises the real sink and
catalog through ETL process-termination boundaries. Default rebuilds exclude internal `_dedup`
ledger files alongside WAL and catalog metadata, so durability records are not counted as data.

`src/Meridian.Storage` is Meridian's record-keeping layer. When market data, accounting entries,
loan events, exports, or operator evidence need to survive a restart, this project decides where and
how those records are saved.

Storage answers three questions:

1. **Can we keep this record safely?** Durable writes go through guarded helpers before they become
   evidence. A write-ahead log records the intended change first, so Meridian can recover or replay
   the write after a crash. An atomic file writer writes a complete replacement file first, then
   swaps it into place so readers do not see a half-written file.
2. **Where can we find it later?** Catalog, lineage, quality, search, and replay services track
   saved records so operators can locate them for audits, backtests, reconciliations, and reports.
3. **Where is the data coming from?** Ledger, Security Master, fund-account, and asset-operation
   stores keep source and approval details so accounting and investment-operation decisions can be
   explained later.

## Layer responsibility

Storage is responsible for saving, retrieving, and protecting records reliably. Other Meridian
layers decide the user workflow and screen presentation; Storage supplies the durable records,
lookup paths, and evidence trails those layers rely on.

## Key folders and files

- `Archival/` - safety tools for file-backed records, including the write-ahead log and atomic file
  writer.
- `Backfill/` - durable last-run backfill status plus per-symbol checkpoint and bar-count sidecars
  published under `Meridian.Storage.Backfill`.
- `Calendars/` - `FileBusinessDayCalendarSource`, the business-day calendars declared schedule
  conventions resolve against (ADR-025): one `<dataRoot>/calendars/{ID}.json` file per calendar,
  read once at host start in ordinal file-name order through the strict source-generated
  `BusinessDayCalendarFileJsonContext` (camelCase, unknown and repeated members refused) beside the
  built-in `WEEKENDS`. A file is refused, with a Warning naming it and the reason, for malformed or
  missing members, a version below 1, an id outside `^[A-Z][A-Z0-9]{1,15}$`
  (`BusinessDayCalendars.IsCanonicalCalendarId` in `Meridian.Contracts`) or not equal to its
  file stem, the reserved `WEEKENDS`, a weekend day that is not an exact English day name, no
  working day, inverted coverage or an id another file that passes these checks also defines (both
  are refused). A refused file loads nothing, and its Warning says whether each id it names (its
  `calendarId` and its file stem, which can differ) still resolves, from another file or as the
  built-in `WEEKENDS`; any other id stays unresolvable, the Warning says so, and it is never
  replaced by weekends only. A missing directory loads only `WEEKENDS`, and so, with a
  Warning, do a `calendars` path that is a file and a directory that cannot be listed (access denied
  is not read as an empty directory). `Calendars` and `RefusedFiles` list what loaded and what did
  not. The Application composition registers it and logs the terms capability line
  (`docs/operators/business-day-calendar-files.md`).
- `Config/StorageConfigExtensions.cs` - Storage-owned mapping from shared `StorageConfig` values
  into `StorageOptions`, including naming convention, date partition, sink, and profile defaults.
- `Coordination/` - file-backed shared-storage lease store implementation published under
  `Meridian.Storage.Coordination` for contracts-owned `Meridian.Contracts.Coordination` records.
- `Etl/` - ETL staging, audit, reject, and local JSON job-definition stores.
- `Interfaces/` and `Sinks/` - contracts and implementations that receive data to be saved.
- `Store/WriteOnceJsonStore.cs` - keeps analysis records that must never be rewritten, one durable JSON
  file per id. Of several writers racing for an id exactly one succeeds. Margin stress runs and kept
  holdings scenarios and replays use it. `ListAsync` returns whole records; `ProjectAsync` keeps only what
  its caller makes of each, for records too large to hold together.
  `ListProjectedAsync` can keep each file's row in a `WriteOnceProjections` between calls and read only files whose
  length or modification time changed. Do not use that where a list must check file content every time.
- `Store/`, `Policies/`, and `Replay/` - JSONL market-data storage, rules for using it, and readers
  that can play saved data back. `JsonlReplayer` external-sorts physical partitions by full UTC
  timestamp with ordinal file and physical-line tie-breakers, or explicit symbol ranks for grouped
  backtests. Every source event requires a valid persisted envelope and a payload matching its event
  type before symbol filtering. Replay
  takes an exclusive closed-capture lease; an unknown active writer reports unavailable input instead of
  false corruption at a partial tail. The live JSONL sink keeps the current file open, so a file it holds
  (its `.write-lock` is taken) is read as it stood when opened, up to its last complete line. Same-process readers of a source serialize preparation. Owner-only
  Unix spools retain one final run, read in bounded UTF-8 pages by offset without duplicate page
  files. Handles and admission close before each public yield. Atomic preparation admission keeps
  merge reader/writer use bounded. Sorting still scans the capture before first yield. Each spool
  line carries its sort key (UTC ticks, symbol rank, file index, line number) ahead of the event
  JSON, which is serialized once per run; merge passes compare keys and copy lines verbatim, and
  only the final paged read-back deserializes. Spool streams use 64 KiB buffers. `JsonFileIBDataResultStore` requires tenant/company scope on writes
  and queries, keys matching result identities by that scope, and excludes unscoped legacy rows
  during restart hydration.
- `Services/CanonicalSymbolRegistry.cs` - storage-backed canonical symbol resolver implementing
  the contracts-owned `ICanonicalSymbolRegistry` over the symbol registry store.
- `Ledger/` - authoritative accounting journal storage, source-event queries, tax-lot policy inputs,
  and dimension/command guardrails for instrument and book-position postings.
- `Integrations/` - file-backed provider integration manifest, connection, raw payload,
  quarantine, quarantine-review decision, quarantine replay payload, staging-record, and
  reconciliation-handoff evidence persistence for replayable no-code provider intake.
- `Operations/` - the shared append-only operational case-history implementation. It assigns a
  global sequence and SHA-256 predecessor/current hash, verifies the complete chain before reads or
  writes, rejects duplicate event identities and corrupt retained data, and uses an OS lock plus
  `AtomicFileWriter` copy-on-write append for browser/WPF processes sharing one data root.
- `SecurityMaster/` - reference-data stores that identify securities and preserve provenance.
- `DirectLending/` - direct-lending state, events, workflow audit, and transactional ledger handoff.
  Servicing reads combine normalized projections with retained aggregate fields not represented by
  the projection tables, including collateral, PIK election, and unamortized discount and premium.
- `AssetOperations/` - read-model projections for operational terms, lifecycle, cash flow,
  reconciliation, readiness, and evidence views.
- Stored bank transactions cannot be changed or deleted (Banking migration
  `009_bank_transaction_guard.sql`). A transaction can only be voided, once.
- `FundAccounts/`, `Banking/`, and `FundStructure/` - fund accounts, balances, statements, banking
  records, and fund-structure persistence. Banking transaction persistence keeps bank-side evidence
  amounts, dates, external references, void posture, and retaining operator identity durable for
  cash-reconciliation audit packages. Banking migration `004_payment_book_binding.sql` adds nullable
  `tenant_id`, `company_id` and `ledger_book_id` to pending payments. `007_payment_company_scope.sql` lets a
  payment record its tenant and company without a book (a book still needs both) and indexes pending rows
  by company; earlier rows are not backfilled. `GetPendingPaymentsForCompanyAsync` returns one company's
  pending rows and refuses a blank or `all` id. `FundStructure` owns the local JSON and in-memory
  fund-structure state stores, while PostgreSQL fund-structure service persistence stays in the
  storage-backed rows and migrations.
- `Reporting/` - tenant-bound PostgreSQL storage for immutable report bytes and catalogs, governed
  revisions, restatement requests, exact close/reconciliation receipts, append-only lifecycle and
  access audit chains, certified run manifests and run audit, scoped schedule snapshots, opaque
  access-grant state, durable delivery jobs, and provider receipts.
  Reporting migrations share a schema-scoped advisory lock and checksummed migration ledger;
  immutable rows and authority/payload fields are guarded against update or deletion. The store uses
  `MERIDIAN_REPORTING_CONNECTION_STRING` with the intentional ledger-connection fallback and
  `MERIDIAN_REPORTING_SCHEMA` (default `reporting`). Migration `010_reporting_operational_state.sql`
  adds tenant-bound run snapshots and tenant/company-bound schedule snapshots with canonical JSON
  digests and indexed identity checks. The live deployment probe also verifies the reporting
  migration-ledger key and non-null checksum, immediate non-expression conflict/idempotency keys,
  and the predicate-bound access-grant delivery key. When the reporting connection is absent, UI
  Shared can register file-backed run, schedule, custom-template, and starter-kit compatibility
  stores for local development, but the independent Reporting deployment capability remains
  blocked. Legacy file workflow and delivery-history repositories are not part of the default host
  composition and remain available only to explicitly constructed compatibility callers.
  Production omits all of these file authorities; they are not production recovery authority.
  Migration `013_reporting_statement_reconciliation_authority.sql` adds the exact
  tenant/company/workflow/document mapping and append-only mapping revisions for statement intake,
  evidence, snapshots, and JSON/CSV support artifacts. Those mappings reference the existing
  immutable artifact blobs; `PostgresStatementReconciliationReportAuthorityStore` verifies bytes on
  read and holds a session advisory lease while one host advances a workflow. The live deployment
  probe requires both statement-authority tables, the document guard/revision and revision
  append/guard triggers, and the exact `reporting-statement-reconciliation-authority:v1`
  compatibility marker. Production readiness additionally requires the concrete PostgreSQL store;
  a migration receipt or compatible-looking schema without that store does not certify the
  statement authority.
- `Runtime/` - atomic JSON storage for the latest host lifecycle shutdown receipt. Installed
  supervisor session receipts remain below the supervisor-managed data root and use the same
  write-through-then-rename durability posture.
- `Packaging/`, `Export/`, and `Maintenance/` - portable data packages, analysis exports, retention,
  tiering, and scheduled cleanup. CSV exports route headers and values through the shared
  spreadsheet-formula guard, including semicolon-locale segments, and quote commas, semicolons,
  tabs, quotes, carriage returns, and line feeds before publishing an artifact. The shared XLSX
  writer fixes ZIP entry timestamps and platform attributes so identical workbook inputs produce
  byte-identical artifacts and stable retained hashes.
- `Services/QualityTrendStore.cs` - crash-safe append-only quality history. New score events retain
  immutable input snapshots, input and canonical result SHA-256 identities, and a verified
  quality-evaluation outcome. Sequence/predecessor hashes, a durable chain head, deterministic
  pending-append recovery, and evaluation-id idempotency detect deletion, reordering, duplicate
  retries, malformed rows, and semantic edits instead of silently skipping them. Scores enter the
  process cache only after durable append succeeds; evaluation or retention failures return a
  validated Failed/Blocked receipt and retain the fallback receipt under `quality/outcomes/`.

### Streaming journal reads

Code holding an `ILedgerJournalStore` can test for `ILedgerJournalStreamReader`
and use `await foreach (var entry in reader.StreamAsync(query, ct))`. PostgreSQL
applies the same filters and ordering as `QueryAsync`, including every leg of a
matching journal. For replay checks use `StreamByAggregateAsync` with the
source event. It preserves `GetByAggregateAsync` visibility even for older
tenantless journals without an accounting period. Set the AppContext switch
`Meridian.FinancialOperations.UseLegacyPostingLookup` to true to restore the
original list lookup. A single enumeration holds a connection and a statement
snapshot. Keep the tenant scope stable and dispose the enumerator on early
exit. Avoid nesting another read on the same single-connection pool. A second
enumeration takes a new snapshot and can include backdated postings.

The reader builds one complete journal at a time. Callers accumulating results,
and the existing list methods, still consume memory proportional to their result
set. The stream does not limit a single unusually large journal or database sort
space. Use an explicit date or book scope on large exports.

## Accounting exports and portable evidence

Ledger-aware export projections, lot schedules and typed portable-journal validation belong to
the [accounting adapters](../Meridian.Storage.Accounting/README.md). Storage supplies generic
text-table writers, ZIP IO and an opaque payload-validation port; it does not reconstruct journals
or interpret accounting balances. Ledger-bearing package operations require the configured
accounting validator before publication or extraction. Market-data-only package callers retain
their existing behavior.

## Important workflows

`StreamingMinuteReconciliation` records the matching revision, discrepancy class, supported
field comparisons, page evidence and provider comparison. PostgreSQL exports preserve the
original JSON and its checked digest with numeric measurements. Portable packages keep the raw
tape. Lean exports resolve corrections and cancellations before writing trade quantities. Both
Lean and PostgreSQL select UTC observation dates even for hourly, monthly and unpartitioned
storage. The standalone PostgreSQL loader expects `observations.csv` beside `create_tables.sql`.

A seal holds an exclusive lease over discovery and hashing. Writers share that lease while
selecting an unsealed physical partition. A later observation goes to a numbered rotation.
Verification includes all rotations of a carry-in date and returns the exact checked scope.
`JsonlReplayer` can pin that scope, replay causal receipt order, or derive a restated view with
`EffectiveObservations` and an optional `KnownBy` cutoff. The default preserves the raw tape.
Parquet keeps enriched observations in versioned schemas with their complete JSON envelopes.

Security Master PostgreSQL searches break equal display names and full-text ranks with the unique
security ID, so offset scans such as corporate-action backfills visit every unchanged matching
projection exactly once. Search closes its ID reader before hydrating those projections on the
same connection. Separate page requests do not share a database snapshot when projections change.

Portfolio Records creates accounts with `IFundAccountStore.TryCreateAccountAsync`, an atomic
insert-only operation. A duplicate account ID returns false and retains the existing record;
account updates continue to use the separate upsert operation.
Both paths retain the store's tenant ownership checks.
Tracked bank-feed deliveries retain superseded line authority alongside the original database rows;
receipt reads validate account ownership and refuse unverifiable legacy source authority.
Ordinary account lookups and queries reject unresolved tenant scope before opening a database
connection; the explicitly authorized query across tenants retains its separate admission path.

### Operational case history

`FileOperationalCaseHistoryStore` persists Contracts-owned workflow transitions, actors, reasons,
assignments, retries, exceptions, input hashes, approvals, evidence, artifacts, recovery attempts,
terminal receipts, and bounded source-owned replay data at
`<DataRoot>/operations/case-history.jsonl`. Reads validate the whole global chain before filtering
by case or case type, so corruption is surfaced instead of skipped or silently truncated. The
browser and WPF composition roots share this same data-root-backed port; source modules such as
Strategies project their compatible read models from the retained history without depending on
Storage directly. Chain-head checkpoints are finalized without caller cancellation after the JSONL
commit, retry transient checkpoint failures, and surface an explicit post-commit exception carrying
the committed record when repair remains pending so callers never infer that durable work rolled
back.

Maintenance executions compose the shared terminal-outcome contract. Index rebuild invokes the
real `IStorageSearchService`; when that dependency is absent the operation returns `Blocked`
instead of claiming a no-op success. A successful rebuild must supply canonical before, staged,
and read-back item counts and SHA-256 snapshots; missing, incomplete, or mismatched proof blocks or
fails the operation. Scheduled, running, and terminal maintenance transitions are
retained through the same case-history spine when a durable history store is configured. Quality
maintenance distinguishes complete success, partial `CompletedWithWarnings`, total failure, and
no-input blocking from attempted/succeeded/failed input counts; cancelled work is not converted to
a false terminal failure. Scheduled archive maintenance also honours the task result's own
`Success` verdict, so a blocked task that counts no issues (for example a repair schedule with no
enabled strategy) is recorded as `CompletedWithWarnings`, never as a clean completion.

Archive-maintenance schedule mutations persist a validated candidate snapshot before publishing it
to readers under an in-process gate and a cross-process file lease; revision-aware replacements
reject stale snapshots while legacy revision-zero callers retain deterministic merge compatibility.
Retained invalid schedules are durably disabled with repair evidence, unreadable source documents
are copied to the maintenance quarantine, and the exact legacy monthly-compression preset is
migrated to the explicit first-Sunday expression `0 1 * * 0#1` without rewriting custom POSIX
schedules. Due and manually triggered executions create a durable claim/outbox record in the same
schedule snapshot that advances the occurrence. Active services renew the claim lease, restarts
requeue an unpublished occurrence with the same execution identity, and an expired claim already
marked running is retained as an interrupted/ambiguous failure instead of being replayed blindly.

### Market data and evidence

The alignment archive read opens closed JSONL captures, including compressed partitions. It
refuses corrupt data and limits file count, decoded text, candidate events and read time. Its
record IDs identify the logical relative archive path, line number and SHA-256 digest of the
line text so equivalent plain and gzip copies carry the same lineage.


Market data and evidence records enter through storage sinks. File-backed writes use the
write-ahead log or atomic file helpers so a crash is less likely to leave a half-written record.
Storage sink flush behavior uses the Core-owned `Meridian.Core.Services.IFlushable` contract rather
than an Application service dependency. Saved records feed replay, packaging, exports, catalog
lookup, lineage checks, quality scoring, and maintenance jobs.

Backfill status and checkpoint sidecars are Storage-owned durable records published under
`Meridian.Storage.Backfill`. They persist the shared Contracts-owned
`Meridian.Contracts.Backfill` result payload plus per-symbol checkpoint and bar-count maps under
the storage root through `AtomicFileWriter`, allowing interrupted jobs to resume without
Application owning file persistence details.

Adaptive partition placement recommendations are Storage-owned through
`AdaptivePartitionPlacementPlanner`. The planner converts observed event volume, coverage window,
symbol count, provider/source breadth, and event-type breadth into a recommended
`PartitionStrategy` plus storage profile, then maps the recommendation back to concrete
path-driving `StorageOptions` fields. Backfill orchestration opts into those recommendations for
request-scoped placement while broader tier-promotion automation remains a separate workflow.

Shared-storage coordination lease persistence is Storage-owned durable state. The
`SharedStorageCoordinationStore` in `Meridian.Storage.Coordination` persists Contracts-owned
lease records under the configured
coordination root with per-resource lock files and `AtomicFileWriter`; Platform owns lease renewal,
coordinator election, split-brain detection, scheduled-work ownership, and subscription ownership
decisions, while Application consumes those services through the shared contracts.
Lease, position-snapshot, and other identity-partitioned file paths use the Core rooted-path guard:
identifiers remain one validated component, resolved paths must stay beneath the configured root,
and links/reparse points at either the configured root or an existing descendant are rejected before
reads, writes, locks, or deletes.
Unsafe identifiers fail without creating a sanitized alias or touching a sibling path.

Storage profile presets preserve existing persisted identifiers. The default profile ID remains
`Research` for compatibility, while APIs and operator surfaces display that preset as `Strategy`
for historical analysis, backtesting, and paper-validation preparation. The `Archival` preset keeps
long-retention evidence moving through hot, warm, cold, and archive tiers. Tier migration verifies
copied payload checksums before deleting source evidence when a rollover is configured to move
rather than copy files, and rejects non-positive parallelism before touching hot-tier or target-tier
files so operator misconfiguration cannot hang a migration or delete evidence.
Migration selects source entries through discovery beneath the configured root and rejects symbolic
links or reparse points instead of trusting lexical containment alone. Rooted guards also check the
final compression-adjusted destination before access and again after copying and compression finish,
before atomic publication. Source deletion rechecks both paths after successful target verification.
`Config/StorageConfigExtensions.cs` keeps the shared AppConfig storage
section-to-`StorageOptions` mapping in the same project that owns the durable storage option types
and profile presets.

Canonical symbol resolution is Storage-owned because it wraps the durable symbol registry and its
identifier indexes. Application composition registers the Storage implementation behind
`Meridian.Contracts.Catalog.ICanonicalSymbolRegistry` for canonicalization and Security Master seed
workflows. `ICanonicalSymbolRegistrySecurityMasterWriter` provides bounded, atomic source
reconciliation: obsolete Security Master aliases and provider mappings are removed for supplied
security IDs, independent alias provenance and operator overrides survive, and the resolver cache
is replaced after durable success. Rich aliases retain their explicit source and disabled state
even when the same spelling also appears in the plain alias list. Historical aliases without
Security Master provenance are not deleted by guessing ownership from their spelling.
Security Master-governed identifiers (ISIN, CUSIP, FIGI, SEDOL) are seeded as Security Master-owned
aliases; reconciliation replaces those identifiers with the supplied values and clears ones Security
Master no longer supplies, while identifiers another source populated are kept. Identifier aliases written by the earlier seed
(source inferred from spelling, value equal to the typed identifier) are claimed as Security
Master-owned on the next reconciliation, but only for identifier kinds Security Master supplies.
Security Master identifier lookup preserves provider authority: a provider-bound canonical
identifier resolves only for the exact normalized provider. The legacy primary-identifier fallback
is available only for providerless records that have no authoritative identifier row, so an omitted
or incorrect provider cannot select a provider-bound security.
The optional atomic-migration capability builds the complete candidate registry and lookup caches
off to the side, persists that candidate through `AtomicFileWriter`, and publishes it only after
the durable replacement succeeds. Conflict, cancellation, or write failure leaves both the live
registry and migration marker unchanged.

Startup no longer imports or archives legacy fund-account or fund-structure JSON snapshots; it only
runs the schema migrations and marks the store ready. The `legacy_import_receipt` tables remain in
the schema through their migrations but are no longer read or written. Fund structure still
persists the linked-account identity set independently from active links and assignments, so
disconnected account nodes keep their type and uniqueness semantics after restart.

### Accounting and Security Master evidence

Security Master cache refreshes build a complete candidate map without blocking writers, capture
every accepted upsert during that build, reconcile those writes by record version, and publish the
result with one reference swap. Readers therefore see a complete old or new master, while a write
accepted during `ReplaceAll` materialization is not discarded by the swap.
PostgreSQL also rejects lower-version projection upserts atomically at the parent row. A rejected
record cannot rewrite identifiers, aliases or asset-specific child tables and sends no change
notification. Deactivation and checkpoint writes cannot regress their versions. Rebuilds reload
effective durable records before publishing cache state or evaluating identifier conflicts, so an
older prepared batch cannot poison a cold cache after its write is skipped.

Every projection-writing transaction also issues `pg_notify` on a per-schema channel, so other nodes'
`SecurityMasterProjectionChangeListener` refresh the changed security (version-guarded) once the write
commits; rolled-back writes announce nothing. Aliases keep an append-only revision history
(`038_security_master_alias_revisions.sql`, following immutable migrations 036 and 037): corrections append a revision and recorded-as-of reads
resolve each alias from the latest eligible revision at the stored-timestamp cutoff. This is not a
commit-consistent historical snapshot or a retained evaluation receipt. An alias ID stays bound to its first security even after it is
retired, so neither alias upserts nor projection replacement can continue its history elsewhere.
Projection reads stamp their alias list with the security's revision count (`SecurityAliasSnapshot`);
a projection write carrying aliases read before a later alias write keeps the current alias rows
instead of writing the superseded snapshot back, and the projection cache keeps the newer-stamped
alias list, so an overlapping rebuild or amendment cannot undo an alias correction. Warms and full
rebuilds install through `SecurityMasterProjectionCache.ReplaceAllAsync`, which opens the upsert
capture before the durable read, so a local create or amend landing mid-warm survives the swap.
Every remote notification rereads, even one older than the cached version, because aliases move
independently of the projection version. MoneyMarketFund, CertificateOfDeposit,
Deposit and CryptoCurrency projections are written by `SecurityTermsProjectionRegistry` descriptors
rather than hand-written writers.

Ledger journal writes fail closed for instrument-bearing postings. In practice, this means Meridian
will not save a securities, dividend, accrued-interest, corporate-action, option, futures, short, or
symbol-scoped accounting line unless the line carries approved Security Master provenance and ledger
mapping evidence for the same instrument. This prevents an accounting entry from claiming one
symbol at the journal level while posting a different instrument line underneath it. Until durable
journal writes carry line-level Security Master ids, one journal entry may not combine multiple
instrument symbols behind one entry-level Security Master id.

Direct-lending loan accounts (`LoanPrincipal`, the interest, fee and penalty receivables, and since
PRD-115 `PrepaidInterestLiability` and `UnappliedCashLiability`) are on the guard's instrument-account
list, so a line on any of them needs Security Master evidence even if it arrives without a symbol.

Ledger journal writes that opt into treasury-ledger metadata also fail closed. When a posting carries
effective-date, idempotency, fund-event, capital-account, investor, payment-intent, or settlement
metadata, `LedgerPeriodPostingGuard` requires an effective date inside the target accounting period
and a non-empty idempotency key before the write can reach Postgres. Partial fund-event context must
also include fund event id, fund event type, and capital account id so private-capital postings can
be reconstructed from durable journal evidence. Postgres journal storage also keeps partial unique
indexes for aggregate-scoped command id, source event id, and normalized metadata idempotency key so
retry attempts fail closed at the durable ledger boundary instead of relying only on caller-side
checks. When LedgerJournalEntryWrite carries an AccountingPostingCommandDto, storage normalizes the write metadata from that command and rejects missing command identity, mismatched aggregate/period/ledger-book scope, pending reviewer state, non-human material origin, missing evidence/rationale, or correction intents without source journal lineage before append.
Canonical `AssetAccounting.*` commands use the stricter evidence contract: operator rationale and
string links are navigation only, and storage requires complete typed retained identity, SHA-256,
source reference, accepted reviewer, UTC review/retention timestamps, effective date, positive
version, retained-by actor, and subject scope before append.
The durable aggregate remains `JournalEntry` with balanced child `LedgerEntry` rows. `LedgerDurableBalanceRule`
applies the journal seal's rule (at least two legs, stored debits and credits exactly equal at 10
decimal places) before an append opens its transaction, so an entry that only balances within the
in-memory tolerance is refused with a validation error naming the journal and the residual. Candidate
journals, Asset Operations economic state, projection events, and balance snapshots are not accepted
as alternate accounting facts.
`LedgerChartEnforcement` then checks that every line posts to an account a chart vouches for (a
bound `ChartAccount` or a `StandardChartOfAccounts` registration). `MERIDIAN_LEDGER_CHART_ENFORCEMENT`
selects `Report` (default: log a warning), `Enforce` (refuse the append, naming the journal entry and its source event) or `Off`. The posting guard
also refuses an approved adjustment whose `PostingCommand.PreparedBy` matches its approver
(case-insensitive), so maker-checker holds at the store for writers that record a preparer.
Retained journal aggregates are sealed at the posting transaction's deferred boundary. Parent and
leg inserts share a transaction-scoped per-entry lock, and initial legs require a short-lived open
marker owned by the parent transaction. A racing or later child therefore fails closed even from a
repeatable-read snapshot that cannot observe a newly committed seal. Migration backfill holds both
journal tables against writers until validation, sealing, and trigger installation complete.

Periods of one ledger book may overlap, for example an adjustment period. Because the period guard
inspects only the period a posting names, `PostgresLedgerJournalStore` also rejects an append whose
posting date falls inside a different hard-closed period of the same book, after taking the
audit-head write lock. An open overlapping period therefore cannot add activity to dates a hard
close has finalized; date the entry outside the closed range or use a governed reopen. Legacy
periods without a ledger book are not compared.

`LedgerPostingAccountingDate` gives the one date these checks and the policy-in-force lookup use: the UTC day
the posting occurred on, except for automatic trade, commission and fee postings, which use the exchange trade
date they carry. That date must match the posting command and be at most one day behind or seven days ahead of
the UTC day, so a grant cannot be used to pick an arbitrary period. `JournalAccountingDate` in `Meridian.Ledger`
gives the same date for a journal already retained; period-end reads select by it, not by timestamp.

Ledger period close writes also fail closed for reviewed automation. `PostgresLedgerBookService`
rejects assistant or automation-origin close requests before saving the period status, period-close
event, or operator inbox sign-off work item so period locks remain human-approved accounting
records.
Hard close additionally hydrates the period journal and refuses the status mutation while any
dimension-scoped Revenue or Expense balance remains non-zero. Closing-entry projection and approval
stay in the shared workbench; Storage owns the final invariant at the durable period boundary.
Governed restatement can move only a hard-closed period back to soft close, and only for a human
Controller or Fund Controller command with a reason, approval reference, and one retained evidence
artifact that identifies the period, ledger book, reversal/restatement intent, and approval. The
reopen event retains the prior status and clears the hard-close timestamp so subsequent writes still
flow through the existing soft-close adjustment approval guard.

Ledger tax-lot state is stored as account-scoped policy records plus open-lot records in the ledger
schema. The storage layer keeps the FIFO/LIFO/HIFO/SpecificId policy inputs and open-lot balances;
relief projection, approval workflow, and tax-reporting exports remain outside this project.
Migration `V_ledger_051` keys lot-label and policy uniqueness, the open-lot index, and the store's
open-lot, label, policy and successor-label lookups on `lower(financial_account_id)` so storage agrees
with `LedgerAccount`'s case-insensitive `FinancialAccountId` equality; stored casing is preserved, and
the migration raises with the conflicting group and row counts before any DDL when retained rows
already collide under the case-insensitive key. Focused proof: `TaxLotAccountCasingPostgresTests`.
Closed-period trial-balance financials now preserve the dimension envelope available on retained
journal metadata when building report rows. The ledger book service groups balances by account and
dimension key, then fills the book fund profile as the default fund dimension, so entity,
strategy, capital-account, instrument, cost-center, counterparty, and external GL context is not
lost before browser, WPF, reporting, or export callers consume the shared report DTO.
When a governed draft candidate emits line-entry keyed dimension tags, closed-period financials
prefer those line-specific dimensions before falling back to journal-level tags. This lets generated
multi-line postings retain different cost-center or external-GL scope per line while the underlying
ledger engine remains immutable and posting-gated.
Ledger-period summaries count open reconciliation breaks only when the operator work item carries
explicit ledger-period or ledger-book scope in its route, audit reference, or scope metadata; global
inbox breaks no longer leak into unrelated book closes.
New ledger writes persist the first-class `LedgerEntry.Dimensions` value into
`journal_legs.dimensions` as JSONB and rehydrate it with each ledger line. The metadata-tag path
remains a compatibility fallback for older retained rows, but new dimensional accounting evidence
should use the line property so reports, external-GL mapping, close checks, and future query
filters do not have to infer line scope from journal-level tags. The journal store canonicalizes
line dimensions before storage, query containment, and rehydration so fund, entity, sleeve,
strategy, investor, capital-account, instrument, book-position, tax-lot, cost-center, counterparty,
external GL, and customer-neutral scope values use the same trimmed durable shape.
`PositionId` is stored inside the existing dimensions JSONB envelope and retained through closed-
period hydration and report filtering; it does not require a new journal column or position-balance
table.
`PostgresLedgerJournalStore.QueryAsync` provides the first durable journal-read seam for those
line dimensions: callers can combine ledger-book, period, aggregate, account, posting-date,
accounting-effective-date, and line-level dimension filters. Effective-date filters use retained
`JournalEntryMetadata.EffectiveDate` with the UTC posting date only as a legacy fallback, so
late-posted adjustments and reversals remain visible to period reconciliation. The store applies
line-dimension filters against `journal_legs.dimensions` instead of
guessing scope from account names or browser/WPF state. Empty queries fail before opening a
connection so production journal reads stay explicitly scoped. Account and line-dimension filters
first identify matching journal entries, then rehydrate every retained leg for those entries, so
durable scoped reads do not return unbalanced partial journals to close, reporting, reconciliation,
or export consumers.
The `PostgresLedgerJournalStore.TenantReads.cs` partial keeps caller resolution, read predicates,
and unscoped-read refusal together. It shares the existing store fields and preserves both
deployment-boundary and fail-closed tenant enforcement.
`LedgerJournalEntryQuery.SourceEventId` also filters the existing indexed
`journal_entries.source_event_id` column, allowing a book/event proof chain to find its immutable
journal without scanning unrelated metadata. No projection-event-to-journal link table, alternate
schema, or new route is introduced.
`LedgerJournalEntryQuery.FillId` and `.OrderId` find postings by the execution identifiers their
metadata recorded: `fillId` exactly, and an order through the `source.orderId` tag or, for a GUID
identifier, the `orderId` field. Migration `V_ledger_075` adds partial expression indexes on exactly
those three metadata expressions (only postings that recorded the identifier are indexed), so the
lookup does not scan unrelated metadata; callers still bound it by book (the execution-lineage route
always does). The filter SQL and the index expressions must stay textually identical for the planner
to use them.
Approved typed posting commands stamp command, approval, source-event, Security Master, book
position, projection model/run/event, and selected rule-pack/rule identities into normalized journal
metadata while retaining typed evidence and line dimensions. Conflicting pre-existing command-owned
tags fail before append.
`RetainedPostingEquivalence` validates supported cash-flow attribution before comparing its exact
versions, group membership, and category values through the existing ordered line correspondence.
Fresh draft GUIDs can replay the same posting without excluding attribution from comparison.
Unknown, malformed, partial, or changed evidence refuses replay; all unrelated metadata, ordered
economics, and posting scope retain their existing checks. Retained IDs and journal bytes do not change.
`RetainedPostingEquivalence.AccountingTimestampsMatch` exposes the same schema-owned timestamp
comparison to canonical asset replay: PostgreSQL microsecond precision, including pre-epoch and
infinity handling. It adds no tolerance. Original command timestamps remain bound to their immutable
fingerprints; comparisons against stored values do not replace them with a current or rounded clock.
`LedgerJournalStoreHydrationExtensions` rebuilds an in-memory `Meridian.Ledger.Ledger` from that
durable journal-read seam, including an as-of helper that scopes by ledger book and upper occurrence
timestamp so restart, close, and reporting projections can hydrate from the stored spine before
running ledger-owned trial-balance or statement logic.

`LedgerJournalStoreHydrationExtensions` rebuilds an in-memory `Meridian.Ledger.Ledger` from that
durable journal-read seam, including an as-of helper that scopes by ledger book and upper occurrence
timestamp plus a book/period helper for close-period reporting, so restart, close, and reporting
projections can hydrate from the stored spine before running ledger-owned trial-balance or statement
logic. `DurableAutomatedJournalPoster` implements the ledger-owned
`IAutomatedJournalPostingTarget` contract so approved automated projector output can use the same
target shape as in-memory backtests while still appending to the governed journal store first. It
is deliberately not registered in DI: `AddLedgerJournalStore` and the host storage composition do
not bind `IAutomatedJournalPostingTarget`, because production automated journals (for example daily
mark-to-market) flow from `AutomatedJournalIntakeRunner` into manual journal workbench drafts, and
the workbench lifecycle owns approval and posting. Binding a second posting path could post the same
journal twice. The type stays as a tested durable implementation for direct construction.
`PostgresLedgerBookService` now uses that book/period hydration path before building period-close
trial-balance summaries, keeping UI-facing close evidence tied to `ILedgerJournalStore.QueryAsync`
and ledger-owned balance math.

### Direct lending and operational projections

Direct-lending persistence normally shares the Security Master storage lane. When
`MERIDIAN_SECURITY_MASTER_CONNECTION_STRING` is configured, direct-lending state, events, accruals,
cash transactions, allocations, fees, projected cash flows, workflow audit, journals, reconciliation
records, servicer reports, outbox records, and checkpoints use that connection and schema unless a
legacy `MERIDIAN_DIRECT_LENDING_*` override is explicitly supplied.

Direct-lending saves can include projected journals in the loan transaction.
For a remittance, the same transaction validates and consumes the current claim, applies
the loan change and persists the event, journal, outbox and owner-unique receipt. A failed
journal append rolls these writes back together. Migration 013 adds the versioned statement
snapshot, claim and receipt tables and two compatibility views for the historical 005 keys.
Do not write new statements into the separate 006 import tables. Reconcile competing history
and confirm the original file digest before an explicit cutover.

Migration `016_loan_event_guard.sql` makes PostgreSQL refuse updates, deletes and truncation of
`loan_event`. Correct a loan with a new event.

Direct-lending outbox polling claims pending messages with a PostgreSQL `FOR UPDATE SKIP LOCKED`
update and moves `visible_after` forward as a short lease before returning work to a dispatcher.
That keeps multiple hosted workers from processing the same message concurrently while still
allowing abandoned messages to become visible again after the lease window. Outbox inserts are
idempotent on `(topic, message_key)` so retried loan saves do not enqueue duplicate dispatcher work
for the same domain event. A repeated insert changes one thing: a pending message with no retained
tenant takes the tenant of the later command, so a strict-tenant host can claim it. The Application-owned dispatcher also bounds configured batch size and
poll interval values before calling this store so bad environment overrides cannot make the
database-backed worker ineffective or spin in a tight retry loop.

Asset Operations persistence stays separate from `security_master`. Its default schema is
`asset_operations`, configured by `MERIDIAN_ASSET_OPERATIONS_CONNECTION_STRING` and
`MERIDIAN_ASSET_OPERATIONS_SCHEMA`, so Direct Lending, bonds, and later asset classes can publish
shared operational read models without moving servicing or accounting command tables into Security
Master storage.
Security Master continues to own canonical security identity; Asset Operations records consume that
identity, and Storage preserves each module's records without introducing a parent Instrument Master
or reversing the dependency into Reference Data.
`002_instrument_position_projections.sql` adds Security Master-keyed role and book-position payloads
plus append-only position economic-state history. `IInstrumentPositionProjectionStore` exposes
unfiltered security history, effective-dated security/book lookup, position lookup, and a
transactional compare-and-swap write without exposing a ledger-balance API. Its PostgreSQL and
in-memory implementations apply the same missing-role, date-window, overlap, cross-book, owner,
dimension, provenance, stale-version, identity, state-version, lineage, approval, and replay guards.
Composition binds both Asset Operations projection interfaces to the PostgreSQL store when its
connection is configured and only registers the in-memory fallback when that durable store is
absent. The compatibility aggregate command derives the
persisted version inside the same serializable write while preserving the legacy ability to import a
strictly newer sparse version; exact `ExpectedVersion` compare-and-swap remains exclusive to the
dedicated store. New dedicated writes require retained event provenance and evidence. PostgreSQL
takes deterministic scope locks before row locks so concurrent writers cannot both establish
overlapping active positions or lose a same-position update; multi-statement reads use a repeatable
snapshot so position and economic-state versions cannot tear. The in-memory implementation retains
the same approval evidence, defensively clones caller-owned payload graphs, and preserves the first
approval on idempotent replay.

`003_instrument_position_projection_guards.sql` normalizes approval rationale, source provenance,
book/owner scope, and projection lineage identifiers used by those guarded queries. Existing
aggregate writes preserve typed collections when older callers send default-empty fields; existing
Security Master, direct-lending, portfolio, fund-account, and asset-family rows are not backfilled or
migrated. Economic-state payloads retain their matching typed lineage, allowing every append-only
factor event to survive a later current-position update. Role and position identities cannot move
across Security Master, owner, role, or ledger-book boundaries, state versions cannot be replaced,
and idempotent replay preserves the original approval actor, reference, rationale, and timestamp.
`007_position_projection_lineage_history.sql` adds append-only lineage history independent of the
current position and economic states. It backfills lineage still present in those rows and rejects
conflicting retained run identities; it cannot reconstruct standalone lineage overwritten before
the migration. New writes retain lineage in the same transaction as the position update.
`008_asset_accounting_event_security_revision.sql` indexes accounting event projections by security, version
and ledger book for the Security Master revision-usage read; it changes no rows.
`004_asset_accounting_event_spine.sql` adds append-only, fingerprinted versions of the canonical
Acquisition, Capitalization, Valuation, Income, Corporate Action, Impairment,
Depreciation/Amortization, and Disposal spine. Store writes require exact prior spine and current
book-position versions, preserve lifecycle/evidence history, and reject payload drift on replay.
`V_ledger_027__atomic_tax_lot_posting.sql` adds immutable mutation-batch and tax-lot mutation
evidence beside versioned lots. `PostgresLedgerJournalStore.AppendAssetPostingAsync` takes
serializable scope locks, rechecks period and selected-lot CAS, appends the governed journal, creates
or consumes lots, and retains before/after snapshots in one transaction; stale state or any failed
append rolls the entire batch back, while an exact canonical fingerprint returns the retained result.
Asset Operations migrations run under a schema-scoped advisory lock and a checksummed migration
ledger, preventing concurrent first-start races and repeated DDL/history rewrites after restart.

Fund-structure local-first persistence uses Storage-owned state stores. The JSON-backed store writes
complete snapshots through `AtomicFileWriter`, and the in-memory store preserves the same snapshot
shape for deterministic tests and local workflows while Application keeps orchestration and service
composition.

ETL local job definitions are also Storage-owned. The JSON-backed `EtlJobDefinitionStore` writes
operator-created ETL definitions under the storage root using `AtomicFileWriter`; Application wires
the store through the shared `Meridian.Contracts.Etl` contract.
ETL staging validates retained file names before writing under the job staging directory, rejecting
path segments or traversal names from remote transports so source provenance cannot redirect the
staged artifact path.

Provider integration manifests are Storage-owned durable configuration and evidence records. The
file-backed integration store persists approved manifests, connection instances, raw payloads,
quarantined records, staging records, and sync-run summaries under the resolved data root using
`AtomicFileWriter` so monitoring can explain run status and mapping changes can replay retained
source payloads without reacquiring provider data. Workstation-hosted flows can request a
tenant-scoped store partition so provider manifests, connections, dry-run evidence, and activation
state remain isolated by the authenticated tenant session.
Manifest revisions are immutable by id and version; identical saves are idempotent and changed
content under an existing version is rejected. A cross-process compare-and-set promotion updates
the durable current pointer only after revision content has been written. Restart follows that
pointer, preserving unpromoted candidates without treating the highest stored version as current.
Payloads and sync runs retain exact manifest version/digest bindings. Legacy migration preserves
only the revision actually available and does not manufacture overwritten versions or backfill
unprovable historical provenance. This store owns integration configuration persistence; provider
alias and capability-factory composition remain in their existing ProviderSdk/Infrastructure owners.

`IProviderIntegrationIdentityDecisionStore` retains each identity decision under its sync-run and
decision IDs. The file-backed implementation takes a per-decision cross-process lease, accepts an
identical retry, and refuses changed content for a retained decision before an atomic write. Listing
reads only the requested sync-run directory; the existing tenant-store partition remains the scope
boundary. Retention records the decision evidence and does not itself grant activation authority.

Accounting configuration persistence keeps rich posting-rule payloads and saved Accounting Rules
Studio regression cases as durable workspace-owned records. PostgreSQL stores saved rule test cases
in `accounting_configuration_rule_test_cases` so service-owned dry-run regression suites round-trip
beside chart accounts, journal templates, posting rules, and configuration audit events. Durable
configuration workspaces are scoped by fund profile plus a non-null configuration scope derived
from `LedgerBookId`, and chart/template/rule/test-case child rows use the same scope so a fund can
retain separate primary, GAAP, tax, or shadow-book rule studios without delete/replace operations
crossing ledger-book boundaries. The ledger-book scope migration drops and recreates the scoped
workspace foreign keys before rebuilding composite keys, keeping migration replay compatible with
operational schema validation.
PostgreSQL accounting configuration workspaces are now keyed by tenant, company, fund profile, and
configuration scope, and chart/template/rule/test-case child rows use the same composite scope.
Audit reads filter by retained `tenant_id` and `company_id` when shared endpoints supply
authenticated tenant/company context, keeping Postgres-backed Rules Studio audit history isolated
across tenant/company boundaries.

Governed reporting persistence stores each series revision under its immutable tenant and scope
identity while lifecycle state advances through compare-and-swap aggregate versions. State payloads
retain a SHA-256 checksum and are hydrated only when their indexed identity, tenant, lifecycle
state, and checksum agree. Lifecycle audit events are appended in the same serializable transaction.
Optional immutable-array fields are canonicalized from their default value to an empty collection
before source-generated JSON persistence and after hydration, keeping equivalent reporting state
serializable and deterministic across callers. Database triggers require contiguous versions and
the retained previous hash, and reject later
updates or deletes. Restatement approval updates the request and creates the next report revision in
one transaction, so a failed revision insert cannot leave an approved request without its draft.
Reporting delivery persistence also keeps run and package identity separately, lists grants and
receipt-bearing jobs only through exact tenant/package keys, and prevents authority, recipient,
provider-message, access-grant, lifecycle, and receipt evidence from being replaced or moved
backwards. Retry claims use leased skip-locked rows, while terminal provider and audited-download
receipts append without overwriting prior evidence.
`PostgresReportingRunStore` retains the canonical certified manifest and run audit under tenant/run
identity, re-hashes the manifest, audit, and certified rows before returning them, and treats
identity or digest drift as operational-state corruption. Tenant/run create claims use expiring,
version-fenced leases, and aggregate saves reject stale expected revisions so concurrent or retried
creators cannot overwrite a newer retained run. `PostgresReportingScheduleStore` retains the
complete scoped schedule set in a serializable transaction under tenant/company/schedule identity,
verifies each canonical payload digest on read, and uses expiring version-fenced execution leases
for due work. Missing, expired, or superseded leases fail closed instead of allowing duplicate
schedule advancement. Production readiness requires these PostgreSQL stores plus the migration-010
run-claim and schedule-lease tables/columns and every migration-owned unique/idempotency control to
pass the live schema probe; file-backed reporting stores remain local/development compatibility
and keep the deployment gate blocked. These operational snapshots support the canonical Reporting
services; they do not replace governed lifecycle, artifact-vault, release, or delivery-receipt
authority.

## Glossary

- **Atomic file write** - write a complete new file in a temporary location first, then swap it into
  place in one step so readers never see a partial file.
- **Lineage** - metadata that explains where a record came from and why it is trusted.
- **Security Master** - Meridian's source of truth for identifying securities and financial
  instruments.
- **Tax lot** - the specific quantity of an instrument bought or sold at a known price and date.
- **Write-ahead log (WAL)** - a crash-safety log that records intended changes before the final
  storage file is updated, making recovery possible if the process stops mid-write.

## Audit hardening (2026-11)

- **Portable packages.** `PortableDataPackager` writes through `AtomicFileWriter.WriteStreamAsync`, so a cancelled or failed run never leaves a truncated `.zip` under the final name. The package checksum and size are recorded only on the returned manifest and `PackageResult`, and they match the file on disk. The manifest embedded in the zip leaves them empty, because a file cannot contain its own hash; `ListPackageContentsAsync` reports the size from the file on disk. The embedded manifest is written as the last entry, so it includes the supplementary-file inventory.
- **Package verification and format compatibility.** `ValidatePackageAsync` hashes every declared data file in place, without extracting it, and compares it with the manifest size and SHA-256 digest. A package is valid only when no file is missing, corrupt or carries a malformed digest, and when no entry would make import refuse the package. Such entries are undeclared, escape the destination or are repeated. Files with no recorded digest leave the package valid but are listed in `UnverifiedFiles`, and `ContentVerified` stays false. Validation and import both call `PackageFormatCompatibility.Assess` first. They refuse a manifest with format major version other than 1, a malformed version, or a `minRequiredVersion` newer than this build's reader version (`1.6.1`). Refusal happens before any ledger or data entry is read, and import leaves the destination untouched. Manifests that omit the version fields are read as format 1, the original baseline. Validation does not assess provider licensing, dataset completeness or financial reconstruction.
- **Parquet conversion.** `ParquetConversionService` writes atomically and throws on cancellation, so a partial output can never be mistaken for a completed conversion.
  A plain file and its `.gz` are one archive and one Parquet copy. If the two differ, the conversion counts an error and writes nothing. Every stored compression format is converted. Prices are stored as exact decimals, a number too long for that as a double, and a missing value stays empty. Each copy records the converter version and a SHA-256 digest of the decompressed JSONL in its footer. Within the conversion age limit, reuse requires reading the source and matching the digest, even when timestamps agree. A change between schema discovery and writing fails the conversion and leaves the prior file in place for retry. Older copies remain readable and are rebuilt when eligible.
- **Defragmentation.** `FileMaintenanceService` records each merge under `_lifecycle/merge-plans` before it publishes the merged file, then deletes the sources and removes the plan last. After a crash or a failed delete, the next defragmentation run checks the merged file against the plan and removes the leftover sources, so no event stays stored twice. Records that arrived in a source meanwhile are kept. Compression, tier migration and lifecycle rules skip the files of an unfinished merge. The scheduled task reports failed merges as failures.
- **ETL audit and reject logs.** `EtlAuditStore` and `EtlRejectSink` append through `DurableLineAppender`. Appends to one file are serialized by striped locks, hashed case-insensitively on Windows and macOS, and each line is flushed to disk. When a log file or job directory is newly created, its directory entry is fsynced before the append is acknowledged.

`ScheduledArchiveMaintenanceService` computes its "executions today" window in UTC.

### Synthetic fill authority and historical accounting exports

Ledger migrations 069–071 retain operator-delegated synthetic fill authority, the immutable policy
snapshot used after restart, and a shared unique fee identity across automatic fills and reviewed
reconciliation corrections. The write boundary validates exact authority, typed USD economics and
scope in the posting transaction. Fee uniqueness is independent of run/draft/fill identities, so
competing handoffs cannot double-book an expense. Exact receipt recovery remains idempotent; linked
human reversal/rebook flows retain their separate correction lineage.

`GeneralLedgerExportBuilder` freezes one `general-ledger.v1` journal-line dataset into a ZIP of
CSV, exact text-cell XLSX, typed-decimal Parquet, symbol P&L CSV/JSON, and an agreement/evidence
manifest. Every artifact is hashed; the snapshot digest binds book, period/version, ordered lines,
retained disposal history, historical open positions and any selected approved marks/reference data.
Legacy currency detail remains explicitly `book-base-currency-only`; transaction currency is never
invented. The bounded export accepts at most 100,000 journal lines/history rows and refuses decimal
values that cannot be encoded exactly. CSV neutralizes formula-looking text; XLSX retains source
text in inline-string cells so neither formulas nor floating-point coercion alter it.
The manifest's `closeBinding` says whether the figures are final (`GeneralLedgerCloseBinding`):
`Provisional` for a period that is not hard-closed, `BoundToClose` when the export names the
immutable `LedgerPeriodCloseSnapshot` of the exact exported period version (content hash, close
event, closed-at), and `ClosedUnbound` when the period is hard-closed but the store returned no
snapshot. A snapshot from another period, book or version is refused, as is one whose retained
bytes fail `VerifyIntegrity`. The export route resolves the snapshot from
`IAtomicLedgerPeriodCloseStore` and repeats the state in the `X-Ledger-Close-Binding` header. The
journal export route does not carry this binding yet.

`ILedgerOpenPositionReportingSnapshotSource` is an opt-in reporting capture. PostgreSQL reads full
immutable lot after-snapshots in the journal's repeatable-read transaction, restoring historical
quantity **and basis**; it does not substitute the current basis used by the quantity-only historical
helper. An explicit query `EffectiveTo`/`OccurredTo` also cuts the lot versions at that exact
effective date/UTC occurrence time; an admitted mutation cannot depend on an excluded prior state.
Missing, discontinuous or retrodated mutation chains block unrealized P&L explicitly.
Inventory coverage failures are scoped to their financial account and symbol. Canonical historical
acquisition accounts establish lot-carrying roles; typed, source-backed dividend receivables and
Direct Lending subledger assets retain their independent accounting roles. Unknown instrument
assets still block their own scope, so renamed journal-only equities cannot masquerade as zero lots.
Native cash-dividend preparer receipts explain only their exact retained USD receivable role and
source binding; this classification does not convert preparer attestation into independent approval.
`GeneralLedgerSymbolPnlBuilder` reconciles canonical disposal proceeds/basis and booked/economic
realized results. Unrealized v1 supports long unit common equity with same-currency basis, historical
instrument currency identity and an independently approved per-unit close snapshot. Other asset,
multiplier or FX cases remain unavailable with reasons, never fabricated zeroes. Exports do not
certify close or tax finality, post journals, or claim compatibility with a named external GL.

Automatic fill accounting has a separate, explicitly delegated system origin. Ledger migration 069
retains operator-activated grants for one tenant, financial account, USD book, open period, policy
version, accounting-mapping revision, and synthetic source mode. The journal append transaction
locks and rechecks the retained grant and mapping revision; revocation blocks new appends while
exact retained replay remains available. Ordinary fills require atomic canonical-lot publication;
only commission and identified fee journals use the journal-only path. Assistant origins and
human approval workflows retain their existing guards. Grants are never activated at startup.
Focused proof is `AutomatedPostingGrantTests`, including PostgreSQL-backed activation, revocation,
restart, tenant isolation, stale mapping, and replay scenarios.

## Diagrams

The storage module participates in the repository-level `DIA-ASSURANCE-LOOP` in
`docs/source/data/diagram-index.yml`. The diagrams below show the local storage flows in less
technical terms.

### How saved market data becomes reusable evidence

```mermaid
flowchart LR
    newData[New market data or evidence arrives] --> intake[Storage intake decides how to save it]
    intake --> safeFiles[Save files safely before exposing them]
    safeFiles --> marketStore[Keep market data for later use]
    safeFiles --> exportFiles[Create export and package files]
    marketStore --> replay[Replay saved data for backtests and investigations]
    exportFiles --> package[Package evidence for operators and reports]
    marketStore --> catalog[Catalog what exists and where it came from]
    exportFiles --> catalog
    catalog --> cleanup[Retention and tiering keep storage manageable]
```

### How accounting and investment records stay tied together

```mermaid
flowchart TB
    workflow[Operator or application workflow] --> security[Identify the instrument in Security Master]
    workflow --> loan[Save direct-lending loan events]
    workflow --> accounts[Save fund account and banking records]
    workflow --> projections[Publish operational read models]

    security --> proof[Lineage proves the instrument is trusted]
    proof --> ledger[Ledger journal accepts the accounting entry]
    loan --> transaction[Save loan and ledger changes together]
    transaction --> ledger
    ledger --> books[Accounting books and tax-lot records]
    accounts --> books
    projections --> reports[Reconciliation, readiness, and governed reports]
    books --> reports
```

Asset Accounting Event Spine persistence is append-only. A Posted append is accepted only after
the store resolves one exact immutable journal with matching event, book, period, basis, timestamp,
balanced lines, currencies, and dimensions. Atomic acquisition/disposal persistence uses one
serializable transaction for the journal, scoped tax lots, immutable mutation snapshots, evidence,
and correction lineage. Every atomic lot carries Security Master plus book-position identity;
disposal compare-and-swap also rechecks unit cost and journal asset relief against the retained
selected-lot cost basis.
An explicitly linked, undrafted factor preparation may append a fresh Projected snapshot using
the exact predecessor version and fingerprint. The bounded transition preserves source event,
factors, retained evidence and owner identity, refuses any Drafted or financial authority, and
uses the same locked version check as candidate creation. Earlier snapshots remain byte-exact;
ordinary lifecycle transitions cannot replace the preparation link or relax source immutability.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-STORAGE -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-RETAIN-001` | Dependency-aware market-data retention and sealed research working sets |
| `W14-ATTEST-001` | Single-principal attestation for governed approvals in the single-operator envelope |
| `W9-GOV-008` | Route-level authorization, fail-closed tenancy, and hash-chained accounting audit |
| `W1-DATA-001` | Provider trust gate and data confidence baseline |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W4-RECON-001` | Portfolio ledger reconciliation readiness |
| `W4-RPT-001` | Governed report pack readiness |
| `W5-ACCT-001` | Accounting records and operational evidence |
| `W9-ASSET-010` | Asset Accounting Event Spine and atomic lot posting |
| `W10-JRNL-001` | Durable recurring journal schedules and draft runner |
| `W12-ICAGREE-001` | Intercompany accounting profiles and legacy attribution |
| `W12-ENTITY-001` | Effective entity lifecycle and audited book-control migration |
| `W12-ICPAIR-001` | Durable reviewed counterpart proposals and aged intercompany breaks |
| `W12-ICINCOME-001` | Policy-governed intercompany revenue and expense elimination |
<!-- source-roadmap-traceability:end -->

## Provider-integration actor flags (2026-11-25)

`Integrations/FileProviderIntegrationManifestStore.ActorFlags.cs` implements
`IProviderIntegrationActorFlagStore`. `ScanStoredActorValuesAsync` reads the store's JSON records
(skipping `actor-flags`, other tenants' partitions and lock files, and unreadable files) and reports
each actor field with its owning subject (sync run, then connection, then manifest) and the nearest
timestamp. `TryAppendActorFlagAsync` writes a flag under `actor-flags/` only if none exists for that
id, under an entity lock. Flags never modify the flagged record, so manifest versions stay
digest-verified.

## Security Master and entity master persistence (2026-11-25)

Security Master migrations 072–078 (PR #3736; renumbered after main took 069–071). Each of these has an in-memory store alongside its PostgreSQL
store.

- **072:** persisted conflict policy decisions.
- **073:** held amendments (`PostgresSecurityMasterHeldAmendmentStore`).
- **074:** an append-only guard on corporate actions. It allows the null-fingerprint backfill, and
  rewrites of `event_type` and `fingerprint` only while `meridian.corporate_action_normalization` is
  `on`.
- **075:** the change outbox. Rows are written in the same transaction as the event append and
  claimed with `SKIP LOCKED`.
- **076:** merge redirects. Survivors resolve with a bounded depth of 8.
- **077:** exception cases.
- **078:** factor observations, append-only. `ListEffectiveAsync(securityId, knownAt)` reads the latest
  observation per date recorded at or before `knownAt`, so a later restatement is not yet known.

Migration 079 indexes `security_aliases (security_id)` and changes no data. `LoadAllAsync`,
`LoadActiveAsync` and `FindIdentifierCandidatesAsync` read complete projections in batches of 500 ids
within one repeatable-read snapshot. So do the two `ISecurityProjectionBatchReader` reads:
`GetProjectionsAsync` for a rebuild's readback, and `LoadPossibleIdentifierClaimantsAsync` for the
conflict queue, which finds the securities that may share a claim in one query and reads only those.
A projection write inserts all of a security's identifiers in one statement.

`EntityMaster/EntityMasterStores.cs` holds the entity-master stores. Its migration set
(`EntityMaster/Migrations/001_entity_master.sql`, schema `entity_master`) is applied on first use and
is registered in `database/schema-control.json`
([ADR-033](../../docs/adr/033-entity-master-bounded-context.md)). Startup refuses a changed script
when its checksum is recorded. Before deploying, verify any pre-checksum installations against a
trusted backup. The runner records missing checksums without replay. A mismatch rolls back the
migration transaction under the existing advisory lock. Recover with the reviewed build matching
the receipt and use a new migration for the intended change. This policy adds no database DDL.

## TODO checklist

<!-- source-todos:begin module=SRC-STORAGE -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

### Intercompany journal drafts, counterpart picking and confirmation close policy

`PostgresManualJournalEntryDraftStore` (ledger migration 077) keeps manual journal drafts keyed by fund, tenant,
company and journal ID exactly as the file store does, retaining each complete draft so server-held intercompany
fields round-trip unchanged; batch saves are one transaction. The same migration holds the command receipts that
serialize journal commands across hosts; completed receipts cannot be rewritten or removed.
`PostgresIntercompanyConfirmationClosePolicyStore` (ledger migration 078) and `FileIntercompanyConfirmationClosePolicyStore`
retain append-only confirmation close-policy versions; the database refuses update, delete and truncate.

## Validation

```bash
dotnet build src/Meridian.Storage/Meridian.Storage.csproj /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ReportingOperationalStoreTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~LeaseManagerTests|FullyQualifiedName~IngestionJobServiceCoordinationTests|FullyQualifiedName~SubscriptionOrchestratorCoordinationTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
```

## Change rules

Route durable writes through WAL or atomic file helpers. Avoid direct unguarded file writes for evidence-bearing data.

Check a PostgreSQL schema, table or column name that is interpolated into SQL with
`PostgresIdentifier.IsValid` or `PostgresIdentifier.Require`. Do not add a loop or regular expression
for it; `PostgresIdentifierRatchetTests` fails on the known spellings in a new PostgreSQL source file.

## Related docs

- `docs/architecture/module-map.md`
- `docs/development/build-observability.md`
- `docs/reference/accounting-report-packs.md`
- `docs/reference/database-schema.md`
- `docs/operators/governed-reporting-operations.md`
- `docs/operators/statement-reconciliation-report-operations.md`
- `docs/source/generated/source-roadmap-traceability.md`

### Dated Security Master prices

Migration 034 retains raw price observations by security/source/effective timestamp and adds
versioned pricing-hierarchy history. Exact observation/version retries are accepted; changed
payloads at the same identity are refused. Queries apply both effective-date and recorded-date
cutoffs, preserving late-arrival history. Existing raw observations retain an Unspecified quote
unit; no missing historical prices or units are invented. Legacy hierarchy knowledge begins at
migration, and the prior current hierarchy is retained transactionally when an operator changes it.

Migration 034 requires schema/storage and release-operations review of its narrowly scoped
primary-key replacement waiver. Drain old pricing writers before applying it: their two-column
`ON CONFLICT` target is incompatible with the new three-column history key. The migration runner
holds the schema advisory lock and commits all DDL plus its checksum receipt in one transaction;
a failed replacement leaves the prior primary key and rows intact. Re-running startup skips an
already applied matching checksum. After multiple dates exist per source, use a forward fix;
never delete retained observations to make the old key fit. A reverse migration requires separate
human review and an explicit plan preserving all history.

Legacy raw prices already have non-null `recorded_at` from migration 022. The previous writer
updated that timestamp when accepting its latest observation, so migration 034 preserves the
retained observation's available arrival evidence unchanged. It cannot recover observations the
previous overwrite model discarded. Legacy hierarchies had no recorded timestamp; their first
known time is the migration timestamp, and earlier knowledge queries correctly return no version.

Migration 035 adds immutable Security Master price-selection receipts. Each receipt stores the
exact golden-copy result, all retained comparisons, hierarchy snapshot, cutoffs, indexed
security/account scope, and payload SHA-256. Replay checks both indexed scope and payload
integrity; unknown or differently scoped IDs return no result. Database triggers reject update,
delete, and truncate. Identical retain retries never update the row. This closes the precommit
visibility gap in timestamp-only queries: a transaction can begin before a knowledge cutoff and
commit after evaluation, so only receipt replay guarantees the original evaluated result.
Receipts preserve an evaluation; they do not independently certify accounting-close approval.

Security Master migration 056 adds immutable per-contract OTC lifecycle history. Contract state and
its retained before/after event snapshots commit in one transaction with expected-version checks,
idempotent event identity and authoritative instrument-target validation. Generic snapshot edits
cannot bypass an existing lifecycle history. The scoped migration-truncate waiver covers only a
BEFORE TRUNCATE rejection trigger; no data is removed. See [OTC lifecycle](../../docs/domain/otc-contract-lifecycle.md).

`FileBondIncomePreparationEvidenceStore.ReadVerifiedAsync` reopens original prepared coupon/income inputs only after exact tenant/company/account/book/event/period and retained intake/hash verification. The read adds no accounting policy or posting authority; the position explanation separately binds the actual posted coupon and acquisition receipts. See [bond position valuation](../../docs/operators/bond-position-valuation.md).

## Parquet recovery

A readable file with a different storage contract stays in place. Standalone streams
rotate the hourly part. Daily compaction and direct historical bars can use one
deterministic `.schema-<digest>.parquet` sibling. Each destination follows its own
research seal revisions. Metadata inspection alone does not certify every page.
The JSONL conversion cache has separate provenance and is not a native checkpoint.

Inspect `ParquetStorageSink.RecoveryStatus` for redirects, quarantines and unresolved
closed parts. A durable part can be absent from queries. When both day paths conflict,
or the part format is unsupported, preserve all files and WAL evidence. Investigate
the writer contract and exact receipts before retrying with a compatible reader.
Do not rename the sibling over the primary. Rolling back to an older reader can hide
receipts and duplicate delivery. Stop ingestion and reconcile evidence first.
