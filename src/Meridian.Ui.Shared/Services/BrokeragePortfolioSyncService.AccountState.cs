using System.Text.Json;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    public async Task<WorkstationBrokerageSyncStatusDto> GetStatusAsync(Guid fundAccountId, CancellationToken ct = default,
        string? tenantId = null, string? companyId = null)
    {
        var projection = await LoadProjectionAsync(fundAccountId, ct, tenantId, companyId).ConfigureAwait(false);
        if (projection is not null)
        {
            return RefreshStatus(projection.Status);
        }

        WorkstationBrokerageAccountLinkDto? link;
        try
        {
            link = await ResolveLinkAsync(fundAccountId, request: null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return UnlinkedStatus(fundAccountId, "The brokerage account link could not be verified. Inspect the retained link before retrying.");
        }
        if (link is null || !MatchesLinkOwner(link, tenantId, companyId))
        {
            return UnlinkedStatus(fundAccountId, "Fund account is not linked to a brokerage account.");
        }

        return new WorkstationBrokerageSyncStatusDto(
            FundAccountId: fundAccountId,
            ProviderId: link.ProviderId,
            ExternalAccountId: link.ExternalAccountId,
            Health: WorkstationBrokerageSyncHealth.Stale,
            IsLinked: true,
            IsStale: true,
            LastAttemptedSyncAt: null,
            LastSuccessfulSyncAt: null,
            LastError: null,
            PositionCount: 0,
            OpenOrderCount: 0,
            FillCount: 0,
            CashTransactionCount: 0,
            SecurityMissingCount: 0,
            Warnings: ["Brokerage account is linked, but no sync has been run."],
            AccountKind: link.AccountKind)
        { Environment = link.Environment, LinkId = link.LinkId };
    }

    private WorkstationBrokerageSyncStatusDto RefreshStatus(WorkstationBrokerageSyncStatusDto status)
    {
        if (!status.IsLinked || status.LastSuccessfulSyncAt is null)
        {
            return status;
        }

        var age = _timeProvider.GetUtcNow() - (status.ComparisonAsOf ?? status.LastSuccessfulSyncAt.Value);
        if (age <= _options.StaleAfter)
        {
            return status;
        }

        var warnings = status.Warnings.Contains("Brokerage sync is stale.", StringComparer.OrdinalIgnoreCase)
            ? status.Warnings
            : status.Warnings.Concat(["Brokerage sync is stale."]).ToArray();

        return status with
        {
            Health = status.Health == WorkstationBrokerageSyncHealth.Failed
                ? WorkstationBrokerageSyncHealth.Failed
                : WorkstationBrokerageSyncHealth.Stale,
            IsStale = true,
            Warnings = warnings
        };
    }

    public async Task<IReadOnlyList<WorkstationBrokerageAccountDto>> DiscoverAccountsAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        bool includeUnlinkedAccounts = false,
        CancellationToken ct = default,
        string? tenantId = null,
        string? companyId = null)
        => (await DiscoverAsync(authorizeFundAccounts, includeUnlinkedAccounts, tenantId, companyId, ct).ConfigureAwait(false)).Accounts;

    /// <summary>Read only the catalogs for the caller's authorized links, even for administrators.</summary>
    public Task<BrokerageAccountDiscoveryDto> DiscoverAccountDiagnosticsAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        string? tenantId = null,
        CancellationToken ct = default,
        string? companyId = null)
        => DiscoverAsync(authorizeFundAccounts, false, tenantId, companyId, ct);

    private async Task<BrokerageAccountDiscoveryDto> DiscoverAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        bool includeUnlinkedAccounts,
        string? tenantId,
        string? companyId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authorizeFundAccounts);
        ct.ThrowIfCancellationRequested();
        var scope = includeUnlinkedAccounts
            ? new DiscoveryScope()
            : await ResolveDiscoveryScopeAsync(authorizeFundAccounts, tenantId, companyId, ct).ConfigureAwait(false);
        IEnumerable<string> providers = includeUnlinkedAccounts ? _catalogs.Keys : scope.Links.Keys;
        if (includeUnlinkedAccounts && _services.GetService<IConnectionBrokerageSyncSource>() is { } readers)
        {
            var scoped = ProviderCredentialCatalog.All.Where(entry => entry.SnapshotOnly && readers.Supports(entry.ProviderId));
            providers = providers.Union(scoped.Select(static entry => entry.ProviderId), StringComparer.OrdinalIgnoreCase);
        }
        var outcomes = new List<BrokerageCatalogOutcomeDto>();
        var accounts = new List<WorkstationBrokerageAccountDto>();
        foreach (var providerId in providers.Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (connectionId, links) in PlanCatalogReads(providerId, scope.Links.GetValueOrDefault(providerId), tenantId))
            {
                ct.ThrowIfCancellationRequested();
                var before = accounts.Count;
                var (status, readConnectionId) = await ReadCatalogAsync(providerId, connectionId, links, tenantId, accounts, ct).ConfigureAwait(false);
                outcomes.Add(new(providerId, status, accounts.Count - before,
                    connectionId is not null || _portfolioAdapters.ContainsKey(providerId),
                    connectionId is not null ? ProviderCredentialCatalog.Find(providerId)?.SnapshotOnly != true
                        : _activityAdapters.ContainsKey(providerId))
                { ConnectionId = readConnectionId });
            }
        }

        ct.ThrowIfCancellationRequested();
        return new BrokerageAccountDiscoveryDto(
            accounts.OrderBy(static account => account.ProviderId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static account => account.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static account => account.ConnectionId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            outcomes, scope.UnverifiedLinks, scope.UnverifiedLinks == 0 &&
                outcomes.All(static outcome => outcome.Status == BrokerageDiscoveryStatusDto.Success));
    }

    // One read of the shared adapter (a null connection), and one for each connection read with its
    // own login. Null links ask for every account; the tenant's own connections are then all read.
    private IReadOnlyList<(string? ConnectionId, List<WorkstationBrokerageAccountLinkDto>? Links)> PlanCatalogReads(
        string providerId, List<WorkstationBrokerageAccountLinkDto>? links, string? tenantId)
    {
        AppConfig? config;
        try
        {
            config = LoadOwnLoginConfig(providerId);
        }
        catch (Exception ex) when (IsScopeFailure(ex))
        {
            LogProviderFailure("Brokerage connection list", providerId, ex);
            config = null; // The shared read verifies the same configuration and reports the failure.
        }

        if (config is null)
            return [(null, links)];
        if (links is null)
        {
            var reads = (config.ProviderConnections?.Connections ?? [])
                .Where(connection => !ConnectionBrokerageSyncRules.IsHostSelected(config, providerId, connection.ConnectionId)
                    && MayReadOwnLogin(config, providerId, connection.ConnectionId, tenantId))
                .OrderBy(static connection => connection.ConnectionId, StringComparer.Ordinal)
                .Select(static connection => ((string?)connection.ConnectionId, (List<WorkstationBrokerageAccountLinkDto>?)null));
            return (_catalogs.ContainsKey(providerId) ? reads.Prepend((null, null)) : reads).ToArray();
        }

        return links
            .GroupBy(link => link.ConnectionId is { } id && !ConnectionBrokerageSyncRules.IsHostSelected(config, providerId, id) ? id : null)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => (group.Key, (List<WorkstationBrokerageAccountLinkDto>?)group.ToList()))
            .ToArray();
    }

    private static bool MayReadOwnLogin(AppConfig config, string providerId, string connectionId, string? tenantId)
    {
        try
        {
            ConnectionBrokerageSyncRules.RequireScope(config, providerId, connectionId, tenantId);
            return true;
        }
        catch (Exception ex) when (IsScopeFailure(ex))
        {
            return false;
        }
    }

    private async Task<(BrokerageDiscoveryStatusDto Status, string? ConnectionId)> ReadCatalogAsync(
        string providerId,
        string? connectionId,
        List<WorkstationBrokerageAccountLinkDto>? links,
        string? tenantId,
        List<WorkstationBrokerageAccountDto> accounts,
        CancellationToken ct)
    {
        if (connectionId is null && !_catalogs.ContainsKey(providerId))
            return (BrokerageDiscoveryStatusDto.NotRegistered, null);
        if (!TryResolveBrokerRuntime(providerId, tenantId, out var runtime, connectionId))
            return (BrokerageDiscoveryStatusDto.Unavailable, connectionId);
        // The connection was selected for the host after the reads were planned.
        if (connectionId is not null && runtime.OwnLogin is null)
            return (BrokerageDiscoveryStatusDto.Unavailable, connectionId);

        await using var ownLogin = runtime.OwnLogin is { } own
            ? await OpenOwnLoginAsync(providerId, own, ct).ConfigureAwait(false)
            : null;
        var catalog = runtime.OwnLogin is null ? _catalogs[providerId] : ownLogin?.Catalog;
        var status = catalog is null
            ? BrokerageDiscoveryStatusDto.Unavailable
            : await ReadCatalogAsync(catalog, ownLogin, providerId, connectionId, runtime, links, tenantId, accounts, ct).ConfigureAwait(false);
        // Unavailable also covers a changed link or scope, so the read itself records a broker failure.
        if (catalog is null || status is not BrokerageDiscoveryStatusDto.Unavailable)
            await RecordDiscoveryOutcomeAsync(runtime, tenantId, ownLogin, status, ct).ConfigureAwait(false);
        return (status, runtime.ConnectionId);
    }

    private async Task<BrokerageDiscoveryStatusDto> ReadCatalogAsync(
        IBrokerageAccountCatalog catalog,
        IConnectionBrokerageSync? login,
        string providerId,
        string? connectionId,
        BrokerRuntimeScope runtime,
        List<WorkstationBrokerageAccountLinkDto>? links,
        string? tenantId,
        List<WorkstationBrokerageAccountDto> accounts,
        CancellationToken ct)
    {

        // A null set is reserved for the existing administrator-only unlinked account list.
        // Empty scoped results must never fall back to that path.
        var listed = runtime.ListedAccounts?.Split('\n');
        if (listed is null && runtime.OwnLogin is { } ownScope && ProviderCredentialCatalog.Find(providerId) is { SnapshotOnly: true })
            listed = [ownScope.ExternalAccountId];
        var eligible = links?.Where(link =>
            string.Equals(link.ConnectionId, runtime.ConnectionId, StringComparison.Ordinal)
            && link.Environment == runtime.Environment
            && (listed?.Contains(link.ExternalAccountId, StringComparer.Ordinal)
                ?? (runtime.ExternalAccountId is null || string.Equals(link.ExternalAccountId, runtime.ExternalAccountId, StringComparison.Ordinal))))
            .ToArray();
        if (eligible is { Length: 0 })
            return BrokerageDiscoveryStatusDto.Unavailable;
        // An administrator's list of a login that reaches several accounts shows those listed and turned on.
        var expected = (eligible?.Select(static link => link.ExternalAccountId) ?? listed)?.ToHashSet(StringComparer.Ordinal);
        try
        {
            var rows = await catalog.GetAccountsAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!TryResolveBrokerRuntime(providerId, tenantId, out var current, connectionId) || !Equals(runtime, current))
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
                    // A runtime bound by a verified alias (Alpaca's UUID) names this row as well.
                    || (listed is null && runtime.ExternalAccountId is not null && !ids.Contains(runtime.ExternalAccountId))
                    || (runtime.Environment is not null && (row.Metadata is null
                        || !row.Metadata.TryGetValue("environment", out var environment)
                        || !string.Equals(runtime.Environment, environment, StringComparison.OrdinalIgnoreCase)))
                    || visibleIds.Overlaps(ids) || hiddenIds.Overlaps(ids))
                    return BrokerageDiscoveryStatusDto.InvalidResponse;

                visibleIds.UnionWith(ids);
                visible.Add(new(row.ProviderId, row.AccountId, row.DisplayName, row.Status, row.Currency, row.RetrievedAt,
                    InferAccountKind(row.Metadata, row.DisplayName))
                {
                    ConnectionId = runtime.ConnectionId,
                    Environment = runtime.Environment,
                    // The row's own name wins when the connection lists the account under both.
                    ConfiguredAccountId = listed is null ? runtime.ExternalAccountId
                        : listed.Contains(row.AccountId, StringComparer.Ordinal) ? row.AccountId
                        : listed.FirstOrDefault(name => ids.Contains(name)),
                    AccountIds = ids.Count > 1 ? ids.ToArray() : null
                });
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
            await RecordDiscoveryOutcomeAsync(runtime, tenantId, login, BrokerageDiscoveryStatusDto.Unavailable, ct).ConfigureAwait(false);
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
        string? tenantId, string? companyId, CancellationToken ct)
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
            if (!MatchesLinkOwner(link, tenantId, companyId))
                continue;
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

    /// <summary>
    /// What each linked broker last reported about its account, for the fund accounts the caller may
    /// see. Read from retained sync views; no broker is contacted. A view retained before account
    /// state was recorded, or a failed sync, yields a row whose <c>ReportedAt</c> is null.
    /// </summary>
    public async Task<IReadOnlyList<BrokerReportedAccountStateDto>> GetReportedAccountStatesAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authorizeFundAccounts);
        ct.ThrowIfCancellationRequested();

        var projectionRoot = Path.Combine(_options.RootDirectory, "projections");
        if (!Directory.Exists(projectionRoot))
            return [];

        var candidates = Directory
            .EnumerateFiles(projectionRoot, "current.json", SearchOption.AllDirectories)
            .Select(static path => (Path: path, Directory: System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path))))
            .Where(static candidate => Guid.TryParseExact(candidate.Directory, "N", out _))
            .Select(static candidate => (candidate.Path, FundAccountId: Guid.ParseExact(candidate.Directory!, "N")))
            .ToArray();
        if (candidates.Length == 0)
            return [];

        var authorized = await authorizeFundAccounts(
            candidates.Select(static candidate => candidate.FundAccountId).Distinct().ToArray(), ct).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(authorized);

        var states = new List<BrokerReportedAccountStateDto>();
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!authorized.Contains(candidate.FundAccountId))
                continue;

            var projection = await ReadProjectionFileAsync(candidate.Path, ct).ConfigureAwait(false);
            // A file filed under one account that names another is not evidence for either.
            if (projection is null || projection.FundAccountId != candidate.FundAccountId)
                continue;

            if (!await IsForActiveLinkAsync(projection, ct).ConfigureAwait(false) || IsComparison(projection.Status))
                continue;

            var state = projection.AccountState ?? BrokerReportedAccountState.NotReported(
                projection.FundAccountId, projection.Link, projection.SyncedAt);
            // A view retained before the environment was recorded on the state still has it on its link.
            states.Add(state.Environment is null && !string.IsNullOrWhiteSpace(projection.Link.Environment)
                ? state with { Environment = projection.Link.Environment.Trim() }
                : state);
        }

        return states
            .OrderBy(static state => state.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static state => state.ExternalAccountId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static state => state.FundAccountId)
            .ToArray();
    }

    /// <summary>
    /// What the broker last reported for one fund account, or null when there is no retained view for
    /// its current link. An unreadable or locked view is no observation, not an error for the caller.
    /// </summary>
    public async Task<BrokerReportedAccountStateDto?> GetReportedAccountStateAsync(Guid fundAccountId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = BuildProjectionPath(fundAccountId);
        if (!File.Exists(path))
            return null;

        var projection = await ReadProjectionFileAsync(path, ct).ConfigureAwait(false);
        if (projection is null || projection.FundAccountId != fundAccountId
            || !await IsForActiveLinkAsync(projection, ct).ConfigureAwait(false) || IsComparison(projection.Status))
            return null;

        // A view retained before the environment was recorded on the state still has it on its link.
        return projection.AccountState is { Environment: null } state && !string.IsNullOrWhiteSpace(projection.Link.Environment)
            ? state with { Environment = projection.Link.Environment.Trim() }
            : projection.AccountState;
    }

}

/// <summary>Maps a broker's portfolio snapshot to what it said about the account, and nothing more.</summary>
public static class BrokerReportedAccountState
{
    /// <summary>
    /// Set by a gateway whose source carries no account or transfer block flags, so the snapshot's
    /// default "not blocked" is not read as the broker's statement.
    /// </summary>
    public const string BlocksNotReportedAttribute = "blocksReported";

    public static BrokerReportedAccountStateDto NotReported(
        Guid fundAccountId, WorkstationBrokerageAccountLinkDto link, DateTimeOffset syncedAt)
        => new(fundAccountId, link.ProviderId, link.ExternalAccountId, link.ConnectionId, syncedAt,
            ReportedAt: null, Status: null, MarginRegime: null, TradingBlocked: null, AccountBlocked: null,
            TransfersBlocked: null, ShortingEnabled: null, OptionsApprovedLevel: null, OptionsTradingLevel: null,
            Restrictions: [], Currency: null, Cash: null, Equity: null, BuyingPower: null, MarginDebit: null,
            MaintenanceMargin: null, ExcessLiquidity: null, IsComplete: false, CompletenessIssues: [])
        { LinkId = link.LinkId, Environment = StatedEnvironment(link) };

    private static string? StatedEnvironment(WorkstationBrokerageAccountLinkDto link)
        => string.IsNullOrWhiteSpace(link.Environment) ? null : link.Environment.Trim();

    public static BrokerReportedAccountStateDto From(
        Guid fundAccountId,
        WorkstationBrokerageAccountLinkDto link,
        BrokeragePortfolioSnapshotDto? portfolio,
        DateTimeOffset syncedAt)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (portfolio is null)
            return NotReported(fundAccountId, link, syncedAt);

        if (portfolio.ComparisonOnly)
            return NotReported(fundAccountId, link, syncedAt) with
            {
                IsComplete = false,
                CompletenessIssues = ["Comparison snapshots do not establish broker permissions or available collateral."]
            };

        var issues = portfolio.CompletenessIssues ?? [];
        // Evidence about another account says nothing about this one.
        if (portfolio.AccountSnapshot is not { } account
            || !string.Equals(account.AccountId, link.ExternalAccountId, StringComparison.Ordinal)
            || !string.Equals(account.ProviderId, link.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
            return NotReported(fundAccountId, link, syncedAt) with
            {
                IsComplete = portfolio.IsComplete,
                CompletenessIssues = issues
            };
        }

        bool Reported(string name) => account.SourceAttributes is null
            || !account.SourceAttributes.TryGetValue(name, out var flag)
            || !string.Equals(flag, "false", StringComparison.OrdinalIgnoreCase);
        var blocksReported = Reported(BlocksNotReportedAttribute);
        return new BrokerReportedAccountStateDto(
            fundAccountId, link.ProviderId, link.ExternalAccountId, link.ConnectionId, syncedAt,
            ReportedAt: account.AsOf,
            Status: string.IsNullOrWhiteSpace(account.Status) ? null : account.Status,
            MarginRegime: account.MarginRegime is BrokerageMarginRegime.Unknown ? null : account.MarginRegime.ToString(),
            TradingBlocked: account.TradingBlocked,
            AccountBlocked: blocksReported && Reported("accountBlockReported") ? account.AccountBlocked : null,
            TransfersBlocked: blocksReported && Reported("transferBlockReported") ? account.TransfersBlocked : null,
            ShortingEnabled: account.ShortingEnabled,
            OptionsApprovedLevel: account.OptionsApprovedLevel,
            OptionsTradingLevel: account.OptionsTradingLevel,
            Restrictions: account.Restrictions ?? [],
            Currency: ProviderCurrencyCodes.Canonicalize(account.ReportedCurrency),
            Cash: account.ReportedCash,
            Equity: account.ReportedEquity,
            BuyingPower: account.ReportedBuyingPower,
            // The gateway decides what its cash figure can show. Nothing is derived here: a broker
            // that reported no loan figure leaves the debit unknown.
            MarginDebit: account.MarginLoan,
            MaintenanceMargin: account.MaintenanceMargin,
            ExcessLiquidity: account.ExcessLiquidity,
            IsComplete: portfolio.IsComplete,
            CompletenessIssues: issues)
        {
            LinkId = link.LinkId,
            Environment = StatedEnvironment(link),
            // These carry no gap flag of their own. Without a denomination none of them can be
            // attributed to a currency, so they are withheld with it.
            SettledCash = Denominated(account.SettledCash),
            UnsettledCash = Denominated(account.UnsettledCash),
            InitialMargin = Denominated(account.InitialMargin),
            RegTBuyingPower = Denominated(account.RegTBuyingPower),
            SpecialMemorandumAccount = Denominated(account.SpecialMemorandumAccount),
            LongMarketValue = Denominated(account.LongMarketValue),
            ShortMarketValue = Denominated(account.ShortMarketValue),
            BorrowTermsReported = AnyBorrow(static borrow => borrow.Status is not BrokerageBorrowStatus.Unknown
                || borrow.BorrowRate is not null || borrow.DailyCost is not null || borrow.RecallDate is not null),
            BorrowAvailabilityReported = AnyBorrow(static borrow => borrow.AvailableQuantity is not null),
            CollateralReported = AnyBorrow(static borrow => borrow.Collateral is not null)
        };

        decimal? Denominated(decimal? amount) => account.ReportedCurrency is null ? null : amount;

        // A gateway may restate a short position as a borrow row with nothing else in it. Only a row
        // that adds the fact, and that does not name another account, is the broker's statement on it.
        bool AnyBorrow(Func<BrokerageBorrowPositionSnapshotDto, bool> states) => portfolio.BorrowPositions?.Any(borrow =>
            borrow is not null
            && (string.IsNullOrWhiteSpace(borrow.AccountId) || string.Equals(borrow.AccountId, account.AccountId, StringComparison.Ordinal))
            && states(borrow)) == true;
    }
}
