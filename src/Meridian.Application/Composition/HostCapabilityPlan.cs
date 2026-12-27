using Meridian.Application.Composition.Features;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.Extensibility;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Diagnostics;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Application.Composition;

/// <summary>
/// Public module IDs from the actual composition pass. Stores no configuration, paths or service
/// instances. The catalog can inspect final registration facts without constructing a worker.
/// </summary>
public sealed class HostCapabilityPlan
{
    private readonly bool? _requestRefresh;

    internal HostCapabilityPlan(IEnumerable<string> enabledModules, bool ownsProcessWorkers, bool? requestRefresh)
    {
        _requestRefresh = requestRefresh;
        EnabledModules = Array.AsReadOnly(enabledModules.ToArray());
        OwnsProcessWorkers = ownsProcessWorkers;
    }

    public IReadOnlyList<string> EnabledModules { get; }
    public bool OwnsProcessWorkers { get; }

    /// <summary>Discovery only. This method performs no connectivity, entitlement or readiness check.</summary>
    public IReadOnlyList<ExtensionCapabilityDto> Describe(IServiceProviderIsService services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var catalog = EnabledModules.Select(id => new ExtensionCapabilityDto("module-" + id,
            "Host", ExtensionCapabilityState.Configured, "module-selected", [])).ToList();
        catalog.Add(OwnsProcessWorkers
            ? new("process-wide-workers", "Host", ExtensionCapabilityState.Configured, "process-owner", [])
            : new("process-wide-workers", "Host", ExtensionCapabilityState.Disabled, "child-host", []));
        catalog.Add(ExtensionDiagnostics.Describe("market-data-collection", "Market Data",
            EnabledModules.Contains("collectors"),
            ("market-event-publisher", services.IsService(typeof(IMarketEventPublisher))),
            ("quote-collector", services.IsService(typeof(QuoteCollector)))));
        var master = Projection(services);
        catalog.Add(master);
        catalog.Add(ExtensionDiagnostics.Describe("security-master-request-refresh", "Security Master",
            _requestRefresh is true && EnabledModules.Contains("http-client"),
            ("security-master-projection", master.State == ExtensionCapabilityState.Available),
            ("refresh-adapter", services.IsService(typeof(ICorporateActionRefreshAdapter))),
            ("refresh-queue", services.IsService(typeof(ICorporateActionRefreshQueue)))));
        return catalog;
    }

    private ExtensionCapabilityDto Projection(IServiceProviderIsService services)
    {
        // Inactive hosts have placeholder query services. Only the configured persistence
        // path registers the bound options and local projection cache.
        var feature = ExtensionDiagnostics.Describe("security-master-projection", "Security Master",
            _requestRefresh.HasValue,
            ("security-options", services.IsService(typeof(SecurityMasterOptions))),
            ("security-snapshot-store", services.IsService(typeof(ISecurityMasterSnapshotStore))),
            ("security-aggregate-rebuilder", services.IsService(typeof(SecurityMasterAggregateRebuilder))),
            ("security-projection-service", services.IsService(typeof(SecurityMasterProjectionService))),
            ("security-event-store", services.IsService(typeof(ISecurityMasterEventStore))),
            ("security-projection-store", services.IsService(typeof(ISecurityMasterStore))),
            ("security-projection-cache", services.IsService(typeof(SecurityMasterProjectionCache))));
        if (feature.State != ExtensionCapabilityState.Available)
            return feature;
        return SecurityMasterServiceRegistration.HasCorporateActionFetcher(services)
            ? feature
            : feature with
            {
                State = ExtensionCapabilityState.Degraded,
                ReasonCode = "optional-refresh-unavailable",
                MissingPrerequisites = ["corporate-action-fetcher"]
            };
    }
}
