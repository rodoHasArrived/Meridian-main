using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Declarative;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Core;

public static partial class ProviderServiceExtensions
{
    /// <summary>
    /// Publishes the corporate-action capability of every configured declarative instance whose
    /// definition declares one, as an ordinary <see cref="ICorporateActionProvider"/>. Discovery
    /// reads definitions only: no secret is read and nothing is contacted. Each adapter resolves its
    /// activated instance from the provider registry when a fetch starts, so it shares that
    /// instance's credential, request budget and concurrency gate, and a disabled or unactivated
    /// instance answers with an explicit unavailable outcome.
    /// </summary>
    internal static IReadOnlyList<string> AddDeclarativeCorporateActionProviders(
        IServiceCollection services,
        AppConfig registrationConfig,
        ILogger? log = null,
        Func<string, string>? readDefinition = null)
    {
        var configured = registrationConfig.Backfill?.DeclarativeConnectors;
        if (configured is not { Length: > 0 })
            return [];

        var report = DeclarativeConnectorRuntime.Shared.Discover(configured, readDefinition);
        var published = new List<string>();
        foreach (var descriptor in report.Instances.Where(static d => d.Spec.CorporateActions is not null))
        {
            var instanceId = descriptor.Provenance.InstanceId;
            var lineage = descriptor.Spec.UpstreamLineage;
            services.AddSingleton<ICorporateActionProvider>(sp => new DeclarativeCorporateActionProvider(instanceId, lineage,
                () => sp.GetService<ProviderRegistry>()?.GetBackfillProvider(instanceId) as DeclarativeHistoricalDataProvider));
            published.Add(instanceId);
            log?.Information("Declarative connector instance {InstanceId} publishes corporate actions (lineage {Lineage})", instanceId, lineage);
        }

        return published;
    }

    /// <summary>
    /// Publishes the exchange-rate fixing capability of every configured declarative instance that
    /// declares one as an ordinary <see cref="IReferenceFxFixingSource"/>. As above, discovery reads
    /// definitions only. The instance is activated by its first request, on the host's shared runtime.
    /// </summary>
    internal static IReadOnlyList<string> AddDeclarativeReferenceFxSources(
        IServiceCollection services,
        AppConfig registrationConfig,
        ILogger? log = null,
        Func<string, string>? readDefinition = null)
    {
        var configured = registrationConfig.Backfill?.DeclarativeConnectors;
        if (configured is not { Length: > 0 })
            return [];

        var published = new List<string>();
        foreach (var descriptor in DeclarativeConnectorRuntime.Shared.Discover(configured, readDefinition).Instances
                     .Where(static d => d.Spec.FxFixings is not null))
        {
            services.AddSingleton<IReferenceFxFixingSource>(sp => new DeclarativeReferenceFxSource(descriptor,
                sp.GetService<DeclarativeConnectorRuntime>() ?? DeclarativeConnectorRuntime.Shared, log));
            published.Add(descriptor.Provenance.InstanceId);
            log?.Information("Declarative connector instance {InstanceId} publishes exchange-rate fixings against {BaseCurrency}",
                descriptor.Provenance.InstanceId, descriptor.Spec.FxFixings!.BaseCurrency);
        }

        return published;
    }

    /// <summary>
    /// Publishes the interest-rate fixing capability of every configured declarative instance that
    /// declares one as an ordinary <see cref="ISecurityRateObservationProvider"/>. Discovery reads
    /// definitions only. Discovery already refuses an instance that takes a built-in provider's
    /// name or repeats another instance's, so each source answers under a name of its own.
    /// </summary>
    internal static IReadOnlyList<string> AddDeclarativeReferenceRateSources(
        IServiceCollection services,
        AppConfig registrationConfig,
        ILogger? log = null,
        Func<string, string>? readDefinition = null)
    {
        var configured = registrationConfig.Backfill?.DeclarativeConnectors;
        if (configured is not { Length: > 0 })
            return [];

        var published = new List<string>();
        foreach (var descriptor in DeclarativeConnectorRuntime.Shared.Discover(configured, readDefinition).Instances
                     .Where(static d => d.Spec.RateFixings is not null))
        {
            var instanceId = descriptor.Provenance.InstanceId;
            services.AddSingleton<ISecurityRateObservationProvider>(sp => new DeclarativeReferenceRateSource(descriptor,
                sp.GetService<DeclarativeConnectorRuntime>() ?? DeclarativeConnectorRuntime.Shared, log, sp.GetService<TimeProvider>()));
            published.Add(instanceId);
            log?.Information("Declarative connector instance {InstanceId} publishes interest-rate fixings ({Authority}, {SeriesCount} series)",
                instanceId, descriptor.Spec.RateFixings!.Authority, descriptor.Spec.RateFixings.Series.Count);
        }

        return published;
    }
}
