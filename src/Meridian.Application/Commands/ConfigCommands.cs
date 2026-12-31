using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Core.Config;
using Meridian.Platform.Results;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Storage.Archival;
using Serilog;

namespace Meridian.Application.Commands;

/// <summary>
/// Handles configuration setup CLI commands:
/// --setup, --first-run, --quickstart, --wizard, --auto-config, --detect-providers,
/// --generate-config, --generate-config-schema
/// </summary>
internal sealed class ConfigCommands : ICliCommand
{
    private readonly ConfigurationService _configService;
    private readonly ConfigStore? _setupStore;
    private readonly ILogger _log;
    private readonly CliCommandRouteTable _routes;

    public ConfigCommands(ConfigurationService configService, ILogger log, ConfigStore? setupStore = null)
    {
        _configService = configService;
        _setupStore = setupStore;
        _log = log;
        _routes = new CliCommandRouteTable(
            CliCommandRoute.When(args => CliArguments.HasFlag(args, "--wizard") ||
                CliArguments.HasFlag(args, "--auto-config") || IsQuickstartAlias(args), RunSetupAsync),
            CliCommandRoute.Flag("--detect-providers", _ => RunDetectProviders()),
            CliCommandRoute.Flag("--generate-config", RunGenerateConfig),
            CliCommandRoute.Flag("--generate-config-schema", RunGenerateConfigSchema),
            CliCommandRoute.Flag("--list-presets", _ => RunListPresets()),
            // An explicit output generates a fresh file via ConfigPresetCommand.
            CliCommandRoute.When(args => CliArguments.HasFlag(args, "--preset") &&
                !ConfigPresetCommand.RequestsOutput(args), RunApplyPreset));
    }

    public IReadOnlyList<string> Triggers { get; } =
    [
        "--wizard", "--auto-config", "--quickstart", "--setup", "--first-run", "--detect-providers",
        "--generate-config", "--generate-config-schema", "--list-presets", "--preset"
    ];

    public bool CanHandle(string[] args) => _routes.CanHandle(args);

    public Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
        => _routes.ExecuteAsync(args, ct);

    private ConfigStore ResolveStore(string[] args)
        => _setupStore ?? _configService.CreateConfigStore(CliArguments.GetValue(args, "--config"));

    // Discovery walks up to parent folders for readers. It must not authorize
    // an unattended rewrite of a different application's appsettings.json.
    internal static bool AllowsUnattendedSetup(string path, string workingDirectory, string? requested)
    {
        if (!string.Equals(Path.GetFileName(path), "appsettings.json", StringComparison.OrdinalIgnoreCase))
            return true;
        var relative = Path.GetRelativePath(workingDirectory, path);
        if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return true;
        return !string.IsNullOrWhiteSpace(requested) &&
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(requested, workingDirectory),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string? RequestedPath(string[] args)
        => CliArguments.GetValue(args, "--config") ?? Environment.GetEnvironmentVariable("MDC_CONFIG_PATH");

    // The host's read fallback on a clean machine is ./appsettings.json. A
    // first-run generator has always used ./config/appsettings.json instead.
    internal static string? GeneratedTarget(string resolved, string workingDirectory, string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested) ||
            !string.Equals(Path.GetRelativePath(workingDirectory, resolved), "appsettings.json", StringComparison.OrdinalIgnoreCase))
            return resolved;
        // Do not overwrite or shadow a different application in the working directory.
        return File.Exists(resolved) ? null : Path.Combine(workingDirectory, "config", "appsettings.json");
    }

    private static bool CanReplace(ConfigStore store, string[] args)
    {
        if (AllowsUnattendedSetup(store.ConfigPath, Environment.CurrentDirectory, RequestedPath(args)))
            return true;
        Console.Error.WriteLine("Setup found a configuration outside the working directory. Select the intended file with --config.");
        return false;
    }

    private async Task<CliResult> RunSetupAsync(string[] args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ConfigPresetCommand.ValidatePaths(args))
            return CliResult.Fail(ErrorCode.RequiredFieldMissing);
        if (ConfigPresetCommand.RequestsOutput(args))
        {
            Console.Error.WriteLine("Use --config to select the setup file. --output is available with --preset.");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        var store = ResolveStore(args);
        if (!CliArguments.HasFlag(args, "--wizard"))
        {
            if (!CanReplace(store, args))
                return CliResult.Fail(ErrorCode.ValidationFailed);
            var target = GeneratedTarget(store.ConfigPath, Environment.CurrentDirectory, RequestedPath(args));
            if (target == null)
            {
                Console.Error.WriteLine("Found appsettings.json in the working directory. Use --config to select the intended setup file.");
                return CliResult.Fail(ErrorCode.ValidationFailed);
            }
            if (target != store.ConfigPath)
                store = new ConfigStore(target, store.OwnershipPolicy);
        }
        var wizard = _configService.WizardFor(store);
        WizardResult result;
        if (CliArguments.HasFlag(args, "--wizard"))
        {
            _log.Information("Starting configuration wizard...");
            result = await wizard.RunAsync(ct);
        }
        else if (CliArguments.HasFlag(args, "--auto-config"))
        {
            _log.Information("Running auto-configuration...");
            result = await wizard.RunQuickSetupAsync(ct);
        }
        else
        {
            _log.Information("Running quickstart setup...");
            result = await wizard.RunQuickstartAsync(ct);
        }

        return CliResult.FromBool(result.Success, ErrorCode.ConfigurationInvalid);
    }

    private CliResult RunDetectProviders()
    {
        Console.Write(_configService.FormatProviderDetection());
        return CliResult.Ok();
    }

    private static CliResult RunListPresets()
    {
        Console.WriteLine();
        Console.WriteLine("  Available Configuration Presets");
        Console.WriteLine("  " + new string('=', 55));
        Console.WriteLine();

        foreach (var (name, description) in ConfigurationPresets.PresetDescriptions)
        {
            Console.WriteLine($"  {name,-14} {description}");
        }

        Console.WriteLine();
        Console.WriteLine("  Usage: Meridian --preset <name>");
        Console.WriteLine("  Example: Meridian --preset daytrader");
        Console.WriteLine();

        return CliResult.Ok();
    }

    private static bool IsQuickstartAlias(string[] args)
        => CliArguments.HasFlag(args, "--quickstart") ||
            CliArguments.HasFlag(args, "--setup") ||
            CliArguments.HasFlag(args, "--first-run");

    private async Task<CliResult> RunApplyPreset(string[] args, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!ConfigPresetCommand.ValidatePaths(args))
            return CliResult.Fail(ErrorCode.RequiredFieldMissing);

        var presetName = CliArguments.GetValue(args, "--preset");
        if (string.IsNullOrWhiteSpace(presetName))
        {
            Console.Error.WriteLine("Error: --preset requires a preset name");
            Console.Error.WriteLine($"Available: {string.Join(", ", ConfigurationPresets.AvailablePresets)}");
            return CliResult.Fail(ErrorCode.RequiredFieldMissing);
        }

        if (!ConfigurationPresets.PresetDescriptions.ContainsKey(presetName))
        {
            Console.Error.WriteLine($"Error: Unknown preset '{presetName}'");
            Console.Error.WriteLine($"Available: {string.Join(", ", ConfigurationPresets.AvailablePresets)}");
            return CliResult.Fail(ErrorCode.NotFound);
        }

        try
        {
            var store = ResolveStore(args);
            if (!CanReplace(store, args))
                return CliResult.Fail(ErrorCode.ValidationFailed);
            var (newConfig, backup) = await store.ApplyPresetAsync(
                current => ConfigurationPresets.ApplyPreset(presetName, current), ct).ConfigureAwait(false);

            Console.WriteLine();
            Console.WriteLine($"  Applied preset: {presetName}");
            if (backup != null)
                Console.WriteLine($"  Backed up existing config to: {backup}");
            Console.WriteLine($"  Description: {ConfigurationPresets.PresetDescriptions[presetName]}");
            Console.WriteLine();
            Console.WriteLine($"  Data Source: {newConfig.DataSource}");
            Console.WriteLine($"  Symbols: {string.Join(", ", (newConfig.Symbols ?? []).Select(s => s.Symbol))}");
            Console.WriteLine($"  Storage Profile: {newConfig.Storage?.Profile ?? "default"}");
            Console.WriteLine($"  Compression: {(newConfig.Compress == true ? "Enabled" : "Disabled")}");
            Console.WriteLine();
            Console.WriteLine("  Configuration saved. Run without --preset to start collection.");
            Console.WriteLine();

            return CliResult.Ok();
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }
    }

    private CliResult RunGenerateConfig(string[] args)
    {
        var templateName = CliArguments.GetValue(args, "--template") ?? "minimal";
        var outputPath = CliArguments.GetValue(args, "--output") ?? "config/appsettings.generated.json";

        var generator = new ConfigTemplateGenerator();
        var template = generator.GetTemplate(templateName);

        if (template == null)
        {
            Console.Error.WriteLine($"Unknown template: {templateName}");
            Console.Error.WriteLine("Available templates: minimal, full, alpaca, backfill, production, docker");
            return CliResult.Fail(ErrorCode.NotFound);
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        // A template must not change whether a configuration already there accepts orders.
        var document = JsonNode.Parse(template.Json)!.AsObject();
        NewInstallationDefaults.PrepareTemplate(document, outputPath);
        // Atomic replace: an interrupted write must not leave a truncated config behind.
        AtomicFileWriter.Write(outputPath, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Generated {template.Name} configuration template: {outputPath}");

        if (template.EnvironmentVariables?.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Required environment variables:");
            foreach (var (key, desc) in template.EnvironmentVariables)
                Console.WriteLine($"  {key}: {desc}");
        }

        return CliResult.Ok();
    }

    private static CliResult RunGenerateConfigSchema(string[] args)
    {
        var outputPath = CliArguments.GetValue(args, "--output") ?? "config/appsettings.schema.json";

        var generator = new ConfigJsonSchemaGenerator();
        generator.WriteSchema(outputPath);

        Console.WriteLine($"Generated configuration schema: {outputPath}");
        Console.WriteLine("Use \"$schema\": \"./appsettings.schema.json\" in your config file for IDE validation.");

        return CliResult.Ok();
    }

}
