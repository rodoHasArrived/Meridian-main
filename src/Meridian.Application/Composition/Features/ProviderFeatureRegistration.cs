using Microsoft.Extensions.DependencyInjection.Extensions;
using Meridian.Storage.Archival;
using Meridian.Core.IO;
using Meridian.Core.Config;
using Meridian.Application.Config.Credentials;
using Meridian.Application.ProviderRouting;
using Meridian.DataIntegration.Credentials;
using Meridian.Core.Logging;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.NYSE;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Application.Composition.Features;

/// <summary>
/// Connects the application's prepared configuration and credential store to the
/// descriptor-driven provider registration path shared with other hosts.
/// </summary>
internal sealed class ProviderFeatureRegistration : IServiceFeatureRegistration
{
    public IServiceCollection Register(IServiceCollection services, CompositionOptions options)
    {
        services.AddProviderCredentialOwnershipPolicy();
        // NYSE still reads provider-wide configuration/environment credentials. Keep every
        // registered NYSE surface unavailable until it can retain a tenant/account selection.
        services.AddSingleton(sp => new NyseCredentialAccessPolicy(
            sp.GetRequiredService<ProviderCredentialOwnershipPolicy>().RequireExplicitOwnership));
        services.TryAddSingleton<IAtomicFileWriter, AtomicFileWriterAdapter>();

        // Process-wide so the UI server's endpoints see the collector's live failover coordinator
        // (desktop mode hosts both in one process with separate containers).
        services.TryAddSingleton(Meridian.Infrastructure.Adapters.Failover.StreamingFailoverRegistry.Process);
        // Register credential resolver
        services.AddSingleton<IProviderCredentialResolver>(sp =>
        {
            var configService = sp.GetRequiredService<ConfigurationService>();
            var fallback = new ConfigurationServiceCredentialAdapter(configService);
            var credentialStore = sp.GetService<IProviderCredentialStore>();
            var configStore = sp.GetRequiredService<ConfigStore>();
            if (credentialStore is not null)
                return new StoredProviderCredentialResolver(credentialStore, fallback, configStore,
                    sp.GetRequiredService<ProviderCredentialOwnershipPolicy>());
            var config = File.Exists(configStore.ConfigPath) ? configStore.LoadRequired() : configStore.Load();
            if (sp.GetRequiredService<ProviderCredentialOwnershipPolicy>().RequireExplicitOwnership ||
                ProviderOwnershipRules.AnyScopedOwnership(config.ProviderConnections))
                throw new InvalidOperationException("Owned provider runtime credentials require a credential vault.");
            return fallback;
        });

        var registrationConfig = new ConfigStore(options.ConfigPath).Load();
        services.AddProviderServices(
            registrationConfig,
            sp => LoadProviderBootstrapConfig(sp, sp.GetRequiredService<ConfigStore>()),
            LoggingSetup.ForContext<ProviderFactory>(),
            // Module discovery runs before the container exists, so it cannot resolve a logger.
            discoveryLog: new Serilog.Extensions.Logging.SerilogLoggerFactory(LoggingSetup.Logger)
                .CreateLogger(typeof(Meridian.Infrastructure.DataSources.DataSourceRegistry).FullName!));
        return services;
    }

    private static AppConfig LoadProviderBootstrapConfig(IServiceProvider sp, ConfigStore configStore)
    {
        var configService = sp.GetRequiredService<ConfigurationService>();
        // Provider selection is itself backed by ProviderRegistry. Applying self-healing
        // while that registry is being constructed recursively resolves the registry and
        // leaves hosted composition stuck in its service factory. Bootstrap from the
        // overlaid, credential-resolved configuration; callers can still apply self-healing
        // after the provider graph is available.
        return configService.LoadAndPrepareConfig(configStore.ConfigPath, applySelfHealing: false);
    }

}
