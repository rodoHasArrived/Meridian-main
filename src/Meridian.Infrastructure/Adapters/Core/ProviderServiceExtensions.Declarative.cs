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
}
