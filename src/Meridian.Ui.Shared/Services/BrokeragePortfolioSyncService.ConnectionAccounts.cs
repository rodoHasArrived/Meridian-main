using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Shows an operator setting up a connection which accounts its login reaches, including those the
/// connection does not list yet. Account discovery elsewhere hides unlisted accounts; this read exists
/// so they can be chosen. It saves nothing but the outcome of the read.
/// </summary>
public sealed partial class BrokeragePortfolioSyncService
{
    private sealed record AccountRead(ProviderConnectionAccountDiscoveryStatus Status, string Detail,
        IReadOnlyList<BrokerageExternalAccountDto>? Rows = null);

    /// <summary>
    /// Reads the accounts one connection's login reaches. Null when the tenant owns no such connection.
    /// The caller must have authorized the operator to administer the tenant's connections.
    /// </summary>
    public async Task<ProviderConnectionAccountDiscoveryDto?> DiscoverConnectionAccountsAsync(
        string connectionId, string tenantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (OwnedConnection(connectionId, tenantId) is not { } connection)
            return null;

        var read = await ReadConnectionAccountsAsync(connection, tenantId, ct).ConfigureAwait(false);
        return new(connection.ConnectionId, read.Status, read.Detail, _timeProvider.GetUtcNow(), DescribeAccounts(connection, read.Rows));
    }

    private ProviderConnectionConfig? OwnedConnection(string connectionId, string tenantId)
    {
        var config = (_services.GetService<CoreConfigStore>() ?? _services.GetService<ConfigStore>()?.CoreStore)?.LoadRequired();
        var matches = (config?.ProviderConnections?.Connections ?? [])
            .Where(candidate => string.Equals(candidate.ConnectionId, connectionId.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches is [{ } only] && string.Equals(only.TenantId, tenantId, StringComparison.Ordinal) ? only : null;
    }

    private async Task<AccountRead> ReadConnectionAccountsAsync(ProviderConnectionConfig connection, string tenantId, CancellationToken ct)
    {
        const ProviderConnectionAccountDiscoveryStatus notReadable = ProviderConnectionAccountDiscoveryStatus.NotReadable;
        var providerId = ProviderCredentialCatalog.NormalizeProviderId(connection.ProviderFamilyId);
        var opensLogins = _services.GetService<IConnectionBrokerageSyncSource>()?.Supports(providerId) == true;
        if (!opensLogins && !_catalogs.ContainsKey(providerId))
            return new(notReadable, "This host cannot list accounts for this provider, and accounts cannot be typed in here. The operator guide says how to save the list without the browser.");
        if (!TryResolveBrokerRuntime(providerId, tenantId, out var runtime, connection.ConnectionId))
            return new(notReadable, "This host may not read this connection. It must be enabled, set up for a brokerage account, "
                + "and, when it is the host's runtime credential, already applied to the running host.");
        // The shared adapter answers for whichever connection the host selected, never for another one.
        if (!string.Equals(runtime.ConnectionId, connection.ConnectionId, StringComparison.Ordinal))
            return new(notReadable, "This host signs in to this provider once, and not with this connection. "
                + "Bind the connection as the host runtime credential, restart the host, then try again.");

        await using var ownLogin = runtime.OwnLogin is { } own
            ? await OpenOwnLoginAsync(providerId, own, ct).ConfigureAwait(false)
            : null;
        if ((runtime.OwnLogin is null ? _catalogs.GetValueOrDefault(providerId) : ownLogin?.Catalog) is not { } catalog)
            return new(notReadable, "This connection has no complete saved credentials for its account and environment. Save them, then try again.");

        var read = await ReadAccountsAsync(catalog, providerId, connection, tenantId, runtime, ct).ConfigureAwait(false);
        if (read.Status is not notReadable)
        {
            await RecordDiscoveryOutcomeAsync(runtime, tenantId, ownLogin, read.Status switch
            {
                ProviderConnectionAccountDiscoveryStatus.Found => BrokerageDiscoveryStatusDto.Success,
                ProviderConnectionAccountDiscoveryStatus.NoAccounts => BrokerageDiscoveryStatusDto.NoVisibleAccounts,
                ProviderConnectionAccountDiscoveryStatus.Unavailable => BrokerageDiscoveryStatusDto.Unavailable,
                _ => BrokerageDiscoveryStatusDto.InvalidResponse
            }, ct).ConfigureAwait(false);
        }

        return read;
    }

    private async Task<AccountRead> ReadAccountsAsync(IBrokerageAccountCatalog catalog, string providerId,
        ProviderConnectionConfig connection, string tenantId, BrokerRuntimeScope runtime, CancellationToken ct)
    {
        IReadOnlyList<BrokerageExternalAccountDto>? rows;
        try
        {
            rows = await catalog.GetAccountsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogProviderFailure("Connection account discovery", providerId, ex);
            return new(ProviderConnectionAccountDiscoveryStatus.Unavailable,
                "The provider did not return its account list. Check the connection's sign-in, then try again.");
        }

        ct.ThrowIfCancellationRequested();
        if (!TryResolveBrokerRuntime(providerId, tenantId, out var current, connection.ConnectionId) || !Equals(runtime, current))
            return new(ProviderConnectionAccountDiscoveryStatus.NotReadable, "The connection changed while its accounts were being read. Try again.");
        if (rows is { Count: 0 })
            return new(ProviderConnectionAccountDiscoveryStatus.NoAccounts, "The login reported no accounts.");

        var claimed = new HashSet<string>(StringComparer.Ordinal);
        if (rows is null || rows.Any(row => row is null
            || !string.Equals(row.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.AccountId) || row.AccountId != row.AccountId.Trim()
            || runtime.Environment is not null && !string.Equals(runtime.Environment,
                row.Metadata?.GetValueOrDefault("environment"), StringComparison.OrdinalIgnoreCase)
            // Two rows claiming one identifier leave no way to say which account it names.
            || AccountIds(row).Any(id => !claimed.Add(id))))
            return new(ProviderConnectionAccountDiscoveryStatus.InvalidResponse,
                "The provider's account list could not be matched to this connection's provider and environment, so it was not used.");
        // A login that does not reach the connection's own account is another login. Its accounts are not offered.
        if (!claimed.Contains(connection.ExternalAccountId!))
            return new(ProviderConnectionAccountDiscoveryStatus.DifferentLogin,
                "This login does not reach the account the connection was created for, so its accounts are not shown. Check which login the credentials belong to.");
        return new(ProviderConnectionAccountDiscoveryStatus.Found,
            rows.Count == 1 ? "The login reaches 1 account." : $"The login reaches {rows.Count} accounts.", rows);
    }

    // The account's identifier and any other the provider gives the same account.
    private static HashSet<string> AccountIds(BrokerageExternalAccountDto row)
        => [row.AccountId, .. (row.Metadata?.GetValueOrDefault(BrokerageExternalAccountMetadata.AccountIdAliases) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    // Listed accounts keep their retained order and identifier, which may be an alias of the reported one.
    private static ProviderConnectionDiscoveredAccountDto[] DescribeAccounts(
        ProviderConnectionConfig connection, IReadOnlyList<BrokerageExternalAccountDto>? rows)
    {
        var listed = ProviderConnectionAccounts.Of(connection);
        var reported = (rows ?? []).Select(static row => (Row: row, Ids: AccountIds(row))).ToArray();
        return
        [
            .. listed.Select(account =>
            {
                var row = reported.FirstOrDefault(candidate => candidate.Ids.Contains(account.ExternalAccountId)).Row;
                return new ProviderConnectionDiscoveredAccountDto(account.ExternalAccountId, account.DisplayName,
                    string.Equals(account.ExternalAccountId, connection.ExternalAccountId, StringComparison.Ordinal),
                    Listed: true, account.Enabled, rows is null ? null : row is not null, row?.Status, row?.Currency);
            }),
            .. reported.Where(candidate => !listed.Any(account => candidate.Ids.Contains(account.ExternalAccountId)))
                .Select(static candidate => new ProviderConnectionDiscoveredAccountDto(candidate.Row.AccountId,
                    ProviderConnectionAccounts.LabelOrNull(candidate.Row.DisplayName),
                    IsConnectionAccount: false, Listed: false, Enabled: false, Reported: true, candidate.Row.Status, candidate.Row.Currency))
                .OrderBy(static account => account.ExternalAccountId, StringComparer.Ordinal)
        ];
    }
}
