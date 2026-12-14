using System.Text.Json;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Meridian.Contracts.Text.TextPrimitives;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    private sealed record BrokerRuntimeScope(string? ConnectionId, string? ExternalAccountId, string? Environment,
        string? SelectionId = null);

    private string? AdapterEnvironment(string providerId)
        => (_portfolioAdapters.GetValueOrDefault(providerId) as IBrokerageSyncEnvironment)?.SyncEnvironment
            ?? (_activityAdapters.GetValueOrDefault(providerId) as IBrokerageSyncEnvironment)?.SyncEnvironment
            ?? (_catalogs.GetValueOrDefault(providerId) as IBrokerageSyncEnvironment)?.SyncEnvironment;

    // Runtime selection is a constraint on the registered adapter. It never selects new
    // credentials, grants access or guesses the environment from an account number.
    private bool TryResolveBrokerRuntime(string providerId, string? tenantId, out BrokerRuntimeScope scope)
    {
        scope = new(null, null, null);
        try
        {
            var environments = new object?[]
            {
                _catalogs.GetValueOrDefault(providerId), _portfolioAdapters.GetValueOrDefault(providerId),
                _activityAdapters.GetValueOrDefault(providerId)
            }.OfType<IBrokerageSyncEnvironment>().Select(adapter => adapter.SyncEnvironment)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (environments.Length > 1 || environments.Any(string.IsNullOrWhiteSpace))
                return false;
            scope = new(null, null, environments.SingleOrDefault());
            var config = _services.GetService<CoreConfigStore>() ?? _services.GetService<ConfigStore>()?.CoreStore;
            if (config is null || ProviderCredentialCatalog.Find(providerId) is null)
                return true;

            var current = config.LoadRequired();
            var selected = ProviderRuntimeCredentialService.ResolveScope(current, providerId);
            if (selected is null)
                return true;
            if (selected.TenantId != tenantId || selected.Environment != scope.Environment)
                return false;
            var runtime = _services.GetService<ProviderRuntimeCredentialService>();
            if (runtime?.GetApplicationStatus(providerId, selected.ConnectionId, selected.TenantId)
                is not { IsBound: true, PendingRestart: false })
                return false;
            var binding = current.ProviderConnections!.RuntimeCredentials!.Single(item =>
                item.ConnectionId == selected.ConnectionId && item.TenantId == selected.TenantId);
            scope = new(selected.ConnectionId, selected.ExternalAccountId, selected.Environment, binding.SelectionId);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or TimeoutException)
        {
            LogProviderFailure("Brokerage scope verification", providerId, ex);
            return false;
        }
    }

    private static bool SameProvider(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool SameLink(WorkstationBrokerageAccountLinkDto left, WorkstationBrokerageAccountLinkDto right)
        => left.FundAccountId == right.FundAccountId && SameProvider(left.ProviderId, right.ProviderId)
            && left.ExternalAccountId == right.ExternalAccountId && left.ConnectionId == right.ConnectionId
            && left.Environment == right.Environment && left.LinkId == right.LinkId;

    private static bool HistoryMatches(BrokerageActivityHistory history, WorkstationBrokerageAccountLinkDto link)
        => history.FundAccountId == link.FundAccountId && SameProvider(history.ProviderId, link.ProviderId)
            && history.ExternalAccountId == link.ExternalAccountId && history.ConnectionId == link.ConnectionId
            && history.Environment == link.Environment && history.LinkId == link.LinkId;

    private static bool ConsistentProjection(Guid fundAccountId, FundAccountBrokerageSyncActivityDto projection)
        => projection.FundAccountId == fundAccountId && projection.Link is { } link
            && link.FundAccountId == fundAccountId && !string.IsNullOrWhiteSpace(link.ExternalAccountId)
            && projection.Status is { } status && status.FundAccountId == fundAccountId
            && SameProvider(status.ProviderId, link.ProviderId) && status.ExternalAccountId == link.ExternalAccountId
            && status.Environment == link.Environment && status.LinkId == link.LinkId
            && (projection.AccountState is not { } state || (state.FundAccountId == fundAccountId
                && SameProvider(state.ProviderId, link.ProviderId) && state.ExternalAccountId == link.ExternalAccountId
                && state.ConnectionId == link.ConnectionId && state.LinkId == link.LinkId));

    private async Task<bool> IsForActiveLinkAsync(FundAccountBrokerageSyncActivityDto projection, CancellationToken ct)
    {
        if (!ConsistentProjection(projection.FundAccountId, projection))
            return false;
        return await IsStillLinkedAsync(projection.Link, ct).ConfigureAwait(false);
    }

    private async Task<bool> IsStillLinkedAsync(WorkstationBrokerageAccountLinkDto expected, CancellationToken ct)
    {
        try
        {
            var link = await LoadLinkAsync(expected.FundAccountId, ct).ConfigureAwait(false);
            // A request-only projection has no current pointer. Losing a pointer for an explicit
            // link must never turn its old evidence into an inferred account's observations.
            return link is null
                ? expected.LinkId is null && expected.ConnectionId is null
                    && !Directory.Exists(BuildLinkHistoryDirectory(expected.FundAccountId))
                : SameLink(link, expected);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Brokerage link could not be verified. Failure type {FailureType}", ex.GetType().Name);
            return false;
        }
    }

    // Validate the source again before the durable importer can advance its checkpoint.
    private sealed class ScopedActivityReader(IBrokerageActivitySync adapter, Func<bool> current) : IBrokerageActivitySync
    {
        public string ProviderId => adapter.ProviderId;

        public async Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(string externalAccountId,
            DateTimeOffset? since = null, CancellationToken ct = default)
        {
            if (!current())
                throw new InvalidOperationException("Brokerage runtime changed before the activity read.");
            var response = await adapter.GetActivitySnapshotAsync(externalAccountId, since, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!current())
                throw new InvalidOperationException("Brokerage runtime changed during the activity read.");
            return response;
        }
    }

    private string ActivityInbox(WorkstationBrokerageAccountLinkDto link)
    {
        var root = Path.Combine(_options.RootDirectory, "activity-inbox");
        // Never resume an old provider/account-only cursor under an explicit or environment-bound link.
        return link.LinkId is null && link.Environment is null && link.ConnectionId is null
            ? root
            : Path.Combine(root, link.FundAccountId.ToString("N"), LinkScopeKey(link));
    }

    private static string LinkScopeKey(WorkstationBrokerageAccountLinkDto link)
        => link.LinkId?.ToString("N") ?? Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(
            JsonSerializer.Serialize(new[] { link.ConnectionId, link.Environment }));

    private static string BalanceSource(WorkstationBrokerageAccountLinkDto link)
    {
        var key = link.LinkId is null && link.Environment is null && link.ConnectionId is null ? "" : $":{LinkScopeKey(link)}";
        return $"{BrokerageBalanceSourcePrefix}{link.ProviderId}{key}{DisjointBalanceSourceSuffix}";
    }

    private async Task<bool> HasUnscopedBrokerBalancesAsync(Guid fundAccountId,
        IReadOnlyList<AccountBalanceSnapshotDto> timeline, CancellationToken ct)
    {
        var link = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false)
            ?? (await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false))?.Link;
        if (link is null)
            return File.Exists(BuildProjectionPath(fundAccountId)) || Directory.Exists(BuildLinkHistoryDirectory(fundAccountId))
                || timeline.Any(row => row.Source?.StartsWith(BrokerageBalanceSourcePrefix, StringComparison.OrdinalIgnoreCase) == true);

        var expected = BalanceSource(link);
        var legacy = BrokerageBalanceSourcePrefix + link.ProviderId;
        bool? allowLegacy = null;
        foreach (var row in timeline)
        {
            ct.ThrowIfCancellationRequested();
            if (row.AccountId != fundAccountId)
                return true;
            if (row.Source?.StartsWith(BrokerageBalanceSourcePrefix, StringComparison.OrdinalIgnoreCase) != true)
                continue;
            // Legacy account-only snapshots predate external references. No supersession or
            // connection/environment boundary can be crossed for this compatibility path.
            if (link.LinkId is null && link.ConnectionId is null && link.Environment is null
                && row.ExternalReference is null && (row.Source == legacy || row.Source == BrokerageBalanceSourcePrefix + DisjointBalanceSourceSuffix))
                continue;
            if (row.ExternalReference != link.ExternalAccountId)
                return true;
            if (row.Source == expected)
                continue;
            // A legacy unbound timeline remains comparable only before any supersession.
            allowLegacy ??= link.ConnectionId is null && link.Environment is null &&
                (await LoadLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false)).Count <= 1;
            if (!allowLegacy.Value || (row.Source != legacy && row.Source != legacy + DisjointBalanceSourceSuffix))
                return true;
        }
        return false;
    }

    private static bool MatchesRequest(WorkstationBrokerageAccountLinkDto link, WorkstationBrokerageSyncRunRequestDto request)
        => (NormalizeOptional(request.ProviderId) is not { } provider || SameProvider(provider, link.ProviderId))
            && (NormalizeOptional(request.ExternalAccountId) is not { } account || account == link.ExternalAccountId)
            && (NormalizeOptional(request.ConnectionId) is not { } connection || connection == link.ConnectionId)
            && (NormalizeOptional(request.Environment) is not { } environment || environment == link.Environment)
            && (request.AccountKind == BrokerageAccountKindDto.Unknown || request.AccountKind == link.AccountKind);
}
