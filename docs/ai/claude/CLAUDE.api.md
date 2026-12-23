# CLAUDE.api.md — HTTP API & Application Services Reference

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-08

This sub-document covers the REST API endpoints and application service catalogue for Meridian.
Load this when working on endpoints, API clients, monitoring services, backtesting, portfolio tracking, or strategy management.

---

## HTTP API Reference

The local HTTP API is hosted by `--mode workstation` (API plus the served browser workstation, no
streaming collector) and `--mode desktop` (collector plus the desktop-local API used by WPF). The
default headless collector and `--backfill` runs do not serve it. See
[CLI Reference: run modes](../../reference/cli-reference.md#run-modes).

**Route authority.** [`UiApiRoutes`](../../../src/Meridian.Contracts/Api/UiApiRoutes.cs), the
endpoint files under [`Meridian.Ui.Shared/Endpoints`](../../../src/Meridian.Ui.Shared/Endpoints/)
and the maintained [API reference](../../reference/api-reference.md) own route behavior. The tables
below are a navigation subset of roughly 1,600 mapped routes, not a complete list. Every route and
method below was checked against the mapping calls on 2026-12-08, and
`build/scripts/docs/check-doc-route-citations.py` fails if one stops resolving or if a cited
method is not mapped for its path. A mapped route is
not proof that the operation is permitted, durable or complete: confirm the permission, host
registration and response path in source and tests before relying on it. Most routes need an
authenticated principal; only the probe routes (`/healthz`, `/readyz`, `/livez`, `/startupz`) and
`/metrics` are exempt.

### Core Endpoints
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/status` | GET | Full status with metrics |
| `/api/health`, `/api/health/detailed` | GET | Health status (requires a signed-in principal) |
| `/healthz`, `/readyz`, `/livez`, `/startupz` | GET | Anonymous probe routes |
| `/metrics` | GET | Prometheus metrics (not under `/api`) |
| `/api/errors` | GET | Error log with filtering |
| `/api/backpressure` | GET | Backpressure status |

### Configuration API (`/api/config/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/config` | GET | Full configuration |
| `/api/config/effective` | GET | Effective configuration after overrides |
| `/api/config/datasource` | POST | Update active data source |
| `/api/config/symbols` | POST | Add/update symbol |
| `/api/config/symbols/{symbol}` | DELETE | Remove symbol |
| `/api/config/datasources` | GET/POST | Manage data sources |
| `/api/config/datasources/{id}` | DELETE | Remove a data source |
| `/api/config/datasources/{id}/toggle` | POST | Toggle source enabled |

Configuration routes need `ViewConfig`; mutations also need `ModifyConfig`.

### Provider API (`/api/providers/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/providers/status` | GET | All provider status |
| `/api/providers/latency` | GET | Latency metrics |
| `/api/providers/catalog` | GET | Provider catalog with metadata |
| `/api/providers/capabilities` | GET | Declared provider capabilities |
| `/api/providers/comparison` | GET | Feature comparison |
| `/api/connections` | GET | Connection health |

### Failover API (`/api/failover/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/failover/config` | GET/POST | Failover configuration |
| `/api/failover/rules` | GET/POST | Failover rules |
| `/api/failover/health` | GET | Provider health status |
| `/api/failover/force/{ruleId}` | POST | Force failover |

### Backfill API (`/api/backfill/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/backfill/providers` | GET | Available providers |
| `/api/backfill/status` | GET | Last backfill status |
| `/api/backfill/run` | POST | Execute backfill |
| `/api/backfill/run/preview` | POST | Preview backfill |
| `/api/backfill/schedules` | GET/POST | Manage schedules |
| `/api/backfill/schedules/{id}/run` | POST | Run a schedule now |
| `/api/backfill/schedules/{id}/history` | GET | Schedule run history |
| `/api/backfill/executions` | GET | Execution history |
| `/api/backfill/gap-fill` | POST | Immediate gap fill |
| `/api/backfill/statistics` | GET | Backfill statistics |

### Data Quality API (`/api/quality/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/quality/dashboard` | GET | Quality dashboard |
| `/api/quality/metrics` | GET | Real-time metrics |
| `/api/quality/completeness` | GET | Completeness scores |
| `/api/quality/gaps` | GET | Gap analysis |
| `/api/quality/gaps/{symbol}` | GET | Symbol gaps |
| `/api/quality/errors` | GET | Sequence errors |
| `/api/quality/anomalies` | GET | Detected anomalies |
| `/api/quality/latency` | GET | Latency distributions |
| `/api/quality/comparison/{symbol}` | GET | Cross-provider comparison (legacy; heuristic recommendation) |
| `/api/quality/source-agreement/{symbol}` | GET | Source agreement: provider observations, recorded differences, tolerances, status |
| `/api/quality/health` | GET | Quality health status |
| `/api/quality/reports/daily` | GET | Daily quality report |

### SLA Monitoring API (`/api/sla/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/sla/status` | GET | SLA compliance status |
| `/api/sla/status/{symbol}` | GET | SLA status for one symbol |
| `/api/sla/violations` | GET | SLA violations |
| `/api/sla/health` | GET | SLA health |
| `/api/sla/metrics` | GET | SLA metrics |

### Maintenance API (`/api/maintenance/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/maintenance/schedules` | GET/POST | Manage schedules |
| `/api/maintenance/schedules/{scheduleId}/trigger` | POST | Trigger maintenance |
| `/api/maintenance/executions` | GET | Execution history |
| `/api/maintenance/execute` | POST | Immediate execution |
| `/api/maintenance/task-types` | GET | Available task types |

### Packaging API (`/api/packaging/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/packaging/create` | POST | Create package |
| `/api/packaging/import` | POST | Import package |
| `/api/packaging/validate` | POST | Validate package |
| `/api/packaging/list` | GET | List packages |
| `/api/packaging/contents` | GET | List a package's contents |
| `/api/packaging/download/{fileName}` | GET | Download package |

All packaging routes confine paths to the packages root.

### Market-Data Retention (`/api/admin/retention/`, `/api/storage/lifecycle/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/storage/lifecycle/disposition-preview` | GET | What a retention run would delete and what holds keep |
| `/api/storage/lifecycle/holds` | GET/POST | Preservation holds on the host register |
| `/api/storage/lifecycle/holds/{holdId}/release` | POST | Release a hold |
| `/api/storage/lifecycle/disposition-receipts` | GET | Receipts from completed runs |
| `/api/admin/retention/apply` | POST | Run guarded retention enforcement (supports `dryRun`) |

See [storage design: retention](../../architecture/storage-design.md) for the guard rules.

### Strategy Lifecycle (`/api/strategies/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/strategies/status` | GET | Status of registered strategies |
| `/api/strategies/{strategyId}/status` | GET | One strategy's status |
| `/api/strategies/{strategyId}/intervention-preview` | GET | Preview an operator intervention |
| `/api/strategies/{strategyId}/pause` | POST | Pause strategy |
| `/api/strategies/{strategyId}/resume` | POST | Resume strategy |
| `/api/strategies/{strategyId}/stop` | POST | Stop strategy |
| `/api/strategies/{strategyId}/runs` | GET | Runs recorded for a strategy |

There is no HTTP route that registers a strategy or edits its parameters.

### Backtests and Run Results
There is no `/api/backtesting/*` family. Backtests start from the workstation strategy surfaces and
their results are read through the shared run read model:

| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/workstation/strategy/builder/run-backtest` | POST | Run a Strategy Builder backtest |
| `/api/workstation/strategy/designer/run-backtest` | POST | Run a Strategy Designer backtest |
| `/api/lean/backtest/start` | POST | Start a LEAN engine backtest (LEAN integration) |
| `/api/workstation/runs/history` | GET | Run history |
| `/api/workstation/runs/compare` | POST | Compare runs |
| `/api/workstation/runs/{runId}/fills` | GET | Fill tape |
| `/api/workstation/runs/{runId}/equity-curve` | GET | Equity curve |
| `/api/workstation/runs/{runId}/attribution` | GET | Performance attribution |
| `/api/workstation/runs/{runId}/ledger/trial-balance` | GET | The run's ledger trial balance |

### Portfolio (`/api/portfolio/`)
| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/portfolio/aggregate` | GET | Aggregated portfolio across runs and accounts |
| `/api/portfolio/exposure` | GET | Exposure summary |
| `/api/portfolio/symbols/{symbol}/exposure` | GET | Exposure for one symbol |
| `/api/portfolio/{runId}/cash-flows` | GET | Cash flows for a run |
| `/api/portfolio/cash-ladder` | GET | Cash ladder projection |

---

## Data Quality Monitoring

Located in `src/Meridian.DataIntegration/Monitoring/DataQuality/`.

### Quality Services
| Service | Purpose |
|---------|---------|
| `DataQualityMonitoringService` | Orchestrates all quality checks |
| `CompletenessScoreCalculator` | Calculates data completeness scores |
| `GapAnalyzer` | Detects and analyzes data gaps |
| `SequenceErrorTracker` | Tracks sequence/integrity errors |
| `AnomalyDetector` | Detects data anomalies |
| `LatencyHistogram` | Tracks latency distribution |
| `CrossProviderComparisonService` | Compares data across providers |
| `PriceContinuityChecker` | Checks price continuity |
| `DataFreshnessSlaMonitor` | Monitors data freshness SLA |
| `DataQualityReportGenerator` | Generates quality reports |

### Quality Metrics
- **Completeness Score** — Percentage of expected data received
- **Gap Analysis** — Missing data periods with duration
- **Sequence Errors** — Out-of-order or duplicate events
- **Anomaly Detection** — Unusual price/volume patterns
- **Latency Distribution** — End-to-end latency percentiles
- **Cross-Provider Comparison** — Data consistency across providers
- **SLA Compliance** — Data freshness within thresholds

---

## Application Services

### Core Services (`src/Meridian.Application/Services/`)
| Service | Purpose |
|---------|---------|
| `ConfigurationService` | Configuration loading with self-healing |
| `ConfigurationWizard` | Interactive configuration setup |
| `AutoConfigurationService` | Auto-config from environment |
| `PreflightChecker` | Pre-startup validation |
| `DryRunService` | Dry-run validation mode |
| `ApplicationLifecycleCoordinator` (`Composition/Startup/`) | Lifecycle state, readiness and shutdown requests; `RuntimeShutdownSequence` drains and flushes |

### Platform Services (`src/Meridian.Platform/`)
| Service | Location | Purpose |
|---------|----------|---------|
| `DiagnosticBundleService` | `Diagnostics/` | Comprehensive diagnostics |
| `ErrorTracker` | `Diagnostics/` | Error categorization |
| `BackpressureAlertService` | `Monitoring/` | Backpressure alerts |
| `TradingCalendar` | `Scheduling/` | Market hours and holidays |

### Provider Monitoring Services (`src/Meridian.DataIntegration/Monitoring/`)
| Service | Purpose |
|---------|---------|
| `ConnectionHealthMonitor` | Provider connection health |
| `ProviderLatencyService` | Latency tracking |
| `SpreadMonitor` | Bid-ask spread monitoring |
| `ClockSkewEstimator` | Provider clock-skew estimation |
| `DataLossAccounting` | Provider pipeline data-loss reconciliation |
| `ProviderDegradationScorer` | Composite provider health scoring |

### Application Monitoring (`src/Meridian.Application/Monitoring/`)
| Service | Purpose |
|---------|---------|
| `PrometheusMetrics` | Metrics export |

### Storage Services
| Service | Location | Purpose |
|---------|----------|---------|
| `WriteAheadLog` | `Storage/Archival/` | WAL for durability |
| `PortableDataPackager` | `Storage/Packaging/` | Data package creation |
| `TierMigrationService` | `Storage/Services/` | Hot/warm/cold tier migration |
| `ScheduledArchiveMaintenanceService` | `Storage/Maintenance/` | Scheduled maintenance |
| `HistoricalDataQueryService` | `DataIntegration/Historical/` | Query stored data |

---

## CI/CD Pipelines

This section used to enumerate workflow files by hand, and every entry had gone stale: `benchmark.yml`, `bottleneck-detection.yml`, `build-observability.yml`, `code-quality.yml`, `desktop-builds.yml`, `docker.yml`, `nightly.yml`, `pr-checks.yml`, `release.yml`, `security.yml`, `test-matrix.yml`, `update-diagrams.yml`, `validate-workflows.yml` no longer exist. Use the generated inventory instead, which is produced from
`.github/workflows/` and gated against drift by `quality-gate`:

- [Generated workflow inventory](../../generated/workflows-overview.md) - every workflow file, its name, and its triggers.
- [Workflow guide](../../../.github/workflows/README.md) - what each lane is for and what it produces.

---

*Historical service lists retained for orientation; route authority is the source-linked API reference.*
