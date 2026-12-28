using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Configuration;
using Meridian.DataIntegration.Credentials;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ProviderConnectionLifecycleService
{
    // Verification checks account identity only. It neither imports positions nor proves trading rights.
    private async Task<ProviderCredentialVerificationResultDto> VerifySnapshotAccountAsync(
        ProviderCredentialCatalogEntry descriptor, string? actor, CancellationToken ct)
    {
        var provider = descriptor.ProviderId;
        ProviderCredentialVerificationResultDto Unavailable(string reason) =>
            new(provider, false, ProviderVerificationStateDto.NotVerified, ProviderContinuityHealthDto.Blocked,
                null, reason, null, [reason]);

        if (_ownershipScope is not { } scope || _accountReaders?.Supports(provider) != true)
            return Unavailable("Select an owned brokerage connection on a host with an account reader.");

        string? generation = null;
        bool verified;
        try
        {
            await using var login = await _accountReaders.OpenAsync(provider, scope, ct).ConfigureAwait(false);
            if (login is null)
                return Unavailable("Check the account assignment and save all required connection fields.");
            generation = login.CredentialGeneration;
            var accounts = await login.Catalog.GetAccountsAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            verified = accounts.Count(row => row.ProviderId == provider && row.AccountId == scope.ExternalAccountId
                && row.Metadata?.GetValueOrDefault("environment") == scope.Environment) == 1;
            var current = _configStore.CoreStore.LoadRequired();
            if (ConnectionBrokerageSyncRules.RequireScope(current, provider, scope.ConnectionId, scope.TenantId) != scope
                || (provider == "ibkr-web" && current.IBClientPortal?.AccountSyncBinding?.SelectionId != generation))
                return CredentialChangedVerificationResult(provider);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Do not expose provider payloads, identifiers, token fragments or account URLs.
            verified = false;
        }

        ct.ThrowIfCancellationRequested();
        var error = verified ? null : provider == "ibkr-web"
            ? "Check the host assignment, trusted gateway certificate and local Client Portal sign-in."
            : "Check the selected account and replace the access token if it expired.";
        var now = DateTimeOffset.UtcNow;
        if (descriptor.RequiresCredentials && !string.IsNullOrWhiteSpace(generation))
        {
            try
            {
                await _credentialStore.RecordVerificationAsync(new ProviderCredentialVerificationUpdate(
                    provider, verified, error, verified ? scope.ExternalAccountId : null, now,
                    actor ?? "provider-connection-lifecycle")
                { ExpectedCredentialGeneration = generation }, ct).ConfigureAwait(false);
            }
            catch (ProviderCredentialConflictException)
            {
                return CredentialChangedVerificationResult(provider);
            }
        }

        return new(provider, verified, verified ? ProviderVerificationStateDto.Verified : ProviderVerificationStateDto.Failed,
            verified ? ProviderContinuityHealthDto.Healthy : ProviderContinuityHealthDto.Blocked,
            verified ? now : null, error, verified ? scope.ExternalAccountId : null,
            [error ?? "The account identity was verified for portfolio comparison only."]);
    }
}
