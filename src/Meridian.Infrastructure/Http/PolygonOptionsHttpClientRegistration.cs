using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Infrastructure.Http;

/// <summary>
/// Keeps Polygon options pagination on explicitly validated destinations. Redirect responses are
/// returned to the adapter instead of sending a follow-up request outside its admission checks.
/// </summary>
internal static class PolygonOptionsHttpClientRegistration
{
    internal static IServiceCollection AddPolygonOptionsHttpClient(this IServiceCollection services)
    {
        services.AddHttpClient(HttpClientNames.PolygonOptions)
            .ConfigureHttpClient(client =>
            {
                client.Timeout = SharedResiliencePolicies.DefaultTimeout;
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false
            });

        return services;
    }
}
