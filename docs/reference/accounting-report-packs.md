# Governed Accounting Reporting

**Owner:** Accounting / Fund Operations
**Scope:** Certified reporting runs, immutable artifacts, lifecycle governance, scheduling, and distribution
**Status:** Canonical production contract
**Reviewed:** 2026-10-06

---

## Purpose

Meridian reporting turns an exact, server-owned accounting view into a retained report package. A
report is not releasable merely because rendering succeeded. The canonical path certifies its
point-in-time inputs, creates a governed `Draft`, and advances through independent review before
the immutable package can be distributed.

The authoritative lifecycle is:

```text
Draft -> Validated -> InReview -> Approved -> Released
```

`Released` is terminal. A correction to a released report requires a retained restatement request,
independent approval, and a newly certified revision in the same series. The predecessor is never
rewritten.

## Certified run contract

`ReportingRunRequestDto` carries the shared browser/WPF/server parameter envelope:

- approved template name and version
- fund plus entity, portfolio, or investor scope
- reporting period and as-of date
- ledger book id or code
- accounting basis and presentation currency
- consolidation level
- PDF, XLSX, CSV, Evidence Vault, or `ClientPackage` output; `ClientPackage` means one PDF plus one
  XLSX primary document from the same certified manifest
- Draft or Final finality
- supporting-schedule and evidence-appendix selections
- approved template parameters and dimensional filters

The HTTP boundary rejects caller-supplied dataset rows and caller-controlled restatement flags for
governed runs. The server normalizes every parameter, resolves the exact ledger book and accounting
period, validates fund tenancy and historical fund structure, and captures durable journal rows at
the end of the selected `asOfDate` in UTC (`23:59:59.9999999Z`). Fund structure is resolved at that
same UTC cutoff. Future postings and future-effective structure are excluded.

The resulting certification retains:

- immutable tenant, organization, company, fund, book, period, and access-policy snapshots
- normalized parameter JSON plus SHA-256 hash
- authoritative source checkpoint id/hash, highest journal sequence, and exact row count
- exact close/reconciliation checkpoint id/hash and evidence references
- deterministic snapshot id/hash
- server-owned readiness checks and their evidence hash

Presentation-currency conversion fails closed until an authoritative FX snapshot is available.
Final output also requires the exact canonical `HardClosed` period state and an evidence appendix;
`SoftClosed` is not sufficient.

## Retained generated amount proof

New ledger captures retain one complete journal population, accounting-period status/version,
and tax-lot history from a repeatable-read database transaction. Period activity and historical
balance calculations derive from that population. The source checkpoint retains its serialized
replay inputs and content digest; primary artifacts replay them without reading later postings.
A historical-only change produces a different source checkpoint even when period rows are unchanged.

`GET /api/fund-structure/reporting/runs/{runId}/amounts` returns retained trial-balance balances as
`ReportLedgerAmountBindingDto` records. Each record includes a stable amount ID, account label,
amount/currency, complete `LedgerAmountScopeDto`, exact journal/line IDs, and a projected report
subject/source checkpoint hash. The source payload retains these bindings when generated;
recomputation verifies them before returning amounts. Legacy runs without a population return no
amount bindings.

The shared `ledger-amount` packet API accepts `report:{runId}:{amountId}` with the retained report's
fund/book/period query. Generated proof requires reporting access and ledger evidence permission,
plus the immutable report access policy. Every contributing line must have verified retained bytes,
matching digests, exact original source scope, and accepted human review. Opening-balance sources
retain their original posting period. `LedgerAmountProofEvidenceDto.sourceScope` and `sourceSubjectId`
identify that original source, while the guarded vault route addresses the selected report amount.
Missing, altered, foreign, or incomplete evidence blocks the entire amount and withholds all routes.
Manifest opening reevaluates the complete report proof, preventing support changed since drawer load
from being presented as verified.

## Readiness

`POST /api/fund-structure/reporting/runs/readiness` evaluates the same request contract used by run
creation. It returns `canGenerateDraft`, `canGenerateFinal`, normalized parameters, individual
checks, blocking reasons, and an evidence hash.

Readiness is finality-aware. A final-only issue can leave a Draft eligible while blocking Final.
Missing authoritative ledger data, invalid scope, an unavailable dependency, unresolved required
template parameters, absent exact reconciliation/close evidence, or missing required evidence
blocks the applicable finality. The run command repeats certification and never trusts an earlier
client-visible readiness result as authority.

The exact final-reporting reconciliation receipt is retained as part of hard-close finalization.
If the ledger period commits as `HardClosed` but receipt retention fails, Final remains blocked and
the same hard-close finalization must be retried idempotently. The period must not be reopened and a
receipt must not be fabricated. See [Governed Reporting Operations](../operators/governed-reporting-operations.md#recover-a-pending-hard-close-evidence-handoff).

Before ledger hard close, the close bridge acquires the exact fund, ledger-book, accounting-period,
and as-of scope from the canonical reconciliation queue. The queue freezes the scoped casework head,
including terminal dispositions, into a SHA-256-bound durable checkpoint before the ledger can
commit. Casework mutations for that scope are blocked while the checkpoint is `Closing` and after it
is sealed `HardClosed`. Dispose or process death never deletes an ambiguous retained `Closing`
freeze. Recovery first takes the exclusive file fence, rotates lease ownership without changing the
frozen items or hash, and rereads the authoritative ledger: `HardClosed` seals/reuses the exact
checkpoint; a confirmed non-hard-closed postcondition may explicitly abandon the pre-commit freeze;
an unreadable or ambiguous ledger leaves it retained. Recovery must never reconstruct close evidence
from the later mutable queue.

## Governance and maker-checker

The server maps authenticated permissions to narrow reporting capabilities:

| Workstation permission | Governed capabilities |
| --- | --- |
| `ManageReporting` | create, execute, validate, submit, request restatement |
| `ApproveReporting` | approve run, approve restatement |
| `DeliverReporting` | release run and manage distribution |

Maker-checker rules remain effective for administrators:

- the creator/preparer cannot approve the run
- the approver cannot release the same run
- the restatement requester cannot approve that request
- tenant, company, and immutable access-policy checks cannot be bypassed

Private and restricted reports retain their exact owner, owner-access flag, and typed user, group,
and company principal snapshot. Principal kind is part of authority: a user id that happens to equal
a group id does not satisfy that group grant. Reviewers and release operators must have been
included in that immutable audience and must hold the relevant permission. No later role or group
change silently widens a retained report.

Canonical run responses include normalized parameters and server-owned action availability with a
blocked reason and expected version. Browser and WPF clients render those decisions rather than
inferring authorization from lifecycle labels.

## Immutable artifacts

After a certified manifest succeeds, Meridian deterministically renders and retains:

- the canonical retained manifest
- one primary PDF, XLSX, CSV, or Evidence Vault artifact, or the complete PDF/XLSX primary pair for
  `ClientPackage`
- an exact certified-source CSV schedule
- optional supporting schedules and evidence appendix
- declared report-writer grid artifacts

Primary outputs contain certified ledger values, not only metadata. Artifact declarations must
exactly match produced bytes. Bytes are content-addressed and stored once; catalog metadata binds
each artifact to the immutable run scope, revision, snapshot, manifest hash, content hash, byte
length, filename, and content type.

Retention, verification, access, denial, and integrity failures append audit evidence. Only a run
certified with `Final` finality can be released; a Draft-finality output may be inspected and
validated, but it cannot bypass final-only readiness or distribution controls. Release rereads the
retained canonical manifest and every declared artifact, requires their descriptor sets, scope,
hashes, and byte lengths to agree exactly, and verifies exact bytes before writing the release receipt.
Downloads and distribution repeat the integrity check and fail closed if catalog state, hashes,
sizes, scope, or bytes disagree.

For `ClientPackage`, release requires exactly one declared PDF and one declared XLSX primary
artifact, both bound to the same run, certified snapshot, and manifest. Distribution must select
that complete released pair. A missing, duplicate, PDF-only, or XLSX-only subset is not a
releasable or deliverable client package. A capital-account package renders that pair from the
exact checkpoint-bound `LedgerFinancialReportPack` through
`LedgerClientReportExportService` and `FinancialReportDocumentRenderer`; the certified-artifact
producer supplies declarations and retained hashes but does not own a second partners-capital
renderer.

## Secure distribution

Only a `Released` run can be queued or granted to a recipient. Distribution uses durable jobs and
server-reported transport capabilities. `secure-portal` is always local and authenticated. The
optional HTTP notification relay is enabled only when its endpoint, bearer credential, external
access base URI, receipt HMAC secret, delivery-grant HMAC secret, and an exact tenant/company/
principal/transport recipient-directory binding are all configured. A caller-supplied destination
is only an assertion and must equal that server-resolved binding.

The production adapters in this contract are `secure-portal` and `http-relay`. Retained delivery
mode labels such as Evidence Vault or Internal Route are compatibility metadata; they do not name
additional transport adapters. Operators and clients must use the transport capability catalog as
the authority for what can actually dispatch.

Delivery state is retained as `Queued`, `Dispatching`, `RetryScheduled`, `Sent`, `Delivered`,
`Blocked`, or `Failed`. Leases prevent double dispatch, payload-based idempotency prevents a reused
distribution id from changing content, transient failures use bounded retry/backoff, and provider
receipts are authenticated and append-only.

Recipient access grants:

- use an opaque bearer; direct grants are random, while relay-attempt grants are reproducibly
  derived from a deployment-owned HMAC key and durable attempt identity so crash recovery can
  recreate the same link without persisting plaintext; only the SHA-256 hash is stored
- bind tenant, governed run, package, audience, artifacts, expiry, and maximum uses
- can be revoked without changing their immutable authority scope
- return the bearer once in a URL fragment, never in a query string or retained response history
- verify release, catalog binding, immutable scope, and exact bytes before consuming a use
- exchange the bearer in a no-store POST body for one audited exact-byte download

Grant list/detail responses never return the bearer. Legacy query-token package and artifact routes
return `410 Gone`.

### HTTP relay contract

The relay endpoint must be HTTPS outside loopback development and cannot contain user information,
a query, or a fragment. The external access base URI has the same token-free HTTPS constraint. The
relay bearer credential must contain at least 32 characters. Both HMAC secrets are base64 text that
decodes to at least 32 bytes.

`MERIDIAN_REPORTING_RECIPIENT_DESTINATIONS_JSON` is a JSON array of exact bindings. There is no
tenant, company, principal, principal-kind, or transport fallback, and duplicate exact keys fail
host startup. `principalKind` must be `User`, `Group`, or `Company`; omitting it retains the legacy
`User` default, so production configuration should always supply it explicitly.

```json
[
  {
    "tenantId": "tenant-alpha",
    "companyId": "company-alpha",
    "principalId": "investor-relations",
    "principalKind": "Group",
    "transportId": "http-relay",
    "destination": "recipient-directory-handle"
  }
]
```

Meridian sends an HTTPS `POST` with `Authorization: Bearer <configured credential>`, an
`Idempotency-Key` header, and this camel-case JSON body:

| Field | Contract |
| --- | --- |
| `tenantId` | Immutable tenant scope. |
| `packageId` | Content-derived released-package identity. |
| `destination` | Server-resolved exact recipient-directory value. |
| `subject`, `body` | Token-free notification content. |
| `recipientAccessUri` | One-time fragment-bearer link; the relay must not log, persist beyond delivery need, rewrite, or move it into a query string. |
| `idempotencyKey` | Stable provider-attempt key; an exact replay must not send a second notification. |
| `deliveryJobId` | Durable Meridian job correlation. |
| `receiptCallbackPath` | Relative callback path for this transport and job. |

A successful relay response is a bounded JSON object with a non-empty `providerMessageId` of at
most 256 characters and an optional `code` of at most 128 characters. A missing, oversized, or
invalid response leaves the provider outcome unknown; Meridian retains and replays the same attempt
idempotency key and access credential rather than issuing a second one.

Provider callbacks post `SecureReportingDeliveryReceiptCommand` to the advertised callback path.
The body requires `providerEventId`, `occurredAtUtc`, and a `providerReference` equal to the retained
`providerMessageId`. The JSON `kind` field uses the numeric enum value: `Accepted` is `0`, `Sent` is
`2`, `Delivered` is `3`, `Bounced` is `6`, and `Rejected` is `7`; all other values are rejected. The
callback supplies Unix seconds in
`X-Meridian-Reporting-Timestamp` and a lowercase
hex HMAC-SHA256 in `X-Meridian-Reporting-Signature` (an optional `sha256=` prefix is accepted).
Timestamps outside five minutes of host UTC are rejected.

The signed UTF-8 message concatenates these fields in order: timestamp, trimmed transport id,
trimmed job id, trimmed provider event id, numeric receipt-kind value, `occurredAtUtc` normalized to
UTC round-trip format, trimmed provider reference, trimmed evidence reference, and trimmed detail.
Each non-null value is framed as `<UTF-8 byte length>:<value>`; null is `-1:`. The relay computes
HMAC-SHA256 over that exact concatenation with the decoded receipt secret. Query parameters and an
`Authorization` header are rejected on the callback route.

## Scheduling

Active schedules must retain the complete canonical run parameters and immutable tenant/company
ownership. The server worker leases due schedules, certifies a new run, and creates a
`Succeeded/Draft` governed handoff. It does not approve or release on behalf of a human.

Each active delivery target names an explicit `recipientPrincipalId` and
`recipientPrincipalKind` (`User`, `Group`, or `Company`). Upsert validates that typed target against
the immutable template access policy and, for external delivery, the exact server-owned recipient
directory binding before committing the schedule. The server also resolves and persists the
effective delivery mode at upsert, so a later catalog change cannot turn an approved internal
target into external egress. The ordered target declarations are retained
under `deliveryTargetsSnapshotHash`; the release handoff binds the same kind, id, access-policy
hash, and target hash. Missing, ambiguous, changed, or unconfigured targets fail before execution
and are never replaced with the hosted worker identity. Editing the target snapshot discards old
pending handoffs immediately while retaining already-enqueued immutable audit history; worker
discovery and final queue marking both rebind a pending handoff to the current snapshot.

After independent validation, approval, and release, the durable handoff queues distribution once.
Retries and restarts recover the same run and handoff without creating duplicate manifests or
delivery jobs. A failing schedule remains truthful and retryable without preventing other tenants'
due work from continuing. Public `POST /schedules/run-due` is retired; due execution is internal.

Timing is a five-field cron expression. Two Meridian extensions are accepted: `d#n` in the
day-of-week field (nth weekday of the month) and a lone `L` in the day-of-month field (last
calendar day of the month, e.g. `0 8 L * *`). The expression is evaluated in the schedule's
optional `timeZoneId` (an IANA zone such as `America/New_York`); when it is absent the schedule
runs in UTC. Daylight-saving changes are followed, so `0 8 * * *` stays at 08:00 local time.
`dueAtUtc` is always retained as a UTC instant. On upsert a null `timeZoneId` keeps the retained
zone and `"UTC"` resets it; an unknown zone is rejected with `400`.

A schedule may instead carry a `periodCadence` (`Monthly`, `Quarterly`, `Annually`, `Weekly`, or
`Daily`, plus `dueDaysAfterPeriodEnd`: 0 to 366 for the first three, 0 to 6 for `Weekly`, and 0 to
1 for `Daily`). It then runs once per period instead of by cron.

`Weekly` (ISO week, Monday to Sunday, period id such as `2026-W53`) and `Daily` (period id
`yyyy-MM-dd`) are calendar periods: the ledger has no weekly or daily accounting periods, so the
schedule never asks the ledger for its next period and never records an unresolved close. Runs
still carry the selector of the ledger period that contains the as-of date, so a weekly report is
a period-to-date view within that ledger period.

For `Monthly`, `Quarterly`, and `Annually`, the durable ledger store is the authority for the next
period:

- A monthly close moves to the accounting period of the schedule's ledger book that starts the day
  after the current as-of date. A quarterly close moves to the quarter-end period (period number
  3, 6, 9, or 12) of the fiscal quarter that day falls in, and an annual close to period 12 of
  that fiscal year. Quarter and year ends come from the ledger's own period numbers, so they
  require a fiscal year of exactly twelve periods numbered 1 to 12.
- The next as-of date is that period's own end date, the due date is `dueDaysAfterPeriodEnd` days
  after it, and `periodId` becomes that period's id. Books whose periods are not calendar months
  (for example 4-4-5 calendars or non-calendar fiscal years) therefore close on their real period
  end. The period id is re-resolved when the run starts as well.
- If the ledger has no unique period (not opened yet, overlapping, or the book cannot be
  resolved), the schedule falls back to calendar month, quarter, or year ends from
  `LedgerReportSchedulePlanner` and leaves the retained `periodId` unchanged; the run's own period
  validation then fails closed rather than a selector being derived from the date.
- A schedule that fell back this way records the date it had just closed
  (`unresolvedPeriodCloseAfter`). Before its next run, due or manual, it asks the ledger again for
  the period after that date. If the ledger can now name it, the as-of date, due date, and
  `periodId` move to that period and the field is cleared; a due run whose corrected due date is
  still in the future waits for it. If the ledger still cannot, the run goes ahead on the
  calendar date. An upsert that changes the as-of date clears the field.

The due time of day comes from the cron expression's hour and minute, in the schedule's time zone.
A due time that falls in a daylight-saving gap moves to the first valid time for that run only.
The cron expression is still required but does not drive advancement while a period cadence is
set. `periodCadence` is replaced on every upsert; sending null returns the schedule to cron
advancement.

`Paused` and `Disabled` schedules are both skipped by the worker and both return to `Active`
through `resume`; `Disabled` marks a schedule an operator has deliberately switched off rather
than temporarily held. `DELETE` permanently removes the recurring definition (runs it already
produced stay in the run store). Delete uses the retained revision, so a host holding a stale
revision gets a version conflict, and a schedule that is executing is refused with `409`. Legacy
schedules without tenant and company scope cannot be deleted; disable them instead. A schedule
whose reports are still awaiting release, with deliveries not yet queued, is refused with `409`,
because those deliveries are held on the schedule record; disable it until they are queued.

## Canonical routes

### Workspace capability

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/workstation/reporting` | Return the direct `WorkstationReportingPayload` only when the independent durable Reporting deployment capability is ready; otherwise return `503 Service Unavailable`. |

### Runs and governance

| Method | Route | Purpose |
| --- | --- | --- |
| `POST` | `/api/fund-structure/reporting/runs/readiness` | Normalize parameters and evaluate blocking readiness. |
| `POST` | `/api/fund-structure/reporting/runs` | Certify, render, retain, and create the governed Draft. |
| `GET` | `/api/fund-structure/reporting/runs/{runId}` | Read one tenant/access-filtered governed run. |
| `GET` | `/api/fund-structure/reporting/runs/{runId}/amounts` | Read retained `ReportLedgerAmountBindingDto` trial-balance amounts and exact journal support. |
| `POST` | `/api/fund-structure/reporting/runs/{runId}/govern` | Recover governance for an already completed certified manifest. |
| `POST` | `/api/fund-structure/reporting/runs/{runId}/validate` | Validate with `expectedVersion`. |
| `POST` | `/api/fund-structure/reporting/runs/{runId}/submit` | Submit for independent review. |
| `POST` | `/api/fund-structure/reporting/runs/{runId}/approve` | Record independent approval and decision note. |
| `POST` | `/api/fund-structure/reporting/runs/{runId}/release` | Verify retained bytes and release. |
| `GET` | `/api/fund-structure/reporting/runs/series/{seriesId}` | Read revision and restatement history. |
| `GET/POST` | `/api/fund-structure/reporting/runs/{runId}/restatement-requests` | Discover or request restatements. |
| `GET` | `/api/fund-structure/reporting/runs/restatement-requests/{requestId}` | Read one accessible request. |
| `POST` | `/api/fund-structure/reporting/runs/restatement-requests/{requestId}/approve` | Approve and create a newly certified Draft revision. |

### Distribution

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/fund-structure/reporting/distribution/transports` | Caller-specific transport and action capability catalog. |
| `POST` | `/api/fund-structure/reporting/distribution/deliveries` | Queue a release-gated durable delivery. |
| `GET` | `/api/fund-structure/reporting/distribution/deliveries/{jobId}` | Read one delivery and receipts. |
| `GET` | `/api/fund-structure/reporting/distribution/packages/{runId}/deliveries` | List delivery history for a run. |
| `POST` | `/api/fund-structure/reporting/distribution/access-grants` | Issue one scoped recipient grant. |
| `GET` | `/api/fund-structure/reporting/distribution/access-grants/{grantId}` | Read non-secret grant state. |
| `GET` | `/api/fund-structure/reporting/distribution/packages/{runId}/access-grants` | List non-secret grant history. |
| `POST` | `/api/fund-structure/reporting/distribution/access-grants/{grantId}/revoke` | Revoke recipient access. |
| `GET` | `/api/fund-structure/reporting/distribution/packages/{runId}/artifacts/{artifactId}` | Authenticated, audited exact-byte download. |
| `GET` | `/portal/reporting/secure/packages/{runId}` | Authenticated portal entry for a released package. |
| `GET/POST` | `/portal/reporting/access-grants/{grantId}/exchange` | Token-safe recipient landing and body exchange. |
| `POST` | `/hooks/reporting/distribution/{transportId}/deliveries/{jobId}/receipts` | Authenticate and retain an immutable provider receipt. |

### Schedules

| Method | Route | Purpose |
| --- | --- | --- |
| `GET/POST` | `/api/fund-structure/reporting/schedules` | List or upsert tenant-bound schedules. |
| `POST` | `/api/fund-structure/reporting/schedules/{scheduleId}/pause` | Pause execution. |
| `POST` | `/api/fund-structure/reporting/schedules/{scheduleId}/resume` | Resume a paused or disabled schedule, only when canonical parameters are complete. |
| `POST` | `/api/fund-structure/reporting/schedules/{scheduleId}/disable` | Switch the schedule off until it is resumed. |
| `DELETE` | `/api/fund-structure/reporting/schedules/{scheduleId}` | Permanently remove the schedule definition. |
| `POST` | `/api/fund-structure/reporting/schedules/{scheduleId}/run` | Create an immediate governed Draft handoff. |

## Persistence and configuration

Production reporting uses PostgreSQL as the run, governance, artifact, scheduling, and distribution
authority. Integrity-validated files under the resolved `DataRoot` remain auxiliary configuration,
statement-workflow, reconciliation-casework, or historical compatibility state. The state owners
are:

| State | Authoritative location |
| --- | --- |
| Immutable bytes/catalog, artifact audit, governance/restatements/audit, close/reconciliation receipts, grants, delivery jobs, and provider receipts | PostgreSQL reporting schema. |
| Certified orchestration manifests, run audit snapshots, and create-claim leases | PostgreSQL `reporting_run_snapshots` and reporting run-claim state. |
| Schedules, execution leases, and restart-safe release/delivery handoffs | PostgreSQL `reporting_schedule_snapshots` and schedule-lease state. |
| Canonical reconciliation queue, retained casework audit/receipts, and durable close-scope checkpoints | `<DataRoot>/workstation/reconciliation-break-queue.json`. The adjacent `reconciliation-break-queue-audit.jsonl` is legacy migration input after a verified current snapshot exists; `reconciliation-break-queue.lock` is service-owned mutation coordination. |
| Custom template and starter-kit state | Local/development only: `<DataRoot>/workstation/reporting/report-templates.json` and `reporting-starter-kit.json`. Production exposes the immutable built-in template/starter catalogs but returns `503` for custom-template mutation or starter-kit provisioning until those features have a durable authority. |
| Legacy report-pack workflow and delivery records | Local/development historical compatibility only: `<DataRoot>/workstation/reporting/report-pack-workflows.json` and `report-pack-deliveries.json`; production does not register these repositories and returns `410` for their remaining read routes. They are never release or delivery authority. |

All file-backed reporting run, schedule, custom-template, starter-kit, legacy workflow, and legacy
delivery repositories remain local/development compatibility implementations. Production
composition does not silently select them when the reporting database is absent: service
registration fails unless `MERIDIAN_REPORTING_CONNECTION_STRING` or its documented ledger fallback
is configured. Their presence never satisfies deployment readiness.

PostgreSQL reporting authority uses:

- `MERIDIAN_REPORTING_CONNECTION_STRING` (falls back to `MERIDIAN_LEDGER_CONNECTION_STRING`)
- `MERIDIAN_REPORTING_SCHEMA` (defaults to `reporting`)

Authoritative certification also requires the durable ledger, tenancy registry, and fund-structure
services. In normal production composition the ledger is enabled by
`MERIDIAN_LEDGER_CONNECTION_STRING`; configuring a separate reporting database does not replace
that source dependency.

PostgreSQL migrations retain immutable artifact blobs/catalogs, governance aggregates and
hash-chain audit, close/reconciliation evidence, certified run snapshots and claims, schedule
snapshots and leases, access grants, delivery jobs, and receipts. The live probe also verifies the
checksummed migration-ledger key, required non-null ledger fields, immediate non-expression unique
keys used for idempotency and `ON CONFLICT`, and the predicate-bound one-job-per-access-grant
control. If production reporting persistence or authoritative ledger dependencies are absent,
material certification, governance, scheduling, release, and distribution operations return
unavailable or blocked; they do not fall back to files, fixtures, or caller rows.

When a reporting database is configured, the host completes the checksummed Reporting migrations
before it starts the HTTP listener or hosted workers. An unreachable database, checksum mismatch, or
migration failure therefore fails startup. After migration, an incomplete recipient directory,
client-document dependency, schema probe, or other canonical authority leaves the production
lifecycle `Required/NotReady` and reporting reads and mutations return `503`; it does not reactivate
file authority. Local/development composition may start with file compatibility stores and reports a
degraded lifecycle, but authoritative reporting routes remain blocked until the complete durable
capability is ready.

`GET /api/workstation/reporting` is the deployment health gate for this authority. It returns a
direct `WorkstationReportingPayload` only when the live schema probe, current-process migration
receipt, PostgreSQL governance/artifact/evidence/run/schedule/delivery stores, exact recipient
directory, deterministic certified-artifact producer, canonical client-document renderer, and
checkpoint-bound ledger presentation source are ready together. It returns `503 Service
Unavailable` when any component is absent or fails verification; Accounting workspace health and
embedded fallback payloads do not make Reporting available.

Governance persistence uses explicit format versions. PostgreSQL migration `008` and the file-store
v2 envelopes keep structurally valid pre-hardening v1 state as verified, immutable legacy evidence.
Legacy state is discoverable/exportable only through exact tenant, organization, nullable-company,
retained-access, and recovery authority; it cannot be hydrated as a current run, mutated, released,
or executed as a schedule. One legacy entry does not poison unrelated v2 reads or workers. Missing
facts are never inferred: operators preserve/archive the exact v1 payload and create a freshly
certified v2 run or recaptured v2 schedule. Checksum, raw/index scope, or archived-payload mismatch
is corruption, not a recoverable legacy record.

Optional relay configuration:

- `MERIDIAN_REPORTING_HTTP_RELAY_ENDPOINT`
- `MERIDIAN_REPORTING_HTTP_RELAY_BEARER_TOKEN`
- `MERIDIAN_REPORTING_RELAY_RECEIPT_HMAC_SECRET` (base64, at least 256 bits)
- `MERIDIAN_REPORTING_DELIVERY_GRANT_HMAC_SECRET` (base64, at least 256 bits)
- `MERIDIAN_REPORTING_RECIPIENT_DESTINATIONS_JSON` (exact tenant/company/principal/transport bindings)
- `MERIDIAN_REPORTING_EXTERNAL_ACCESS_BASE_URI`
- `MERIDIAN_REPORTING_DELIVERY_WORKER_ID`
- `MERIDIAN_REPORTING_DELIVERY_POLL_SECONDS`

The PostgreSQL schema, auxiliary reporting files, statement workflow state, and canonical
reconciliation queue must be backed up and recovered as one coordinated evidence set. Current
PostgreSQL stores and integrity-validated file repositories fail closed on unreadable or invalid
state; there is no supported hand-edit or repair endpoint. The supported operator procedure is
[Governed Reporting Operations](../operators/governed-reporting-operations.md).

## Operator surfaces

The browser run-detail route is `/workstation/reporting/runs/detail?runId={runId}`. It shows
normalized parameters, immutable scope/access/snapshot evidence, readiness, lifecycle actions,
artifacts, audit history, series/restatement history, transport capability, delivery receipts, and
grant state. The WPF Reporting governance workbench consumes the same shared contracts and action
availability.

Legacy report-pack mutation, publication, restatement, synthetic delivery, query-token package,
and public due-schedule routes return `410 Gone`. Selected legacy report-pack reads remain only in
local/development historical-compatibility composition and are tenant-filtered; production returns
`410` because the file repository is not registered.

### Report-pack record limit

The compatibility report-pack reads behind the Reporting page and the built-in report-writer dataset
sources use the 200 most recently updated packs **the caller can access**; the access filter runs
before the limit. When accessible packs are left out, `recordLimitWarning` on the reporting payload
drives a page banner, and uncertified runs keep the same text in each grid's `warnings`. Certified
tenant-bound runs read ledger rows and are not subject to this limit.

Delivery history follows the same order in the evidence graph, the Reporting page, the report-line
provenance explorer and the fund operations workspace: access is checked first, and the 500-attempt
limit then counts only attempts the caller can see.

The limit stays at 200 until the warning shows up in real use. If it does, raise the limit for dataset
sources rather than paging them: a grid totals its whole dataset, so a page of records would give a
partial total.

Report-writer grid PDFs show the first 28 rows. A longer grid carries a "PARTIAL REPORT" notice at the
top of every page that points to the XLSX and CSV downloads.

## Implementation anchors

- Domain contracts and lifecycle: `src/Meridian.Reporting/`
- Shared API DTOs and routes: `src/Meridian.Contracts/Reporting/` and `src/Meridian.Contracts/Api/UiApiRoutes.cs`
- Certification and application coordination: `src/Meridian.Ui.Shared/Services/Reporting*`
- Canonical endpoints: `src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs`
- Distribution endpoints: `src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs`
- Durable reporting storage: `src/Meridian.Storage/Reporting/`
- Browser surface: `src/Meridian.Ui/dashboard/src/screens/report-run-governance-screen.tsx`
- WPF surface: `src/Meridian.Wpf/Features/Reporting/`
