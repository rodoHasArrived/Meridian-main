# Meridian CLI Reference

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-13

This update reconciled the help text with dispatch: `--check-config`, `--recommend-providers` and `--dry-run` precedence.

This page lists the command families of the `src/Meridian` host executable, grouped by task. It is
a lookup page: setup procedures live in [Start](../start/README.md) and [Operators](../operators/README.md),
and the in-app `--help <topic>` text gives examples for each family.

Run every command from the repository root:

```bash
dotnet run --project src/Meridian/Meridian.csproj -- <flags>
```

An installed build accepts the same flags on the `Meridian` executable. Flags are matched without
regard to case. A command flag runs its command and exits; with no command flag, the host starts in
the selected [run mode](#run-modes).

## Sources and drift control

The authoritative definitions are the command classes in
[`src/Meridian.Application/Commands/`](../../src/Meridian.Application/Commands/) (each exposes its
`Triggers`), [`CliArguments`](../../src/Meridian.Application/Commands/CliArguments.cs),
[`CliModeResolver`](../../src/Meridian.Platform/Runtime/CliModeResolver.cs) and
[`DemoWorkspaceCli`](../../src/Meridian/DemoWorkspaceCli.cs). The in-app help lives in
[`HelpCommand`](../../src/Meridian.Application/Commands/HelpCommand.cs).

`python3 build/scripts/docs/check-cli-flag-docs.py` fails when a documented `Meridian` command uses a
flag that no source file declares. It does not prove that a flag does anything: see
[Known help-text gaps](#known-help-text-gaps).

## Run modes

| Flag | Effect |
| --- | --- |
| `--mode workstation` (alias `web-workstation`) | Browser workstation host: the local API plus the served workstation bundle, without the streaming collector. The lifecycle supervisor starts installed builds this way. |
| `--mode desktop` | Collector plus the desktop-local API host used by the WPF workstation. |
| `--mode headless` | Command-line runtime with no UI host; the default when `--mode` is absent. |
| `--http-port <port>` | API port (default 8080). |
| `--config <path>` | Configuration file. Precedence: `--config`, then `MDC_CONFIG_PATH`, then `config/appsettings.json`. |
| `--watch-config` | Reload configuration when the file changes. |

`--mode web` and `--ui` belonged to a removed dashboard; they now stop with an error that points to
workstation mode. Any other `--mode` value is rejected.

The normal workstation host refuses to start without persistence and an operator credential; see
[Operator Preflight](../operators/preflight-checklist.md).

## Demo workspace

| Flag | Effect |
| --- | --- |
| `--seed-demo` | Seed the isolated `Seeded` demo workspace (idempotent) and serve it. |
| `--seed-demo --seed-only` | Seed without serving, for CI and scripts. |
| `--demo` | Serve an existing demo workspace. Exits with code 3 if it has not been seeded. |
| `--reset-demo` | Delete the demo workspace only; a sentinel guard refuses any other directory. |

The demo relaxes authentication on a loopback-only host; read
[See It Working](../start/README.md#see-it-working-one-command-demo) before using it.
Topic help: `--help demo`.

## Setup and configuration

| Flag | Effect |
| --- | --- |
| `--quickstart` (aliases `--setup`, `--first-run`) | Detect environment settings, check configured market-data endpoints, back up the selected file and replace it with a starter configuration. |
| `--wizard` | Configure the selected installation interactively. Declining an overwrite saves an alternate file alongside the original. |
| `--auto-config` | Back up the selected file and replace it with defaults derived from the environment, without prompts. |
| `--generate-config [--template <name>] [--output <path>]` | Write a template (`minimal`, `full`, `alpaca`, `backfill`, `production`, `docker`); default output `config/appsettings.generated.json`. |
| `--generate-config-schema [--output <path>]` | Write a JSON Schema for the configuration file. |
| `--list-presets`, `--preset <name>` | List presets or apply one to the selected file. Add `--output <path>` to generate a preset from defaults. Both write modes back up an existing destination first. |
| `--show-config` | Print the effective configuration summary. |
| `--validate-config [--config <path>]` | Validate configuration without starting. |
| `--setup-readiness [--setup-profile <id>] [--setup-capabilities <id,id>] [--setup-page <path>] [--json]` | The [Setup Assistant](../operators/setup-assistant.md) plan for this installation, evaluated from its configuration without starting the host: capability statuses, ordered setup steps with the setting and guide for each, and the goals and capabilities you can add. Read-only; it never writes configuration or personal setup progress and never connects to a database or provider. Exit `0` when nothing selected is blocked by configuration (runtime checks may still be unverified), `3` when a selected capability needs configuration or, for backtesting, has no stored price history, `2` for an unknown profile or capability id, or a page with no declared requirement. |
| `--feature-capabilities [--json]` | The workstation feature switches as this installation's configuration resolves them: on/off and the rule that decided it, which surfaces honour each switch, the desktop pages it hides, and the offline [Setup Assistant](../operators/setup-assistant.md) status of the capability the feature depends on. Configured overrides that match no declared switch are listed. Read-only; exit `0`. A switch that is on does not configure its feature. |
| `--dry-run [--offline]` | Startup validation without starting collection. `--offline` disables provider connectivity checks. See [Dry-run precedence](#dry-run-precedence) for commands with their own preview. |
| `--check-config` | Alias for `--dry-run --offline`: configuration validation with no provider connectivity checks. |

**Quickstart and automatic setup now honor `--config <path>` and `MDC_CONFIG_PATH`.**
The command-line path wins. Check the environment before rerunning setup.
A fresh setup with neither selection writes `config/appsettings.json` under the
working directory. When discovery finds an ancestor's configuration or a separate
local `appsettings.json`, select the intended file explicitly.

The starter file uses `Synthetic` with its dataset disabled. Choose a source before
validating with `--check-config`. For stock-feed permissions, see the
[read-only streaming check](../development/provider-implementation.md#check-a-stock-stream-without-trading).
For help run `--help config` or read [Environment Variables](environment-variables.md).

## Providers and diagnostics

| Flag | Effect |
| --- | --- |
| `--detect-providers` | Show which providers are available and configured. |
| `--recommend-providers` | Not implemented. Stops with exit code for `NotSupported` and points to `--detect-providers` and `--provider-capabilities`, instead of continuing into startup. |
| `--provider-capabilities [--instrument-type <type>] [--capability <name>] [--json]` | List the provider families this build implements, filtered by instrument type and capability (`streaming`, `historical`, `search`, `corporate-actions`, `options-chain`, `brokerage`), and whether the credentials their adapters read are present. Reads adapter declarations only; it does not start the host or contact a vendor, and an unknown instrument type lists the valid ones. |
| `--validate-credentials` | Validate configured provider credentials. |
| `--test-connectivity` | Test connectivity to configured providers. |
| `--quick-check` | Fast configuration health check. |
| `--diagnostics` | Diagnostics report. |
| `--selftest` | Built-in self-tests. |
| `--error-codes` | Error-code reference. |
| `--simulate-feed` | Emit a synthetic event for smoke testing. |
| `--calibrate-provider-degradation --calibration-input <path> …` | Calibrate provider degradation thresholds against labelled input; see the command class for the baseline/candidate options. |

Credential checks and connectivity tests do not establish entitlement or live acceptance; see the
[Provider Validation Matrix](provider-validation-matrix.md). Topic help: `--help diagnostics`,
`--help providers`.

## Market data: symbols, backfill, import and query

| Flag | Effect |
| --- | --- |
| `--symbols`, `--symbols-monitored`, `--symbols-archived` | List all, monitored, or archived symbols. |
| `--symbols-add <list>` / `--symbols-remove <list>` | Change monitored symbols. With `--symbols-add`: `--no-trades`, `--no-depth`, `--depth-levels <n>`, `--update`. |
| `--symbol-status <symbol>` | Status for one symbol. |
| `--symbols-import <file>` / `--symbols-export <file>` | Import or export the symbol list. |
| `--backfill --backfill-symbols <list> --backfill-from <date> --backfill-to <date>` | Historical backfill. `--backfill-provider <name>` overrides `Backfill.Provider` (the sample selects `composite`; the request defaults to `stooq` when the backfill section is absent), `--backfill-granularity` (`Daily`, `Hourly`, `1Min`, `5Min`, `15Min`, `30Min`, `4Hour`), `--resume` from the last checkpoint. |
| `--import-bars-csv <file> --import-bars-symbol <symbol>` | All-or-nothing import of daily OHLCV bars. `--import-bars-price-basis` (`raw`, `split-adjusted`, `dividend-adjusted`, `fully-adjusted`, file declaration or `unknown` when omitted), `--import-bars-source`, `--import-bars-data-root`. |
| `--import-bars-preview`, then `--import-bars-append --import-bars-plan-hash <hash>` | Extend a stored series; `--import-bars-new-sessions-only` keeps revisions unapplied. Stored bars are never rewritten. |
| `--replay <path>` | Replay events from a JSONL file. |
| `--query "<command>" [--from <date>] [--to <date>]` | Quick query of stored data (`last`, `count`, `summary`, `symbols`, `range`). |
| `--catalog [--symbol <s>] [--type <t>] [--from] [--to] [--take <n>]` | Browse the storage catalog. |
| `--check-schemas [--max-files <n>] [--fail-fast]` | Check stored-data schema compatibility. `--validate-schemas` and `--strict-schemas` apply the check at startup. |
| `--wal-repair [--workload collector\|backfill]` | Repair sealed WAL segments, preserving rewritten originals in quarantine. Follow the [storage write-error procedure](../operators/operator-runbook.md#storage-write-errors). |

Bar-import rules (price basis, revisions, receipts) are described in [HELP](../HELP.md#analysis-ready-exports).
Provider behavior is in [Provider Backfill Operations](../operators/provider-backfill-operations.md).
Topic help: `--help backfill`, `--help symbols`.

### Daily bar import decisions

Start with the [two-session preview](../start/common-workflows.md#preview-a-synthetic-file-without-a-provider).
Preserve the source file and compare its hash, symbol, dates and basis to the plan.

| Input or result | Interpretation |
| --- | --- |
| Missing date or close, duplicate session date | Parser rejects the file. Resolve the source discrepancy first. |
| Missing open, high or low | Open defaults to close. High and low default to the maximum and minimum of open and close respectively. These are constructed values. |
| Missing volume | Parser stores zero. The resulting number alone cannot distinguish missing volume from an observed zero. |
| Consistent `PriceBasis` column | Supplies the basis when the flag is absent or unknown. Mixed declarations or a conflicting known flag fail validation. Declaring a basis does not adjust prices. |
| Unknown basis | Check source documentation. Raw corporate-action replay requires evidence that the series is raw. |
| Revised stored session | Inspect both observations. Append keeps stored values. A common non-unit close ratio across revisions on an adjusted series can block the plan as a probable rebase, even with `--import-bars-new-sessions-only`. |

A successful preview can print blockers. Check the disposition before using any plan hash.
If inputs change, preview again. Keep the original file for later verification of missing
fields. See the [parser](../../src/Meridian.Storage/Backfill/CsvHistoricalBarImporter.cs) and
[append planner](../../src/Meridian.Storage/Backfill/HistoricalBarIncrementalImport.cs).

## Packages and exports

| Flag | Effect |
| --- | --- |
| `--package` | Create a portable data package: `--package-name`, `--package-description`, `--package-output`, `--package-symbols`, `--package-events`, `--package-from`, `--package-to`, `--package-format` (`zip`, `tar.gz`, `7z`), `--package-compression`, `--no-quality-report`, `--no-data-dictionary`, `--no-loader-scripts`, `--skip-checksums`. |
| `--import-package <path>` | Import a package: `--import-destination`, `--merge`, `--skip-validation`. |
| `--list-package <path>`, `--validate-package <path>` | Inspect or verify a package. Validation hashes each declared file against its manifest digest and reports how many files were verified and how many had no digest. It fails on corrupt, missing or undeclared content, and on a package format this build does not read. |
| `--generate-loader <tool> [--output <dir>] [--symbols <list>]` | Standalone loader scripts (`python`, `r`, `pyarrow`, `postgresql`, `runmat`). |
| `--etl-*` | File-based ETL: `--etl-import`/`--etl-export`/`--etl-roundtrip` with `--etl-source-kind`, `--etl-source-path`, destination, schema, preview, resume and SFTP host-key options. Read `EtlCommands.cs` for the full option set. |

Topic help: `--help package`.

## Reference data, statements, ledger and runbooks

| Flag | Effect |
| --- | --- |
| `--security-master-ingest <file>` | **Stops with `ConfigurationInvalid` from this host; see [Security Master from the command line](#security-master-from-the-command-line).** Intended to import securities from CSV or JSON with `MERIDIAN_SECURITY_MASTER_CONNECTION_STRING`. With `--provider nasdaq-trader` (`--scope preferred\|equity`, default `preferred`; see [Nasdaq Trader symbol directory](nasdaq-trader-symbol-directory.md)), `--provider edgar` (`--scope`, `--cik`, `--include-xbrl`, `--include-filing-documents`, `--max-filers`), `--provider polygon` (`--exchange`, `--type`) or `--provider corporate-actions` (`--symbols`, `--minimum-sources`) it ingests from that source instead. |
| `--security-master-normalize-corporate-actions [--apply]` | Normalize stored corporate-action event types; reports without `--apply`, rewrites with it. Also stops with `ConfigurationInvalid` from this host (see below). |
| `--statement-validate` / `--statement-import` with `--statement-source-path` and `--statement-broker`, `--statement-date` or `--statement-selector` | Connector-backed validation or import. Validation reports available statement choices. Importing a selected statement requires the external and fund account IDs. `--statement-tolerance-profile-id` applies to import. |
| `--statement-validate --statement-compare-cash --statement-source-path <file>` | [Read-only camt.053 or BAI2 closing cash comparison](../operators/reconciliation-operations.md#compare-a-banks-booked-and-available-cash-at-close). Prints sensitive amounts. Returns nonzero if the file is invalid or the two bases cannot be compared. |
| `--statement-validate` / `--statement-import` with only the source kind and path, or `--statement-reconcile --statement-source-kind <kind> --statement-source-path <file>` | File-based path. Supported kinds include `local`, `broker`, `custodian`, `sample-broker` and `ib-flex`. Reconcile prints match and unresolved counts. Use the governed statement procedure for canonical queue publication. |
| `--statement-orchestrate --statement-account-id <guid> --statement-source-kind <kind> --statement-source-path <path> [--statement-resume]` | Run intake through reconciliation for one account. Supply the source kind and path when starting or resuming from its checkpoint. |
| `ledger -f <journal> balance\|register\|print\|accounts` | Read a Ledger-compatible text journal and report in memory; the file is never rewritten. |
| `--verify-ledger-audit` | Check the hash-chained ledger audit history in the database named by `MERIDIAN_LEDGER_CONNECTION_STRING` (schema `MERIDIAN_LEDGER_SCHEMA`, default `ledger`) and print one JSON line. Must be the only argument. Starts no host, applies no migrations and changes nothing, but blocks ledger postings while it runs, so point it at a [restored copy](../operators/failover-and-recovery.md#clean-restore). Exit codes: 0 verified (or `not-started`, when nothing is chained yet), 3 no ledger configured, 4 could not check, 6 broken. |
| `--runbook-list`, `--runbook-create <name> --runbook-steps <kind:payload,…>`, `--runbook-run <id>` | Saved workflow runbooks. |
| `--fund-tenant-backfill --action preview\|apply` | Retained fund-tenant evidence repair; follow [Fund Structure Tenant Backfill](../operators/fund-structure-tenant-backfill.md). |
| `--simulate-execution --symbols <list> --sim-from <date> --sim-to <date> [--dry-run]` | Execution simulation writing fill tape and order-lifecycle artifacts labelled as inferred; see [HELP](../HELP.md#execution-simulation). |

Standalone reconcile supplies no mapping profile. For the generic source kind `local`, it
returns zero rows for matching.
A successful CLI exit establishes the command outcome. Check the authenticated
[Statement Reconciliation Report workflow](../operators/statement-reconciliation-report-operations.md)
for the resolved account, primary book, open period and queue handoff.
Topic help: `--help security-master`, `--help statements`, `--help ledger`, `--help runbooks`.

## Dry-run precedence

Use `--check-config` on its own for offline validation. The dispatcher rejects a configuration check combined with an operation, or a dry run with multiple operations.

`--dry-run` supports the following combinations.

| Combined with | Result |
| --- | --- |
| Nothing else, or `--offline` | Generic startup validation (`DryRunCommand`). |
| `--wal-repair` | The WAL repair command's own scan: it reports corruption without rewriting files. |
| `--runbook-run <id>` | The runbook executor's dry run of that saved runbook. |
| `--security-master-ingest`, with any source | **Refused** with a validation failure. See [Security Master from the command line](#security-master-from-the-command-line). |
| `--runbook-create` | **Refused**. Use `--runbook-run <id> --dry-run` to preview a saved runbook. |
| One of the two commands above plus any other command flag (for example `--wal-repair --package`, or `--runbook-create` with `--runbook-run`) | **Refused**: `--dry-run` applies to one command at a time. Otherwise the other command could win dispatch and write. |
| One of the two commands above with a required value missing (for example `--runbook-run` with no id) | **Refused**, rather than starting the host. |
| `--check-config` with another operation | **Refused**. Run `--check-config` separately to validate the configuration offline. |

`--security-master-normalize-corporate-actions` previews by default and rewrites only with
`--apply`; it does not read `--dry-run`.

### Security Master from the command line

The host's command graph (`CommandServiceRegistration.AddCommandDispatchServices`) does not compose
the Security Master import service, query service, EDGAR or corporate-action orchestrators, or
event store. Every `--security-master-ingest` source and
`--security-master-normalize-corporate-actions` therefore stops with `ConfigurationInvalid` from the
command line, even when `MERIDIAN_SECURITY_MASTER_CONNECTION_STRING` is set. The handlers implement
preview modes, but they cannot run from this host. Import through the workstation Security Master
routes, for example `POST /api/security-master/import`, until the command graph is wired. Polygon is the
exception: it starts its own storage services from the configuration file when a load has rows to write.

#### New securities and the governance profile

`SecurityMasterWorkbench:GovernanceProfile` decides what an ingest does with a security it has not seen
before. The command line reads it from the configuration file and environment variables, as the web host does.

| Profile | Polygon, Nasdaq Trader, CSV and JSON |
| --- | --- |
| `Standard` | Creates the security. A file import needs a validated CLI authority; the provider feeds do not. |
| `Institutional` | Never creates it. Every source needs a validated CLI authority, recorded as the person who proposed it. On a host with the Security Master workbench, each new security becomes a governed creation draft. A different person must approve it, and it exists only after it is published. |

EDGAR follows the same rule; see [EDGAR reference data](edgar-reference-data.md).

Under `Institutional` the summary adds four counts:

| Count | Meaning |
| --- | --- |
| Creation drafts staged | New drafts from this run. They are not part of `Imported`. |
| Drafts awaiting review | Rows whose draft an earlier run left open. Part of `Skipped`. A rerun finds the draft by its identifiers and does not stage a second one. If the terms changed, the message lists them; discard the draft to propose the new terms. |
| Drafts rejected before | Rows a reviewer rejected, or an operator discarded, that the source still states unchanged. Part of `Skipped`. They are staged again once the source changes. |
| Creations refused | New securities on a host that cannot stage drafts. Part of `Failed`, with one `GovernedCreationRequired` error. |

A run that stages every new row succeeds. A refused creation exits with `ValidationFailed`, and a missing
authority with `AuthenticationFailed`. The standalone command host composes neither the workbench nor an
authority, so it refuses. Plan the file with `POST /api/security-master/import/plan?stageDrafts=true` instead.

## Known help-text gaps

The standalone command host lacks the services for provider ingest previews. The table above describes what happens when those services are unavailable. The December review also identified these changes.

- `--recommend-providers` now stops with guidance instead of being ignored.
- `--check-config` is handled as `--dry-run --offline`.
- `--dry-run` routes WAL repair and runbook previews to their own handlers. It rejects Security Master ingests in the standalone host.
- The main help lists `--mode <workstation|desktop|headless>`.
- The main help lists every accepted topic, including `security-master`, `runbooks` and `statements`.
- The banner describes market data, research, governed trading and investment accounting.

`check-cli-flag-docs.py` still proves only that a documented flag is declared. When you change a
command's triggers, update this page and the command's tests in
`tests/Meridian.Tests/Application/Commands/`.
