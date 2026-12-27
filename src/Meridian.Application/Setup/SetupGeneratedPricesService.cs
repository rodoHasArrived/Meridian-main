using System.Text.Json;
using Meridian.Application.UI;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Application.Setup;

/// <summary>
/// Turns the built-in Synthetic historical source on or off for the Setup Assistant, so working
/// offline does not need a configuration file edit.
/// </summary>
/// <remarks>
/// It changes one switch in the authoritative configuration document. The backfill routing runtime
/// attached to that document applies it to the next load, and the outcome reported here is read
/// back from that runtime, never assumed from the save. It loads no prices and deletes none.
/// </remarks>
public sealed class SetupGeneratedPricesService
{
    internal const string ConfigurationKey = "Backfill:Providers:Synthetic:Enabled";

    private readonly ConfigStore _configStore;
    private readonly Func<BackfillRoutingSnapshot?> _routing;
    private readonly Func<bool> _setOutsideFile;

    /// <param name="configStore">The host configuration store.</param>
    /// <param name="routing">The routing the running host uses for its next load, or <see langword="null"/> when it has none.</param>
    /// <param name="setOutsideFile">Whether an environment variable or overlay file turns generated prices on for this host.</param>
    public SetupGeneratedPricesService(ConfigStore configStore, Func<BackfillRoutingSnapshot?> routing, Func<bool>? setOutsideFile = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _routing = routing ?? throw new ArgumentNullException(nameof(routing));
        _setOutsideFile = setOutsideFile ?? (static () => false);
    }

    /// <summary>Reads the saved switch and what the running host uses. Changes nothing.</summary>
    public SetupGeneratedPricesDto Get()
    {
        bool? saved;
        try
        {
            saved = IsEnabled(_configStore.Load());
        }
        catch (Exception ex) when (IsConfigurationFailure(ex))
        {
            saved = null;
        }

        var routing = _routing();
        bool? running = routing?.Providers.Any(IsGenerated);
        var real = routing?.Providers.Where(entry => !entry.Provider.IsSimulated)
            .Select(entry => entry.Provider.DisplayName).ToArray() ?? [];

        var setOutsideFile = _setOutsideFile();
        var summary = (saved, running) switch
        {
            _ when setOutsideFile => "Generated prices are on because this host's environment or an overlay configuration file turns them on. Change them there and restart.",
            (null, _) => "The host configuration could not be read, so generated prices cannot be changed here.",
            (true, true) => "Generated prices are on. Load them from Backfills with the Synthetic source.",
            (false, false) => "Generated prices are off.",
            (true, _) => "Generated prices are saved as on, but the running host has not confirmed them. Restart the host.",
            (false, true) => "Generated prices are saved as off, but the running host still offers them. Restart the host.",
            (false, null) => "Generated prices are saved as off. This host does not report its historical sources."
        };

        return new SetupGeneratedPricesDto(saved, running, setOutsideFile, summary, real, Consequences(routing, real));
    }

    /// <summary>
    /// Saves the switch. Nothing is written when the saved value changed since the operator saw
    /// it, or when turning it on was not acknowledged.
    /// </summary>
    public async Task<SetupGeneratedPricesResultDto> UpdateAsync(UpdateSetupGeneratedPricesRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Enabled && !request.AcknowledgeConsequences)
            return new(false, "Acknowledge what generated prices do before turning them on.", Get());

        if (_setOutsideFile())
        {
            var fixedState = Get();
            return new(false, fixedState.Summary, fixedState);
        }

        try
        {
            var refusal = await _configStore.UpdateAsync(current =>
            {
                if (IsEnabled(current) != request.ExpectedCurrent)
                    return (current, "The saved setting changed since you opened this page. Nothing was changed.");
                return (request.Enabled == request.ExpectedCurrent ? current : WithSwitch(current, request.Enabled), (string?)null);
            }, ct).ConfigureAwait(false);

            var state = Get();
            return refusal is null ? new(true, state.Summary, state) : new(false, refusal, state);
        }
        catch (Exception ex) when (IsConfigurationFailure(ex))
        {
            return new(false, $"The configuration could not be updated ({ex.GetType().Name}). Check the saved setting before trying again.", Get());
        }
    }

    private static AppConfig WithSwitch(AppConfig config, bool enabled)
    {
        var backfill = config.Backfill ?? new BackfillConfig();
        var providers = backfill.Providers ?? new BackfillProvidersConfig();
        // An existing section keeps its seed, priority and scenario.
        var synthetic = providers.Synthetic ?? new SyntheticMarketDataConfig(Priority: SyntheticMarketDataConfig.LastResortPriority);
        return config with { Backfill = backfill with { Providers = providers with { Synthetic = synthetic with { Enabled = enabled } } } };
    }

    private static IReadOnlyList<string> Consequences(BackfillRoutingSnapshot? routing, string[] real)
    {
        var items = new List<string>
        {
            "Generated prices are made up for demonstration. Meridian labels them synthetic; they are never real prices.",
            "Turning them on loads nothing. Turning them off later keeps any generated bars already stored."
        };
        if (real.Length > 0 && routing!.FallbackEnabled)
        {
            items.Add($"Real sources are also active ({string.Join(", ", real)}). They are tried first, but a scheduled or multi-source load can store generated bars "
                + "when they return none. Choose a single source in Backfills to prevent that.");
        }

        return items;
    }

    private static bool IsEnabled(AppConfig config) => config.Backfill?.Providers?.Synthetic?.Enabled == true;

    private static bool IsGenerated(BackfillRoutingProvider entry) =>
        entry.ProviderId == ProviderIdentity.NormalizeId(SyntheticMarketDataConfig.ProviderId);

    private static bool IsConfigurationFailure(Exception ex) => ex
        is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
        or InvalidOperationException or NotSupportedException or TimeoutException;
}
