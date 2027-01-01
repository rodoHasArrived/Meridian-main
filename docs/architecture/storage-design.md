# Storage Organization Design: Improvements & Best Practices

This document captures the Meridian storage architecture as it exists today, plus near-term roadmap items that are already tracked in-repo. It aligns storage guidance with the current evidence-backed investment-operations direction (trusted data capture, archival integrity, reconciliation readiness, and governed exports).


> **Document status:** Living architecture reference — reflects the implemented storage layer.
>
> **Last updated:** 2026-08-05
>
> **Audience:** Platform engineers, storage/infrastructure owners, and data operations.

> ## Primary Mission: Evidence-Backed Data Collection & Archival
>
> Meridian storage is designed as a **collection and archival subsystem** that supports the broader operational-finance platform. Its primary storage mission is:
>
> 1. **Reliable Data Collection**: Capture market data from multiple sources with minimal gaps
> 2. **Long-Term Archival**: Store data securely with integrity verification for years or indefinitely
> 3. **Export for External Analysis**: Provide clean, well-organized data for analysis in external tools
>
> **Analysis is performed externally** using specialized tools such as Python, R, QuantConnect Lean, databases, or custom applications. This focus shapes all storage design decisions—prioritizing archival durability, data integrity, and export flexibility over real-time analytics capabilities.
>
> ### Design Principles
>
> | Principle | Description |
> |-----------|-------------|
> | **Archival First** | Optimize for long-term storage, verification, and retrieval |
> | **Collection Integrity** | Ensure gap-free, fault-tolerant data capture |
> | **Export Excellence** | Make data extraction seamless for external tools |
> | **Future Flexibility** | Maintain compatibility for cloud/hybrid storage when needed |
> | **Self-Describing Data** | Include manifests, schemas, and metadata with all stored data |
>
> While the system maintains flexibility for future integration with cloud storage, real-time streaming, and online databases, the current priority is building a robust, self-contained offline archive that serves as the authoritative source for all collected market data.

---

## Scope and Related Persistence

This page focuses on the file-backed **market-data archive**. Its cloud, analysis, and online-storage
roadmap language does not describe the whole platform's persistence posture. Governed operational
records already use PostgreSQL stores; follow the [Database Schema reference](../reference/database-schema.md),
[Storage source guide](../../src/Meridian.Storage/README.md), and
[storage topology](diagrams/meridian-storage-topology.mmd) for those boundaries.

Maintenance check 2026-10-05: clarified this document's scope without recertifying its historical
implementation checklist or benchmarks.

## Table of Contents

1. [Executive Summary](#executive-summary)
2. [Naming Convention Improvements](#naming-convention-improvements)
3. [Date Partitioning Strategies](#date-partitioning-strategies)

> **Repository alignment note:** Sections that say **Implemented** reflect current behavior in `src/Meridian.Storage/` and related services. Sections that say **Roadmap** are intentional future work and should not be interpreted as already available runtime behavior.
4. [Storage Policies](#storage-policies)
5. [Capacity Limits & Quotas](#capacity-limits--quotas)
6. [Perpetual Data Management](#perpetual-data-management)
7. [Multi-Source Data Organization](#multi-source-data-organization)
8. [Tiered Storage Architecture](#tiered-storage-architecture)
9. [File Maintenance & Health Monitoring](#file-maintenance--health-monitoring)
10. [Data Robustness & Quality Scoring](#data-robustness--quality-scoring)
11. [Search & Discovery Infrastructure](#search--discovery-infrastructure)
12. [Actionable Metadata & Insights](#actionable-metadata--insights)
13. [Operational Scheduling & Off-Hours Maintenance](#operational-scheduling--off-hours-maintenance)
14. [External Analysis Export Architecture](#external-analysis-export-architecture)
15. [Collection Session Management](#collection-session-management)
16. [Implementation Roadmap](#implementation-roadmap)
17. [Decision Log](#decision-log)
18. [Open Questions](#open-questions)

---

## Executive Summary

### Implemented Capabilities
The storage layer currently delivers:
- 8 file naming conventions (Flat, BySymbol, ByDate, ByType, BySource, ByAssetClass, Hierarchical, Canonical)
- Reversible, collision-free JSONL path segments for symbol, provider, and asset-class identities
- 4 date partition granularities (None, Daily, Hourly, Monthly)
- Multi-dimensional `PartitionStrategy` (primary + secondary + tertiary dimensions)
- 5 compression codecs (None, LZ4, Gzip, Zstd, Brotli)
- Time-based retention (`RetentionDays`) and capacity-based retention (`MaxTotalBytes`), scoped to market
  data by `MarketDataRetentionScope`: system directories (leading `_` or `.`) and record stores such as
  `execution/`, `ledger/`, `strategies/`, `portfolios/`, `reconciliation/` and `workstation/` are never swept
- 3 built-in storage profiles: **Research**, **LowLatency**, **Archival** (via `StorageProfilePresets`)
- Tiered storage with hot/warm/cold/archive tiers (`TieringOptions` + `TierMigrationService`)
- Per-event-type lifecycle policies with archive support (`StoragePolicyConfig`)
- Write-Ahead Log for crash-safe durability (`WriteAheadLog`)
- Dual-sink fan-out: JSONL + Parquet simultaneously (`CompositeSink` with circuit breaker)
- Plugin-based sink discovery (`StorageSinkRegistry`)
- Storage catalog with manifest generation and integrity verification (`StorageCatalogService`)
- Data quality scoring across 6 dimensions (`DataQualityScoringService`)
- Data lineage tracking (`DataLineageService`; implemented and tested, but not registered in the host, so nothing records lineage at runtime yet)
- File metadata tagging (`MetadataTagService`)
- Archive maintenance scheduling with cron support (`ScheduledArchiveMaintenanceService`)
- Portable data packaging with import/export scripts (`PortableDataPackager`). Validation verifies each declared file against its manifest digest. Validation and import refuse unsupported package format versions before reading any content (`PackageFormatCompatibility`).
- 7 built-in export profiles for Python, R, QuantConnect Lean, Excel, PostgreSQL, Arrow and RunMat (`ExportProfile.GetBuiltInProfiles()`)
- File maintenance and health checking (`FileMaintenanceService`)
- Storage search service (`StorageSearchService`)
- Parquet conversion pipeline (`ParquetConversionService`)
- Checksum-based integrity verification (`StorageChecksumService`)

### Implementation Status Overview
| Area | Status | Key Classes |
|------|--------|-------------|
| Naming conventions (8 patterns) | ✅ Implemented | `FileNamingConvention`, `JsonlStoragePolicy` |
| JSONL identity/path safety | ✅ Implemented | `StoragePathSegmentCodec`, `JsonlStoragePolicy`, `JsonlMarketDataStore` |
| Multi-dimensional partitioning | ✅ Implemented | `PartitionStrategy`, `PartitionDimension` |
| Tier-based lifecycle policies | ✅ Implemented | `StoragePolicyConfig`, `TierMigrationService` |
| Per-source/symbol quotas | ⚠️ Not active | `QuotaOptions` and `QuotaEnforcementService` exist and are tested, but no host runs them and no configuration key sets them |
| Archive tier with cold storage | ✅ Implemented | `ArchivePolicyConfig`, `ArchivalStorageService` |
| Source registries | ✅ Implemented | `SourceRegistry`, `ISourceRegistry` |
| File health checks | ✅ Implemented | `FileMaintenanceService` |
| Quality scoring | ✅ Implemented | `DataQualityScoringService`, `DataQualityService` |
| Storage search & discovery | ✅ Implemented | `StorageSearchService`, `StorageCatalogService` |
| Rich metadata & lineage | 🔄 Partial | `MetadataTagService`; `DataLineageService` is implemented and tested but not registered in the host (see PRD-102) |
| Maintenance scheduling | ✅ Implemented | `ScheduledArchiveMaintenanceService` |
| Cross-source reconciliation | 🔄 Partial | `DataQualityService`, cross-provider comparisons, `CrossSourceBackfillReconciliationService` |
| Natural language query parser | ✅ Implemented | `StorageSearchService` |
| Capacity forecasting | ✅ Implemented | `StorageEndpoints` |
| Adaptive partitioning | 🔄 Partial | `BackfillPartitionPlanner`, `BackfillCostEstimator`, `HistoricalBackfillService`, `AdaptivePartitionPlacementPlanner` |

`SourceRegistry`, `MetadataTagService`, and `DataLineageService` now treat persistence as part of the mutation boundary rather than a deferred background task. Their writes complete through `AtomicFileWriter` before the mutating call returns, save failures surface to the caller, and the metadata/lineage JSON stores use ADR-014 source-generated serializer contexts instead of ad-hoc `JsonSerializerOptions`.

### Backfill Acceptance Boundary

Historical backfill output is accepted into storage by evidence, not by request completion order.
Current multi-symbol ordering and gap-remediation operator semantics live in
[Provider Backfill Operations](../operators/provider-backfill-operations.md), with the architecture
summary in [Provider Management Architecture](provider-management.md).

For storage and archival promotion, a backfill or remediation run is acceptable only when the run
retains:

- execution history for the provider, symbols, date range, and granularity,
- per-symbol validation signals from `HistoricalBackfillService`,
- matching-granularity checkpoint evidence when resume semantics are used, and
- a follow-up gap or quality check showing the affected interval is acceptable for the downstream
  workflow.

This is an evidence boundary, not a guarantee that a full cross-provider SLA engine is implemented.
Auto-remediation execution history now retains SLA tier, due-time, owner-assignment,
downstream-workflow, and reason-code metadata for system-triggered gap repair attempts.
Cross-source reconciliation now includes bounded daily backfill comparison through
`CrossSourceBackfillReconciliationService`, but remains partial until it is wired into provider
governance timer ownership, escalation, and archival promotion gates. Adaptive backfill partition
planning is now covered by preview-time cost estimation and bounded runtime execution.
Storage-engine adaptive placement now has deterministic recommendation support through
`AdaptivePartitionPlacementPlanner`, and backfill orchestration applies those recommendations to
request-scoped storage options. Automatic archival tier promotion and governance timers remain
separate implementation lanes.

### Storage Profiles (Presets)
Storage profiles are optional presets that map to existing storage options without removing advanced configuration.

| Profile | Compression | Manifests | Checksums | Partition Strategy | Granularity | Retention / Size |
|---------|------------|-----------|-----------|-------------------|-------------|-----------------|
| **Research** | Gzip | ✅ | — | Date + Symbol | Daily | Caller-defined |
| **LowLatency** | None | — | — | Symbol + EventType | Hourly | Caller-defined |
| **Archival** | Zstd | ✅ | ✅ | Date + Source | Monthly | 10 yr / 2 TB cap + 4-tier pipeline |

Profiles are applied by `StorageProfilePresets.ApplyProfile` and only adjust the options shown above unless the caller explicitly overrides them. The default profile when none is specified is **Research**.

A profile's compression applies only when the configuration leaves `Compress` unset. `"Compress": false`
turns compression off under every profile.

Compressed market data is written as plain `.jsonl` while its partition period is open. Appending to a
gzip file safely means replacing the whole file, which made each small batch cost as much as the file was
large. The live host gzips a file once its period has closed and it has been quiet for an hour, verifies
the archive against the source, and only then deletes the source. A pass runs five minutes after startup
and then hourly. Later events for a closed period are appended to its archive. A file whose path carries
no date (`DatePartition: None`) stays plain, because nothing says when it stops growing. Files are
compressed with gzip for every profile, so an open day needs its uncompressed size on disk.

The pass covers only files the live sink wrote, listed in `_wal/{workload}/sink-files.json`, and never
historical bars. Backfill writers append to plain files, and a day held both as an archive and as a
different plain file cannot be read. An archive keeps its source's modified time, so compressing does not
change its age for retention.

`MaxTotalBytes` counts sizes on disk. Open days are now larger, so a budget sized for compressed data is
reached sooner and the oldest eligible files are deleted earlier. Leave room for at least two uncompressed
days when setting it.

Several writers may append to one plain file, for example the live sink and a backfill. Each append holds
the file's `.append-lock` and starts at the file's current end.

The live sink keeps the current file open. Replays, backtests and alignment reads normally lease a file
exclusively and refuse a writer they do not know. A file the live sink holds is instead read as it stood
when opened, up to its last complete line. A backtest therefore runs beside live collection, and one whose
range includes today sees the events stored so far.

An ordinary market-data query takes no lease. It leaves out a last line the live sink is still writing. A
last line cut short in a file no sink holds is damage: the query counts it in
`mdc_store_read_malformed_lines_total` and a strict read refuses the file, however many readers use it at
once and also while maintenance in the same process holds it. Maintenance in another process that keeps the
writer lock for longer than about 20 ms is still taken for a sink.

Going back to a version that gzips live files needs a conversion step first; see
[Migration Rollback](../operators/failover-and-recovery.md#return-to-a-version-that-gzips-live-market-data).

## Event pipeline

Events emitted by each provider travel through a deterministic event pipeline that handles canonicalization, metadata tagging, and sink fan-out. The pipeline wires `MarketEvent` envelopes through the `EventPipelinePolicy`, `WriteAheadLog`, and the `CompositeSink` so storage tiers (JSONL, Parquet, catalog, and export services) all see the same canonicalized data.

### Checkpoints

A batch is durable once its write-ahead log records are flushed, before any of it reaches storage. The
pipeline then hands the batch to the sink and, once a second or every 20,000 events, makes the whole
window durable in this order: flush the data files, commit the event identities, commit the log. Nothing
is acknowledged in the log before the data and identities it covers are on disk.

A crash inside a window leaves events that are in the log and may or may not be in a data file. Recovery
asks the sink, which reads each affected file from its length at the last checkpoint
(`_wal/{workload}/sink-checkpoint.json`), and appends only the events that are missing. That file only
shortens the read: without it recovery reads the affected files from the start and reaches the same
result. Nothing is ever truncated to a recorded length, because another writer, such as a backfill, may
have appended to the same file.

`Pipeline:CheckpointIntervalMilliseconds` sets the interval; `0` restores a flush and commit for every
batch. Checkpoints need a sink that can answer the recovery question, which is the JSONL sink alone. A
composite sink, for example with Parquet enabled, keeps flushing every batch. While a sink is failing,
the consumer stops at 80,000 uncommitted events and producers see the full queue.

## Storage services

Storage responsibilities are split into services that keep data organized, searchable, and healthy. `StorageCatalogService` maintains manifests and metadata, `StorageSearchService` powers lookups, `FileMaintenanceService` checks and repairs file health, and `TierMigrationService` coordinates hot/warm/cold transitions.

## Storage sinks

Storage sinks describe the destinations the pipeline writes to. `StorageSinkRegistry` discovers available sinks, `CompositeSink` fans each event to JSONL/Parquet writers, and `ParquetConversionService` keeps the Parquet tier consistent with the JSONL master copy. Additional sinks (archives, exports, diagnostics) plug into the same registry so new storage targets can be added without touching the core pipeline.

When one sink fails while another accepts, the pipeline still commits and truncates its WAL. `CompositeSink` therefore records what the failing sink missed in `_wal/{workload}/undelivered/{sink}` before its flush succeeds, and delivers it once that sink accepts writes again or after a restart. If the record cannot be written, the flush fails and the WAL commit waits. Delivery is at least once, and redelivered events can land after newer ones.

---

## Naming Convention Improvements

### 1. Hierarchical Taxonomy Structure

**Implemented + Recommended Directory Hierarchy:**
```
{root}/
├── _catalog/                    # Metadata & indices
│   ├── manifest.json            # Global catalog of all data
│   ├── sources.json             # Registered data sources
│   └── schemas/                 # Schema definitions per version
│       ├── v1.json
│       └── v2.json
├── _archive/                    # Cold storage tier
│   └── {year}/
│       └── {month}/
├── live/                        # Hot tier (current trading data)
│   └── {source}/
│       └── {asset_class}/
│           └── {symbol}/
│               └── {event_type}/
│                   └── {date}.jsonl.gz
└── historical/                  # Warm tier (backfill data)
    └── {provider}/
        └── {symbol}/
            └── {granularity}/
                └── {date_range}.parquet
```

### 2. Enhanced Naming Patterns

**Implemented naming conventions:**

```csharp
enum FileNamingConvention
{
    // Existing
    Flat,           // {root}/{symbol}_{type}_{date}.jsonl
    BySymbol,       // {root}/{symbol}/{type}/{date}.jsonl
    ByDate,         // {root}/{date}/{symbol}/{type}.jsonl
    ByType,         // {root}/{type}/{symbol}/{date}.jsonl

    // NEW: Extended patterns
    BySource,       // {root}/{source}/{symbol}/{type}/{date}.jsonl
    ByAssetClass,   // {root}/{asset_class}/{symbol}/{type}/{date}.jsonl
    Hierarchical,   // {root}/{source}/{asset_class}/{symbol}/{type}/{date}.jsonl
    Canonical       // {root}/{year}/{month}/{day}/{source}/{symbol}/{type}.jsonl
}
```

### 3. JSONL Path Identity Encoding (Implemented)

`JsonlStoragePolicy` treats symbol, provider, and asset-class values as identities rather than
free-form relative paths. Plain ASCII identifiers remain readable only when they are safe and
unambiguous. Other values are written by `StoragePathSegmentCodec` as `~` followed by canonical
uppercase UTF-8 hex. Encoding covers path separators, whitespace, underscores used by the flat-file
delimiter, a leading `~`, `.` and `..`, trailing dots, non-ASCII text, and Windows reserved device
names. `TryParsePath(...)` decodes those segments when it reconstructs path metadata.

Symbols are uppercased before encoding to match `SymbolId` identity. Path-sensitive values such as
`BTC/USD`, `BTC:USD`, `BTC USD`, and `BTC_USD` therefore remain distinct instead of collapsing to
the same sanitized directory. New writes use the reversible encoding. Symbol-based
`JsonlMarketDataStore` candidate discovery also checks the pre-codec sanitized spelling, then applies
the event-level query predicate, so existing JSONL files remain discoverable without making the
legacy collision-prone spelling authoritative for new writes.

`StorageOptions.FilePrefix` is validated when `JsonlStoragePolicy` is constructed. A non-empty
prefix may contain only ASCII letters, digits, underscores, and hyphens; the policy appends the
separator underscore. Any other value fails with `ArgumentException`. After every naming convention
builds its path, `GetPath(...)` resolves the configured root and result to full paths and rejects a
result outside that root. This is normalized path containment; it does not by itself certify an
external filesystem or deployment environment.

### 4. Symbol Naming Standardization (Roadmap)

**Candidate canonical symbol registry shape:**

```json
{
  "symbols": {
    "AAPL": {
      "canonical": "AAPL",
      "aliases": ["AAPL.US", "AAPL.O", "US0378331005"],
      "asset_class": "equity",
      "exchange": "NASDAQ",
      "currency": "USD",
      "sedol": "2046251",
      "isin": "US0378331005",
      "figi": "BBG000B9XRY4"
    }
  }
}
```

**Benefits:**
- Unified symbol lookup across data sources
- Automatic alias resolution during queries
- Cross-reference with industry identifiers (ISIN, FIGI, SEDOL)

### 5. File Naming Metadata Encoding (Implemented Pattern)

**Queryable metadata-oriented filename pattern:**

```
Format: {symbol}_{type}_{date}_{source}_{checksum}.jsonl.gz

Example: AAPL_Trade_2024-01-15_alpaca_a3f2b1.jsonl.gz
                                  │       │
                                  │       └── First 6 chars of SHA256
                                  └── Data source identifier
```

**Metadata index file (per directory):**
```json
{
  "files": [
    {
      "name": "AAPL_Trade_2024-01-15_alpaca_a3f2b1.jsonl.gz",
      "symbol": "AAPL",
      "type": "Trade",
      "date": "2024-01-15",
      "source": "alpaca",
      "checksum": "a3f2b1c4d5e6f7...",
      "size_bytes": 1048576,
      "event_count": 50000,
      "first_seq": 1000000,
      "last_seq": 1050000,
      "created_at": "2024-01-15T16:00:00Z"
    }
  ]
}
```

---

## Date Partitioning Strategies

### 1. Multi-Dimensional Partitioning

**Implemented:** Composite partitioning with configurable priority via `PartitionStrategy`

```csharp
record PartitionStrategy(
    PartitionDimension Primary,      // e.g., Date
    PartitionDimension? Secondary,   // e.g., Symbol
    PartitionDimension? Tertiary,    // e.g., EventType
    DateGranularity DateFormat       // Daily, Hourly, Monthly
);

enum PartitionDimension
{
    Date,
    Symbol,
    EventType,
    Source,
    AssetClass,
    Exchange
}
```

**Example configurations:**

```json
{
  "Partitioning": {
    "Strategy": "composite",
    "Dimensions": ["Date", "Source", "Symbol"],
    "DateGranularity": "Daily"
  }
}
```

### 2. Adaptive Partitioning by Volume (Implemented Recommendation)

`AdaptivePartitionPlacementPlanner` provides the storage-engine recommendation boundary for adaptive
placement and maps recommendations back to concrete path-driving `StorageOptions`. Backfill
orchestration applies this boundary for request-scoped writes; other storage callers remain
caller-configured until they explicitly opt in.

```csharp
record AdaptivePartitionPlacementRequest(
    long TotalEvents,
    TimeSpan Coverage,
    int SymbolCount,
    int SourceCount,
    int EventTypeCount = 1,
    bool LatencySensitive = false,
    bool ArchivalPromotion = false
);
```

**Implementation logic:**
```
IF latency_sensitive OR events_per_hour >= 100,000
  THEN recommend LowLatency profile, Symbol + EventType (+ Source) and Hourly partitions
ELSE IF archival_promotion OR long-window events_per_day <= 10,000
  THEN recommend Archival profile, Date + Source/Symbol and Monthly partitions
ELSE IF source_count > 1
  THEN recommend Research profile, Date + Source + Symbol and Daily partitions
ELSE recommend Research profile, Date + Symbol and Daily partitions
```

### 3. Trading Calendar Awareness (Roadmap)

**Align partitions with market calendars:**

```csharp
record TradingCalendarPartition(
    string Exchange,           // "NYSE", "NASDAQ", "CME"
    bool SkipNonTradingDays,   // Don't create files for holidays
    bool SeparatePreMarket,    // Pre-market in separate partition
    bool SeparateAfterHours,   // After-hours in separate partition
    TimeZoneInfo MarketTimeZone
);
```

**Directory structure with sessions:**
```
AAPL/Trade/
├── 2024-01-15_pre.jsonl.gz      # 04:00-09:30 ET
├── 2024-01-15_regular.jsonl.gz  # 09:30-16:00 ET
└── 2024-01-15_after.jsonl.gz    # 16:00-20:00 ET
```

### 4. Rolling Window Partitions (Roadmap)

**For real-time analytics, maintain rolling windows:**

```csharp
record RollingPartitionConfig(
    TimeSpan WindowSize,        // e.g., 1 hour
    int WindowCount,            // Keep last N windows
    bool CompactOnRotation      // Merge into daily on rotation
);
```

**Example: 1-hour rolling windows, keep last 24:**
```
AAPL/Trade/
├── current.jsonl               # Active window (0-60 min old)
├── window_23.jsonl             # 1-2 hours old
├── window_22.jsonl             # 2-3 hours old
└── ...
└── window_00.jsonl             # 23-24 hours old → compact to daily
```

---

## Storage Policies

### 1. Lifecycle Policy Framework

**Define policies per data classification:**

```csharp
record StoragePolicy(
    string Name,
    DataClassification Classification,
    RetentionPolicy Retention,
    CompressionPolicy Compression,
    TieringPolicy Tiering,
    ReplicationPolicy? Replication
);

enum DataClassification
{
    Critical,       // Never delete (regulatory/compliance)
    Standard,       // Normal retention policies apply
    Transient,      // Short-lived, deletable quickly
    Derived         // Can be regenerated, aggressive cleanup
}
```

### 2. Tiered Retention Policies

```json
{
  "Policies": {
    "Trade": {
      "classification": "Critical",
      "hot_tier_days": 7,
      "warm_tier_days": 90,
      "cold_tier_days": 365,
      "archive_tier": "perpetual",
      "compression": {
        "hot": "none",
        "warm": "gzip",
        "cold": "zstd",
        "archive": "zstd-max"
      }
    },
    "L2Snapshot": {
      "classification": "Standard",
      "hot_tier_days": 3,
      "warm_tier_days": 30,
      "cold_tier_days": 180,
      "archive_tier": null,
      "compression": {
        "hot": "gzip",
        "warm": "zstd",
        "cold": "zstd-max"
      }
    },
    "Heartbeat": {
      "classification": "Transient",
      "hot_tier_days": 1,
      "warm_tier_days": 0,
      "cold_tier_days": 0,
      "archive_tier": null
    }
  }
}
```

### 2a. Dependency-Aware Market-Data Disposal (Implemented)

The host JSONL writer and the guarded `RetentionEnforcement` maintenance task use
`MarketDataRetentionSweep`. The writer checks configured age and then capacity every 15 seconds,
waiting for a sweep to finish before starting another. The schedule covers age. The preview
reports age decisions separately from the configured writer budget. No configuration period or byte limit changes. Only recognized `.jsonl` and
`.jsonl.gz` partitions beneath the data root are in scope. Both paths exclude known financial
directories, system folders, and links. The discovery scan can omit inaccessible directories.
A mixed historical layout can require manual review. Treat an unknown extension as outside
the measured population, including legacy `.jsonl.gzip`.

| Check | Authority | Outcome when it applies |
|---|---|---|
| Preservation holds | `FileMarketDataPreservationHoldStore` at `{root}/_lifecycle/market-data-preservation-holds.json` (schema v1, content-hashed, revisioned) | `BlockedByPreservationHold` |
| Hold register readable | Same register; an unknown schema version or failed content hash is refused, not reinterpreted | `BlockedByUnreadableHoldRegister` |
| Dependency coverage | Host requires both working sets and strategy history. Each registered source must uniquely report its own complete scan | `BlockedByIncompleteCoverage` |
| Partition identity | Symbol and observation period parsed by `JsonlStoragePolicy.TryParsePath` from the path inside the file's storage tier (`MarketDataStorageLocation`), so `warm/AAPL/Trade/...` is AAPL, not "WARM" (Daily/Hourly = one day, Monthly = the month, None = unknown) | `BlockedByUnidentifiedScope` |
| Retained dependents | Dependencies reported by the sources (symbols x date range) | `BlockedByRetainedDependency` |

Only `Eligible` files are deleted. Unknown is never read as absent.

- **Renamed partitions.** A path segment carrying the `DELETED_` operator marker is assessed under
  both its stored scope and the scope without the marker, so `DELETED_SPY/Trade/2024-01-02.jsonl`
  stays under a hold or retained backtest on `SPY`. Both scopes must be identified. The marker is
  never treated as a disposition decision. This applies to retention, capacity and orphan cleanup.
- **Holds** never expire. They are released explicitly, with a reason and an actor, and the released
  record stays in the register. The WPF Retention Assurance page places and releases holds on this
  host register (through the shared `MarketDataPreservationHoldClient`). Holds created earlier and
  kept only in the WPF client's local settings (`RetentionAssuranceService.LegalHolds`) are listed
  as "this desktop only": they still protect cleanup on that desktop, but the host sweep never sees
  them. Use an authorized host hold when all clients must preserve a selection. Desktop cleanup
  requires a host preview. The client never unlinks local files.
- **Dependency sources.** `RetainedBacktestMarketDataDependencySource` (registered with the
  workstation services) reports each retained backtest run from the strategy-run history: its
  requested symbols, or the universe it actually read when it requested none, over `From..To`. An
  unfinished backtest has no retained scope yet and is reported as depending on all stored data.
  `StrategyBuilderResearchMarketDataDependencySource` (registered by `AddMeridianStrategyBuilder`)
  reports each retained Strategy Builder research record (backtest, walk-forward, cost, sweep and
  source studies) under `strategies/builder-research/`, across every tenant and company: the
  definition's instrument symbols over its assumptions' `From..To`. Those runs read the store
  through the backtest engine but write no strategy-run history, so the retained-backtest source
  does not see them. A record that cannot be read or fails its integrity check makes the source
  unavailable. The count of variants tried on a saved definition
  (`strategies/builder-trials/`, one file per definition) holds hashes and times only, reads no
  stored market data, and so is not a dependency source. Background walk-forward studies
  (`strategies/builder-study-runs/`, one record and at most one result file per study) are
  operational state, not evidence: they are not a dependency source either, so they do not protect
  the bars they read. One process per data root writes them while it holds
  `builder-study-runs/.worker.lock`; others only read. The latest 50 finished studies per company are
  kept. The lock needs a file system that supports locking. Governed report runs and reconciliation casework have no source because they do not
  read stored market-data partitions: reports are built from the ledger, Security Master and
  PostgreSQL, daily marks come from live provider APIs, and reconciliation compares custodian
  statements with the ledger.
  `MarketDataDependencyCoverage.ForHost` reports an absent strategy reader as unavailable even
  when the manifest store is healthy. The repository interface's compatibility enumeration can
  yield nothing. The workstation checks that `StrategyRunStore` uses the operational history
  instance under the same root. Builder evidence without its reader blocks disposal. The Builder
  reader lease protects research from input reads through initial evidence publication.
  An unreadable manifest or active seal with a different naming convention or date partition
  blocks disposal. Matching IDs from partial scans remain visible. A missing register with no
  other evidence of its prior existence is indistinguishable from first use.
- **Capacity.** `MaxTotalBytes` measures file lengths plus checksum sidecars. Held files count
  toward the limit. The writer considers the oldest eligible, unlocked files first and plans
  one batch. A busy file, changed plan or blocked dependency can leave storage over budget.
  The preview's `capacity` reports observed, protected and excess bytes plus the minimum excess
  even if every eligible file could be removed. It uses all observed writer partitions and their
  checksums, independently of the displayed age sample. This is an estimate without writer-lock
  probes. Plan additional capacity or investigate coverage before retrying. Never release a
  hold solely to meet a target. Standalone sinks, including temporary backfill writers, have
  no assessor by default and cannot delete. Only the composed host applies automatic cleanup.
- **Concurrency.** Guarded sweeps serialize on `.market-data-retention.lock` at the root.
  The sweep retains the SHA-256 intent, confirms directory durability, takes the partition
  writer lock, refreshes dependency and hold evidence, rehashes the bytes and checks eligibility
  again. Hold, seal, strategy-run and Builder writers advance a revision while holding
  `.market-data-evidence.lock`. Disposal samples that revision before its last scan and
  checks it afterwards under the same lock. A change preserves the file. No owner's private
  gate is awaited inside the final critical section. The lease remains held through unlink.
  The source is removed first so a refused unlink leaves its checksum. A leftover checksum or
  missing outcome requires investigation. Upgrade all processes sharing the root together.
  Older software, readers without an in-flight record and external writers cannot participate.
  Quiesce those processes before maintenance.
- **Continuity and recovery.** Include hidden files when backing up the root. Hold revisions,
  manifest membership and the latest retained strategy record are bound to independent
  `.market-data-*.v1.sha256` files. Builder research uses
  `_lifecycle/strategy-builder-research/membership` and a marker beside retained records.
  Older histories are anchored during a permitted write or enforcement. Preview never repairs
  missing evidence. Stop writers and restore the owner files, receipts and checkpoints from the
  same verified backup into isolation. Recheck the evidence before resuming. Removing a
  checkpoint to clear a warning could conceal loss. An entire root lost or rolled back with its
  checkpoints, or loss before adoption, requires independent recovery evidence.
- **Evidence.** `{root}/_lifecycle/market-data-disposition-receipts.jsonl` receives an `Intent`
  receipt (files, SHA-256 of their content, policy authority, basis fingerprint, hold revision,
  dependency coverage) before any delete and an `Outcome` receipt after (`Deleted`, `Skipped`,
  `Failed`, `NotAttempted` on cancellation). If the intent cannot be written nothing is deleted. An
  intent without an outcome marks an interrupted run. Receipts prove what was deleted; they do not
  make it recoverable. For an unmatched intent check the actual files and independent backups
  before a fresh assessment. Do not infer success or resume by replaying a deletion list.
  Appends verify the prior prefix under an exclusive file lease and sync the new line. The
  root checkpoint `.market-data-disposition-receipts.v1` detects truncation or changed bytes.
  Verification still reads historical bytes. The API retains the latest 50 receipt details
  plus identifiers needed to find interrupted runs.
- **Policy authority.** Receipts and previews label the retention period as `HostConfiguration`,
  `MaintenanceScheduleOverride`, `ImplicitDefault` (the sweep's 365-day fallback when nothing is
  configured; not a regulatory period), `OperatorWhatIf` (a period typed into a preview) or
  `OrphanCleanup` (guarded orphan cleanup; `retentionDays` is the schedule's orphan quiet period,
  not a retention period, and is not host-attested).
  The additive optional `policy.maxTotalBytes` identifies a host capacity receipt. In that case
  `retentionDays` is zero because no age test applies. Existing age receipts omit the field
  or have a null value. This is a host configuration decision, never a provider entitlement.

Read-only and operator endpoints (`StorageLifecycleEndpoints`):

| Route | Permission | Effect |
|---|---|---|
| `GET /api/storage/lifecycle/disposition-preview?retentionDays=&maxItems=` | ViewDiagnostics or ManageStorage | Read-only; per-file decision, blocking references, coverage, limitations |
| `POST /api/storage/lifecycle/scope/preview` | ManageStorage and signed-in operator | Checks exact local root, symbols, policy categories, relative names, lengths, hashes, configured age, holds and dependencies. Returns a 10-minute, one-use token for an entirely eligible selection. |
| `POST /api/storage/lifecycle/scope/execute` | ManageStorage and same signed-in operator | Revalidates the same ordered selection and returns the receipt ID and per-file outcomes. A token expires on restart or eviction. |
| `GET /api/storage/lifecycle/holds` | ViewDiagnostics or ManageStorage | Active and released holds with the register revision |
| `POST /api/storage/lifecycle/holds` | ManageStorage | Places a hold (`reason`, optional `symbols`, `from`, `to`, `eventTypes`) |
| `POST /api/storage/lifecycle/holds/{holdId}/release` | ManageStorage | Releases with a required `reason`; the record is kept |
| `GET /api/storage/lifecycle/orphan-preview?orphanAgeDays=&maxItems=` | ViewDiagnostics or ManageStorage | Read-only; each `DELETED_`/`_temp` orphan candidate, whether it meets the quiet period, and the same hold, dependency, coverage and scope decision as retention (see 6) |
| `GET /api/storage/lifecycle/disposition-receipts` | ViewDiagnostics or ManageStorage | Latest receipts and the ids of interrupted runs |
| `GET /api/storage/lifecycle/archive-integrity?maxItems=` | ViewDiagnostics or ManageStorage | Read-only; re-hashes archived partitions against their tier-transition receipts (see 2c) |
| `GET /api/storage/lifecycle/archive-retrieval/preview?logicalPath=` | ViewDiagnostics or ManageStorage | Read-only; whether the latest verified archive of a partition can be copied back, and where (see 2d) |
| `POST /api/storage/lifecycle/archive-retrieval` | ManageStorage | Copies the reviewed archive back (`logicalPath`, `expectedReceiptId`, `reason`); never overwrites, keeps the archive (see 2d) |
| `GET /api/storage/lifecycle/archive-retrievals` | ViewDiagnostics or ManageStorage | Retrieval receipts and the ids of interrupted retrievals |
| `GET /api/storage/lifecycle/storage-usage` | ViewDiagnostics or ManageStorage | Read-only; space by information class, market data by tier, event type and age, partitions in more than one tier (see 2e) |

`POST /api/admin/retention/apply` (ManageStorage) runs the `RetentionEnforcement` task through this
guard and reports what happened: `filesDeleted`, `bytesFreed`, `filesPreserved`, the execution id and
the receipts route. Body `{ "dryRun": true }` reports `filesWouldDelete`/`bytesWouldFree` and deletes
nothing. It refuses with 409 when the host's sweep is not guarded, and with 500 when the run does not
complete. (Before, it answered `{ applied: true }` without running anything.)

Operator surfaces: the browser workstation's **Data → Storage assurance → Market-data retention
safety** panel shows the disposition preview (with a what-if period), places and releases holds,
links a file kept for a retained backtest to that run (`/strategy/runs?runId=`), and lists receipts
with interrupted runs flagged. The WPF Admin Maintenance "Apply Retention" action calls the apply
route above.

The host requires an exact partition date and an unambiguous symbol. In particular, a
monthly partition encountered under daily settings cannot be treated as the first day of
the month. Conflicting by-type and by-symbol layouts require operator review. The host
compares the desktop's symbol and policy category with its own before allowing cleanup.
A scheduled maintenance service without an assessor refuses retention. WPF Retention Assurance
requires a matching loopback host, an explicit host age policy, a fresh desktop policy and the
same selection of up to 2,000 partitions. A mixed preview can narrow to eligible files for a
second review. Execution never requests a general sweep. Each partition can be skipped if
conditions change after the batch starts. The operation is not all-or-nothing. After a lost
reply, reconcile the intent, outcome and actual files before issuing a new preview.

Generic orphan cleanup is limited to scratch `.tmp` files in the root or its `_temp` area.
A missing manifest grants no disposal authority. Tier and file maintenance prune fixed-path
records including portfolio history and reject link escapes. The
[original lifecycle review](../engineering/market-data-retention-review.md) describes the
baseline before these safeguards.

`LifecyclePolicyEngine.ExecuteAsync` refuses `Delete` actions (counted as failed with
`LifecyclePolicyEngine.DeleteRefusal`): it cannot see holds or retained dependents and keeps no
receipts. Its tier-migration and
archive actions still run through `TierMigrationService`.

### 2c. Tier-Stable Identity and Verified Archive Transitions (Implemented)

`TierMigrationService` moves a partition from one tier folder to the next (for example
`{root}/hot/AAPL/Trade/2024-01-02.jsonl` to `{root}/warm/AAPL/Trade/2024-01-02.jsonl.gz`). A move
changes the physical representation, not the partition's financial identity:

- **Logical identity.** `MarketDataStorageLocation.Resolve` finds the configured tier that most
  specifically contains a file (every configured tier path counts, whether or not tiering is
  currently enabled) and returns the path inside that tier and a tier-independent `LogicalPath`
  with the compression suffix removed (`AAPL/Trade/2024-01-02.jsonl` in every tier).
  `MarketDataPartitionScope.FromPath` parses the in-tier path, so preservation holds and retained
  dependents keep covering a partition after it moves. Before this, a moved partition was read as
  symbol "WARM", no AAPL hold or backtest covered it, and the sweep could delete it.
  Limitation: with tiering configured, a real symbol whose name equals a tier folder name and sits
  directly under that folder's parent is read as a tier folder.
- **Receipts.** Each file a migration handles appends a `MarketDataTierTransitionReceipt` (schema
  v1) to `{root}/_lifecycle/market-data-tier-transitions.jsonl`: logical path, partition scope,
  source and target tier and paths, sizes, the SHA-256 of the decompressed payload that was
  compared between source and target, and an outcome — `Moved`, `CopiedVerified`,
  `CopiedUnverified` (no hash) or `Failed`. A move's receipt is written after the verified copy
  and **before** the source is deleted; if it cannot be written the source stays (a duplicate copy,
  never a loss). A failed or cancelled migration records `Failed` with whether the source was still
  present; whatever the target holds after a failure is not presented as an archive. The log
  appends in place with `JsonlAppendWriter` (fsynced, serialized per path in the process); a torn
  final line from a crash was never acknowledged and is skipped by readers and truncated by the
  next append. Migration skips top-level system directories (a leading `_` or `.`, such as
  `_lifecycle` and `_wal`) when it walks a directory, and refuses an explicit request for a file in
  one, so a root-wide move can never move or delete the receipt log itself.
- **Integrity check.** `MarketDataArchiveIntegrityChecker` (read-only) takes the latest successful
  receipt per logical partition, re-hashes the archived copy and reports `Verified`, `Missing`,
  `Altered`, `Unreadable` or `Unverifiable`, plus migrations whose latest attempt failed. A receipt
  log with an unsupported schema version is refused (HTTP 409), never reinterpreted. A verified
  hash shows the archived bytes are what was archived; it does not show the original observations
  were correct, and files moved by other means or before receipts were kept are not listed.
- **Operator surface.** The browser **Market-data retention safety** panel has an **Archived market
  data** section that runs the check, puts missing or changed archives first, and lists migrations
  that did not complete. It has no destructive action.

### 2d. Verified Archive Retrieval (Implemented)

A partition that tier migration moved out of its original location stayed in its archive tier, and
the only way to put it back was to copy files by hand, with nothing to show the copy matched. `MarketDataArchiveRetrievalService` copies an archived partition back to
the location its tier-transition receipt recorded as the source, as a verified copy.

| Step | Behaviour |
|---|---|
| Identity | A retrieval names the tier-independent logical path (`AAPL/Trade/2024-01-02.jsonl`). The latest successful tier-transition receipt for it supplies the archive location, the original location and the payload hash. |
| Preview (read-only) | Re-hashes the archived copy and reports `Retrievable`, `AlreadyAvailable` (a file is at the original location), `NoArchiveRecorded`, `ArchiveMissing`, `ArchiveAltered`, `ArchiveUnreadable`, `ArchiveUnverifiable` (copied without a hash), `DestinationNotPermitted` or `UnsupportedRepresentation`. Writes nothing. |
| Authorization | `ManageStorage`, an authenticated actor and a reason. The request carries the receipt id the operator reviewed; if a later migration or edit changed the latest receipt the request is refused as `StalePreview`. |
| Revalidation | Under a per-partition gate the whole assessment runs again before anything is written. |
| Destination guard | The recorded original location must lie inside the storage root or a configured tier, outside system directories, and resolve to the same logical path. A receipt edited to point elsewhere is refused, never followed. |
| Materialization | An `Intent` receipt is retained first (if it cannot be written, nothing is written). The archive is decompressed into a `.retrieving` staging file beside the destination (no reader treats that suffix as market data), written plain or gzip to match the original representation, fsynced and re-hashed against the receipt, then renamed into place **without overwrite**. A file that appeared at the destination meanwhile wins and the retrieval fails. |
| Failure and cancellation | The staging file is removed, the destination stays empty and an `Outcome: Failed` receipt is retained. A crash leaves an intent without an outcome (reported as interrupted) and at most a `.retrieving` file. |
| Archive | Never removed or changed. After retrieval the partition exists in two tiers until one copy is migrated again; both copies stay subject to holds, retained dependents and the guarded sweep (section 2a). |
| Evidence | `{root}/_lifecycle/market-data-archive-retrievals.jsonl` (schema v1): retrieval id, phase, logical path, archive receipt id, archive and destination paths, expected and materialized hashes, size, actor, reason, outcome. An unsupported schema is refused (409). |

Limits: only partitions archived by tier migration with a retained receipt can be retrieved, and
only into `.jsonl` or gzip JSONL. A verified retrieval shows the data is what was archived, not that
the original observations were correct.

**One read per partition across tiers.** A verified copy that kept its source, or a retrieved
archive, leaves one partition in two tier folders. `JsonlReplayer` (backtests and replay) reading a
directory that holds `_lifecycle/market-data-tier-transitions.jsonl` passes its candidate files
through `MarketDataTierCopyFilter`: files that receipts connect as copies form one group, the
original location (a receipt source that is never a target) is kept, and the others are dropped
only after every member's current decompressed payload hashes the same. Copies that disagree, or a
receipt log that cannot be read, refuse the replay instead of guessing. Files no receipt connects
are never merged, because two providers' files with the same name are different observations.
Replay discovery also skips `_lifecycle`, so receipt logs are never read as market data. Other
readers (DuckDB queries, the memory-mapped reader, catalog scans) do not apply this filter yet.

Operator surface: in the browser **Market-data retention safety → Archived market data** section, a
verified archive whose original is gone offers **Preview retrieval**. The preview shows the readiness,
source and destination and the limitations; **Retrieve verified copy** is enabled only with a reason,
and the host's refusal (stale preview, occupied destination, altered archive) is shown with the
refreshed assessment.

Desktop: the WPF **Retention Assurance** page has a **Host market-data lifecycle** card with the same
four views (disposition preview with a what-if period, archived market data with retrieval, and
storage use by information class). It binds to `MarketDataLifecycleWorkspace` over
`MarketDataLifecycleClient` in `Meridian.Ui.Services`, which read the same endpoints into the host's
own records. A host that does not offer the services, a missing permission and an unreadable
receipt log are each shown as such, never as an empty or verified result. Retrieval needs a preview
of the selected archive and a reason, and sends the receipt id the preview showed.

### 2e. Storage Use by Information Class (Implemented)

`StorageUsageReporter` lists file sizes under the storage root and every configured tier (including
tiers outside the root) and groups them by what the files hold, decided by location:

| Class | Where | Governed by |
|---|---|---|
| `MarketData` | JSONL (any compression) and Parquet outside system and record-store directories | Market-data retention, subject to holds and retained dependents |
| `FinancialAndOperationalRecords` | `MarketDataRetentionScope.ProtectedTopLevelDirectories` (`ledger`, `execution`, `reconciliation`, `portfolios`, ...) | Their owning domains; never market-data retention |
| `LifecycleEvidence` | `_lifecycle` (holds, receipts, working-set manifests) | Kept as evidence |
| `WriteAheadLog` | `_wal`, `wal`; archived segments and events undelivered to a sink are listed separately | The storage pipeline; archives by `Storage.WalArchiveRetentionDays` and `Storage.WalArchiveMaxMegabytes` |
| `SystemState` | Other `_`/`.` directories (catalog, dedup, temp) | The storage pipeline |
| `Unclassified` | Other files in the market-data area (sidecars, staging, locks) | — |

Market data is also broken down by tier, event type and age since last write, with the number of
logical partitions (`MarketDataStorageLocation.LogicalPath`) and the partitions held in more than one
tier. Their extra copies are reported as additional copy bytes, not asserted equal (tier receipts and
the archive integrity check say whether they are). Sizes are on-disk lengths, not decompressed sizes
or allocated blocks; a measurement stops after 2,000,000 files and says its totals are lower bounds.
The browser **Market-data retention safety** panel shows it as **Storage use by information class**.
The older `GET /api/admin/storage/usage` (per top-level folder) is unchanged.

### 2b. Research Working Sets for Offline Research (Implemented)

Operator procedure: [Backtests on a Frozen Dataset](../operators/research-working-sets.md). The browser
workstation seals, verifies and retires working sets in **Data › Storage**, and selects one as the
Strategy Builder backtest's **Data basis**. The desktop app does not select one yet.

A self-hosted Meridian already keeps its market data on local disk, but nothing said which local
data a piece of research depended on, whether it was still the same data, or kept it from the
retention sweep. A **research working set** is a bounded, sealed selection of stored market data:
named symbols over a closed date range, optionally restricted to event types. Research can then run
against exactly that data with no provider or network connection, and a run records which data it
read.

| Property | Behaviour |
|---|---|
| Authority | The host's `FileResearchWorkingSetStore`, one manifest per working set at `{root}/_lifecycle/research-working-sets/{id}.json` (schema v1, atomic write, content hash over the whole manifest). Unknown schema versions and failed hashes are refused, never reinterpreted. |
| State class | Immutable artifact. After sealing, only retirement (actor, time, reason) is recorded; partitions, scope and identity never change. A new selection is a new working set. |
| Content identity | `datasetIdentity` = SHA-256 over the layout and every sealed partition's relative path, size and SHA-256. Two seals of the same bytes share it; any rewritten byte changes it. |
| Selection | Partitions outside system (`_`/`.`) and record-store directories whose path period overlaps the range, partitions of a selected symbol with no date in the path, and the latest earlier partition per symbol and event type (paths name a partition's first day, so an imported multi-session file named before the range can still hold observations in it). Partitions whose symbol cannot be read from the path are counted, not sealed. |
| Settled data only | The range must end before the current UTC day, because today's partitions may still be written. |
| Completeness | Per symbol: weekdays expected, weekdays with a dated partition, and the missing weekdays. Holidays are not excluded and a covered day is not proof of a complete day; the manifest says so. The backtest's own input coverage remains the session-level evidence. |
| Usage rights | `NotEstablished`. Meridian does not record provider licensing terms, so sealing grants no export or sharing right, and no endpoint exports a working set. |
| Retention | `ResearchWorkingSetMarketDataDependencySource` reports each active working set (symbols, from the earliest sealed partition's day to the range end, every event type) as a dependent, so section 2a keeps its data. An unreadable manifest makes the source `Unavailable`, which preserves every candidate. Retiring keeps the manifest and ends this active protection. Independently, `RetainedWorkingSetReferences` resolves the IDs named in strategy history and Builder evidence against the verified register on each scan. Both active and retired references protect the seal's full range including earlier partitions. A missing reference, incompatible layout or conflicting recorded digest makes coverage unavailable. See [preservation boundaries](../engineering/retained-research-preservation.md). |
| Tier migration | A move (`DeleteSource`) leaves a partition an active working set sealed where it is and reports it in `MigrationResult.Skipped` with the working-set ids; scheduled maintenance counts it as kept (`FilesSkipped`), not migrated or failed. Before deleting each source the move re-reads the sealed index (`ResearchWorkingSetSealedPartitions`, re-parsed only when a manifest file changes); a working set sealed after the copy keeps the source and records the copy as `CopiedVerified`. While any manifest cannot be read, sealing is unknown and nothing is moved. Copies that keep their source are not restricted. Retiring the working set allows the move. |

**Replay gate.** `BacktestRequest.ResearchWorkingSetId` (and `StrategyBuilderBacktestRequest.WorkingSetId`)
binds a run to a working set. Before replay the engine calls `FileResearchWorkingSetStore.CheckReplayAsync`
under the run's own data root and refuses the run unless the working set is active, names every
requested symbol, contains the requested range, and every partition the run could read for those
symbols and dates, of any event type, is sealed and unchanged (re-hashed). A replay reads every
stored event type for its symbols, so a working set restricted to trades is refused for a replay
when quotes are also stored. On success the result carries `ResearchWorkingSetEvidence`
(working-set id, dataset identity, sealed and verified times, partitions verified, weekday gaps,
usage rights). The gate also refuses a run when:

- any market-data file the engine would read for the symbols has no symbol in its path (the engine
  reads `{root}/{SYMBOL}`, or the whole root when that directory does not exist, and keeps events by
  their content symbol);
- a stored rename adds successor symbols to the replay that the check did not cover.

The gate recognises every format the replayer reads (`.jsonl`, `.jsonl.gz`, `.jsonl.gzip`,
`.jsonl.zst`, `.jsonl.lz4`, `.jsonl.br`) plus `.parquet`. Symbols must be safe path segments.

Known limits: the gate verifies immediately before replay, so a file rewritten between the check and
the read is outside what it can prove (the result's input coverage is the content-level evidence).
Partitions are assumed not to overlap: only the latest earlier partition per symbol and event type
is treated as carrying into the range.

| Route | Permission | Effect |
|---|---|---|
| `GET /api/storage/working-sets` | ViewHistoricalData, ViewStrategies or ManageStorage | Summaries (no partition lists) and any unreadable manifest |
| `POST /api/storage/working-sets` | ManageStorage | Hashes the partitions in scope and retains a sealed manifest (`name`, `symbols`, `from`, `to`, optional `eventTypes`, `purpose`). 400 invalid, 422 nothing stored or more than 100,000 partitions, 409 a partition changed or the manifest could not be written; nothing partial is retained. |
| `GET /api/storage/working-sets/{id}` | ViewHistoricalData, ViewStrategies or ManageStorage | Full manifest including every sealed partition |
| `POST /api/storage/working-sets/{id}/verify` | ViewHistoricalData, ViewStrategies or ManageStorage | Read-only re-hash: `Intact` or `Changed` with missing, modified and unsealed partitions |
| `POST /api/storage/working-sets/{id}/retire` | ManageStorage | Retires with a required `reason`; the manifest is kept |

Not provided (deliberately): copying a working set to another installation, exporting it, or
treating it as current market data. A working set is historical research input; it carries no
authority over orders, positions or accounting.

### 3. Compression Policy Matrix

| Data Age | Compression | Ratio | CPU Cost | Use Case |
|----------|-------------|-------|----------|----------|
| Hot (< 7d) | None/LZ4 | 1-2x | Minimal | Real-time access |
| Warm (7-90d) | Gzip-6 | 5-8x | Low | Daily analytics |
| Cold (90-365d) | Zstd-12 | 10-15x | Medium | Monthly reports |
| Archive (> 1y) | Zstd-19 | 15-20x | High | Compliance/audit |

### 4. Integrity Policy

**Automatic data validation rules:**

```csharp
record IntegrityPolicy(
    bool ValidateOnWrite,           // Schema validation
    bool ChecksumOnWrite,           // SHA256 per file
    bool VerifyOnRead,              // Checksum verification
    int MaxSequenceGap,             // Alert threshold
    TimeSpan StaleDataThreshold,    // No data for N minutes = alert
    bool EnforceMonotonicity        // Reject out-of-order events
);
```

### 5. Backup Policy

```json
{
  "Backup": {
    "enabled": true,
    "schedule": "0 0 * * *",
    "retention_backups": 7,
    "targets": [
      {
        "type": "local",
        "path": "/backup/meridian"
      },
      {
        "type": "s3",
        "bucket": "meridian-backups",
        "region": "us-east-1",
        "storage_class": "GLACIER_IR"
      }
    ],
    "include_patterns": ["*.jsonl", "*.jsonl.gz", "*.parquet"],
    "exclude_patterns": ["**/current.jsonl", "**/_temp/*"]
  }
}
```

---

## Capacity Limits & Quotas

> **Status:** design only. No host runs `QuotaEnforcementService`, and a `Quotas` section in
> `appsettings.json` has no effect. To limit disk use today, set market-data retention
> (`Storage.RetentionDays`, `Storage.MaxTotalMegabytes`). Connecting quotas needs an owner decision,
> because `HardLimit` refuses new market data and `DropOldest` calls for deleting stored data.

### 1. Hierarchical Quota System

**Multi-level capacity management:**

```csharp
record QuotaConfig(
    StorageQuota Global,
    Dictionary<string, StorageQuota> PerSource,
    Dictionary<string, StorageQuota> PerAssetClass,
    Dictionary<string, StorageQuota> PerSymbol,
    Dictionary<MarketEventType, StorageQuota> PerEventType
);

record StorageQuota(
    long MaxBytes,
    long? MaxFiles,
    long? MaxEventsPerDay,
    QuotaEnforcementPolicy Enforcement
);

enum QuotaEnforcementPolicy
{
    Warn,           // Log warning, continue writing
    SoftLimit,      // Start cleanup, continue writing
    HardLimit,      // Stop writing until cleanup completes
    DropOldest      // Delete oldest to make room
}
```

### 2. Per-Source Quotas

```json
{
  "Quotas": {
    "global": {
      "max_bytes": 107374182400,
      "enforcement": "SoftLimit"
    },
    "per_source": {
      "alpaca": {
        "max_bytes": 53687091200,
        "max_files": 100000,
        "enforcement": "DropOldest"
      },
      "ib": {
        "max_bytes": 53687091200,
        "enforcement": "SoftLimit"
      }
    },
    "per_symbol": {
      "default": {
        "max_bytes": 1073741824,
        "max_events_per_day": 10000000
      },
      "SPY": {
        "max_bytes": 10737418240,
        "max_events_per_day": 50000000
      }
    }
  }
}
```

### 3. Dynamic Quota Allocation

**Auto-adjust quotas based on usage patterns:**

```csharp
record DynamicQuotaConfig(
    bool Enabled,
    TimeSpan EvaluationPeriod,      // How often to rebalance
    double MinReservePct,            // Always keep N% free
    double OverprovisionFactor,      // Allow N% burst above quota
    bool StealFromInactive          // Reallocate from unused quotas
);
```

### 4. Capacity Forecasting

**Predict storage needs based on historical patterns:**

```csharp
interface ICapacityForecaster
{
    StorageForecast Forecast(TimeSpan horizon);
    Alert[] GetCapacityAlerts(double thresholdPct);
}

record StorageForecast(
    DateTimeOffset ForecastDate,
    long CurrentUsageBytes,
    long ProjectedUsageBytes,
    double GrowthRatePerDay,
    DateTimeOffset? EstimatedFullDate,
    Dictionary<string, long> BreakdownBySource
);
```

---

## Perpetual Data Management

### 1. Archive Tier Definition

**Data that must be kept indefinitely:**

```csharp
enum ArchiveReason
{
    Regulatory,         // SEC Rule 17a-4, MiFID II
    Compliance,         // Internal audit requirements
    Research,           // ML training datasets
    Legal,              // Litigation hold
    Historical          // Reference data
}

record ArchivePolicy(
    ArchiveReason Reason,
    string Description,
    bool Immutable,              // Write-once, never modify
    bool RequiresEncryption,
    TimeSpan? MinRetention,      // Minimum before deletion allowed
    string[] ApproversForDelete  // Required approvals
);
```

### 2. Perpetual Storage Organization

```
_archive/
├── regulatory/                  # SEC 17a-4 compliant
│   ├── manifest.json            # Cryptographically signed
│   └── 2024/
│       └── Q1/
│           ├── trades.parquet.zst
│           ├── trades.manifest.json
│           └── trades.sha256
├── research/                    # ML training datasets
│   ├── labeled/
│   │   └── market_regimes/
│   └── raw/
│       └── tick_data/
└── legal_holds/                 # Litigation preservation
    └── case_12345/
        ├── hold_notice.json
        └── preserved_data/
```

### 3. Write-Once Append-Only (WORM) Support

```csharp
record WormConfig(
    bool Enabled,
    TimeSpan LockDelay,          // Time before lock engages
    bool AllowExtend,            // Can extend retention, not shorten
    string ComplianceMode        // "governance" | "compliance"
);
```

### 4. Archive Format Optimization

**Convert to columnar format for long-term storage:**

```csharp
record ArchiveFormat(
    string Format,                // "parquet" | "orc" | "avro"
    string Compression,           // "zstd" | "snappy" | "brotli"
    int CompressionLevel,
    bool EnableBloomFilters,      // Fast existence checks
    bool EnableStatistics,        // Min/max per column
    string[] PartitionColumns,    // e.g., ["date", "symbol"]
    int RowGroupSize              // Rows per group (default 100K)
);
```

**Parquet conversion pipeline:**
```
Daily JSONL files (hot tier)
    ↓ (after 7 days)
Weekly Parquet files (warm tier)
    ↓ (after 90 days)
Monthly Parquet files (cold tier)
    ↓ (after 365 days)
Yearly Parquet files (archive tier, perpetual)
```

### 5. Data Catalog for Perpetual Data

```json
{
  "catalog": {
    "version": "1.0",
    "entries": [
      {
        "id": "uuid-v4",
        "path": "_archive/regulatory/2024/Q1/trades.parquet.zst",
        "type": "Trade",
        "symbols": ["AAPL", "GOOGL", "MSFT"],
        "date_range": {
          "start": "2024-01-01",
          "end": "2024-03-31"
        },
        "event_count": 150000000,
        "size_bytes": 2147483648,
        "checksum": "sha256:abc123...",
        "created_at": "2024-04-01T00:00:00Z",
        "archive_reason": "Regulatory",
        "retention_until": null,
        "immutable": true,
        "schema_version": 1
      }
    ]
  }
}
```

---

## Multi-Source Data Organization

### 1. Source Registry

**Centralized source management:**

```json
{
  "sources": {
    "alpaca": {
      "id": "alpaca",
      "name": "Alpaca Markets",
      "type": "live",
      "priority": 1,
      "asset_classes": ["equity"],
      "data_types": ["Trade", "BboQuote", "L2Snapshot"],
      "latency_ms": 10,
      "reliability": 0.999,
      "cost_per_event": 0.0001,
      "enabled": true
    },
    "ib": {
      "id": "ib",
      "name": "Interactive Brokers",
      "type": "live",
      "priority": 2,
      "asset_classes": ["equity", "options", "futures", "forex"],
      "data_types": ["Trade", "BboQuote", "L2Snapshot", "OrderFlow"],
      "latency_ms": 5,
      "reliability": 0.9999,
      "enabled": true
    },
    "polygon": {
      "id": "polygon",
      "name": "Polygon.io",
      "type": "live",
      "priority": 3,
      "asset_classes": ["equity", "crypto"],
      "enabled": false
    },
    "stooq": {
      "id": "stooq",
      "name": "Stooq Historical",
      "type": "historical",
      "asset_classes": ["equity"],
      "data_types": ["HistoricalBar"],
      "enabled": true
    }
  }
}
```

### 2. Source-Aware Directory Structure

```
data/
├── live/
│   ├── alpaca/
│   │   ├── equity/
│   │   │   ├── AAPL/
│   │   │   └── SPY/
│   │   └── _source_meta.json
│   └── ib/
│       ├── equity/
│       ├── options/
│       └── futures/
├── historical/
│   ├── stooq/
│   ├── yahoo/
│   └── nasdaq/
└── consolidated/               # Merged view across sources
    └── AAPL/
        └── Trade/
            └── 2024-01-15.parquet  # Best-of-breed merged
```

### 3. Source Conflict Resolution

> **Design sketch, not implemented.** No storage type implements this policy. An unused
> `ConflictStrategy` enum that mirrored it was removed from `Meridian.Storage` on 2026-12-20.
> Cross-provider price disagreement is bounded today by `CrossProviderTolerancePolicy`
> (`src/Meridian.Core/Config/CrossProviderTolerancePolicy.cs`).

**When multiple sources have overlapping data:**

```csharp
record ConflictResolutionPolicy(
    ConflictStrategy Strategy,
    string[] PriorityOrder,          // ["ib", "alpaca", "polygon"]
    bool KeepAll,                    // Store all versions
    bool CreateConsolidated          // Merge into golden record
);

enum ConflictStrategy
{
    FirstWins,          // Keep first source's data
    LastWins,           // Keep latest source's data
    HighestPriority,    // Use priority order
    LowestLatency,      // Prefer lowest-latency source
    MostComplete,       // Source with most fields populated
    Merge               // Combine and deduplicate
}
```

### 4. Cross-Source Reconciliation

```csharp
record ReconciliationConfig(
    bool Enabled,
    TimeSpan Window,                 // Compare events within window
    decimal PriceTolerance,          // 0.01 = 1 cent
    long VolumeTolerance,            // Acceptable volume difference
    bool GenerateDiscrepancyReport,
    string ReportPath
);
```

**Reconciliation report:**
```json
{
  "date": "2024-01-15",
  "symbol": "AAPL",
  "sources_compared": ["alpaca", "ib"],
  "total_events": {
    "alpaca": 50000,
    "ib": 50250
  },
  "matched": 49800,
  "discrepancies": [
    {
      "type": "missing_in_source",
      "source": "alpaca",
      "count": 250
    },
    {
      "type": "price_mismatch",
      "count": 50,
      "avg_difference": 0.005
    }
  ]
}
```

---

## Tiered Storage Architecture

### 1. Storage Tier Definitions

| Tier | Age | Storage Type | Access Pattern | Format | Compression |
|------|-----|--------------|----------------|--------|-------------|
| Hot | 0-7d | NVMe SSD | Real-time, random | JSONL | None/LZ4 |
| Warm | 7-90d | SSD/HDD | Daily batch | JSONL.gz | Gzip |
| Cold | 90-365d | HDD/NAS | Weekly/monthly | Parquet | Zstd |
| Archive | >1y | Object Storage | Rare, bulk | Parquet | Zstd-max |
| Glacier | >3y | Tape/Glacier | Emergency only | Parquet | Zstd-max |

### 2. Tiering Configuration

```json
{
  "Tiering": {
    "enabled": true,
    "tiers": [
      {
        "name": "hot",
        "path": "/fast-ssd/meridian/hot",
        "max_age_days": 7,
        "max_size_gb": 100,
        "format": "jsonl",
        "compression": null
      },
      {
        "name": "warm",
        "path": "/ssd/meridian/warm",
        "max_age_days": 90,
        "max_size_gb": 500,
        "format": "jsonl.gz",
        "compression": "gzip"
      },
      {
        "name": "cold",
        "path": "/hdd/meridian/cold",
        "max_age_days": 365,
        "max_size_gb": 2000,
        "format": "parquet",
        "compression": "zstd"
      },
      {
        "name": "archive",
        "path": "s3://meridian-archive",
        "max_age_days": null,
        "format": "parquet",
        "compression": "zstd",
        "storage_class": "GLACIER_IR"
      }
    ],
    "migration_schedule": "0 2 * * *",
    "parallel_migrations": 4
  }
}
```

### 3. Tier Migration Service

```csharp
interface ITierMigrationService
{
    Task<MigrationResult> MigrateAsync(
        string sourcePath,
        StorageTier targetTier,
        MigrationOptions options,
        CancellationToken ct
    );

    Task<MigrationPlan> PlanMigrationAsync(
        TimeSpan horizon,
        CancellationToken ct
    );
}

record MigrationOptions(
    bool DeleteSource,
    bool VerifyChecksum,
    bool ConvertFormat,
    int ParallelFiles,
    Action<MigrationProgress>? OnProgress
);
```

When `VerifyChecksum` is enabled, migration verifies the logical payload after copy, including
decompressing gzip warm-tier targets before comparison. Source evidence is deleted only after that
verification succeeds. `ParallelFiles` must be at least `1`; invalid non-positive values fail
closed before file discovery, copy, or source deletion.

### 4. Unified Query Layer

**Query across all tiers transparently:**

```csharp
interface IUnifiedStorageReader
{
    IAsyncEnumerable<MarketEvent> ReadAsync(
        StorageQuery query,
        CancellationToken ct
    );
}

record StorageQuery(
    string[] Symbols,
    MarketEventType[] Types,
    DateTimeOffset Start,
    DateTimeOffset End,
    string[]? Sources,
    StorageTier[]? PreferredTiers,  // Hint for optimization
    int? MaxEvents
);
```

---

## File Maintenance & Health Monitoring

### 1. Automated File Health Service

**Continuous monitoring and self-healing for storage integrity:**

```csharp
interface IFileMaintenanceService
{
    Task<HealthReport> RunHealthCheckAsync(HealthCheckOptions options, CancellationToken ct);
    Task<RepairResult> RepairAsync(RepairOptions options, CancellationToken ct);
    Task<DefragResult> DefragmentAsync(DefragOptions options, CancellationToken ct);
    Task<OrphanReport> FindOrphansAsync(CancellationToken ct);
}

record HealthCheckOptions(
    bool ValidateChecksums,          // Verify file integrity
    bool CheckSequenceContinuity,    // Detect gaps in sequences
    bool ValidateSchemas,            // Ensure JSON/Parquet valid
    bool CheckFilePermissions,       // Verify read/write access
    bool IdentifyCorruption,         // Detect partial writes
    string[] Paths,                  // Specific paths or "*" for all
    int ParallelChecks               // Concurrent validation threads
);
```

### 2. File Health Report Structure

```json
{
  "report_id": "uuid-v4",
  "generated_at": "2024-01-15T12:00:00Z",
  "scan_duration_ms": 45000,
  "summary": {
    "total_files": 15000,
    "total_bytes": 107374182400,
    "healthy_files": 14950,
    "warning_files": 35,
    "corrupted_files": 15,
    "orphaned_files": 12
  },
  "issues": [
    {
      "severity": "critical",
      "type": "checksum_mismatch",
      "path": "live/alpaca/AAPL/Trade/2024-01-10.jsonl.gz",
      "expected_checksum": "sha256:abc123...",
      "actual_checksum": "sha256:def456...",
      "recommended_action": "restore_from_backup",
      "auto_repairable": true
    },
    {
      "severity": "warning",
      "type": "sequence_gap",
      "path": "live/ib/SPY/Trade/2024-01-12.jsonl",
      "details": {
        "gap_start": 1000500,
        "gap_end": 1000750,
        "missing_events": 250
      },
      "recommended_action": "backfill_from_source",
      "auto_repairable": false
    },
    {
      "severity": "info",
      "type": "orphaned_file",
      "path": "live/alpaca/DELETED_SYMBOL/Trade/2024-01-05.jsonl",
      "reason": "symbol_not_in_registry",
      "recommended_action": "archive_or_delete"
    }
  ],
  "statistics": {
    "avg_file_size_bytes": 7158278,
    "oldest_file": "2023-01-01",
    "newest_file": "2024-01-15",
    "compression_ratio": 8.5,
    "fragmentation_pct": 12.3
  }
}
```

### 3. Self-Healing Capabilities

```csharp
record RepairOptions(
    RepairStrategy Strategy,
    bool DryRun,                     // Preview changes only
    bool BackupBeforeRepair,         // Create backup first
    string BackupPath,
    RepairScope Scope
);

enum RepairStrategy
{
    RestoreFromBackup,       // Use backup copy
    BackfillFromSource,      // Re-fetch from data provider
    TruncateCorrupted,       // Remove corrupted tail
    RebuildIndex,            // Regenerate metadata index
    MergeFragments,          // Combine small files
    RecompressOptimal        // Apply better compression
}

enum RepairScope
{
    SingleFile,
    Directory,
    Symbol,
    DateRange,
    EventType,
    All
}
```

### 4. Scheduled Maintenance Tasks

```json
{
  "Maintenance": {
    "enabled": true,
    "schedule": {
      "health_check": "0 3 * * *",
      "defragmentation": "0 4 * * 0",
      "orphan_cleanup": "0 5 1 * *",
      "index_rebuild": "0 2 * * 0",
      "backup_verification": "0 6 * * 0"
    },
    "auto_repair": {
      "enabled": true,
      "max_auto_repairs_per_run": 100,
      "require_backup": true,
      "notify_on_repair": ["admin@example.com"]
    },
    "thresholds": {
      "fragmentation_trigger_pct": 20,
      "min_file_size_for_merge_bytes": 1048576,
      "max_file_age_for_hot_tier_days": 7
    }
  }
}
```

### 5. File Compaction & Defragmentation

**Merge small files and optimize storage layout:**

```csharp
record DefragOptions(
    long MinFileSizeBytes,           // Files smaller than this get merged
    int MaxFilesPerMerge,            // Batch size for merging
    bool PreserveOriginals,          // Keep originals until verified
    CompressionLevel TargetCompression,
    TimeSpan MaxFileAge              // Only defrag files older than
);

interface IFileCompactor
{
    // Merge multiple small files into optimized larger files
    Task<CompactionResult> CompactAsync(
        string[] sourcePaths,
        string targetPath,
        CompactionOptions options,
        CancellationToken ct
    );

    // Split oversized files into manageable chunks
    Task<SplitResult> SplitAsync(
        string sourcePath,
        long maxChunkBytes,
        CancellationToken ct
    );
}

record CompactionResult(
    int FilesProcessed,
    int FilesCreated,
    long BytesBefore,
    long BytesAfter,
    double CompressionImprovement,
    TimeSpan Duration
);
```

### 6. Orphan Detection & Cleanup

**Implemented today.** `FileMaintenanceService.FindOrphansAsync` nominates data files beneath the
root whose path has a `DELETED_` or `_temp` segment (quarantine excluded). Discovery does not
descend into fixed-path record stores, so ledger, strategy and reporting records are never
nominated. The `Cleanup`
maintenance task (`DeleteOrphans`, enabled by the `WeeklyFullMaintenance` preset) handles them:

- **Guarded host (an assessor is composed, as `MaintenanceFeatureRegistration` does).**
  `MarketDataRetentionSweep.RunOrphansAsync` assesses every candidate with
  `MarketDataDispositionAssessor.AssessOrphan`. A candidate is eligible only when it has not been
  written for `OrphanAgeDays` and the assessment is `Eligible`. Records in protected stores
  (`ledger/`, `strategies/`, `reporting/` and the rest of `MarketDataRetentionScope`), system
  folders, `.parquet` and other non-partition files, quarantine, held or depended-on partitions
  (including through a `DELETED_` rename), and every candidate while coverage is incomplete are
  preserved and logged with the reason. Eligible files go through the same intent receipt,
  writer lock, revalidation, content-hash binding and outcome receipt as retention, labelled
  `OrphanCleanup`. A dry run deletes nothing and writes no receipt.
- **Legacy constructor (no assessor).** Orphan deletion is limited to aged `.tmp` scratch files
  in the root or its `_temp` area; no partition or record is deleted by name and age alone.
  Retention is refused. The admin retention route refuses such a service. Hosts should not
  compose it.
- **Preview.** `GET /api/storage/lifecycle/orphan-preview` reports the decision for each candidate
  without changing anything. A run reassesses every candidate itself; a past preview is never
  execution authority.

`DeleteTemporaryFiles` (`*.tmp` older than 24 hours, quarantine excluded) is a separate step and is
not assessed by the guard. It does not touch `.jsonl` or `.parquet` data.

The configuration below is the original design sketch. It is not implemented.

```csharp
record OrphanDetectionConfig(
    bool CheckSymbolRegistry,        // Files for unknown symbols
    bool CheckSourceRegistry,        // Files from unknown sources
    bool CheckDateRanges,            // Files outside expected dates
    bool CheckManifestConsistency,   // Files not in manifest
    OrphanAction DefaultAction
);

enum OrphanAction
{
    Report,              // Just log, take no action
    Quarantine,          // Move to _quarantine folder
    Archive,             // Move to archive tier
    Delete               // Remove permanently
}
```

---

## Data Robustness & Quality Scoring

### 1. Data Quality Dimensions

**Evaluate data across multiple quality dimensions:**

```csharp
record DataQualityScore(
    string Path,
    DateTimeOffset EvaluatedAt,
    double OverallScore,             // 0.0 - 1.0
    QualityDimension[] Dimensions
);

record QualityDimension(
    string Name,
    double Score,                    // 0.0 - 1.0
    double Weight,                   // Importance factor
    string[] Issues                  // Specific problems found
);
```

**Quality Dimensions:**

| Dimension | Description | Scoring Criteria |
|-----------|-------------|------------------|
| Completeness | No missing data | % of expected events present |
| Accuracy | Data matches source | Cross-source validation |
| Timeliness | Data is current | Lag from event to storage |
| Consistency | No conflicts | Schema compliance, no duplicates |
| Integrity | Data uncorrupted | Checksum validation |
| Continuity | No sequence gaps | Sequence number analysis |

### 2. Quality Scoring Engine

```csharp
interface IDataQualityService
{
    Task<DataQualityScore> ScoreAsync(string path, CancellationToken ct);
    Task<QualityReport> GenerateReportAsync(QualityReportOptions options, CancellationToken ct);
    Task<DataQualityScore[]> GetHistoricalScoresAsync(string path, TimeSpan window, CancellationToken ct);
}

record QualityReportOptions(
    string[] Paths,
    DateTimeOffset? From,
    DateTimeOffset? To,
    double MinScoreThreshold,        // Only include if score < threshold
    bool IncludeRecommendations,
    bool CompareAcrossSources
);
```

### 3. Quality Score Calculation

```csharp
// Completeness Score
completeness = actual_events / expected_events;

// Expected events derived from:
// - Historical average for symbol/date
// - Trading hours × average events/minute
// - Cross-source comparison

// Accuracy Score (when multiple sources available)
accuracy = matching_events / total_comparable_events;

// Timeliness Score
timeliness = 1.0 - (avg_latency_ms / max_acceptable_latency_ms);

// Consistency Score
consistency = valid_schema_events / total_events
            × unique_events / total_events  // penalize duplicates
            × events_in_sequence / total_events;

// Integrity Score
integrity = verified_checksums / total_files
          × uncorrupted_files / total_files;

// Continuity Score
continuity = 1.0 - (gap_count × gap_penalty);
```

### 4. Best-of-Breed Data Selection

**When multiple sources exist, select the most robust data:**

```csharp
interface IBestOfBreedSelector
{
    Task<SourceRanking[]> RankSourcesAsync(
        string symbol,
        DateTimeOffset date,
        MarketEventType type,
        CancellationToken ct
    );

    Task<ConsolidatedDataset> CreateGoldenRecordAsync(
        string symbol,
        DateTimeOffset date,
        ConsolidationOptions options,
        CancellationToken ct
    );
}

record SourceRanking(
    string Source,
    double QualityScore,
    long EventCount,
    int GapCount,
    double Latency,
    bool IsRecommended
);

record ConsolidationOptions(
    SourceSelectionStrategy Strategy,
    bool FillGapsFromAlternates,     // Use secondary sources for missing data
    bool ValidateCrossSource,        // Cross-check prices/volumes
    decimal PriceTolerancePct,       // Max price diff before flagging
    long VolumeTolerancePct          // Max volume diff before flagging
);

enum SourceSelectionStrategy
{
    HighestQualityScore,     // Best overall quality
    MostComplete,            // Highest event count
    LowestLatency,           // Fastest data
    MostConsistent,          // Fewest anomalies
    Merge                    // Combine best of each
}
```

### 5. Quality-Aware Storage Decisions

```json
{
  "QualityPolicies": {
    "minimum_score_for_archive": 0.95,
    "minimum_score_for_research": 0.90,
    "quarantine_below_score": 0.70,
    "auto_backfill_below_score": 0.85,
    "prefer_source_above_score": 0.98,
    "consolidation": {
      "enabled": true,
      "schedule": "0 6 * * *",
      "target_directory": "consolidated",
      "strategy": "Merge",
      "min_sources_for_consolidation": 2
    }
  }
}
```

### 6. Quality Trend Monitoring

```csharp
interface IQualityTrendMonitor
{
    Task<QualityTrend> GetTrendAsync(
        string symbol,
        TimeSpan window,
        CancellationToken ct
    );

    Task<Alert[]> GetQualityAlertsAsync(CancellationToken ct);
}

record QualityTrend(
    string Symbol,
    double CurrentScore,
    double PreviousScore,
    double TrendDirection,           // -1.0 to 1.0
    string[] DegradingDimensions,
    string[] ImprovingDimensions,
    DateTimeOffset[] ScoreHistory,
    double[] ScoreValues
);
```

**Quality Dashboard Metrics:**

```json
{
  "quality_dashboard": {
    "overall_score": 0.94,
    "by_source": {
      "alpaca": 0.96,
      "ib": 0.93,
      "polygon": 0.91
    },
    "by_event_type": {
      "Trade": 0.97,
      "L2Snapshot": 0.92,
      "BboQuote": 0.95
    },
    "by_symbol": {
      "SPY": 0.98,
      "AAPL": 0.96,
      "TSLA": 0.89
    },
    "alerts": [
      {
        "symbol": "TSLA",
        "issue": "quality_degradation",
        "current_score": 0.89,
        "previous_score": 0.95,
        "recommendation": "investigate_source_ib"
      }
    ]
  }
}
```

---

## Search & Discovery Infrastructure

### 1. Multi-Level Index Architecture

**Hierarchical indexing for fast discovery:**

```
_index/
├── global/
│   ├── symbols.idx              # All symbols with metadata
│   ├── date_range.idx           # Date coverage per symbol
│   ├── sources.idx              # Source availability matrix
│   └── statistics.idx           # Aggregated stats
├── by_symbol/
│   └── {symbol}/
│       ├── files.idx            # All files for symbol
│       ├── sequences.idx        # Sequence ranges per file
│       └── quality.idx          # Quality scores history
├── by_date/
│   └── {yyyy-mm-dd}/
│       ├── symbols.idx          # Symbols with data on date
│       └── summary.idx          # Daily statistics
└── full_text/
    └── events.idx               # Full-text search index
```

### 2. Index Schema

```csharp
record GlobalSymbolIndex(
    Dictionary<string, SymbolIndexEntry> Symbols,
    DateTimeOffset LastUpdated,
    int Version
);

record SymbolIndexEntry(
    string Symbol,
    string CanonicalName,
    string[] Aliases,
    string AssetClass,
    string Exchange,
    DateTimeOffset FirstDataDate,
    DateTimeOffset LastDataDate,
    long TotalEvents,
    long TotalBytes,
    string[] AvailableSources,
    MarketEventType[] AvailableTypes,
    double QualityScore,
    Dictionary<string, SourceCoverage> SourceCoverage
);

record SourceCoverage(
    string Source,
    DateTimeOffset FirstDate,
    DateTimeOffset LastDate,
    long EventCount,
    double CoveragePct              // % of trading days with data
);
```

### 3. Search Query API

```csharp
interface IStorageSearchService
{
    // Find files matching criteria
    Task<SearchResult<FileInfo>> SearchFilesAsync(
        FileSearchQuery query,
        CancellationToken ct
    );

    // Find events within files
    Task<SearchResult<MarketEvent>> SearchEventsAsync(
        EventSearchQuery query,
        CancellationToken ct
    );

    // Discover available data
    Task<DataCatalog> DiscoverAsync(
        DiscoveryQuery query,
        CancellationToken ct
    );
}

record FileSearchQuery(
    string[]? Symbols,
    MarketEventType[]? Types,
    string[]? Sources,
    DateTimeOffset? From,
    DateTimeOffset? To,
    long? MinSize,
    long? MaxSize,
    double? MinQualityScore,
    string? PathPattern,             // Glob pattern
    SortField SortBy,
    bool Descending,
    int Skip,
    int Take
);

record EventSearchQuery(
    string Symbol,
    MarketEventType Type,
    DateTimeOffset From,
    DateTimeOffset To,
    decimal? MinPrice,
    decimal? MaxPrice,
    long? MinVolume,
    AggressorSide? Side,
    long? SequenceFrom,
    long? SequenceTo,
    int Limit
);
```

### 4. Faceted Search Support

```json
{
  "search": {
    "query": "AAPL",
    "filters": {
      "date_range": ["2024-01-01", "2024-01-31"],
      "event_types": ["Trade", "BboQuote"],
      "sources": ["alpaca"]
    }
  },
  "results": {
    "total_matches": 1250000,
    "files": 31,
    "facets": {
      "by_date": {
        "2024-01-02": 45000,
        "2024-01-03": 42000,
        "...": "..."
      },
      "by_event_type": {
        "Trade": 800000,
        "BboQuote": 450000
      },
      "by_source": {
        "alpaca": 1250000
      },
      "by_hour": {
        "09": 150000,
        "10": 180000,
        "...": "..."
      }
    }
  }
}
```

### 5. Natural Language Query Support

**Parse human-readable queries into structured searches:**

```csharp
interface INaturalLanguageQueryParser
{
    StorageQuery Parse(string naturalQuery);
}

// Example queries:
// "AAPL trades from last week"
//   → Symbol: AAPL, Type: Trade, From: -7d
//
// "all L2 snapshots for SPY on January 15th"
//   → Symbol: SPY, Type: L2Snapshot, Date: 2024-01-15
//
// "high volume trades over 1M shares"
//   → Type: Trade, MinVolume: 1000000
//
// "data gaps in TSLA for December"
//   → Symbol: TSLA, Month: 2024-12, Query: gaps
```

### 6. Real-Time Index Updates

```csharp
interface IIndexMaintainer
{
    // Called after each file write
    Task UpdateIndexAsync(
        string filePath,
        IndexUpdateType updateType,
        CancellationToken ct
    );

    // Rebuild indexes from scratch
    Task RebuildIndexAsync(
        string[] paths,
        RebuildOptions options,
        CancellationToken ct
    );
}

enum IndexUpdateType
{
    FileCreated,
    FileAppended,
    FileDeleted,
    FileMoved,
    MetadataChanged
}
```

### 7. Search Performance Optimization

```json
{
  "SearchOptimization": {
    "index_in_memory": true,
    "max_index_memory_mb": 512,
    "cache_recent_queries": true,
    "query_cache_size": 1000,
    "query_cache_ttl_seconds": 300,
    "parallel_search_threads": 4,
    "bloom_filters": {
      "enabled": true,
      "false_positive_rate": 0.01
    },
    "partitioned_indexes": {
      "by_date": true,
      "by_symbol": true
    }
  }
}
```

---

## Actionable Metadata & Insights

### 1. Rich Metadata Schema

**Comprehensive metadata for every data file:**

```csharp
record FileMetadata(
    // Identity
    string FilePath,
    string FileId,                   // UUID
    string Checksum,

    // Content Description
    string Symbol,
    MarketEventType EventType,
    string Source,
    DateTimeOffset Date,

    // Statistics
    long EventCount,
    long SizeBytes,
    long SizeCompressed,
    double CompressionRatio,

    // Temporal Coverage
    DateTimeOffset FirstEventTime,
    DateTimeOffset LastEventTime,
    TimeSpan Duration,
    double EventsPerSecond,

    // Sequence Info
    long FirstSequence,
    long LastSequence,
    int SequenceGaps,
    long[] GapRanges,

    // Quality Metrics
    double QualityScore,
    int WarningCount,
    int ErrorCount,
    string[] ValidationIssues,

    // Price Statistics (for Trade events)
    decimal? PriceMin,
    decimal? PriceMax,
    decimal? PriceOpen,
    decimal? PriceClose,
    decimal? VWAP,

    // Volume Statistics
    long? TotalVolume,
    long? BuyVolume,
    long? SellVolume,
    double? BuySellRatio,

    // Lifecycle
    DateTimeOffset CreatedAt,
    DateTimeOffset? ModifiedAt,
    DateTimeOffset? ArchivedAt,
    string CurrentTier,
    string[] TierHistory,

    // Lineage
    string? ParentFileId,            // If derived/compacted
    string[] ChildFileIds,
    string? SourceProvider,
    string? BackfillProvider
);
```

### 2. Automated Insights Generation

```csharp
interface IInsightGenerator
{
    Task<Insight[]> GenerateInsightsAsync(
        InsightScope scope,
        CancellationToken ct
    );
}

record Insight(
    InsightType Type,
    InsightSeverity Severity,
    string Title,
    string Description,
    string[] AffectedPaths,
    string[] RecommendedActions,
    Dictionary<string, object> Context,
    DateTimeOffset GeneratedAt
);

enum InsightType
{
    // Storage Insights
    StorageGrowthAnomaly,
    UnusualCompressionRatio,
    HighFragmentation,
    QuotaNearLimit,

    // Data Quality Insights
    QualityDegradation,
    SourceReliabilityIssue,
    SequenceGapPattern,
    DataLatencyIncrease,

    // Optimization Insights
    CompressionOpportunity,
    ArchivalCandidate,
    ConsolidationOpportunity,
    UnusedDataPattern,

    // Anomaly Detection
    VolumeSpike,
    PriceAnomaly,
    MissingExpectedData,
    DuplicateDataDetected
}
```

### 3. Insight Examples

```json
{
  "insights": [
    {
      "type": "CompressionOpportunity",
      "severity": "info",
      "title": "Compression savings available",
      "description": "150 files in warm tier using gzip could save 40% space with zstd",
      "affected_paths": ["warm/alpaca/equity/**/*.jsonl.gz"],
      "recommended_actions": [
        "Run: migrate-compression --from gzip --to zstd --tier warm"
      ],
      "context": {
        "current_size_gb": 50,
        "projected_size_gb": 30,
        "savings_gb": 20
      }
    },
    {
      "type": "QualityDegradation",
      "severity": "warning",
      "title": "TSLA data quality declining",
      "description": "Quality score dropped from 0.95 to 0.87 over past 7 days",
      "affected_paths": ["live/ib/equity/TSLA/**"],
      "recommended_actions": [
        "Check IB connection for TSLA subscription",
        "Compare with Alpaca data for gaps",
        "Consider switching primary source"
      ],
      "context": {
        "score_history": [0.95, 0.93, 0.91, 0.89, 0.88, 0.87, 0.87],
        "main_issues": ["sequence_gaps", "increased_latency"]
      }
    },
    {
      "type": "ArchivalCandidate",
      "severity": "info",
      "title": "30 days of data ready for archival",
      "description": "Cold tier data from November 2023 meets archival criteria",
      "affected_paths": ["cold/*/2023/11/**"],
      "recommended_actions": [
        "Review archival policy",
        "Run: archive --month 2023-11 --verify"
      ],
      "context": {
        "file_count": 2500,
        "total_size_gb": 150,
        "avg_quality_score": 0.97
      }
    }
  ]
}
```

### 4. Usage Analytics

**Track how data is accessed and used:**

```csharp
record UsageMetrics(
    string Path,
    int ReadCount,
    int QueryCount,
    DateTimeOffset LastAccessed,
    DateTimeOffset[] AccessHistory,
    string[] AccessPatterns,         // "bulk_read", "random_access", "streaming"
    Dictionary<string, int> AccessByUser,
    double HotDataScore              // How frequently accessed (0-1)
);

interface IUsageAnalytics
{
    Task RecordAccessAsync(string path, AccessType type, CancellationToken ct);
    Task<UsageReport> GetUsageReportAsync(TimeSpan window, CancellationToken ct);
    Task<string[]> GetColdDataAsync(TimeSpan threshold, CancellationToken ct);
    Task<string[]> GetHotDataAsync(int topN, CancellationToken ct);
}
```

### 5. Data Lineage Tracking

```csharp
record DataLineage(
    string FileId,
    LineageNode[] Ancestors,
    LineageNode[] Descendants,
    TransformationStep[] Transformations
);

record LineageNode(
    string FileId,
    string Path,
    string Type,                     // "raw", "processed", "consolidated", "archived"
    DateTimeOffset CreatedAt
);

record TransformationStep(
    string Operation,                // "compress", "convert", "merge", "filter"
    DateTimeOffset PerformedAt,
    string[] InputFiles,
    string[] OutputFiles,
    Dictionary<string, string> Parameters
);
```

**Lineage visualization:**
```
raw/alpaca/AAPL/Trade/2024-01-15.jsonl
    │
    ├─[compress]─→ warm/alpaca/AAPL/Trade/2024-01-15.jsonl.gz
    │                  │
    │                  └─[convert]─→ cold/parquet/AAPL/Trade/2024-01.parquet
    │                                    │
    └─[merge]────────────────────────────┴─→ consolidated/AAPL/Trade/2024-01.parquet
                                                  │
                                                  └─[archive]─→ archive/2024/Q1/AAPL_Trade.parquet.zst
```

### 6. Actionable Dashboards

```json
{
  "Dashboard": {
    "sections": [
      {
        "name": "Storage Overview",
        "widgets": [
          {"type": "gauge", "metric": "total_usage_pct", "thresholds": [70, 90]},
          {"type": "trend", "metric": "daily_growth_gb", "window": "30d"},
          {"type": "breakdown", "metric": "usage_by_tier"}
        ]
      },
      {
        "name": "Data Quality",
        "widgets": [
          {"type": "score", "metric": "overall_quality", "target": 0.95},
          {"type": "heatmap", "metric": "quality_by_symbol_date"},
          {"type": "list", "metric": "quality_alerts", "limit": 10}
        ]
      },
      {
        "name": "Insights & Actions",
        "widgets": [
          {"type": "feed", "source": "insights", "filter": "actionable"},
          {"type": "checklist", "source": "pending_maintenance"},
          {"type": "timeline", "source": "scheduled_tasks"}
        ]
      },
      {
        "name": "Search & Discovery",
        "widgets": [
          {"type": "search_bar", "scope": "global"},
          {"type": "facets", "dimensions": ["symbol", "type", "source", "date"]},
          {"type": "recent_searches", "limit": 5}
        ]
      }
    ]
  }
}
```

### 7. Metadata-Driven Automation

```csharp
record AutomationRule(
    string Name,
    MetadataCondition[] Conditions,
    AutomationAction[] Actions,
    bool Enabled,
    string Schedule                  // Cron expression or "realtime"
);

record MetadataCondition(
    string Field,                    // e.g., "QualityScore", "SizeBytes", "Age"
    ConditionOperator Operator,      // Lt, Gt, Eq, Contains, etc.
    object Value
);

record AutomationAction(
    ActionType Type,
    Dictionary<string, string> Parameters
);

enum ActionType
{
    Notify,
    MoveToTier,
    Compress,
    Archive,
    Delete,
    Backfill,
    RunRepair,
    GenerateReport
}
```

**Example automation rules:**

```json
{
  "AutomationRules": [
    {
      "name": "auto_archive_old_high_quality",
      "conditions": [
        {"field": "Age", "operator": "Gt", "value": "365d"},
        {"field": "QualityScore", "operator": "Gte", "value": 0.95},
        {"field": "CurrentTier", "operator": "Eq", "value": "cold"}
      ],
      "actions": [
        {"type": "Archive", "parameters": {"target": "glacier", "verify": "true"}}
      ],
      "schedule": "0 3 1 * *"
    },
    {
      "name": "alert_quality_drop",
      "conditions": [
        {"field": "QualityScore", "operator": "Lt", "value": 0.85}
      ],
      "actions": [
        {"type": "Notify", "parameters": {"channel": "slack", "severity": "warning"}}
      ],
      "schedule": "realtime"
    },
    {
      "name": "auto_backfill_gaps",
      "conditions": [
        {"field": "SequenceGaps", "operator": "Gt", "value": 0},
        {"field": "Age", "operator": "Lt", "value": "7d"}
      ],
      "actions": [
        {"type": "Backfill", "parameters": {"source": "alternate", "max_gaps": "10"}}
      ],
      "schedule": "0 */4 * * *"
    }
  ]
}
```

---

## Operational Scheduling & Off-Hours Maintenance

### 1. Trading Hours Awareness

**Define operational windows based on market schedules:**

```csharp
record OperationalSchedule(
    string Name,
    TradingSession[] TradingSessions,
    MaintenanceWindow[] MaintenanceWindows,
    TimeZoneInfo PrimaryTimeZone,
    string[] Holidays                    // ISO dates or calendar reference
);

record TradingSession(
    string Name,                         // "US_Equities", "Crypto_24x7", "Futures"
    DayOfWeek[] ActiveDays,
    TimeOnly PreMarketStart,             // 04:00 ET
    TimeOnly RegularStart,               // 09:30 ET
    TimeOnly RegularEnd,                 // 16:00 ET
    TimeOnly AfterHoursEnd,              // 20:00 ET
    TimeZoneInfo TimeZone,
    bool IncludesPreMarket,
    bool IncludesAfterHours
);

record MaintenanceWindow(
    string Name,
    TimeOnly Start,
    TimeOnly End,
    DayOfWeek[] Days,
    MaintenanceType[] AllowedOperations,
    int MaxConcurrentJobs,
    ResourceLimits Limits
);

enum MaintenanceType
{
    HealthCheck,
    IntegrityValidation,
    Backfill,
    Compaction,
    TierMigration,
    IndexRebuild,
    Archival,
    Backup,
    Reconciliation,
    QualityScoring
}
```

### 2. Maintenance Window Configuration

```json
{
  "OperationalSchedule": {
    "name": "US_Equities_Schedule",
    "timezone": "America/New_York",
    "trading_sessions": [
      {
        "name": "US_Equities",
        "active_days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"],
        "pre_market_start": "04:00",
        "regular_start": "09:30",
        "regular_end": "16:00",
        "after_hours_end": "20:00",
        "includes_pre_market": true,
        "includes_after_hours": true
      }
    ],
    "real_time_collection": {
      "active_window": {
        "start": "03:30",
        "end": "20:30",
        "days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"]
      },
      "buffer_minutes": 30
    },
    "maintenance_windows": [
      {
        "name": "overnight_maintenance",
        "start": "21:00",
        "end": "03:00",
        "days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"],
        "allowed_operations": ["*"],
        "max_concurrent_jobs": 8,
        "resource_limits": {
          "max_cpu_pct": 80,
          "max_memory_pct": 70,
          "max_disk_io_mbps": 500
        }
      },
      {
        "name": "weekend_maintenance",
        "start": "00:00",
        "end": "23:59",
        "days": ["Saturday", "Sunday"],
        "allowed_operations": ["*"],
        "max_concurrent_jobs": 16,
        "resource_limits": {
          "max_cpu_pct": 100,
          "max_memory_pct": 90,
          "max_disk_io_mbps": 1000
        }
      },
      {
        "name": "intraday_light",
        "start": "12:00",
        "end": "13:00",
        "days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"],
        "allowed_operations": ["HealthCheck", "QualityScoring"],
        "max_concurrent_jobs": 2,
        "resource_limits": {
          "max_cpu_pct": 20,
          "max_memory_pct": 10,
          "max_disk_io_mbps": 50
        }
      }
    ],
    "holidays": [
      "2024-01-01",
      "2024-01-15",
      "2024-02-19",
      "2024-03-29",
      "2024-05-27",
      "2024-06-19",
      "2024-07-04",
      "2024-09-02",
      "2024-11-28",
      "2024-12-25"
    ],
    "holiday_calendar": "NYSE"
  }
}
```

### 3. Scheduler Service

```csharp
interface IMaintenanceScheduler
{
    // Check if operation can run now
    Task<ScheduleDecision> CanRunNowAsync(
        MaintenanceType operation,
        ResourceRequirements requirements,
        CancellationToken ct
    );

    // Find next available window for operation
    Task<ScheduleSlot?> FindNextWindowAsync(
        MaintenanceType operation,
        TimeSpan estimatedDuration,
        ResourceRequirements requirements,
        CancellationToken ct
    );

    // Schedule operation for next available window
    Task<ScheduledJob> ScheduleAsync(
        MaintenanceJob job,
        ScheduleOptions options,
        CancellationToken ct
    );

    // Get current operational state
    Task<OperationalState> GetStateAsync(CancellationToken ct);
}

record ScheduleDecision(
    bool Allowed,
    string Reason,
    MaintenanceWindow? CurrentWindow,
    TimeSpan? WaitTime,
    ResourceLimits? ApplicableLimits
);

record ScheduleSlot(
    DateTimeOffset Start,
    DateTimeOffset End,
    MaintenanceWindow Window,
    ResourceLimits Limits,
    int AvailableConcurrencySlots
);

record OperationalState(
    bool IsRealTimeCollectionActive,
    TradingSession? CurrentSession,
    MaintenanceWindow? CurrentMaintenanceWindow,
    int RunningMaintenanceJobs,
    ScheduledJob[] PendingJobs,
    DateTimeOffset NextMaintenanceWindowStart
);
```

### 4. Job Priority & Queuing

```csharp
enum JobPriority
{
    Critical,        // Run ASAP, even during light maintenance windows
    High,            // Schedule for next overnight window
    Normal,          // Schedule for next available window
    Low,             // Weekend only, background tasks
    Deferred         // Run only when system is idle
}

record MaintenanceJob(
    string Id,
    MaintenanceType Type,
    JobPriority Priority,
    string Description,
    ResourceRequirements Requirements,
    TimeSpan EstimatedDuration,
    string[] TargetPaths,
    Dictionary<string, object> Parameters,
    bool Interruptible,              // Can pause if trading resumes
    int MaxRetries,
    Action<JobProgress>? OnProgress
);

record ResourceRequirements(
    int CpuCores,
    long MemoryBytes,
    long DiskIoMbps,
    long NetworkIoMbps,
    bool RequiresExclusiveLock,      // No other jobs on same paths
    string[]? ExclusivePaths
);
```

### 5. Task Scheduling Matrix

| Operation | Priority | Typical Duration | Preferred Window | Interruptible |
|-----------|----------|------------------|------------------|---------------|
| Health Check | Normal | 5-30 min | Overnight/Intraday | Yes |
| Integrity Validation | Normal | 1-4 hours | Overnight | Yes |
| Historical Backfill | High | 2-8 hours | Weekend | Yes |
| File Compaction | Normal | 30-120 min | Overnight | Yes |
| Tier Migration | Normal | 1-6 hours | Weekend | Yes |
| Index Rebuild | High | 30-90 min | Overnight | No |
| Parquet Conversion | Normal | 2-6 hours | Weekend | Yes |
| Cross-Source Reconciliation | Normal | 1-3 hours | Weekend | Yes |
| Quality Scoring | Low | 15-60 min | Overnight/Intraday | Yes |
| Backup | Critical | 30-120 min | Overnight | No |
| Archival | Low | 1-4 hours | Weekend | Yes |
| Capacity Cleanup | Normal | 15-60 min | Overnight | Yes |

### 6. Real-Time Collection Coordination

```csharp
interface ICollectionCoordinator
{
    // Check if real-time collection is active
    Task<bool> IsCollectionActiveAsync(CancellationToken ct);

    // Get estimated time until collection stops
    Task<TimeSpan?> GetTimeUntilCollectionEndsAsync(CancellationToken ct);

    // Request graceful pause for maintenance (with timeout)
    Task<PauseResult> RequestPauseAsync(
        TimeSpan duration,
        string reason,
        CancellationToken ct
    );

    // Resume collection after maintenance
    Task ResumeAsync(CancellationToken ct);

    // Subscribe to collection state changes
    IAsyncEnumerable<CollectionState> WatchStateAsync(CancellationToken ct);
}

record CollectionState(
    bool IsActive,
    DateTimeOffset? StartedAt,
    DateTimeOffset? ExpectedEnd,
    string[] ActiveSymbols,
    long EventsCollectedToday,
    bool IsPausedForMaintenance,
    string? PauseReason
);

record PauseResult(
    bool Success,
    string? FailureReason,
    DateTimeOffset? ResumeAt,
    int EventsBuffered              // Events queued during pause
);
```

### 7. Scheduled Task Configuration

```json
{
  "ScheduledMaintenance": {
    "tasks": [
      {
        "name": "nightly_health_check",
        "type": "HealthCheck",
        "schedule": "0 21 * * 1-5",
        "priority": "Normal",
        "window_required": "overnight_maintenance",
        "config": {
          "validate_checksums": true,
          "check_sequences": true,
          "parallel_checks": 4
        },
        "enabled": true
      },
      {
        "name": "nightly_quality_scoring",
        "type": "QualityScoring",
        "schedule": "0 22 * * 1-5",
        "priority": "Normal",
        "window_required": "overnight_maintenance",
        "config": {
          "score_all_symbols": true,
          "generate_report": true
        },
        "enabled": true
      },
      {
        "name": "weekly_backfill",
        "type": "Backfill",
        "schedule": "0 2 * * 6",
        "priority": "High",
        "window_required": "weekend_maintenance",
        "config": {
          "lookback_days": 7,
          "fill_gaps_only": true,
          "sources": ["stooq", "yahoo"]
        },
        "enabled": true
      },
      {
        "name": "weekly_compaction",
        "type": "Compaction",
        "schedule": "0 4 * * 0",
        "priority": "Normal",
        "window_required": "weekend_maintenance",
        "config": {
          "min_file_size_bytes": 1048576,
          "target_tier": "warm",
          "compress": true
        },
        "enabled": true
      },
      {
        "name": "weekly_tier_migration",
        "type": "TierMigration",
        "schedule": "0 6 * * 0",
        "priority": "Normal",
        "window_required": "weekend_maintenance",
        "config": {
          "migrate_hot_to_warm_after_days": 7,
          "migrate_warm_to_cold_after_days": 90,
          "convert_to_parquet": true
        },
        "enabled": true
      },
      {
        "name": "monthly_reconciliation",
        "type": "Reconciliation",
        "schedule": "0 8 1 * *",
        "priority": "Normal",
        "window_required": "weekend_maintenance",
        "config": {
          "compare_sources": ["alpaca", "ib"],
          "generate_discrepancy_report": true
        },
        "enabled": true
      },
      {
        "name": "monthly_archival",
        "type": "Archival",
        "schedule": "0 10 1 * *",
        "priority": "Low",
        "window_required": "weekend_maintenance",
        "config": {
          "archive_older_than_days": 365,
          "min_quality_score": 0.95,
          "target": "glacier"
        },
        "enabled": true
      }
    ],
    "conflict_resolution": {
      "strategy": "priority_then_fifo",
      "max_queue_size": 100,
      "max_wait_hours": 168
    },
    "notifications": {
      "on_job_start": false,
      "on_job_complete": true,
      "on_job_failure": true,
      "on_window_missed": true,
      "channels": ["slack", "email"]
    }
  }
}
```

### 8. Adaptive Scheduling

```csharp
interface IAdaptiveScheduler
{
    // Analyze historical job performance
    Task<JobAnalytics> AnalyzeJobHistoryAsync(
        MaintenanceType type,
        TimeSpan window,
        CancellationToken ct
    );

    // Predict duration based on data volume
    Task<TimeSpan> PredictDurationAsync(
        MaintenanceJob job,
        CancellationToken ct
    );

    // Optimize schedule based on patterns
    Task<OptimizedSchedule> OptimizeScheduleAsync(
        ScheduledJob[] jobs,
        CancellationToken ct
    );
}

record JobAnalytics(
    MaintenanceType Type,
    int ExecutionCount,
    TimeSpan AverageDuration,
    TimeSpan MinDuration,
    TimeSpan MaxDuration,
    double SuccessRate,
    Dictionary<DayOfWeek, TimeSpan> DurationByDay,
    double[] DurationTrend               // Is it getting slower/faster?
);

record OptimizedSchedule(
    ScheduleSlot[] RecommendedSlots,
    string[] Optimizations,              // "Moved X to earlier slot", etc.
    double EstimatedEfficiencyGain,
    ConflictResolution[] ResolvedConflicts
);
```

### 9. Monitoring & Alerting

```json
{
  "ScheduleMonitoring": {
    "alerts": [
      {
        "name": "maintenance_window_missed",
        "condition": "job.wait_time > 24h",
        "severity": "warning",
        "action": "notify"
      },
      {
        "name": "job_running_into_trading",
        "condition": "job.end_time > trading_start - 30m",
        "severity": "critical",
        "action": "interrupt_and_notify"
      },
      {
        "name": "backfill_incomplete",
        "condition": "backfill.gaps_remaining > 0 AND no_window_available_48h",
        "severity": "warning",
        "action": "escalate"
      },
      {
        "name": "resource_contention",
        "condition": "queued_jobs > 10 AND avg_wait > 4h",
        "severity": "info",
        "action": "recommend_window_expansion"
      }
    ],
    "dashboard": {
      "widgets": [
        {"type": "calendar", "view": "maintenance_schedule"},
        {"type": "timeline", "view": "job_execution_history"},
        {"type": "queue", "view": "pending_jobs"},
        {"type": "gauge", "metric": "window_utilization_pct"}
      ]
    }
  }
}
```

### 10. Emergency Override

```csharp
record EmergencyOverride(
    bool Enabled,
    string Reason,
    MaintenanceType[] AllowedOperations,
    TimeSpan MaxDuration,
    string AuthorizedBy,
    DateTimeOffset ExpiresAt,
    bool PauseRealTimeCollection,
    NotificationSettings Notifications
);

interface IEmergencyScheduler
{
    // Force run maintenance during trading hours (requires approval)
    Task<EmergencyResult> ForceRunAsync(
        MaintenanceJob job,
        EmergencyOverride @override,
        CancellationToken ct
    );

    // Extend current maintenance window
    Task<ExtensionResult> ExtendWindowAsync(
        TimeSpan additionalTime,
        string reason,
        CancellationToken ct
    );
}
```

**Emergency scenarios:**
- Critical data corruption requiring immediate repair
- Storage capacity emergency (quota exceeded)
- Compliance deadline requiring urgent archival
- Security incident requiring data validation

---

## External Analysis Export Architecture

> **Purpose**: Design data export pipelines optimized for external analysis tools. The collector's role is to provide clean, well-organized data that external tools can consume efficiently.

### 1. Export Pipeline Design

**Layered export architecture:**

```
┌─────────────────────────────────────────────────────────────────┐
│                    External Analysis Tools                       │
│  (Python, R, QuantConnect Lean, Databases, Custom Apps)         │
└─────────────────────────────────────────────────────────────────┘
                              ▲
                              │
┌─────────────────────────────────────────────────────────────────┐
│                     Export Layer                                 │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐             │
│  │  Format     │  │  Transform  │  │  Package    │             │
│  │  Converters │  │  Pipeline   │  │  Builder    │             │
│  └─────────────┘  └─────────────┘  └─────────────┘             │
└─────────────────────────────────────────────────────────────────┘
                              ▲
                              │
┌─────────────────────────────────────────────────────────────────┐
│                     Storage Layer                                │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐             │
│  │  Hot Tier   │  │  Warm Tier  │  │  Cold/      │             │
│  │  (JSONL)    │  │  (JSONL.gz) │  │  Archive    │             │
│  └─────────────┘  └─────────────┘  └─────────────┘             │
└─────────────────────────────────────────────────────────────────┘
```

### 2. Export Format Specifications

```csharp
interface IExportFormatProvider
{
    Task<ExportResult> ExportAsync(
        ExportRequest request,
        CancellationToken ct
    );

    ExportCapabilities GetCapabilities();
}

record ExportRequest(
    string[] Symbols,
    MarketEventType[] Types,
    DateTimeOffset From,
    DateTimeOffset To,
    ExportFormat Format,
    ExportOptions Options,
    string DestinationPath
);

enum ExportFormat
{
    // Raw formats
    JsonLines,           // Original JSONL
    JsonLinesCompressed, // JSONL.gz

    // Columnar formats (analysis-optimized)
    Parquet,            // Apache Parquet
    ParquetPartitioned, // Partitioned Parquet (by date/symbol)
    Arrow,              // Apache Arrow IPC

    // Interchange formats
    Csv,                // Comma-separated values
    CsvCompressed,      // CSV.gz

    // Tool-specific formats
    LeanZip,            // QuantConnect Lean format
    FeatherV2,          // Arrow Feather v2

    // Database formats
    SqlInsert,          // SQL INSERT statements
    PostgresCopy,       // PostgreSQL COPY format
    ParquetDelta        // Delta Lake format
}
```

### 3. Analysis-Ready Export Profiles

Six built-in profiles are registered in `ExportProfile.GetBuiltInProfiles()`:

| Profile ID | Target Tool | Format | Notes |
|------------|-------------|--------|-------|
| `python-pandas` | Python / pandas | Parquet (snappy) | Includes loader script, data dictionary |
| `r-stats` | R / arrow | CSV | Includes R loader script |
| `quantconnect-lean` | QuantConnect Lean | Lean ZIP | Tick resolution, equity security type |
| `excel` | Microsoft Excel | XLSX | Row limit enforced, human-readable |
| `postgresql` | PostgreSQL | CSV | Includes DDL + COPY statements |
| `arrow-feather` | Apache Arrow | Arrow Feather v2 | Zero-copy IPC format |
| `runmat` | RunMat | CSV | Unix-millisecond timestamps; MATLAB-style `.m` loader script |

Current shared UI export wizard behavior is intentionally conservative while optional native
writers are not referenced by `Meridian.Ui.Services`: JSONL inputs are flattened to CSV with a
deterministic union header across sparse records, generated file stems and SQL identifiers are
sanitized from the requested symbol, and fallback formats such as Parquet, Excel, HDF5,
ClickHouse, Lean, SQL, and notebooks report every generated script or note sidecar in the export
result. A per-symbol export failure is surfaced as an unsuccessful export instead of being
silently ignored.

```json
{
  "ExportProfiles": {
    "python-pandas": {
      "format": "parquet",
      "options": {
        "engine": "pyarrow",
        "compression": "snappy",
        "timestamp_as": "datetime64[ns]",
        "include_index": false,
        "partition_by": ["date"],
        "row_group_size": 100000
      },
      "post_export": {
        "generate_loader_script": true,
        "generate_requirements": true,
        "include_sample_notebook": true
      }
    },
    "quantconnect-lean": {
      "format": "lean_zip",
      "options": {
        "resolution": "tick",
        "market": "usa",
        "security_type": "equity",
        "data_type": ["trade", "quote"],
        "include_auxiliary": true
      }
    },
    "postgresql": {
      "format": "csv",
      "options": {
        "include_ddl": true,
        "include_hypertable": true,
        "chunk_interval": "1 day",
        "compression_policy": true,
        "include_indexes": true
      }
    },
    "arrow-feather": {
      "format": "arrow",
      "options": {
        "partition_by": ["symbol", "date"],
        "include_statistics": true,
        "include_metadata": true,
        "generate_catalog": true
      }
    }
  }
}
```

### 4. Data Transformation Pipeline

```csharp
interface IExportTransformPipeline
{
    // Register transformation steps
    IExportTransformPipeline AddStep(ITransformStep step);

    // Execute pipeline
    Task<TransformResult> ExecuteAsync(
        IAsyncEnumerable<MarketEvent> source,
        CancellationToken ct
    );
}

// Available transformations
interface ITransformStep
{
    Task<IAsyncEnumerable<object>> TransformAsync(
        IAsyncEnumerable<object> input,
        CancellationToken ct
    );
}

// Built-in transformations
class TimeAlignmentStep : ITransformStep { }       // Align to regular intervals
class OhlcvAggregationStep : ITransformStep { }    // Create OHLCV bars
class FeatureEngineeringStep : ITransformStep { }  // Compute derived features
class QualityFilterStep : ITransformStep { }       // Filter by quality score
class DeduplicationStep : ITransformStep { }       // Remove duplicates
class NormalizationStep : ITransformStep { }       // Normalize/scale values
```

### 5. Export Metadata & Documentation

**Auto-generated export documentation:**

```json
{
  "export_metadata": {
    "export_id": "uuid-v4",
    "created_at": "2026-01-03T06:00:00Z",
    "source_archive_version": "v2026.01.03",

    "data_coverage": {
      "symbols": ["AAPL", "MSFT", "SPY"],
      "date_range": {"start": "2025-01-01", "end": "2025-12-31"},
      "event_types": ["Trade", "BboQuote"],
      "total_events": 150000000,
      "total_bytes": 12884901888
    },

    "quality_summary": {
      "overall_score": 0.987,
      "completeness": 0.995,
      "gaps_filled": 12,
      "outliers_present": 45
    },

    "format_details": {
      "format": "parquet",
      "compression": "snappy",
      "partitioning": ["date", "symbol"],
      "schema_version": "2.0"
    },

    "checksums": {
      "manifest": "sha256:abc123...",
      "files": [
        {"path": "AAPL/2025-01.parquet", "sha256": "def456..."}
      ]
    },

    "loader_code": {
      "python": "import pandas as pd\ndf = pd.read_parquet('data/')",
      "r": "library(arrow)\ndf <- read_parquet('data/')"
    }
  }
}
```

### 6. Batch Export Scheduling

```csharp
record ExportSchedule(
    string Name,
    string CronExpression,          // e.g., "0 6 * * *" for daily at 6 AM
    ExportRequest Template,
    DateRangeType DateRange,        // LastDay, LastWeek, LastMonth, Custom
    bool Incremental,               // Only export new/changed data
    string[] Destinations,          // Multiple output locations
    NotificationConfig Notifications
);

interface IExportScheduler
{
    Task<ScheduledExport> ScheduleAsync(ExportSchedule schedule, CancellationToken ct);
    Task<ExportJobResult> RunNowAsync(string scheduleId, CancellationToken ct);
    Task<ExportHistory[]> GetHistoryAsync(string scheduleId, int limit, CancellationToken ct);
}
```

### 7. Export Verification

```csharp
interface IExportVerifier
{
    // Verify export completeness
    Task<VerificationResult> VerifyCompletenessAsync(
        string exportPath,
        ExportRequest originalRequest,
        CancellationToken ct
    );

    // Verify checksums
    Task<ChecksumResult> VerifyChecksumsAsync(
        string exportPath,
        CancellationToken ct
    );

    // Compare with source
    Task<ComparisonResult> CompareWithSourceAsync(
        string exportPath,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct
    );
}

record VerificationResult(
    bool IsValid,
    long ExpectedEvents,
    long ActualEvents,
    string[] MissingSymbols,
    DateTimeOffset[] MissingDates,
    string[] Issues
);
```

---

## Collection Session Management

> **Purpose**: Organize data collection into discrete, trackable sessions for better organization, verification, and export.

### 1. Session Definition

```csharp
record CollectionSession(
    string SessionId,               // Unique identifier
    string Name,                    // Human-readable name
    SessionType Type,               // Daily, Weekly, Custom, Continuous
    DateTimeOffset StartTime,
    DateTimeOffset? EndTime,
    SessionState State,             // Active, Completed, Failed
    string[] Symbols,
    SessionConfiguration Config,
    SessionStatistics Stats,
    string[] Tags                   // For organization: ["Q1-2026", "Earnings"]
);

enum SessionType
{
    Daily,          // One trading day
    Weekly,         // Trading week (Mon-Fri)
    Monthly,        // Calendar month
    Custom,         // User-defined range
    Continuous      // Ongoing until stopped
}

enum SessionState
{
    Scheduled,      // Waiting to start
    Active,         // Currently collecting
    Paused,         // Temporarily stopped
    Completed,      // Successfully finished
    Failed,         // Ended with errors
    Cancelled       // Manually stopped
}
```

### 2. Session Statistics

```csharp
record SessionStatistics(
    long TotalEvents,
    long TotalBytes,
    long TotalBytesCompressed,
    double CompressionRatio,

    Dictionary<string, long> EventsBySymbol,
    Dictionary<MarketEventType, long> EventsByType,
    Dictionary<string, long> EventsBySource,

    int GapsDetected,
    int GapsFilled,
    int SequenceErrors,
    double QualityScore,

    TimeSpan Duration,
    double EventsPerSecond,
    double BytesPerSecond
);
```

### 3. Session Report Generation

```json
{
  "session_report": {
    "session_id": "2026-01-03-regular",
    "name": "Regular Trading Session - 2026-01-03",
    "type": "Daily",

    "timing": {
      "started": "2026-01-03T09:30:00-05:00",
      "ended": "2026-01-03T16:00:00-05:00",
      "duration": "6h 30m 00s"
    },

    "coverage": {
      "symbols": 50,
      "trading_days": 1,
      "market_hours": "09:30-16:00 ET"
    },

    "volume": {
      "total_events": 12500000,
      "trades": 8000000,
      "quotes": 4000000,
      "l2_snapshots": 500000,
      "raw_bytes": "2.5 GB",
      "compressed_bytes": "320 MB",
      "compression_ratio": "7.8x"
    },

    "quality": {
      "overall_score": 0.998,
      "gaps_detected": 0,
      "gaps_auto_filled": 0,
      "sequence_errors": 0,
      "symbols_complete": 50,
      "symbols_with_issues": 0
    },

    "files": {
      "count": 150,
      "all_verified": true,
      "manifest_path": "sessions/2026-01-03/manifest.json"
    },

    "notes": "Clean session, no issues detected"
  }
}
```

### 4. Session-Based Operations

```csharp
interface ISessionManager
{
    // Session lifecycle
    Task<CollectionSession> CreateSessionAsync(SessionConfiguration config, CancellationToken ct);
    Task<CollectionSession> StartSessionAsync(string sessionId, CancellationToken ct);
    Task<CollectionSession> EndSessionAsync(string sessionId, CancellationToken ct);
    Task<CollectionSession> PauseSessionAsync(string sessionId, CancellationToken ct);
    Task<CollectionSession> ResumeSessionAsync(string sessionId, CancellationToken ct);

    // Session queries
    Task<CollectionSession> GetSessionAsync(string sessionId, CancellationToken ct);
    Task<CollectionSession[]> ListSessionsAsync(SessionQuery query, CancellationToken ct);

    // Session operations
    Task<SessionReport> GenerateReportAsync(string sessionId, CancellationToken ct);
    Task<ExportResult> ExportSessionAsync(string sessionId, ExportOptions options, CancellationToken ct);
    Task<VerificationResult> VerifySessionAsync(string sessionId, CancellationToken ct);

    // Bulk operations
    Task<SessionComparison> CompareSessionsAsync(string[] sessionIds, CancellationToken ct);
    Task<MergeResult> MergeSessionsAsync(string[] sessionIds, string newSessionName, CancellationToken ct);
}
```

### 5. Session Storage Organization

```
sessions/
├── 2026-01-03-regular/
│   ├── manifest.json           # Session metadata and file list
│   ├── report.json             # Session summary report
│   ├── quality.json            # Quality metrics
│   ├── data/
│   │   ├── AAPL/
│   │   │   ├── Trade.jsonl.gz
│   │   │   └── BboQuote.jsonl.gz
│   │   ├── MSFT/
│   │   └── SPY/
│   └── checksums.sha256        # Verification checksums
├── 2026-01-02-regular/
└── index.json                  # Session index for quick lookup
```

### 6. Session Tags & Organization

```csharp
record SessionTagging(
    string[] Tags,               // ["Q1-2026", "Pre-Earnings", "High-Volume"]
    string[] Categories,         // ["Regular", "Extended", "Special"]
    Dictionary<string, string> CustomMetadata
);

interface ISessionOrganizer
{
    Task TagSessionAsync(string sessionId, string[] tags, CancellationToken ct);
    Task<CollectionSession[]> FindByTagsAsync(string[] tags, CancellationToken ct);
    Task<SessionGroup[]> GroupByTagAsync(string tag, CancellationToken ct);
}
```

---

## Implementation Roadmap

The roadmap is intentionally sequenced to preserve ingestion reliability while layering in stronger lifecycle controls, observability, and archival capabilities.

### Phase 1: Foundation & Core Infrastructure ✅ Complete
**Objective:** Establish canonical layout and metadata primitives without disrupting current collectors.

- [x] Implement source registry configuration
- [x] Add hierarchical naming convention option
- [x] Create file manifest generation
- [ ] Connect per-source quota tracking (`QuotaEnforcementService` exists; no host runs it)
- [x] Build basic file health check service

**Exit criteria:**
- At least one production collection path writes manifests and source identifiers consistently
- Existing naming modes continue to function with zero migration requirement

### Phase 2: Storage Policies & Lifecycle ✅ Complete
**Objective:** Move from static retention settings to policy-driven lifecycle behavior.

- [x] Define policy configuration schema
- [x] Implement policy evaluation engine
- [x] Add compression policy matrix
- [ ] Create backup policy executor
- [x] Implement scheduled maintenance tasks

**Exit criteria:**
- Dry-run mode can explain every policy decision for a representative 30-day data set
- Operators can apply policy updates without restart

### Phase 3: Tiered Storage ✅ Complete
**Objective:** Introduce deterministic hot/warm/cold movement while preserving queryability and auditability.

- [x] Define tier configuration schema
- [x] Implement tier migration service
- [x] Add Parquet conversion pipeline
- [x] Create unified query interface
- [x] Build file compaction service

**Exit criteria:**
- Tier transitions are idempotent and resumable
- Query interface can discover files regardless of active tier

### Phase 4: Perpetual Storage & Compliance ✅ Complete
**Objective:** Provide compliance-grade archival guarantees and lineage transparency.

- [x] Implement archive tier with WORM support
- [x] Add data catalog service
- [x] Create compliance reporting (`RetentionComplianceReporter`)
- [x] Implement immutability guarantees
- [x] Build data lineage tracking

**Exit criteria:**
- Retention lock and legal-hold workflows are testable in non-production
- End-to-end lineage from ingest source to archive object is queryable

### Phase 5: Data Quality & Robustness ✅ Complete
**Objective:** Quantify data trust and automate remediation of common defects.

- [x] Implement quality scoring engine
- [x] Add quality dimension evaluators (completeness, accuracy, etc.)
- [x] Build best-of-breed data selector
- [ ] Create quality trend monitoring
- [ ] Implement auto-backfill for gaps

**Exit criteria:**
- Quality score computation is reproducible for a fixed input corpus
- Gap detection and backfill produce a measurable reduction in missing intervals

### Phase 6: Search & Discovery ✅ Complete
**Objective:** Reduce time-to-discovery for datasets and support analyst self-service workflows.

- [x] Build multi-level index architecture
- [x] Implement file and event search APIs
- [x] Add faceted search support
- [x] Create natural language query parser
- [x] Build real-time index maintenance

**Exit criteria:**
- Common metadata queries return within agreed SLO bounds
- Index rebuild procedures are documented and recoverable

### Phase 7: Metadata & Insights ✅ Complete
**Objective:** Turn passive metadata into actionable operational insight.

- [x] Implement rich file metadata schema
- [ ] Build automated insight generator
- [x] Create usage analytics tracking
- [ ] Implement metadata-driven automation rules
- [ ] Build actionable dashboards

**Exit criteria:**
- Metadata lineage supports both engineering and audit reporting needs
- At least one automated optimization action can be safely replayed from metadata

### Phase 8: Operational Scheduling ✅ Complete
**Objective:** Align maintenance and heavy processing with market-aware idle windows.

- [x] Implement trading hours awareness service
- [x] Build maintenance window configuration
- [x] Create maintenance scheduler with job queuing
- [x] Implement real-time collection coordinator
- [ ] Add job priority and resource management
- [ ] Build adaptive scheduling with duration prediction

**Exit criteria:**
- Maintenance workload consistently avoids peak ingestion windows
- Scheduler can preempt non-critical jobs under collection pressure

### Phase 9: Self-Healing & Advanced Features 🔄 In Progress
**Objective:** Improve resilience with autonomous correction and forecasting.

- [x] Implement self-healing repair capabilities
- [x] Add orphan detection and cleanup
- [x] Build bounded daily backfill cross-source reconciliation
- [x] Create capacity forecasting
- [x] Add adaptive backfill partition planning
- [x] Add storage-engine adaptive partition placement recommendations
- [x] Wire adaptive placement recommendations into backfill storage-engine decisions
- [ ] Wire adaptive placement recommendations into automatic archival tier-promotion decisions
- [ ] Implement emergency override system

**Exit criteria:**
- Self-healing actions are logged, reversible where possible, and policy-governed
- Forecasting models provide capacity early-warning signals with operational lead time

## Decision Log

| ID | Decision | Rationale | Review Trigger |
|----|----------|-----------|----------------|
| D-001 | Keep JSONL as the default hot-tier ingest format | Append-only writes are simple, robust, and easy to validate | Sustained ingest bottlenecks or downstream compatibility constraints |
| D-002 | Treat Parquet as a derived archival/export representation | Separates ingest reliability concerns from analytics optimization | Need for direct-query SLA on archival data |
| D-003 | Prefer metadata sidecars/manifests over filename-only semantics | Improves schema evolution and machine-readable discovery | Significant storage overhead from sidecar proliferation |
| D-004 | Enforce policy-driven lifecycle before introducing autonomous self-healing | Prevents opaque automation and improves operator trust | Proven low-risk automation and rollback maturity |

## Open Questions

1. Should per-source quotas support hard-stop mode, soft warning mode, or both?
2. What is the authoritative clock for partition boundaries in multi-region deployments?
3. Which compliance profiles require immutable retention locks at write time versus post-ingest sealing?
4. Should the first unified query interface be file-centric (metadata + paths) or record-centric (predicate pushdown)?
5. What minimum recovery point objective (RPO) is required for manifest/catalog data versus raw files?

---

## Configuration Examples

### Minimal Configuration (Development)

```json
{
  "Storage": {
    "NamingConvention": "BySymbol",
    "DatePartition": "Daily",
    "RetentionDays": 7,
    "Compress": false
  }
}
```

### Standard Configuration (Production)

```json
{
  "Storage": {
    "NamingConvention": "Hierarchical",
    "DatePartition": "Daily",
    "Compress": true,
    "CompressionCodec": "gzip",
    "RetentionDays": 90,
    "MaxTotalMegabytes": 102400,
    "Policies": {
      "Trade": {
        "Classification": "Critical",
        "WarmTierDays": 30,
        "ColdTierDays": 180
      }
    }
  }
}
```

### Enterprise Configuration (Compliance)

```json
{
  "Storage": {
    "NamingConvention": "Canonical",
    "DatePartition": "Daily",
    "Compress": true,
    "CompressionCodec": "zstd",
    "Tiering": {
      "Enabled": true,
      "Tiers": ["hot", "warm", "cold", "archive"]
    },
    "Archive": {
      "Enabled": true,
      "Worm": true,
      "Reason": "Regulatory",
      "MinRetentionYears": 7
    },
    "Catalog": {
      "Enabled": true,
      "SignManifests": true
    },
    "Reconciliation": {
      "Enabled": true,
      "Sources": ["alpaca", "ib"]
    }
  }
}
```

---

## Summary

This design provides a comprehensive framework for storage organization that supports **data collection and archival as the primary mission**, with analysis performed externally.

### Core Archival Capabilities

1. **Collection Excellence**: Reliable, gap-free data capture from multiple sources
2. **Archival Integrity**: Long-term storage with verification, checksums, and format preservation
3. **Export Flexibility**: Easy extraction in formats suitable for external analysis tools
4. **Storage Efficiency**: Optimal compression, tiering, and organization for archival workloads

### Full Feature Set

1. **Scales** from development to enterprise compliance requirements
2. **Optimizes** storage costs through intelligent tiering and compression
3. **Ensures** data integrity through checksums, validation, and reconciliation
4. **Supports** perpetual data retention for regulatory compliance
5. **Enables** flexible querying across multiple sources and time ranges
6. **Manages** capacity proactively through retention limits and forecasting
7. **Maintains** file health with automated checks, self-healing, and defragmentation
8. **Guarantees** data robustness through quality scoring and best-of-breed selection
9. **Discovers** data efficiently with multi-level indexes and faceted search
10. **Provides** actionable insights through rich metadata and automated recommendations
11. **Schedules** maintenance intelligently during off-hours to avoid impacting real-time collection
12. **Exports** data efficiently with tool-specific profiles for Python, R, QuantConnect, and databases
13. **Organizes** collection into discrete sessions for better tracking and verification

### Key Capabilities Matrix

| Capability | Description | Business Value |
|------------|-------------|----------------|
| **Archival Pipeline** | Write-ahead logging, crash-safe persistence | Zero data loss on failures |
| **Session Management** | Discrete collection sessions with reports | Organized, verifiable archives |
| **Export Architecture** | Tool-specific export profiles | Seamless external analysis |
| **File Maintenance** | Health checks, self-healing, compaction | Reduced manual ops, fewer outages |
| **Quality Scoring** | 6-dimension quality evaluation | Trust in data, better decisions |
| **Best-of-Breed** | Auto-select highest quality source | Always use best available data |
| **Search Infrastructure** | Indexes, faceted search, NL queries | Find any data in seconds |
| **Metadata & Lineage** | Full lifecycle tracking | Audit trail, reproducibility |
| **Automated Insights** | Proactive recommendations | Prevent issues before they occur |
| **Usage Analytics** | Access pattern tracking | Optimize for actual workloads |
| **Off-Hours Scheduling** | Trading-hours-aware maintenance | Zero impact on live data collection |

### Architecture Philosophy

The modular design allows incremental adoption—start with basic naming conventions and progressively add policies, tiering, quality management, scheduling, and advanced search as needs grow.

**Archival-First Approach**: While the system maintains flexibility for future integration with cloud storage, real-time streaming, and online databases, the current priority is building a robust, self-contained offline archive. This focus ensures:

- Data is always safely persisted before any other processing
- Archives are self-describing with embedded manifests and schemas
- Export to external analysis tools is optimized and well-documented
- All existing cloud/online storage features remain available for future use

---

**Version:** 2.1.3
**Last Updated:** 2026-08-05
**Focus:** Data Collection, Archival & External Analysis Export
**See Also:** [Meridian README](https://github.com/rodoHasArrived/Meridian/blob/main/README.md) | [Architecture Overview](overview.md) | [Configuration Guide](../HELP.md#configuration) | [ADR-002: Tiered Storage](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/adr/002-tiered-storage-architecture.md)
