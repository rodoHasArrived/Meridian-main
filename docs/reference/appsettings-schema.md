---
title: Appsettings Schema Reference
status: active
owner: core-team
reviewed: 2026-06-02
audience: developers-and-operators
---

# Appsettings Schema Reference

This page documents the canonical schema sources for runtime configuration:

- [`config/appsettings.sample.json`](../../config/appsettings.sample.json) (human-readable example)
- [`config/appsettings.schema.json`](../../config/appsettings.schema.json) (machine-validated schema)

Use this page when you need to map configuration sections to high-impact operational behavior.

## Schema Sources and Validation

| Source | Purpose |
|---|---|
| `config/appsettings.sample.json` | Operator/developer template with safe defaults and comments. |
| `config/appsettings.schema.json` | JSON schema used to validate allowed top-level sections and field shapes. |

## High-Impact Sections

| Section | Why it matters | Typical env override path |
|---|---|---|
| `DataSource` / `DataSources` | Chooses live/offline provider routing and failover posture. | `MDC_DATASOURCE` |
| `Backfill` | Controls historical import, retry policy, scheduling, and [shared provider budgets](../operators/provider-backfill-operations.md#provider-administrator-budgets). | Explicit aliases such as `MDC_BACKFILL_ENABLED`, `MDC_BACKFILL_PROVIDER`, `MDC_BACKFILL_FROM`, and `MDC_BACKFILL_TO`. |
| `Storage` | Controls retention, partitioning, and storage pressure behavior. | `MDC_STORAGE_NAMING`, `MDC_STORAGE_PARTITION`, `MDC_STORAGE_RETENTION_DAYS`, `MDC_STORAGE_MAX_MB`. |
| `Compress` | Top-level JSONL gzip setting; this is not `Storage.CompressOutput`. | `MDC_COMPRESS`. |
| `TenantScopeEnforcement` | Defaults to `fail-closed`; retained-data readiness must pass before serving scoped work. Explicit `deployment-boundary` is temporary single-company migration compatibility. Requires restart. | `MERIDIAN_TENANT_SCOPE_ENFORCEMENT` |
| `IB`, `IBClientPortal` | Controls broker connectivity and execution-adjacent account surfaces. | Explicit aliases such as `MDC_IB_HOST`, `MDC_IB_PORT`, `MDC_IB_CLIENT_PORTAL_ENABLED`, and `MDC_IB_CLIENT_PORTAL_BASE_URL`. |
| `Alpaca`, provider blocks under `Backfill:Providers` | Provider-specific data/credential posture. | `MDC_ALPACA_*`, provider-specific keys |
| `SecurityMasterWorkbench` | Controls governed-write conflict-authority source precedence for Security Master passport edits. | n/a |
| `Serilog` | Logging levels (`MinimumLevel` as a level, or `Default` plus `Override` by source prefix) and `JsonFile`, which adds a newline-delimited JSON log. Sinks are configured in code; `WriteTo` is ignored with a startup warning. | `MDC_DEBUG`, `MDC_LOG_LEVEL`, `MDC_LOG_JSON` |
| `Tracing` | Explicit opt-in tracing, exporter destinations, sampling, and shutdown flush. Requires restart. | Runtime `Tracing` section; exporters are not enabled by `OTEL_*` variables. |

The supported aliases and their precedence are listed in [Environment Variables](environment-variables.md)
and implemented by [`ConfigEnvironmentOverride`](../../src/Meridian.Core/Config/ConfigEnvironmentOverride.cs).
Do not infer arbitrary environment names from section names: its generic `MDC_` path only applies
the branches implemented by the override service. Other settings may be read by host configuration
or dedicated runtime services instead.

## Alpaca option observation feeds

| Field under `Alpaca` | Default | Contract |
| --- | --- | --- |
| `OptionsFeed` | `null`, resolved to explicit `indicative` | `indicative` or `opra`; sent on every options request. Empty, misspelled and unsupported values refuse. An OPRA request never retries against indicative data. |
| `OptionsUnderlyingFeed` | `iex` | Independent source for the underlying stock's latest trade: `iex`, `sip` or `delayed_sip`. The underlying observation retains its own timestamp and feed. |

These choices are pinned when the provider is constructed and require restart to change.
The matching environment overrides are `MDC_ALPACA_OPTIONS_FEED` and
`MDC_ALPACA_OPTIONS_UNDERLYING_FEED`. The provider-module settings `optionsFeed` and
`optionsUnderlyingFeed` take precedence over app configuration when supplied.
Existing `Alpaca:Feed` continues to select the equities streaming feed.

Alpaca describes indicative quotes as modified quotes and indicative trades as delayed; they
are not executable OPRA best bid/offer observations. `opra` requires the corresponding account
entitlement. A configured feed records the requested source, not proof of an entitlement or of
observation freshness. HTTP authentication/entitlement failures remain explicit acquisition
failures. Source timestamps determine each observation's age independently of retrieval time.
See Alpaca's [option-chain reference](https://docs.alpaca.markets/us/reference/optionchain) and
[feed-default clarification](https://docs.alpaca.markets/us/changelog/2026-11-10-opra-feed-b3cd237).

## Tracing

The common host composition path owns one tracing provider when `Tracing.Enabled=true`. Omitting
the section or setting `Enabled=false` leaves normal startup and processing unchanged. For setup,
trace inspection, and shutdown verification, see
[Distributed Tracing Operations](../operators/distributed-tracing.md).

| Field under `Tracing` | Default | Contract |
| --- | --- | --- |
| `Enabled` | `false` | Explicit host opt-in. Exporter flags alone do not enable tracing. |
| `EnableConsoleExporter` | `false` | Write completed spans to standard output. |
| `EnableOtlpExporter` | `false` | Export traces using OTLP/gRPC; requires `OtlpEndpoint`. |
| `OtlpEndpoint` | `null` | Explicit absolute HTTP or HTTPS collector URI, without user information, query, or fragment. Validated when tracing is enabled; supplied destinations must be valid even if OTLP export is off. |
| `OtlpHeaders` | `null` | Optional comma-separated `key=value` exporter headers. Authentication values are secrets. |
| `SamplingRatio` | `1.0` | Finite value from `0.0` through `1.0`, inclusive. Samples new root traces; parent-based sampling respects the upstream sampling decision. |
| `ServiceName` | `Meridian` | Nonempty service name attached to exported spans. |
| `ServiceVersion` | `1.0.0` | Service version attached to exported spans. |
| `Environment` | `development` | Deployment environment attached to exported spans. |
| `FlushTimeoutMilliseconds` | `5000` | Positive timeout for the host's telemetry flush and OTLP exporter requests. |

These values are read at host composition time; changes require restart. Enabling tracing with
both exporters disabled permits local activities without a built-in output destination. Enabling
OTLP does not infer a destination from `OTEL_EXPORTER_OTLP_ENDPOINT`. Existing code integrations
can also explicitly opt in through `CompositionOptions.EnableOpenTelemetry`; that compatibility
option also owns a `Meridian.Pipeline` meter provider for its existing metrics decorator. Metrics use
the same explicit console/OTLP exporter flags and destination as traces; both providers flush during
shutdown and are disposed by the host. The compatibility option does not enable exporters by default,
and `Tracing.Enabled` alone does not add pipeline metrics instrumentation.

## Security and Mutation Guardrails

### Required paper bond settlement

Set `PaperTrading:Gateway:RequireBondAccruedInterest` to `true` in the host configuration for
supported bond demonstrations. The hosted execution gateway rejects face-value fills when
shared bond analytics cannot supply reconciled clean/dirty prices and accrued interest for
the exact security and settlement date. Zero accrued interest is valid. The default is `false`,
preserving legacy clean-only fallback; existing retained fills replay without recalculation.
This setting does not enable canonical bond paper accounting, short-side settlement treatment,
or live trading. See the [LOT evidence packet](../testing/evidence/next-work-20261029/bond-lot-golden-case.md).

Before upgrading existing installations, follow the [tenant cutover and backfill runbook](../operators/fund-structure-tenant-backfill.md).
Unattributed records cause an explicit startup refusal with remediation, rather than an apparently
empty ledger. A configured posture in the host configuration takes precedence over the fallback
ConfigStore file; the Meridian environment override takes precedence over both.

- Keep secrets out of `appsettings.json`; use environment-variable or secret-store injection.
- Treat auth/rate-limit runtime variables (`MDC_API_KEY`, `MDC_AUTH_MODE`, `MDC_DISABLE_RATE_LIMIT`) as production control-plane settings.
- Validate effective runtime config before enabling execution/direct-lending/security-master mutation workflows.

## Operator Verification Steps

```bash
# Validate effective AppConfig values without starting the host
dotnet run --project src/Meridian/Meridian.csproj -- --validate-config

# Show the configuration summary
dotnet run --project src/Meridian/Meridian.csproj -- --show-config
```

`--validate-config` runs the `AppConfig` validator after configuration normalization and
environment overrides. It does not start provider sessions, connect to PostgreSQL, validate every
host service, or prove startup viability. For a running desktop API, `GET /api/config/effective`
returns selected settings as the host resolves them (file, environment overlay file, and recognized
`MDC_*` overrides), with each value's source and any replaced value; use the actual host URL
and the authentication described in [API Reference](api-reference.md#authentication). It is not an
inventory of every host configuration value. Use the [operator preflight](../operators/preflight-checklist.md)
for runtime and persistence checks.

See also: [Environment Variables](environment-variables.md), [Provider Credential Operations](../operators/provider-credentials.md).
