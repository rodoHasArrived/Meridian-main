using System.Reflection;
using System.Text.Json;
using Meridian.Core.Logging;
using Serilog;

namespace Meridian.Core.Config;

/// <summary>
/// Service for applying environment variable overrides to configuration.
/// Implements QW-25: Config Environment Override.
/// </summary>
public sealed class ConfigEnvironmentOverride
{
    private readonly ILogger _log = LoggingSetup.ForContext<ConfigEnvironmentOverride>();

    /// <summary>
    /// Environment variable prefix for configuration overrides.
    /// </summary>
    public const string EnvPrefix = "MDC_";

    /// <summary>
    /// Mapping of environment variables to configuration paths.
    /// </summary>
    private static readonly Dictionary<string, string> EnvToConfigMapping = new(StringComparer.OrdinalIgnoreCase)
    {
        // Core settings
        ["MDC_DATA_ROOT"] = "DataRoot",
        ["MDC_COMPRESS"] = "Compress",
        ["MDC_DATASOURCE"] = "DataSource",
        ["MDC_SYMBOLS"] = "Symbols",
        ["MDC_SYNTHETIC_MODE"] = "Synthetic:Enabled",

        // Alpaca settings
        ["MDC_ALPACA_KEY_ID"] = "Alpaca:KeyId",
        ["MDC_ALPACA_SECRET_KEY"] = "Alpaca:SecretKey",
        ["MDC_ALPACA_FEED"] = "Alpaca:Feed",
        ["MDC_ALPACA_OPTIONS_FEED"] = "Alpaca:OptionsFeed",
        ["MDC_ALPACA_OPTIONS_UNDERLYING_FEED"] = "Alpaca:OptionsUnderlyingFeed",
        ["MDC_ALPACA_SANDBOX"] = "Alpaca:UseSandbox",
        ["MDC_ALPACA_QUOTES"] = "Alpaca:SubscribeQuotes",

        // Interactive Brokers socket settings
        ["MDC_IB_HOST"] = "IB:Host",
        ["MDC_IB_PORT"] = "IB:Port",
        ["MDC_IB_CLIENT_ID"] = "IB:ClientId",
        ["MDC_IB_PAPER"] = "IB:UsePaperTrading",
        ["MDC_IB_SUBSCRIBE_DEPTH"] = "IB:SubscribeDepth",
        ["MDC_IB_DEPTH_LEVELS"] = "IB:DepthLevels",
        ["MDC_IB_TICK_BY_TICK"] = "IB:TickByTick",

        // Interactive Brokers Client Portal settings
        ["MDC_IB_CLIENT_PORTAL_ENABLED"] = "IBClientPortal:Enabled",
        ["MDC_IB_CLIENT_PORTAL_BASE_URL"] = "IBClientPortal:BaseUrl",
        ["MDC_IB_CLIENT_PORTAL_ALLOW_SELF_SIGNED"] = "IBClientPortal:AllowSelfSignedCertificates",

        // Legacy Alpaca env vars (without MDC_ prefix)
        ["ALPACA_KEY_ID"] = "Alpaca:KeyId",
        ["ALPACA_SECRET_KEY"] = "Alpaca:SecretKey",

        // Storage settings
        ["MDC_STORAGE_NAMING"] = "Storage:NamingConvention",
        ["MDC_STORAGE_PARTITION"] = "Storage:DatePartition",
        ["MDC_STORAGE_RETENTION_DAYS"] = "Storage:RetentionDays",
        ["MDC_STORAGE_MAX_MB"] = "Storage:MaxTotalMegabytes",

        // Backfill settings
        ["MDC_BACKFILL_ENABLED"] = "Backfill:Enabled",
        ["MDC_BACKFILL_PROVIDER"] = "Backfill:Provider",
        ["MDC_BACKFILL_SYMBOLS"] = "Backfill:Symbols",
        ["MDC_BACKFILL_FROM"] = "Backfill:From",
        ["MDC_BACKFILL_TO"] = "Backfill:To",

        // Provider API keys
        ["POLYGON_API_KEY"] = "Backfill:Providers:Polygon:ApiKey",
        ["TIINGO_API_TOKEN"] = "Backfill:Providers:Tiingo:ApiToken",
        ["FINNHUB_API_KEY"] = "Backfill:Providers:Finnhub:ApiKey",
        ["ALPHA_VANTAGE_API_KEY"] = "Backfill:Providers:AlphaVantage:ApiKey"
    };

    /// <summary>
    /// Applies environment variable overrides to configuration.
    /// </summary>
    public AppConfig ApplyOverrides(AppConfig config)
    {
        var appliedOverrides = new List<string>();
        var result = config;

        foreach (var (envVar, configPath) in EnvToConfigMapping)
        {
            var value = Environment.GetEnvironmentVariable(envVar);
            if (string.IsNullOrEmpty(value))
                continue;

            try
            {
                result = ApplyOverride(result, configPath, value);
                appliedOverrides.Add($"{envVar} -> {configPath}");
            }
            catch (Meridian.Core.Exceptions.ConfigurationException)
            {
                // A recognized variable carrying an invalid value (e.g. a typo'd MDC_DATASOURCE)
                // must fail startup instead of being quietly skipped.
                throw;
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Failed to apply environment override {EnvVar} to {Path}", envVar, configPath);
            }
        }

        // Also check for generic MDC_ prefixed variables
        foreach (System.Collections.DictionaryEntry env in Environment.GetEnvironmentVariables())
        {
            var key = env.Key.ToString();
            if (key == null || !key.StartsWith(EnvPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            // Skip already mapped variables
            if (EnvToConfigMapping.ContainsKey(key))
                continue;

            // Convert MDC_SOME_SETTING to Some:Setting
            var configPath = ConvertEnvVarToConfigPath(key);
            var value = env.Value?.ToString();

            if (string.IsNullOrEmpty(value))
                continue;

            try
            {
                result = ApplyOverride(result, configPath, value);
                appliedOverrides.Add($"{key} -> {configPath}");
            }
            catch (Exception ex)
            {
                _log.Debug(ex, "Could not apply generic override {EnvVar} to {Path}", key, configPath);
            }
        }

        if (appliedOverrides.Count > 0)
        {
            _log.Information("Applied {Count} environment variable overrides: {Overrides}",
                appliedOverrides.Count, string.Join(", ", appliedOverrides));
        }

        return result;
    }

    /// <summary>
    /// Gets all recognized environment variables and their current values.
    /// </summary>
    public IReadOnlyList<EnvironmentOverrideInfo> GetRecognizedVariables()
    {
        var variables = new List<EnvironmentOverrideInfo>();

        foreach (var (envVar, configPath) in EnvToConfigMapping)
        {
            var value = Environment.GetEnvironmentVariable(envVar);
            var isSensitive = IsSensitiveVariable(envVar);

            variables.Add(new EnvironmentOverrideInfo
            {
                EnvironmentVariable = envVar,
                ConfigPath = configPath,
                CurrentValue = isSensitive && !string.IsNullOrEmpty(value) ? "[SET]" : value,
                IsSet = !string.IsNullOrEmpty(value),
                IsSensitive = isSensitive
            });
        }

        return variables.OrderBy(v => v.EnvironmentVariable).ToList();
    }

    /// <summary>
    /// Gets documentation for all supported environment variables.
    /// </summary>
    public string GetDocumentation()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# Environment Variable Configuration");
        sb.AppendLine();
        sb.AppendLine("The following environment variables can be used to override configuration:");
        sb.AppendLine();

        var groups = EnvToConfigMapping
            .GroupBy(kvp => GetCategory(kvp.Key))
            .OrderBy(g => g.Key);

        foreach (var group in groups)
        {
            sb.AppendLine($"## {group.Key}");
            sb.AppendLine();

            foreach (var (envVar, configPath) in group.OrderBy(kvp => kvp.Key))
            {
                var desc = GetVariableDescription(envVar);
                sb.AppendLine($"- `{envVar}` -> `{configPath}`");
                if (!string.IsNullOrEmpty(desc))
                    sb.AppendLine($"  {desc}");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private AppConfig ApplyOverride(AppConfig config, string path, string value)
    {
        var parts = path.Split(':');

        return parts[0] switch
        {
            "DataRoot" => config with { DataRoot = value },
            "Compress" => config with { Compress = ParseBool(value) },
            "DataSource" => config with { DataSource = ParseDataSource(value) },
            "Symbols" => config with { Symbols = ParseSymbols(value, config.Symbols) },
            "Synthetic" => ApplySyntheticOverride(config, parts.Skip(1).ToArray(), value),
            "Alpaca" => ApplyAlpacaOverride(config, parts.Skip(1).ToArray(), value),
            "IB" => ApplyIbOverride(config, parts.Skip(1).ToArray(), value),
            "IBClientPortal" => ApplyIbClientPortalOverride(config, parts.Skip(1).ToArray(), value),
            "Storage" => ApplyStorageOverride(config, parts.Skip(1).ToArray(), value),
            "Backfill" => ApplyBackfillOverride(config, parts.Skip(1).ToArray(), value),
            _ => config
        };
    }


    private AppConfig ApplySyntheticOverride(AppConfig config, string[] path, string value)
    {
        var synthetic = config.Synthetic ?? new SyntheticMarketDataConfig();

        if (path.Length == 0)
            return config;

        synthetic = path[0] switch
        {
            "Enabled" => synthetic with { Enabled = ParseBool(value) },
            _ => synthetic
        };

        if (path[0].Equals("Enabled", StringComparison.OrdinalIgnoreCase) && ParseBool(value))
        {
            var backfill = config.Backfill ?? new BackfillConfig();
            var providers = backfill.Providers ?? new BackfillProvidersConfig();
            providers = providers with { Synthetic = synthetic };
            backfill = backfill with { Providers = providers };
            return config with { Synthetic = synthetic, Backfill = backfill, DataSource = DataSourceKind.Synthetic };
        }

        return config with { Synthetic = synthetic };
    }

    private AppConfig ApplyAlpacaOverride(AppConfig config, string[] path, string value)
    {
        var alpaca = config.Alpaca ?? new AlpacaOptions();

        if (path.Length == 0)
            return config;

        alpaca = path[0] switch
        {
            "KeyId" when !string.IsNullOrWhiteSpace(value) => alpaca with { KeyId = value },
            "SecretKey" when !string.IsNullOrWhiteSpace(value) => alpaca with { SecretKey = value },
            "Feed" => alpaca with { Feed = ParseAlpacaStockFeed(value) },
            "OptionsFeed" => alpaca with { OptionsFeed = value },
            "OptionsUnderlyingFeed" => alpaca with { OptionsUnderlyingFeed = value },
            "UseSandbox" => alpaca with { UseSandbox = ParseBooleanOverride("MDC_ALPACA_SANDBOX", value) },
            "SubscribeQuotes" => alpaca with { SubscribeQuotes = ParseBooleanOverride("MDC_ALPACA_QUOTES", value) },
            _ => alpaca
        };

        return config with { Alpaca = alpaca };
    }

    private AppConfig ApplyIbOverride(AppConfig config, string[] path, string value)
    {
        var ib = config.IB ?? new IBOptions();

        if (path.Length == 0)
            return config;

        ib = path[0] switch
        {
            "Host" => ib with { Host = value },
            "Port" => ib with { Port = ParseInt(value) ?? ib.Port },
            "ClientId" => ib with { ClientId = ParseInt(value) ?? ib.ClientId },
            "UsePaperTrading" => ib with { UsePaperTrading = ParseBool(value) },
            "SubscribeDepth" => ib with { SubscribeDepth = ParseBool(value) },
            "DepthLevels" => ib with { DepthLevels = ParseInt(value) ?? ib.DepthLevels },
            "TickByTick" => ib with { TickByTick = ParseBool(value) },
            _ => ib
        };

        return config with { IB = ib };
    }

    private AppConfig ApplyIbClientPortalOverride(AppConfig config, string[] path, string value)
    {
        var clientPortal = config.IBClientPortal ?? new IBClientPortalOptions();

        if (path.Length == 0)
            return config;

        clientPortal = path[0] switch
        {
            "Enabled" => clientPortal with { Enabled = ParseBool(value) },
            "BaseUrl" => clientPortal with { BaseUrl = value },
            "AllowSelfSignedCertificates" => clientPortal with { AllowSelfSignedCertificates = ParseBool(value) },
            _ => clientPortal
        };

        return config with { IBClientPortal = clientPortal };
    }

    private AppConfig ApplyStorageOverride(AppConfig config, string[] path, string value)
    {
        var storage = config.Storage ?? new StorageConfig();

        if (path.Length == 0)
            return config;

        storage = path[0] switch
        {
            "NamingConvention" => storage with { NamingConvention = value },
            "DatePartition" => storage with { DatePartition = value },
            "RetentionDays" => storage with { RetentionDays = ParseInt(value) },
            "MaxTotalMegabytes" => storage with { MaxTotalMegabytes = ParseLong(value) },
            _ => storage
        };

        return config with { Storage = storage };
    }

    private AppConfig ApplyBackfillOverride(AppConfig config, string[] path, string value)
    {
        var backfill = config.Backfill ?? new BackfillConfig();

        if (path.Length == 0)
            return config;

        if (path[0] == "Providers" && path.Length >= 3)
        {
            // Handle provider-specific settings
            var providers = backfill.Providers ?? new BackfillProvidersConfig();
            // For simplicity, we'll skip nested provider config in this implementation
            return config;
        }

        backfill = path[0] switch
        {
            "Enabled" => backfill with { Enabled = ParseBool(value) },
            "Provider" => backfill with { Provider = value },
            "Symbols" => backfill with { Symbols = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) },
            "From" => backfill with { From = DateOnly.TryParse(value, out var from) ? from : backfill.From },
            "To" => backfill with { To = DateOnly.TryParse(value, out var to) ? to : backfill.To },
            _ => backfill
        };

        return config with { Backfill = backfill };
    }

    private static string ConvertEnvVarToConfigPath(string envVar)
    {
        // Remove MDC_ prefix
        var path = envVar.Substring(EnvPrefix.Length);

        // Convert SOME_SETTING to Some:Setting
        var parts = path.Split('_');
        return string.Join(":", parts.Select(p =>
            char.ToUpper(p[0]) + p.Substring(1).ToLower()));
    }

    /// <summary>Normalize a stock feed selected through the environment before opening the socket.</summary>
    public static string ParseAlpacaStockFeed(string value)
    {
        var feed = value.Trim().ToLowerInvariant();
        if (AlpacaOptions.IsEquityMarketFeed(feed))
            return feed;
        throw new Meridian.Core.Exceptions.ConfigurationException(
            "Invalid Alpaca stock feed. Check MDC_ALPACA_FEED or the ALPACA_FEED setup default.");
    }

    /// <summary>Use the same flag values during setup and startup. An invalid
    /// setting must never silently select a different endpoint or disable a channel.</summary>
    public static bool ParseBooleanOverride(string variable, string value)
    {
        var text = value.Trim();
        if (ParseBool(text))
            return true;
        if (text.Equals("false", StringComparison.OrdinalIgnoreCase) || text == "0" ||
            text.Equals("no", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new Meridian.Core.Exceptions.ConfigurationException(
            $"Invalid {variable} setting. Use true, false, yes, no, 1 or 0.");
    }

    private static bool ParseBool(string value)
    {
        return value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("1", StringComparison.Ordinal) ||
               value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static int? ParseInt(string value)
    {
        return int.TryParse(value, out var result) ? result : null;
    }

    private static long? ParseLong(string value)
    {
        return long.TryParse(value, out var result) ? result : null;
    }

    private static DataSourceKind ParseDataSource(string value)
    {
        // Enum.TryParse accepts numeric strings for undefined values ("99"), so IsDefined
        // is required to keep the fail-closed contract.
        if (Enum.TryParse<DataSourceKind>(value, ignoreCase: true, out var result) && Enum.IsDefined(result))
            return result;

        throw new Meridian.Core.Exceptions.ConfigurationException(
            $"Unknown data source '{value}' in MDC_DATASOURCE. " +
            $"Valid values: {string.Join(", ", Enum.GetNames<DataSourceKind>())}.",
            configPath: null,
            fieldName: "DataSource");
    }

    private static SymbolConfig[] ParseSymbols(string value, SymbolConfig[]? configured)
    {
        // MDC_SYMBOLS changes *which* symbols are collected, not *how*. Constructing bare
        // SymbolConfig records would silently re-apply the record defaults — SubscribeDepth = true
        // among them — and so undo a configuration that deliberately disabled depth, such as the
        // generated Docker template. SubscriptionOrchestrator registers each symbol with
        // MarketDepthCollector and takes an ownership lease before the client returns -1, and its
        // non-positive return path releases neither, so re-enabling depth here would leave a
        // phantom subscription for any provider that cannot serve it.
        //
        // The list is replaced wholesale, so the first configured symbol supplies the posture the
        // new entries inherit. With nothing configured, collect trades and leave depth off: the
        // environment cannot know whether the selected provider advertises Level2Book.
        //
        // Only the collection toggles are inherited. Copying the whole record would carry
        // per-symbol contract identity — LocalSymbol, ConId, Strike, expiry — onto unrelated
        // tickers, so the contract fields stay at their STK/SMART/USD defaults, which is what a
        // comma-separated ticker list can actually express. Anything needing those fields belongs
        // in JSON, as the reference states.
        var first = configured is { Length: > 0 } ? configured[0] : null;
        var subscribeTrades = first?.SubscribeTrades ?? true;
        var subscribeDepth = first?.SubscribeDepth ?? false;
        var depthLevels = first?.DepthLevels ?? 10;

        // SymbolConfigValidator matches ^[A-Z0-9\-\.\/]+$, so a lowercase ticker typed into the
        // environment would otherwise fail validation rather than subscribe. Character validity
        // is deliberately left to that validator instead of being restated here.
        // Deduplicated case-insensitively because uppercasing merges spellings the operator wrote
        // as distinct: "SPY,spy" becomes two identical entries, and per-symbol validation accepts
        // both. SubscriptionOrchestrator.ApplyAsync then builds its desired set with
        // ToDictionary(..., StringComparer.OrdinalIgnoreCase), which throws on the duplicate key
        // and aborts collector startup. Dropping the repeat is the reading that matches intent —
        // naming a ticker twice means subscribing to it, not failing to start.
        var symbols = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(symbol => symbol.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(symbol => new SymbolConfig(
                symbol,
                SubscribeTrades: subscribeTrades,
                SubscribeDepth: subscribeDepth,
                DepthLevels: depthLevels))
            .ToArray();

        // Same fail-closed contract as MDC_DATASOURCE: a variable the operator deliberately set
        // must not resolve to "subscribe to nothing" in silence.
        if (symbols.Length == 0)
        {
            throw new Meridian.Core.Exceptions.ConfigurationException(
                $"MDC_SYMBOLS was set to '{value}' but contains no symbols. " +
                "Expected a comma-separated list such as 'SPY,QQQ'.",
                configPath: null,
                fieldName: "Symbols");
        }

        return symbols;
    }

    private static bool IsSensitiveVariable(string envVar)
    {
        var sensitivePatterns = new[] { "KEY", "SECRET", "PASSWORD", "TOKEN", "PASS" };
        return sensitivePatterns.Any(p => envVar.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    private static string GetCategory(string envVar)
    {
        if (envVar.StartsWith("MDC_ALPACA") || envVar.StartsWith("ALPACA"))
            return "Alpaca Configuration";
        if (envVar.StartsWith("MDC_IB_CLIENT_PORTAL"))
            return "Interactive Brokers Client Portal";
        if (envVar.StartsWith("MDC_IB"))
            return "Interactive Brokers";
        if (envVar.StartsWith("MDC_STORAGE"))
            return "Storage Configuration";
        if (envVar.StartsWith("MDC_BACKFILL"))
            return "Backfill Configuration";
        if (envVar.StartsWith("MDC_SYNTHETIC"))
            return "Synthetic Provider";
        if (envVar.Contains("API_KEY") || envVar.Contains("TOKEN"))
            return "API Keys";
        return "Core Configuration";
    }

    private static string GetVariableDescription(string envVar)
    {
        return envVar switch
        {
            "MDC_DATA_ROOT" => "Root directory for data storage",
            "MDC_COMPRESS" => "Enable gzip compression (true/false)",
            "MDC_DATASOURCE" => "Data source provider (IB, Alpaca, Polygon, NYSE, Synthetic)",
            "MDC_SYNTHETIC_MODE" => "Enable the built-in synthetic/offline market data provider",
            "MDC_ALPACA_FEED" => "Alpaca stock feed (iex, sip, delayed_sip, boats or overnight)",
            "MDC_ALPACA_OPTIONS_FEED" => "Explicit Alpaca options feed (indicative or opra)",
            "MDC_ALPACA_OPTIONS_UNDERLYING_FEED" => "Independent option underlying trade feed (iex, sip or delayed_sip)",
            "MDC_IB_HOST" => "Interactive Brokers TWS/Gateway host",
            "MDC_IB_PORT" => "Interactive Brokers TWS/Gateway socket port",
            "MDC_IB_CLIENT_ID" => "Interactive Brokers API client id",
            "MDC_IB_PAPER" => "Whether to target Interactive Brokers paper trading",
            "MDC_IB_CLIENT_PORTAL_BASE_URL" => "Interactive Brokers Client Portal base URL",
            "MDC_BACKFILL_SYMBOLS" => "Comma-separated list of symbols",
            _ => ""
        };
    }
}

/// <summary>
/// Information about an environment variable override.
/// </summary>
public sealed class EnvironmentOverrideInfo
{
    public string EnvironmentVariable { get; set; } = "";
    public string ConfigPath { get; set; } = "";
    public string? CurrentValue { get; set; }
    public bool IsSet { get; set; }
    public bool IsSensitive { get; set; }
}
