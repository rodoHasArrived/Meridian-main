using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.ProviderSdk;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ProviderConnectionLifecycleService
{
    private const string MissingCredentialsError = "Provider credentials are missing or incomplete.";

    /// <summary>
    /// Contacts the vendor for certification with this lifecycle's bound connection credentials.
    /// Only a vendor-confirmed check is <see cref="ProviderVerificationOutcome.Verified"/>; a provider
    /// without a connection-scoped verifier is Unverified, never assumed to pass.
    /// </summary>
    public async Task<ProviderConnectionTestResult> VerifyForCertificationAsync(string providerId, CancellationToken ct = default)
    {
        if (_ownershipScope is null)
            throw new InvalidOperationException("Certification verification requires a lifecycle bound to one retained connection.");

        var now = DateTimeOffset.UtcNow;
        if (providerId is "tiingo" or "polygon" or "openfigi")
        {
            // Pin the credential generation before the vendor call and publish the outcome only
            // against it, so a key rotated or deleted while the probe is in flight is never certified.
            var probed = await _credentialStore.ReadForProviderAsync(providerId, ct).ConfigureAwait(false);
            var probe = await ProbeTemplateDataProviderAsync(providerId, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(probed?.CredentialGeneration))
                return ProviderConnectionTestResult.Failed([probe.CanSave ? MissingCredentialsError : probe.Detail], now);
            try
            {
                await _credentialStore.RecordVerificationAsync(new ProviderCredentialVerificationUpdate(
                    providerId, probe.CanSave, probe.CanSave ? null : probe.Detail, null, now, "provider-certification")
                { ExpectedCredentialGeneration = probed.CredentialGeneration }, ct).ConfigureAwait(false);
            }
            catch (ProviderCredentialConflictException)
            {
                return ProviderConnectionTestResult.Failed(
                    ["Provider credentials changed during verification. Certify the current connection again."], now);
            }

            return probe.CanSave
                ? ProviderConnectionTestResult.Verified([probe.Detail], now)
                : ProviderConnectionTestResult.Failed([probe.Detail], now);
        }

        var result = await VerifyAsync(providerId, ct, "provider-certification").ConfigureAwait(false);
        var checks = new[] { result.LastError }
            .Concat(result.Warnings ?? [])
            .Where(static message => !string.IsNullOrWhiteSpace(message))
            .Select(static message => message!)
            .ToArray();
        return result.VerificationState switch
        {
            ProviderVerificationStateDto.Verified when result.Success => ProviderConnectionTestResult.Verified(
                checks.Length > 0 ? checks : ["The vendor confirmed this connection's credentials."], now),
            ProviderVerificationStateDto.Failed => ProviderConnectionTestResult.Failed(checks, now),
            ProviderVerificationStateDto.NotVerified when result.LastError == MissingCredentialsError =>
                ProviderConnectionTestResult.Failed(checks, now),
            _ => ProviderConnectionTestResult.Unverified(
                checks.Length > 0 ? checks : ["No connection-scoped vendor verification is available for this provider."], now)
        };
    }
}

/// <summary>
/// Certification verifier that binds the credential lifecycle to one retained connection and asks
/// the vendor to confirm that connection's own scoped credentials.
/// </summary>
public sealed class LifecycleProviderConnectionVerifier : IProviderConnectionVerifier
{
    private readonly ProviderConnectionLifecycleService _lifecycle;

    public LifecycleProviderConnectionVerifier(ProviderConnectionLifecycleService lifecycle)
    {
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
    }

    public bool CanVerify(ProviderConnectionConfig connection)
        => connection is { Enabled: true } &&
           !string.IsNullOrWhiteSpace(connection.TenantId) &&
           !string.IsNullOrWhiteSpace(connection.ExternalAccountId) &&
           !string.IsNullOrWhiteSpace(connection.CredentialEnvironment) &&
           ProviderCredentialCatalog.Find(connection.ProviderFamilyId) is not null;

    public async Task<ProviderConnectionTestResult> VerifyAsync(ProviderConnectionConfig connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var providerId = ProviderCredentialCatalog.NormalizeProviderId(connection.ProviderFamilyId);
        try
        {
            var bound = _lifecycle.ForConnection(connection.ConnectionId, connection.TenantId!, providerId);
            return await bound.VerifyForCertificationAsync(providerId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
        {
            // Never echo vendor responses or credential material; ownership failures are not verifiable.
            return ProviderConnectionTestResult.Failed(
                ["The connection's credential ownership could not be established for verification."],
                DateTimeOffset.UtcNow);
        }
    }
}
