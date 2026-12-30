using System.Net;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Credentials;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reports what each account sync and discovery showed about the connection whose login it used.
/// Only reads that reached the broker, or could not because the login itself is unusable, count. A
/// refusal over scope, a changed link, a caller's cancellation or a fault in this host's own activity
/// files says nothing about the connection. A sync is recorded for the account it read, and a discovery for
/// the login, which is held under the connection's own account.
/// </summary>
public sealed partial class BrokeragePortfolioSyncService
{
    private Task RecordSyncOutcomeAsync(
        BrokerRuntimeScope runtime, string? tenantId, IConnectionBrokerageSync? login, AccountSyncFailureKindDto failure, CancellationToken ct)
        => RecordConnectionOutcomeAsync(runtime, tenantId, login, ProviderConnectionCheck.Sync,
            failure is AccountSyncFailureKindDto.None ? null : failure.ToString(), ct);

    private Task RecordDiscoveryOutcomeAsync(
        BrokerRuntimeScope runtime, string? tenantId, IConnectionBrokerageSync? login, BrokerageDiscoveryStatusDto status, CancellationToken ct)
        => RecordConnectionOutcomeAsync(runtime, tenantId, login, ProviderConnectionCheck.Discovery,
            status is BrokerageDiscoveryStatusDto.Success or BrokerageDiscoveryStatusDto.Partial ? null : status.ToString(), ct);

    // Health evidence is secondary: failing to retain it must not fail the read it describes.
    private async Task RecordConnectionOutcomeAsync(
        BrokerRuntimeScope runtime, string? tenantId, IConnectionBrokerageSync? login,
        ProviderConnectionCheck check, string? failureKind, CancellationToken ct)
    {
        if (runtime is not { ConnectionId: { } connectionId, ExternalAccountId: { } accountId, Environment: { } environment }
            || string.IsNullOrWhiteSpace(tenantId)
            || _services.GetService<ProviderConnectionOutcomeStore>() is not { } outcomes)
            return;

        try
        {
            await outcomes.RecordAsync(new ProviderCredentialScope(tenantId, connectionId, accountId, environment),
                new ProviderConnectionOutcome(check, failureKind is null, _timeProvider.GetUtcNow(), failureKind)
                { CredentialGeneration = login?.CredentialGeneration }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogProviderFailure("Connection outcome record", connectionId, ex);
        }
    }

    private static AccountSyncFailureKindDto ClassifyConnectionFailure(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => AccountSyncFailureKindDto.Unauthorized,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => AccountSyncFailureKindDto.RateLimited,
        HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError } => AccountSyncFailureKindDto.ProviderUnavailable,
        TimeoutException or OperationCanceledException => AccountSyncFailureKindDto.Timeout,
        InvalidDataException or MinorUnitPortfolioException => AccountSyncFailureKindDto.ValidationFailed,
        _ => ClassifyFailureKind(exception.Message, [])
    };
}
