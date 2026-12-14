using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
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

            if (!await IsForActiveLinkAsync(projection, ct).ConfigureAwait(false))
                continue;

            states.Add(projection.AccountState ?? BrokerReportedAccountState.NotReported(
                projection.FundAccountId, projection.Link, projection.SyncedAt));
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
            || !await IsForActiveLinkAsync(projection, ct).ConfigureAwait(false))
            return null;

        return projection.AccountState;
    }

    private static bool SameBrokerageAccount(WorkstationBrokerageAccountLinkDto link, Guid accountId,
        string providerId, string externalAccountId) =>
        link.FundAccountId == accountId
        && string.Equals(link.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(link.ExternalAccountId, externalAccountId, StringComparison.Ordinal);

    // The same provider can expose an account identifier on multiple connections.
    private static bool SameBrokerageLink(WorkstationBrokerageAccountLinkDto left, WorkstationBrokerageAccountLinkDto right) =>
        SameBrokerageAccount(left, right.FundAccountId, right.ProviderId, right.ExternalAccountId)
        && string.Equals(left.ConnectionId, right.ConnectionId, StringComparison.Ordinal);

    private async Task<bool> IsForActiveLinkAsync(FundAccountBrokerageSyncActivityDto projection, CancellationToken ct)
    {
        var link = await LoadLinkAsync(projection.FundAccountId, ct).ConfigureAwait(false);
        // A directly requested sync can have no saved link. Its projection owns the identity.
        return projection.Link.FundAccountId == projection.FundAccountId
            && (link is null || SameBrokerageLink(projection.Link, link));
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
            MaintenanceMargin: null, ExcessLiquidity: null, IsComplete: false, CompletenessIssues: []);

    public static BrokerReportedAccountStateDto From(
        Guid fundAccountId,
        WorkstationBrokerageAccountLinkDto link,
        BrokeragePortfolioSnapshotDto? portfolio,
        DateTimeOffset syncedAt)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (portfolio is null)
            return NotReported(fundAccountId, link, syncedAt);

        var issues = portfolio.CompletenessIssues ?? [];
        // Evidence about another account says nothing about this one.
        if (portfolio.AccountSnapshot is not { } account
            || !string.Equals(account.AccountId, link.ExternalAccountId, StringComparison.OrdinalIgnoreCase))
        {
            return NotReported(fundAccountId, link, syncedAt) with
            {
                IsComplete = portfolio.IsComplete,
                CompletenessIssues = issues
            };
        }

        var blocksReported = account.SourceAttributes is null
            || !account.SourceAttributes.TryGetValue(BlocksNotReportedAttribute, out var flag)
            || !string.Equals(flag, "false", StringComparison.OrdinalIgnoreCase);
        return new BrokerReportedAccountStateDto(
            fundAccountId, link.ProviderId, link.ExternalAccountId, link.ConnectionId, syncedAt,
            ReportedAt: account.AsOf,
            Status: string.IsNullOrWhiteSpace(account.Status) ? null : account.Status,
            MarginRegime: account.MarginRegime is BrokerageMarginRegime.Unknown ? null : account.MarginRegime.ToString(),
            TradingBlocked: account.TradingBlocked,
            AccountBlocked: blocksReported ? account.AccountBlocked : null,
            TransfersBlocked: blocksReported ? account.TransfersBlocked : null,
            ShortingEnabled: account.ShortingEnabled,
            OptionsApprovedLevel: account.OptionsApprovedLevel,
            OptionsTradingLevel: account.OptionsTradingLevel,
            Restrictions: account.Restrictions ?? [],
            Currency: string.IsNullOrWhiteSpace(account.Currency) ? null : account.Currency.Trim().ToUpperInvariant(),
            Cash: account.Cash,
            Equity: account.Equity,
            BuyingPower: account.BuyingPower,
            // The gateway decides what its cash figure can show. Nothing is derived here: a broker
            // that reported no loan figure leaves the debit unknown.
            MarginDebit: account.MarginLoan,
            MaintenanceMargin: account.MaintenanceMargin,
            ExcessLiquidity: account.ExcessLiquidity,
            IsComplete: portfolio.IsComplete,
            CompletenessIssues: issues);
    }
}
