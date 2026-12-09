# Common Workflows

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-08

Task-oriented entry points for the things people most often want to do with Meridian. Each
workflow gives the shortest verified path, its prerequisites, and what is **not** yet covered,
then links to the canonical procedure that owns the details. Commands run from the repository
root against a source checkout; an installed workstation exposes the same host options through
its supervisor (see [Operators](../operators/README.md)).

Every command below uses options documented by the host's own help. Run
`dotnet run --project src/Meridian/Meridian.csproj -- --help` for the full list, or read the
[command reference](../HELP.md).

> **Data in these examples is synthetic or public.** Never paste real account numbers,
> credentials or statements into issues, PRs or documentation.

## Workflow map

```mermaid
flowchart LR
    subgraph Data
        P[Connect a provider] --> H[Retrieve historical prices]
        H --> Q[Check data quality]
    end
    subgraph Research
        H --> B[Run a backtest]
        B --> S[Promote to paper]
    end
    subgraph Operations
        I[Import a statement] --> R[Reconcile and work breaks]
        R --> L[Review the ledger]
        L --> G[Produce a governed report]
    end
    S --> L
```

The arrows show typical order, not enforced gates. Each stage keeps its own approval and evidence
rules; completing one never approves the next.

## 1. See the product without any setup

**Prerequisites:** .NET SDK from `global.json`; Node.js 24 to build the workstation bundle once.

```bash
npm --prefix src/Meridian.Ui/dashboard ci --include=optional
npm --prefix src/Meridian.Ui/dashboard run build
dotnet run --project src/Meridian/Meridian.csproj -- --seed-demo
```

The seeded demo needs no database, credentials or provider keys and lives in its own data root.
Reopen it with `--demo`; remove it with `--reset-demo`.

**Owner:** [Start Here: one-command demo](README.md#see-it-working-one-command-demo).

## 2. Connect and check a market-data provider

**Prerequisites:** an account with the provider; credentials stored as described in
[Provider credentials](../operators/provider-credentials.md), never in `appsettings.json`.

```bash
dotnet run --project src/Meridian/Meridian.csproj -- --check-config
dotnet run --project src/Meridian/Meridian.csproj -- --validate-credentials
dotnet run --project src/Meridian/Meridian.csproj -- --test-connectivity
dotnet run --project src/Meridian/Meridian.csproj -- --detect-providers
```

`--check-config` validates configuration offline. `--validate-credentials` and
`--test-connectivity` contact the configured providers. `--detect-providers` shows which providers
are available and configured. (`--recommend-providers` appears in `--help` but is not implemented;
see the [CLI Reference](../reference/cli-reference.md#known-help-text-gaps).)

**Not covered:** a passing connectivity test is not a `live-verified` result for any particular
use. What each provider declares is in the
[Provider Capability Matrix](../reference/provider-capability-matrix.md); what has been validated
is in the [Provider Validation Matrix](../reference/provider-validation-matrix.md).

**Owners:** [Provider credentials](../operators/provider-credentials.md),
[Alpaca onboarding](../operators/provider-onboarding-alpaca.md),
[Interactive Brokers onboarding](../operators/provider-onboarding-interactive-brokers.md),
[Setup Assistant](../operators/setup-assistant.md).

## 3. Retrieve historical prices

Daily bars from the default historical provider (Stooq, no key required):

```bash
dotnet run --project src/Meridian/Meridian.csproj -- \
  --backfill --backfill-symbols AAPL,MSFT --backfill-from 2024-01-01 --backfill-to 2024-12-31
```

Choose another configured provider with `--backfill-provider <name>`. Inspect what you stored with
`--symbol-status AAPL` or `--query summary`.

To load bars you already have in a CSV, preview first; the preview writes nothing and prints a
plan hash that the append must quote:

```bash
dotnet run --project src/Meridian/Meridian.csproj -- \
  --import-bars-csv ./bars/sample.csv --import-bars-symbol SAMPLE \
  --import-bars-price-basis split-adjusted --import-bars-preview
```

**Financial semantics:** state the price basis (`raw`, `split-adjusted`, `dividend-adjusted`,
`fully-adjusted`) whenever you know it. When the option is omitted the bars are recorded with
basis `unknown` rather than assumed raw. Mixing bases in one series misstates returns around
corporate actions, and a missing session should be treated as a gap, not a zero price.

**Owners:** [Provider backfill operations](../operators/provider-backfill-operations.md),
[data uniformity](../reference/data-uniformity.md).

## 4. Run a backtest

Backtests run from the workstation **Strategy** area and through the HTTP API; there is no
dedicated CLI option. The seeded demo includes a completed paper strategy run to inspect.

Before a run, the engine checks its inputs. What preflight rejects and what each stage reports
is in [Backtest preflight and stage telemetry](../reference/backtest-preflight-and-stage-telemetry.md).

**Not covered:** a backtest result is research evidence. It does not authorize paper or live
trading; promotion has its own evidence and approval gates. Broader strategy formulation is
in progress on the roadmap (`W13-STRAT-001`).

**Owners:** [Strategy engine foundation](../architecture/strategy-engine-foundation.md),
[strategy builder integration](../architecture/strategy-builder-integration.md).

## 5. Import a statement and reconcile

**Prerequisites:** a broker or custodian statement in a supported format (custodian CSV, camt.053,
BAI2). Validate before importing:

```bash
dotnet run --project src/Meridian/Meridian.csproj -- \
  --statement-validate --statement-source-kind local --statement-source-path ./statements/sample.csv
dotnet run --project src/Meridian/Meridian.csproj -- \
  --statement-import --statement-source-kind local --statement-source-path ./statements/sample.csv
dotnet run --project src/Meridian/Meridian.csproj -- \
  --statement-reconcile --statement-source-kind local --statement-source-path ./statements/sample.csv
```

`--statement-reconcile` matches imported rows and produces unresolved cases. Work those cases in
**Accounting → Reconciliation**, where each break shows expected versus actual, tolerance and
history.

**Keep in mind:** a break's disposition and any correcting journal are separate decisions.
Journal posting follows the ledger's own approval and period-lock rules described in the
[ledger architecture](../architecture/ledger-architecture.md).

**Owners:** [Reconciliation operations](../operators/reconciliation-operations.md),
[statement reconciliation reports](../operators/statement-reconciliation-report-operations.md).

## 6. Review the ledger and produce a report

Open **Accounting → Ledger** for journals and trial balance, and **Reporting** for governed
report packs with line provenance and PDF or XLSX export.

An AI assistant can read the same books through the MCP server's read-only ledger,
reconciliation and Security Master tools:

```bash
dotnet run --project src/Meridian.Mcp/Meridian.Mcp.csproj
```

**Not covered:** the MCP server also exposes repository-maintenance tools that can edit files
(`apply_repo_edit`); the accounting tools are read-only and cannot post journals.

**Owners:** [Ledger architecture](../architecture/ledger-architecture.md),
[governed reporting operations](../operators/governed-reporting-operations.md),
[MCP server](../../src/Meridian.Mcp/README.md).

## 7. Investigate a failure

| Symptom | First command | Then read |
| --- | --- | --- |
| Host will not start or configuration rejected | `--check-config`, then `--selftest` | [Operator runbook](../operators/operator-runbook.md) |
| Provider calls failing | `--test-connectivity` | [Failover and recovery](../operators/failover-and-recovery.md) |
| Stored data looks corrupt after a crash | `--wal-repair` | [Failover and recovery](../operators/failover-and-recovery.md) |
| Stored files from an older version | `--check-schemas` | [Storage design](../architecture/storage-design.md) |
| An alert fired | — | The alert's `runbook_url`, which always resolves into the [operator runbook](../operators/operator-runbook.md) |

`--wal-repair` rewrites WAL files keeping only valid records. Take a copy of the data root first.

## Where to go next

- [Validation and evidence map](../testing/validation-evidence-map.md): what each check proves.
- [Operators](../operators/README.md): installation, preflight, runbooks.
- [Engineering](../engineering/README.md): build, test and contribution workflow.
