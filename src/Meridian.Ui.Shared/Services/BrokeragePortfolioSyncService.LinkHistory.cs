using System.Text.Json;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Append-only, effective-dated history of fund-account brokerage links. Each link or relink writes an
/// immutable record under <c>links/{fundAccountId:N}/history/</c>; the existing <c>links/{id:N}.json</c>
/// file stays the current-link pointer that sync, status and carry-forward read.
/// </summary>
public sealed partial class BrokeragePortfolioSyncService
{
    /// <param name="ExternalAccountId">
    /// The account this read is for; for discovery, the connection's own account. Null when unconstrained.
    /// </param>
    private sealed record BrokerRuntimeScope(string? ConnectionId, string? ExternalAccountId, string? Environment,
        string? SelectionId = null)
    {
        /// <summary>The accounts discovery may show, separated by line breaks; null when only one is named.</summary>
        public string? ListedAccounts { get; init; }

        /// <summary>Whether the scope was refused only because sync is turned off for the account.</summary>
        public bool AccountSyncOff { get; init; }

        /// <summary>The scope whose own saved credentials this sync signs in with; null for the host's shared adapter.</summary>
        public ProviderCredentialScope? OwnLogin { get; init; }
    }

    private string? AdapterEnvironment(string providerId)
        => (_portfolioAdapters.GetValueOrDefault(providerId) as IBrokerageSyncEnvironment)?.SyncEnvironment
            ?? (_activityAdapters.GetValueOrDefault(providerId) as IBrokerageSyncEnvironment)?.SyncEnvironment
            ?? (_catalogs.GetValueOrDefault(providerId) as IBrokerageSyncEnvironment)?.SyncEnvironment;

    // Null unless the link names a connection that account sync reads with its own credentials.
    // Throws when it does but the connection may not be read for this tenant.
    private ProviderCredentialScope? ResolveOwnLogin(string providerId, string? connectionId, string? tenantId)
    {
        return connectionId is not null && LoadOwnLoginConfig(providerId) is { } config
            && !ConnectionBrokerageSyncRules.IsHostSelected(config, providerId, connectionId)
                ? ConnectionBrokerageSyncRules.RequireScope(config, providerId, connectionId, tenantId)
                : null;
    }

    // Null when this host cannot open the provider's connections one by one.
    private AppConfig? LoadOwnLoginConfig(string providerId)
        => _services.GetService<IConnectionBrokerageSyncSource>()?.Supports(providerId) == true
            ? (_services.GetService<CoreConfigStore>() ?? _services.GetService<ConfigStore>()?.CoreStore)?.LoadRequired()
            : null;

    /// <summary>
    /// Whether someone saved a link for this fund account. Without one, status and sync infer a broker
    /// account from the fund account's own details.
    /// </summary>
    internal bool HasSavedLink(Guid fundAccountId) => File.Exists(BuildLinkPath(fundAccountId));

    /// <summary>
    /// Whether this host can read a portfolio from the provider at all. False for an activity-only source
    /// such as a FIX drop copy, whose syncs never return one.
    /// </summary>
    internal bool CanReadPortfolio(string? providerId)
        => providerId is not null && (_portfolioAdapters.ContainsKey(providerId)
            || _services.GetService<IConnectionBrokerageSyncSource>()?.Supports(providerId) == true);

    // A new link to a connection with its own login takes that connection's environment. The shared
    // adapter's would label a live account as paper, or the reverse, and every sync would refuse it.
    private string? LinkEnvironment(string providerId, string? connectionId, string? tenantId)
    {
        try
        {
            return ResolveOwnLogin(providerId, connectionId, tenantId)?.Environment ?? AdapterEnvironment(providerId);
        }
        catch (Exception ex) when (IsScopeFailure(ex))
        {
            return AdapterEnvironment(providerId);
        }
    }

    // A bad comparison request must not displace a working link before the first sync can reject it.
    private bool CanSaveBrokerageLink(WorkstationBrokerageAccountLinkDto link, string? tenantId)
        => ProviderCredentialCatalog.Find(link.ProviderId) is not { SnapshotOnly: true }
            || (link.ConnectionId is not null
                && TryResolveBrokerRuntime(link.ProviderId, tenantId, out var runtime, link.ConnectionId, link.ExternalAccountId)
                && runtime.OwnLogin is not null && runtime.ConnectionId == link.ConnectionId
                && runtime.Environment == link.Environment && runtime.ExternalAccountId == link.ExternalAccountId);

    private async Task<IConnectionBrokerageSync?> OpenOwnLoginAsync(string providerId, ProviderCredentialScope scope, CancellationToken ct)
    {
        try
        {
            return await _services.GetRequiredService<IConnectionBrokerageSyncSource>()
                .OpenAsync(providerId, scope, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogProviderFailure("Brokerage connection sign-in", providerId, ex);
            return null;
        }
    }

    private static bool IsScopeFailure(Exception ex)
        => ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or TimeoutException;

    // Runtime selection is a constraint on the shared adapter. It never selects new credentials,
    // grants access or guesses the environment from an account number. A link that names another
    // connection resolves to that connection's own credentials when the host can open them.
    // Naming an account narrows the scope to it, and refuses one the connection does not list or has
    // turned off. Changing one account therefore never disturbs a read of another.
    private bool TryResolveBrokerRuntime(string providerId, string? tenantId, out BrokerRuntimeScope scope,
        string? connectionId = null, string? accountId = null)
    {
        scope = new(null, null, null);
        try
        {
            if (ResolveOwnLogin(providerId, connectionId, tenantId) is { } own)
            {
                return TryNarrow(new(own.ConnectionId, own.ExternalAccountId, own.Environment) { OwnLogin = own },
                    LoadOwnLoginConfig(providerId)!, accountId, out scope);
            }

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
            return TryNarrow(new(selected.ConnectionId, selected.ExternalAccountId, selected.Environment, binding.SelectionId),
                current, accountId, out scope);
        }
        catch (Exception ex) when (IsScopeFailure(ex))
        {
            LogProviderFailure("Brokerage scope verification", providerId, ex);
            return false;
        }
    }

    private static bool TryNarrow(BrokerRuntimeScope connection, AppConfig config, string? accountId, out BrokerRuntimeScope scope)
    {
        var accounts = ConnectionBrokerageSyncRules.RequireAccounts(config, connection.ConnectionId!);
        if (accountId is null)
        {
            scope = accounts.Count == 1 ? connection
                : connection with { ListedAccounts = string.Join('\n', accounts.Where(static a => a.Enabled).Select(static a => a.ExternalAccountId)) };
            return true;
        }

        var account = accounts.SingleOrDefault(candidate => string.Equals(candidate.ExternalAccountId, accountId, StringComparison.Ordinal));
        scope = connection with { ExternalAccountId = accountId, AccountSyncOff = account is { Enabled: false } };
        return account is { Enabled: true };
    }

    private static bool SameProvider(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool SameLink(WorkstationBrokerageAccountLinkDto left, WorkstationBrokerageAccountLinkDto right)
        => left.FundAccountId == right.FundAccountId && SameProvider(left.ProviderId, right.ProviderId)
            && left.ExternalAccountId == right.ExternalAccountId && left.ConnectionId == right.ConnectionId
            && left.Environment == right.Environment && left.LinkId == right.LinkId && left.ComparisonScope == right.ComparisonScope;

    private static bool HistoryMatches(BrokerageActivityHistory history, WorkstationBrokerageAccountLinkDto link)
        => history.FundAccountId == link.FundAccountId && SameProvider(history.ProviderId, link.ProviderId)
            && history.ExternalAccountId == link.ExternalAccountId && history.ConnectionId == link.ConnectionId
            && history.Environment == link.Environment && history.LinkId == link.LinkId;

    internal static bool IsComparison(WorkstationBrokerageSyncStatusDto status)
        => status.ComparisonAsOf.HasValue || status.ProviderId is { } provider
            && ProviderCredentialCatalog.Find(provider) is { SnapshotOnly: true };

    // Direct ledger comparisons also accept historical rows that predate sync metadata.
    // Any surviving comparison marker is enough to withhold accounting authority.
    internal static bool IsComparisonEvidence(FundAccountBrokerageSyncActivityDto projection)
        => projection.Status is { } status && IsComparison(status)
            || projection.Link?.ComparisonScope is not null
            || projection.Link?.ProviderId is { } provider && ComparisonProvider(provider)
            || projection.AmountPassportSnapshot?.ComparisonOnly == true
            || projection.Positions.Any(static row => row.ComparisonAsOf.HasValue);

    // Read-only comparisons are visible to the operator, but never provide accounting or collateral authority.
    internal async Task<FundAccountBrokerageSyncActivityDto?> GetAccountingEvidenceAsync(Guid account, CancellationToken ct)
    {
        var projection = await LoadProjectionAsync(account, ct).ConfigureAwait(false);
        return projection is null || IsComparison(projection.Status) ? null : projection;
    }

    private static bool ConsistentProjection(Guid fundAccountId, FundAccountBrokerageSyncActivityDto projection)
        => projection.FundAccountId == fundAccountId && projection.Link is { } link
            && link.FundAccountId == fundAccountId && !string.IsNullOrWhiteSpace(link.ExternalAccountId)
            && projection.Status is { } status && status.FundAccountId == fundAccountId
            && SameProvider(status.ProviderId, link.ProviderId) && status.ExternalAccountId == link.ExternalAccountId
            && status.Environment == link.Environment && status.LinkId == link.LinkId
            && ConsistentComparison(projection)
            && projection.Positions is not null && projection.Positions.All(row => row is not null && row.ComparisonAsOf == status.ComparisonAsOf)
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
    private sealed class ScopedActivityReader(IBrokerageActivitySync adapter, TimeProvider clock,
        Func<CancellationToken, Task> recheck, Func<bool> current) : IBrokerageActivitySync
    {
        private bool _asked;
        private bool _answered;

        public string ProviderId => adapter.ProviderId;

        /// <summary>
        /// Whether an import failure came from this host's own retained files: anything before the broker
        /// was asked, or a file error after it answered. A response the import rejects is the broker's.
        /// </summary>
        public bool IsLocalFault(Exception exception)
            => !_asked || (_answered && exception is IOException or UnauthorizedAccessException);

        public async Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(string externalAccountId,
            DateTimeOffset? since = null, CancellationToken ct = default)
        {
            await recheck(ct).ConfigureAwait(false);
            if (!current())
                throw new InvalidOperationException("Brokerage runtime changed before the activity read.");
            _asked = true;
            var response = await adapter.GetActivitySnapshotAsync(externalAccountId, since, ct).ConfigureAwait(false);
            _answered = true;
            ct.ThrowIfCancellationRequested();
            await recheck(ct).ConfigureAwait(false);
            if (!current())
                throw new InvalidOperationException("Brokerage runtime changed during the activity read.");
            if (response.Coverage is not null && response.RetrievedAt > clock.GetUtcNow().Add(MaximumProviderFutureSkew))
                throw new InvalidDataException("Broker activity coverage has a future retrieval time.");
            return response;
        }
    }

    // This identity hint may withhold a household total. It never expands visibility, binds a
    // link, selects a connection or changes the canonical account ID used to read history.
    private static string HouseholdIdentityDigest(string providerId, string id)
        => Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(
            SameProvider(providerId, "alpaca") ? id.ToUpperInvariant() : id);

    private static string[]? ProviderAliasDigests(WorkstationBrokerageAccountLinkDto link, BrokerageAccountSnapshotDto? account)
    {
        if (account is null || !SameProvider(link.ProviderId, account.ProviderId)
            || account.AccountId != link.ExternalAccountId || account.SourceAttributes is null
            || !account.SourceAttributes.TryGetValue(BrokerageExternalAccountMetadata.AccountIdAliases, out var aliases)
            || string.IsNullOrWhiteSpace(aliases))
            return null;

        return aliases.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(alias => HouseholdIdentityDigest(link.ProviderId, alias)).Distinct(StringComparer.Ordinal).ToArray();
    }

    private string ActivityInbox(WorkstationBrokerageAccountLinkDto link)
    {
        var root = Path.Combine(_options.RootDirectory, "activity-inbox");
        // Even inferred links need a fund scope. An old provider/account-only checkpoint
        // cannot attest which fund requested the activity. Start a new read under this fund.
        return Path.Combine(root, link.FundAccountId.ToString("N"), LinkScopeKey(link));
    }

    private static string LinkScopeKey(WorkstationBrokerageAccountLinkDto link)
        => link.LinkId?.ToString("N") ?? Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(
            JsonSerializer.Serialize(new[] { link.ConnectionId, link.Environment }));

    private static string BalanceSource(WorkstationBrokerageAccountLinkDto link)
    {
        var key = link.LinkId is null && link.Environment is null && link.ConnectionId is null ? "" : $":{LinkScopeKey(link)}";
        return $"{BrokerageBalanceSourcePrefix}{link.ProviderId}{key}{DisjointBalanceSourceSuffix}";
    }

    /// <summary>
    /// The link the account's latest balance was read through, or null when a broker sync did not
    /// record that balance or the account has never been linked. After a relink the balance is still the
    /// earlier link's until the new one syncs.
    /// </summary>
    internal async Task<BrokerBalanceOrigin?> GetBalanceOriginAsync(Guid fundAccountId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var latest = await GetLatestBalanceSnapshotAsync(fundAccountId, ct).ConfigureAwait(false);
        return await GetBalanceOriginAsync(fundAccountId, latest, onDate: null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The same for one retained balance. With <paramref name="onDate"/>, the link in force is the last one
    /// made by that date, so a later relink does not change what an old balance was.
    /// </summary>
    internal async Task<BrokerBalanceOrigin?> GetBalanceOriginAsync(
        Guid fundAccountId, AccountBalanceSnapshotDto? snapshot, DateOnly? onDate, CancellationToken ct)
    {
        if (snapshot is not { Source: { } source } || !source.StartsWith(BrokerageBalanceSourcePrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var current = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false)
                ?? (await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false))?.Link;
            // A balance that names the current link needs no history, so a damaged record cannot drop it.
            if (current is not null && WasReadThrough(snapshot, current, beforeAnyRelink: false))
                return new(current);

            var history = await LoadLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false);
            if (current is null && history.Count == 0)
                return null;
            var links = history;
            if (onDate is { } date
                && history.Where(record => DateOnly.FromDateTime(record.EffectiveFrom.UtcDateTime) <= date).ToArray() is { Length: > 0 } madeByThen)
            {
                links = madeByThen;
                current = LinkOf(madeByThen[^1]);
            }
            if (current is not null && WasReadThrough(snapshot, current, beforeAnyRelink: links.Count <= 1))
                return new(current);

            // A link made before links had their own identity recorded balances without one.
            var earlier = history.Select(LinkOf).LastOrDefault(link => WasReadThrough(snapshot, link, beforeAnyRelink: false)
                || WasReadThrough(snapshot, link with { LinkId = null }, beforeAnyRelink: false));
            var sameAccount = earlier is not null && current is not null && SameProvider(earlier.ProviderId, current.ProviderId)
                && earlier.ExternalAccountId == current.ExternalAccountId && earlier.ConnectionId == current.ConnectionId
                && earlier.Environment == current.Environment;
            // An earlier link that states no environment cannot say whether its balance was real money.
            return new(sameAccount || earlier?.Environment is not null ? earlier : null) { IsEarlierLink = true };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The link behind a retained broker balance could not be read. Failure type {FailureType}", ex.GetType().Name);
            return new(null) { IsUnreadable = true };
        }
    }

    /// <summary>Whether the link in force now was already made on <paramref name="date"/>.</summary>
    internal async Task<bool> WasLinkedByAsync(Guid fundAccountId, DateOnly date, CancellationToken ct)
        => await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false) is not { } link
            || DateOnly.FromDateTime(link.LinkedAt.UtcDateTime) <= date;

    /// <summary>
    /// The link in force on <paramref name="date"/>, or the first one made after it. Null when the account
    /// was never linked or its link records cannot be read.
    /// </summary>
    internal async Task<WorkstationBrokerageAccountLinkDto?> GetNearestLinkAsync(Guid fundAccountId, DateOnly date, CancellationToken ct)
    {
        try
        {
            var current = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false)
                ?? (await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false))?.Link;
            if (current is null || DateOnly.FromDateTime(current.LinkedAt.UtcDateTime) <= date)
                return current is not null && !ComparisonProvider(current.ProviderId) ? current : null;

            var links = (await LoadLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false)).Select(LinkOf).ToArray();
            var nearest = links.LastOrDefault(link => DateOnly.FromDateTime(link.LinkedAt.UtcDateTime) <= date)
                ?? links.FirstOrDefault() ?? current;
            if (ComparisonProvider(nearest.ProviderId))
                return null;
            // Saving the same broker account again can state an environment that the earlier link did not.
            return nearest.Environment is null && SameProvider(nearest.ProviderId, current.ProviderId)
                && nearest.ExternalAccountId == current.ExternalAccountId ? current : nearest;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The broker link nearest to a past date could not be read. Failure type {FailureType}", ex.GetType().Name);
            return null;
        }
    }

    private static WorkstationBrokerageAccountLinkDto LinkOf(BrokerageAccountLinkRecordDto record)
        => new(record.FundAccountId, record.ProviderId, record.ExternalAccountId, record.DisplayName,
            record.EffectiveFrom, record.LinkedBy, record.AccountKind, record.ConnectionId)
        { LinkId = record.LinkId, Environment = record.Environment, ComparisonScope = record.ComparisonScope };

    private static bool WasReadThrough(AccountBalanceSnapshotDto snapshot, WorkstationBrokerageAccountLinkDto link, bool beforeAnyRelink)
    {
        if (ComparisonProvider(link.ProviderId))
            return false;
        // Early snapshots named only the provider. They belong to an unbound link that was never replaced.
        var unbound = BrokerageBalanceSourcePrefix + link.ProviderId;
        var isUnbound = beforeAnyRelink && link.ConnectionId is null && link.Environment is null
            && (SameText(snapshot.Source, unbound) || SameText(snapshot.Source, unbound + DisjointBalanceSourceSuffix));
        return snapshot.ExternalReference is null
            ? isUnbound
            : snapshot.ExternalReference == link.ExternalAccountId && (isUnbound || SameText(snapshot.Source, BalanceSource(link)));

        static bool SameText(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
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

    /// <summary>Returns every link the fund account has had, oldest first, with derived effective-to dates.</summary>
    public async Task<BrokerageAccountLinkHistoryDto?> GetLinkHistoryAsync(Guid fundAccountId, CancellationToken ct = default,
        string? tenantId = null, string? companyId = null)
    {
        ct.ThrowIfCancellationRequested();
        if (await ResolveFundAccountAsync(fundAccountId, ct).ConfigureAwait(false) is null)
            return null;

        var records = await EnsureLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false);
        if (records.Any(record => !MatchesLinkOwner(LinkOf(record), tenantId, companyId)))
            return null;
        var periods = records.Select((record, index) => new BrokerageAccountLinkPeriodDto(
            record,
            index + 1 < records.Count ? records[index + 1].EffectiveFrom : null,
            index + 1 == records.Count)).ToArray();
        return new BrokerageAccountLinkHistoryDto(fundAccountId, periods);
    }

    private async Task AppendLinkRecordAsync(WorkstationBrokerageAccountLinkDto link, CancellationToken ct)
    {
        var history = await EnsureLinkHistoryAsync(link.FundAccountId, ct).ConfigureAwait(false);
        var record = new BrokerageAccountLinkRecordDto(
            LinkId: link.LinkId!.Value,
            SchemaVersion: BrokerageAccountLinkRecordDto.CurrentSchemaVersion,
            FundAccountId: link.FundAccountId,
            ProviderId: link.ProviderId,
            ExternalAccountId: link.ExternalAccountId,
            ConnectionId: link.ConnectionId,
            DisplayName: link.DisplayName,
            AccountKind: link.AccountKind,
            EffectiveFrom: link.LinkedAt,
            LinkedBy: link.LinkedBy,
            SupersedesLinkId: history.Count == 0 ? null : history[^1].LinkId)
        { Environment = link.Environment, ComparisonScope = link.ComparisonScope };
        await WriteLinkRecordAsync(record, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the history, first seeding it once from a legacy current-link pointer written before
    /// history existed. The seeded record has a deterministic identity, so concurrent or repeated
    /// seeding writes the same file and never duplicates it.
    /// </summary>
    private async Task<IReadOnlyList<BrokerageAccountLinkRecordDto>> EnsureLinkHistoryAsync(Guid fundAccountId, CancellationToken ct)
    {
        var records = await LoadLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false);
        if (records.Count > 0)
            return records;

        var legacy = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false);
        if (legacy is null)
            return records;

        await WriteLinkRecordAsync(new BrokerageAccountLinkRecordDto(
            LinkId: LegacyLinkId(legacy),
            SchemaVersion: BrokerageAccountLinkRecordDto.CurrentSchemaVersion,
            FundAccountId: fundAccountId,
            ProviderId: legacy.ProviderId,
            ExternalAccountId: legacy.ExternalAccountId,
            ConnectionId: legacy.ConnectionId,
            DisplayName: legacy.DisplayName,
            AccountKind: legacy.AccountKind,
            EffectiveFrom: legacy.LinkedAt,
            LinkedBy: legacy.LinkedBy,
            SupersedesLinkId: null)
        { ComparisonScope = legacy.ComparisonScope }, ct).ConfigureAwait(false);
        return await LoadLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<BrokerageAccountLinkRecordDto>> LoadLinkHistoryAsync(Guid fundAccountId, CancellationToken ct)
    {
        var directory = BuildLinkHistoryDirectory(fundAccountId);
        if (!Directory.Exists(directory))
            return [];

        var records = new List<BrokerageAccountLinkRecordDto>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
        {
            await using var stream = File.OpenRead(path);
            var record = await JsonSerializer.DeserializeAsync<BrokerageAccountLinkRecordDto>(stream, JsonOptions, ct).ConfigureAwait(false);
            if (record is null || record.FundAccountId != fundAccountId)
                throw new InvalidDataException("A brokerage link history record is unreadable or belongs to another fund account.");
            records.Add(record);
        }

        // Records made at the same instant keep their supersession order.
        var depth = new Dictionary<Guid, int>();
        var byId = records.ToDictionary(record => record.LinkId);
        int Depth(BrokerageAccountLinkRecordDto record)
        {
            if (depth.TryGetValue(record.LinkId, out var known))
                return known;
            depth[record.LinkId] = 0;
            var value = record.SupersedesLinkId is { } previous && byId.TryGetValue(previous, out var parent) ? Depth(parent) + 1 : 0;
            return depth[record.LinkId] = value;
        }

        return records.OrderBy(record => record.EffectiveFrom).ThenBy(Depth).ThenBy(record => record.LinkId).ToArray();
    }

    /// <summary>Writes a record exactly once: it is staged, then moved into place without overwriting.</summary>
    private async Task WriteLinkRecordAsync(BrokerageAccountLinkRecordDto record, CancellationToken ct)
    {
        var directory = BuildLinkHistoryDirectory(record.FundAccountId);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{record.EffectiveFrom.UtcDateTime:yyyyMMddHHmmssfffffff}-{record.LinkId:N}.json");
        if (File.Exists(path))
            return;

        var staging = Path.Combine(directory, $".{record.LinkId:N}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, record, JsonOptions, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(staging, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another writer recorded the same record first; records are immutable.
            }
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }
    }

    private static Guid LegacyLinkId(WorkstationBrokerageAccountLinkDto legacy)
    {
        var identity = $"{legacy.FundAccountId:N}\n{legacy.ProviderId}\n{legacy.ExternalAccountId}\n{legacy.LinkedAt.UtcTicks}";
        return new Guid(Sha256Digest.ComputeBytesUtf8(identity).AsSpan(0, 16));
    }

    private string BuildLinkHistoryDirectory(Guid fundAccountId)
        => Path.Combine(_options.RootDirectory, "links", $"{fundAccountId:N}", "history");
}

/// <param name="Link">
/// Null when the balance is an earlier link's and retained history cannot say which, or in what environment,
/// and when the link records could not be read.
/// </param>
internal sealed record BrokerBalanceOrigin(WorkstationBrokerageAccountLinkDto? Link)
{
    /// <summary>The balance was read through a link that has since been replaced.</summary>
    public bool IsEarlierLink { get; init; }

    /// <summary>The retained link records could not be read, so nothing is known about the balance's link.</summary>
    public bool IsUnreadable { get; init; }
}
