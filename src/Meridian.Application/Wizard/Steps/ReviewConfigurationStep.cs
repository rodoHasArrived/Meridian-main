using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Core.Config;
using Meridian.Application.Services;
using Meridian.Application.ProviderRouting;
using Meridian.Application.Wizard.Core;

namespace Meridian.Application.Wizard.Steps;

/// <summary>
/// Step 9: Assembles the final <see cref="AppConfig"/> from wizard context and
/// shows it to the user for review.
/// Writes <see cref="WizardContext.FinalConfig"/>; sets <see cref="WizardContext.IsCancelled"/>
/// if the user declines.
/// </summary>
public sealed class ReviewConfigurationStep : IWizardStep
{
    private readonly TextWriter _output;
    private readonly TextReader _input;
    private readonly ProviderCredentialOwnershipPolicy _ownershipPolicy;

    public WizardStepId StepId => WizardStepId.ReviewConfiguration;

    public ReviewConfigurationStep(TextWriter output, TextReader input,
        ProviderCredentialOwnershipPolicy? ownershipPolicy = null)
    {
        _output = output;
        _input = input;
        _ownershipPolicy = ownershipPolicy ?? ProviderCredentialOwnershipPolicy.ForCurrentEnvironment();
    }

    public async Task<WizardStepResult> ExecuteAsync(WizardContext context, CancellationToken ct)
    {
        _output.WriteLine();
        _output.WriteLine("Step 9: Review Configuration");
        _output.WriteLine("----------------------------------------");

        var config = ProviderConfigurationCredentialGuard.Prepare(BuildConfiguration(context), _ownershipPolicy);
        if (context.SelectedUseCase != UseCase.BackfillOnly && HasConflictingOverrides(config))
        {
            context.FinalConfig = null;
            _output.WriteLine("  Check the host data source, synthetic mode, symbol list and Alpaca feed overrides.");
            return WizardStepResult.Failed("Startup would change the reviewed market-data subscription.");
        }
        context.FinalConfig = config;

        var preview = JsonSerializer.SerializeToNode(config, AppConfigJsonOptions.Write)!;
        RedactPreview(preview);
        var json = preview.ToJsonString(AppConfigJsonOptions.Write);
        _output.WriteLine("\nGenerated configuration:\n");
        _output.WriteLine("```json");
        _output.WriteLine(json);
        _output.WriteLine("```");

        if (context.DataSource is { DataSource: DataSourceKind.Alpaca or DataSourceKind.Polygon } source)
        {
            if (source.CredentialsFromEnvironment)
                _output.WriteLine("  Keep the selected provider's environment credentials available when starting the collector.");
            else if (!string.IsNullOrWhiteSpace(source.Alpaca?.SecretKey) || !string.IsNullOrWhiteSpace(source.Polygon?.ApiKey))
                _output.WriteLine("  Manually entered keys will be saved in plain text. Protect this file and its backups.");
        }

        var confirmed = await PromptYesNoAsync("\nSave this configuration", defaultValue: true, ct: ct);
        if (!confirmed)
        {
            _output.WriteLine("\nConfiguration cancelled. No changes made.");
            return WizardStepResult.Cancelled("User declined to save configuration.");
        }

        return WizardStepResult.Succeeded();
    }

    // Compare only the subscription. Never publish the temporary copy populated
    // with environment credentials by the startup pipeline.
    private static bool HasConflictingOverrides(AppConfig config)
    {
        if (config.DataSource is not (DataSourceKind.Alpaca or DataSourceKind.Polygon))
            return false;

        try
        {
            var effective = new ConfigEnvironmentOverride().ApplyOverrides(config);
            if (effective.DataSource != config.DataSource ||
                !(effective.Symbols ?? []).SequenceEqual(config.Symbols ?? []))
                return true;

            return config.DataSource == DataSourceKind.Alpaca && config.Alpaca is { } selected &&
                (effective.Alpaca?.Feed != selected.Feed || effective.Alpaca.UseSandbox != selected.UseSandbox ||
                 effective.Alpaca.SubscribeQuotes != selected.SubscribeQuotes);
        }
        catch (Meridian.Core.Exceptions.ConfigurationException)
        {
            return true;
        }
    }

    // Redact the display copy, including nested backfill options. The prepared
    // configuration and the production ownership guard stay unchanged.
    private static void RedactPreview(JsonNode? node)
    {
        if (node is JsonObject fields)
        {
            foreach (var (name, value) in fields.ToArray())
            {
                if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                    !string.IsNullOrEmpty(text) && SensitiveValueMasker.IsSensitiveProperty(name))
                    fields[name] = "[redacted]";
                else
                    RedactPreview(value);
            }
        }
        else if (node is JsonArray items)
        {
            foreach (var item in items)
                RedactPreview(item);
        }
    }

    // ── Assembly ─────────────────────────────────────────────────────────────

    private static AppConfig BuildConfiguration(WizardContext context)
    {
        var dataSource = context.DataSource ?? new DataSourceSelection();
        return new AppConfig(
            DataRoot: "data",
            Compress: true,
            DataSource: dataSource.DataSource,
            Alpaca: dataSource.Alpaca,
            IB: dataSource.IB,
            IBClientPortal: dataSource.IBClientPortal,
            Polygon: dataSource.Polygon,
            Storage: context.Storage,
            Symbols: context.Symbols,
            Backfill: context.Backfill
        );
    }

    private async Task<bool> PromptYesNoAsync(string prompt, bool defaultValue, CancellationToken ct)
    {
        var defaultText = defaultValue ? "Y/n" : "y/N";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            _output.Write($"{prompt} [{defaultText}]: ");
            var input = await Task.Run(() => _input.ReadLine(), ct);
            if (input is null)
                return false;
            if (string.IsNullOrWhiteSpace(input))
                return defaultValue;
            if (input.Equals("y", StringComparison.OrdinalIgnoreCase) || input.Equals("yes", StringComparison.OrdinalIgnoreCase))
                return true;
            if (input.Equals("n", StringComparison.OrdinalIgnoreCase) || input.Equals("no", StringComparison.OrdinalIgnoreCase))
                return false;
            _output.WriteLine("  Please enter 'y' or 'n'");
        }
    }
}
