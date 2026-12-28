using System.Net;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>Resolves the public destination separately from a proxy assigned by the host.</summary>
internal static class DeclarativeConnectionPolicy
{
    internal static async Task<IPAddress[]> ResolveAsync(
        HttpRequestMessage request,
        DnsEndPoint endpoint,
        IWebProxy proxy,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        CancellationToken ct)
    {
        var target = request.RequestUri ?? throw InvalidRoute();
        var tunnel = request.Method == HttpMethod.Connect;
        if (tunnel)
        {
            // SocketsHttpHandler's HTTPS CONNECT carries the proxy URI and a destination Host:port.
            // Only the internally generated tunnel request has this shape. Connectors cannot set Host.
            var authority = request.Headers.Host;
            if (!Matches(target, endpoint) || string.IsNullOrWhiteSpace(authority)
                || !Uri.TryCreate($"https://{authority}", UriKind.Absolute, out var destination)
                || destination.Port <= 0 || !string.Equals(authority, $"{destination.Host}:{destination.Port}", StringComparison.OrdinalIgnoreCase))
                throw InvalidRoute();

            target = destination;
        }

        var viaProxy = tunnel || !Matches(target, endpoint);
        if (viaProxy && (proxy.IsBypassed(target) || proxy.GetProxy(target) is not { } assigned
            || !Matches(assigned, endpoint) || Matches(target, endpoint)))
            throw InvalidRoute();

        var addresses = await resolve(target.IdnHost, ct).ConfigureAwait(false);
        var permitted = addresses.Where(static address => !DeclarativeNetworkPolicy.IsPrivateOrLocal(address)).ToArray();
        if (permitted.Length == 0)
            throw new HttpRequestException("Declarative connector destination has no public addresses.");

        // Direct sockets are pinned to the vetted addresses. A proxy can perform its own DNS
        // lookup, so reject mixed public/private answers before contacting the configured proxy.
        if (!viaProxy)
            return permitted;
        if (permitted.Length != addresses.Length)
            throw InvalidRoute();

        return await resolve(endpoint.Host, ct).ConfigureAwait(false);
    }

    private static bool Matches(Uri uri, DnsEndPoint endpoint)
        => uri.IsAbsoluteUri && uri.Port == endpoint.Port
            && string.Equals(uri.IdnHost, endpoint.Host, StringComparison.OrdinalIgnoreCase);

    private static HttpRequestException InvalidRoute()
        => new("The declarative connector's public destination or configured proxy could not be verified.");
}
