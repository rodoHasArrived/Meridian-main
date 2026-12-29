using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Core.Logging;
using Serilog;

namespace Meridian.Core.Config;

/// <summary>
/// Service for generating configuration templates.
/// Implements QW-76: Config Template Generator.
/// </summary>
public sealed class ConfigTemplateGenerator
{
    private readonly ILogger _log = LoggingSetup.ForContext<ConfigTemplateGenerator>();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>A template starts a new installation, so it carries that installation's settings.</summary>
    private static string SerializeTemplate<T>(T config)
    {
        var document = (JsonObject)JsonSerializer.SerializeToNode(config, JsonOptions)!;
        NewInstallationDefaults.AddTo(document);
        return document.ToJsonString(JsonOptions);
    }

    /// <summary>
    /// Generates a minimal configuration template.
    /// </summary>
    public ConfigTemplate GenerateMinimal()
    {
        var config = new
        {
            DataRoot = "data",
            Compress = false,
            DataSource = "IB",
            IB = new
            {
                Host = "127.0.0.1",
                Port = 7497,
                ClientId = 1,
                UsePaperTrading = true,
                SubscribeDepth = true,
                DepthLevels = 10,
                TickByTick = true
            },
            IBClientPortal = new
            {
                Enabled = false,
                BaseUrl = ApiEndpointDefaults.IbClientPortalBaseUrl,
                AllowSelfSignedCertificates = true
            },
            Symbols = new[]
            {
                new { Symbol = "SPY", SubscribeTrades = true, SubscribeDepth = true, DepthLevels = 10 }
            }
        };

        return new ConfigTemplate
        {
            Name = "Minimal",
            Description = "Minimal configuration with basic settings",
            Json = SerializeTemplate(config),
            Category = ConfigTemplateCategory.Basic
        };
    }

    /// <summary>
    /// Generates a full configuration template with all options.
    /// </summary>
    public ConfigTemplate GenerateFull()
    {
        var config = new AppConfig(
            DataRoot: "data",
            Compress: false,
            DataSource: DataSourceKind.IB,
            Alpaca: new AlpacaOptions(
                KeyId: "YOUR_ALPACA_KEY_ID",
                SecretKey: "YOUR_ALPACA_SECRET_KEY",
                Feed: "iex",
                UseSandbox: false
            ),
            IB: new IBOptions(
                Host: "127.0.0.1",
                Port: 7497,
                ClientId: 1,
                UsePaperTrading: true,
                SubscribeDepth: true,
                DepthLevels: 10,
                TickByTick: true
            ),
            IBClientPortal: new IBClientPortalOptions(
                Enabled: false,
                BaseUrl: ApiEndpointDefaults.IbClientPortalBaseUrl,
                AllowSelfSignedCertificates: true
            ),
            Storage: new StorageConfig(
                NamingConvention: "BySymbol",
                DatePartition: "Daily",
                IncludeProvider: false,
                FilePrefix: null,
                RetentionDays: null,
                MaxTotalMegabytes: null
            ),
            Symbols: new[]
            {
                new SymbolConfig(Symbol: "SPY", SubscribeTrades: true, SubscribeDepth: true, DepthLevels: 10),
                new SymbolConfig(Symbol: "AAPL", SubscribeTrades: true, SubscribeDepth: false, DepthLevels: 5)
            },
            Backfill: new BackfillConfig(
                Enabled: false,
                Provider: "composite",
                Symbols: new[] { "SPY", "QQQ" },
                From: DateOnly.FromDateTime(DateTime.Now.AddYears(-1)),
                To: DateOnly.FromDateTime(DateTime.Now)
            )
        );

        return new ConfigTemplate
        {
            Name = "Full",
            Description = "Complete configuration template with all available options",
            Json = SerializeTemplate(config),
            Category = ConfigTemplateCategory.Advanced
        };
    }

    /// <summary>
    /// Generates an Alpaca-specific configuration template.
    /// </summary>
    public ConfigTemplate GenerateAlpaca()
    {
        var config = new
        {
            DataRoot = "data",
            Compress = true,
            DataSource = "Alpaca",
            Alpaca = new
            {
                KeyId = "${ALPACA_KEY_ID}",
                SecretKey = "${ALPACA_SECRET_KEY}",
                Feed = "iex",
                UseSandbox = false,
                SubscribeQuotes = true
            },
            Storage = new
            {
                NamingConvention = "BySymbol",
                DatePartition = "Daily"
            },
            Symbols = new[]
            {
                new { Symbol = "SPY", SubscribeTrades = true, SubscribeDepth = false },
                new { Symbol = "QQQ", SubscribeTrades = true, SubscribeDepth = false },
                new { Symbol = "AAPL", SubscribeTrades = true, SubscribeDepth = false }
            }
        };

        return new ConfigTemplate
        {
            Name = "Alpaca",
            Description = "Configuration for Alpaca Markets data streaming",
            Json = SerializeTemplate(config),
            Category = ConfigTemplateCategory.Provider,
            EnvironmentVariables = new Dictionary<string, string>
            {
                ["ALPACA_KEY_ID"] = "Your Alpaca API Key ID",
                ["ALPACA_SECRET_KEY"] = "Your Alpaca Secret Key"
            }
        };
    }

    /// <summary>
    /// Generates a backfill-focused configuration template.
    /// </summary>
    public ConfigTemplate GenerateBackfill()
    {
        var config = new
        {
            DataRoot = "data/historical",
            Compress = true,
            DataSource = "IB",
            IB = new
            {
                Host = "127.0.0.1",
                Port = 7497,
                ClientId = 1,
                UsePaperTrading = true,
                SubscribeDepth = false,
                DepthLevels = 10,
                TickByTick = false
            },
            IBClientPortal = new
            {
                Enabled = false,
                BaseUrl = ApiEndpointDefaults.IbClientPortalBaseUrl,
                AllowSelfSignedCertificates = true
            },
            Backfill = new
            {
                Enabled = true,
                Provider = "composite",
                Symbols = new[] { "SPY", "QQQ", "AAPL", "MSFT", "GOOGL" },
                From = DateTime.Now.AddYears(-1).ToString("yyyy-MM-dd"),
                To = DateTime.Now.ToString("yyyy-MM-dd"),
                Granularity = "daily",
                EnableFallback = true,
                PreferAdjustedPrices = true,
                EnableSymbolResolution = true,
                EnableRateLimitRotation = true,
                SkipExistingData = true,
                Providers = new
                {
                    Yahoo = new { Enabled = true, Priority = 10 },
                    Stooq = new { Enabled = true, Priority = 20 },
                    Nasdaq = new { Enabled = true, Priority = 30 }
                }
            },
            Storage = new
            {
                NamingConvention = "BySymbol",
                DatePartition = "Monthly"
            }
        };

        return new ConfigTemplate
        {
            Name = "Backfill",
            Description = "Configuration optimized for historical data backfill",
            Json = SerializeTemplate(config),
            Category = ConfigTemplateCategory.UseCase
        };
    }

    /// <summary>
    /// Generates a production configuration template.
    /// </summary>
    public ConfigTemplate GenerateProduction()
    {
        var config = new
        {
            DataRoot = "/var/lib/meridian/data",
            Compress = true,
            DataSource = "Alpaca",
            Alpaca = new
            {
                KeyId = "${ALPACA_KEY_ID}",
                SecretKey = "${ALPACA_SECRET_KEY}",
                Feed = "sip",
                UseSandbox = false,
                SubscribeQuotes = true
            },
            Storage = new
            {
                NamingConvention = "BySymbol",
                DatePartition = "Daily",
                RetentionDays = 365,
                MaxTotalMegabytes = 102400
            },
            Symbols = new[]
            {
                new { Symbol = "SPY", SubscribeTrades = true, SubscribeDepth = true, DepthLevels = 10 },
                new { Symbol = "QQQ", SubscribeTrades = true, SubscribeDepth = true, DepthLevels = 10 }
            },
            Serilog = new
            {
                MinimumLevel = new
                {
                    Default = "Information",
                    Override = new { Microsoft = "Warning", System = "Warning" }
                }
            }
        };

        return new ConfigTemplate
        {
            Name = "Production",
            Description = "Production-ready configuration with security and reliability settings",
            Json = SerializeTemplate(config),
            Category = ConfigTemplateCategory.Advanced,
            EnvironmentVariables = new Dictionary<string, string>
            {
                ["ALPACA_KEY_ID"] = "Your Alpaca API Key ID",
                ["ALPACA_SECRET_KEY"] = "Your Alpaca Secret Key"
            }
        };
    }

    /// <summary>
    /// Generates a Docker/container configuration template.
    /// </summary>
    public ConfigTemplate GenerateDocker()
    {
        var config = new
        {
            DataRoot = "/data",
            Compress = true,
            // A parseable literal, not a "${MDC_DATASOURCE:-...}" placeholder. Nothing expands shell
            // placeholders before deserialization — RunGenerateConfig writes this JSON verbatim and
            // DataSourceKindConverter fails closed on an unknown string — so a placeholder here made
            // the whole generated file unloadable regardless of what followed ":-". Credential
            // placeholders elsewhere in this template survive only because callers detect them with
            // StartsWith("${") and treat them as unset; the enum has no such escape hatch.
            // Synthetic matches config/appsettings.sample.json so a generated container starts
            // offline without keys, and MDC_DATASOURCE still overrides it through the normal
            // environment path.
            DataSource = "Synthetic",
            // DataSource: Synthetic without this section is a template that loads but fails its
            // own documented validation. DryRunService.ValidateProvidersAsync asserts
            // `config.Synthetic?.Enabled == true` and reports "Synthetic dataset disabled" for a
            // null section, so `--generate-config --template docker` followed by the `--dry-run`
            // the docs prescribe would fail out of the box. SyntheticMarketDataClient treats a
            // null config as enabled, so this only ever tripped the validator — which is exactly
            // the kind of gap an operator reads as "the tool is broken".
            Synthetic = new { Enabled = true },
            Alpaca = new
            {
                // The credential placeholders stay in "${...}" form because ConfigValidationHelper
                // recognises that prefix and warns the key still needs configuring.
                //
                // The bare names are deliberate and must not be "normalised" to MDC_ALPACA_*.
                // Both spellings are mapped, but the bare ones win twice over: EnvToConfigMapping
                // applies the legacy aliases after the MDC_ entries, and the backfill path resolves
                // through ProviderCredentialResolver, which reads the bare ALPACA_KEY_ID from the
                // environment ahead of any configured value. Advertising MDC_ALPACA_KEY_ID would
                // therefore point operators at a variable a stale bare value silently overrides.
                // Feed is the exception below: it has no bare alias at all.
                KeyId = "${ALPACA_KEY_ID}",
                SecretKey = "${ALPACA_SECRET_KEY}",
                // Feed is not a credential and has no placeholder exemption: AlpacaOptionsValidator
                // requires a supported stock feed, so "${ALPACA_FEED:-iex}" failed validation the
                // moment an operator switched DataSource to Alpaca and the validator began running.
                Feed = "iex"
            },
            Storage = new
            {
                NamingConvention = "BySymbol",
                DatePartition = "Daily"
            },
            // Parseable for the same reason DataSource is: SymbolConfigValidator matches
            // ^[A-Z0-9\-\.\/]+$ and RuleForEach runs on every generated template, so the
            // "${MDC_SYMBOLS:-SPY}" placeholder failed validation unconditionally — the $, {, },
            // and : are all outside the character class. MDC_SYMBOLS now overrides this through
            // ConfigEnvironmentOverride rather than through shell expansion that never ran.
            Symbols = new[]
            {
                // Depth is off because this template advertises providers that cannot serve it.
                // Alpaca and Polygon report depth: false and return -1 from SubscribeMarketDepth,
                // and SubscriptionOrchestrator calls _depthCollector.RegisterSubscription(symbol)
                // *before* that call, then only stores the id when it is > 0 — the -1 return
                // releases neither the registration nor the ownership lease the way the catch
                // branch does. Requesting depth here would therefore leave an active-looking
                // subscription that can never emit. An IB operator can turn it back on.
                new { Symbol = "SPY", SubscribeTrades = true, SubscribeDepth = false }
            }
        };

        return new ConfigTemplate
        {
            Name = "Docker",
            Description = "Configuration template for Docker/container deployments with environment variable placeholders",
            Json = SerializeTemplate(config),
            Category = ConfigTemplateCategory.Deployment,
            EnvironmentVariables = new Dictionary<string, string>
            {
                // Every name here must be one ConfigEnvironmentOverride actually maps *and* one
                // that wins where two spellings exist, or the template advertises a setting the
                // operator cannot reliably change. See the Alpaca block above for why the two
                // credentials use the bare names while the feed uses the MDC_ prefix.
                // Polygon is deliberately absent. The override parses it and a streaming factory
                // exists, but that factory builds PolygonMarketDataClient without passing
                // PolygonOptions, so the client always holds an empty ApiKey; and the documented
                // POLYGON_API_KEY maps under Backfill:Providers:Polygon, which
                // ApplyBackfillOverride returns unchanged for nested provider paths. There is no
                // credential that reaches the streaming client, so advertising it here would sell
                // a container path that cannot connect.
                ["MDC_DATASOURCE"] = "Real-time data source provider (IB, Alpaca, NYSE, Synthetic; default Synthetic)",
                ["MDC_SYMBOLS"] = "Comma-separated list of symbols",
                ["ALPACA_KEY_ID"] = "Alpaca API Key ID (takes precedence over MDC_ALPACA_KEY_ID)",
                ["ALPACA_SECRET_KEY"] = "Alpaca Secret Key (takes precedence over MDC_ALPACA_SECRET_KEY)",
                ["MDC_ALPACA_FEED"] = "Alpaca stock feed (iex, sip, delayed_sip, boats or overnight). No bare ALPACA_FEED alias exists."
            }
        };
    }

    /// <summary>
    /// Gets all available templates.
    /// </summary>
    public IReadOnlyList<ConfigTemplate> GetAllTemplates()
    {
        return new[]
        {
            GenerateMinimal(),
            GenerateFull(),
            GenerateAlpaca(),
            GenerateBackfill(),
            GenerateProduction(),
            GenerateDocker()
        };
    }

    /// <summary>
    /// Gets a template by name.
    /// </summary>
    public ConfigTemplate? GetTemplate(string name)
    {
        return name.ToLowerInvariant() switch
        {
            "minimal" => GenerateMinimal(),
            "full" => GenerateFull(),
            "alpaca" => GenerateAlpaca(),
            "backfill" => GenerateBackfill(),
            "production" => GenerateProduction(),
            "docker" => GenerateDocker(),
            _ => null
        };
    }

    /// <summary>
    /// Generates a template based on current configuration.
    /// </summary>
    public ConfigTemplate GenerateFromConfig(AppConfig config, string name = "Custom")
    {
        return new ConfigTemplate
        {
            Name = name,
            Description = $"Generated from current configuration at {DateTimeOffset.UtcNow:O}",
            Json = JsonSerializer.Serialize(config, JsonOptions),
            Category = ConfigTemplateCategory.Custom
        };
    }

    /// <summary>
    /// Validates a configuration template.
    /// </summary>
    public ConfigTemplateValidationResult ValidateTemplate(string json)
    {
        var result = new ConfigTemplateValidationResult();

        try
        {
            var config = JsonSerializer.Deserialize<AppConfig>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (config == null)
            {
                result.Errors.Add("Failed to deserialize configuration");
                return result;
            }

            // Validate required fields
            if (string.IsNullOrWhiteSpace(config.DataRoot))
            {
                result.Warnings.Add("DataRoot is not specified, will use default 'data'");
            }

            if (config.DataSource == DataSourceKind.Alpaca)
            {
                if (config.Alpaca == null)
                {
                    result.Errors.Add("Alpaca configuration is required when DataSource is 'Alpaca'");
                }
                else if (string.IsNullOrWhiteSpace(config.Alpaca.KeyId) ||
                         config.Alpaca.KeyId == "YOUR_ALPACA_KEY_ID" ||
                         config.Alpaca.KeyId.StartsWith("${"))
                {
                    result.Warnings.Add("Alpaca KeyId needs to be configured (use environment variable or direct value)");
                }
            }

            if (config.Symbols == null || config.Symbols.Length == 0)
            {
                result.Warnings.Add("No symbols configured, SPY will be used as default");
            }

            result.IsValid = result.Errors.Count == 0;
        }
        catch (JsonException ex)
        {
            result.Errors.Add($"Invalid JSON: {ex.Message}");
        }

        return result;
    }
}

/// <summary>
/// A configuration template.
/// </summary>
public sealed class ConfigTemplate
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Json { get; set; } = "{}";
    public ConfigTemplateCategory Category { get; set; }
    public Dictionary<string, string>? EnvironmentVariables { get; set; }
}

/// <summary>
/// Configuration template categories.
/// </summary>
public enum ConfigTemplateCategory : byte
{
    Basic,
    Advanced,
    Provider,
    UseCase,
    Deployment,
    Custom
}

/// <summary>
/// Result of template validation.
/// </summary>
public sealed class ConfigTemplateValidationResult
{
    public bool IsValid { get; set; }
    public List<string> Errors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}
