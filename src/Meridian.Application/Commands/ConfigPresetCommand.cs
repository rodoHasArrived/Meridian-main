using Meridian.Platform.Results;
using Meridian.Application.Services;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Serilog;

namespace Meridian.Application.Commands;

/// <summary>
/// Handles --preset CLI command for applying role-based configuration presets.
/// Presets: researcher, daytrader, optionstrader, crypto.
/// </summary>
internal sealed class ConfigPresetCommand : ICliCommand
{
    private readonly AutoConfigurationService _autoConfig;
    private readonly ILogger _log;
    private readonly ProviderCredentialOwnershipPolicy _ownershipPolicy;
    private readonly ConfigStore? _active;

    public ConfigPresetCommand(AutoConfigurationService autoConfig, ILogger log,
        ProviderCredentialOwnershipPolicy? ownershipPolicy = null, ConfigStore? active = null)
    {
        _autoConfig = autoConfig;
        _log = log;
        _ownershipPolicy = ownershipPolicy ?? ProviderCredentialOwnershipPolicy.ForCurrentEnvironment();
        _active = active;
        if (active?.OwnershipPolicy.RequireExplicitOwnership == true)
            _ownershipPolicy = active.OwnershipPolicy;
    }

    public IReadOnlyList<string> Triggers { get; } = ["--preset", "--list-presets"];

    public bool CanHandle(string[] args) => CliArguments.MatchesAnyFlag(args, Triggers);

    internal static bool RequestsOutput(string[] args) => args.Any(arg => NamesPath(arg, "--output"));

    private static bool NamesPath(string arg, string option) => arg.Equals(option, StringComparison.OrdinalIgnoreCase) ||
        arg.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase);

    // An incomplete switch must never fall through to the active configuration.
    internal static bool ValidatePaths(string[] args)
    {
        foreach (var option in new[] { "--config", "--output" })
        {
            var count = args.Count(arg => NamesPath(arg, option));
            if (count == 0)
                continue;
            var value = CliArguments.GetValue(args, option);
            if (count != 1 || string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"Supply {option} once followed by a file path.");
                return false;
            }
        }
        return true;
    }

    public async Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
    {
        if (CliArguments.HasFlag(args, "--list-presets"))
        {
            ListPresets();
            return CliResult.Ok();
        }

        var presetName = CliArguments.RequireValue(args, "--preset", "--preset researcher");
        if (presetName is null)
            return CliResult.Fail(ErrorCode.RequiredFieldMissing);

        if (!TryParsePreset(presetName, out var preset))
        {
            Console.Error.WriteLine($"  Unknown preset: '{presetName}'");
            Console.Error.WriteLine("  Available presets: researcher, daytrader, optionstrader, crypto");
            Console.Error.WriteLine("  Run --list-presets for details.");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        return await ApplyPresetAsync(preset, args, ct);
    }

    private void ListPresets()
    {
        var presets = AutoConfigurationService.GetPresetDescriptions();

        Console.WriteLine();
        Console.WriteLine("  Available Configuration Presets");
        Console.WriteLine("  " + new string('=', 60));

        foreach (var info in presets)
        {
            Console.WriteLine();
            Console.WriteLine($"  {info.Name}  (--preset {info.Preset.ToString().ToLowerInvariant()})");
            Console.WriteLine($"  {info.Description}");
            Console.WriteLine();
            Console.WriteLine("  Key settings:");
            foreach (var setting in info.KeySettings)
            {
                Console.WriteLine($"    - {setting}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("  Usage: dotnet run -- --preset researcher");
        Console.WriteLine("  Presets can be customized after applying by editing config/appsettings.json");
        Console.WriteLine();
    }

    private async Task<CliResult> ApplyPresetAsync(ConfigPreset preset, string[] args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidatePaths(args))
            return CliResult.Fail(ErrorCode.RequiredFieldMissing);

        Console.WriteLine();
        Console.WriteLine($"  Applying '{preset}' preset...");

        var configPath = CliArguments.GetValue(args, "--output") ?? "config/appsettings.json";
        var selected = _active?.ConfigPath ?? CliArguments.GetValue(args, "--config");
        var alternate = !string.IsNullOrWhiteSpace(selected) && !NewInstallationDefaults.IsNewInstallation(selected);
        var backupPath = await ConfigurationWizard.SaveGeneratedAsync(
            _autoConfig.ApplyPreset(preset), configPath, _ownershipPolicy, ct, alternate).ConfigureAwait(false);
        if (backupPath != null)
            Console.WriteLine($"  Backed up existing config to: {backupPath}");

        Console.WriteLine($"  Configuration saved to: {configPath}");
        Console.WriteLine();
        Console.WriteLine("  Applied settings:");

        var presetInfo = AutoConfigurationService.GetPresetDescriptions()
            .FirstOrDefault(p => p.Preset == preset);
        if (presetInfo != null)
        {
            foreach (var setting in presetInfo.KeySettings)
            {
                Console.WriteLine($"    - {setting}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("  Next steps:");
        Console.WriteLine($"    1. Review {configPath} and customize if needed");
        Console.WriteLine("    2. Set required environment variables for your providers");
        Console.WriteLine("    3. Validate offline with --check-config and --config followed by the saved path");
        Console.WriteLine();

        _log.Information("Applied configuration preset {Preset} to {Path}", preset, configPath);

        return CliResult.Ok();
    }

    private static bool TryParsePreset(string name, out ConfigPreset preset)
    {
        preset = default;
        var normalized = name.Trim().ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");

        return normalized switch
        {
            "researcher" or "research" => SetAndReturn(ConfigPreset.Researcher, out preset),
            "daytrader" or "trader" or "realtime" => SetAndReturn(ConfigPreset.DayTrader, out preset),
            "optionstrader" or "options" => SetAndReturn(ConfigPreset.OptionsTrader, out preset),
            "crypto" or "cryptocurrency" => SetAndReturn(ConfigPreset.Crypto, out preset),
            _ => false
        };
    }

    private static bool SetAndReturn(ConfigPreset value, out ConfigPreset result)
    {
        result = value;
        return true;
    }
}
