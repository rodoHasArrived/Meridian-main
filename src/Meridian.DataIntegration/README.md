---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-DESIGN-DATA-INTEGRATION
path: src/Meridian.DataIntegration
status: active
owner_lane: Data Confidence and Validation
last_reviewed: 2026-11-20
---

# src/Meridian.DataIntegration

`GapAnalyzer.GetGapsForSymbolDate` reads retained intervals under the stream lock and orders them by start time. The date selects intervals starting on that UTC day. Distinct streams can overlap, and the estimated missed-event count uses the detector’s expected event rate.

Canonical statement CSV retains receipt reversal links and optional instrument/allocation metadata.
`CsvBrokerStatementService` appends `securityId`, `receiptAllocations`, `obligationKey` and
`projectedCashFlowId` to the existing ordered optional suffix after `marketValue` and `accruedInterest`.
It refuses conflicting allocation forms, duplicate identities/properties, invalid GUIDs and splits
that do not conserve the absolute source payment. Present metadata remains in the retained canonical
payload; absent fields are omitted from JSON so legacy retained row hashes remain unchanged.
Existing imports are not backfilled with inferred links. See
[receipt import evidence](../../docs/operators/reconciliation-operations.md).

QuickBooks import and bound verification serialize refreshes, retain complete generation-checked
rotations after caller cancellation, and refuse stale import success or failure updates after
operator credential replacement. Verification remains separate from journal posting authority.

CSV and IB Flex statement imports share SHA-256 byte computation while retaining uppercase row
checksums and duplicate identities. UTF-8 encoding, CSV row and unformatted XML element bytes,
source-file hash casing and null rejection retain their existing contracts; retained imports remain
discoverable under the same duplicate keys.

Direct CSV and IB Flex imports now require replayable source retention from their canonical store.
`JsonCanonicalStatementStore.SourceEvidence.cs` publishes the original bounded capture and exact
parser-input bytes by SHA-256 before publishing the import envelope. Identical bytes share one
immutable artifact; cross-process claims protect reuse. Reads verify retained hashes, and missing
or corrupt evidence refuses complete imports. Failed or cancelled capture can leave unreferenced
evidence but cannot publish a completed import. Legacy envelopes remain readable; their absent
replay bytes are never reconstructed from a mutable original path.
`CanonicalStatementSourceEvidenceTests` covers source removal, restart, concurrent duplicates,
interrupted retention and corrupted evidence. Canonical CSV also refuses quotes inside unquoted
fields and data after closing quotes instead of silently changing source identities.

`IProviderVerificationHistoryReader` projects existing verification audit events for an exact
tenant, connection, external account and environment. It exposes only recording time and pass/fail,
keeps the newest bounded observations in time order, and reports truncation. An unappended pending
audit or malformed log refuses the read; chart reads neither probe providers nor repair the vault.

`IProviderCredentialOwnershipMigration` moves a reviewed retained provider-wide record into an empty
owned scope within the encrypted vault publication boundary. Non-secret receipts support restart
retry and unrotated rollback; rotated generations refuse rollback. Transfers reset verification,
disable legacy fallback and update both recovery generations. Deferred audit appends use the existing
publication-proof journal. Separate legacy OAuth tokens block this bounded migration. See
[migration and rollback](../../docs/operators/provider-credentials.md#reviewed-migration-and-rollback).
Receipt retries repair recovery storage from the current encrypted generation without replaying the
transfer or restoring an earlier secret. Before discarding a backup, recovery restores a readable
primary so a refused publication cannot erase the only good copy. Operator replacement under an active
migration receipt sanitizes both generations, preserving rollback refusal after primary corruption.
`ProviderCredentialMigrationRecoveryTests` exercises these interrupted and refused publication states.

Normalized ETL extracts apply `FromDateUtc` and `ToDateUtc` as inclusive UTC calendar
dates to each stored event, including mixed-date and undated-file layouts. Gzip inputs
remain gzip outputs. A bounded extract rejects records without a valid timestamp rather
than copying evidence outside the requested range; unbounded extracts preserve the source bytes.
Extracts and local directory deliveries are staged before guarded replacement, so narrower retries
remove stale files and failed copies retain the previous output. Source/destination overlap is rejected;
replacing an existing local extract requires `OverwriteIfExists`.

## External GL providers

`QuickBooksOnlinePostingProvider` creates and queries journals through the provider-neutral
posting contract. It uses the exact tenant-owned vault connection, a stable Intuit request ID,
and a searchable journal number. Receipt reconciliation verifies line markers, accounts,
dimensions and amounts from the provider. The initial lane covers US single-currency USD realms.
See the [operator workflow](../../docs/operators/external-gl-providers.md#post-meridian-journals-to-quickbooks-online).
Provider evidence is synthetic-verified and live-untested.

`AccountingSystem/XeroAccountingProvider.cs` and `NetSuiteAccountingProvider.cs`
import credentialed read-only evidence through `CredentialedAccountingProvider`.
The shared base serializes token rotation, persists rotated refresh tokens in the
provider vault with a complete snapshot in both recovery generations, and sanitizes transport failures.
Environment credentials migrate together on rotation; cancellation after receiving a replacement
cannot discard it. Provider adapters own scope,
pagination, strict mapping, and controlled export validation. They never post
journals. Imports reject unbalanced or malformed trial balances. Export review lines
retain gross debit/credit account totals. NetSuite standard date-based trial balances
normalize calendar-year income-statement balances and carry prior-year net income
into the provider-identified system retained-earnings account, preserving direct
postings. Both journal and balance reads exclude period-end journals; ambiguous
system account identity fails closed. See [External GL Providers](../../docs/operators/external-gl-providers.md)
for supported scope, permissions, failure recovery and human review evidence.
The NetSuite chart filters direct subsidiary assignments and inherited assignments with
Include Children, using a validated ancestor chain. Unnumbered accounts have stable
provider-prefixed internal-ID codes. Both providers retain an explicit balance basis:
NetSuite uses the calendar year; Xero uses the organisation's financial year and system
retained-earnings identity. The requested journal period remains independent.
Xero payroll wage and superannuation expense types participate in that income-year
roll-forward. HTTP timeouts are sanitized provider failures and update verification
status; cancellation requested by the caller remains cancellation.
Xero GET reads honor valid `Retry-After` delays up to two minutes, with at most three
retries of the same cursor. Token exchanges are never retried automatically. The
connection lifecycle owns verification-result persistence and the operator audit
identity; imports persist their own result. Export validation requires currently
verified credentials, so credential replacement blocks review until verification succeeds.
Vault status honors the pending verification marker even when an earlier success
timestamp is retained for audit history.
Conditional token saves compare the complete expected connection while holding the
vault writer lock and return a new opaque credential generation. Import and lifecycle
verification results must still match that generation when persisted. A concurrent
operator replacement is preserved and the stale operation cannot verify it.
Retained Xero, NetSuite and QuickBooks connections bind verification to a store scoped by
tenant, connection, external account and environment. Token rotation conditionally replaces
only that connection and retains its replacement in recovery storage. QuickBooks verification
reads the selected company identity after token exchange; the lifecycle records the result
once with the requesting operator and current credential generation.

## OAuth token ownership

`IOAuthTokenVault` stores refreshable tokens in the same encrypted vault as provider credentials.
Mutations hold the shared writer lock and update only the named provider token; readers open a stable
published generation without requiring a writable lock. Scoped and unscoped OAuth saves mirror the replacement token to the backup before success,
because remote rotation can invalidate the previous refresh token immediately. Backup-write failures
are reported; the retained replacement can be saved again without another remote rotation.
Durable markers and sanitized recovery generations prevent deletion reversal;
empty or missing primaries recover from the retained backup. Both audit surfaces append under the vault
lock without copying accumulated history. Before appending, an incomplete final record is durably retained
in a uniquely named `.partial-*` file, preserving every newline-terminated record in the original log.
Every provider-credential and OAuth mutation journals its audit record to
`provider-credentials.audit.pending.jsonl` (atomic whole-file write, never secrets) in two phases: an
`intent` line before the vault write, rewritten as `committed` after it, and removed only after the
audit append is durable. An audit failure after the vault committed is therefore no longer ambiguous:
the committed journal line is the marker, the next mutation and `ReplayPendingAuditAsync` (run at host
start) append the owed records with a `replayedAt` stamp, and status reports `auditPending`. An
`intent` still journaled after a crash is never taken as proof: replay verifies it against the vault
(saved credential generation present, deleted key absent, verification timestamp recorded, OAuth key
present or absent) and appends it only when the vault proves the mutation landed, discarding it with
a warning otherwise; a vault write that throws removes its intent again. Every mutation stamps the vault with its
own operation id as the publication marker, and an intent is proven only when the vault carries that
marker and the kind-specific state matches: a pre-existing absence or an older token never proves an
intent whose write did not land. The vault also retains publication receipts for every journaled
record still owed, carried forward only when the vault already held them, so a later mutation cannot
erase the proof an earlier deferred intent needs while the audit log stays unavailable. An OAuth save intent additionally carries a SHA-256 digest of the
replacement token (never the token), so an older token under the same key cannot prove a rotation. Once the primary vault generation is published the
mutation is committed even if the recovery-generation write or a journal write fails: such failures
keep the record journaled as owed and surface only through the deferred contract, never as a failed
mutation. Each journaled record carries
a stable `operationId`, so a replay after a crash between the audit append and the journal cleanup
recognises the record already in the log and does not append it twice. A journal line that is not a
structurally valid entry is moved to `provider-credentials.audit.pending.jsonl.rejected` for review and
never appended; the start-up replay logs and continues on any failure rather than refusing the host. Provider-credential saves, deletes and verification records return
success in that case; OAuth token saves throw `ProviderCredentialAuditDeferredException` (an
`IOException` with `VaultCommitted`) because their callers reconcile a running cache. A journal write
failure refuses the mutation before the vault is touched. The service never writes plaintext OAuth JSON.
Scoped readers use the same stable generation path, including backup recovery, without acquiring a
writer lock or creating storage for an absent vault. Scoped deletion sanitizes recovery generations
while retaining other owners and unassigned records. Scoped audit appends retain tenant, connection,
external account and environment through incomplete-tail recovery.
The non-Windows local key file is reachable only outside the ADR-019 production envelope: production
postures now fail closed off Windows in `ProductionServiceRegistrationPolicy`, so the key file is a
documented scope-out, not a production path. This does not certify PRD-002.

`IScopedOAuthTokenVault` isolates tokens by the same four ownership dimensions as provider secrets.
Scoped token records retain and validate their provider and ownership context; legacy token enumeration
cannot return scoped tokens. The vault never claims or erases an unassigned legacy OAuth sidecar or
interrupted `.migrated` artifact. Callers must supply authorized scope. No production caller uses the
OAuth token vault today; the token records, ownership transfer and ADR-023 rules remain in place.

## Credential migration recovery

Provider credential descriptors and telemetry aggregation use the shared ProviderSdk family
identity map (`ibkr`, `nasdaq`, and explicit legacy aliases). Existing encrypted vault records and
legacy-import markers normalize in memory when read; a subsequent normal mutation persists the
canonical keys under the existing writer lock. Alias collisions retain the newest whole saved
record, preserving verification metadata without mixing credentials from separate generations.
The IB Flex credential resource keeps its independent `ib-flex` identity. Scoped legacy provider
aliases validate their persisted provider/scope key and retained account/environment before re-keying
to the canonical provider. The ownership hash is rebuilt using all retained dimensions; aliases can
coalesce only inside that same ownership scope. Malformed or absent scope metadata fails closed.
Read-only migration preserves credential generation and verification evidence; the next mutation
persists the canonical key while retaining all other owners.

Deletion replaces the recovery generation with the sanitized vault. Mutations share a bounded, cancellable file lock across store instances. Readers open one immutable published generation without a writable lock, including on read-only secret volumes; primary and backup generations are both replaced atomically.

Plaintext credential files from earlier releases (`provider-credentials.json`, `.mdc/oauth_tokens.json`
and interrupted `.migrated` snapshots) are no longer imported or erased by provider setup or OAuth
callers. Provider setup calls `RetainedCredentialFileAccess` for `provider-credentials.json` and its
snapshot: it only restricts their Unix permissions to the owner and refuses a failed or unverified
change. Nothing restricts `.mdc/oauth_tokens.json`, so check its permissions by hand. Operators re-enter those credentials through the vault and
remove the retained files manually.

## Purpose

`IScopedProviderCredentialStore` binds provider secrets to explicit tenant, connection, external
account and environment identities. Scoped operations use independent encrypted records, validate
persisted scope, and never fall back to provider-wide or process-environment credentials. Rotation,
verification and deletion operate on one scope; audit entries retain the corresponding scope.
Scoped verification requires the nonblank generation of the credential actually tested. Missing
or stale generations refuse without changing vault bytes or audit history, so a delayed success
or failure cannot verify or invalidate a replacement credential. Scoped rotation retains its
replacement in recovery storage and requires fresh verification; legacy provider verification
does not create or verify an owned record.
The provider-only API remains a legacy compatibility surface. Runtime consumer and OAuth routing
must be migrated to trusted scoped context before PRD-002 can claim end-to-end isolation.

A vault that holds any scoped provider record or scoped OAuth token is written as format version 2
with a `+scoped-v2` protection tag. Releases that predate scoped ownership ignore the envelope
version and would otherwise rewrite the vault without `Scope` or scoped OAuth records. They reject
the new tag as unreadable instead, so after a rollback they fail closed rather than taking scoped
credentials offline. Every surviving generation carries the tag: the previous generation is
re-protected when it becomes the backup, and a legacy backup left by a missing or corrupt primary
is upgraded before the scoped primary is published. Removing the last scoped record restores the
version 1 format. Readers refuse envelope versions newer than they understand.

ETL runs acquire a unique execution lease before admission. Staging, audit/reject writes, and
event publication use guarded actions; flush, catalog/export commit, checkpoint, source cleanup,
and successful terminalization share one guarded commit stage. Parsing may wait outside that
stage, allowing a live runner to lose its lease without publishing when it resumes. Failure
terminalization also requires ownership; a stale caller returns an explicitly unretained failure
receipt without replacing shared job state. See [ETL execution ownership](../../docs/engineering/etl-execution-ownership.md).

Physical bounded-context module project for provider, ingestion, canonicalization, validation,
source evidence, and publish-data ownership conformance.

## Layer responsibility

This module belongs to the Design Module layer. Keep changes within that ownership boundary and update the registry if the boundary changes.

## Key folders and files

- `src/Meridian.DataIntegration` - registered source module root.
- `Credentials/ProviderCredentialCatalog.cs` - canonical provider credential descriptors, field mappings, environment normalization, and credential-source projection.
- `Credentials/ProviderSetupHandlers.cs` - provider setup handler contracts, default handler registry, and provider-specific setup policy for accepted fields, environments, warnings, routing mode, verification support, and binding enablement.
- `Credentials/ICredentialStore.cs` - provider-neutral credential-store contract, credential metadata, validation result, and common credential extension helpers.
- `Credentials/IProviderCredentialStore.cs` - provider-neutral encrypted credential store contract and mutation/read result models.
- `Credentials/FileProviderCredentialStore.cs` - local encrypted provider credential vault with audit metadata, verification status, and environment fallback handling.
- `Credentials/CredentialStatus.cs` - provider credential status, test-result, cached-status, and expiration-warning records.
- `Credentials/OAuthToken.cs` - provider-neutral OAuth token, provider config, and token-refresh result records.
- `Etl/EtlAbstractions.cs`, `Etl/EtlServices.cs`, `Etl/EtlExportService.cs`, and
  `Etl/EtlNormalizationService.cs` - ETL job-service/orchestrator behavior, ingestion-job and
  event-pipeline ports, export-service contracts, export implementation, normalization outcome,
  run-result, export-result, partner schema registry, and partner-record normalization services
  used by Application adapters.
- `Canonicalization/` - provider event canonicalization contract, default event canonicalizer,
  canonicalizing publisher decorator, Security Master id lookup seam, condition-code mapper,
  venue-to-MIC mapper, and canonicalization parity metrics used by ingestion, ETL, pipeline, and
  workstation status surfaces.
- `AccountingSystem/Fixtures/FixtureAccountingProviders.cs` - read-only Xero and NetSuite fixture GL evidence providers for import-first mapping and workstation validation.
- `AccountingSystem/QuickBooks/QuickBooksFixtureAccountingProvider.cs` - read-only QuickBooks fixture GL evidence provider for contract and workstation validation.
- `AccountingSystem/QuickBooks/QuickBooksOnlineAccountingProvider.cs` - read-only QuickBooks Online accounting-system adapter, token refresh, connection verification, company evidence import, and DTO projection.
- `AccountingSystem/QuickBooks/QuickBooksOnlineProviderCredentialConnectionStore.cs` - QuickBooks Online connection metadata, refresh-token, and verification-state adapter backed by the provider credential vault.
- `Filters/MarketEventFilter.cs` - provider-ingestion market-event filter for symbol,
  event-type, and processing-tier matching.
- `Historical/HistoricalDataQueryService.cs` - JSONL-backed historical market-data query and
  OHLCV bar aggregation service used by CLI, diagnostics, simulation, and shared-data access
  adapters. File-date filtering and date-range discovery inspect paths relative to the configured
  data root, so dated workspace or backup directories cannot replace the data's own session date.
  A symbol must be a single path component: path separators, a colon, `.`/`..` and wildcards are
  refused before any file discovery, and a discovered file that resolves outside the data root or
  is reached through a symbolic link below it is refused. The configured root itself may be a link.
  File read failures return `Success=false` with relative source paths in `FileFailures`;
  `IsPartial` identifies recovered records/bars that are incomplete. Caller cancellation propagates
  during the only or final source file as well as between files. `Skip` and `Limit` count matching
  records over all files. `HasMore` is false only when no records follow the page: a page that becomes
  full at the end of a file reports true without opening the files after it, so the next page can be
  empty. Files are read in order of path. When one fails partway, the records before that point are
  returned and counted, with `Success=false`. Without a `Limit` every record is returned, so the HTTP
  endpoint always sets one.
- `Historical/HistoricalDataQueryService.Bars.cs`, `HistoricalTradeFile.cs`,
  `HistoricalTradeLineReader.cs`, `HistoricalMinuteBars.cs` and `HistoricalMinuteBarCache.cs` - bar
  aggregation. Each file is read into one-minute bars, and every interval is built from those. Files that
  the storage layout names for another event type are not opened. If a file's minutes cannot give exactly
  the bars that single trades give (a rounded or overflowing sum, or one source in two letter cases), that
  file's trades are read and added one by one, on every request. The other files keep using minutes.
  With `HistoricalBarsQuery.ForDisplay`, minutes of closed files are kept in memory, up to 1/64 of the
  memory the process may use, but at least 64 MiB and at most 256 MiB. The least recently used file is
  dropped first, but never for another file of the same request, so a range that does not fit still
  reuses the part that does. Requests that wait for the same file share one read, even a failed one. A
  closed file is dated before today (UTC) and has not changed for five minutes. An entry is used only
  while the file's length, last-write time, change time and file ID are the same
  (`HistoricalFileStamp.cs`). The change time is what notices a same-length replacement whose last-write
  time was put back. macOS and some network volumes report none, so nothing is kept there. This is
  evidence about metadata, not content, so backtests, accounting and valuation must leave `ForDisplay`
  off. It is off by default, and only the chart endpoint sets it.
- `Monitoring/BadTickFilter.cs`, `Monitoring/TickSizeValidator.cs`,
  `Monitoring/TimestampMonotonicityChecker.cs`, `Monitoring/ValidationMetrics.cs`,
  `Monitoring/ClockSkewEstimator.cs`, `Monitoring/SpreadMonitor.cs`,
  `Monitoring/DataLossAccounting.cs`, `Monitoring/SchemaValidationService.cs`,
  `Monitoring/ProviderLatencyService.cs`, `Monitoring/ProviderMetricsStatus.cs`,
  `Monitoring/ConnectionHealthMonitor.cs`, `Monitoring/ConnectionHealthRegistry.cs` (process-wide
  hand-off of the streaming collector's monitor to the API host), `Monitoring/ConnectionStatusWebhook.cs`,
  `Monitoring/ProviderDegradationScorer.cs`,
  `Monitoring/ProviderDegradationConfig.cs`, and
  `Monitoring/ProviderDegradationCalibration.cs` - provider data-quality validation filters,
  clock-skew estimation, spread monitoring, pipeline data-loss accounting, stored market-event
  schema compatibility checks, connection health, connection-status notification, latency
  histograms, provider metrics snapshots, degradation scoring, degradation-scoring
  configuration, calibration datasets/snapshots/governance, and F# validation-stage counters used
  by ingestion, routing, diagnostics, and Application/UI adapters.
- `Monitoring/DataQuality/` - provider data-quality analyzers, freshness SLA monitor, quality
  report generator, gap/sequence/anomaly/completeness/latency trackers, cross-provider
  trade/quote discrepancy comparison, and liquidity-aware quality thresholds used by ingestion,
  backfill remediation, health, and shared endpoint adapters.
- `Testing/DepthBufferSelfTests.cs` and `Testing/SampleDataGenerator.cs` - built-in
  depth-buffer integrity self-tests and deterministic sample market-event generation used by
  Application diagnostics adapters.

Freshness monitoring uses receipt time from the composed live publisher and emits a snapshot on
its check timer, including during silent feeds and closed market sessions. Application composition
exports these snapshots to Prometheus. Historical backfill and heartbeats do not refresh live price
evidence. Enabled configured subscriptions receive one threshold of startup grace (starting no
earlier than the current UTC market open); a missing first event then violates the SLA. Managed
scope synchronization preserves retained symbols and rejects late events for removed subscriptions.
The monitor accepts a `TimeProvider` so ingress-to-alert recovery and UTC market hours can be
verified without wall-clock waits.

## Important workflows

Canonical US equity venue attribution uses the retained exchange reference when available.
FINRA reports and unresolved numeric IDs have no inferred execution MIC. A BBO has a single
execution venue only when its reported sides agree. The Polygon rows in `config/venue-mapping.json`
cover legacy numeric identities.

Use this README to understand the module before editing source files. Update the registry when validation, roadmap links, diagrams, or ownership changes.

Connection-health ping cancellation and linked-token disposal execute outside the operation-state
lock, so provider callbacks and completion cleanup can re-enter the monitor without deadlocking.
Cleanup requested during cancellation is deferred until the active cancellation calls return;
shutdown still cancels scans and observes late faults from non-cooperative pings.

Accounting-system integration lives in this module. The adapter family imports chart-of-accounts,
journal-entry, and trial-balance evidence as read-only reconciliation input through
`IAccountingSystemProvider`. QuickBooks Online refreshes OAuth access tokens through the server-side
QuickBooks client seam, records connection verification posture, and maps provider-vault
credentials into the QuickBooks connection store. Xero and NetSuite also have credentialed
read-only adapters registered alongside their fixtures. QuickBooks, Xero, and NetSuite fixture providers
publish deterministic read-only import evidence for mapping, reconciliation, browser, and WPF
validation. Posting/export to an external GL remains disabled; UI Shared registers the Data
Integration providers and connection store but does not own transport, credential persistence
mapping, or import mapping.

Provider setup handler contracts, the default provider setup registry, provider credential catalog, credential-store contracts, vault, status, and OAuth record ownership also lives in this module. Application and UI layers may orchestrate setup, testing, token refresh, and endpoint projection, but provider credential descriptors, encrypted local storage, validation metadata, verification metadata, expiration policy records, OAuth token records, and provider-environment normalization must stay behind the `Meridian.DataIntegration.Credentials` seam. Saved provider secrets are written to the encrypted local vault with rotation metadata and verification-required state; environment fallback is for Development/Test or explicit migration override only and is disabled for packaged/customer builds.
`ProviderCredentialCatalog` owns value-free provider credential metadata, while `IProviderSetupHandler` implementations own provider-specific setup behavior such as accepted setup fields, environment options, default routing mode, verification support, setup warnings, and whether newly seeded bindings are enabled immediately or wait for verification. Do not move stored credential values or environment variable contents into either metadata projection.

Market-event filtering and provider-depth-buffer self-tests live in this module because they
validate and route provider-ingested event streams before higher-level application orchestration.
Application CLI commands may invoke the self-test runner, but Data Integration owns the filter and
depth-buffer validation behavior. Sample market-event generation also lives here so development
fixtures and diagnostics use the provider/data-ingestion module instead of Application-local data
fabrication.

ETL service/export contracts, job service/orchestrator behavior, ingestion-job and event-pipeline
ports, result records, partner schema registry, and partner-record normalization live in this
module. The job-definition store and SFTP publisher port contracts live in
`Meridian.Contracts.Etl`, and the local JSON-backed job-definition store implementation lives in
`Meridian.Storage.Etl`. Application supplies adapters over its concrete ingestion-job lifecycle
and event-pipeline publisher so this module can own ETL orchestration without depending on the
layer-oriented Application project.
`EtlRunResult` composes the shared verified terminal outcome. A required export that returns
`Success=false` transitions the ingestion job to `Failed`, retains source data and audit evidence,
and returns repair/retry guidance. Only an explicitly configured fail-open round-trip delivery may
return `CompletedWithWarnings`; it still retains the source and names the incomplete optional
delivery. Catalog failure and exceptions cannot fall through to a completed state.
Definition/job lookup, admission, start-audit, checkpoint, and source-list failures are also
terminalized into validated receipts. A secondary failure while retaining failed state or audit
evidence is surfaced in the returned issues and recovery guidance instead of suppressing the
primary receipt.

Canonicalization contracts, the default event canonicalizer, the canonicalizing publisher
decorator, provider condition-code mapping, venue normalization, Security Master id lookup seam,
and parity metrics also live in this module. Application composes the Data Integration-owned
decorator with its concrete event pipeline and dead-letter/quarantine implementation, while the
quarantine sink port lives in Domain so canonicalization does not depend on Application-local
pipeline storage.

Historical market-data JSONL query and OHLCV aggregation behavior lives in this module. Application
commands, execution simulation, diagnostics registration, UI endpoints, and fund-structure shared
data access consume `Meridian.DataIntegration.Historical.HistoricalDataQueryService` instead of
owning file-backed historical-data query logic.

`DataQualityReportGenerator` exports daily and weekly reports as JSON, CSV, HTML, or Markdown; CSV
text cells use the Storage `SpreadsheetFormulaGuard` and HTML text values are HTML-encoded.

`ProviderDiscrepancyHistory` saves differences between live providers to
`{DataRoot}/_quality/provider-discrepancies/{UTC date}.ndjson`. About once a minute it writes one row
per symbol, provider pair and field with a count and the largest difference; a crash can lose the
last minute. Files are deleted after 30 days (`DiscrepancyHistoryDays`). They must not be named `.jsonl`: universe discovery, gap
analysis and exports read every such file below the data root as market data.

Provider data-quality validators, analyzers, freshness SLA monitoring, report generation,
clock-skew estimation, spread monitoring, pipeline data-loss accounting, stored market-event schema
compatibility checks, and validation-stage counters live in this module. Connection-health
monitoring and connection-status notification over the Contracts-owned monitoring webhook sink,
provider latency histograms, provider metrics snapshot contracts, provider degradation
scoring/config, and provider calibration datasets/snapshots also live here so routing,
diagnostics, browser, and desktop surfaces consume a single provider-trust model.
Calibration snapshot persistence validates every identity-bearing path segment, refuses symbolic
link or reparse-point escapes from the configured root, and selects only timestamped calibration
snapshot artifacts when resolving the latest snapshot; governance decision JSON cannot be
misread as calibration evidence.
Provider health, latency, and degradation scoring normalize provider names for lookup and scoring
so case or whitespace variants cannot split trust signals for the same upstream provider.
Provider degradation score discovery includes providers observed only through latency histograms, so
health rankings do not omit secondary providers before a connection or error tracker is registered.
For request-only providers that have no streaming connection health signal, degradation scoring
rebalances across the available latency and error-rate evidence so severe historical-provider
failures are still routable instead of being capped below the global degradation threshold.
`CrossProviderComparisonService` emits trade price/volume and quote bid/ask discrepancy signals
for provider-trust consumers. Thresholds come from the user-editable `CrossProviderTolerancePolicy`,
resolved per symbol through `CrossProviderToleranceResolver` and replaceable at runtime with
`UpdatePolicy`. Historical previews use the same symbol registry lookup, and unresolved symbols
use base thresholds. Each live discrepancy retains the resolved class and thresholds used to
classify it. Informational volume discrepancies are recorded with `IsInformational` and excluded
from alert statistics. Application pipeline, backfill remediation, Prometheus, health,
daily-summary, and UI Shared endpoint adapters consume `Meridian.DataIntegration.Monitoring` and
`Meridian.DataIntegration.Monitoring.DataQuality` instead of keeping provider trust primitives in
the application layer.
Sequence tracking normalizes symbol, event-type, and provider identity while keeping provider
streams independent; its statistics distinguish retained records from lifetime detections without
changing the legacy retained `TotalErrors` meaning. Timestamp-monotonicity resets use generation
isolation and form a callback-publication barrier, including when a subscriber resets reentrantly.

## Diagrams

`DIA-ASSURANCE-LOOP`

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-DESIGN-DATA-INTEGRATION -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-001` | Provider trust gate and data confidence baseline |
| `W5-ACCT-001` | Accounting records and operational evidence |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-DESIGN-DATA-INTEGRATION -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.DataIntegration/Meridian.DataIntegration.csproj /m:1 /nr:false /p:EnableWindowsTargeting=true /p:UseSharedCompilation=false --no-restore
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~AccountingSystemIntegrationServiceTests|FullyQualifiedName~ProviderConnectionEndpointsTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~QuickBooksOnlineProviderCredentialConnectionStoreTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~OAuthTokenTests|FullyQualifiedName~CredentialStatusTests|FullyQualifiedName~CredentialTestingServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ProviderCredentialStoreTests|FullyQualifiedName~ProviderConnectionEndpointsTests|FullyQualifiedName~CredentialCompatibilityEndpointsTests|FullyQualifiedName~ProviderReadinessEndpointTests|FullyQualifiedName~ProviderRoutingEndpointsTests|FullyQualifiedName~ProviderFactoryCredentialContextTests|FullyQualifiedName~AlpacaBrokerageConnectionServiceTests|FullyQualifiedName~PlaidWorkstationServiceTests|FullyQualifiedName~BrokerageConnectionEndpointsTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~MarketEventFilterTests|FullyQualifiedName~SelfTestCommandTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~CredentialStoreExtensionsTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~EtlExportServiceTests|FullyQualifiedName~EtlNormalizationServiceTests|FullyQualifiedName~EtlJobOrchestratorTests|FullyQualifiedName~EtlJobDefinitionStoreTests|FullyQualifiedName~EtlCommandsTests|FullyQualifiedName~CsvPartnerFileParserTests" --logger "console;verbosity=normal" /m:1 /nr:false /p:EnableWindowsTargeting=true /p:UseSharedCompilation=false --no-restore
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ConditionCodeMapperTests|FullyQualifiedName~VenueMicMapperTests|FullyQualifiedName~EventCanonicalizerTests|FullyQualifiedName~CanonicalizingPublisherTests|FullyQualifiedName~CanonicalizationGoldenFixtureTests|FullyQualifiedName~CanonicalizationFixtureDriftTests" --logger "console;verbosity=normal" /m:1 /nr:false /p:EnableWindowsTargeting=true /p:UseSharedCompilation=false --no-restore
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~EtlNormalizationServiceTests|FullyQualifiedName~EtlJobOrchestratorTests|FullyQualifiedName~PipelineFeatureRegistrationTests" --logger "console;verbosity=normal" /m:1 /nr:false /p:EnableWindowsTargeting=true /p:UseSharedCompilation=false --no-restore
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~HistoricalDataQueryServiceTests|FullyQualifiedName~HistoricalDataQueryServiceBarsTests|FullyQualifiedName~ExecutionSimulationOrchestratorTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~BadTickFilterTests|FullyQualifiedName~TickSizeValidatorTests|FullyQualifiedName~FSharpEventValidatorTests|FullyQualifiedName~ProviderLatencyServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ClockSkewEstimatorTests|FullyQualifiedName~SpreadMonitorTests|FullyQualifiedName~DataLossAccountingTests|FullyQualifiedName~SchemaValidationServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ProviderDegradationScorerTests|FullyQualifiedName~ProviderDegradationCalibrationTests|FullyQualifiedName~StreamingFailoverServiceTests|FullyQualifiedName~FailoverAwareMarketDataClientTests|FullyQualifiedName~StreamingFailoverServiceResilienceTests|FullyQualifiedName~FailoverEndpointTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~DataFreshnessSlaMonitorTests|FullyQualifiedName~DataFreshnessSlaMonitorMarketHoursTests|FullyQualifiedName~SlaStatusSnapshotTests|FullyQualifiedName~LiquidityProfileTests|FullyQualifiedName~PriceContinuityCheckerTests|FullyQualifiedName~GapAnalyzerTests|FullyQualifiedName~SequenceErrorTrackerTests|FullyQualifiedName~TimestampMonotonicityCheckerTests|FullyQualifiedName~CompletenessScoreCalculatorTests|FullyQualifiedName~AnomalyDetectorTests|FullyQualifiedName~DataQualityMonitoringServiceTests|FullyQualifiedName~LatencyHistogramTests|FullyQualifiedName~CrossProviderComparisonServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.FundStructure.Tests/Meridian.FundStructure.Tests.csproj --filter "FullyQualifiedName~GovernanceSharedDataAccessServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

### API and contract notes

The QuickBooks adapter implements `IAccountingSystemProvider`, `IAccountingSystemConnectionMetadataProvider`, and `IAccountingSystemConnectionVerifier` from `Meridian.ProviderSdk.AccountingSystem`. Accounting-system DTOs remain in `Meridian.Contracts.AccountingSystem`.

### Migration and archive notes

`QuickBooksFixtureAccountingProvider`, `QuickBooksOnlineAccountingProvider`, `IQuickBooksOnlineConnectionStore`, `IQuickBooksOnlineClient`, `QuickBooksOnlineHttpClient`, and QuickBooks evidence records moved from `src/Meridian.Infrastructure/Adapters/QuickBooks` into this module. Infrastructure no longer owns QuickBooks accounting-system transport.

`QuickBooksOnlineProviderCredentialConnectionStore` moved from `src/Meridian.Ui.Shared/Services` into this module. UI Shared keeps only endpoint and service-collection registration for the Data Integration-owned QuickBooks connection adapter.

`ProviderCredentialCatalog`, `ICredentialStore`, `IProviderCredentialStore`, `FileProviderCredentialStore`, `CredentialStatus`, and `OAuthToken` moved from Application credential/config folders into this module. Application keeps credential testing, OAuth refresh, legacy resolver/composition, and provider setup orchestration as consumers of the Data Integration credential seam.

`MarketEventFilter`, `DepthBufferSelfTests`, and `SampleDataGenerator` moved from
`src/Meridian.Application` into this module. Application keeps the `--selftest` command and
diagnostics registration as adapters that invoke the Data Integration-owned testing helpers.

`IEtlJobService`, `IEtlExportService`, `IEtlIngestionJobCoordinator`, `IEtlEventPipeline`,
`NormalizationOutcome`, `EtlRunResult`, `EtlExportResult`, `PartnerSchemaRegistry`,
`EtlJobOrchestrator`, `EtlJobService`, `EtlNormalizationService`, and `EtlExportService` moved
from Application ETL abstractions/implementations into this module and now use the
`Meridian.DataIntegration.Etl` namespace. `IEtlJobDefinitionStore` and `ISftpFilePublisher` moved
to `Meridian.Contracts.Etl`, and the local JSON-backed `EtlJobDefinitionStore` moved to
`Meridian.Storage.Etl`. Application now keeps composition and concrete runtime adapters for its
ingestion-job lifecycle and event pipeline while Data Integration owns ETL job orchestration. ETL job orchestration passes the persisted partner schema id into the parser so CSV, XLSX, local, and SFTP ingestion share the same mapped normalization boundary.

`IEventCanonicalizer`, `EventCanonicalizer`, `ICanonicalSecurityIdLookup`,
`ConditionCodeMapper`, `VenueMicMapper`, `ICanonicalizationMetrics`,
`DefaultCanonicalizationMetrics`, `CanonicalizingPublisher`, and canonicalization snapshot/parity
records moved from Application into this module. Application keeps the Security Master seed
implementation plus concrete event-pipeline and dead-letter/quarantine wiring that consumes the
Data Integration decorator and Domain quarantine sink port.

`HistoricalDataQueryService` moved from `src/Meridian.Application/Services` into this module.
Application keeps CLI command, diagnostics, execution-simulation, and composition adapters that
consume the Data Integration historical query seam.

`BadTickFilter`, `TickSizeValidator`, `TimestampMonotonicityChecker`, and `ValidationMetrics`
moved from `src/Meridian.Application/Monitoring` into this module. Application keeps pipeline and
Prometheus adapters that consume the Data Integration-owned provider validation evidence.

`AnomalyDetector`, `CompletenessScoreCalculator`, `CrossProviderComparisonService`,
`DataFreshnessSlaMonitor`, `DataQualityMonitoringService`, `DataQualityReportGenerator`,
`GapAnalyzer`, `LatencyHistogram`, `LiquidityProfileProvider`, `PriceContinuityChecker`,
`SequenceErrorTracker`, data-quality models, and quality-analyzer contracts moved from
`src/Meridian.Application/Monitoring/DataQuality` into this module. Application and UI Shared keep
composition, remediation, health, and endpoint adapters that consume these Data Integration-owned
quality services.

`ProviderLatencyService`, provider latency summary records, `ProviderMetricsStatus`, and
`ProviderMetrics` moved from `src/Meridian.Application/Monitoring` into this module. Application
keeps status endpoint handlers and composition adapters that consume the Data Integration-owned
provider telemetry models.

`ConnectionHealthMonitor`, connection-health config/snapshot/status records,
`ConnectionStatusWebhook`, connection notification configuration records,
`ProviderDegradationScorer`, degradation score/event/reason records, and provider degradation
delta helpers moved from `src/Meridian.Application/Monitoring` into this module. Application keeps
status server, diagnostics, startup, daily-summary delivery, and endpoint adapters that consume the
Data Integration-owned provider health, notification, and degradation scoring models.

`ProviderDegradationConfig`, provider incident calibration datasets/windows, kernel calibration
snapshots/policies, promotion gate decisions, governance workflow service, and calibration report
writer moved from `src/Meridian.Application/Monitoring` into this module. Application keeps the
provider calibration command adapter and endpoint composition that consume the Data
Integration-owned degradation calibration model.

`ClockSkewEstimator`, `SpreadMonitor`, `DataLossAccounting`, clock-skew snapshots, spread alert and
statistics records, and provider data-loss reconciliation records moved from
`src/Meridian.Application/Monitoring` into this module. Application keeps only adapters that
consume Data Integration-owned provider data-quality evidence.

`SchemaValidationService`, schema validation options/results, startup schema compatibility result
records, and schema incompatibility records moved from `src/Meridian.Application/Monitoring` into
this module. Application keeps the CLI and startup validation adapters that invoke the Data
Integration-owned schema compatibility service.

## Change rules

Preserve the module boundary declared in `docs/source/data/source-modules.yml` and update the nearest docs when behavior or workflow semantics change.

## Related docs

- `docs/source/README.md`
- `docs/source/generated/source-module-index.md`
- `docs/architecture/module-map.md`

## Reconciliation adapter ownership

`Reconciliation/` owns canonical statement import, IB Flex parsing, case and durability adapters.
FinancialOperations consumes these adapters without referencing the market-data Infrastructure
assembly. Existing financial and tenant authority checks remain in their domain owners.

The immutable statement match artifact retains the executed tolerance policy, the per-break match
evidence, and the exact operands of accepted match groups. The recovery checkpoint binds these
fields through the artifact hash. Legacy artifacts preserve their original byte shape when these
fields are absent. Recovery adopts a verified older artifact as written.
Match artifacts, casework commit envelopes and completion markers are acknowledged only after a
strict directory sync, which also runs when an earlier identical record is returned, so a retry
confirms an interrupted publication. Statement source evidence is synced the same way before its
import is published. The create-once import and recovery-checkpoint claims stay best effort: a retry
would report them as duplicates. `FileProviderCredentialStore` strictly syncs its audit journal
before each vault write; audit appends and post-commit journal updates stay best effort.
