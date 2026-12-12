using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Infrastructure.Http;

internal static class AlpacaOptionsHttpClientConfiguration
{
    internal static IHttpClientBuilder AddAlpacaOptionsHttpClient(this IServiceCollection services) =>
        services.AddHttpClient(HttpClientNames.AlpacaOptions)
            .ConfigureHttpClient(client => client.Timeout = SharedResiliencePolicies.DefaultTimeout)
            // Both Alpaca hosts receive sensitive custom authentication headers. Redirects must
            // not forward those headers to a destination outside the adapter's fixed endpoints.
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            // Retain only the adapter's credential-free reason codes, never HTTP header traces.
            .RemoveAllLoggers();
    // No lower-level retries: every physical request is admitted by the adapter's request budget.
}
