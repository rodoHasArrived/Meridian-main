# Declarative Connectors: Adding a Provider Through Configuration

**Status:** active (schema version 1: daily historical bars with optional corporate actions, and reference exchange-rate fixings; durable evidence and read-only operator API)
**Owner:** core-team
**Reviewed:** 2026-12-22

## What this is

A declarative connector lets an operator or developer add a REST historical-price provider that
returns JSON or CSV (see [CSV responses](#csv-responses)) and that Meridian has never seen, without
writing or compiling C#. You write a definition file that
describes the API and its financial meaning, add one or more provider instances to configuration,
and restart. Each instance becomes an ordinary `IHistoricalDataProvider`, so backfill, composite
failover, coverage resume and every downstream consumer use it unchanged.

A definition declares only the capabilities its provider has. One that publishes exchange-rate
fixings and no prices declares [`fxFixings`](#5c-exchange-rate-fixings-through-configuration) alone,
one that publishes interest-rate fixings declares
[`rateFixings`](#5d-interest-rate-fixings-through-configuration) alone, and neither is ever offered
as a price source.

| Concept | Where it lives | Example |
| --- | --- | --- |
| Provider type | definition file, `connectorId` | `acme-prices` |
| Provider instance | `Backfill.DeclarativeConnectors[]`, `InstanceId` | `acme-us`, `acme-sandbox` |
| Credential | Host process environment, using the normalized `secretReference` | `MERIDIAN_CONNECTOR_SECRET__ACME_API_KEY` |
| Definition revision | computed `sha256:` of the definition | recorded on every acquisition |
| Instance revision | computed `sha256:` of definition + instance settings | recorded on every acquisition |

The instance ID is the provider name used by routing and the `Source` written on every admitted
bar. Keep it stable across restarts; change it only when you mean a different source.

Code: `src/Meridian.ProviderSdk/Declarative/` (contract, validation, export, evidence contract),
`src/Meridian.Infrastructure/Adapters/Declarative/` (runtime, provider, evidence recorder),
`src/Meridian.Storage/Integrations/FileDeclarativeConnectorEvidenceStore.cs` (durable evidence),
`src/Meridian.Application/Backfill/DeclarativeConnectorCatalogService.cs` and
`src/Meridian.Ui.Shared/Endpoints/DeclarativeConnectorEndpoints.cs` (operator API).
Tests: `tests/Meridian.Tests/Infrastructure/Providers/Declarative/` and
`tests/Meridian.Tests/Ui/DeclarativeConnectorEndpointTests.cs`.

## 1. Write the definition

```json
{
  "schemaVersion": 1,
  "connectorId": "acme-prices",
  "displayName": "Acme Prices",
  "connectorVersion": "1.0.0",
  "transport": "rest",
  "baseUrl": "https://api.acme.example",
  "authentication": { "type": "bearer", "secretReference": "acme-api-key" },
  "rateLimit": { "requests": 120, "windowSeconds": 60, "scope": "credential", "maxConcurrentRequests": 2 },
  "timeoutSeconds": 30,
  "historicalBars": {
    "method": "GET",
    "path": "/v1/prices/{{symbol}}",
    "query": { "start": "{{startDate}}", "end": "{{endDate}}" },
    "rowsPath": "$.data",
    "fields": {
      "date": "$.date", "open": "$.o", "high": "$.h", "low": "$.l", "close": "$.c", "volume": "$.v",
      "symbol": "$.ticker", "currency": "$.ccy"
    },
    "pagination": { "type": "cursor", "cursorPath": "$.next", "cursorParameter": "cursor", "maxPages": 20 },
    "semantics": {
      "priceBasis": "raw",
      "interval": "daily",
      "timestampMeaning": "sessionDate",
      "dateFormat": "yyyy-MM-dd",
      "currency": "USD",
      "markets": ["US"]
    }
  }
}
```

A complete example lives at `config/connectors/example-rest-daily-bars.json`.

### Required financial semantics

Meridian does not infer what a provider's numbers mean. The definition must say:

- `priceBasis`: `raw`, `splitAdjusted`, `dividendAdjusted` or `fullyAdjusted`. `unknown` is refused.
  Bars carry this basis, and `CoverageFeed` is `declarative:<basis>`, so backfill resume never treats
  raw coverage as adjusted coverage.
- `interval`: `daily` (the only interval in schema version 1).
- `timestampMeaning`: `sessionDate` (with `dateFormat`) or `unixSeconds` (with an IANA
  `exchangeTimeZone`, used to turn the instant into the exchange session date).
- `currency`: ISO 4217. When `fields.currency` is mapped, rows in another currency are rejected.
  Case matters: `GBp` declares pence and is kept as `GBX`, never read as `GBP`. A minor unit without an
  accepted code (`ZAr`, `ILA`, `USX`) is refused with `unsupported-minor-unit`. The same rule reads
  `corporateActions.semantics.currency` and the currencies of `fxFixings`. A rate series is quoted for a
  currency, not in pence, so `rateFixings.series` refuses `GBp` too.

### Mapping rules

Start a path with `$` and use up to 16 property or index segments. Use `.name` for a property,
`[0]` for an array element, and `["literal.name"]` for one property whose name contains a period.
Names contain ASCII letters, digits, underscores or hyphens. Within quotes, periods separate
nonempty parts of the same name. Escapes, wildcards, filters, recursion and scripts are unsupported.
Map `fields.symbol` when available to reject rows for another instrument.

### CSV responses

Vendors that publish delimited files instead of JSON are declared with
`historicalBars.responseFormat: "csv"`. Each response page must be a table with a header row, and
`fields` then name **header columns** rather than JSON paths:

```json
{
  "historicalBars": {
    "path": "/daily/{{symbol}}.csv",
    "query": { "from": "{{startDate}}", "to": "{{endDate}}" },
    "responseFormat": "csv",
    "csv": { "delimiter": "," },
    "fields": { "date": "Date", "open": "Open", "high": "High", "low": "Low", "close": "Close", "volume": "Volume" },
    "semantics": { "priceBasis": "raw", "interval": "daily", "timestampMeaning": "sessionDate", "currency": "USD" }
  }
}
```

- `csv.delimiter` is `,` (default), `;`, `|` or a tab (`"\t"`). `csv` is refused without
  `responseFormat: "csv"`; `rowsPath` and `pagination` are refused with it (`not-applicable`).
- Column names are matched exactly after trimming (1-64 characters, no quotes, control characters
  or delimiter). Unmapped columns, such as an `Adj Close` beside a raw `Close`, are ignored and
  never retained.
- `DeclarativeCsv` (in `Meridian.ProviderSdk.Declarative`) reads RFC 4180 text strictly: UTF-8 only
  (a BOM is accepted), quoted fields with doubled quotes, delimiters and line breaks, blank lines
  skipped. Mapped cells are trimmed and presented to the same admission rules as JSON rows; an empty
  cell is a missing value (`missing-field`), never zero.
- A page is refused as a whole (`malformed-response`, counted as shape drift by instance health)
  when it is not UTF-8, has no header row, lacks a mapped column or lists it twice, has an
  unterminated or misplaced quote, or has a record with a different number of fields from the
  header. A header-only page is an `empty` outcome.
- Definitions that do not use `responseFormat` or `csv` export, and therefore fingerprint, exactly as
  before; existing revisions and receipts need no migration.

The conformance kit runs against a CSV definition (`DeclarativeCsvDailyBarConformanceTests`), so
the wire format the compiled Stooq adapter needed code for can now be added as configuration.

### Row admission

| Row condition | Outcome |
| --- | --- |
| Price or volume absent or `null` | rejected `missing-field` — never zero |
| Non-numeric value | rejected `non-numeric` |
| Price <= 0 | rejected `non-positive-price` |
| Open/close outside low–high | rejected `ohlc-inconsistent` |
| Fractional or negative volume | rejected `invalid-volume` |
| Unreadable date | rejected `invalid-date` |
| Another instrument / currency | rejected `instrument-mismatch` / `currency-mismatch` |
| Identical duplicate for a session | collapsed, counted in `DuplicateRowsCollapsed` |
| Conflicting duplicates for a session | all rejected `conflicting-duplicate` |
| Outside the requested range | ignored |

When some rows are rejected the acquisition is `partial` and the admitted bars are returned. When a
non-empty response yields no admissible row, or the response is not JSON or lacks the rows array,
the request fails with `DeclarativeResponseRejectedException`, so composite routing tries the next
eligible provider. An empty array is an explicit `empty` outcome. `AcquireAsync` returns the full
evidence for that call (provenance, pages, rows received, admitted bars, every rejection with its
reason, the unrequested instrument windows, and whether its receipt was retained, with the receipt
ID). `LastAcquisition` and the `AcquisitionCompleted` event expose the same evidence for
diagnostics only: concurrent acquisitions overwrite `LastAcquisition`, so admission never reads it.

### Acquisition completeness

A nonempty answer is not a complete one. Every declarative instance implements
`IHistoricalAcquisitionEvidenceProvider.AcquireDailyBarsAsync`, which returns the bars with a
`HistoricalAcquisitionAttestation` (in `Meridian.ProviderSdk`) for exactly that acquisition:

| Field | Meaning |
| --- | --- |
| `Completeness` | `Complete` (every in-window row admitted, every requested session requested), `Partial` (rows refused or sessions unresolved), `Empty` (no rows), or `Unattested` (compiled adapters that only return bars) |
| `RowsReceived`, `RowsAdmitted`, `RowsRejected`, `AdmissionRate` | The response admission rate: refused rows over received rows. It is not session coverage |
| `RejectionsByCode`, `Gaps` | Refusal counts, and the dated (or undated) parts of the window the acquisition does not stand for, including `unresolved-instrument` windows |
| `Evidence`, `ReceiptId`, `Revision` | `Retained` with the sealed receipt ID, `Failed` when the instance retains evidence but this receipt could not be written, or `NotRetained`; the instance revision in force |

`HistoricalAcquisitionEvidence.AcquireAsync` gives the same shape for any provider; one without the
capability is explicitly `Unattested`, never assumed complete. Requests that fail (refused response,
unresolved instrument, throttle, timeout, HTTP error) still throw, so failover is unchanged.

## 2. Configure instances

```json
{
  "Backfill": {
    "DeclarativeConnectors": [
      { "InstanceId": "acme-us", "DefinitionPath": "config/connectors/acme.json", "Priority": 40,
        "SecretReference": "acme-prod-key" },
      { "InstanceId": "acme-sandbox", "DefinitionPath": "config/connectors/acme.json", "Priority": 90,
        "SecretReference": "acme-sandbox-key", "Environment": "sandbox",
        "BaseUrlOverride": "https://sandbox.acme.example" },
      { "InstanceId": "acme-legacy", "DefinitionPath": "config/connectors/acme.json", "Enabled": false }
    ]
  }
}
```

- Several instances may share one definition with different credentials, hosts, environments and
  priorities. Their identities, credentials and provenance stay independent.
- Instance IDs must be unique. If an ID appears more than once, **every** entry with it is rejected
  rather than silently picking one.
- Definition and instance IDs may not reuse a built-in provider family or alias (`yahoo`,
  `polygon-io`, `composite`, ...), so a connector cannot impersonate one.
- `Enabled: false` excludes the instance from new requests. Bars it already wrote keep their
  `Source` and are not touched.
- `AllowPrivateNetwork` is an operator permission for local test servers. It is never part of a
  shareable definition.

### Instrument identity (effective-dated)

An instance can map Meridian's canonical symbols to the identifiers its provider uses, with
inclusive session-date windows, so a ticker change is served correctly across the change date:

```json
{ "InstanceId": "acme-us", "DefinitionPath": "config/connectors/acme.json",
  "UnmappedInstruments": "passThrough",
  "InstrumentMap": [
    { "CanonicalSymbol": "META", "ProviderSymbol": "FB",   "EffectiveFrom": "2012-05-18", "EffectiveTo": "2022-06-08" },
    { "CanonicalSymbol": "META", "ProviderSymbol": "META", "EffectiveFrom": "2022-06-09" }
  ] }
```

- A request for `META` from 2022-06-01 to 2022-06-30 is sent as two requests, `FB` for
  2022-06-01..2022-06-08 and `META` for 2022-06-09..2022-06-30. Every admitted bar carries the
  canonical symbol (`META`). Rows outside a part's sessions are ignored, and a row whose mapped
  instrument field names another identifier is rejected with `instrument-mismatch`.
- A canonical symbol that has any window is authoritative. Sessions outside its windows are
  **unresolved**: they are not requested, and the acquisition records an `unresolved-instrument`
  rejection for each uncovered range (outcome `partial`). The canonical symbol is never presented
  there instead, because it could name another instrument on those dates.
- `UnmappedInstruments`: `passThrough` (default) presents a symbol with no window unchanged, which
  is the batch 1 behavior. `refuse` answers with `DeclarativeInstrumentUnresolvedException`, sends
  nothing, and retains a receipt with outcome `unresolved`, so composite failover can try another
  source.
- Overlapping windows for one canonical symbol (`ambiguous-instrument-mapping`), one provider
  identifier claimed by two canonical symbols on the same sessions (`ambiguous-provider-identifier`),
  reversed windows and unsafe identifiers are rejected when the instance is discovered.
- `InstrumentSource: "securityMaster"` also loads windows from Security Master on every
  acquisition: the security is found by its canonical ticker, and its `ProviderSymbol`
  identifiers whose provider is the instance ID or connector ID become windows
  (`DeclarativeInstrumentMap.FromSecurityMasterIdentifiers`; validity ends are exclusive, so
  adjacent identifiers do not overlap). Configured windows still apply; a Security Master window
  that overlaps a configured one is refused with `ambiguous-instrument-mapping` and a `rejected`
  receipt, and nothing is requested. The standard host registers the Security Master source; an
  instance that asks for it in a host without one is not activated (`instrument-source-unavailable`).
  Loading from Security Master is part of the instance revision; the identifiers actually used
  are recorded per acquisition in the receipt's provider symbol.

The mapping, the policy and the permitted uses below are part of the instance revision. Instances
that keep the defaults keep the revision their earlier receipts cite; any change to them is a new
revision, retained as a revision record with an `instanceSettings` field and attributed as
`configuration-changed` by observation-revision analysis.

### Permitted uses (entitlement)

`PermittedUses` records what the operator's licence covers: `research`, `backtest`, `display`,
`redistribution`, `valuation`. When omitted, source resolution assumes internal use only
(research, backtest, display); `redistribution` and `valuation` must be declared. An empty list
entitles nothing. Declaring a use grants no technical capability and does not make observations
authoritative: a `valuation` entitlement permits the data as an input, never as an approved
accounting valuation or ledger entry.

The same declarations are checked when retained market data leaves Meridian through the analysis
export (see [Usage rights at the export boundary](#usage-rights-at-the-export-boundary)).

## 3. Supply credentials

The default resolver reads `MERIDIAN_CONNECTOR_SECRET__<REFERENCE>`, with the reference upper-cased
and `.`/`-` replaced by `_`. `acme-prod-key` is read from `MERIDIAN_CONNECTOR_SECRET__ACME_PROD_KEY`.
Hosts can register their own `IDeclarativeConnectorSecretResolver` by registering a
`DeclarativeConnectorRuntime` in dependency injection. A missing secret leaves the instance
unregistered with a `missing-secret` diagnostic that names where to supply it, never the value.

Definitions carry only secret references, so `DeclarativeConnectorDocument.Export` never contains
a credential and a definition can be shared or committed.

## 4. Check the result

On startup the provider factory logs one line per registered instance (instance, connector,
version, revision) and one warning per diagnostic for each rejected instance.
`ProviderFactory.LastDeclarativeConnectorReport` returns registered, disabled and rejected
instances with diagnostics. Each diagnostic has a JSON path, a stable code and an actionable
message, for example:

```text
historicalBars.semantics.priceBasis  undeclared-price-basis  priceBasis must be raw, splitAdjusted, ...
```

The same information is available over the read-only operator API (workstation tenant scope):

| Endpoint | Permission | Returns |
| --- | --- | --- |
| `GET /api/providers/declarative-connectors` | ViewConfig or ManageProviders | Registered instances (identity, revisions, declared basis and currency, secret *name* and where to supply it), disabled IDs, rejected instances with diagnostics, and instances that are no longer configured but still have retained evidence |
| `POST /api/providers/declarative-connectors/validate` | ManageProviders | Diagnostics, revision and credential-free canonical export for a definition in the request body (max 256 KiB). Registers nothing, contacts nothing, and always refuses private-network targets |
| `GET /api/providers/declarative-connectors/{instanceId}/revisions` | ViewConfig or ManageProviders | Retained configuration revisions, each with the definition in force |
| `GET /api/providers/declarative-connectors/{instanceId}/receipts?symbol=&limit=` | ViewConfig or ManageProviders | The newest acquisition receipts (default 100, max 1000) and observation revisions between them |

| `POST /api/providers/declarative-connectors/preview` | ManageProviders | Runs a definition against pasted sample responses (see §4b). Contacts no provider, reads no secret, registers and retains nothing |
| `GET /api/providers/declarative-connectors/health` | ViewConfig or ManageProviders | Receipt-derived health and drift signals for every configured, disabled or removed-but-retained instance, failing first (see §5a) |
| `GET /api/providers/declarative-connectors/{instanceId}/health` | ViewConfig or ManageProviders | The same assessment for one instance |
| `GET /api/providers/declarative-connectors/resolve?symbol=&from=&to=&priceBasis=&currency=&use=&market=&pin=` | ViewConfig or ManageProviders | Which configured instances may serve a historical-bar requirement, in order, and why every other instance is excluded. Contacts no provider and never returns a secret value |

## 4b. Preview a definition against sample responses

In the browser, open **Data → Providers → Review declarative connectors and source resolution**.
With `ManageProviders`, choose **Build daily-bar connector** under **Connector catalog**. The
schema v1 editor covers daily REST/JSON responses, symbol casing, date or Unix session mapping,
and optional cursor paging. It uses GET with `start`, `end` and optional `cursor` parameters.
Choose the documented price basis and paste sanitized response bodies in request order.
Use **Validate and preview offline** to inspect admitted bars and refusal reasons. Edit the
mapping and run again, or cancel to discard the draft.

After a preview admits bars, download the validated revision as JSON. The export excludes
samples. Bearer authentication uses the connector ID as a secret reference. Set the environment
variable shown in the installation instructions on the Meridian host process before restarting.
For `example-daily`, that variable is `MERIDIAN_CONNECTOR_SECRET__EXAMPLE_DAILY`. Verify entitlement
independently, install the file, configure the instance under `Backfill.DeclarativeConnectors` as
described above, restart Meridian and reload the catalog to verify the registered revision.

For API clients, run the definition against responses copied from the vendor's
documentation or a sandbox account:

```http
POST /api/providers/declarative-connectors/preview
{ "definition": "<definition JSON>", "symbol": "AAPL", "from": "2026-01-05", "to": "2026-01-09",
  "samplePages": ["<page 1 body>", "<page 2 body>"] }
```

`DeclarativeConnectorPreview` serves the sample pages, in order, to the same
`DeclarativeHistoricalDataProvider` that backfill uses, through an in-memory transport. The result
lists the requests the connector would send (credentials replaced by `***`, with a flag showing that
a credential is attached), the admitted bars (at most 500), the outcome a receipt would record,
refusal counts per reason code with samples, and sample pages pagination never reached. If the
connector asks for more pages than were supplied the outcome is `failed` with `transport-failed`,
so a partially read paginated response is never shown as admitted.

A preview contacts no network and reads no secret: a placeholder that never leaves the process
stands in for the credential. It retains no evidence and registers nothing. The definition must pass
the same validation as a registered one, including the public-HTTPS policy, so a preview cannot be
used to approve a definition that registration would refuse. Up to 10 sample pages and 2 MiB per
request; `ManageProviders` and the mutation rate limit apply.

## 4a. Source resolution

`HistoricalSourceResolver` (in `Meridian.ProviderSdk`) decides which sources may serve a
`HistoricalSourceRequirement` (symbol, sessions, required price basis, currency, intended use,
market, optional pinned sources). Mandatory constraints are checked **before** any ranking:

| Finding code | Excludes when |
| --- | --- |
| `source-disabled`, `source-inactive`, `source-rejected` | The instance is disabled, could not be activated (for example a missing secret) or its configuration is invalid |
| `not-pinned` | The request is pinned to other sources (historical reproducibility) |
| `use-not-entitled` | The intended use is not in the source's permitted uses (or, when undeclared, is not an internal use) |
| `price-basis-mismatch`, `price-basis-undeclared` | A basis is required and the source declares another one, or none before acquisition |
| `currency-mismatch`, `currency-undeclared` | A currency is required and the source declares another one, or none |
| `market-not-covered` | A market is required and the source declares other markets |
| `instrument-unresolved` | The source's instrument map has no identifier for any requested session |

Non-blocking findings (`entitlement-undeclared`, `instrument-partially-mapped`,
`instrument-pass-through`) are reported for context. Eligible sources are then ordered by pin
order, observed health, priority and ID. A higher priority never overrides a blocking finding, and
an empty eligible set is an explicit `unavailable` decision, not a fallback to an incompatible source.

### Require the configuration reviewed in the browser

In Data, resolve a daily bar request. Expand **Configuration pin** to copy the selected
instance and revision. Backfill from that result sends the bare provider ID and a
revision-qualified policy pin. An older server that returns no revision can still show a
decision, but this browser will withhold that acquisition. Upgrade workers and API before
the dashboard. No definition, database or stored receipt migration is required.

For automation, GET `/api/providers/declarative-connectors/resolve?symbol=AAPL&priceBasis=raw&currency=USD`.
For each eligible evaluation, join its `sourceId`, a literal `@` and its full
`instanceRevision` (`sha256:` plus 64 hexadecimal digits). Supply those strings in order
as `sourcePolicy.pinnedSources` on the normal backfill request, or URL-encode the
comma-separated list as `pin` on a second resolution. Keep the same use, dates, basis,
currency, market and completeness. For example, given a resolution response in JavaScript,

```js
const pins = decision.evaluations.filter(e => e.eligible).sort((a, b) => a.rank - b.rank)
  .map(e => {
    if (!e.instanceRevision) throw new Error("Resolve on a revision-aware server");
    return e.sourceId + "@" + e.instanceRevision;
  });
if (!pins.length) throw new Error("No eligible source");
const sourcePolicy = { use: "research", priceBasis: "raw", currency: "USD", pinnedSources: pins };
```

A named provider can only confirm or refuse itself. A composite can try another
eligible pin. Include only approved revisions for strict routing. A bare name continues
to follow the loaded configuration and is appropriate for native providers with no
instance revision. The list limit is 32 choices per request, independent of registry
size. Do not combine a qualified pin and another entry for the same instance. The
separator `@` is reserved in policy pins. Rename any custom native pin containing it
before upgrading. Old workers cannot match qualified pins to bare declarative names.

`revision-matched` confirms one check. `revision-mismatch` or `revision-unavailable`
excludes the source. Review changes and resolve again. Never strip a failed pin to
retry. A change to priority, environment, definition or secret reference can change
the digest. Rotation of a secret value under the same reference does not. A pin checks
the loaded provider, without hot-reloading files, granting rights, freezing dynamic
Security Master results or guaranteeing the vendor will return identical data. For
reproduction retain permitted observations and verify the original receipt. See the
[architecture review and roadmap](provider-orchestration-review.md).

For scheduled or queued jobs with any revision pin, choose full backfill and
disable both `SkipExistingData` and `FillGapsOnly`. The archive gap scan sees dates
without verifying the source revision, so these jobs reject either shortcut.
On-demand checkpoint resume uses a separate `policy-revision-v1` feed for qualified
pins. The first run reacquires dates recorded under the old ambiguous label.
Bare and unpinned policies retain their existing checkpoint keys.

### Purpose-specific completeness

`HistoricalSourceRequirement.Completeness` (policy field `completeness`) states how complete an
acquisition must be. When omitted, the use decides:

| Requirement | Default for | Behavior |
| --- | --- | --- |
| `allowPartial` | `research`, `display` (and `backtest` by explicit choice) | An explicitly partial acquisition is served with read status `partial` and its attestation |
| `complete` | `backtest`, `valuation`, `redistribution` | A partial acquisition is refused (`incomplete`) and the next **eligible** source is asked; unattested compiled adapters are still served, labelled `unattested` |
| `attested` | opt-in | Only acquisitions attested complete with a retained receipt are served |

`valuation` and `redistribution` can never state `allowPartial` (the policy fails validation and
resolution throws). For those uses an evidence-retaining source whose receipt could not be written
is refused (`evidence-retention-failed`); for exploratory uses it is served with that flag. The same
holds for an empty answer: it counts as evidence of absence for those uses (and under `attested`,
which also needs a retained receipt) only when its receipt was retained.
Observations from different sources are never combined, and an incompatible source is never asked
because the compatible ones were partial: when no eligible source is complete the read status is
`incomplete` and a source-policy backfill fails the symbol. Under `complete` or `attested`, a source
whose configured instrument map covers only part of the window is not asked at all. An instance with
`InstrumentSource: securityMaster` is still asked, because its external windows are combined only at
acquisition; any sessions still unresolved then make its attestation partial.

`ReadAsync(requirement, expectedSessions)` accepts the sessions the consumer's calendar expects.
Refusals that fall only on other days (a placeholder row a vendor publishes for an exchange holiday)
then do not make the acquisition incomplete, and the result's `Coverage` reports expected, observed
and missing sessions. A missing session (no trade, a provider-specific closure) is reported, never
treated as an acquisition defect by itself. Each `HistoricalSourceAttempt` carries the
`AcquisitionStatus` (`complete`, `partial`, `empty`, `unattested`, `unavailable`, `invalid`,
`rate-limited`, `evidence-retention-failed`) and the attestation; caller cancellation propagates and
is never recorded.

### Health-aware ordering

When a source's health is known (`HistoricalSourceCandidate.Health`, from
[instance health](#5a-instance-health-from-receipts)), eligible sources are ordered healthy or
unassessed first, then `degraded` (finding `source-degraded`), then `failing` (finding
`source-failing`). These findings never block:

- health cannot make an incompatible source eligible, and a compatible source is never excluded
  because of past failures. A failing instance stays a last resort, and its next successful
  acquisition is how it recovers;
- pinned order is never changed by health (finding `source-failing-pinned`), because pinning exists
  to reproduce a result from named sources.

`ResolvedHistoricalSourceReader.ReadAsync` and `ResolveAsync` read each declarative instance's
retained receipts once per reader (one backfill run under a source policy) and order by that
snapshot; pass `observeHealth: false` to order by priority alone. Unreadable evidence leaves a
source unassessed. The resolve preview API applies the same ordering and reports the scope
`declarative-instances+health` when the host retains evidence. Compiled adapters have no receipts,
so they are unassessed.

### Backfill under a source policy

Manual and scheduled backfills accept an optional `HistoricalSourcePolicy` (`priceBasis`,
`currency`, `use`, `market`, `pinnedSources`):

- API: `POST /api/backfill/run` (and the other `BackfillRequestDto` routes) take a
  `sourcePolicy` object; `BackfillRequest.SourcePolicy` in code.
- Schedules: `BackfillSchedule.SourcePolicy` is copied into every job it creates
  (`BackfillJobOptions.SourcePolicy`), and the queued-job worker serves those jobs through the
  same gate.

With a policy, the run is served by `SourcePolicyHistoricalDataProvider`: a named composite
contributes its underlying providers, any other named provider is the only candidate (the policy
confirms or refuses it). Only eligible sources are asked, returned bars are checked again, and a
symbol no eligible source can serve fails with `HistoricalSourceUnavailableException` naming every
excluded source and its blocking findings. Composite health ordering, rate-limit rotation and
cross-validation do not apply to such runs, and coverage is recorded under the feed
`policy:basis=...;currency=...;use=...` (plus `;completeness=...` only when stated, so existing
feeds keep their label), so it never satisfies a resume without the policy (or the reverse). The
gate passes the host's session calendar to the reader, so non-trading refusals are judged as above.
Policies apply to daily bars only.

Without a policy, routing is unchanged, but backfill no longer reports a symbol as `Pass` when the
acquisition that served it was attested partial on expected sessions: the validation signal is a
warning naming the source and its refusals (`Provider acquisition was explicitly partial: ...`).
Admitted bars are still written, and coverage records only observed sessions, never a session on
which the acquisition refused rows (or any of that acquisition's requested window when a refusal
carries no date; other partitions keep their coverage), so
resuming from a checkpoint reacquires those sessions and repeats the warning rather than skipping
the symbol as passed. Composite routing reports such an acceptance as `completed-partial`
(progress status and routing-attempt reason) instead of `completed`; when every source is stale and
the freshest stale result is accepted, its acquisition evidence is reported the same way and the
refusals are appended to the `stale-data-accepted` detail.

### Compiled providers: declared basis and operator declarations

`IHistoricalDataProvider.DeclaredDailyPriceBasis` states the basis a compiled provider's daily bars
are expected to have: Tiingo, Yahoo Finance and Alpha Vantage `FullyAdjusted` (their daily bars
prefer the adjusted set; rows without it fall back to another basis and are then refused by a
consumer that requires fully adjusted bars), Polygon, Finnhub and Twelve Data `SplitAdjusted`.
Others declare nothing (`Unknown`) and are excluded whenever a basis is required. A declaration
is an expectation, never trusted alone: every returned bar's basis is checked.

Polygon also implements daily acquisition evidence. Its compiled stock adapter uses the
same dated instrument map, attestation and sealed receipt store. A rejected acquisition
withholds all bars even under exploratory policy. See [Polygon stock aggregates](../reference/provider-validation-matrix.md#polygon-stock-aggregates).

Licences differ by organization, so permitted uses and currency for compiled providers are
operator configuration, not code:

```json
{ "Backfill": { "SourceDeclarations": [
  { "ProviderId": "tiingo", "PermittedUses": ["research", "backtest", "display"], "Currency": "USD" }
] } }
```

An unreadable use is dropped rather than widening access; omitting `PermittedUses` keeps the
internal-use default.

`ResolvedHistoricalSourceReader` (in `Meridian.Infrastructure`) serves a requirement from native
adapters and declarative instances: it asks eligible sources in order, fails over only inside the
eligible set, takes bars from one source per request (never merging sources), and checks returned
bars again. Bars for another symbol, another basis than required, or sessions outside the request
are refused as `refused-observations` and the next eligible source is asked. Native adapters do not
declare a basis before acquisition, so a request that requires a basis excludes them unless the
host supplies a declared candidate for them. Cancellation propagates to the source being asked.

### Usage rights at the export boundary

`POST /api/export/analysis` takes an optional `intendedUse` (`research` by default, or `backtest`,
`display`, `redistribution`, `valuation`). For a request with an intended use, `AnalysisExportService`
copies the selected inputs into a private temporary directory, checks every provider identity,
and exports from those same copies. Allow temporary space for the selected input files.
The service removes the copies when the request ends. Disabling acquisition leaves a connector's
configured rights in force for retained records. An unreadable configuration blocks the export.
Declare each retained source ID separately when the historical and streaming feeds use different
names. Each permitted use must be a single named value. Under `BySource`, it also checks the folder
identity. A folder can identify a record without a source. When the two disagree, both providers
must permit the intended use. The service evaluates each provider against the declarations
above (`ExportUsageRightsEvaluator`, fed by `ConfiguredExportEntitlementCatalog`):

| Source | Internal use (research, backtest, display) | Redistribution or valuation |
|---|---|---|
| Declared and the use is listed | `entitled` | `entitled` |
| Declared and the use is not listed (including an empty list) | `not-entitled`, refused | `not-entitled`, refused |
| Not declared | `assumed-internal`, proceeds | `rights-not-established`, refused |
| Records name no provider | `unattributed`, proceeds | `unattributed`, refused |

A refused export writes no output directory, returns `status: "usage-rights-review-required"` and
the full assessment in `usageRights`, and names the review path: confirm the provider's terms and
record the use here or in the instance's `permittedUses`. A permitted export writes the assessment
into `lineage_manifest.json` so the artifact carries the rights it left under.
`GET /api/export/usage-rights?symbols=&eventTypes=&startDate=&endDate=&use=` returns the same
assessment without writing anything. The browser reporting export result shows each source's
outcome.

The check reflects operator declarations; Meridian does not read or verify provider agreements,
and a permitted assessment is not a licence confirmation. Two declarations for one provider keep
only the uses both list. Callers of `AnalysisExportService` that set no `IntendedUse` (the CLI and
older in-process callers) are not checked, and the lineage manifest says `not-evaluated`. Ledger,
strategy-package and research-package exports are not covered.

## 5. Provenance and reproducibility

When the host registers an `IDeclarativeConnectorEvidenceStore` (the standard host does, under
`<dataRoot>/_providers/declarative/`), every activated instance retains:

- **Its configuration revision**, once, before its first receipt:
  `revisions/<instance-revision>.json`. The record holds the credential-free definition, base URL,
  environment, secret *name*, priority and private-network permission. It is immutable and verified
  on read: the definition must hash to the definition revision, and the definition plus instance
  settings must hash to the instance revision.
- **A sealed receipt per acquisition**: `receipts/<instanceId>/<yyyy-MM>.jsonl`, appended and
  flushed before the request returns. A receipt names the instance, connector, both revisions,
  the requested and provider symbols and range (a request that spans an identifier change records
  every part as `SYMBOL@from..to` joined by `;`), the outcome (`complete`, `partial`, `empty`,
  `rejected`, `unresolved` or `failed`), row counts, rejection counts per reason code with up to 20 samples, the first and
  last admitted session, the declared basis and currency, a digest of the admitted bars and a digest
  of the raw response pages. Response bodies themselves are not retained (licensing). Refused
  responses are retained too, so an operator can see why a source supplied nothing.

Evidence is append-only. Disabling an instance or removing it from configuration never deletes it;
the catalog lists removed instances under `retainedOnlyInstanceIds` and their revisions and
receipts stay readable. A receipt or revision whose content no longer matches its digest is never
returned as evidence; receipts are counted under `unverifiableEntries` instead.

Two checks build on the receipts:

- `DeclarativeConnectorEvidence.Verify(receipt, bars)` tells a research replay or report whether the
  bars it read back are exactly the observations the receipt admitted. The digest ignores decimal
  scale, symbol case, ordering and the `Source` label, but not the price basis: the same numbers on
  another basis are a different observation.
- `DeclarativeConnectorEvidence.FindObservationRevisions(receipts)` finds repeated requests that
  admitted different observations, and attributes each change to `provider-revised` (same instance
  revision) or `configuration-changed` (Meridian's own configuration changed). Refused acquisitions
  are skipped, so an outage is not reported as a correction. Both observation sets stay retained.

Evidence writes use the instance identity and never a secret. A store failure is logged and
counted (`EvidenceRetentionFailures`) but does not fail the acquisition, because the bars still
carry the instance as `Source`. Receipts describe acquisitions; they are not accounting records and
do not change ledger or valuation authority.

Requests that fail before a response can be admitted are retained too, with outcome `failed` and
one stable code: `authentication-failed` (401/403), `throttled` (429), `timeout`, or
`transport-failed` (any other HTTP status or network error). The detail is fixed text, never the
exception message, which could echo a request URL. Cancellation by the caller is not a provider
failure and leaves no receipt.

## 5a. Instance health from receipts

`DeclarativeInstanceHealth.Assess` (in `Meridian.ProviderSdk.Declarative`) derives an instance's
health from its newest retained receipts (default 50). It never contacts the provider, so it
spends no quota and cannot be satisfied by a provider that answers probes differently from real
requests.

| Status | Meaning |
| --- | --- |
| `no-evidence` | No retained receipt |
| `healthy` | The latest acquisition admitted data and no signal is raised |
| `degraded` | The latest acquisition admitted data but a signal needs attention, or it was refused after earlier successes |
| `failing` | Three consecutive acquisitions admitted nothing, or the instance has never admitted anything and the latest attempt was refused or failed |

| Signal | Raised when |
| --- | --- |
| `shape-drift` | Structural refusals (`malformed-response`, `missing-field`, `invalid-date`, `non-numeric`) follow a clean acquisition under the **same** instance revision: the provider changed its response |
| `configuration-regression` | The same refusals follow a change of instance revision: compare the two retained revisions before blaming the provider |
| `authentication-failing`, `throttled`, `transport-failing` | The latest receipt is `failed` with the corresponding code |
| `high-refusal-rate` | Refused rows exceed 5% of received rows across the window |
| `unresolved-instruments` | Acquisitions asked for sessions the instance has no provider identifier for |
| `stale` | Optional (`StaleAfter`): no admitting acquisition within the given age |

`PartialAcquisitions` counts receipts in the window with outcome `partial`. It is diagnostic only
and does not change the status.

A clean acquisition after drift clears the drift signal. Health orders eligible sources during
source resolution (see [health-aware ordering](#health-aware-ordering)); it never changes
eligibility, disables an instance, alters stored bars or touches accounting records.

## 5b. Corporate actions through configuration

A definition that already declares `historicalBars` can add a `corporateActions` capability (shown
here with only the added top-level properties) for
cash dividends and share splits. It uses the instance's credential, host confinement, request
budget, concurrency gate and instrument map. Every instance whose definition declares it is
published as an ordinary `ICorporateActionProvider`, so Security Master corporate-action ingest
(`CorporateActionIngestOrchestrator`) fans out to it with no provider-specific code.

```json
{
  "upstreamLineage": "acme-prices",
  "corporateActions": {
    "path": "/v1/actions/{{symbol}}",
    "query": { "from": "{{startDate}}", "to": "{{endDate}}" },
    "rowsPath": "$.events",
    "fields": {
      "type": "$.kind", "exDate": "$.ex", "recordDate": "$.record", "payableDate": "$.pay",
      "cashAmount": "$.cash", "splitNewShares": "$.new", "splitOldShares": "$.old",
      "eventId": "$.id", "eventVersion": "$.rev", "symbol": "$.ticker"
    },
    "types": { "cashDividend": ["CD"], "split": ["FS", "RS"] },
    "pagination": { "type": "cursor", "cursorPath": "$.next", "cursorParameter": "page", "maxPages": 3 },
    "semantics": { "currency": "USD", "historyStart": "2020-01-01" }
  }
}
```

| Declaration | Rule |
| --- | --- |
| `types` | Provider type codes per family (case-insensitive). At least one family; a code may map to one family only. Rows with other codes are not admitted and are listed in the coverage as `NotRequested`. |
| `fields.exDate` | Required. All dates use `semantics.dateFormat` (default `yyyy-MM-dd`). |
| `fields.cashAmount` | Required for cash dividends. Absent or null is missing, never zero; zero declares no distribution. |
| Currency | `fields.currency` per row, or `semantics.currency`. A cash dividend of unknown currency is never admitted. |
| Split ratio | Exactly one of `splitFactor` (new shares per old share) or `splitNewShares` with `splitOldShares`. A ratio below one is a reverse split; 1-for-1 declares no split. The provider's own numbers are kept. |
| `semantics.historyStart` | Required. The first ex-date requested and the start of the recorded coverage; the end is today. |
| `eventId`, `eventVersion` | Optional. Retained as the observation's provider identity, so amendments (same ID, new version) are separate observations and Security Master keeps the revision chain. A version requires an ID. Without either field, security, action family and ex-date identify one event. Conflicting statements are withheld. |

Admission is fail-closed. A missing or malformed mapped value, a negative amount, a non-positive
ratio, another instrument, an invalid currency, or two different statements of one event (same
family, ex-date, ID and version) make the fetch `Partial`. Security Master ingest withholds any
history that is not `Complete`. Transport failures are explicit `Failed` outcomes (`unauthorized`,
`rate-limited`, `timeout`, `transport-error`, `invalid-response`); running out of `maxPages` is
`Incomplete`; an instance with no provider identifier for the period sends nothing and reports
`unresolved-instrument`. An instance that is registered but not activated (disabled at runtime or
missing its secret) answers `instance-not-activated` instead of an empty history.

Provenance: each observation carries the instance ID as `SourceProvider`, a canonical digest of that row as
`EvidenceHash`, `declarative:<instance>` as `EvidenceReference`, and the receive time.
The fetch coverage records `declarative:<instance>@<instance revision>` in `DataQuality`.
A priority change therefore preserves event replay identity. The instance revision is retained
in the evidence store before the observation is returned. Corporate-action fetches do not write acquisition receipts; the durable record is the
Security Master proposal inbox.

Authority: definition-backed observations are always `ReviewOnly`. A definition cannot certify
itself as acceptance-grade evidence, so these observations are staged for review and never append
to Security Master or reach the ledger by themselves.

### Upstream lineage and independent confirmation

`upstreamLineage` (optional, default `connectorId`) names the source a provider redistributes.
Security Master ingest counts independent confirmations by lineage, not provider ID: two instances
of one connector, or two connectors reselling one feed, are one confirmation. Proposals list every
agreeing provider in `AgreeingSources` and the distinct lineages in `IndependentLineages`; automatic
application compares `MinimumSourcesToApply` with the lineage count. Compiled providers can declare
`ICorporateActionProvider.UpstreamLineage`; when they do not, each provider is its own lineage, so
existing behavior is unchanged.

## 5c. Exchange-rate fixings through configuration

`fxFixings` describes a publisher that sets reference exchange rates once per publishing day, such as
a central bank. Each configured instance is published as an ordinary `IReferenceFxFixingSource`, so
`GET /api/reference-rates/*`, the pair resolver and the accounting FX rate-set editor use it with no
provider-specific code. A complete example is `config/connectors/example-rest-fx-fixings.json`.

```json
{
  "fxFixings": {
    "path": "/v1/fixings",
    "query": { "from": "{{startDate}}", "to": "{{endDate}}", "codes": "{{currencies}}" },
    "rowsPath": "$.fixings",
    "fields": { "date": "$.date", "currency": "$.code", "rate": "$.mid", "units": "$.per" },
    "semantics": {
      "baseCurrency": "PLN",
      "quotation": "basePerCurrency",
      "observation": "publishedFixing",
      "description": "Daily average rate, set around noon local time"
    }
  }
}
```

| Declaration | Rule |
| --- | --- |
| `semantics.quotation` | Required. `currencyPerBase`: the number is units of the listed currency for one base unit (the ECB's dollars per euro). `basePerCurrency`: the number is base currency for the listed currency (zloty per dollar). A rate's size never decides this. |
| `semantics.observation` | Must be `publishedFixing`. Quotes, bid or ask prices and indicative rates are refused. |
| `semantics.description` | Required. What the publisher fixes and when. Shown to the operator choosing a publisher and kept on each fixing. |
| Request window | `{{startDate}}` and `{{endDate}}` are both required, so a date without a row is a date without a fixing. `semantics.maxWindowDays` (11-366, default 366) is the longest window sent. |
| Currencies in the request | `{{currencies}}` sends comma-separated codes in one request; `{{currency}}` sends one request per currency; neither means the publisher returns its whole table. |
| Row layout | Either `rate` with `currency` (one fixing per row; `currency` may be omitted with `{{currency}}`), or `rates` with a path per currency (one date per row), for example `"rates": { "USD": "$.FXEURUSD.v" }`. |
| `fields.units` | For publishers that quote small currencies per 10, 100, ... units. Only with `basePerCurrency`. The rate is stated for one unit; the published number and its units stay in the evidence. |
| `fields.baseCurrency` | Optional. When mapped, every row must name the declared base currency. |

Admission is all-or-nothing. A response with an unreadable date, a rate that is missing or not a
positive number, unknown units, two different rates for one date, another base currency, a currency
that was not requested, or a mapped currency column that no row has is refused with nothing accepted.
An explicit null is a date the publisher did not fix: it is counted in `excludedRowCount`, is never
zero, and no other date's rate is used for it.

**Entitlement.** Fixings are read to prepare accounting rates, so the instance must list `valuation`
in `PermittedUses`. Without it nothing is sent and the source's notes say why.

**Provenance.** Each fixing's series key is `<instance>@<instance revision> <base>/<quote>`, and the
evidence text an operator approves carries it with the published number and the response digest. The
instance revision is retained before a fixing is returned; if it cannot be retained, no fixing is
returned. Removing the instance later leaves approved rates and the retained definition readable.
With `{{currency}}`, the digest covers the per-currency response digests in request order.

**Authority.** A fixing is an observation. It fills a quote; only the operator's approval of the rate
set makes it an accounting rate.

**Environment.** An instance whose `Environment` is not `production` shows that label beside its name
wherever a publisher is chosen.

**Several publishers.** `GET /api/reference-rates/fx/*` needs `source` once more than one publisher is
connected, and answers 400 with the names when it is missing. Meridian never picks one, because
publishers fix different rates for the same date.

Preview a definition offline by sending `currencies`, `from` and `to` instead of `symbol` to
`POST /api/providers/declarative-connectors/preview`; admitted fixings are returned in `fxFixings`.

Not supported: pagination (the response must hold the whole window), CSV, intraday or forward rates,
and acquisition receipts. Because no receipt is written, instance health does not cover fixings.
Interest-rate fixings are a separate capability, described next.

## 5d. Interest-rate fixings through configuration

`rateFixings` describes a publisher that sets reference interest rates once per publishing day: an
overnight index, a term rate, a policy rate. Each configured instance is published as an ordinary
`ISecurityRateObservationProvider`, beside the built-in New York Fed source. The loan index review
(`GET /api/loans/index-fixings/published`), observed bond fixings, Security Master rate
observations and `GET /api/reference-rates/sources` use it with no provider-specific code. A
complete example is `config/connectors/example-rest-rate-fixings.json`.

```json
{
  "rateFixings": {
    "path": "/v1/rates/{{series}}",
    "query": { "from": "{{startDate}}", "to": "{{endDate}}" },
    "rowsPath": "$.observations",
    "fields": { "date": "$.date", "value": "$.rate", "series": "$.code" },
    "series": {
      "SONIA": { "code": "IUDSOIA", "unit": "percent", "currency": "GBP", "description": "Sterling Overnight Index Average" }
    },
    "semantics": {
      "observation": "publishedFixing",
      "authority": "administrator",
      "dateMeaning": "effectiveDate",
      "publicationLagBusinessDays": 1,
      "description": "Published at 09:00 London on the next business day"
    }
  }
}
```

| Declaration | Rule |
| --- | --- |
| `series` | Required, 1-100 entries keyed by the name Meridian users ask for. Names ignore case. Only declared series can be requested. |
| `series.<name>.unit` | Required. `percent` (5.25), `fraction` (0.0525) or `basisPoints` (525). A rate's size never decides this. Index levels are not rates and are refused. |
| `series.<name>.currency` | Required ISO 4217 code. Consumers refuse a fixing whose currency differs from the loan's or bond's. |
| `series.<name>.code` | The provider's own code, sent as `{{series}}`. Defaults to the series name. |
| `semantics.observation` | Must be `publishedFixing`. Forecasts, quotes, yields and economic statistics are refused. |
| `semantics.authority` | Required. `administrator`: the source is the rate's own publisher of record. `distributor`: it redistributes another publisher's rate. See **Authority** below. |
| `semantics.dateMeaning` | Must be `effectiveDate`: each row is dated by the day the rate applies to. A source dated by publication day is refused, because moving it back needs the publisher's calendar. |
| `semantics.publicationLagBusinessDays` | Optional, 0-5. Shown to operators so a missing latest date is understood. No date is moved by it. |
| `semantics.description` | Required. What the publisher fixes and when. |
| Request window | `{{startDate}}` and `{{endDate}}` are both required. `semantics.maxWindowDays` (1-366, default 366) is the longest window sent. |
| `{{series}}` | Required when more than one series is declared, so each request asks for one of them. |
| `fields.series` | Optional. When mapped, every row must carry the requested code; a row for another series refuses the response. |

Admission is all-or-nothing. A response with an unreadable date, a rate that is missing or not a
number, two different rates for one date, a date stated both as a rate and as null, a row for
another series, or a rate dated more than one day after today is refused with nothing accepted. An
explicit null is a date the publisher did not fix: it is absent from the result, is never zero, and
no other date's rate is used for it. A rate may be negative or zero.

**Entitlement.** Fixings set accrual rates, so the instance must list `valuation` in
`PermittedUses`. Without it nothing is sent and the source's notes say why.

**Authority.** Reading and comparing are always allowed. Recording a fixing as a loan index fixing
or retaining it as a bond's observed fixing is refused for a source declared `distributor`, with the
reason. `authority` is the statement of the operator who writes the definition; Meridian cannot
check it against the publisher. It is part of the definition, so it is covered by the retained
revision each fixing cites. Recording still needs its own permission and the operator's selection of
dates; a configured source records nothing by being connected.

**Provenance.** Each observation's transformation text is
`none (publisher value as published); <instance>@<instance revision>`, its original text is kept
beside the parsed value, and the instance revision is retained before a fixing is returned. If it
cannot be retained, no fixing is returned.

**Names.** A source is addressed by its instance ID. Discovery refuses an instance that takes a
built-in provider's name (such as `nyfed` or `fred`) or repeats another instance's, so a configured
source never answers under another source's name. A series name starts with a letter or digit, and
neither it nor `code` may contain `..`, so a code can never address another path of the host.

Preview a definition offline by sending `rateSeries`, `from` and `to` instead of `symbol` to
`POST /api/providers/declarative-connectors/preview`; admitted fixings are returned in
`rateFixings`, with the count of dates the publisher did not fix.

Not supported: pagination, CSV, a publication timestamp per row, vintages and revisions (a changed
value is simply what the publisher now states), several series in one response, yield curves, and
acquisition receipts. Because no receipt is written, instance health does not cover fixings.

### Bank of Canada CORRA

The [CORRA definition](../../config/connectors/bank-of-canada-corra.json) reads the Bank of
Canada Valet observations for the Canadian Overnight Repo Rate Average. Use series `CORRA`
and a window of at most 93 days. The connector requests Valet series
[`AVG.INTWO`](https://www.bankofcanada.ca/valet/observations/AVG.INTWO/json?recent=1).
The path `$["AVG.INTWO"].v` reads its literal key. The rate is a CAD percentage. The observation date is the
effective date, and publication normally follows on the next business day. Source access,
registration and fixing approval remain separate.

Preview with a synthetic response before enabling an instance.

```json
{"observations":[{"d":"2026-12-04","AVG.INTWO":{"v":"2.4100"}},{"d":"2026-12-07","AVG.INTWO":{"v":"2.4300"}}]}
```

Check the two dates and the original value strings. Leave the weekend absent. A missing or
invalid rate must never turn into a zero fixing. Confirm the current
[Valet response format and terms](https://www.bankofcanada.ca/valet/docs) before any live use.
The USD margin comparison uses a separate SOFR Index source.

To verify both public feeds through Meridian, run the following checks with network access.
They request 1–5 June 2026, require no credentials and write no observations.

```sh
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter 'Category=LiveProvider&FullyQualifiedName~PublicReferenceRateLiveTests'
```

## Conformance kit for daily-bar providers

`tests/Meridian.Tests/Infrastructure/Providers/Conformance/HistoricalDailyBarConformanceSuite.cs`
states the guarantees every `IHistoricalDataProvider` must meet for daily bars, whatever builds it:
bars for the requested instrument and sessions, ordered and unique; a declared basis honored on
every bar; an absent price never admitted as a bar or a zero; 401, 403, 500 and 429 never reported
as success with bars (429 must fail, so routing can wait or rotate); malformed payloads never
yielding bars; caller cancellation propagating, including from a hung provider. A provider author
subclasses it with a factory over `ScriptedProviderTransport` (in-memory, deterministic) and a
renderer for the vendor's wire format. It runs today for a declarative JSON instance, a declarative
CSV instance and Stooq (compiled CSV).

## Security boundaries

- HTTPS only. Plain HTTP is accepted only for a loopback host with `AllowPrivateNetwork`.
- No credentials, query or fragment in `baseUrl`; no `..`, `//`, `?`, `#`, `%`, `@` or scheme in
  `path`; only the placeholders each capability declares (`{{symbol}}`, `{{startDate}}`, `{{endDate}}`, and `{{currency}}`, `{{currencies}}` or `{{series}}` for fixings); all substituted values are
  URL-encoded; symbols that could escape the endpoint (`..`, `/`, `?`, `#`) are refused.
- Requests are confined to the definition's host and path prefix. Redirects are never followed.
  Pagination sends a cursor as a query parameter; next-page URLs are never followed.
- Without `AllowPrivateNetwork`, base URLs that are private, loopback or link-local addresses are
  refused at validation, and the connection handler refuses hosts whose DNS answers resolve only
  to such addresses (cloud metadata, internal services). Direct connections use only the approved
  public addresses. For an HTTPS tunnel, Meridian checks the destination against local DNS and
  verifies that the host assigned the requested proxy. Mixed public and private answers are refused
  for a proxied destination. The proxy performs final resolution and must enforce its own egress
  restrictions. A connector cannot choose a proxy or change the tunnel destination header.
- `GET` only. Unknown properties are rejected, so a definition cannot declare order submission,
  transfers or any other capability schema version 1 does not define. Declaring a capability grants
  nothing: the only runtime capabilities are read-only daily bars, read-only and review-only
  corporate-action observations, and read-only exchange-rate fixings.
- Query-parameter secrets are redacted from request logs. Credentials are never in diagnostics,
  provenance or exports.
- Response size, timeout, page count, request budget and concurrency are bounded by the definition
  within fixed ceilings (32 MiB, 30 s per attempt, 1000 pages, 16 concurrent requests).

## Resource governance

- Discovery validates definitions only: it opens no connection and reads no secret. One hundred
  instances register in milliseconds (covered by a test).
- Instances of one provider type share one pooled HTTP handler and one concurrency gate
  (`maxConcurrentRequests`) per host.
- `rateLimit.scope`: `credential` (default) shares a budget between instances presenting the same
  secret; `connector` shares one budget across all instances; `instance` gives each its own.
  Budgets use the existing `RateLimiterRegistry`. Instances that share a budget must declare the
  same limits; a conflict is rejected with `conflicting-shared-budget`.

### Pagination and acquisition limits

A cursor-enabled definition's `maxPages` covers the whole acquisition, including all
effective-dated instrument mappings. Each new identifier starts its own cursor sequence.
A missing, null or empty cursor ends that sequence. String and numeric tokens are opaque.
An invalid cursor type, a repeated token within one sequence, or work remaining at the
page limit rejects the entire acquisition. Inspect the receipt for `invalid-cursor`,
`repeated-cursor` or `page-limit`. Cursor values are excluded from these diagnostics.

Across all response pages, one acquisition accepts up to 64 MiB of response content and
250,000 source rows. These ceilings also apply to offline preview. Exceeding either
ceiling yields `acquisition-byte-limit` or `acquisition-row-limit`. Connections without
pagination can request one page for each mapped interval up to 1,000 pages in total.
These bounds apply per acquisition and count source content before deduplication.
Actual memory usage includes JSON and financial objects and can exceed the wire size.

**Compatibility.** Earlier versions could return the first pages as a successful series
when the page limit interrupted pagination. Affected connectors now return a refusal to
backfill and retain a rejected receipt. Narrow the requested date range or adjust a verified
vendor page budget. Review older receipts separately when historical coverage matters.
Existing definitions, stored bars and receipt digests require no migration.

## Limits of schema version 1

- Daily historical bars over REST (JSON or CSV pages), plus cash dividends and splits (JSON) for definitions that also
  declare bars, and exchange-rate fixings (JSON) with or without bars. No corporate-action-only definitions, other corporate-action families (spin-offs,
  mergers, rights), intraday, quotes, trades, reference data, accounts, positions or execution.
- Upstream lineage is applied to corporate-action confirmation only; daily-bar source agreement
  does not read it yet.
- No OAuth flows; bearer, header and query secrets only.
- No XML, GraphQL, WebSocket, SFTP or SQL, and no local-file transport. CSV pages cannot be
  paginated, and corporate actions are JSON only.
- Health ordering applies to sources resolved under a requirement (preview and policy backfills).
  Composite failover without a policy keeps its own health ordering and does not read receipts.
- Receipts are retained beside the data root, not inside stored bar files; linking a stored bar back
  to its receipt is by instance (`Source`), symbol and session range. Receipt files are not rotated
  or compacted yet.
- Instances are configured in `appsettings`, not through the provider-connection UI. The operator
  API registers nothing (validate and preview included). The browser supports catalog review, source
  resolution, offline daily-bar preview and definition export.
- The resolve preview API covers configured declarative instances only; compiled providers are
  evaluated when a backfill runs under a policy.
- Backfills without a source policy still use composite priority failover; there is no default
  policy per host yet.

See `docs/architecture/universal-provider-connectivity-assessment.md` for the roadmap.


For the candidate HTTP-level test harness and its relationship to the existing conformance suite and governed acquisition evidence, see [offline provider simulation and certification](provider-simulation-certification.md).
