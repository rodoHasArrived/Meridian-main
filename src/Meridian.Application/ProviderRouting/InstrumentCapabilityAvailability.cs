using Meridian.Contracts.Api;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Infrastructure.Resilience;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Joins the provider capability matrix (what this build implements per instrument type) with
/// provider readiness (what this installation has enabled, credentialed and connected) into one
/// answer per instrument type and data workflow. The workstation supplies the same configuration
/// snapshot it used to read readiness so provider-specific workflow settings also apply.
/// </summary>
public static class InstrumentCapabilityAvailability
{
    private const string SyntheticProviderId = "synthetic";
    private const string ProvidersHref = "/settings#providers";

    internal static readonly IReadOnlyList<string> Limitations =
    [
        "Availability comes from provider readiness: enablement, credentials and the latest connection evidence. It does not prove a symbol is entitled or that a request will return data.",
        "Streaming and Interactive Brokers backfill require reported connection evidence. The report does not probe individual adapters or verify anonymous vendor access.",
        "Alpaca and Polygon streams require acknowledged subscriptions on the configured asset feed. An acknowledgment covers only the channels and symbols requested.",
        "A workflow served only by simulation is flagged syntheticOnly. Simulated data is never market evidence.",
        "Backtesting support is by instrument type: it says which backtests can price the type, not that history is stored or that a particular security's terms are accepted.",
        "Order routing is not covered here: read the execution order terms and gateway health. Accounting, pricing and valuation support per asset class is reported by multi-asset coverage."
    ];

    /// <summary>Combines capabilities, readiness and workflow configuration; null for an unknown instrument type.</summary>
    public static InstrumentCapabilityAvailabilityReportDto? Compose(
        ProviderInstrumentCapabilityMatrixDto matrix,
        ProviderReadinessSummaryDto? readiness,
        string? instrumentType,
        DateTimeOffset asOf,
        AppConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(matrix);

        IReadOnlyList<string> selected = matrix.InstrumentTypes;
        if (!string.IsNullOrWhiteSpace(instrumentType))
        {
            var match = matrix.InstrumentTypes.FirstOrDefault(type =>
                string.Equals(type, instrumentType.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
                return null;
            selected = [match];
        }

        var readinessById = (readiness?.Providers ?? [])
            .GroupBy(row => ProviderCredentialCatalog.NormalizeProviderId(row.ProviderId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var instruments = selected
            .Select(type => BuildInstrument(type, matrix, readinessById, config))
            .ToArray();

        return new InstrumentCapabilityAvailabilityReportDto(
            AsOf: asOf,
            ReadinessAsOf: readiness?.AsOf,
            InstrumentTypes: instruments,
            KnownInstrumentTypes: matrix.InstrumentTypes,
            Limitations: Limitations);
    }

    private static InstrumentCapabilityAvailabilityDto BuildInstrument(
        string instrumentType,
        ProviderInstrumentCapabilityMatrixDto matrix,
        IReadOnlyDictionary<string, ProviderReadinessRowDto> readinessById,
        AppConfig? config)
    {
        var workflows = InstrumentWorkflowNames.All
            .Select(workflow => BuildWorkflow(instrumentType, workflow, matrix, readinessById, config))
            .ToArray();
        return new InstrumentCapabilityAvailabilityDto(instrumentType, Summarize(instrumentType, workflows), workflows, DescribeBacktesting(instrumentType));
    }

    private static IReadOnlyList<BacktestPathSupportDto>? DescribeBacktesting(string instrumentType)
    {
        if (!Enum.TryParse<InstrumentType>(instrumentType, ignoreCase: true, out var type)
            || InstrumentTypeDescriptorCatalog.Find(type) is not { } descriptor)
            return null;
        return descriptor.IsReferenceOnly
            ? BacktestPaths.All
                .Select(path => new BacktestPathSupportDto(path, BacktestSupportState.Unsupported,
                    $"{descriptor.DisplayName} is reference data; it cannot be bought or sold."))
                .ToArray()
            : BacktestInstrumentSupport.ForAssetClass(descriptor.SecurityMasterAssetClass);
    }

    private static InstrumentWorkflowAvailabilityDto BuildWorkflow(
        string instrumentType,
        string workflow,
        ProviderInstrumentCapabilityMatrixDto matrix,
        IReadOnlyDictionary<string, ProviderReadinessRowDto> readinessById,
        AppConfig? config)
    {
        var providers = matrix.Providers
            .Where(row => row.Cells.Any(cell =>
                string.Equals(cell.InstrumentType, instrumentType, StringComparison.OrdinalIgnoreCase) && Implements(cell, workflow)))
            .Select(row =>
            {
                readinessById.TryGetValue(ProviderCredentialCatalog.NormalizeProviderId(row.ProviderId), out var readinessRow);
                return DescribeProvider(row.ProviderId, workflow, readinessRow, config, instrumentType);
            })
            .OrderBy(provider => ProviderStatePriority(provider.State))
            .ThenBy(provider => provider.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var label = Label(workflow);
        if (providers.Length == 0)
        {
            return new InstrumentWorkflowAvailabilityDto(
                workflow, InstrumentWorkflowAvailabilityStates.Unsupported, SyntheticOnly: false,
                $"No provider in this build implements {label} for {instrumentType}.",
                RecommendedAction: null, ActionHref: null, providers);
        }

        var ready = providers.Where(static p => p.State == InstrumentWorkflowProviderStates.Ready).ToArray();
        if (ready.Length > 0)
        {
            var syntheticOnly = ready.All(p => IsSynthetic(p.ProviderId, workflow));
            var names = string.Join(", ", ready.Select(static p => p.DisplayName));
            if (!syntheticOnly)
            {
                return new InstrumentWorkflowAvailabilityDto(
                    workflow, InstrumentWorkflowAvailabilityStates.Available, SyntheticOnly: false,
                    $"{label} for {instrumentType} is available through {names}.",
                    RecommendedAction: null, ActionHref: null, providers);
            }

            var market = providers.FirstOrDefault(p => !IsSynthetic(p.ProviderId, workflow));
            return new InstrumentWorkflowAvailabilityDto(
                workflow, InstrumentWorkflowAvailabilityStates.Available, SyntheticOnly: true,
                $"{label} for {instrumentType} is available only through simulation ({names}). The generated observations are not market evidence.",
                market is null
                    ? null
                    : market.RecommendedAction ?? $"Configure {market.DisplayName} to get market data for {label}.",
                market is null ? null : market.ActionHref ?? ProvidersHref,
                providers);
        }

        var best = providers[0];
        var impaired = providers.Any(static p =>
            p.State is InstrumentWorkflowProviderStates.Degraded or InstrumentWorkflowProviderStates.NotConnected);
        return new InstrumentWorkflowAvailabilityDto(
            workflow,
            impaired ? InstrumentWorkflowAvailabilityStates.Impaired : InstrumentWorkflowAvailabilityStates.NotConfigured,
            SyntheticOnly: false,
            impaired
                ? $"{label} for {instrumentType} is implemented but impaired: {best.DisplayName} — {best.Detail}"
                : $"{label} for {instrumentType} is implemented by {providers.Length} provider{(providers.Length == 1 ? string.Empty : "s")}, none usable here yet. Closest: {best.DisplayName} — {best.Detail}",
            best.RecommendedAction,
            best.ActionHref,
            providers);
    }

    internal static InstrumentWorkflowProviderDto DescribeProvider(
        string providerId, string workflow, ProviderReadinessRowDto? row, AppConfig? config, string? instrumentType = null)
    {
        if (row is null)
        {
            return new InstrumentWorkflowProviderDto(
                providerId, providerId, InstrumentWorkflowProviderStates.NotReported, ReadinessStatus: null,
                "Provider readiness does not report this provider, so its configuration is unknown.",
                "Review the provider in Settings > Providers.", ProvidersHref);
        }

        var (state, detail) = ResolveProviderState(workflow, row, config, instrumentType);
        var action = state switch
        {
            InstrumentWorkflowProviderStates.Ready => null,
            InstrumentWorkflowProviderStates.NotConnected or InstrumentWorkflowProviderStates.Degraded
                when row.IsConnected && workflow == InstrumentWorkflowNames.Streaming && providerId is "alpaca" or "polygon" =>
                "Check the configured feed and its subscription acknowledgments.",
            InstrumentWorkflowProviderStates.Disabled when row.IsEnabled => $"Enable {Label(workflow)} for this provider.",
            InstrumentWorkflowProviderStates.Blocked when IsIbHistoricalSimulation(providerId, workflow) =>
                "Use an Interactive Brokers vendor API build for backfill.",
            InstrumentWorkflowProviderStates.Degraded when IsPublicRobinhoodSearch(providerId, workflow) =>
                "Review Robinhood search health and fallback routing.",
            _ => NonEmpty(row.RecommendedAction)
        };
        var href = state == InstrumentWorkflowProviderStates.Ready ? null : NonEmpty(row.ActionHref) ?? ProvidersHref;
        return new InstrumentWorkflowProviderDto(
            row.ProviderId,
            NonEmpty(row.DisplayName) ?? row.ProviderId,
            state,
            row.Status.ToString(),
            detail,
            action,
            href);
    }

    private static (string State, string Detail) ResolveProviderState(string workflow, ProviderReadinessRowDto row,
        AppConfig? config, string? instrumentType)
    {
        if (!row.IsEnabled)
            return (InstrumentWorkflowProviderStates.Disabled, "Disabled in configuration.");

        var providerId = ProviderCredentialCatalog.NormalizeProviderId(row.ProviderId);
        if (workflow == InstrumentWorkflowNames.Streaming && config is not null && !StreamingEnabled(providerId, config))
            return (InstrumentWorkflowProviderStates.Disabled, "Streaming collection is disabled for this provider.");

        if (workflow == InstrumentWorkflowNames.Backfill && config is not null && !BackfillEnabled(providerId, config))
            return (InstrumentWorkflowProviderStates.Disabled, "Backfill is disabled for this provider.");

        if (workflow == InstrumentWorkflowNames.SymbolSearch && config is not null && !SymbolSearchEnabled(providerId, config))
            return (InstrumentWorkflowProviderStates.Disabled, "Symbol search is disabled for this provider.");

        if (workflow == InstrumentWorkflowNames.OptionsChain && providerId == "robinhood"
            && config is not null && !BackfillEnabled(providerId, config))
            return (InstrumentWorkflowProviderStates.Disabled, "Options chain is disabled for this provider.");

        if (IsIbHistoricalSimulation(providerId, workflow))
            return (InstrumentWorkflowProviderStates.Blocked, "Interactive Brokers backfill requires a build with the vendor API.");

        if (IsPublicRobinhoodSearch(providerId, workflow))
        {
            return row.Status == ProviderReadinessStatusDto.Degraded || row.FallbackActive
                || row.ConnectionHealth == ProviderContinuityHealthDto.Degraded
                ? (InstrumentWorkflowProviderStates.Degraded, "Degraded by recent connection or quality evidence.")
                : (InstrumentWorkflowProviderStates.Ready, "Enabled; anonymous access is supported.");
        }

        if (row.Status == ProviderReadinessStatusDto.Blocked
            || row.CredentialState is ProviderCredentialStateDto.Partial or ProviderCredentialStateDto.Invalid
            || row.VerificationState == ProviderVerificationStateDto.Failed)
            return (InstrumentWorkflowProviderStates.Blocked,
                $"Blocked: credentials are {row.CredentialState}, verification {row.VerificationState}.");

        var supportsAnonymousAccess = workflow == InstrumentWorkflowNames.Backfill && providerId == "nasdaq";
        if (row.CredentialState == ProviderCredentialStateDto.Missing && !supportsAnonymousAccess)
            return (InstrumentWorkflowProviderStates.CredentialsMissing, "Credentials are missing.");

        if (row.Status == ProviderReadinessStatusDto.Degraded)
            return (InstrumentWorkflowProviderStates.Degraded,
                row.FallbackActive ? "Degraded; failover is active." : "Degraded by recent connection or quality evidence.");

        var requiresConnection = workflow == InstrumentWorkflowNames.Streaming
            || (workflow == InstrumentWorkflowNames.Backfill && providerId == "ibkr");
        if (requiresConnection && !row.IsConnected)
            return (InstrumentWorkflowProviderStates.NotConnected, "Configured, but no live connection is reported.");

        if (workflow == InstrumentWorkflowNames.Streaming && providerId is "alpaca" or "polygon")
            return StreamAvailability(providerId, instrumentType, config, row.Streams);

        if (providerId == "ibkr" && IsSynthetic(providerId, workflow))
            return (InstrumentWorkflowProviderStates.Ready, "Enabled and connected in Interactive Brokers simulation mode.");

        if (supportsAnonymousAccess && row.CredentialState == ProviderCredentialStateDto.Missing)
            return (InstrumentWorkflowProviderStates.Ready, "Enabled; anonymous access is supported.");

        return (InstrumentWorkflowProviderStates.Ready, requiresConnection
            ? "Enabled; provider connection reported."
            : row.CredentialState == ProviderCredentialStateDto.NotRequired
                ? "Enabled; no credentials required."
                : $"Enabled; credentials {row.CredentialState}.");
    }

    private static (string State, string Detail) StreamAvailability(string providerId, string? instrumentType,
        AppConfig? config, IReadOnlyList<ProviderStreamStatusResponse>? streams)
    {
        var asset = instrumentType switch
        {
            nameof(InstrumentType.Equity) => MarketDataAssetClass.Equities,
            nameof(InstrumentType.EquityOption) or nameof(InstrumentType.IndexOption) => MarketDataAssetClass.Options,
            nameof(InstrumentType.Crypto) => MarketDataAssetClass.Crypto,
            nameof(InstrumentType.Forex) => MarketDataAssetClass.Forex,
            _ => (MarketDataAssetClass?)null
        };
        var matching = streams?.Where(s => asset.HasValue && s.AssetClass == asset.Value.ToString()
            && MatchesConfiguredFeed(providerId, asset.Value, s.Feed, config)).ToArray() ?? [];
        if (matching.Length == 0)
            return (InstrumentWorkflowProviderStates.NotConnected, "No matching asset stream is reported for the configured feed.");
        if (matching.Any(s => s.LastControlRejection is not null))
            return (InstrumentWorkflowProviderStates.Degraded, "The provider reported a control refusal on this stream.");
        var acknowledged = matching.FirstOrDefault(s => s.IsConnected && s.RequestedSubscriptions > 0
            && s.AcknowledgedSubscriptions == s.RequestedSubscriptions);
        if (acknowledged is null)
            return (InstrumentWorkflowProviderStates.NotConnected, "No complete subscription acknowledgment is reported on this asset stream.");
        return (InstrumentWorkflowProviderStates.Ready, $"Requested channels acknowledged on {acknowledged.Feed}.");
    }

    private static bool MatchesConfiguredFeed(string providerId, MarketDataAssetClass asset, string feed, AppConfig? config)
    {
        var sources = (config?.DataSources?.Sources ?? [])
            .Where(source => source.Enabled && ProviderCredentialCatalog.NormalizeProviderId(source.Provider.ToString()) == providerId)
            .ToArray();
        if (providerId == "polygon")
        {
            var product = asset switch
            {
                MarketDataAssetClass.Equities => "stocks",
                MarketDataAssetClass.Options => "options",
                MarketDataAssetClass.Crypto => "crypto",
                MarketDataAssetClass.Forex => "forex",
                _ => null
            };
            return sources.Select(s => s.Polygon).DefaultIfEmpty().Any(selected =>
            {
                var options = selected ?? config?.Polygon ?? new PolygonOptions();
                return product is not null && product == options.Feed?.Trim().ToLowerInvariant()
                    && (!options.UseDelayed || product is "stocks" or "options")
                    && (options.SubscribeQuotes || options.SubscribeAggregates || product != "forex" && options.SubscribeTrades)
                    && feed == $"{product}:{(options.UseDelayed ? "delayed" : "live")}";
            });
        }

        var settings = config?.ProviderModules?.Modules?.LastOrDefault(p =>
            string.Equals(p.Key, "alpaca", StringComparison.OrdinalIgnoreCase)).Value?.Settings;
        string? Setting(string name) =>
            settings?.LastOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        return sources.Select(s => s.Alpaca).DefaultIfEmpty().Any(selected =>
        {
            var options = selected ?? config?.Alpaca ?? new AlpacaOptions();
            return asset switch
            {
                MarketDataAssetClass.Equities => AlpacaOptions.IsEquityMarketFeed(feed) && feed == (Setting("feed") ?? options.Feed),
                MarketDataAssetClass.Options => feed == "opra" && string.Equals(
                    (Setting("optionsFeed") ?? options.OptionsFeed)?.Trim(), feed, StringComparison.OrdinalIgnoreCase),
                MarketDataAssetClass.Crypto => feed is "us" or "us-1" or "eu-1" && feed == (Setting("cryptoFeed") ?? options.CryptoFeed),
                _ => false
            };
        });
    }

    private static bool StreamingEnabled(string providerId, AppConfig config)
    {
        var sources = (config.DataSources?.Sources ?? [])
            .Where(source => ProviderCredentialCatalog.NormalizeProviderId(source.Provider.ToString()) == providerId);
        return !sources.Any() || sources.Any(source => source.Enabled);
    }

    private static bool BackfillEnabled(string providerId, AppConfig config)
    {
        var providers = config.Backfill?.Providers ?? new BackfillProvidersConfig();
        return providerId switch
        {
            "ibkr" => config.IB is not null || config.DataSource == DataSourceKind.IB,
            "synthetic" => providers.Synthetic?.Enabled == true,
            "robinhood" => providers.Robinhood?.Enabled == true,
            "fred" => providers.Fred?.Enabled == true,
            "nasdaq" => BackfillProviderCatalog.Read(providers, "nasdaqdatalink").Enabled,
            _ => !BackfillProviderCatalog.Providers.Any(provider => provider.Id == providerId)
                || BackfillProviderCatalog.Read(providers, providerId).Enabled
        };
    }

    private static bool SymbolSearchEnabled(string providerId, AppConfig config)
    {
        var providers = config.Backfill?.Providers ?? new BackfillProvidersConfig();
        return providerId switch
        {
            "fred" => providers.Fred?.Enabled != false,
            "edgar" => true,
            _ => BackfillEnabled(providerId, config)
        };
    }

    private static bool Implements(ProviderInstrumentCapabilityCellDto cell, string workflow) => workflow switch
    {
        InstrumentWorkflowNames.Streaming => cell.Stream,
        InstrumentWorkflowNames.Backfill => cell.Backfill,
        InstrumentWorkflowNames.SymbolSearch => cell.SymbolSearch,
        InstrumentWorkflowNames.CorporateActions => cell.CorporateActions,
        InstrumentWorkflowNames.OptionsChain => cell.OptionsChain,
        _ => false
    };

    private static string Summarize(string instrumentType, IReadOnlyList<InstrumentWorkflowAvailabilityDto> workflows)
    {
        var available = workflows.Where(static w => w.State == InstrumentWorkflowAvailabilityStates.Available).ToArray();
        var parts = new List<string>
        {
            available.Length == 0
                ? $"{instrumentType}: no workflow is available now"
                : $"{instrumentType}: {available.Length} of {workflows.Count} workflows available now ({string.Join(", ", available.Select(static w => Label(w.Workflow) + (w.SyntheticOnly ? " (synthetic only)" : string.Empty)))})"
        };
        foreach (var state in new[]
                 {
                     InstrumentWorkflowAvailabilityStates.Impaired,
                     InstrumentWorkflowAvailabilityStates.NotConfigured,
                     InstrumentWorkflowAvailabilityStates.Unsupported
                 })
        {
            var count = workflows.Count(w => w.State == state);
            if (count > 0)
                parts.Add($"{count} {StateLabel(state)}");
        }

        return string.Join("; ", parts) + ".";
    }

    private static string StateLabel(string state) => state switch
    {
        InstrumentWorkflowAvailabilityStates.Impaired => "impaired",
        InstrumentWorkflowAvailabilityStates.NotConfigured => "not configured",
        InstrumentWorkflowAvailabilityStates.Unsupported => "unsupported",
        _ => state
    };

    private static string Label(string workflow) => workflow switch
    {
        InstrumentWorkflowNames.Streaming => "streaming",
        InstrumentWorkflowNames.Backfill => "backfill",
        InstrumentWorkflowNames.SymbolSearch => "symbol search",
        InstrumentWorkflowNames.CorporateActions => "corporate actions",
        InstrumentWorkflowNames.OptionsChain => "options chain",
        _ => workflow
    };

    private static int ProviderStatePriority(string state) => state switch
    {
        InstrumentWorkflowProviderStates.Ready => 0,
        InstrumentWorkflowProviderStates.Degraded => 1,
        InstrumentWorkflowProviderStates.NotConnected => 2,
        InstrumentWorkflowProviderStates.CredentialsMissing => 3,
        InstrumentWorkflowProviderStates.Blocked => 4,
        InstrumentWorkflowProviderStates.Disabled => 5,
        _ => 6
    };

    private static bool IsSynthetic(string providerId, string workflow)
        => ProviderCredentialCatalog.NormalizeProviderId(providerId) switch
        {
            SyntheticProviderId => true,
            "ibkr" => workflow == InstrumentWorkflowNames.Streaming && IBMarketDataClient.IsSimulationBuild,
            _ => false
        };

    private static bool IsIbHistoricalSimulation(string providerId, string workflow)
        => providerId == "ibkr" && workflow == InstrumentWorkflowNames.Backfill && IBMarketDataClient.IsSimulationBuild;

    private static bool IsPublicRobinhoodSearch(string providerId, string workflow)
        => providerId == "robinhood" && workflow == InstrumentWorkflowNames.SymbolSearch;

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
