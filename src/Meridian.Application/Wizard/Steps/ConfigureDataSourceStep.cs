using System.Text;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.Application.Services;
using Meridian.Application.Wizard.Core;
using Meridian.Application.Wizard.Metadata;

namespace Meridian.Application.Wizard.Steps;

/// <summary>
/// Step 4: Selects the primary real-time data source and configures provider options.
/// Writes <see cref="WizardContext.DataSource"/>.
/// </summary>
public sealed class ConfigureDataSourceStep : IWizardStep
{
    private readonly TextWriter _output;
    private readonly TextReader _input;

    public WizardStepId StepId => WizardStepId.ConfigureDataSource;

    public ConfigureDataSourceStep(TextWriter output, TextReader input)
    {
        _output = output;
        _input = input;
    }

    public async Task<WizardStepResult> ExecuteAsync(WizardContext context, CancellationToken ct)
    {
        _output.WriteLine();
        _output.WriteLine("Step 4: Configure Data Source");
        _output.WriteLine("----------------------------------------");

        var useCase = context.SelectedUseCase ?? UseCase.Development;
        var selection = new DataSourceSelection();

        // For backfill-only, skip real-time provider selection
        if (useCase == UseCase.BackfillOnly)
        {
            _output.WriteLine("\nBackfill mode selected - skipping real-time data source configuration.");
            selection.DataSource = DataSourceKind.IB; // Default; won't be used
            context.DataSource = selection;
            return WizardStepResult.Succeeded();
        }

        var realTimeProviders = context.DetectedProviders
            .Where(p => p.Capabilities.Contains("RealTime"))
            .ToList();

        var configuredRealTime = realTimeProviders.Where(p => p.HasCredentials).ToList();

        _output.WriteLine("\nSelect your primary real-time data source:\n");

        var options = new List<(DataSourceKind Kind, string Name, bool Available)>();
        foreach (var provider in realTimeProviders)
        {
            if (Enum.TryParse<DataSourceKind>(provider.Name, out var kind))
                options.Add((kind, provider.DisplayName, provider.HasCredentials));
        }

        if (options.Count == 0)
            return WizardStepResult.Failed("No supported streaming provider is available for setup.");

        for (var i = 0; i < options.Count; i++)
        {
            var (_, name, available) = options[i];
            var status = available ? "[configured]" : "[setup required]";
            _output.WriteLine($"  {i + 1}. {status} {name}");
        }

        _output.WriteLine("Configuration alone does not confirm access to a feed.");
        var defaultChoice = configuredRealTime.Any()
            ? options.FindIndex(o => o.Name == configuredRealTime.First().DisplayName) + 1
            : 1;
        if (defaultChoice < 1)
            defaultChoice = 1;

        try
        {
            var choice = await PromptChoiceAsync("Select data source", 1, options.Count, defaultChoice, ct);
            selection.DataSource = options[choice - 1].Kind;

            switch (selection.DataSource)
            {
                case DataSourceKind.Alpaca:
                    selection.Alpaca = await ConfigureAlpacaAsync(selection, ct);
                    break;
                case DataSourceKind.Polygon:
                    selection.Polygon = await ConfigurePolygonAsync(selection, ct);
                    break;
                case DataSourceKind.IB:
                    var ibSelection = await ConfigureIBAsync(ct);
                    selection.IB = ibSelection.IB;
                    selection.IBClientPortal = ibSelection.ClientPortal;
                    break;
                case DataSourceKind.Synthetic:
                    _output.WriteLine("\n  Synthetic offline dataset selected. No credentials are required.");
                    break;
            }
        }
        catch (EndOfStreamException)
        {
            return WizardStepResult.Failed("Input ended before provider setup was complete.");
        }
        catch (Meridian.Core.Exceptions.ConfigurationException)
        {
            return WizardStepResult.Failed("Check the configured market-data feed and channel settings.");
        }

        context.DataSource = selection;
        return WizardStepResult.Succeeded();
    }

    // ── Provider-specific sub-configuration ─────────────────────────────────

    private async Task<AlpacaOptions?> ConfigureAlpacaAsync(DataSourceSelection selection, CancellationToken ct)
    {
        _output.WriteLine("\n  Alpaca Configuration:");

        var keyId = AutoConfigurationService.GetEnvVar(ProviderRegistry.AlpacaKeyNames);
        var secretKey = AutoConfigurationService.GetEnvVar(ProviderRegistry.AlpacaSecretNames);

        // Either environment value can replace its counterpart in the saved file at
        // startup. A partial pair could silently change the manual credentials.
        if ((keyId is null) != (secretKey is null))
        {
            _output.WriteLine("  Complete or clear the Alpaca environment key pair before running setup.");
            throw new Meridian.Core.Exceptions.ConfigurationException("Incomplete Alpaca environment credentials.");
        }

        var defaults = AutoConfigurationService.ApplyAlpacaSettings(new AlpacaOptions());
        if (keyId is null)
        {
            _output.WriteLine("\n  No complete Alpaca key pair found in the environment.");
            _output.WriteLine("  Enter both credentials together or configure them later.\n");

            keyId = await PromptStringAsync("  Alpaca Key ID (or press Enter to skip)", credential: true, ct: ct);
            if (string.IsNullOrEmpty(keyId))
            {
                _output.WriteLine("  Skipping Alpaca configuration. Set ALPACA_KEY_ID and ALPACA_SECRET_KEY later.");
                return null;
            }
            secretKey = await PromptStringAsync("  Alpaca Secret Key", required: true, credential: true, ct: ct);
        }
        else
        {
            selection.CredentialsFromEnvironment = true;
            _output.WriteLine("  Using Alpaca settings from the environment.");
        }

        _output.WriteLine("\n  Select data feed:");
        _output.WriteLine("    1. IEX (single venue)");
        _output.WriteLine("    2. SIP (consolidated, requires real-time access)");
        _output.WriteLine("    3. Delayed SIP (15-minute delay)");
        _output.WriteLine("    4. BOATS (overnight ATS)");
        _output.WriteLine("    5. Overnight");
        _output.WriteLine("  Confirm access to the selected stock feed with a subscription acknowledgment.");
        _output.WriteLine("  Choices must agree with any MDC_ALPACA_FEED and MDC_ALPACA_SANDBOX overrides.");

        string[] feeds = ["iex", "sip", "delayed_sip", "boats", "overnight"];
        var index = Array.IndexOf(feeds, defaults.Feed);
        if (index < 0)
            throw new Meridian.Core.Exceptions.ConfigurationException("Unsupported Alpaca stock feed.");
        var feedChoice = await PromptChoiceAsync("  Feed", 1, feeds.Length, index + 1, ct);
        var useSandbox = await PromptYesNoAsync("  Use sandbox for Alpaca market data", defaults.UseSandbox, ct);
        var feed = feeds[feedChoice - 1];
        if ((feed != defaults.Feed && AutoConfigurationService.GetEnvVar("MDC_ALPACA_FEED") is not null) ||
            (useSandbox != defaults.UseSandbox && AutoConfigurationService.GetFlag("MDC_ALPACA_SANDBOX").HasValue))
        {
            _output.WriteLine("  Change or clear the conflicting feed or sandbox override and restart setup.");
            throw new Meridian.Core.Exceptions.ConfigurationException("Alpaca endpoint override conflicts with selection.");
        }
        return defaults with { KeyId = keyId, SecretKey = secretKey!, Feed = feed, UseSandbox = useSandbox };
    }

    private async Task<PolygonOptions?> ConfigurePolygonAsync(DataSourceSelection selection, CancellationToken ct)
    {
        _output.WriteLine("\n  Polygon Configuration:");

        var apiKey = AutoConfigurationService.GetEnvVar(ProviderRegistry.PolygonKeyNames);

        if (string.IsNullOrEmpty(apiKey))
            apiKey = await PromptStringAsync("  Polygon API Key", required: true, credential: true, ct: ct);
        else
        {
            selection.CredentialsFromEnvironment = true;
            _output.WriteLine("  Using Polygon settings from the environment.");
        }

        var subscribeTrades = await PromptYesNoAsync("  Subscribe to trades", defaultValue: true, ct: ct);
        var subscribeQuotes = await PromptYesNoAsync("  Subscribe to quotes", defaultValue: false, ct: ct);

        return new PolygonOptions(ApiKey: apiKey!, SubscribeTrades: subscribeTrades, SubscribeQuotes: subscribeQuotes);
    }

    private async Task<(IBOptions? IB, IBClientPortalOptions? ClientPortal)> ConfigureIBAsync(CancellationToken ct)
    {
        _output.WriteLine("\n  Interactive Brokers Configuration:");
        _output.WriteLine("  Note: IB requires TWS or IB Gateway to be running.\n");

        var host = await PromptStringAsync("  TWS/Gateway Host", defaultValue: "127.0.0.1", ct: ct);
        var portStr = await PromptStringAsync("  Port (7497=paper, 7496=live)", defaultValue: "7497", ct: ct);
        var port = int.TryParse(portStr, out var p) ? p : 7497;
        var clientIdStr = await PromptStringAsync("  Client ID", defaultValue: "1", ct: ct);
        var clientId = int.TryParse(clientIdStr, out var c) ? c : 1;
        var subscribeDepth = await PromptYesNoAsync("  Subscribe to market depth (Level 2)", defaultValue: true, ct: ct);
        var tickByTick = await PromptYesNoAsync("  Prefer tick-by-tick trade data", defaultValue: true, ct: ct);
        var enableClientPortal = await PromptYesNoAsync("  Configure Client Portal for portfolio import", defaultValue: false, ct: ct);

        IBClientPortalOptions? clientPortal = null;
        if (enableClientPortal)
        {
            var baseUrl = await PromptStringAsync("  Client Portal Base URL", defaultValue: ApiEndpointDefaults.IbClientPortalBaseUrl, ct: ct);
            var allowSelfSigned = await PromptYesNoAsync("  Allow self-signed Client Portal certificate", defaultValue: true, ct: ct);
            clientPortal = new IBClientPortalOptions(
                Enabled: true,
                BaseUrl: baseUrl ?? ApiEndpointDefaults.IbClientPortalBaseUrl,
                AllowSelfSignedCertificates: allowSelfSigned);
        }

        return (
            new IBOptions(
                Host: host ?? "127.0.0.1",
                Port: port,
                ClientId: clientId,
                UsePaperTrading: port == 7497,
                SubscribeDepth: subscribeDepth,
                TickByTick: tickByTick),
            clientPortal);
    }

    // ── Shared prompt helpers ────────────────────────────────────────────────

    private async Task<int> PromptChoiceAsync(string prompt, int min, int max, int defaultValue, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            _output.Write($"\n{prompt} [{min}-{max}] (default: {defaultValue}): ");
            var input = await Task.Run(() => _input.ReadLine(), ct) ?? throw new EndOfStreamException();
            if (string.IsNullOrWhiteSpace(input))
                return defaultValue;
            if (int.TryParse(input, out var value) && value >= min && value <= max)
                return value;
            _output.WriteLine($"  Please enter a number between {min} and {max}");
        }
    }

    private async Task<bool> PromptYesNoAsync(string prompt, bool defaultValue, CancellationToken ct)
    {
        var defaultText = defaultValue ? "Y/n" : "y/N";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            _output.Write($"{prompt} [{defaultText}]: ");
            var input = await Task.Run(() => _input.ReadLine(), ct) ?? throw new EndOfStreamException();
            if (string.IsNullOrWhiteSpace(input))
                return defaultValue;
            if (input.Equals("y", StringComparison.OrdinalIgnoreCase) || input.Equals("yes", StringComparison.OrdinalIgnoreCase))
                return true;
            if (input.Equals("n", StringComparison.OrdinalIgnoreCase) || input.Equals("no", StringComparison.OrdinalIgnoreCase))
                return false;
            _output.WriteLine("  Please enter 'y' or 'n'");
        }
    }

    private async Task<string?> PromptStringAsync(string prompt, bool required = false, string? defaultValue = null,
        bool credential = false, CancellationToken ct = default)
    {
        var defaultText = defaultValue != null ? $" (default: {defaultValue})" : "";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            _output.Write($"{prompt}{defaultText}: ");
            var input = credential && ReferenceEquals(_input, Console.In) && !Console.IsInputRedirected
                ? await Task.Run(() => ReadCredential(ct), ct)
                : await Task.Run(() => _input.ReadLine(), ct);
            if (input is null)
                throw new EndOfStreamException();
            if (string.IsNullOrWhiteSpace(input))
            {
                if (defaultValue != null)
                    return defaultValue;
                if (!required)
                    return null;
                _output.WriteLine("  This field is required");
                continue;
            }
            return input;
        }
    }

    // ReadLine echoes a key on a terminal. Keep redirected and injected readers
    // on the normal line-oriented path for non-interactive setup.
    private string? ReadCredential(CancellationToken ct)
    {
        var value = new StringBuilder();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                _output.WriteLine();
                return value.ToString();
            }
            if (key.Key == ConsoleKey.Escape || key.KeyChar is '\u0004' or '\u001a')
            {
                _output.WriteLine();
                return null;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0)
                    value.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
                value.Append(key.KeyChar);
        }
    }
}
