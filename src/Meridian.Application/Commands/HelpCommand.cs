using Meridian.Contracts.Api;

namespace Meridian.Application.Commands;

/// <summary>
/// Handles --help / -h CLI flags.
/// Supports contextual help via --help &lt;topic&gt; (D2 improvement).
/// Available topics: backfill, symbols, config, package, diagnostics, providers.
/// </summary>
internal sealed class HelpCommand : ICliCommand
{
    private static readonly Dictionary<string, Action> s_topics = new(StringComparer.OrdinalIgnoreCase)
    {
        ["backfill"] = ShowBackfillHelp,
        ["symbols"] = ShowSymbolsHelp,
        ["config"] = ShowConfigHelp,
        ["package"] = ShowPackageHelp,
        ["diagnostics"] = ShowDiagnosticsHelp,
        ["providers"] = ShowProvidersHelp,
        ["security-master"] = ShowSecurityMasterHelp,
        ["runbooks"] = ShowRunbooksHelp,
        ["statements"] = ShowStatementsHelp,
        ["ledger"] = ShowLedgerHelp,
        ["demo"] = ShowDemoHelp,
    };

    public IReadOnlyList<string> Triggers { get; } = ["--help", "-h"];

    public bool CanHandle(string[] args) => CliArguments.MatchesAnyFlag(args, Triggers);

    public Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
    {
        // Check for --help <topic>
        var topic = CliArguments.GetValue(args, "--help")
                    ?? CliArguments.GetValue(args, "-h");

        if (topic != null && s_topics.TryGetValue(topic, out var showTopic))
        {
            showTopic();
        }
        else if (topic != null && !topic.StartsWith('-'))
        {
            Console.WriteLine($"Unknown help topic: '{topic}'");
            Console.WriteLine();
            ShowTopicList();
        }
        else
        {
            ShowHelp();
        }

        return Task.FromResult(CliResult.Ok());
    }

    private static void ShowTopicList()
    {
        Console.WriteLine("Available help topics:");
        Console.WriteLine("  --help backfill         Historical data backfill options and examples");
        Console.WriteLine("  --help symbols          Symbol management commands");
        Console.WriteLine("  --help config           Configuration and environment variables");
        Console.WriteLine("  --help package          Data packaging and import/export");
        Console.WriteLine("  --help diagnostics      Diagnostics and troubleshooting");
        Console.WriteLine("  --help providers        Data provider information");
        Console.WriteLine("  --help security-master  Security Master bulk ingest and conflict resolution");
        Console.WriteLine("  --help runbooks         Runbook preset create/list/run commands");
        Console.WriteLine("  --help statements       Statement import/validation/reconciliation");
        Console.WriteLine("  --help ledger           Ledger-compatible text journal reports");
        Console.WriteLine("  --help demo             One-command seeded demo workspace");
        Console.WriteLine();
        Console.WriteLine("Run --help without a topic for the full reference.");
    }

    private static void ShowDemoHelp()
    {
        Console.WriteLine(@"
DEMO WORKSPACE
══════════════

Provision a durable, clearly-labelled ""Seeded"" demo workspace and open the browser
workstation on it with a single command — no empty screens, no fabricated defaults, and
no evaporation on restart. All seeded data is isolated to a dedicated demo root
({dataRoot}/demo-workspace) that the teardown guard can never confuse with a real root.

COMMANDS:
    --seed-demo             Seed the demo workspace (idempotent) and serve it
    --seed-demo --seed-only Seed without starting the workstation (CI / scripted use)
    --demo                  Serve an already-seeded demo workspace
    --reset-demo            Delete the demo workspace only (guarded)

WHAT IS SEEDED:
    - Reconciliation casework (open breaks) into the reconciliation control tower
    - A completed paper strategy run into the Strategy desk
    - Durable market history (90 sessions x 3 symbols) into the Data desk
    - A sample fund account and portfolio position snapshot
    - Balanced draft journal entries into the accounting drafts queue (never posted)
    - A review-required sample report pack into the Reporting desk
    Every record carries ""Seeded"" provenance (source system ""Meridian Seeded Demo"")
    and survives restart because it is written to durable, file-backed desk stores.

DURABILITY:
    The reconciliation and strategy desks persist to the data root and survive restart
    with zero configuration. Money-path stores such as the ledger persist only when a
    PostgreSQL connection is configured (see MERIDIAN_DATABASE_URL in docs/start).

EXAMPLES:
    # Seed and immediately open the populated workstation
    Meridian --seed-demo

    # Seed for a headless check, then exit
    Meridian --seed-demo --seed-only

    # Re-open the seeded demo later
    Meridian --demo

    # Tear the demo workspace down (only the demo root is ever touched)
    Meridian --reset-demo
");
    }

    private static void ShowLedgerHelp()
    {
        Console.WriteLine(@"
LEDGER
══════

Read a Ledger-compatible plain-text journal and run in-memory double-entry reports.
The source file is read-only; Meridian never rewrites it.

COMMANDS:
    ledger -f <journal-file> balance [account-filter]     Show account balances
    ledger -f <journal-file> register [account-filter]    Show postings and running balance
    ledger -f <journal-file> print                        Normalize supported entries
    ledger -f <journal-file> accounts                     List accounts

SUPPORTED V1 JOURNAL SYNTAX:
    yyyy/MM/dd Payee
        Assets:Checking        $-23.00
        Expenses:Phone          $23.00

    One posting amount may be omitted; Meridian infers it from the balancing amount.
    Supported account roots: Assets, Liabilities, Equity, Income/Revenue, Expenses.

EXAMPLES:
    Meridian ledger -f ledger.dat balance
    Meridian ledger -f ledger.dat register checking
    Meridian ledger -f ledger.dat accounts
");
    }

    private static void ShowRunbooksHelp()
    {
        Console.WriteLine(@"
RUNBOOKS
════════

Create and run reusable workflow runbooks.

COMMANDS:
    --runbook-list                           List saved runbooks
    --runbook-create <name>                  Create or update a runbook
    --runbook-id <id>                        Optional stable runbook id
    --runbook-description <text>             Optional description
    --runbook-steps <kind:payload,...>       Required step list for create
    --runbook-run <id> [--dry-run]           Execute a runbook

EXAMPLES:
    Meridian --runbook-create ""Daily readiness"" \
      --runbook-steps readiness:global,replay:latest

    Meridian --runbook-list

    Meridian --runbook-run daily-readiness --dry-run
");
    }


    private static void ShowStatementsHelp()
    {
        Console.WriteLine(@"
STATEMENTS
══════════

Broker statement ingestion and reconciliation.

COMMANDS:
    --statement-import                         Import normalized statement rows
    --statement-validate                       Validate schema and balance totals
    --statement-reconcile                      Run matching and produce unresolved cases

REQUIRED OPTIONS:
    --statement-source-kind <local>           Statement source adapter kind
    --statement-source-path <path>             Source file or directory path
    --statement-broker <broker>                Broker schema for canonical import (samplebroker)
    --statement-date <yyyy-MM-dd>              Statement date for canonical import

OPTIONAL:
    --statement-compare-cash                   With --statement-validate, compare booked and available closes (camt.053/BAI2)
    --statement-selector <selector>            Select a camt.053 statement listed by --statement-validate

EXAMPLES:
    Meridian --statement-validate --statement-source-kind local --statement-source-path ./statements/ibkr-jan.csv

    Meridian --statement-validate --statement-broker samplebroker --statement-source-path ./statements/sample.csv --statement-date 2026-01-31

    Meridian --statement-import --statement-source-kind local --statement-source-path ./statements/ibkr-jan.csv

    Meridian --statement-import --statement-broker samplebroker --statement-source-path ./statements/sample.csv --statement-date 2026-01-31

    Meridian --statement-reconcile --statement-source-kind local --statement-source-path ./statements/ibkr-jan.csv
");
    }
    private static void ShowBackfillHelp()
    {
        Console.WriteLine(@"
BACKFILL - Historical Data Collection
══════════════════════════════════════

Run historical data backfill to fill gaps in your data or bootstrap a new dataset.

OPTIONS:
    --backfill                      Enable backfill mode
    --backfill-provider <name>      Provider to use (default: stooq)
                                    Available: alpaca, polygon, tiingo, yahoo,
                                    stooq, finnhub, alphavantage, nasdaq, ib
    --backfill-symbols <list>       Comma-separated symbols (e.g., AAPL,MSFT)
    --backfill-from <date>          Start date (YYYY-MM-DD)
    --backfill-to <date>            End date (YYYY-MM-DD)
    --backfill-granularity <value>  Granularity: Daily, Hourly, 1Min, 5Min,
                                    15Min, 30Min, 4Hour
    --resume                        Resume an interrupted backfill from the last
                                    saved checkpoint (skips already-completed symbols)

EXAMPLES:
    # Basic backfill using free provider
    Meridian --backfill --backfill-symbols AAPL,MSFT \
        --backfill-from 2024-01-01 --backfill-to 2024-12-31

    # Use a specific provider
    Meridian --backfill --backfill-provider alpaca \
        --backfill-symbols SPY --backfill-from 2024-01-01

    # Intraday Yahoo backfill
    Meridian --backfill --backfill-provider yahoo \
        --backfill-symbols AAPL --backfill-from 2024-04-01 \
        --backfill-to 2024-04-05 --backfill-granularity 15Min

    # Backfill multiple symbols
    Meridian --backfill --backfill-symbols AAPL,MSFT,GOOGL,AMZN,META

PROVIDERS (by rate limit tolerance):
    stooq           Free, no API key, low rate limits
    yahoo           Free, unofficial, daily + intraday bars (1m-4h)
    tiingo          Free tier, 500/hour
    finnhub         Free tier, 60/min
    alphavantage    Free tier, 5/min
    alpaca          Free with account, 200/min
    polygon         Paid tiers, varies
    ib              Free with IB account, pacing rules apply

Rate limits are handled automatically with exponential backoff and Retry-After
header parsing. The composite provider will fall back to alternate providers
when rate limits are hit.
");
    }

    private static void ShowSymbolsHelp()
    {
        Console.WriteLine(@"
SYMBOL MANAGEMENT
═════════════════

Manage which symbols are monitored for real-time data collection.

COMMANDS:
    --symbols               Show all symbols (monitored + archived)
    --symbols-monitored     List symbols currently configured for monitoring
    --symbols-archived      List symbols with archived data files
    --symbols-add <list>    Add symbols to configuration (comma-separated)
    --symbols-remove <list> Remove symbols from configuration
    --symbol-status <sym>   Show detailed status for a specific symbol

OPTIONS (use with --symbols-add):
    --no-trades             Don't subscribe to trade data
    --no-depth              Don't subscribe to depth/L2 data
    --depth-levels <n>      Number of depth levels (default: 10)
    --update                Update existing symbols instead of skipping

EXAMPLES:
    # Add symbols with default options (trades + depth)
    Meridian --symbols-add AAPL,MSFT,GOOGL

    # Add symbols for trades only (no depth data)
    Meridian --symbols-add SPY,QQQ --no-depth

    # Add with custom depth levels
    Meridian --symbols-add ES,NQ --depth-levels 20

    # Update existing symbol configuration
    Meridian --symbols-add AAPL --no-depth --update

    # Remove symbols
    Meridian --symbols-remove TSLA,NFLX

    # Check detailed status
    Meridian --symbol-status AAPL
");
    }

    private static void ShowConfigHelp()
    {
        Console.WriteLine(@"
CONFIGURATION
═════════════

Configuration file loading and environment variable mapping.

OPTIONS:
    --config <path>         Path to configuration file (default: appsettings.json)
    --watch-config          Enable hot-reload of configuration changes
    --validate-config       Validate configuration without starting
    --show-config           Display current configuration summary
    --quick-check           Fast configuration health check

ENVIRONMENT VARIABLES:
    MDC_CONFIG_PATH         Alternative to --config for specifying config path
    MDC_ENVIRONMENT         Environment name (loads appsettings.{Env}.json overlay)
    DOTNET_ENVIRONMENT      Standard .NET environment fallback

    ALPACA__KEYID           Alpaca API key ID
    ALPACA__SECRETKEY       Alpaca API secret key
    NYSE__APIKEY            NYSE API key
    POLYGON__APIKEY         Polygon API key
    TIINGO__TOKEN           Tiingo API token
    FINNHUB__TOKEN          Finnhub API token
    ALPHAVANTAGE__APIKEY    Alpha Vantage API key

CONFIG FILE PRIORITY:
    1. --config argument (highest priority)
    2. MDC_CONFIG_PATH environment variable
    3. appsettings.json (default)

FIRST-TIME SETUP:
    --setup                 First-run setup alias for --quickstart
    --first-run             First-run setup alias for --quickstart
    --quickstart            Auto-detect, validate, and configure (fastest)
    --wizard                Interactive configuration wizard (step-by-step)
    --auto-config           Auto-configure from environment variables
    --setup-readiness       Which capabilities this installation can run and what to configure next
                            (--setup-profile <id>, --setup-capabilities <id,id>,
                            --setup-page </accounting>, --json); read-only
    --feature-capabilities  Which workstation feature switches are on, which surfaces honour them, and
                            the setup readiness each feature depends on (--json); read-only
    --provider-capabilities Provider capabilities by instrument type, with credential presence
                            Use --fixed-income-task <task> for adapter declarations by financial input.
    --detect-providers      Show available providers and their status
    --generate-config       Generate a config template
    --generate-config-schema Generate JSON Schema for appsettings.json
    --template <name>       Template: minimal, full, alpaca,
                            backfill, production, docker

EXAMPLES:
    # Easiest first-time setup (auto-detect everything)
    Meridian --setup

    # Interactive first-time setup
    Meridian --wizard

    # Validate before starting
    Meridian --validate-config --config ./my-config.json

    # Generate a template
    Meridian --generate-config --template alpaca

    # Generate JSON Schema for IDE validation
    Meridian --generate-config-schema --output config/appsettings.schema.json
");
    }

    private static void ShowPackageHelp()
    {
        Console.WriteLine(@"
DATA PACKAGING
══════════════

Create portable data packages for sharing, backup, or archival.

CREATE OPTIONS:
    --package                       Create a portable data package
    --package-name <name>           Package name (default: market-data-YYYYMMDD)
    --package-description <text>    Package description
    --package-output <path>         Output directory (default: packages)
    --package-symbols <list>        Comma-separated symbols to include
    --package-events <list>         Event types (Trade,BboQuote,L2Snapshot)
    --package-from <date>           Start date (YYYY-MM-DD)
    --package-to <date>             End date (YYYY-MM-DD)
    --package-format <fmt>          Format: zip, tar.gz, 7z (default: zip)
    --package-compression <level>   Compression: none, fast, balanced, max
    --no-quality-report             Exclude quality report from package
    --no-data-dictionary            Exclude data dictionary
    --no-loader-scripts             Exclude loader scripts
    --skip-checksums                Skip checksum verification

IMPORT OPTIONS:
    --import-package <path>         Import a package into storage
    --import-destination <path>     Destination directory
    --skip-validation               Skip checksum validation during import
    --merge                         Merge with existing data

OTHER:
    --list-package <path>           List package contents
    --validate-package <path>       Validate package integrity

EXAMPLES:
    # Create a package for specific symbols and date range
    Meridian --package --package-name q1-2024 \
        --package-symbols AAPL,MSFT \
        --package-from 2024-01-01 --package-to 2024-03-31

    # Create with maximum compression for archival
    Meridian --package --package-compression max

    # Import a package
    Meridian --import-package ./packages/q1-2024.zip --merge
");
    }

    private static void ShowDiagnosticsHelp()
    {
        Console.WriteLine(@"
DIAGNOSTICS & TROUBLESHOOTING
═════════════════════════════

Tools for diagnosing issues and verifying system health.

COMMANDS:
    --quick-check           Fast configuration health check
    --test-connectivity     Test connectivity to all configured providers
    --show-config           Display current configuration summary
    --error-codes           Show error code reference guide
    --check-schemas         Check stored data schema compatibility
    --fund-tenant-backfill  Review/apply retained fund tenant evidence (--action preview|apply)
    --verify-ledger-audit   Check the ledger audit chain of a restored database, then exit
    --wal-repair            Scan WAL files for corruption and rewrite only valid records
                            (every workload; --workload collector|backfill for one)
    --simulate-feed         Emit a synthetic event for smoke testing
    --selftest              Run comprehensive system self-tests
    --dry-run               Full validation without starting collection
    --check-config          Config-only validation (alias for --dry-run --offline)
    --dry-run --offline     Validation without network connectivity checks
    --validate-credentials  Validate all configured API credentials

SCHEMA VALIDATION:
    --validate-schemas      Run schema check during startup
    --strict-schemas        Exit if incompatibilities found
    --max-files <n>         Max files to check (default: 100)
    --fail-fast             Stop on first incompatibility

EXAMPLES:
    # Quick health check (recommended first step)
    Meridian --quick-check

    # Full dry run
    Meridian --dry-run

    # Test all provider connections
    Meridian --test-connectivity

    # Verify stored data schemas
    Meridian --check-schemas --max-files 500
");
    }

    private static void ShowProvidersHelp() => Console.Write(BuildProvidersHelp());

    /// <summary>
    /// Provider help is generated from the provider capability catalog so it lists exactly the
    /// families and surfaces this build implements, instead of a hand-maintained copy.
    /// </summary>
    internal static string BuildProvidersHelp()
    {
        var report = ProviderRouting.ProviderCapabilityReportBuilder.Build(static _ => null);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine();
        sb.AppendLine("DATA PROVIDERS");
        sb.AppendLine("══════════════");
        sb.AppendLine();
        sb.AppendLine("Provider families implemented in this build, by capability.");

        foreach (var surface in Enum.GetValues<ProviderRouting.ProviderCapabilitySurface>())
        {
            var providers = report.Providers
                .Where(provider => provider.Surfaces.Any(item => item.Surface == surface))
                .ToArray();
            if (providers.Length == 0)
                continue;

            sb.AppendLine();
            sb.AppendLine($"{ProviderCapabilitiesCommand.FormatSurface(surface).ToUpperInvariant()}:");
            foreach (var provider in providers)
            {
                var types = provider.Surfaces.First(item => item.Surface == surface).InstrumentTypes;
                var credentials = provider.Credentials.Any(credential => credential.RequiredFor.Contains(surface))
                    ? "API credentials"
                    : "no API key";
                sb.AppendLine($"    {provider.ProviderId,-14}  {provider.DisplayName} ({credentials}): {string.Join(", ", types)}");
            }
        }

        sb.AppendLine(@"
FAILOVER:
    The system supports automatic provider failover. Configure failover
    rules via the web API at /api/failover/config.

DETECTION:
    --provider-capabilities Capabilities by instrument type, with credential presence
                            Use --fixed-income-task <task> for adapter declarations by financial input.
                            (--instrument-type <type>, --capability <name>, --json)
    --detect-providers      Show available providers and their status
    --validate-credentials  Validate all configured API keys
    --test-connectivity     Test connections to all providers
");
        return sb.ToString();
    }

    internal static void ShowHelp()
    {
        Console.WriteLine(@"
╔══════════════════════════════════════════════════════════════════════╗
║                            Meridian v1.0                             ║
║   Market data, research, governed trading and investment accounting  ║
╚══════════════════════════════════════════════════════════════════════╝

USAGE:
    Meridian [OPTIONS]
    Meridian --help <topic>

HELP TOPICS:
    --help backfill       Historical data backfill options
    --help symbols        Symbol management commands
    --help config         Configuration and environment variables
    --help package        Data packaging and import/export
    --help diagnostics    Diagnostics and troubleshooting
    --help providers      Data provider information
    --help security-master Security Master bulk ingest and conflict resolution
    --help runbooks       Runbook preset create/list/run commands
    --help statements     Statement import/validation/reconciliation
    --help ledger         Ledger-compatible text journal reports
    --help demo           One-command seeded demo workspace

MODES:
    --mode <workstation|desktop|headless> Deployment mode (installed builds use workstation)
    --decision-study <file>  Evaluate advisory scenarios from JSON offline
    --seed-demo             Seed a durable ""Seeded"" demo workspace and open the workstation
    --reset-demo            Delete the isolated demo workspace only (guarded)
    --backfill              Run historical data backfill
    --replay <path>         Replay events from JSONL file
    --package               Create a portable data package
    ledger -f <file> <report> Read a Ledger-compatible journal and run a report
    --import-package <path> Import a package into storage
    --import-bars-csv <path> Import daily OHLCV bars from a CSV file (needs --import-bars-symbol)
    --list-package <path>   List contents of a package
    --validate-package <path> Validate a package
    --selftest              Run system self-tests
    --validate-config       Validate configuration without starting
    --dry-run               Validate startup or preview WAL repair or a runbook.
                            Security Master previews require ingest services that
                            the standalone CLI does not register.
    --check-config          Alias for --dry-run --offline (config validation only, no network)
    --help, -h              Show this help message

AUTO-CONFIGURATION (First-time setup):
    --setup                 Easiest first-run setup; alias for --quickstart
    --first-run             Easiest first-run setup; alias for --quickstart
    --quickstart            Zero-config setup: auto-detect, validate, and configure (fastest)
    --wizard                Interactive configuration wizard (recommended for new users)
    --auto-config           Quick auto-configuration based on environment variables
    --detect-providers      Show available data providers and their status
    --validate-credentials  Validate configured API credentials
    --generate-config       Generate a configuration template
    --generate-config-schema Generate JSON Schema for appsettings.json

DIAGNOSTICS & TROUBLESHOOTING:
    --quick-check           Fast configuration health check
    --test-connectivity     Test connectivity to all configured providers
    --show-config           Display current configuration summary
    --error-codes           Show error code reference guide
    --check-schemas         Check stored data schema compatibility
    --simulate-feed         Emit a synthetic depth/trade event for smoke testing

SCHEMA VALIDATION OPTIONS:
    --validate-schemas      Run schema check during startup
    --strict-schemas        Exit if schema incompatibilities found (use with --validate-schemas)
    --max-files <n>         Max files to check (default: 100, use with --check-schemas)
    --fail-fast             Stop on first incompatibility (use with --check-schemas)

SYMBOL MANAGEMENT:
    --symbols               Show all symbols (monitored + archived)
    --symbols-monitored     List symbols currently configured for monitoring
    --symbols-archived      List symbols with archived data files
    --symbols-add <list>    Add symbols to configuration (comma-separated)
    --symbols-remove <list> Remove symbols from configuration
    --symbol-status <sym>   Show detailed status for a specific symbol

SYMBOL OPTIONS (use with --symbols-add):
    --no-trades             Don't subscribe to trade data
    --no-depth              Don't subscribe to depth/L2 data
    --depth-levels <n>      Number of depth levels (default: 10)
    --update                Update existing symbols instead of skipping

OPTIONS:
    --config <path>         Path to configuration file (default: appsettings.json)
    --http-port <port>      HTTP server port (default: 8080)
    --watch-config          Enable hot-reload of configuration

ENVIRONMENT VARIABLES:
    MDC_CONFIG_PATH         Alternative to --config argument for specifying config path
    MDC_ENVIRONMENT         Environment name (e.g., Development, Production)
                            Loads appsettings.{Environment}.json as overlay
    DOTNET_ENVIRONMENT      Standard .NET environment variable (fallback for MDC_ENVIRONMENT)

BACKFILL OPTIONS:
    --backfill-provider <name>      Provider to use (default: stooq)
    --backfill-symbols <list>       Comma-separated symbols (e.g., AAPL,MSFT)
    --backfill-from <date>          Start date (YYYY-MM-DD)
    --backfill-to <date>            End date (YYYY-MM-DD)
    --backfill-granularity <value>  Daily, Hourly, 1Min, 5Min, 15Min, 30Min, 4Hour
    --resume                        Resume interrupted backfill from last checkpoint

CSV BAR IMPORT OPTIONS:
    --import-bars-csv <path>            CSV with a header row: date, close (open/high/low/volume optional)
    --import-bars-symbol <symbol>       Symbol to store the bars under (e.g., PCG-PA)
    --import-bars-price-basis <basis>   raw, split-adjusted, dividend-adjusted, fully-adjusted, unknown (default)
    --import-bars-source <name>         Source label recorded on each bar (default: csv-import)
    --import-bars-data-root <path>      Destination data root (default: configured DataRoot)
    --import-bars-preview               Compare the file with stored bars (new/identical/revised); writes nothing
    --import-bars-append                Add only sessions the store lacks (needs --import-bars-plan-hash)
    --import-bars-plan-hash <hash>      Plan hash printed by --import-bars-preview for the same file and options
    --import-bars-new-sessions-only     Allow appending when stored sessions were revised (revisions kept, not applied)

PACKAGING OPTIONS:
    --package-name <name>           Package name (default: market-data-YYYYMMDD)
    --package-description <text>    Package description
    --package-output <path>         Output directory (default: packages)
    --package-symbols <list>        Comma-separated symbols to include
    --package-events <list>         Event types (Trade,BboQuote,L2Snapshot)
    --package-from <date>           Start date (YYYY-MM-DD)
    --package-to <date>             End date (YYYY-MM-DD)
    --package-format <fmt>          Format: zip, tar.gz, 7z (default: zip)
    --package-compression <level>   Compression: none, fast, balanced, max
    --no-quality-report             Exclude quality report from package
    --no-data-dictionary            Exclude data dictionary
    --no-loader-scripts             Exclude loader scripts
    --skip-checksums                Skip checksum verification

IMPORT OPTIONS:
    --import-destination <path>     Destination directory (default: data root)
    --skip-validation               Skip checksum validation during import
    --merge                         Merge with existing data (don't overwrite)

DATA QUERY & EXPORT TOOLS:
    --query <command>               Quick data query (last, count, summary, symbols, range)
    --generate-loader <tool>        Generate standalone loader scripts (python, r, pyarrow, postgresql, runmat)
    --output <path>                 Output directory for generated scripts
    --symbols <list>                Symbols filter (comma-separated)

AUTO-CONFIGURATION OPTIONS:
    --template <name>       Template for --generate-config: minimal, full, alpaca,
                            backfill, production, docker (default: minimal)
    --output <path>         Output path for generated config/schema
                            (config/appsettings.generated.json or config/appsettings.schema.json)

EXAMPLES:
    # Start the desktop-local API host on the default port
    Meridian --mode desktop

    # Start the desktop-local API host on a custom port
    Meridian --mode desktop --http-port 9000

    # Desktop mode (collector + local API host) with hot-reload
    Meridian --mode desktop --watch-config

    # Run historical backfill
    Meridian --backfill --backfill-symbols AAPL,MSFT,GOOGL \
        --backfill-from 2024-01-01 --backfill-to 2024-12-31

    # Run Yahoo intraday backfill
    Meridian --backfill --backfill-provider yahoo --backfill-symbols SPY \
        --backfill-from 2024-04-01 --backfill-to 2024-04-05 \
        --backfill-granularity 5Min

    # Run self-tests
    Meridian --selftest

    # Validate configuration without starting
    Meridian --validate-config

    # Validate a specific configuration file
    Meridian --validate-config --config /path/to/config.json

    # Create a portable data package
    Meridian --package --package-name my-data \
        --package-symbols AAPL,MSFT --package-from 2024-01-01

    # Create package with maximum compression
    Meridian --package --package-compression max

    # Import a package
    Meridian --import-package ./packages/my-data.zip

    # List package contents
    Meridian --list-package ./packages/my-data.zip

    # Validate a package
    Meridian --validate-package ./packages/my-data.zip

    # Easiest first-time setup
    Meridian --setup

    # Run interactive configuration wizard (recommended when you want step-by-step prompts)
    Meridian --wizard

    # Quick auto-configuration based on environment variables
    Meridian --auto-config

    # Detect available data providers
    Meridian --detect-providers

    # Validate configured API credentials
    Meridian --validate-credentials

    # Generate a configuration template
    Meridian --generate-config --template alpaca --output config/appsettings.json

    # Quick configuration health check
    Meridian --quick-check

    # Test connectivity to all providers
    Meridian --test-connectivity

    # Show current configuration summary
    Meridian --show-config

    # View all error codes and their meanings
    Meridian --error-codes

    # Show all symbols (both monitored and archived)
    Meridian --symbols

    # Show only symbols currently being monitored
    Meridian --symbols-monitored

    # Show symbols that have archived data
    Meridian --symbols-archived

    # Add new symbols for monitoring
    Meridian --symbols-add AAPL,MSFT,GOOGL

    # Add symbols with custom options
    Meridian --symbols-add SPY,QQQ --no-depth --depth-levels 5

    # Remove symbols from monitoring
    Meridian --symbols-remove AAPL,MSFT

    # Check status of a specific symbol
    Meridian --symbol-status AAPL

    # Query stored data
    Meridian --query ""last SPY""
    Meridian --query ""count AAPL"" --from 2026-01-01

    # Generate loader scripts for Python, R, or RunMat
    Meridian --generate-loader python --output ./loaders
    Meridian --generate-loader r --symbols AAPL,MSFT
    Meridian --generate-loader runmat --symbols SPY,QQQ

CONFIGURATION:
    Configuration is loaded from appsettings.json by default, but can be customized:

    Priority for config file path:
      1. --config argument (highest priority)
      2. MDC_CONFIG_PATH environment variable
      3. appsettings.json (default)

    Environment-specific overlays:
      Set MDC_ENVIRONMENT=Production to automatically load appsettings.Production.json
      as an overlay on top of the base configuration.

    To get started:
      Copy appsettings.sample.json to appsettings.json and customize.

DATA PROVIDERS:
    Streaming: Alpaca, Polygon, Interactive Brokers (IB), NYSE
    Backfill:  Stooq, Yahoo, Tiingo, Finnhub, Alpha Vantage, Alpaca, Polygon,
               Nasdaq Data Link, IB, and more
    Run --help providers for the full list, or see
    docs/reference/provider-capability-matrix.md.

DOCUMENTATION:
    For detailed documentation, see:
    - docs/HELP.md                            - Complete user guide
    - README.md                               - Project overview
    - docs/start/README.md                    - Setup guide
    - docs/reference/appsettings-schema.md    - Configuration reference
    - docs/reference/environment-variables.md - Environment variables
    - docs/HELP.md (Troubleshooting section)  - Common issues

SUPPORT:
    Report issues: https://github.com/rodoHasArrived/Meridian-main/issues
    Documentation: docs/HELP.md

╔══════════════════════════════════════════════════════════════════════╗
║  FIRST SETUP:  Run: ./Meridian --setup                    ║
║  QUICKSTART:   Run: ./Meridian --quickstart                ║
║  QUICK CHECK:  Run: ./Meridian --quick-check              ║
║  START API:    Run: ./Meridian --mode desktop             ║
║  Local API:    " + ApiEndpointDefaults.LocalApiBaseUrl + @"                                 ║
╚══════════════════════════════════════════════════════════════════════╝
");
    }

    private static void ShowSecurityMasterHelp()
    {
        Console.WriteLine(@"
SECURITY MASTER - Bulk Ingest & Conflict Resolution
═════════════════════════════════════════════════════

Import securities from CSV or JSON files and manage golden record conflicts.

BULK INGEST:
    --security-master-ingest <file>   Import securities from a CSV or JSON file.
                                      Requires MERIDIAN_SECURITY_MASTER_CONNECTION_STRING
                                      to be configured.

    Supported formats:
      .csv   Header row + data rows. The expected column names are defined in
             src/Meridian.Application/SecurityMaster/SecurityMasterCsvParser.cs.
      .json  Array of CreateSecurityRequest objects.

    Examples:
      Meridian --security-master-ingest ./securities.csv
      Meridian --security-master-ingest ./equities.json

    Output:
      Imported  : number of new records written
      Skipped   : duplicate records that already exist
      Failed    : records that could not be imported (errors listed below)

HTTP API ENDPOINTS (when running --mode desktop):
    GET  /api/security-master/conflicts
         Returns all open golden record conflicts detected between providers.

    POST /api/security-master/conflicts/{conflictId}/resolve
         Resolves or dismisses a conflict.
         Body: { ""conflictId"": ""<guid>"", ""resolution"": ""AcceptA|AcceptB|Dismiss"",
                 ""resolvedBy"": ""user"", ""reason"": ""optional"" }

    POST /api/security-master/import
         Bulk-imports securities via the HTTP API.
         Body: { ""fileContent"": ""<raw CSV or JSON>"", ""fileExtension"": "".csv"" }

ENVIRONMENT VARIABLES:
    MERIDIAN_SECURITY_MASTER_CONNECTION_STRING   PostgreSQL connection string (required)
    MERIDIAN_SECURITY_MASTER_SCHEMA              Schema name (default: security_master)

DOCUMENTATION:
    docs/architecture/security-master-identifier-conflict-detection.md
    docs/reference/api-reference.md
");
    }
}
