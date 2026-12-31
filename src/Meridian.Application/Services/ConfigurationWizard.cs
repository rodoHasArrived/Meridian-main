using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Meridian.Application.Wizard;
using Meridian.Application.Wizard.Core;
using Meridian.Application.Wizard.Steps;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Serilog;

namespace Meridian.Application.Services;

/// <summary>
/// Interactive configuration wizard for first-time setup.
/// Guides users through configuration with a step-by-step process.
/// Delegates orchestration to <see cref="WizardCoordinator"/> and individual
/// <see cref="IWizardStep"/> implementations.
/// </summary>
public sealed class ConfigurationWizard
{
    private readonly ILogger _log = LoggingSetup.ForContext<ConfigurationWizard>();
    private readonly AutoConfigurationService _autoConfig;
    private readonly TextWriter _output;
    private readonly TextReader _input;
    private readonly ProviderCredentialOwnershipPolicy _ownershipPolicy;
    private string? TargetConfigPath { get; init; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public ConfigurationWizard(TextWriter? output = null, TextReader? input = null,
        ProviderCredentialOwnershipPolicy? ownershipPolicy = null)
    {
        _autoConfig = new AutoConfigurationService();
        _output = output ?? Console.Out;
        _input = input ?? Console.In;
        _ownershipPolicy = ownershipPolicy ?? ProviderCredentialOwnershipPolicy.ForCurrentEnvironment();
    }

    // Bind each invocation to the host's resolved installation, without changing the
    // default wizard or weakening ownership checks on either side of the boundary.
    internal ConfigurationWizard ForStore(ConfigStore target, ProviderCredentialOwnershipPolicy policy)
        => new(_output, _input, new ProviderCredentialOwnershipPolicy(
            policy.RequireExplicitOwnership || target.OwnershipPolicy.RequireExplicitOwnership || _ownershipPolicy.RequireExplicitOwnership))
        { TargetConfigPath = target.ConfigPath };

    /// <summary>
    /// Runs the interactive configuration wizard using the step-graph coordinator.
    /// </summary>
    public async Task<WizardResult> RunAsync(CancellationToken ct = default)
    {
        try
        {
            PrintHeader();

            var coordinator = WizardWorkflowFactory.CreateInteractive(_autoConfig, _output, _input, _ownershipPolicy);
            var context = new WizardContext { TargetConfigPath = TargetConfigPath };

            await coordinator.RunAsync(context, WizardStepId.DetectProviders, ct);

            if (context.IsCancelled || context.FinalConfig == null)
                return new WizardResult(Success: false, Config: null, ConfigPath: null);

            if (context.SavedConfigPath != null)
                PrintNextSteps(context.SavedConfigPath, context.FinalConfig.DataSource);

            return new WizardResult(
                Success: context.SavedConfigPath != null,
                Config: context.FinalConfig,
                ConfigPath: context.SavedConfigPath);
        }
        catch (OperationCanceledException)
        {
            PrintLine("\nWizard cancelled.");
            return new WizardResult(Success: false, Config: null, ConfigPath: null);
        }
    }

    /// <summary>
    /// Runs a quick auto-configuration without interactive prompts.
    /// </summary>
    public WizardResult RunQuickSetup()
    {
        var result = PrepareAutoSetup();
        var path = TargetConfigPath ?? Path.Combine("config", "appsettings.json");
        SaveConfiguration(result.Config, path);
        return FinishAutoSetup(result, path);
    }

    internal async Task<WizardResult> RunQuickSetupAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = PrepareAutoSetup();
        var path = await SaveGeneratedAndReportAsync(result.Config, ct).ConfigureAwait(false);
        return FinishAutoSetup(result, path);
    }

    private AutoConfigurationService.AutoConfigResult PrepareAutoSetup()
    {
        PrintHeader();
        PrintLine("Running quick auto-configuration...\n");

        var result = _autoConfig.AutoConfigure();

        if (result.AppliedFixes.Count > 0)
        {
            PrintLine("Applied automatic fixes:");
            foreach (var fix in result.AppliedFixes)
                PrintLine($"  - {fix}");
            PrintLine();
        }

        if (result.Warnings.Count > 0)
        {
            PrintWarning("Warnings:");
            foreach (var warning in result.Warnings)
                PrintLine($"  - {warning}");
            PrintLine();
        }

        PrintLine("Detected providers:");
        foreach (var provider in result.DetectedProviders)
        {
            var status = provider.HasCredentials ? "[configured]" : "[--]";
            PrintLine($"  {status} {provider.DisplayName}");
        }
        PrintLine();

        return result;
    }

    private WizardResult FinishAutoSetup(AutoConfigurationService.AutoConfigResult result, string configPath)
    {
        if (result.Recommendations.Count > 0)
        {
            PrintLine("\nRecommendations:");
            foreach (var rec in result.Recommendations)
                PrintLine($"  - {rec}");
        }

        PrintNextSteps(configPath, result.Config.DataSource);

        return new WizardResult(Success: true, Config: result.Config, ConfigPath: configPath);
    }

    internal async Task CheckQuickstartAccessAsync(AppConfig config, CredentialValidationService validator, CancellationToken ct)
    {
        PrintLine("  Checking market-data endpoints only. Streaming access remains unverified.");
        var validationSummary = await validator.ValidateMarketDataAsync(config, ct);

        foreach (var r in validationSummary.Results)
        {
            var status = r.IsValid ? "[OK]" : "[FAIL]";
            PrintLine($"  {status} {r.Provider} ({r.ResponseTime.TotalMilliseconds:F0}ms)");
        }

        if (!validationSummary.AllValid)
        {
            PrintWarning("  Could not verify all configured data endpoints.");
        }
    }

    /// <summary>
    /// Saves a starter configuration and checks configured market-data endpoints.
    /// </summary>
    public async Task<WizardResult> RunQuickstartAsync(CancellationToken ct = default)
    {
        PrintLine("=".PadRight(60, '='));
        PrintLine("  Meridian - Quickstart");
        PrintLine("=".PadRight(60, '='));
        PrintLine();

        // Step 1: Auto-detect providers from environment
        PrintLine("[1/4] Detecting providers from environment...");
        var autoResult = _autoConfig.AutoConfigure();

        var configuredProviders = autoResult.DetectedProviders.Where(p => p.HasCredentials).ToList();

        PrintLine($"  Found {configuredProviders.Count} configured provider(s)");
        foreach (var p in configuredProviders)
            PrintLine($"    [configured] {p.DisplayName}");

        if (configuredProviders.Count == 0)
        {
            PrintLine("  No API credentials found - using free providers (Yahoo, Stooq) for backfill.");
            PrintLine("  Tip: Set ALPACA_KEY_ID + ALPACA_SECRET_KEY for real-time streaming.\n");
        }

        // Step 2: Generate config
        PrintLine("\n[2/4] Generating configuration...");
        var config = ProviderConfigurationCredentialGuard.Prepare(autoResult.Config, _ownershipPolicy);
        PrintLine($"  Data source: {config.DataSource}");
        PrintLine($"  Symbols: {string.Join(", ", (config.Symbols ?? []).Select(s => s.Symbol))}");
        PrintLine($"  Storage: {config.Storage?.Profile ?? "default"}");

        // Step 3: Validate credentials if any
        if (configuredProviders.Count > 0)
        {
            PrintLine("\n[3/4] Checking data access...");
            try
            {
                await using var validator = new CredentialValidationService();
                await CheckQuickstartAccessAsync(config, validator, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                PrintWarning("  Could not verify data access. Continuing with setup.");
            }
        }
        else
        {
            PrintLine("\n[3/4] Skipping credential validation (no API keys configured).");
        }

        // Step 4: Save config
        PrintLine("\n[4/4] Saving configuration...");
        var configPath = await SaveGeneratedAndReportAsync(config, ct).ConfigureAwait(false);

        PrintNextSteps(configPath, config.DataSource);

        return new WizardResult(Success: true, Config: config, ConfigPath: configPath);
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    private void PrintHeader()
    {
        PrintLine("=".PadRight(60, '='));
        PrintLine("  Meridian - Configuration Wizard");
        PrintLine("=".PadRight(60, '='));
        PrintLine();
    }

    private void PrintNextSteps(string savedPath, DataSourceKind dataSource)
    {
        PrintLine();
        PrintSuccess("=".PadRight(60, '='));
        PrintSuccess(dataSource == DataSourceKind.Synthetic ? "  Starter configuration saved." : "  Configuration saved.");
        PrintSuccess("=".PadRight(60, '='));
        PrintLine();
        PrintLine($"  Configuration saved to: {savedPath}");
        PrintLine();
        PrintLine("  Next steps:");
        PrintLine("  -".PadRight(40, '-'));
        PrintLine();
        if (dataSource == DataSourceKind.Synthetic)
        {
            PrintLine("  The saved data source is Synthetic. Detecting keys does not enable live collection.");
            PrintLine("  The default synthetic dataset is disabled. Choose a source before validation.");
            PrintLine("  Use --wizard to select a market-data provider or explicitly enable a synthetic dataset.");
        }
        PrintLine("  Validate the configuration offline");
        PrintLine("    dotnet run --project src/Meridian -- --check-config");
        PrintLine("    For an alternate file, add --config followed by the saved path to each command.");
        if (dataSource is DataSourceKind.Alpaca or DataSourceKind.Polygon or DataSourceKind.Synthetic)
        {
            PrintLine("  Streaming access remains unverified. Check stock feeds and channels separately.");
            PrintLine("    docs/development/provider-implementation.md#check-a-stock-stream-without-trading");
        }

        PrintLine();
        PrintLine("  To start the desktop-local backend");
        PrintLine("    dotnet run --project src/Meridian -- --mode desktop");
        PrintLine($"    Local API endpoint: {ApiEndpointDefaults.LocalApiBaseUrl}");
        PrintLine("  Credential storage  docs/operators/provider-credentials.md");
        PrintLine("  Backfill            docs/operators/provider-backfill-operations.md");
        PrintLine("  Full documentation  docs/HELP.md");
        PrintLine();
    }

    private async Task<string> SaveGeneratedAndReportAsync(AppConfig config, CancellationToken ct)
    {
        var path = TargetConfigPath ?? Path.Combine("config", "appsettings.json");
        var backup = await SaveGeneratedAsync(config, path, _ownershipPolicy, ct).ConfigureAwait(false);
        if (backup != null)
            PrintLine($"  Backed up existing config to: {backup}");
        return path;
    }

    internal static async Task<string?> SaveGeneratedAsync(AppConfig config, string path,
        ProviderCredentialOwnershipPolicy policy, CancellationToken ct, bool alternate = false)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = ProviderConfigurationCredentialGuard.Prepare(config, policy);
        var store = new ConfigStore(path, policy);
        using var lease = await store.AcquireWriteLeaseAsync(ct).ConfigureAwait(false);
        var document = ConfigStore.SetupDocument(ForGeneratedFile(snapshot), store.ConfigPath, alternate);
        var json = JsonSerializer.Serialize(document, JsonOptions);
        var backup = await ConfigStore.BackUpForSetupAsync(store.ConfigPath, policy, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await ConfigStore.WriteSetupFileAsync(store.ConfigPath, json, ct).ConfigureAwait(false);
        return backup;
    }

    private void SaveConfiguration(AppConfig config, string path, CancellationToken ct = default)
    {
        WriteConfiguration(config, path, ct, ownershipPolicy: _ownershipPolicy, generated: true);
        _log.Information("Configuration saved to {Path}", path);
    }

    internal static void WriteConfiguration(AppConfig config, string path, CancellationToken ct = default,
        ProviderCredentialOwnershipPolicy? ownershipPolicy = null, bool generated = false)
    {
        ct.ThrowIfCancellationRequested();
        var policy = ownershipPolicy ?? ProviderCredentialOwnershipPolicy.ForCurrentEnvironment();
        var snapshot = ProviderConfigurationCredentialGuard.Prepare(config, policy);
        using var lease = generated ? new ConfigStore(path, policy).AcquireWriteLease() : null;
        snapshot = NewInstallationDefaults.ForWrite(snapshot, path);
        if (generated && policy.RequireExplicitOwnership && File.Exists(path))
            ProviderConfigurationCredentialGuard.ValidateJson(File.ReadAllText(path), policy);
        var json = JsonSerializer.Serialize(generated ? ForGeneratedFile(snapshot) : snapshot, JsonOptions);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        AtomicFileWriter.Write(path, json, ct);
    }

    // Quickstart and presets start with an empty configuration. The provider
    // credentials there came from the process environment. Remove them only
    // from the file copy, after the ownership check. Do not re-read the environment
    // here because keys may have rotated while the operator reviewed the settings.
    private static AppConfig ForGeneratedFile(AppConfig snapshot)
    {
        var copy = snapshot with
        {
            Alpaca = snapshot.Alpaca is { } alpaca ? alpaca with { KeyId = "", SecretKey = "" } : null,
            Polygon = snapshot.Polygon is { } polygon ? polygon with { ApiKey = null } : null
        };
        if (copy.Backfill?.Providers is not { } providers)
            return copy;

        var history = providers with
        {
            Alpaca = providers.Alpaca is { } a ? a with { KeyId = null, SecretKey = null } : null,
            Polygon = providers.Polygon is { } p ? p with { ApiKey = null } : null,
            Tiingo = providers.Tiingo is { } tiingo ? tiingo with { ApiToken = null } : null,
            Finnhub = providers.Finnhub is { } finnhub ? finnhub with { ApiKey = null } : null,
            AlphaVantage = providers.AlphaVantage is { } alpha ? alpha with { ApiKey = null } : null,
            Fred = providers.Fred is { } fred ? fred with { ApiKey = null } : null,
            Nasdaq = providers.Nasdaq is { } nasdaq ? nasdaq with { ApiKey = null } : null
        };
        return copy with { Backfill = copy.Backfill with { Providers = history } };
    }

    private void PrintLine(string text = "") => _output.WriteLine(text);

    private void PrintSuccess(string text)
    {
        var originalColor = Console.ForegroundColor;
        try
        {
            Console.ForegroundColor = ConsoleColor.Green;
            _output.WriteLine(text);
        }
        finally
        {
            Console.ForegroundColor = originalColor;
        }
    }

    private void PrintWarning(string text)
    {
        var originalColor = Console.ForegroundColor;
        try
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            _output.WriteLine(text);
        }
        finally
        {
            Console.ForegroundColor = originalColor;
        }
    }
}

/// <summary>
/// Result of running the configuration wizard.
/// </summary>
public sealed record WizardResult(
    bool Success,
    AppConfig? Config,
    string? ConfigPath
);

/// <summary>
/// Data source selection from wizard.
/// </summary>
public sealed class DataSourceSelection
{
    internal bool CredentialsFromEnvironment { get; set; }
    public DataSourceKind DataSource { get; set; } = DataSourceKind.IB;
    public AlpacaOptions? Alpaca { get; set; }
    public PolygonOptions? Polygon { get; set; }
    public IBOptions? IB { get; set; }
    public IBClientPortalOptions? IBClientPortal { get; set; }
}
