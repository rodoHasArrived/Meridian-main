# Data layer review — 2026-12-24

**Status:** dated review; Phase 1 (read-only). Fixes for several findings are merged or open: see
[Progress](#progress). This document does not itself approve any of them.
**Owner:** core-team
**Reviewed:** 2026-12-24; second pass the same day at `main` `7213e473e` (see [Second pass](#second-pass)), and
a third at `a9599a0f5` (see [Third pass](#third-pass))

This record reviews database setup, types, data structures, file storage and data access at `main`
`ba8e244aa`. It changes no delivery status; the [roadmap registry](../roadmap/README.md) stays
authoritative.

**Labels.** *Confirmed*: reproduced, or the defect is explicit in the code path cited. *Likely*: the
mechanism is present but one step was not demonstrated. *Needs measurement*: the behavior is real but
its cost is not known. "Reproduced" is stated only where it was run. Timings come from the disposable
container used for this review or from retained repository benchmarks, and are not production predictions.

## Summary

The accounting core is strong. The largest risks are in live market-data capture, which can lose or alter
events without an error, and in a few places where one row or one component can stop all writes.

**Fix first**

1. **Order-book snapshots are discarded after a restart or reset** (DL-01). In a reproduction, 10 of 15
   new snapshots were dropped as duplicates.
2. **Genuine Interactive Brokers trades are discarded, and fractional ones change size** (DL-02, DL-04).
   Of five prints sent, three were stored; 0.5 became 0 and 2.5 became 2.
3. **One failing secondary sink stops all ingestion** (DL-05). In 20 seconds the healthy sink received 1
   event and 1,720 were dropped.
4. **A loan rebuild can overwrite a newer balance** (DL-06), and a slow dispatcher can turn a posted
   lending journal back into a draft (DL-07).
5. **Payments are rounded silently when stored** (DL-08). A payment of 0.00004 is stored as zero.
6. **Every ledger post verifies the whole ledger under one global lock** (DL-10), and posts that overlap
   fail instead of retrying (DL-11).

**Open pull requests already cover part of this.** #4732 stops the loss of venue and conditions (DL-03).
#4730 and #4732 both group file flushes (DL-20) and conflict with each other; #4732 itself recommends
keeping #4730's version. DL-01 and DL-02 should land before either, because grouped flushes lean harder on
the same event identities during recovery.

### Already good, keep

- **Ledger integrity:** immutability triggers, journal seals, hash chains, idempotent replay that
  compares content and fails closed, and one transaction per append.
- **Retained-value comparison** at the stored scale, so retries do not fail on rounding.
- **`CurrencyMinorUnits`** as the single precision table, and `DirectLendingAmountPrecision`, which
  refuses amounts instead of rounding them.
- **Column hygiene:** no floating-point columns and no timestamps without a time zone in any schema.
- **Exact side-car values** (`ExactSize`, `ExactQuantity`, `price_exact`), a safe pattern for widening.
- **File durability:** WAL ordering and owner lock, torn-tail repair, atomic writes, hash-verified tier
  migration, and backfill confirmation receipts.
- **Security Master migrations:** ordinals tracked, drift refused, retired numbers recorded.
- **Outbox claims** with `for update skip locked`, version-guarded security projections, and the
  corporate-action retry wrapper.
- **Schema control:** the generated catalog and policy tooling, and one database variable for all domains.
- **Encrypted backups** that cover the database and data root together.

## Progress

As of `main` `eb3176e2b`, 2026-12-27.

| Finding | State |
| --- | --- |
| DL-01, DL-02, DL-04, DL-34 | **Merged** in #4762, which carried #4765 and #4784 |
| DL-03, DL-20 | **Merged** in #4730 and #4732 |
| DL-05, DL-15 | **Merged** in #4755 and #4785 |
| DL-06, DL-07 | **Merged** in #4769 |
| DL-08, DL-42 | **Merged** in #4825 and #4841 |
| DL-10 | **Merged** in #4813 and #4820 |
| DL-11 | **Merged** in #4759 |
| DL-12 | **Merged** in #4798 |
| DL-13, DL-26 | **Merged** in #4797 and #4814 |
| DL-17 | **Merged** in #4823 |
| DL-18 | **Merged** per calculation: #4813, #4831, #4833, #4834, #4835, #4837, #4839, #4844 |
| DL-21, DL-22, DL-24 | **Merged** in #4817, #4821 with #4840, and #4827 |
| DL-32 | **Merged** in #4794 |
| DL-40 | **Merged** in #4819 and #4824 |
| DL-43 | **Merged** in #4788 |
| DL-45 | **Merged** in #4809, #4866, #4868 and #4872 |
| DL-09 | **Merged** in #4889 |
| DL-27 | **Merged** in #4877. Scripts that must run outside a transaction are not covered |
| DL-28 | **Merged** in #4881 |
| DL-29 | **Merged** in #4878 |
| DL-30 | **Merged** in #4888 |
| DL-31 | **Merged** in #4884, #4882 and #4886. Lending journals are not covered: they change while they are drafts |
| DL-33 | **Partly merged** in #4885, which covers lending codes. Free-text statuses and other currencies remain |
| DL-36, DL-37, DL-44 | **Partly merged** in #4788, #4852, #4893 (inserts in batches) and #4894 (repeated reads). Unlimited journal reads and cash-transfer tracing remain |
| DL-38 | **Merged** in #4887 |
| DL-46, DL-47 | **Merged** in #4873 and #4880 |
| DL-23 | **In review** on `claude/exact-adjusted-volume`: `ExactVolume` beside the whole-share field. The Parquet `Volume` column was already decimal, so its layout did not change. Interactive Brokers daily bars still drop fractions |
| DL-14, DL-16, DL-19, DL-25, DL-35, DL-39, DL-41 | Not started here |

## Findings

Effort: S under a day, M a few days, L longer. Migration risk covers stored data and rollback.

### Data loss

| ID | Severity | Location | Evidence | Impact | Fix | Effort | Migration risk |
| --- | --- | --- | --- | --- | --- | --- | --- |
| DL-01 | Critical, **Confirmed** (reproduced) | `src/Meridian.Application/Pipeline/PersistentDedupLedger.cs:699`; `src/Meridian.Domain/Collectors/MarketDepthCollector.cs:224,396` | The key is `seq:{n}`, although its comment says "sequence + timestamp". For unsequenced feeds the collector counts from 1 again after a restart or `Reset()`, and the ledger remembers keys for 24 hours. Second run: 15 published, 5 stored. Reset within a session: 20 published, 10 stored | L2 history is lost with only a dedup counter moving | Versioned key with timestamp, sequence and book-content hash | S | Low. Old keys expire. A pre-upgrade WAL may replay duplicates |
| DL-02 | Critical for IB users, **Confirmed** (reproduced) | `src/Meridian.Infrastructure/Adapters/InteractiveBrokers/IBCallbackRouter.cs:153-168`; key in `PersistentDedupLedger.cs` `WriteTradeIdentity` | IB time is in whole seconds and sequence is always 0. Three prints of 100 at one price in one second, on two exchanges, stored one trade | Volume and VWAP are understated | Stamp a session and arrival number on unsequenced trades, keep it in the WAL, include it in the key | M | Low to medium. New key version; a reconnect replay may duplicate |
| DL-03 | High, **Confirmed** (reproduced). **Fix open in #4732** | `src/Meridian.Application/Pipeline/DualPathEventPipeline.cs:706-760,897-935` | Trades and quotes without `Origin` pass through a struct that has no venue, conditions, stream, exchange time or receive time. An NYSE-shaped trade was stored with venue and conditions null | Odd-lot and late prints cannot be told apart later. The loss is before the WAL, so it is permanent | Take the ring-buffer change from #4732 | S | Low. Adds fields to JSONL |
| DL-04 | High, **Confirmed** (reproduced) | `IBCallbackRouter.cs:162,493`; `EnhancedIBConnectionManager.IBApi.cs:1220,1368` | A `decimal` size is cast to `double`, then rounded to `long`. `ExactSize` is not set. 0.5 stored as 0, 2.5 as 2 | Wrong sizes in storage, VWAP and order flow | Pass `decimal` through; set `ExactSize` when fractional | S | Low. Fractional trades already have a versioned Parquet form |
| DL-05 | High when two sinks are enabled, **Confirmed** (reproduced) | `src/Meridian.Storage/Sinks/CompositeSink.cs:450` (only call to `RecordFailure`) and 616-685; `EventPipeline.cs` retry of the retained batch | Failures at append open the circuit breaker; failures at flush do not. Buffered sinks fail at flush. In 20 s: 501 accepted, 1,720 dropped, 1 event in the healthy sink, 82 flush attempts, 0 consumed | A fault in Parquet alone stops JSONL capture. Drops are counted and audited, but payloads are gone | Count flush failures. When the breaker opens, move unflushed events to the existing backlog | M | Low. Parquet may lag, as it already can |
| DL-14 | Medium, **Likely** | `src/Meridian.Storage/Sinks/JsonlStorageSink.cs:1087-1100` | After a failed fsync the same handle is reused. On Linux the next fsync can succeed without the lost pages. The WAL abandons its handle in this case; the sink does not | The WAL could be truncated past data that never reached disk | Abandon the handle, truncate to the last synced length, append again | M | None |
| DL-15 | Medium, **Confirmed** | `src/Meridian.Storage/Sinks/ParquetStorageSink.cs:682-686`; `ParquetStorageSink.Compaction.cs:255-258` | Any exception, including a temporary read error, renames a healthy file as corrupt | Rows vanish from queries. The bytes survive, but nothing restores them | Quarantine only format errors; rethrow I/O errors. Do DL-05 first | S | None |
| DL-16 | Medium, **Confirmed** | `AlpacaMarketDataClient.cs:833,913`; `PolygonMarketDataClient.cs:707,781`; `TwelveDataHistoricalDataProvider.cs:274` | Integer parsing rejects fractional sizes. Alpaca records the rejection, Polygon only logs it, and Twelve Data loses the whole response | Crypto and fractional trades are missed. No current consumer of the Alpaca crypto route was found | Parse `decimal`; set `ExactSize`; record Polygon rejections | M | Low |

### Wrong numbers

| ID | Severity | Location | Evidence | Impact | Fix | Effort | Migration risk |
| --- | --- | --- | --- | --- | --- | --- | --- |
| DL-06 | High, **Confirmed** (missing guard; race not run) | `src/Meridian.Application/DirectLending/PostgresDirectLendingQueryService.cs:59-70`; `src/Meridian.Storage/DirectLending/PostgresDirectLendingStateStore.cs:294-315` and its state upsert | A rebuild reads history on one connection, then writes state in another transaction. The upsert has no version check | A payment committed in between disappears from the served balance, and the next command fails until another rebuild. Events are not lost | Update only when the stored version is not newer; same for the contract and servicing projections | S | None |
| DL-07 | High, **Likely** (path confirmed, narrow window) | `src/Meridian.Storage/DirectLending/PostgresDirectLendingStateStore.Operations.cs:348-458,1195-1215` | Messages are leased for 5 minutes and processed one by one. A second dispatcher can upsert the same journal with `status = excluded.status`, with no "still a draft" check | A posted lending journal can return to draft with its lines rewritten | Update only while the status is Draft; renew or shorten the lease | S | None |
| DL-08 | High, **Confirmed** (reproduced in SQL) | `src/Meridian.FinancialOperations/Banking/PaymentCommandRules.cs:15`; `banking.pending_payments` and `bank_transactions` amounts are `numeric(19,4)` | Only `Amount > 0` is checked. 0.00004 stored as 0.0000 and 100.12345 as 100.1235; the API returns the original | The approved amount differs from the stored amount, and a store retry with the same payment ID looks like a conflict. An API retry creates a second payment instead (DL-42) | Refuse amounts finer than the currency allows; add `CHECK (amount > 0) NOT VALID`, then validate | S | Low. Check existing rows before validating. Coordinate with #4731, which edits the same files |
| DL-09 | Medium, **Confirmed** (in code; not run) | `src/Meridian.Storage/Sinks/ParquetStorageSink.cs:387,438`; `src/Meridian.Storage/Services/ParquetConversionService.cs:325-361` | Missing spread or best price is written as 0. The JSONL converter turns numbers into `double` and missing values into 0 or false. | Averages and minimums are wrong for one-sided books. Converted prices are inexact | Nullable decimal columns in new versioned files | M | Medium. A schema change must use a new file name, or today's file is quarantined |
| DL-17 | Medium, **Confirmed** | Security Master projections such as deposit `interest_rate`, CD and loan coupons at `numeric(12,6)`; structured-credit `current_factor` at `(18,10)` | 0.0531875 becomes 0.053188 and is served by reference reads. Migrations 058 and 071 fixed the same defect for other columns | Reference reads disagree with the canonical terms | Widen to unconstrained `numeric`, then rebuild projections from the canonical JSON | S | Low. No table rewrite, but a brief exclusive lock |
| DL-18 | Medium, **Confirmed**; already a [known gap](financial-numerical-contracts.md#known-gaps) | `src/Meridian.Contracts/Ledger/LedgerCurrencyRounding.cs:15`; `src/Meridian.Ledger/DailyPortfolioPricingProjector.cs:44-51`; `ServicingAggregate.fs:121,535-576` | Rounds to 2 decimals for every currency. The structured-note branch beside it uses the currency | KWD loses its third decimal; JPY gets fractions of a yen | Pass the currency, one projector per PR | M | **Changes accounting results.** Old disposals must replay under the old rule |
| DL-19 | Medium, **Confirmed** | `src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs:1008-1010` | Legacy single-account exposure multiplies the whole-share quantity by cost, not mark, and ignores the contract multiplier | 0.5 at 60,000 shows as 0 exposure | Use exact quantity, mark and multiplier | S | None. An `exactQuantity` API field needs approval |
| DL-21 | Medium, **Confirmed** (arithmetic run) | `src/Meridian.Ui/dashboard/src/screens/accounting-screen.journal-entries.view-model.ts:1696-1709,1750` | Lines are summed as floating point and compared with exact zero. 0.10 + 0.20 against 0.30 leaves 5.6e-17 | A balanced manual journal cannot be submitted. Nothing wrong is posted | Use the existing `sumAmounts` helper | S | None |
| DL-22 | Medium, **Confirmed** | `src/Meridian.Application/Commands/EtlCommands.cs:179-180` | An unreadable `--etl-from` becomes "no limit" | A typing error exports everything | Require `yyyy-MM-dd`; fail otherwise | S | None |
| DL-23 | Medium, **Confirmed** | `src/Meridian.Infrastructure/Adapters/Tiingo/TiingoHistoricalDataProvider.cs:233,240` | Adjusted volume is cast from `decimal` to `long` | Fractional adjusted volume is cut off without a marker | Nullable exact volume beside the `long` | M | Medium. Affects content hashes and the Parquet layout |
| DL-24 | Medium, **Likely** | `src/Meridian.PortfolioRecords/FundAccounts/FundAccountStatementValidation.cs:71` | The six-decimal check on bank lines runs only for feed deliveries | Other imports with more decimals would be rounded by the column | Run the check on every path | S | None |
| DL-46 | Medium, **Confirmed** (reproduced) | `src/Meridian.Storage/Services/ParquetConversionService.cs:59-61,83,170-177` | `x.jsonl` and `x.jsonl.gz` map to one Parquet file. With 1,000 rows in the archive and 2 in the plain file, the output held 2 rows and the archive was counted as already converted, with no error. Zstandard, LZ4 and Brotli files, and every file when the storage path contains `_archive`, `_wal` or `_parquet`, are skipped without being counted | Queries on converted data miss rows. The JSONL is intact, and conversion runs only on request | Group both forms as one archive and read it through `JsonlArchiveFiles`, which refuses unequal copies. Test exclusions relative to the root; report skipped formats | S | None. Affected files must be converted again |
| DL-25 | Medium, **Likely** | `NYSEDataSource.cs:628,647,667`; `NyseHistoricalDataProvider.cs:137` | Timestamps are parsed without an assumed zone. No real payload was checked | Hosts in different zones would store different instants | State the zone and invariant culture | S | Existing files may hold shifted times |

### Integrity and availability

| ID | Severity | Location | Evidence | Impact | Fix | Effort | Migration risk |
| --- | --- | --- | --- | --- | --- | --- | --- |
| DL-10 | High, **Confirmed**; limit **Needs measurement** | `src/Meridian.Storage/Ledger/PostgresLedgerJournalStore.Audit.cs:34-130` | Each post locks one row shared by all books and tenants, then re-hashes and compares every retained journal. The [repository benchmark](../../benchmarks/results/ledger-posting-audit-2026-12-24/README.md) measured 151 ms at 1,000 journals and 1,212 ms at 10,000 | Posting slows as the ledger ages, and all books queue | Check the head and new events per post, and everything on a schedule and at close | M | High. **Control change, approved (decision A).** An old edit would be found later, not by the next post |
| DL-11 | High, **Confirmed** (conflict reproduced in SQL) | `PostgresLedgerJournalStore.cs:101`; `GovernedLedgerPostingTarget.cs:58-75` | Two serializable transactions on that shared row: the second fails with "could not serialize access". The posting target handles only duplicate keys | Valid posts to unrelated books fail | Bounded retry of the whole transaction for 40001 and 40P01, only where the store owns it | S | None |
| DL-12 | High for affected upgrades, **Confirmed** (reproduced) | `src/Meridian.Storage/DirectLending/Migrations/005_direct_lending_workflows.sql:4-10` | Existing events are numbered 1 to 3 by one sequence, then the default switches to a new sequence that starts at 1. The next insert fails on the unique index | A lending database that held events before migration 005 cannot record new ones. Fresh databases are fine | New migration that moves the sequence past the highest value | S | Low |
| DL-13 | High, **Confirmed** by replay | `src/Meridian.Storage/Ledger/LedgerMigrationRunner.cs:26` | The ledger replays changed migrations. Of 84 scripts replayed one at a time on the current schema, 68 change nothing, 13 undo later work (older checks, triggers and indexes) and 3 fail | A one-character edit to an old file could restore an outdated posting guard | Refuse drift for the ledger set; keep migration 038 repeatable, which needs a small runner change | S | Low |
| DL-26 | Medium, **Likely** | `src/Meridian.Storage/Migrations/PostgresMigrationRunner.cs:67`; `.gitattributes:2` | Checksums include line endings, and SQL files have no fixed line ending. Windows builds may use CRLF | A Windows build could refuse, or replay, every migration that a Linux build applied | Pin `*.sql` to LF; accept either ending when comparing | S | Low. Old checksums must stay valid |
| DL-27 | Medium, **Confirmed**; threshold **Needs measurement** | `PostgresMigrationRunner.cs:34` and script execution | All scripts run in one transaction with the default 30-second command timeout and no lock timeout. Only Security Master guards large tables | A slow backfill fails at every startup | Explicit script and lock timeouts; allow scripts outside the transaction | M | Low |
| DL-28 | Medium, **Confirmed** | `src/Meridian.Storage/DirectLending/PostgresDirectLendingStateStore.Operations.cs:1195-1275` | Failed outbox messages retry every 30 seconds with no limit, oldest first | Enough permanent failures delay all newer messages | Growing delay, then a visible failed state | S | Low |
| DL-29 | Medium, **Confirmed** | `src/Meridian.FinancialOperations/OperationsContinuity/PostgresOperationsContinuityStore.cs:200,319,418` | The audit chain is ordered by application clock time | A clock step backwards makes an untouched chain look broken and blocks close | Add a sequence column | M | Low. Do not re-hash existing rows |
| DL-30 | Medium, **Confirmed**; exhaustion **Likely** | About 100 `new NpgsqlConnection(...)` sites; `src/Meridian.Application/FundStructure/LifecycleLedgerPostingAuthority.cs` | No shared data source, pool size, statement timeout or lock timeout. A post holds one connection while opening another. The default pool (100) equals PostgreSQL's default limit | Enough parallel posts could each wait for a second connection | One factory with named pools, sizes and timeouts; take leases before the ledger transaction | M | Low. Long reports need exemptions |
| DL-31 | Medium, **Confirmed** | `security_master.loan_event`, lending `journal_entry` and `journal_line`, `ledger.ledger_event_audit_events`, `ledger.period_close_events`, `banking.bank_transactions` and others | These event and audit tables have no database guard against update or delete. Most are hash-chained, so edits are detectable but not prevented | History can be changed by any writer with table rights | Add the existing immutability trigger, one domain per PR | M | Low. Check each writer first. Lending journals change while in draft |
| DL-32 | Medium, **Confirmed** | [Failover guide](../operators/failover-and-recovery.md); `build/scripts/recovery/invoke-production-recovery.ps1:684` | No point-in-time recovery. The restore's only database check is `SELECT 1`. No operator drill on a retained backup is recorded | Changes since the last backup are lost, and a damaged restore could pass | Verify row counts and the ledger audit after restore; record a drill; decide on WAL archiving | M | None |
| DL-33 | Medium, **Confirmed** | Currency: 76 of 90 text columns have no check or key. Status or state: 50 of 67 | A mistyped currency or status can be stored | Reports silently leave rows out | `CHECK ... NOT VALID`, then validate. Start with `ledger_books.base_currency`, bank and custodian currency, lending status, private-capital currency | M | Low. Scan existing values first; crypto columns are exempt |
| DL-34 | Low, **Confirmed** | `MarketDepthCollector.cs:140-162` | The resync event has the same key as the integrity event before it, so it is dropped. *(Code trace)* | The archive never shows the resync request | Include the event kind; do with DL-01 | S | None |
| DL-42 | Medium, **Confirmed** (in code and schema) | `src/Meridian.FinancialOperations/Banking/PaymentCommandRules.cs:22`; `src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs:75`; `banking.pending_payments` | Every initiation gets a new `Guid`. The request has no idempotency key, and only the primary key is unique. Two rows with the same entity, amount, date and `external_ref` insert cleanly | A client retry after a timeout leaves two payments awaiting approval. An approver can still catch it, and nothing is sent without approval. #4731 does not add a key | Optional request key, unique per entity, that returns the retained payment. Do not make `external_ref` unique: it can repeat legitimately | S | Low. New nullable column and partial unique index. **Adds a field to a public contract, so needs approval** |
| DL-35 | Low, **Confirmed** | `Contracts/Domain/Enums/OrderSide.cs:6`; `Execution.Sdk/Models.cs:17` | The value 1 means Buy in one type and Sell in the other. No numeric crossing was found | A future cast would reverse the trade side | Mapping tests and a ban on numeric casts. Never renumber | S | None |
| DL-45 | Medium, **Confirmed** (reproduced) | `src/Meridian.Storage/Backfill/JsonlBackfillBarWriter.cs:40`; `src/Meridian.Storage/Replay/JsonlArchiveFiles.cs:128` | The backfill writer appends to `x.jsonl` without checking for `x.jsonl.gz`. After compression, downloading one AAPL session again left two unequal copies. Replay of the whole data root then failed, including a replay limited to MSFT. Without compression, the session is stored and replayed twice. Reached by a schedule with `skipExistingData: false`; the default is `true` | Every backtest on that root stops until someone reconciles the files. Without compression, one session counts twice. #4730 edits this writer but does not add the check | Follow the live sink's rule and extend the published archive. Skip identical bars, and keep changed ones as versions (decision F) | S | None. No stored bytes are lost, but existing pairs need a repair step |
| DL-47 | Medium, **Confirmed** (crash state simulated) | `src/Meridian.Storage/Services/FileMaintenanceService.cs:408,837-869`; `ScheduledArchiveMaintenanceService.cs:821-850` | Defragmentation publishes the merged file, then deletes the sources, with no record linking them. With one source left behind, 2 events replayed as 3. The scheduled task also returns `Success = true` and drops the service's errors, so a failed delete is hidden. The separate one-off scheduler does report them | Duplicate events after a crash or failed delete, with nothing to clean them up | Record the merge plan first and finish or undo it on the next run; report errors as failures | M | None |

### Performance

| ID | Severity | Location | Evidence | Fix | Effort | Migration risk |
| --- | --- | --- | --- | --- | --- | --- |
| DL-20 | High, **Confirmed**; **fix open in #4730 and #4732** | `src/Meridian.Application/Pipeline/EventPipeline.cs:1324-1331` | Every batch forces a sink flush, so the sinks' own batch sizes are rarely reached. #4730 still flushes per batch when Parquet is on | Choose #4730's version, after DL-01 and DL-02 | L | Medium: recovery behavior |
| DL-36 | Medium, **Confirmed**; **fill cash check and account reconciliation fixed** ([measured](../../benchmarks/results/bounded-reads-2026-12-25/README.md)), the rest **Needs measurement** | `PostgresLedgerJournalStore.cs:291,432,446`; `src/Meridian.Execution/Events/AutomatedTradeFillAccountingService.cs:259` | Journal reads have no limit. An automated fill loaded the account's whole cash history to compute one balance, and reconciliation loaded every bank line an account ever had; both now read only what they use. Cash-transfer tracing still loads every bank line | `EXISTS` and SQL sums first, then keyset paging. Never cut an accounting read short silently. Bank lines need a query that keeps superseding statements: a plain date window would drop corrections (`WorkstationEndpoints.CashTransfers.cs:202`) | M | None |
| DL-37 | Medium, **Confirmed**; **statement lines fixed**, the rest **Needs measurement** | `PostgresFundAccountStore.StatementLines.cs` (fixed); `PostgresLedgerJournalStore.cs:1197-1320`; lending `Operations.cs:213,927,980` | One insert per row; `COPY` is never used | Statement lines now take one command per 1,000 ([measured](../../benchmarks/results/bank-statement-storage-2026-12-24/README.md)); `COPY` cannot apply their conflict rules. `NpgsqlBatch` for journal legs, which are too few for `COPY` | M | None |
| DL-38 | Medium, **Confirmed**, measured here | `V_ledger_030__journal_immutability.sql:156` | The balance trigger re-adds the whole journal for every leg: 100 legs took 5 ms, 1,000 took 210 ms, 4,000 took 3,222 ms. The seal trigger checks the same total once | Make it run once per journal. Do not simply drop it | S | Medium: a posting guard |
| DL-39 | Medium, **Confirmed** | `PostgresLedgerJournalStore.Serialization.cs:203-216`; also `Consolidation.cs:60,82` and `OpeningCutover.cs:64,90` | The effective date is filtered through a JSON expression that cannot be indexed | See [JSON columns](#json-columns) | M | Medium: journals are immutable |
| DL-43 | Medium, **Fixed** by `022_bank_statement_line_batch_index.sql` ([measured](../../benchmarks/results/bank-statement-storage-2026-12-24/README.md)) | `PostgresFundAccountStore.cs` (membership check in `InsertBankStatementBatchAsync`); `PostgresFundAccountStore.BankReconciliation.cs:70` | These read `bank_statement_line` by `batch_id` alone. The only index on it is partial (`line_sequence IS NOT NULL`), which PostgreSQL cannot use here. With 200,000 synthetic rows the plan was a sequential scan of 2,858 buffers; with a plain index, 4 | Plain index on `batch_id` | S | Low. Building it blocks writes to the table |
| DL-44 | Medium, **Confirmed** pattern; **drift report fixed** ([measured](../../benchmarks/results/bounded-reads-2026-12-25/README.md)), other costs **Needs measurement** | `SecurityMasterClassificationDriftReportService.cs:57`; `SecurityMasterRebuildOrchestrator.cs:151,263`; `PostgresFundAccountService.cs:518`; `LedgerAmountProvenanceService.cs:64` | One query per active security (now one per 256), per replayed event, per account, and a full break-queue read per evidence pointer | Batch reads by ID list | M | None |
| DL-40 | Low, **Confirmed** | About 12 exact-duplicate and 6 prefix-duplicate indexes, mostly in lending, reporting and Security Master | Slower writes for no benefit | Drop exact duplicates in one migration per set | S | Low. Recreate to roll back |
| DL-41 | **Needs measurement** | `L3OrderBookCollector.cs:285-345`; `PersistentDedupLedger.cs:126,1035`; `PostgresReportingScheduleStore.cs` | The L3 book is rebuilt for each snapshot. The dedup "maximum" is not a limit: every key from 24 hours stays in memory. The reporting schedule store blocks threads on database calls | Measure first | M | None |

## Leads checked

| Lead | Result |
| --- | --- |
| 335 policy warnings | Counts confirmed. **They do not matter equally.** Comments (224): low value. Foreign keys (84): about 10 matter. Row-level security (21): design decision. Reapply (6): only the ledger matters |
| Lending 005 and 006 files | Order is deterministic by file name. The 006 files are independent. The two 005 files create the same tables with **different column names**, and only the sort order picks the right one. Leave them, but never rename them. The upgrade bug is DL-12 |
| Ledger reserved numbers 044 to 049 | They sit below the highest applied number, and the ledger does not check that. Used later, they would run in a different order on old and new databases. Reserve numbers above the current highest instead |
| About 17 numeric types | Confirmed: 17 distinct precisions across 228 numeric columns, 45 of which are unconstrained |
| Nearly 200 JSON columns | Confirmed: 188 `jsonb` and 7 `json` |
| No partitioned tables | Confirmed, and none is needed yet |
| Sizes are `long` in some contracts and `decimal` in others | Confirmed. Losses are DL-04, DL-16, DL-19 and DL-23. Risk, margin and reconciliation use the exact values |
| Missing `CancellationToken` | Rejected for async stores. The gap is the synchronous reporting store (DL-41) |
| `DateTime` for business dates | Confirmed at the edges (UI services, storage options, ingestion contracts), none in the ledger or execution. Low priority; changing JSON dates breaks readers |
| N+1 queries | Confirmed in a few places (DL-44). A text scan listed 101 store reads inside loops; most run over small, bounded lists. Only the largest were read |
| Missing uniqueness rules | Mostly present: journals are unique by ID, command, source event and idempotency key; lots, periods and bank statement revisions are also covered. The gap is payment initiation (DL-42). Balance snapshots repeat per account and day by design, and readers take the latest |
| Accounting periods in one book may overlap | Rejected as a defect. It is deliberate, and `PostgresLedgerJournalStore.ClosedDateCoverage.cs` refuses posts into dates that a hard close covers |
| Unbounded channels | Three exist: Alpaca order updates, order-state notices and connection webhooks. The order-state one is bounded by open orders. None is on the market-data path |
| Ledger append is not atomic; backfill loses bars; retention deletes active files; SQL injection | Rejected after reading the paths |

### Foreign keys without an index

My catalog query found 83 and the policy reports 84. Of these, 15 have a partial index on the column. Ten of
those cover every non-null value, so they are adequate and the policy should recognise them. Five filter on
**another** column, so they do not cover the key: `bank_statement_line(batch_id)`,
`otc_margin_calls(snapshot_id)`, `open_lot_backfill_exceptions(ledger_book_id)`, and `case_id` on
`corporate_action_case_accounting_approvals` and `cash_dividend_attestations`.

The second pass checked every ranked key against the `DELETE` statements and filters in the code. Four keys
moved down, because the parent rows named as the reason are never deleted.

| Tier | Columns | Why |
| --- | --- | --- |
| **Index now** | `fund_accounts.bank_statement_line(batch_id)` | Read by batch on import and verification, and grows with every statement (DL-43, done) |
| | `security_master.option_series_projection(contract_symbol)` | Projection updates delete the parent contract, and the delete cascades |
| **Measure first** | `reconciliation_exception(reconciliation_result_id)` | Each new run issues a delete filtered on this key, but it matches no rows: a repeated run returns early |
| | Five lending `source_event_id` columns; `book_position_projections` role key; servicer line `loan_id`; bond coupon tax-lot and receipt keys | They grow, but no slow delete or join was shown |
| **Skip** (moved down) | `custodian_position_line(batch_id)` | Batches are never deleted, and lines are read by account and date, which is indexed |
| | `reconciliation_result(projected_flow_id)`, `(cash_transaction_id)`; `reconciliation_run(projection_run_id)` | Committed runs are never deleted. The flow delete runs only for a new run, so it matches nothing |
| | `option_contract_projection(underlying_security_id)` | The parent is `securities`, which is never deleted, and no query filters on it |
| **Skip** | The rest | Parents such as books, periods and journals are never deleted, and no join uses the column |

The third pass counts two more keys, 86 in all. Both reference `legal_entity` from the new entity-master link
tables. No `DELETE` on that parent was found in the code, so they belong in **Skip**.

### Row-level security

No schema uses row-level security. Tenants are separated by `tenant_id` conditions in the application. Adding
it gives a second line of defence, but only with a non-owner database role and a tenant value set on every
transaction. Two of the 21 warnings are migration tables and should be excluded. This is an owner decision
and a project of its own.

### Growth and partitioning

Measured after loading 25,000 synthetic two-leg journals: about **2.0 KB per journal**, more than half of it
indexes, without seals and audit events. The repository benchmark's audit snapshot adds 6.5 KB for a
four-leg journal with 12 tags.

| Assumed volume | Journal rows per year | Journals | Audit snapshots |
| --- | ---: | ---: | ---: |
| 100 journals a business day | 25,000 | 0.05 GB | 0.16 GB |
| 1,000 | 250,000 | 0.5 GB | 1.6 GB |
| 10,000 | 2,500,000 | 5 GB | 16 GB |

These are arithmetic from the stated assumptions, not forecasts. DL-10 limits posting long before table size
does. Partitioning journals by date would also break their primary and foreign keys. **Recommendation:** none
now. Review append-only audit, sync-history and event tables if one passes roughly 50 million rows or needs
bulk expiry. That threshold is a judgement, not a measurement.

### JSON columns

| Move to real columns | Reason |
| --- | --- |
| `ledger.journal_entries.metadata` effective date | Filters periods, consolidation and cutover. Add a nullable column for new rows, and read old rows through the current expression, because journals cannot be rewritten |
| Private-capital event type and investor | Filtered in `PostgresLedgerJournalStore.PrivateCapital.cs:97-102` |
| Operations workflow purpose and ledger book | Filtered in `PostgresOperationsContinuityStore.cs:120,137` |
| Reporting template, run and company | Filtered in run-batch and release queries |
| Corporate-action ex, record and pay dates | Filtered by the calendar |
| `fund_structure` arrays of IDs | These are relations and cannot have foreign keys |

Correct as documents: event and audit payloads, evidence snapshots, receipts, canonical security terms
(ADR-024), and raw provider payloads. Values that ADR-024 and ADR-027 keep in JSON are not proposed for
change.

### Source of truth

| Data | Authority | Gap |
| --- | --- | --- |
| Live market events | JSONL | Not written down as a rule. The `meridian_files` DuckDB view lists JSONL and Parquet together, so a broad query can count twice |
| Parquet and `_parquet/` | Derived from JSONL | Not labelled as derived |
| Backfilled bars | JSONL and batch receipts | None |
| Journals, tax lots, periods | PostgreSQL | None |
| Trade-fill ledger | File **or** PostgreSQL | Safe: a binding stops a scope from switching |
| Loans | `loan_event` | `loan_state` is a projection and can go backwards (DL-06) |
| Security terms | Event store, with flat payload rules in ADR-024 and ADR-027 | Rounded projection columns (DL-17) |

### File layout

JSONL is append-only and hash-checked. Parquet writes Snappy files with one row group per hour in arrival
order, uses the legacy `INT96` timestamp, and stores decimals as `DECIMAL(38,18)`. Digits beyond 18 decimals
are cut silently, and DuckDB reads timestamps to microseconds. Sorting by time at compaction and explicit
microsecond timestamps are worthwhile when a new file version is needed anyway (DL-09). Row-group size and
compression need a benchmark before any change. WAL archives are kept forever by default. Parquet retention is
under owner review in #4726.

### Store size

`PostgresLedgerJournalStore` has 15,636 lines in 64 files and more than 20 interfaces. Splitting it alone
adds risk without fixing anything. Extract the audit chain while doing DL-10 and the read queries while doing
DL-36. All parts must share one connection and transaction.

### Duplicate indexes

These ten pairs have the same table, columns, order and filter (DL-40). Keep the constraint or unique index of
each pair and drop the other.

| Schema | Drop | Covered by |
| --- | --- | --- |
| `ledger` | `ix_legacy_intercompany_attribution_scope` | the table's unique key |
| `reporting` | `ix_reporting_artifact_catalog_package` | primary key |
| | `ix_reporting_governed_runs_series` | the table's unique key |
| `security_master` | `ix_security_events_security_id_sequence` | the table's unique key |
| | `ix_corporate_actions_supersedes` | `ux_corporate_actions_single_successor` |
| | `ix_loan_event_event_position` | `ux_loan_event_position` |
| | `ix_cash_transaction_loan` or `ix_cash_txn_loan_settle` | each other |
| | `ux_cash_transaction_external_ref` or `ux_cash_txn_external_ref` | each other; both unique |
| | `ix_journal_entry_loan` or `ix_journal_entry_loan_date` | each other |
| | `ix_outbox_message_pending` or `ix_outbox_unprocessed` | each other |

## Proposed type standard

For **new** columns, and for existing columns only when a finding justifies the change. System `decimal` holds
28 to 29 significant digits, so a column can accept more digits than C# can produce.

| Kind | C# | PostgreSQL | Parquet | Rule |
| --- | --- | --- | --- | --- |
| Money, posted or retained | `decimal` with currency | `numeric(38,10)` | `DECIMAL(38,18)` | Round once, at the final amount, to `CurrencyMinorUnits`, half away from zero. Refuse finer input at the boundary |
| Price, and FX rate | `decimal` with quotation unit | `numeric(38,18)` | `DECIMAL(38,18)` | Never round a source price. Say whether it is per unit or percent of par |
| Quantity | `decimal` | `numeric(38,18)`; tax lots stay `(38,12)` | `DECIMAL(38,18)` | Keep `long` fields for compatibility, with a nullable exact value beside them |
| Rate | `decimal` fraction (0.05 is 5%) | `numeric(20,12)` | `DECIMAL(38,18)` | One unit everywhere; no percent values |
| Factor | `decimal`, 0 to 1 unless documented | `numeric(20,12)`; tax lots stay `(38,12)` | `DECIMAL(38,18)` | Retain the published digits |
| Projection of canonical JSON | `decimal` | unconstrained `numeric` | n/a | Must equal the document exactly |

Also: `DateOnly` for business dates, `DateTimeOffset` for instants, `text` with a check for currency and status,
and `uuid` for internal IDs. Today `ledger_book_id` and `account_id`, among others, are `text` in some tables and
`uuid` in others.

**Where values change today**

| Kind | Path | Result |
| --- | --- | --- |
| Money, ledger | `decimal` → `(38,10)` | Exact for ordinary amounts. Finer digits are rounded after the balance check |
| Money, banking | `decimal` → `(19,4)` | **Silent rounding** (DL-08) |
| Money, lending | `decimal` → `(24,2)` | Commands are refused, not rounded. KWD is limited to 2 decimals |
| Money, custodian lines | `decimal` → `(24,6)` | Rounded copy; the exact line is retained and preferred |
| Price, live | `decimal` → JSONL → `DECIMAL(38,18)` | Exact to 18 decimals |
| Price, security history | `decimal` → `(28,10)` with `price_exact` | Exact |
| Quantity, live IB | `decimal` → `double` → `long` | **Wrong** (DL-04) |
| Quantity, tax lots | `decimal` → `(38,12)` | Exact to 12 decimals; ledger money has 10, so tiny residues are possible |
| Rate, security projections | `decimal` → `(12,6)` | **Rounded** (DL-17) |
| Factor | `decimal` → `(18,10)`, `(20,12)` or `(38,12)` | Copies of one factor can differ |

**Strong IDs.** Start with `LedgerBookId`, `JournalEntryId`, `TenantId` and `CompanyId` inside services, leaving
API types unchanged. The clearest hazard is `AccountingSystemIntegrationService.Onboarding.cs:49,73`, where two
sibling methods take the same string IDs in a different order. No live mix-up was found.

**Duplicate models.** Order side, position, journal entry, lot, bar and trade each have several types. Most of
these splits are deliberate layer boundaries. Test the mappings; do not merge them.

## Roadmap

Each row is one PR with one concern. Order is value against risk. Items marked **Owner** needed a decision, which is now made.

| # | PR | Findings | Main proof | Lock impact and recovery |
| --- | --- | --- | --- | --- |
| 1 | L2 snapshot and resync identity | DL-01, DL-34 | Restart, reset and WAL replay tests | None. Revert; old keys expire |
| 2 | IB exact trade sizes | DL-04 | Callback to JSONL and Parquet round trip | None |
| 3 | Identity for unsequenced trades | DL-02 | Same-second prints kept; replay still deduplicated | None. Revert to the old key version |
| 4 | Flush failures open the breaker | DL-05, then DL-15 | Persistent flush failure; crash recovery | None |
| 5 | Loan rebuild and posted-journal guards | DL-06, DL-07 | Two-connection PostgreSQL tests | None |
| 6 | Ledger conflict retry | DL-11 | Parallel posts to two books | None |
| 7 | Payment precision, then payment request key (two PRs) | DL-08, DL-42 | Refusal, round-trip and retry tests | Brief lock to add the check; drop it to revert. After #4731 |
| 8 | Lending event sequence repair | DL-12 | Upgrade from migration 004 with rows | Brief. Forward-only; safe to run twice |
| 9 | Migration drift safety | DL-13, DL-26 | Drift tests; LF and CRLF checksums | None. Revert the policy |
| 10 | Small input fixes | DL-21, DL-22, DL-24 (three small PRs) | Focused tests | None |
| 11 | Exact Security Master projections | DL-17 | Round trip, then rebuild | Brief exclusive lock, no rewrite |
| 12 | Two foreign-key indexes; duplicate indexes | DL-43, DL-40 | Plans before and after | Index builds block writes to the table while they run. Drop or recreate to revert |
| 13 | Outbox limits; audit sequence | DL-28, DL-29 | Poison message; clock moved back | Brief. Expand, backfill, switch |
| 14 | Connection factory and timeouts | DL-27, DL-30 | Small-pool load test | None. Restore the old settings |
| 15 | Immutability triggers and currency checks | DL-31, DL-33 | Existing-data scan, writer tests | Brief to add; validation permits writes. One domain per PR |
| 16 | Restore verification | DL-32 | Synthetic backup, restore, ledger audit | None |
| 17 | Bounded reads, batches, `COPY` | DL-36, DL-37, DL-38, DL-44 | Benchmarks before and after | Trigger change is brief |
| 18 | Parquet nullable values and layout | DL-09, DL-23 | Old and new files read together | New versioned files; old files stay readable |
| 19 | Backfill writer respects compressed archives | DL-45 | Backfill, compress, backfill again, replay | None. Revert |
| 20 | Parquet conversion of paired archives; safe defragmentation (two PRs) | DL-46, DL-47 | Row counts match the source; crash between publish and delete | None. Revert |
| **Owner** | Audit verification schedule | DL-10 | Tamper-detection tests | Decision A, made |
| **Owner** | Currency-aware rounding | DL-18 | Old results replay unchanged | Decision B, made |

**Handled elsewhere or later.** DL-03 is fixed by #4732, and DL-20 by #4730 or #4732 (decision C). DL-16, DL-19,
DL-25 and DL-35 are small, independent fixes that can follow PR 10; DL-25 first needs a real vendor payload.
DL-39 follows PR 17, and DL-41 starts with measurements.

### Decisions

The owner decided A to F on 2026-12-25.

| | Decision | Next step |
| --- | --- | --- |
| **A** Ledger audit (DL-10) | Each post checks the newest link. The full check runs on a configurable schedule (daily by default), after a set number of new journals, on demand by an authorized user, and always before a period close. A failed check blocks new posts; an overdue one warns. Accepted cost: an edit made directly in the database can go unnoticed until the next full check | Its own pull request |
| **B** Rounding (DL-18) | Use each currency's own minor units for new entries only. Old results replay unchanged | One pull request per calculation |
| **C** Ingest | Keep #4730 (merged) and finish the reduced #4732 | #4732 |
| **D** Recovery (DL-32) | Before go-live: at most 5 minutes of data lost, a copy on another machine, and a rehearsed point-in-time recovery. Row-level security waits until a second tenant is planned | #4794 |
| **E** Payment request key (DL-42) | Add the optional key | #4789 |
| **F** Re-downloaded bars (DL-45) | Keep every version. New backtests use the latest version of as-traded prices, and record their data cutoff so they can be rerun. Restated adjusted series switch as a set, never session by session | Done: #4809 stores versions, #4866 reruns at a cutoff, #4868 switches an adjusted series as a whole, and the Strategy Builder backtest shows both |

## Checks

**Run**

- All 13 migration sets applied to a disposable PostgreSQL 16 database: passed.
- Every script in the six reapplying sets replayed one at a time, comparing the catalog: five sets
  unchanged; ledger results are in DL-13.
- Lending upgrade from migration 004 with rows: failed as described in DL-12.
- Payment rounding, serialization conflict and balance-trigger timings: run in SQL.
- `pg_dump` and `pg_restore` of 25,000 journals and 50,000 legs: counts matched and immutability triggers
  still worked.
- A scratch program outside the repository ran the real collectors, pipeline, dedup ledger and composite
  sink for DL-01 to DL-05. In-memory sinks stood in for files, and the DL-05 failure was simulated.
- Parquet and DuckDB type probe with the repository's package versions.

**Not run**

- `schema-control.py local` (needs Docker; the second pass ran its `verify` step), `scripts/ci.sh`, the .NET and browser test suites, and Windows builds.
- Power-loss tests, live providers, the IB vendor assembly, and any production-sized data.
- The DL-06 and DL-07 races, the DL-14 fsync failure and the DL-26 Windows checksum mismatch.

Three AI review passes supplied leads. The Critical and High findings were checked again in source, and
reproduced where stated. This is not independent human review.

### Second pass

A separate automated session received the same task, found this review already open, and checked it instead of
writing another one.

- **Schema verification:** `schema-control.py verify` on an empty local PostgreSQL 16.16 cluster passed with
  no drift. It must connect as a role named `meridian`; any other role name shows up as ownership drift.
- **Reproduced again:** DL-08 rounding, DL-11 conflict, DL-12 upgrade failure, and DL-13 (68 scripts change
  nothing, 13 alter the schema, 3 fail).
- **Read again in source and still present:** DL-01, DL-02, DL-04 to DL-07, DL-09, DL-10, DL-14, DL-15, DL-18,
  DL-19, DL-21 to DL-24, DL-26, DL-28, DL-29, DL-31, DL-34, DL-36 and DL-38. No commit merged since the first
  pass touches the files they cite.
- **Corrected:** the foreign-key ranking, and the retry effect in DL-08.
- **Added:** DL-42, DL-43 and DL-44, and four rows in [Leads checked](#leads-checked).
- **Not repeated:** the pipeline reproductions behind DL-01 to DL-05, the Parquet and DuckDB probe, the backup
  test, and the DL-38 timings. Findings not listed above were not checked again.

### Third pass

The same scheduled task ran again after both earlier passes had merged. It re-checked what they left unread and
read the main write-ahead log, Parquet, compression, tiering and retention paths.

- **New, reproduced:** DL-45, DL-46 and DL-47, with a scratch program outside the repository that calls the
  real storage classes.
- **Read again and still present:** DL-08, DL-12 to DL-14, DL-16 to DL-19, DL-21 to DL-28, DL-30, DL-32, DL-35,
  DL-39 and the L3 rebuild in DL-41. For DL-17 and DL-18 only the column types and the rounding helper were
  re-read, not every caller. DL-40 was derived again from the catalog.
- **Catalog counts now:** 340 policy warnings, up from 335. #4727 added three tables without comments and two
  unindexed foreign keys. There are 191 `jsonb` columns, up from 188; numeric types are unchanged.
- **DL-13 grows with each release.** Ledger migration 095 replaces two indexes from 066, so replaying an edited
  066 would now also undo 095. Read, not run.
- **Pending migrations do not collide.** The four in open pull requests use Banking 006 and 007 and Fund
  Accounts 021 and 022.
- **No new defect found** in write-ahead log rotation, recovery, repair and truncation, archive compression, tier
  migration or retention deletion. This was a reading, not a power-loss test.
- **Not run:** `schema-control.py`, the repository test suites and `scripts/ci.sh`. Earlier reproductions were
  not repeated, and the open pull requests were not reviewed.
