using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    public async Task<IReadOnlyList<WorkstationBrokerageAccountDto>> DiscoverAccountsAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        bool includeUnlinkedAccounts = false,
        CancellationToken ct = default,
        string? tenantId = null)
        => (await DiscoverAsync(authorizeFundAccounts, includeUnlinkedAccounts, tenantId, ct).ConfigureAwait(false)).Accounts;

    /// <summary>Read only the catalogs for the caller's authorized links, even for administrators.</summary>
    public Task<BrokerageAccountDiscoveryDto> DiscoverAccountDiagnosticsAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        string? tenantId = null,
        CancellationToken ct = default)
        => DiscoverAsync(authorizeFundAccounts, false, tenantId, ct);

    private async Task<BrokerageAccountDiscoveryDto> DiscoverAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        bool includeUnlinkedAccounts,
        string? tenantId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authorizeFundAccounts);
        ct.ThrowIfCancellationRequested();
        var scope = includeUnlinkedAccounts
            ? new DiscoveryScope()
            : await ResolveDiscoveryScopeAsync(authorizeFundAccounts, ct).ConfigureAwait(false);
        IEnumerable<string> providers = includeUnlinkedAccounts ? _catalogs.Keys : scope.Links.Keys;
        var outcomes = new List<BrokerageCatalogOutcomeDto>();
        var accounts = new List<WorkstationBrokerageAccountDto>();
        foreach (var providerId in providers.Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            scope.Links.TryGetValue(providerId, out var links);
            var before = accounts.Count;
            var status = await ReadCatalogAsync(providerId, links, tenantId, accounts, ct).ConfigureAwait(false);
            outcomes.Add(new(providerId, status, accounts.Count - before,
                _portfolioAdapters.ContainsKey(providerId), _activityAdapters.ContainsKey(providerId)));
        }

        ct.ThrowIfCancellationRequested();
        return new BrokerageAccountDiscoveryDto(
            accounts.OrderBy(static account => account.ProviderId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static account => account.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            outcomes, scope.UnverifiedLinks, scope.UnverifiedLinks == 0 &&
                outcomes.All(static outcome => outcome.Status == BrokerageDiscoveryStatusDto.Success));
    }

    private async Task<BrokerageDiscoveryStatusDto> ReadCatalogAsync(
        string providerId,
        List<WorkstationBrokerageAccountLinkDto>? links,
        string? tenantId,
        List<WorkstationBrokerageAccountDto> accounts,
        CancellationToken ct)
    {
        if (!_catalogs.TryGetValue(providerId, out var catalog))
            return BrokerageDiscoveryStatusDto.NotRegistered;
        if (!TryResolveBrokerRuntime(providerId, tenantId, out var runtime))
            return BrokerageDiscoveryStatusDto.Unavailable;

        // A null set is reserved for the existing administrator-only unlinked account list.
        // Empty scoped results must never fall back to that path.
        var eligible = links?.Where(link =>
            string.Equals(link.ConnectionId, runtime.ConnectionId, StringComparison.Ordinal)
            && link.Environment == runtime.Environment
            && (runtime.ExternalAccountId is null || string.Equals(link.ExternalAccountId, runtime.ExternalAccountId, StringComparison.Ordinal)))
            .ToArray();
        if (eligible is { Length: 0 })
            return BrokerageDiscoveryStatusDto.Unavailable;
        var expected = eligible?.Select(static link => link.ExternalAccountId).ToHashSet(StringComparer.Ordinal);
        try
        {
            var rows = await catalog.GetAccountsAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!TryResolveBrokerRuntime(providerId, tenantId, out var current) || !Equals(runtime, current))
                return BrokerageDiscoveryStatusDto.Unavailable;
            if (rows is null)
                return BrokerageDiscoveryStatusDto.InvalidResponse;
            // An operator can replace a link while a provider is responding. Its old catalog
            // must not be returned as evidence for the link now visible to the caller.
            foreach (var link in eligible ?? [])
            {
                var active = await ResolveLinkAsync(link.FundAccountId, request: null, ct).ConfigureAwait(false);
                if (active is null || !SameLink(active, link))
                    return BrokerageDiscoveryStatusDto.Unavailable;
            }

            // Admit a provider atomically. Two rows claiming the same authorized identity (including
            // an alias) must never choose the winner by response order or expose both accounts.
            var visible = new List<WorkstationBrokerageAccountDto>();
            var visibleIds = new HashSet<string>(StringComparer.Ordinal);
            var hiddenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (row is null)
                    return BrokerageDiscoveryStatusDto.InvalidResponse;
                var ids = new HashSet<string>(StringComparer.Ordinal) { row.AccountId };
                if (row.Metadata?.TryGetValue(BrokerageExternalAccountMetadata.AccountIdAliases, out var aliases) == true
                    && !string.IsNullOrWhiteSpace(aliases))
                {
                    ids.UnionWith(aliases.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
                if (expected is not null && !expected.Overlaps(ids))
                {
                    // A hidden row sharing an identifier with a visible alias makes that alias
                    // ambiguous, irrespective of which row occurred first.
                    if (visibleIds.Overlaps(ids))
                        return BrokerageDiscoveryStatusDto.InvalidResponse;
                    hiddenIds.UnionWith(ids);
                    continue;
                }

                if (!string.Equals(row.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(row.AccountId)
                    || row.AccountId != row.AccountId.Trim()
                    || (runtime.ExternalAccountId is not null && !string.Equals(runtime.ExternalAccountId, row.AccountId, StringComparison.Ordinal))
                    || (runtime.Environment is not null && (row.Metadata is null
                        || !row.Metadata.TryGetValue("environment", out var environment)
                        || !string.Equals(runtime.Environment, environment, StringComparison.OrdinalIgnoreCase)))
                    || visibleIds.Overlaps(ids) || hiddenIds.Overlaps(ids))
                    return BrokerageDiscoveryStatusDto.InvalidResponse;

                visibleIds.UnionWith(ids);
                visible.Add(new(row.ProviderId, row.AccountId, row.DisplayName, row.Status, row.Currency, row.RetrievedAt,
                    InferAccountKind(row.Metadata, row.DisplayName)));
            }

            if (visible.Count == 0)
                return BrokerageDiscoveryStatusDto.NoVisibleAccounts;
            accounts.AddRange(visible);
            return eligible?.Length != links?.Count || (expected is not null && !expected.IsSubsetOf(visibleIds))
                ? BrokerageDiscoveryStatusDto.Partial
                : BrokerageDiscoveryStatusDto.Success;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogProviderFailure("Brokerage account discovery", providerId, ex);
            return BrokerageDiscoveryStatusDto.Unavailable;
        }
    }

    private sealed class DiscoveryScope
    {
        public Dictionary<string, List<WorkstationBrokerageAccountLinkDto>> Links { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int UnverifiedLinks { get; set; }
    }

    private async Task<DiscoveryScope> ResolveDiscoveryScopeAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        CancellationToken ct)
    {
        // Candidates are the fund accounts themselves as well as the persisted link files, because a
        // link need not be persisted to exist: ResolveLinkAsync falls back to the account's Institution
        // (or the configured default provider) with its SubAccountNumber, PortfolioId or AccountCode.
        // Enumerating links/*.json alone made discovery disagree with the status and sync routes, which
        // treat such an account as linked -- an authorized caller saw no matching account at all.
        var candidateIds = new HashSet<Guid>();
        foreach (var account in await ListFundAccountsAsync(ct).ConfigureAwait(false))
        {
            candidateIds.Add(account.AccountId);
        }

        // Kept as a separate source so a link file whose fund account the store no longer lists still
        // resolves exactly as it did before.
        var linkRoot = Path.Combine(_options.RootDirectory, "links");
        if (Directory.Exists(linkRoot))
        {
            foreach (var fileName in Directory
                .EnumerateFiles(linkRoot, "*.json", SearchOption.TopDirectoryOnly)
                .Select(static path => Path.GetFileNameWithoutExtension(path)))
            {
                if (Guid.TryParseExact(fileName, "N", out var linkedId))
                {
                    candidateIds.Add(linkedId);
                }
            }
        }

        if (candidateIds.Count == 0)
        {
            return new DiscoveryScope();
        }

        var authorizedIds = await authorizeFundAccounts(candidateIds.ToArray(), ct).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(authorizedIds);
        var scope = new DiscoveryScope();
        foreach (var fundAccountId in candidateIds)
        {
            ct.ThrowIfCancellationRequested();
            if (!authorizedIds.Contains(fundAccountId))
            {
                continue;
            }

            WorkstationBrokerageAccountLinkDto? link;
            try
            {
                // The same resolver the status and sync routes use, so discovery and per-account
                // resolution agree by construction rather than by two rules kept in step by hand.
                link = await ResolveLinkAsync(fundAccountId, request: null, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Skipping unreadable brokerage link; failure type {FailureType}", ex.GetType().Name);
                scope.UnverifiedLinks++;
                continue;
            }

            if (link is null)
            {
                if (Directory.Exists(BuildLinkHistoryDirectory(fundAccountId)))
                    scope.UnverifiedLinks++;
                continue;
            }
            var providerId = NormalizeProviderId(link.ProviderId);
            if (link.FundAccountId != fundAccountId || providerId is null ||
                string.IsNullOrWhiteSpace(link.ExternalAccountId) || link.ExternalAccountId != link.ExternalAccountId.Trim())
            {
                scope.UnverifiedLinks++;
                continue;
            }

            if (!scope.Links.TryGetValue(providerId, out var links))
            {
                links = [];
                scope.Links.Add(providerId, links);
            }
            links.Add(link);
        }

        return scope;
    }
}
