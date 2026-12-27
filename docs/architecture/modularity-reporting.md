# Report production and delivery

**Owner** Workstation Shell and UX · **Reviewed** 2026-12-26

W4 and W5 keep two distinct paths. Start with the [phase baseline](modularity-baseline.md)
when checking an older consumer.

## Choose a rendering path

| Consumer | Authority and entry point | Output |
| --- | --- | --- |
| Certified run | `ReportingArtifactDeclaration.Build` and `DeterministicReportingCertifiedArtifactProducer.ProduceAsync` | PDF, XLSX, CSV, client package (PDF and XLSX), or Evidence Vault JSON. The declaration separately enumerates preview, source, supporting and evidence files, writer grids, statement controls and the retained manifest when applicable. |
| Publication or released-run download | `ReportPackDeliveryService` verifies publication or release, package completeness, access window and token. `ReportPackDocumentBuilder` projects the source or retained record. | `ReportPackFormatWriter` renders one JSON, CSV, HTML, XLSX or PDF file per selected format. It has no certified release authority. |

`Meridian.Reporting.ReadModels` owns document projection and shared fallback grid
checks. The download adapter picks the writer and passes its declared content type
into the projection. The projected document has no dependency on a UI assembly.

The physical extension and MIME type live in `ReportingDocumentFormat`. Changing
that table alone grants no permission to produce an artifact. The certified producer
checks the declaration against the manifest before writing. Ledger presentations
keep their certified ledger source. Other primary documents use the injected
renderer or the deterministic fallback. The two PDF paths share page assembly.
Reusing a page writer gives the compatibility path no access to release receipts.

A branded compatibility PDF used to stop at forty rows, which could omit a grid
total. New longer reports paginate. Retained content wins. When only metadata
survives, the reader verifies the exact byte count and SHA-256 digest before
returning any reconstruction. It also recognizes the former single-page PDF on
either host line ending. It never replaces a bad blob or rewrites old evidence.
An unreproducible workbook still requires invalidation and redelivery.

## Recover a schedule or a relay attempt

1. The scheduler resolves access and claims the schedule. `ReportingScheduleEvaluation`
   orders due items and computes the next local calendar date. The execution clock
   comes from the host time provider. The due cutoff and the lease clock have
   different purposes.
2. `ReportingSchedulePreparation` assesses readiness, certifies a bound scope and
   locates a recoverable run. Recovery checks the schedule, template version, date,
   canonical parameters, branding, scope, policy, source and certified snapshot.
   It revalidates the retained manifest. A draft still waits for the existing
   approval and release workflow.
3. The dispatcher verifies the release and queues one identity per tenant,
   package, distribution, transport, release version and manifest hash. A concurrent
   insert must match the original request. Changing its payload fails.
4. `ReportingDeliveryAttempts` claims a versioned lease, verifies the release and
   binds the deterministic access-grant ID before any relay call. After the grant
   write it checks the retained grant, release, job version, lease and expiry again.
   An expired worker leaves a reclaimed attempt alone. A denied release blocks send.
5. `ReportingDeliveryReceiptPolicy` validates provider evidence. A timeout with
   unknown acceptance reuses the provider key and grant. Provider acceptance is
   distinct from a recipient download. Only the existing atomic consumption path
   records a download.

A database lease cannot atomically include an external relay. Recovery after
a lost acknowledgement depends on the provider honoring its idempotency key.
The local tests use a synthetic relay. The file report-pack store remains a
compatibility adapter outside production registration. Operational retention,
release verification, approvals and grant use stay with their existing stores.

## Verify and roll back

Run the Meridian.Tests classes `ReportingDocumentFormatTests`,
`ReportingRunCertificationServiceTests`, `ReportingDeliveryReleaseGateTests`,
`ReportingTenantIsolationTests`, `ReportingOperationalConcurrencyTests` and
`ReportingSecureDistributionTests`. Include the PostgreSQL reporting tests on
an isolated integration database. Inspect filenames, media types, workbook sheets,
grid amounts, rejection before send, grant use and replayed receipt counts.

Keep the dispatcher, clock binding, preparation code and format readers together
on rollback. Pause affected workers and allow leases to drain. Preserve all
manifests, artifacts, grants and receipt history. An older reader needs original
blobs for new multipage packages. If those bytes are absent, keep the compatible
reader until controlled redelivery is complete. Never reset an attempt or issue
a replacement identity to recover from an unknown relay outcome.
