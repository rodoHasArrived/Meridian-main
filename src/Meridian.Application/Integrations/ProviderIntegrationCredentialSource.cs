using System.Text;
using Meridian.Contracts.Integrations;

namespace Meridian.Application.Integrations;

/// <summary>A secret the host operator released to one HTTPS origin.</summary>
/// <param name="Value">The secret. Never retained, logged or returned.</param>
/// <param name="AllowedOrigin">The only origin it may be sent to.</param>
public sealed record ProviderIntegrationSecret(string Value, Uri AllowedOrigin)
{
    public override string ToString() => $"ProviderIntegrationSecret {{ AllowedOrigin = {AllowedOrigin} }}";
}

/// <summary>Reads the secret a connection names in <c>CredentialSecretRef</c>.</summary>
public interface IProviderIntegrationSecretSource
{
    /// <summary>Null when the host has no complete entry for the reference.</summary>
    ProviderIntegrationSecret? Read(string secretReference);

    /// <summary>Where the operator supplies the entry. Safe to show.</summary>
    string Describe(string secretReference);
}

/// <summary>
/// Reads <c>MERIDIAN_INTEGRATION_SECRET__&lt;REFERENCE&gt;</c> and its required companion
/// <c>..._ORIGIN</c>. A connection only names a reference, and any tenant can name any reference and
/// point a manifest at any address, so the host states where each secret may go.
/// </summary>
public sealed class EnvironmentProviderIntegrationSecretSource : IProviderIntegrationSecretSource
{
    public const string Prefix = "MERIDIAN_INTEGRATION_SECRET__";
    private const string OriginSuffix = "_ORIGIN";

    public ProviderIntegrationSecret? Read(string secretReference)
    {
        var name = Name(secretReference);
        var value = name is null ? null : Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(value)
            && Uri.TryCreate(Environment.GetEnvironmentVariable(name + OriginSuffix), UriKind.Absolute, out var origin)
            && origin.Scheme == Uri.UriSchemeHttps && origin.UserInfo.Length == 0
                ? new ProviderIntegrationSecret(value.Trim(), new Uri(origin.GetLeftPart(UriPartial.Authority)))
                : null;
    }

    public string Describe(string secretReference)
        => Name(secretReference) is { } name ? $"{name} and {name}{OriginSuffix}" : "a reference made of letters, digits, '.', '-', '_', ':' or '/'";

    private static string? Name(string? secretReference)
    {
        var reference = secretReference?.Trim();
        // The suffix is reserved: a reference ending in it would read another entry's origin as a secret.
        if (string.IsNullOrEmpty(reference)
            || reference.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or ':' or '/')))
            return null;
        var name = new string(reference.Select(static c => char.IsAsciiLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_').ToArray());
        return name.EndsWith(OriginSuffix, StringComparison.Ordinal) ? null : Prefix + name;
    }
}

/// <summary>Turns a connection's secret into the one request header its manifest declares.</summary>
internal static class ProviderIntegrationRequestCredential
{
    /// <summary>
    /// The header to add, or why none is sent. No header and no reason means the manifest declares
    /// no authentication. A header the manifest already sets is left as it is.
    /// </summary>
    public static (KeyValuePair<string, string>? Header, string? NotSentReason) Resolve(
        ProviderIntegrationAuthConfigDto auth, string credentialSecretRef, string approvedBaseUri, IProviderIntegrationSecretSource secrets)
    {
        if (auth.Type is ProviderIntegrationAuthTypeDto.None)
            return (null, null);
        if (auth.Type is ProviderIntegrationAuthTypeDto.OAuth2 or ProviderIntegrationAuthTypeDto.ClientCredentials or ProviderIntegrationAuthTypeDto.Certificate)
            return (null, $"{auth.Type} sign-in is not performed for REST integrations.");

        var secret = secrets.Read(credentialSecretRef);
        if (secret is null)
            return (null, $"No secret is configured for this connection. The host needs {secrets.Describe(credentialSecretRef)}.");
        if (!Uri.TryCreate(approvedBaseUri, UriKind.Absolute, out var target)
            || Uri.Compare(target, secret.AllowedOrigin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
            return (null, "The connection's secret is released for a different address than this manifest calls.");
        if (secret.Value.Any(char.IsControl))
            return (null, "The connection's secret contains characters that cannot be sent in a header.");

        return auth.Type switch
        {
            ProviderIntegrationAuthTypeDto.BearerToken => (new("Authorization", "Bearer " + secret.Value), null),
            // The secret is "user:password", as the Basic scheme defines it.
            ProviderIntegrationAuthTypeDto.Basic => (new("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(secret.Value))), null),
            ProviderIntegrationAuthTypeDto.ApiKey or ProviderIntegrationAuthTypeDto.CustomHeader
                when auth.Metadata.TryGetValue("headerName", out var name) && IsHeaderName(name) => (new(name.Trim(), secret.Value), null),
            _ => (null, "The manifest does not name the header that carries the key. Set auth metadata 'headerName'.")
        };
    }

    private static bool IsHeaderName(string? name)
        => name?.Trim() is { Length: > 0 } trimmed
            && trimmed.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && trimmed.ToLowerInvariant() is not ("host" or "cookie" or "content-length" or "content-type" or "transfer-encoding" or "connection");
}
