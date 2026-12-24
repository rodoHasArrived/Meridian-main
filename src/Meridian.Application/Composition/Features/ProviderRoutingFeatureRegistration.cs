using Meridian.Application.ProviderRouting;
using Meridian.DataIntegration.Credentials;
using Meridian.ProviderSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Application.Composition.Features;

/// <summary>
/// Registers relationship-aware provider routing services.
/// </summary>
internal sealed class ProviderRoutingFeatureRegistration : IServiceFeatureRegistration
{
    public IServiceCollection Register(IServiceCollection services, CompositionOptions options)
    {
        services.AddProviderCredentialOwnershipPolicy();
        services.TryAddSingleton<ProviderConnectionOutcomeStore>();
        services.TryAddSingleton<IProviderConnectionHealthSource, DefaultProviderConnectionHealthSource>();
        services.TryAddSingleton<IProviderCertificationRunner, DefaultProviderCertificationRunner>();
        services.TryAddSingleton<IProviderFamilyCatalogService, ProviderFamilyCatalogService>();

        services.TryAddSingleton<ProviderConnectionService>();
        services.TryAddSingleton<ProviderRuntimeCredentialApplicationTracker>();
        services.TryAddSingleton<IProviderRuntimeCredentialApplier, NoInProcessProviderRecycleApplier>();
        services.TryAddSingleton<ProviderRuntimeCredentialMutationGuard>();
        services.TryAddSingleton<ProviderRuntimeCredentialService>();
        services.TryAddSingleton<LegacyProviderRuntimeCredentialStore>();
        services.TryAddKeyedSingleton<IProviderCredentialStore>(ProviderCredentialStoreServiceKeys.LegacyRuntime,
            (sp, _) => sp.GetService<UI.ConfigStore>() is null || sp.GetService<IProviderCredentialStore>() is null
                ? null!
                : sp.GetRequiredService<LegacyProviderRuntimeCredentialStore>());
        services.TryAddSingleton<ProviderBindingService>();
        services.TryAddSingleton<ProviderConnectionRuntimeService>();
        services.TryAddSingleton<ProviderConnectionCapabilityService>();
        services.TryAddSingleton<ProviderInstitutionRelationshipService>();
        services.TryAddSingleton<ManifestConnectionLinkService>();
        services.AddDefaultProviderSetupHandlers();
        services.TryAddSingleton<IProviderSetupRegistry, ProviderSetupRegistry>();
        services.TryAddSingleton<ProviderSetupService>();
        services.TryAddSingleton<KernelObservabilityService>();
        services.TryAddSingleton<ProviderRoutingService>();
        services.TryAddSingleton<IBestOfBreedProviderSelector, BestOfBreedProviderSelector>();
        services.TryAddSingleton<ICapabilityRouter>(sp => sp.GetRequiredService<ProviderRoutingService>());
        services.TryAddSingleton<ProviderRouteExplainabilityService>();
        services.TryAddSingleton<Contracts.Api.IProviderInstrumentCapabilityMatrixService>(sp =>
            new ProviderInstrumentCapabilityMatrixService(
                sp.GetService<Meridian.Infrastructure.DataSources.DataSourceRegistry>(),
                sp.GetService<UI.ConfigStore>()));
        services.TryAddSingleton<ProviderCertificationService>();
        services.TryAddSingleton<ProviderTrustScoringService>();
        services.TryAddSingleton<ProviderPresetService>();

        return services;
    }
}
