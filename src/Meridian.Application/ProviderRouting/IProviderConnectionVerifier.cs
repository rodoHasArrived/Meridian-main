using Meridian.Core.Config;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Verifies one retained provider connection against the vendor using that connection's own
/// scoped credentials. Certification prefers a verifier over the provider family's test, because a
/// family test runs against a process-wide provider instance and cannot prove a connection.
/// </summary>
public interface IProviderConnectionVerifier
{
    /// <summary>True when this verifier can contact the vendor for <paramref name="connection"/>.</summary>
    bool CanVerify(ProviderConnectionConfig connection);

    /// <summary>
    /// Contacts the vendor with the connection's credentials. Returns
    /// <see cref="ProviderVerificationOutcome.Verified"/> only when the vendor confirmed them.
    /// </summary>
    Task<ProviderConnectionTestResult> VerifyAsync(ProviderConnectionConfig connection, CancellationToken ct = default);
}
