using Meridian.Application.ProviderRouting;
using Meridian.Core.Logging;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.AlphaVantage;
using Meridian.Infrastructure.Adapters.Finnhub;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Infrastructure.Adapters.NasdaqDataLink;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Infrastructure.Adapters.Tiingo;
using Meridian.Infrastructure.Contracts;
using Serilog;

namespace Meridian.Application.Config.Credentials;

/// <summary>
/// Centralized credential resolver for all market data providers.
/// Resolves credentials from multiple sources with environment variables taking precedence.
/// </summary>
/// <remarks>
/// <para><b>Resolution Order (first match wins):</b></para>
/// <list type="number">
/// <item><description>Environment variables (recommended for production)</description></item>
/// <item><description>Secrets file (for local development)</description></item>
/// <item><description>Configuration file (not recommended for sensitive data)</description></item>
/// </list>
/// <para><b>Environment Variables:</b></para>
/// <list type="bullet">
/// <item><description>ALPACA_KEY_ID, ALPACA_SECRET_KEY - Alpaca Markets</description></item>
/// <item><description>POLYGON_API_KEY - Polygon.io</description></item>
/// <item><description>TIINGO_API_TOKEN - Tiingo</description></item>
/// <item><description>FINNHUB_API_KEY - Finnhub</description></item>
/// <item><description>ALPHA_VANTAGE_API_KEY - Alpha Vantage</description></item>
/// <item><description>FRED_API_KEY - FRED Economic Data</description></item>
/// <item><description>NASDAQ_DATA_LINK_API_KEY (optional) - Nasdaq Data Link</description></item>
/// <item><description>OPENFIGI_API_KEY - OpenFIGI</description></item>
/// <item><description>NYSE_API_KEY, NYSE_API_SECRET, NYSE_CLIENT_ID - NYSE</description></item>
/// <item><description>RABBITMQ_USERNAME, RABBITMQ_PASSWORD - RabbitMQ</description></item>
/// <item><description>AZURE_SERVICEBUS_CONNECTION_STRING - Azure Service Bus</description></item>
/// </list>
/// </remarks>
public sealed class ProviderCredentialResolver
{
    private readonly ILogger _log;

    public ProviderCredentialResolver(ILogger? log = null)
    {
        _log = log ?? LoggingSetup.ForContext<ProviderCredentialResolver>();
    }

    /// <summary>
    /// Creates a credential context for a provider type using declared credential attributes
    /// plus any config values supplied for fallback.
    /// </summary>
    public ICredentialContext CreateContext(
        Type providerType,
        IReadOnlyDictionary<string, string?>? configuredValues = null)
    {
        ArgumentNullException.ThrowIfNull(providerType);

        return AttributeCredentialResolver.ForType(providerType, credentialName =>
        {
            string? configuredValue = null;
            configuredValues?.TryGetValue(credentialName, out configuredValue);
            return ResolveCredential(
                GetPrimaryEnvironmentVariable(providerType, credentialName),
                configuredValue,
                FormatCredentialName(providerType, credentialName));
        });
    }

    /// <summary>
    /// Resolves OpenFIGI API key from environment or config.
    /// </summary>
    public string? ResolveOpenFigi(string? configApiKey = null)
    {
        return ResolveCredential("OPENFIGI_API_KEY", configApiKey, "OpenFIGI ApiKey");
    }

    /// <summary>
    /// Resolves NYSE credentials from environment or config.
    /// </summary>
    public (string? ApiKey, string? ApiSecret, string? ClientId) ResolveNyse(
        string? configApiKey = null,
        string? configApiSecret = null,
        string? configClientId = null)
    {
        var apiKey = ResolveCredential("NYSE_API_KEY", configApiKey, "NYSE ApiKey");
        var apiSecret = ResolveCredential("NYSE_API_SECRET", configApiSecret, "NYSE ApiSecret");
        var clientId = ResolveCredential("NYSE_CLIENT_ID", configClientId, "NYSE ClientId");
        return (apiKey, apiSecret, clientId);
    }

    /// <summary>
    /// Resolves RabbitMQ credentials from environment or config.
    /// </summary>
    public (string Username, string Password) ResolveRabbitMq(
        string? configUsername = null,
        string? configPassword = null)
    {
        var resolvedUsername = ResolveCredential("RABBITMQ_USERNAME", configUsername, "RabbitMQ Username");
        var resolvedPassword = ResolveCredential("RABBITMQ_PASSWORD", configPassword, "RabbitMQ Password");
        var username = resolvedUsername ?? "guest";
        var password = resolvedPassword ?? "guest";

        if (resolvedUsername is null && resolvedPassword is null)
        {
            _log.Warning("RabbitMQ credentials not configured; defaulting to guest/guest");
        }

        return (username, password);
    }

    /// <summary>
    /// Resolves Azure Service Bus connection string from environment or config.
    /// </summary>
    public string? ResolveAzureServiceBus(string? configConnectionString = null)
    {
        return ResolveCredential("AZURE_SERVICEBUS_CONNECTION_STRING", configConnectionString, "Azure Service Bus ConnectionString");
    }

    private static string GetPrimaryEnvironmentVariable(Type providerType, string credentialName)
    {
        return providerType switch
        {
            var type when type == typeof(AlpacaHistoricalDataProvider) && credentialName == "ALPACA_KEY_ID" => "ALPACA_KEY_ID",
            var type when type == typeof(AlpacaHistoricalDataProvider) && credentialName == "ALPACA_SECRET_KEY" => "ALPACA_SECRET_KEY",
            var type when type == typeof(PolygonHistoricalDataProvider) && credentialName == "POLYGON_API_KEY" => "POLYGON_API_KEY",
            var type when type == typeof(TiingoHistoricalDataProvider) && credentialName == "TIINGO_API_TOKEN" => "TIINGO_API_TOKEN",
            var type when type == typeof(FinnhubHistoricalDataProvider) && credentialName == "FINNHUB_API_KEY" => "FINNHUB_API_KEY",
            var type when type == typeof(AlphaVantageHistoricalDataProvider) && credentialName == "ALPHA_VANTAGE_API_KEY" => "ALPHA_VANTAGE_API_KEY",
            var type when type == typeof(FredHistoricalDataProvider) && credentialName == "FRED_API_KEY" => "FRED_API_KEY",
            var type when type == typeof(NasdaqDataLinkHistoricalDataProvider) && credentialName == "NASDAQ_DATA_LINK_API_KEY" => "NASDAQ_DATA_LINK_API_KEY",
            _ => credentialName
        };
    }

    private static string FormatCredentialName(Type providerType, string credentialName)
    {
        var providerName = providerType.Name.Replace("HistoricalDataProvider", string.Empty, StringComparison.Ordinal);
        return $"{providerName} {credentialName}";
    }

    /// <summary>
    /// Resolves a single credential value with environment variable taking precedence.
    /// </summary>
    /// <param name="envVarName">Environment variable name to check first.</param>
    /// <param name="configValue">Configuration file value to fall back to.</param>
    /// <param name="credentialName">Human-readable credential name for logging.</param>
    /// <returns>Resolved credential value or null if not found.</returns>
    public string? ResolveCredential(string envVarName, string? configValue, string credentialName)
    {
        // 1. Try environment variable first (recommended)
        var envValue = Environment.GetEnvironmentVariable(envVarName);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            _log.Debug("Resolved {CredentialName} from environment variable {EnvVar}", credentialName, envVarName);
            return envValue.Trim();
        }

        // 2. Try config value if provided and not a placeholder
        var trimmedConfigValue = configValue?.Trim();
        if (trimmedConfigValue is not null && CredentialPlaceholderDetector.LooksLikeRealCredential(trimmedConfigValue))
        {
            _log.Debug("Resolved {CredentialName} from configuration (consider using env var {EnvVar} instead)",
                credentialName, envVarName);
            return trimmedConfigValue;
        }

        // 3. Not found
        _log.Debug("{CredentialName} not configured. Set {EnvVar} environment variable.", credentialName, envVarName);
        return null;
    }

    /// <summary>
    /// Validates that required credentials are present for a provider.
    /// </summary>
    /// <param name="providerName">Provider name for error messages.</param>
    /// <param name="credentials">Dictionary of credential name to value pairs.</param>
    /// <exception cref="InvalidOperationException">If any required credential is missing.</exception>
    public void ValidateRequired(string providerName, params (string Name, string? Value, string EnvVar)[] credentials)
    {
        var missing = credentials
            .Where(c => string.IsNullOrWhiteSpace(c.Value))
            .ToList();

        if (missing.Count > 0)
        {
            var envVars = string.Join(", ", missing.Select(m => m.EnvVar));
            throw new InvalidOperationException(
                $"Missing required credentials for {providerName}. Set environment variable(s): {envVars}");
        }
    }

    /// <summary>
    /// Gets a summary of configured credentials (without revealing values).
    /// Market-data providers are judged by the variables their adapter classes declare through
    /// <see cref="RequiresCredentialAttribute"/>, which are the variables the adapters read at
    /// runtime; a provider counts as configured only when every required credential is set
    /// (or, when all are optional, when any is set).
    /// </summary>
    public IReadOnlyDictionary<string, bool> GetCredentialStatus()
        => GetCredentialStatus(Environment.GetEnvironmentVariable);

    internal static IReadOnlyDictionary<string, bool> GetCredentialStatus(Func<string, string?> readEnvironment)
    {
        ArgumentNullException.ThrowIfNull(readEnvironment);

        return new Dictionary<string, bool>
        {
            ["Alpaca"] = HasDeclaredCredentials("alpaca", readEnvironment, "ALPACA_KEY_ID"),
            ["Polygon"] = HasDeclaredCredentials("polygon", readEnvironment, "POLYGON_API_KEY"),
            ["Tiingo"] = HasDeclaredCredentials("tiingo", readEnvironment, "TIINGO_API_TOKEN"),
            ["Finnhub"] = HasDeclaredCredentials("finnhub", readEnvironment, "FINNHUB_API_KEY"),
            ["AlphaVantage"] = HasDeclaredCredentials("alphavantage", readEnvironment, "ALPHA_VANTAGE_API_KEY"),
            ["FRED"] = HasDeclaredCredentials("fred", readEnvironment, "FRED_API_KEY"),
            ["Nasdaq"] = HasDeclaredCredentials("nasdaq", readEnvironment, "NASDAQ_DATA_LINK_API_KEY"),
            ["OpenFigi"] = HasDeclaredCredentials("openfigi", readEnvironment, "OPENFIGI_API_KEY"),
            ["NYSE"] = HasDeclaredCredentials("nyse", readEnvironment, "NYSE_API_KEY"),
            ["RabbitMQ"] = !string.IsNullOrEmpty(readEnvironment("RABBITMQ_PASSWORD")),
            ["AzureServiceBus"] = !string.IsNullOrEmpty(readEnvironment("AZURE_SERVICEBUS_CONNECTION_STRING"))
        };
    }

    private static bool HasDeclaredCredentials(string providerId, Func<string, string?> readEnvironment, string fallbackVariable)
    {
        var descriptor = ProviderCapabilityDescriptorCatalog.Descriptors
            .FirstOrDefault(item => string.Equals(item.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
        var declarations = descriptor is null
            ? []
            : ProviderCapabilityReportBuilder.GetCredentialDeclarations(descriptor);

        // Families whose adapters declare no credential keep the historical single-variable check.
        if (declarations.Count == 0)
            return !string.IsNullOrEmpty(readEnvironment(fallbackVariable));

        var required = declarations.Where(static declaration => !declaration.Optional).ToArray();
        return required.Length > 0
            ? required.All(declaration => ProviderCapabilityReportBuilder.IsPresent(declaration, readEnvironment))
            : declarations.Any(declaration => ProviderCapabilityReportBuilder.IsPresent(declaration, readEnvironment));
    }
}
