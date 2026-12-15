using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.DataIntegration.Credentials;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Joins the provider capability matrix (what this build implements per instrument type) with
/// provider readiness (what this installation has enabled, credentialed and connected) into one
/// answer per instrument type and data workflow. It reads both existing seams and adds no
/// declaration of its own, so the matrix and readiness stay the only sources of truth.
/// </summary>
public sealed class InstrumentCapabilityAvailabilityService
{
    private const string SyntheticProviderId = "synthetic";
    private const string ProvidersHref = "/settings#providers";

    internal static readonly IReadOnlyList<string> Limitations =
    [
        "Availability comes from provider readiness: enablement, credentials and the latest connection evidence. It does not prove a symbol is entitled or that a request will return data.",
        "Request-response workflows (backfill, symbol search, corporate actions, options chain) count as available without a live connection; streaming needs one.",
        "Synthetic data is never market evidence. A workflow served only by the synthetic provider is flagged syntheticOnly.",
        "Order routing is not covered here: read the execution order terms and gateway health. Accounting, pricing and valuation support per asset class is reported by multi-asset coverage."
    ];

    private readonly IProviderInstrumentCapabilityMatrixService _matrix;
    private readonly ProviderReadinessService _readiness;

    public InstrumentCapabilityAvailabilityService(
        ProviderReadinessService readiness,
        IProviderInstrumentCapabilityMatrixService? matrix = null)
    {
        _readiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
        _matrix = matrix ?? new ProviderInstrumentCapabilityMatrixService();
    }

    /// <summary>
    /// Builds the report for every instrument type, or for one when <paramref name="instrumentType"/>
    /// is given. Returns null when the instrument type is not one the build knows.
    /// </summary>
    public async Task<InstrumentCapabilityAvailabilityReportDto?> GetAvailabilityAsync(
        string? instrumentType, CancellationToken ct = default)
    {
        // Catalog declarations only: tenant-scoped fixed-income connection evidence is not used here.
        var matrix = _matrix.GetMatrix();
        var readiness = await _readiness.GetReadinessAsync(ct).ConfigureAwait(false);
        return Compose(matrix, readiness, instrumentType, DateTimeOffset.UtcNow);
    }

    /// <summary>Pure join of the two read models; null when the instrument type is unknown.</summary>
    public static InstrumentCapabilityAvailabilityReportDto? Compose(
        ProviderInstrumentCapabilityMatrixDto matrix,
        ProviderReadinessSummaryDto? readiness,
        string? instrumentType,
        DateTimeOffset asOf)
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
            .Select(type => BuildInstrument(type, matrix, readinessById))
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
        IReadOnlyDictionary<string, ProviderReadinessRowDto> readinessById)
    {
        var workflows = InstrumentWorkflowNames.All
            .Select(workflow => BuildWorkflow(instrumentType, workflow, matrix, readinessById))
            .ToArray();
        return new InstrumentCapabilityAvailabilityDto(instrumentType, Summarize(instrumentType, workflows), workflows);
    }

    private static InstrumentWorkflowAvailabilityDto BuildWorkflow(
        string instrumentType,
        string workflow,
        ProviderInstrumentCapabilityMatrixDto matrix,
        IReadOnlyDictionary<string, ProviderReadinessRowDto> readinessById)
    {
        var providers = matrix.Providers
            .Where(row => row.Cells.Any(cell =>
                string.Equals(cell.InstrumentType, instrumentType, StringComparison.OrdinalIgnoreCase) && Implements(cell, workflow)))
            .Select(row =>
            {
                readinessById.TryGetValue(ProviderCredentialCatalog.NormalizeProviderId(row.ProviderId), out var readinessRow);
                return DescribeProvider(row.ProviderId, workflow, readinessRow);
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
            var syntheticOnly = ready.All(static p => IsSynthetic(p.ProviderId));
            var names = string.Join(", ", ready.Select(static p => p.DisplayName));
            if (!syntheticOnly)
            {
                return new InstrumentWorkflowAvailabilityDto(
                    workflow, InstrumentWorkflowAvailabilityStates.Available, SyntheticOnly: false,
                    $"{label} for {instrumentType} is available through {names}.",
                    RecommendedAction: null, ActionHref: null, providers);
            }

            var market = providers.FirstOrDefault(static p => !IsSynthetic(p.ProviderId));
            return new InstrumentWorkflowAvailabilityDto(
                workflow, InstrumentWorkflowAvailabilityStates.Available, SyntheticOnly: true,
                $"{label} for {instrumentType} is available only from the synthetic provider; it produces generated data, not market evidence.",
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
        string providerId, string workflow, ProviderReadinessRowDto? row)
    {
        if (row is null)
        {
            return new InstrumentWorkflowProviderDto(
                providerId, providerId, InstrumentWorkflowProviderStates.NotReported, ReadinessStatus: null,
                "Provider readiness does not report this provider, so its configuration is unknown.",
                "Review the provider in Settings > Providers.", ProvidersHref);
        }

        var (state, detail) = ResolveProviderState(workflow, row);
        var action = state == InstrumentWorkflowProviderStates.Ready ? null : NonEmpty(row.RecommendedAction);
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

    private static (string State, string Detail) ResolveProviderState(string workflow, ProviderReadinessRowDto row)
    {
        if (!row.IsEnabled)
            return (InstrumentWorkflowProviderStates.Disabled, "Disabled in configuration.");

        if (row.Status == ProviderReadinessStatusDto.Blocked
            || row.CredentialState is ProviderCredentialStateDto.Partial or ProviderCredentialStateDto.Invalid
            || row.VerificationState == ProviderVerificationStateDto.Failed)
            return (InstrumentWorkflowProviderStates.Blocked,
                $"Blocked: credentials are {row.CredentialState}, verification {row.VerificationState}.");

        if (row.CredentialState == ProviderCredentialStateDto.Missing)
            return (InstrumentWorkflowProviderStates.CredentialsMissing, "Credentials are missing.");

        if (row.Status == ProviderReadinessStatusDto.Degraded)
            return (InstrumentWorkflowProviderStates.Degraded,
                row.FallbackActive ? "Degraded; failover is active." : "Degraded by recent connection or quality evidence.");

        if (workflow == InstrumentWorkflowNames.Streaming && !row.IsConnected)
            return (InstrumentWorkflowProviderStates.NotConnected, "Configured, but no live connection is reported.");

        return (InstrumentWorkflowProviderStates.Ready, workflow == InstrumentWorkflowNames.Streaming
            ? "Enabled and connected."
            : row.CredentialState == ProviderCredentialStateDto.NotRequired
                ? "Enabled; no credentials required."
                : $"Enabled; credentials {row.CredentialState}.");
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

    private static bool IsSynthetic(string providerId)
        => string.Equals(ProviderCredentialCatalog.NormalizeProviderId(providerId), SyntheticProviderId, StringComparison.OrdinalIgnoreCase);

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
