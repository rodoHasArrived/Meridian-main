using Meridian.Contracts.Configuration;
using Meridian.DataIntegration.Credentials;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ProviderConnectionLifecycleService
{
    /// <summary>
    /// Asks the provider which account the submitted credentials belong to, so setup can offer the account
    /// number instead of asking for it. The credentials are used for this one read-only request. No
    /// saved credential is read, so no connection has to be named or owned.
    /// </summary>
    public async Task<ProviderAccountLookupResultDto> LookUpAccountAsync(
        ProviderAccountLookupRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var descriptor = RequireDescriptor(request.ProviderId ?? string.Empty);
        var environment = descriptor.NormalizeEnvironment(request.Environment);
        ProviderAccountLookupResultDto Result(ProviderCredentialDraftStatusDto status, string message, string? account = null)
            => new(descriptor.ProviderId, status, message, environment, account);

        if (descriptor.ProviderId != "alpaca")
            return Result(ProviderCredentialDraftStatusDto.Unavailable,
                $"Meridian cannot look up {descriptor.DisplayName} accounts from credentials. Enter the account number.");

        IReadOnlyDictionary<string, string> credentials;
        try
        {
            credentials = NormalizeCredentialFields(descriptor, request.Credentials ?? new Dictionary<string, string?>())
                .Where(static field => !string.IsNullOrWhiteSpace(field.Value))
                .ToDictionary(static field => field.Key, static field => field.Value!.Trim(), StringComparer.OrdinalIgnoreCase);
        }
        catch (ProviderCredentialValidationException)
        {
            return Result(ProviderCredentialDraftStatusDto.Rejected, "The request contains unsupported credential fields.");
        }

        string? found = null;
        var outcome = await new ProviderCredentialProbe(_httpClientFactory)
            .VerifyAsync(descriptor.ProviderId, credentials, environment, retainedAccountId: null, ct, account => found = account)
            .ConfigureAwait(false);
        return outcome.Status is ProviderCredentialDraftStatusDto.Verified && found is not null
            ? Result(outcome.Status, $"These credentials belong to {descriptor.DisplayName} {environment} account {found}.", found)
            : Result(outcome.Status, outcome.Message);
    }
}
