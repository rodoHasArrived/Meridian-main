# Declarative Connectors: Adding a Historical Provider Through Configuration

**Status:** active (schema version 1, daily historical bars only)
**Owner:** core-team
**Reviewed:** 2026-12-07

## What this is

A declarative connector lets an operator or developer add a REST/JSON historical-price provider
that Meridian has never seen, without writing or compiling C#. You write a definition file that
describes the API and its financial meaning, add one or more provider instances to configuration,
and restart. Each instance becomes an ordinary `IHistoricalDataProvider`, so backfill, composite
failover, coverage resume and every downstream consumer use it unchanged.

| Concept | Where it lives | Example |
| --- | --- | --- |
| Provider type | definition file, `connectorId` | `acme-prices` |
| Provider instance | `Backfill.DeclarativeConnectors[]`, `InstanceId` | `acme-us`, `acme-sandbox` |
| Credential | secret store, by `secretReference` name | `MERIDIAN_CONNECTOR_SECRET__ACME_API_KEY` |
| Definition revision | computed `sha256:` of the definition | recorded on every acquisition |
| Instance revision | computed `sha256:` of definition + instance settings | recorded on every acquisition |

The instance ID is the provider name used by routing and the `Source` written on every admitted
bar. Keep it stable across restarts; change it only when you mean a different source.

Code: `src/Meridian.ProviderSdk/Declarative/` (contract, validation, export) and
`src/Meridian.Infrastructure/Adapters/Declarative/` (runtime and provider).
Tests: `tests/Meridian.Tests/Infrastructure/Providers/Declarative/`.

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

### Mapping rules

Paths are a constrained subset: `$` then `.name` or `[index]` segments (at most 16). There are no
wildcards, filters, recursion or scripts. `fields.symbol` is optional but recommended: when mapped,
rows for another instrument are rejected.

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
eligible provider. An empty array is an explicit `empty` outcome. `LastAcquisition` and the
`AcquisitionCompleted` event expose the full evidence: provenance, pages, rows received, admitted
bars and every rejection with its reason.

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

## Security boundaries

- HTTPS only. Plain HTTP is accepted only for a loopback host with `AllowPrivateNetwork`.
- No credentials, query or fragment in `baseUrl`; no `..`, `//`, `?`, `#`, `%`, `@` or scheme in
  `path`; only `{{symbol}}`, `{{startDate}}`, `{{endDate}}` placeholders; all substituted values are
  URL-encoded; symbols that could escape the endpoint (`..`, `/`, `?`, `#`) are refused.
- Requests are confined to the definition's host and path prefix. Redirects are never followed.
  Pagination sends a cursor as a query parameter; next-page URLs are never followed.
- Without `AllowPrivateNetwork`, base URLs that are private, loopback or link-local addresses are
  refused at validation, and the connection handler refuses hosts whose DNS answers resolve only
  to such addresses (cloud metadata, internal services). Behind an outbound proxy the target host
  name is checked against local DNS and the proxy performs the final resolution.
- `GET` only. Unknown properties are rejected, so a definition cannot declare order submission,
  transfers or any other capability schema version 1 does not define. Declaring a capability grants
  nothing: the only runtime capability is read-only daily bars.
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

## Limits of schema version 1

- Only daily historical bars over REST/JSON. No intraday, quotes, trades, corporate actions,
  reference data, accounts, positions or execution.
- No OAuth flows; bearer, header and query secrets only.
- No CSV, XML, GraphQL, WebSocket, SFTP or SQL transports.
- Definition revisions are recorded on every acquisition but there is no durable revision-history
  store yet, and acquisition evidence is held in memory (`LastAcquisition`, `AcquisitionCompleted`)
  rather than persisted next to stored bars.
- Instances are configured in `appsettings`, not through the provider-connection UI.

See `docs/architecture/universal-provider-connectivity-assessment.md` for the roadmap.
