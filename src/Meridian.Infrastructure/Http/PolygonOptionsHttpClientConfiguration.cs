using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Infrastructure.Http;

internal static class PolygonOptionsHttpClientConfiguration
{
    internal static IHttpClientBuilder AddPolygonOptionsHttpClient(this IServiceCollection services) =>
        services.AddHttpClient(HttpClientNames.PolygonOptions)
            .ConfigureHttpClient(client => client.Timeout = SharedResiliencePolicies.DefaultTimeout)
            // Continuation URLs are origin-checked before dispatch; redirects must not bypass that check.
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            // Polygon credentials are query parameters. The adapter logs only fixed safe reason codes.
            .RemoveAllLoggers();
}
