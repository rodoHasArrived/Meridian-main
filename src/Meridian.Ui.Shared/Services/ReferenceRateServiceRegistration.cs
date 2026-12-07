using Meridian.Contracts.ReferenceRates;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Ecb;
using Meridian.Infrastructure.Adapters.NewYorkFed;
using Meridian.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Registers the credential-free public reference-rate publishers. They are contacted only when an
/// operator asks for rates; no background job reads them.
/// </summary>
internal static class ReferenceRateServiceRegistration
{
    internal static void AddReferenceRateSources(this IServiceCollection services)
    {
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(NewYorkFedReferenceRateProvider)))
            return;

        services.AddHttpClient(NewYorkFedReferenceRateProvider.HttpClientName, static client =>
        {
            client.Timeout = SharedResiliencePolicies.DefaultTimeout;
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.DefaultRequestHeaders.Add("User-Agent", "Meridian/1.0");
        }).AddSharedResiliencePolicy();
        services.AddHttpClient(EcbReferenceFxSource.HttpClientName, static client =>
        {
            client.Timeout = SharedResiliencePolicies.DefaultTimeout;
            client.DefaultRequestHeaders.Add("Accept", "text/csv");
            client.DefaultRequestHeaders.Add("User-Agent", "Meridian/1.0");
        }).AddSharedResiliencePolicy();

        services.AddSingleton(static sp => new NewYorkFedReferenceRateProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(NewYorkFedReferenceRateProvider.HttpClientName),
            sp.GetService<TimeProvider>()));
        services.AddSingleton<ISecurityRateObservationProvider>(static sp => sp.GetRequiredService<NewYorkFedReferenceRateProvider>());
        services.AddSingleton(static sp => new EcbReferenceFxSource(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(EcbReferenceFxSource.HttpClientName),
            sp.GetService<TimeProvider>()));
        services.AddSingleton<IReferenceFxFixingSource>(static sp => sp.GetRequiredService<EcbReferenceFxSource>());
    }
}
