using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Archival;
using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Configures the durable brokerage read-side sync used by workstation fund ops.
/// </summary>
public sealed record BrokeragePortfolioSyncOptions(
    string RootDirectory,
    TimeSpan StaleAfter,
    string DefaultProviderId)
{
    public static BrokeragePortfolioSyncOptions Default { get; } = new(
        RootDirectory: Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Meridian",
            "workstation",
            "brokerage-sync"),
        StaleAfter: TimeSpan.FromMinutes(30),
        DefaultProviderId: "alpaca");
}

/// <summary>
/// Pulls read-only broker account, portfolio, order, fill, and cash activity snapshots into
/// a durable workstation projection. This service supports manual and daily account reads and
/// avoids live-trading readiness decisions.
/// </summary>
public sealed partial class BrokeragePortfolioSyncService
{
    // Keep the accounting-boundary tolerance aligned with ProviderDataQualityValidator:
    // small provider clock drift is accepted, but timestamps beyond five minutes fail closed.
    internal static readonly TimeSpan MaximumProviderFutureSkew = TimeSpan.FromMinutes(5);
    private const string BrokerageBalanceSourcePrefix = "brokerage-sync:";
    private const string DisjointBalanceSourceSuffix = ":disjoint-components-v2";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _accountGates = new();
    /// <summary>How old a broker observation may be before this service treats it as stale.</summary>
    public TimeSpan StaleAfter => _options.StaleAfter;

    internal DateTimeOffset Now => _timeProvider.GetUtcNow();

    private readonly BrokeragePortfolioSyncOptions _options;
    private readonly IReadOnlyDictionary<string, IBrokerageAccountCatalog> _catalogs;
    private readonly IReadOnlyDictionary<string, IBrokeragePortfolioSync> _portfolioAdapters;
    private readonly IReadOnlyDictionary<string, IBrokerageActivitySync> _activityAdapters;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BrokeragePortfolioSyncService> _logger;

    public BrokeragePortfolioSyncService(
        BrokeragePortfolioSyncOptions options,
        IEnumerable<IBrokerageAccountCatalog> catalogs,
        IEnumerable<IBrokeragePortfolioSync> portfolioAdapters,
        IEnumerable<IBrokerageActivitySync> activityAdapters,
        IServiceProvider services,
        ILogger<BrokeragePortfolioSyncService> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _catalogs = catalogs
            .GroupBy(static adapter => adapter.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        _portfolioAdapters = portfolioAdapters
            .GroupBy(static adapter => adapter.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        _activityAdapters = activityAdapters
            .GroupBy(static adapter => adapter.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _timeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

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

    private async Task<WorkstationBrokerageSyncStatusDto> SyncAccountAsync(Guid fundAccountId,
        WorkstationBrokerageSyncRunRequestDto request, string? passportTenantId, string? passportCompanyId, CancellationToken ct,
        WorkstationBrokerageAccountLinkDto? scheduledLink, Func<CancellationToken, Task<bool>>? authorize)
    {
        var attemptedAt = _timeProvider.GetUtcNow();
        WorkstationBrokerageAccountLinkDto? link;
        try
        {
            link = await ResolveLinkAsync(fundAccountId, request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return UnlinkedStatus(fundAccountId, "The brokerage account link could not be verified. Inspect the retained link before retrying.");
        }
        if (link is null)
        {
            var status = UnlinkedStatus(fundAccountId, "Run request did not include a provider/account link and the fund account does not expose one.");
            await RecordSharedSyncHistoryAsync(
                fundAccountId,
                link: null,
                status,
                attemptedAt,
                rawPath: null,
                projectionPath: null,
                ct).ConfigureAwait(false);
            return status;
        }

        if (!MatchesLinkOwner(link, passportTenantId, passportCompanyId))
            return UnlinkedStatus(fundAccountId, "No authorized brokerage account link.");

        // The account gate is shared with explicit relinking. Check again after waiting
        // for it so yesterday's schedule can never discover or read a replacement link.
        var checkingAuthority = false;
        async Task RecheckAsync(CancellationToken token)
        {
            if (scheduledLink is null)
                return;
            // Never absorb an authorization failure as a partial provider response.
            checkingAuthority = true;
            if (scheduledLink != link || authorize is null || !await authorize(token).ConfigureAwait(false))
                throw new UnauthorizedAccessException("The scheduled account link or its authorization changed.");
            checkingAuthority = false;
        }
        await RecheckAsync(ct).ConfigureAwait(false);
        if (!TryResolveBrokerRuntime(link.ProviderId, passportTenantId, out var runtime, link.ConnectionId, link.ExternalAccountId)
            || !MatchesRequest(link, request)
            || link.ConnectionId != runtime.ConnectionId || link.Environment != runtime.Environment
            || runtime.ExternalAccountId is not null && runtime.ExternalAccountId != link.ExternalAccountId)
        {
            return FailedStatus(fundAccountId, link, attemptedAt, runtime.AccountSyncOff && runtime.ConnectionId == link.ConnectionId
                ? "Account sync is turned off for this account on its connection. Turn it on there before syncing."
                : "Brokerage scope could not be verified. Check the active account, connection and environment before syncing.");
        }

        await using var ownLogin = runtime.OwnLogin is { } own
            ? await OpenOwnLoginAsync(link.ProviderId, own, ct).ConfigureAwait(false)
            : null;
        await RecheckAsync(ct).ConfigureAwait(false);
        var portfolioAdapter = runtime.OwnLogin is null ? _portfolioAdapters.GetValueOrDefault(link.ProviderId) : ownLogin?.Portfolio;
        var activityAdapter = runtime.OwnLogin is null ? _activityAdapters.GetValueOrDefault(link.ProviderId) : ownLogin?.Activity;
        if (portfolioAdapter is null && activityAdapter is null)
        {
            var status = FailedStatus(
                fundAccountId,
                link,
                attemptedAt,
                runtime.OwnLogin is null
                    ? $"Provider credentials are missing or no brokerage sync adapter is registered for provider '{link.ProviderId}'."
                    : "This connection's saved credentials are missing or could not be read. Save them on the connection, test it, then sync again.");
            if (runtime.OwnLogin is not null)
                await RecordSyncOutcomeAsync(runtime, passportTenantId, ownLogin, AccountSyncFailureKindDto.CredentialMissing, ct).ConfigureAwait(false);
            await PersistFailureProjectionAsync(fundAccountId, link, status, attemptedAt, ct).ConfigureAwait(false);
            await RecordSharedSyncHistoryAsync(
                fundAccountId,
                link,
                status,
                attemptedAt,
                rawPath: null,
                projectionPath: BuildProjectionPath(fundAccountId),
                ct).ConfigureAwait(false);
            return status;
        }

        var warnings = new List<string>();
        var connectionFailure = AccountSyncFailureKindDto.None;
        var localActivityFault = false;
        var minorUnitRefused = false;
        BrokeragePortfolioSnapshotDto? portfolio = null;
        BrokerageActivitySnapshotDto? activity = null;
        BrokerageActivitySnapshotDto? retainedActivity = null;
        IReadOnlyList<BrokerageActivityCoverageDto> coveredIntervals = [];

        if (portfolioAdapter is not null)
        {
            try
            {
                var receivedPortfolio = await portfolioAdapter
                    .GetPortfolioSnapshotAsync(link.ExternalAccountId, ct)
                    .ConfigureAwait(false);
                ValidatePortfolioSnapshot(link, receivedPortfolio, _timeProvider.GetUtcNow());
                portfolio = receivedPortfolio;
                if (portfolio.Balance.Gaps != BrokerageBalanceGaps.None)
                    warnings.Add($"Broker balance fields unavailable ({portfolio.Balance.Gaps}). Review the source account and retry.");
                if (portfolio is { IsComplete: false, CompletenessIssues.Count: > 0 })
                    warnings.Add("The broker reported an incomplete portfolio. Review account evidence before use.");
            }
            catch (OperationCanceledException)
            {
                // A provider timeout surfaces as a cancellation the caller did not ask for.
                if (!ct.IsCancellationRequested)
                    await RecordSyncOutcomeAsync(runtime, passportTenantId, ownLogin, AccountSyncFailureKindDto.Timeout, ct).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                minorUnitRefused = ex is MinorUnitPortfolioException;
                warnings.Add($"Portfolio snapshot failed: {SanitizeProviderFailureMessage(ex)}");
                connectionFailure = ClassifyConnectionFailure(ex);
                LogProviderFailure("Brokerage portfolio sync", link.ProviderId, ex);
            }
        }
        else
        {
            warnings.Add($"Provider '{link.ProviderId}' has no portfolio sync adapter registered.");
        }

        await RecheckAsync(ct).ConfigureAwait(false);
        if (!TryResolveBrokerRuntime(link.ProviderId, passportTenantId, out var beforeActivity, link.ConnectionId, link.ExternalAccountId) || beforeActivity != runtime
            || !await IsStillLinkedAsync(link, ct).ConfigureAwait(false))
            return FailedStatus(fundAccountId, link, attemptedAt,
                "The brokerage connection changed during synchronization. Verify the active link and retry.");
        if (activityAdapter is not null)
        {
            var reader = new ScopedActivityReader(activityAdapter, _timeProvider, RecheckAsync,
                () => TryResolveBrokerRuntime(link.ProviderId, passportTenantId, out var active, link.ConnectionId, link.ExternalAccountId) && active == runtime);
            try
            {
                var imported = await new BrokerActivityImportService(ActivityInbox(link))
                    .ImportWithHistoryAsync(reader, link.ExternalAccountId, request.Since, ct).ConfigureAwait(false);
                activity = imported.Current;
                retainedActivity = imported.Retained;
                coveredIntervals = imported.CoveredIntervals;
                if (activity.Cursor?.IsComplete == false)
                    warnings.Add("The broker returned partial activity. Retry synchronization before using totals.");
            }
            catch (OperationCanceledException) when (!checkingAuthority)
            {
                // A provider timeout surfaces as a cancellation the caller did not ask for.
                if (!ct.IsCancellationRequested)
                    await RecordSyncOutcomeAsync(runtime, passportTenantId, ownLogin, AccountSyncFailureKindDto.Timeout, ct).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (!checkingAuthority)
            {
                warnings.Add($"Activity snapshot failed: {SanitizeProviderFailureMessage(ex)}");
                localActivityFault = reader.IsLocalFault(ex);
                if (connectionFailure is AccountSyncFailureKindDto.None && !localActivityFault)
                    connectionFailure = ClassifyConnectionFailure(ex);
                LogProviderFailure("Brokerage activity sync", link.ProviderId, ex);
            }
        }
        else
        {
            warnings.Add(portfolio is { ComparisonOnly: true }
                ? "Portfolio comparison only. Activity is unavailable. Balances and holdings are excluded from totals and accounting history."
                : $"Provider '{link.ProviderId}' has no activity sync adapter registered.");
            if (portfolio?.Account.Metadata?.GetValueOrDefault("currencyBasis") == "operator-confirmed")
                warnings.Add("The operator confirmed USD as the account currency.");
        }

        await RecheckAsync(ct).ConfigureAwait(false);
        if (!TryResolveBrokerRuntime(link.ProviderId, passportTenantId, out var after, link.ConnectionId, link.ExternalAccountId) || after != runtime
            || !await IsStillLinkedAsync(link, ct).ConfigureAwait(false))
        {
            return FailedStatus(fundAccountId, link, attemptedAt,
                "The brokerage connection changed during synchronization. Verify the active link and retry.");
        }

        // With the activity unread for a local reason, this sync neither proves nor disproves the connection.
        if (!localActivityFault || connectionFailure is not AccountSyncFailureKindDto.None)
            await RecordSyncOutcomeAsync(runtime, passportTenantId, ownLogin, connectionFailure, ct).ConfigureAwait(false);
        var passportScope = portfolio is null ? null
            : await BuildPassportScopeAsync(fundAccountId, passportTenantId, passportCompanyId, ct).ConfigureAwait(false);
        if (portfolio is not null && (portfolio.ComparisonOnly != ComparisonProvider(link.ProviderId)
            || (portfolio.ComparisonOnly && (passportScope is null || passportScope != link.ComparisonScope))))
            return FailedStatus(fundAccountId, link, attemptedAt, "The comparison scope changed. Check the account link.");
        var raw = new BrokerageRawSyncSnapshot(
            CapturedAt: attemptedAt,
            ProviderId: link.ProviderId,
            ExternalAccountId: link.ExternalAccountId,
            RequestedBy: request.RequestedBy,
            Portfolio: portfolio,
            Activity: activity,
            Warnings: warnings,
            PassportScope: passportScope,
            LinkId: link.LinkId,
            ConnectionId: link.ConnectionId,
            Environment: link.Environment);
        await RecheckAsync(ct).ConfigureAwait(false);
        var (rawPath, passportSnapshot) = await RetainRawSnapshotAsync(raw, ct).ConfigureAwait(false);

        var projection = await BuildProjectionAsync(
            fundAccountId,
            link,
            attemptedAt,
            rawPath,
            portfolio,
            activity,
            warnings,
            ct).ConfigureAwait(false);
        projection = CarryForwardLastGoodState(
            projection with { AmountPassportSnapshot = passportSnapshot },
            await TryLoadPriorProjectionAsync(projection.FundAccountId, ct, projection.Link.ComparisonScope).ConfigureAwait(false),
            portfolioMissing: portfolio is null,
            activityMissing: activity is null,
            minorUnitRefused: minorUnitRefused);

        var retainedCash = MapCashTransactions(retainedActivity);
        var holdingTransfers = MapHoldingTransfers(activity, retainedActivity);
        if (coveredIntervals.Count > 0)
            projection = projection with { CashHistoryChecksum = CashHistoryChecksum(retainedCash, coveredIntervals, holdingTransfers) };

        await RecheckAsync(ct).ConfigureAwait(false);
        await PersistProjectionAsync(projection, ct).ConfigureAwait(false);
        if (portfolio is not null)
        {
            // Only an account report read in this attempt is a new observation; one carried
            // forward from an earlier sync has already been compared.
            await AppendAccountConditionAsync(projection.AccountState, ct).ConfigureAwait(false);
            await AppendMarginLoanObservationAsync(projection.AccountState, rawPath, ct).ConfigureAwait(false);
        }

        if (retainedActivity is not null)
        {
            await AppendActivityHistoryAsync(projection with
            {
                Fills = MapFills(retainedActivity.Fills),
                CashTransactions = retainedCash
            }, MapCorporateActions(activity, retainedActivity), coveredIntervals, holdingTransfers, ct).ConfigureAwait(false);
        }

        if (portfolio is { ComparisonOnly: false } &&
            _services.GetService<IAccountingPositionSnapshotCaptureService>() is { } accountingSnapshotCapture)
        {
            try
            {
                await accountingSnapshotCapture
                    .CaptureBrokerageSyncAsync(projection, portfolio.RetrievedAt, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                const string captureWarning =
                    "Accounting position-history capture failed; valuation and dividend schedules will remain blocked until a later successful sync.";
                LogProviderFailure("Accounting position-history capture", link.ProviderId, ex);
                projection = projection with
                {
                    Status = projection.Status with
                    {
                        Health = WorkstationBrokerageSyncHealth.Degraded,
                        LastError = captureWarning,
                        Warnings = projection.Status.Warnings.Append(captureWarning).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    }
                };
                await PersistProjectionAsync(projection, ct).ConfigureAwait(false);
            }
        }

        await RecordSharedSyncHistoryAsync(
            fundAccountId,
            link,
            projection.Status,
            attemptedAt,
            rawPath,
            projection.ProjectionPath,
            ct).ConfigureAwait(false);
        if (portfolio is { ComparisonOnly: false })
        {
            // Only a balance fetched in this attempt may be recorded as a balance snapshot; a
            // balance carried forward from an earlier sync is not a new observation.
            await EnrichSharedReadServicesAsync(fundAccountId, attemptedAt, projection, ct).ConfigureAwait(false);
        }

        return projection.Status;
    }

    public async Task<IReadOnlyList<FundAccountBrokeragePositionDto>> GetPositionsAsync(
        Guid fundAccountId, CancellationToken ct = default, string? tenantId = null, string? companyId = null)
    {
        var projection = await LoadProjectionAsync(fundAccountId, ct, tenantId, companyId).ConfigureAwait(false);
        return projection?.Positions ?? [];
    }

    public async Task<FundAccountBrokerageSyncActivityDto?> GetActivityAsync(Guid fundAccountId, CancellationToken ct = default,
        string? tenantId = null, string? companyId = null)
        => await LoadProjectionAsync(fundAccountId, ct, tenantId, companyId).ConfigureAwait(false);

    /// <summary>
    /// Every cash transaction a sync has observed for the account, deduplicated by provider
    /// transaction id and ordered by posting time. Unlike the current projection, which holds only
    /// the latest activity snapshot, this history keeps rows that later syncs no longer return.
    /// Empty when no activity has been retained or the history file cannot be read.
    /// </summary>
    public async Task<IReadOnlyList<FundAccountBrokerageCashTransactionDto>> GetCashTransactionHistoryAsync(
        Guid fundAccountId,
        CancellationToken ct = default)
        => (await LoadActivityHistoryForActiveLinkAsync(fundAccountId, ct).ConfigureAwait(false))?.CashTransactions ?? [];

    /// <summary>
    /// The current projection only when it was synced from the external account the fund account
    /// is linked to now. A relink updates the link at once but leaves the previous account's
    /// projection in place until the next sync, and that projection is not evidence about the
    /// newly linked account.
    /// </summary>
    public Task<FundAccountBrokerageSyncActivityDto?> GetActivityForActiveLinkAsync(
        Guid fundAccountId,
        CancellationToken ct = default)
        => LoadProjectionAsync(fundAccountId, ct);

    /// <summary>Every fill a sync has observed for the account, deduplicated by provider fill id.</summary>
    public async Task<IReadOnlyList<FundAccountBrokerageFillDto>> GetFillHistoryAsync(
        Guid fundAccountId,
        CancellationToken ct = default)
        => (await LoadActivityHistoryForActiveLinkAsync(fundAccountId, ct).ConfigureAwait(false))?.Fills ?? [];

    /// <summary>
    /// The retained history only when it belongs to the external account the fund account is
    /// linked to now. After a relink the old account's rows stay on disk until the next
    /// successful activity sync replaces them, and they are not the new account's activity.
    /// </summary>
    private async Task<BrokerageActivityHistory?> LoadActivityHistoryForActiveLinkAsync(
        Guid fundAccountId,
        CancellationToken ct)
    {
        var history = (await TryLoadActivityHistoryAsync(fundAccountId, ct).ConfigureAwait(false)).History;
        if (history is null)
        {
            return null;
        }

        var projection = await TryLoadPriorProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        return projection is not null && HistoryMatches(history, projection.Link) ? history : null;
    }

    public async Task<FundAccountBrokerageSyncActivityDto?> GetViewAsync(Guid fundAccountId, CancellationToken ct = default)
        => await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);

    public async Task<WorkstationBrokerageAccountLinkDto?> LinkAccountAsync(
        Guid fundAccountId,
        BrokerageAccountLinkRequestDto request,
        CancellationToken ct = default,
        string? tenantId = null, string? companyId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var account = await ResolveFundAccountAsync(fundAccountId, ct).ConfigureAwait(false);
        if (account is null
            || string.IsNullOrWhiteSpace(request.ProviderId)
            || string.IsNullOrWhiteSpace(request.ExternalAccountId))
        {
            return null;
        }

        var providerId = NormalizeProviderId(request.ProviderId);
        var externalAccountId = NormalizeOptional(request.ExternalAccountId);
        if (providerId is null || externalAccountId is null)
        {
            return null;
        }

        var link = new WorkstationBrokerageAccountLinkDto(
            FundAccountId: fundAccountId,
            ProviderId: providerId,
            ExternalAccountId: externalAccountId,
            DisplayName: string.IsNullOrWhiteSpace(request.DisplayName)
                ? account.DisplayName ?? $"{providerId}:{externalAccountId}"
                : request.DisplayName.Trim(),
            LinkedAt: _timeProvider.GetUtcNow(),
            LinkedBy: request.LinkedBy,
            AccountKind: request.AccountKind,
            ConnectionId: NormalizeOptional(request.ConnectionId))
        {
            LinkId = Guid.NewGuid(),
            ComparisonScope = ComparisonProvider(providerId)
                ? await BuildPassportScopeAsync(fundAccountId, tenantId, companyId, ct).ConfigureAwait(false) : null,
            Environment = NormalizeOptional(request.Environment)
                ?? LinkEnvironment(providerId, NormalizeOptional(request.ConnectionId), tenantId)
        };

        var liveSync = _services.GetService<LiveBrokeragePortfolioSyncService>();
        var gate = _accountGates.GetOrAdd(fundAccountId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!CanSaveBrokerageLink(link, tenantId) || !MatchesLinkOwner(link, tenantId, companyId)
                || await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false) is { } current && !MatchesLinkOwner(current, tenantId, companyId))
                return null;

            liveSync?.InvalidateAccountBinding(fundAccountId, providerId, externalAccountId, committed: false);
            // The immutable history record is written before the current-link pointer moves, so every
            // link the pointer ever named is in the history.
            await AppendLinkRecordAsync(link, ct).ConfigureAwait(false);
            await WriteJsonAsync(BuildLinkPath(fundAccountId), link, ct).ConfigureAwait(false);
            liveSync?.InvalidateAccountBinding(fundAccountId, providerId, externalAccountId);
        }
        finally
        {
            gate.Release();
        }
        return link;
    }

    public async Task<BrokerageHouseholdPortfolioDto> GetHouseholdAsync(
        string? providerId,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        CancellationToken ct = default,
        string? passportTenantId = null,
        string? passportCompanyId = null)
    {
        ArgumentNullException.ThrowIfNull(authorizeFundAccounts);
        ct.ThrowIfCancellationRequested();

        var providerFilter = NormalizeProviderId(providerId);
        var projectionRoot = Path.Combine(_options.RootDirectory, "projections");
        var projections = new List<FundAccountBrokerageSyncActivityDto>();
        if (Directory.Exists(projectionRoot))
        {
            var candidates = Directory
                .EnumerateFiles(projectionRoot, "current.json", SearchOption.AllDirectories)
                .Select(static path => new
                {
                    Path = path,
                    AccountDirectory = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path))
                })
                .Where(static candidate => Guid.TryParseExact(candidate.AccountDirectory, "N", out _))
                .Select(static candidate => new
                {
                    candidate.Path,
                    FundAccountId = Guid.ParseExact(candidate.AccountDirectory!, "N")
                })
                .ToArray();
            IReadOnlySet<Guid> authorizedFundAccounts = candidates.Length == 0
                ? new HashSet<Guid>()
                : await authorizeFundAccounts(
                        candidates.Select(static candidate => candidate.FundAccountId).Distinct().ToArray(),
                        ct)
                    .ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(authorizedFundAccounts);
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (!authorizedFundAccounts.Contains(candidate.FundAccountId))
                {
                    continue;
                }

                var projection = await ReadProjectionFileAsync(candidate.Path, ct).ConfigureAwait(false);
                if (projection is not null
                    && projection.FundAccountId == candidate.FundAccountId
                    && await IsForActiveLinkAsync(projection, ct).ConfigureAwait(false)
                    && MatchesHouseholdScope(projection, passportTenantId, passportCompanyId)
                    && (providerFilter is null || string.Equals(projection.Link.ProviderId, providerFilter, StringComparison.OrdinalIgnoreCase)))
                {
                    projections.Add(projection with { Status = RefreshStatus(projection.Status) });
                }
            }
        }

        var accounts = projections
            .OrderBy(static projection => projection.Link.AccountKind)
            .ThenBy(static projection => projection.Link.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(projection => new BrokerageHouseholdAccountDto(
                FundAccountId: projection.FundAccountId,
                ProviderId: projection.Link.ProviderId,
                ExternalAccountId: projection.Link.ExternalAccountId,
                DisplayName: projection.Link.DisplayName,
                AccountKind: projection.Link.AccountKind,
                Health: RefreshStatus(projection.Status).Health,
                Cash: projection.Balance?.Cash,
                Equity: projection.Balance?.Equity,
                BuyingPower: projection.Balance?.BuyingPower,
                Currency: ProviderCurrencyCodes.Canonicalize(projection.Balance?.Currency),
                SyncedAt: projection.SyncedAt,
                PositionCount: projection.Positions.Count,
                CashTransactionCount: projection.CashTransactions.Count,
                Warnings: projection.Status.Warnings,
                CashValue: BalanceValue(projection, projection.Balance?.Cash, "Cash"),
                EquityValue: BalanceValue(projection, projection.Balance?.Equity, "Equity"),
                BuyingPowerValue: BalanceValue(projection, projection.Balance?.BuyingPower, "BuyingPower"))
            { LinkId = projection.Link.LinkId, Environment = projection.Link.Environment, ComparisonAsOf = projection.Status.ComparisonAsOf })
            .ToArray();
        accounts = MarkDuplicateHouseholdLinks(accounts, projections);
        var positions = projections
            .SelectMany(projection => projection.Positions.Select((position, index) => new BrokerageHouseholdPositionDto(
                FundAccountId: projection.FundAccountId,
                ProviderId: projection.Link.ProviderId,
                ExternalAccountId: projection.Link.ExternalAccountId,
                AccountKind: projection.Link.AccountKind,
                Symbol: position.Symbol,
                Quantity: position.Quantity,
                AverageEntryPrice: position.AverageEntryPrice,
                MarketPrice: position.MarketPrice,
                MarketValue: position.MarketValue,
                UnrealizedPnl: position.UnrealizedPnl,
                AssetClass: position.AssetClass,
                Security: position.Security,
                Description: position.Description,
                PositionId: position.PositionId,
                Currency: position.Currency,
                QuantityValue: PositionValue(projection, position.Quantity, "SignedQuantity"),
                AverageEntryPriceValue: PositionValue(projection, position.AverageEntryPrice, "AverageEntryPrice", position.Currency),
                MarketPriceValue: ValuationValue(projection, position, position.MarketPrice, "MarketPrice"),
                MarketValueAmount: ValuationValue(projection, position, position.MarketValue, "MarketValue"),
                UnrealizedPnlValue: ValuationValue(projection, position, position.UnrealizedPnl, "UnrealizedPnl"),
                QuantityUnit: HouseholdQuantityUnit(projection.Link.ProviderId, position.AssetClass))
            {
                AccruedInterest = position.AccruedInterest,
                ComparisonAsOf = projection.Status.ComparisonAsOf,
                ValuationBasis = position.ValuationBasis,
                AmountPassports = BuildPositionReferences(projection, position, index, passportTenantId, passportCompanyId)
            }))
            .OrderBy(static position => position.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var warnings = new List<string>();
        if (projections.Count == 0)
            warnings.Add("No brokerage sync projections match the requested provider.");
        if (accounts.Any(static account => account.HasDuplicateLink))
            warnings.Add("Possible duplicate links. Check the fund mappings before combining these balances.");
        if (accounts.Where(static account => account.Currency is not null)
            .GroupBy(static account => account.Currency)
            .Any(HasMixedEnvironments))
            warnings.Add("Balances from different brokerage environments cannot be combined in the same currency total.");
        var unknownCurrency = accounts.Count(static account => account.Currency is null);
        if (unknownCurrency > 0)
            warnings.Add($"{unknownCurrency} account(s) did not report a balance currency and are excluded from household totals.");

        return new BrokerageHouseholdPortfolioDto(
            ProviderId: providerFilter ?? "all",
            AsOf: _timeProvider.GetUtcNow(),
            CurrencyTotals: BuildCurrencyTotals(accounts),
            Accounts: accounts,
            Positions: positions,
            Warnings: warnings);
    }

    private async Task<FundAccountBrokerageSyncActivityDto> BuildProjectionAsync(
        Guid fundAccountId,
        WorkstationBrokerageAccountLinkDto link,
        DateTimeOffset attemptedAt,
        string rawPath,
        BrokeragePortfolioSnapshotDto? portfolio,
        BrokerageActivitySnapshotDto? activity,
        IReadOnlyList<string> warnings,
        CancellationToken ct)
    {
        var missingSecurityCount = 0;
        var positions = new List<FundAccountBrokeragePositionDto>();
        foreach (var position in portfolio?.Positions ?? [])
        {
            ct.ThrowIfCancellationRequested();

            var security = await ResolveSecurityAsync(position.Symbol, ct).ConfigureAwait(false);
            if (security is null)
            {
                missingSecurityCount++;
            }

            positions.Add(new FundAccountBrokeragePositionDto(
                Symbol: position.Symbol,
                Quantity: position.Quantity,
                AverageEntryPrice: position.ReportedAverageEntryPrice,
                MarketPrice: position.ReportedMarketPrice,
                MarketValue: position.ReportedMarketValue,
                UnrealizedPnl: position.ReportedUnrealizedPnl,
                AssetClass: position.AssetClass,
                Security: security,
                Description: position.Description,
                PositionId: position.PositionId,
                Currency: position.Currency)
            {
                AccruedInterest = position.AccruedInterest,
                ComparisonAsOf = portfolio is { ComparisonOnly: true } ? portfolio.RetrievedAt : null,
                ValuationBasis = position.ValuationBasis.ToString()
            });
        }

        var statusWarnings = new List<string>(warnings);
        if (missingSecurityCount > 0)
        {
            statusWarnings.Add($"{missingSecurityCount} brokerage position(s) are not covered by Security Master.");
        }

        var hasPartialFailure = warnings.Count > 0;
        var health = hasPartialFailure || missingSecurityCount > 0
            ? WorkstationBrokerageSyncHealth.Degraded
            : WorkstationBrokerageSyncHealth.Healthy;
        var lastError = hasPartialFailure ? string.Join(" ", warnings) : null;
        if (portfolio is null && activity is null)
        {
            health = WorkstationBrokerageSyncHealth.Failed;
            lastError = lastError ?? "Brokerage sync returned no portfolio or activity snapshot.";
        }

        var status = new WorkstationBrokerageSyncStatusDto(
            FundAccountId: fundAccountId,
            ProviderId: link.ProviderId,
            ExternalAccountId: link.ExternalAccountId,
            Health: health,
            IsLinked: true,
            IsStale: false,
            LastAttemptedSyncAt: attemptedAt,
            LastSuccessfulSyncAt: portfolio is not null || activity is not null ? attemptedAt : null,
            LastError: lastError,
            PositionCount: positions.Count,
            OpenOrderCount: activity?.Orders.Count ?? 0,
            FillCount: activity?.Fills.Count ?? 0,
            CashTransactionCount: activity?.CashTransactions.Count ?? 0,
            SecurityMissingCount: missingSecurityCount,
            Warnings: statusWarnings,
            AccountKind: link.AccountKind)
        {
            Environment = link.Environment,
            LinkId = link.LinkId,
            PortfolioReceived = portfolio is not null,
            ComparisonAsOf = portfolio is { ComparisonOnly: true } ? portfolio.RetrievedAt : null,
            ActivityReceived = activity is not null,
            PortfolioComplete = portfolio is null ? null : portfolio.IsComplete && portfolio.Balance.Gaps == BrokerageBalanceGaps.None
                && portfolio.Positions.All(static row => row.Gaps == BrokeragePositionGaps.None),
            ActivityComplete = activity?.Cursor?.IsComplete,
            CashTransactionsSupported = portfolio is { ComparisonOnly: true } ? false : activity?.CashTransactionsSupported
        };

        if (status.ComparisonAsOf.HasValue)
            status = RefreshStatus(status);
        var projectionPath = BuildProjectionPath(fundAccountId);
        return new FundAccountBrokerageSyncActivityDto(
            FundAccountId: fundAccountId,
            Link: link,
            Status: status,
            Balance: portfolio?.Balance is null
                ? null
                : new FundAccountBrokerageBalanceSnapshotDto(
                    Cash: portfolio.Balance.ReportedCash,
                    Equity: portfolio.Balance.ReportedEquity,
                    BuyingPower: portfolio.Balance.ReportedBuyingPower,
                    Currency: ProviderCurrencyCodes.Canonicalize(portfolio.Balance.Currency) ?? string.Empty,
                    MarginBalance: portfolio.Balance.MarginBalance),
            Positions: positions,
            Orders: activity?.Orders
                .Select(static order => new FundAccountBrokerageOrderDto(
                    OrderId: order.OrderId,
                    ClientOrderId: order.ClientOrderId,
                    Symbol: order.Symbol,
                    Side: order.Side.ToString(),
                    Type: order.Type.ToString(),
                    Status: order.Status.ToString(),
                    Quantity: order.Quantity,
                    FilledQuantity: order.FilledQuantity,
                    LimitPrice: order.LimitPrice,
                    StopPrice: order.StopPrice,
                    CreatedAt: order.CreatedAt,
                    UpdatedAt: order.UpdatedAt))
                .ToArray() ?? [],
            Fills: MapFills(activity?.Fills ?? []),
            CashTransactions: MapCashTransactions(activity),
            SyncedAt: attemptedAt,
            RawSnapshotPath: rawPath,
            ProjectionPath: projectionPath,
            CorporateActions: activity?.CorporateActions?
                .Select(static action => new FundAccountBrokerageCorporateActionDto(
                    EventId: action.EventId,
                    EventType: action.EventType,
                    Symbol: action.Symbol,
                    EffectiveDate: action.EffectiveDate,
                    ExDate: action.ExDate,
                    Amount: action.Amount,
                    Quantity: action.Quantity,
                    Factor: action.Factor,
                    Currency: action.Currency,
                    Description: action.Description))
                .ToArray() ?? [])
        {
            AccountAliasDigests = ProviderAliasDigests(link, portfolio?.AccountSnapshot),
            PortfolioRetrievedAt = portfolio?.RetrievedAt,
            AccountState = IsComparison(status) ? null : BrokerReportedAccountState.From(fundAccountId, link, portfolio, attemptedAt)
        };
    }

    private static FundAccountBrokerageFillDto[] MapFills(IEnumerable<BrokerageFillSnapshotDto> fills) =>
        fills.Select(static fill => new FundAccountBrokerageFillDto(
            FillId: fill.FillId,
            OrderId: fill.OrderId,
            Symbol: fill.Symbol,
            Side: fill.Side.ToString(),
            Quantity: fill.Quantity,
            Price: fill.Price,
            FilledAt: fill.FilledAt,
            Venue: fill.Venue,
            Commission: fill.Commission,
            RealizedPnl: fill.RealizedPnl)).ToArray();

    private async Task PersistFailureProjectionAsync(
        Guid fundAccountId,
        WorkstationBrokerageAccountLinkDto link,
        WorkstationBrokerageSyncStatusDto status,
        DateTimeOffset attemptedAt,
        CancellationToken ct)
    {
        var projectionPath = BuildProjectionPath(fundAccountId);
        var projection = new FundAccountBrokerageSyncActivityDto(
            FundAccountId: fundAccountId,
            Link: link,
            Status: status,
            Balance: null,
            Positions: [],
            Orders: [],
            Fills: [],
            CashTransactions: [],
            SyncedAt: attemptedAt,
            RawSnapshotPath: string.Empty,
            ProjectionPath: projectionPath);
        projection = CarryForwardLastGoodState(
            projection,
            await TryLoadPriorProjectionAsync(projection.FundAccountId, ct, projection.Link.ComparisonScope).ConfigureAwait(false),
            portfolioMissing: true,
            activityMissing: true);

        await PersistProjectionAsync(projection, ct).ConfigureAwait(false);
    }

    private async Task<FundAccountBrokerageSyncActivityDto?> TryLoadPriorProjectionAsync(
        Guid fundAccountId, CancellationToken ct, AmountPassportScopeDto? owner = null)
    {
        try
        {
            return await LoadProjectionAsync(fundAccountId, ct, owner?.TenantId, owner?.CompanyId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // An unreadable prior projection must not block recording the current attempt.
            // The account id is left out of the message: code scanning treats it as sensitive,
            // and the exception already names the projection file that could not be read.
            _logger.LogWarning(
                ex,
                "Prior brokerage projection could not be read; nothing is carried forward.");
            return null;
        }
    }

    /// <summary>
    /// Keeps the last successfully synced state for whichever half of the sync produced no
    /// snapshot this attempt. A failed provider call is not evidence that the account is empty,
    /// so it must not overwrite the last good positions, balance, or activity with nothing, and
    /// a fully failed attempt must not erase when the account last synced successfully. A portfolio
    /// refused for stating a minor unit is the exception: its earlier balance and positions are dropped.
    /// </summary>
    internal static FundAccountBrokerageSyncActivityDto CarryForwardLastGoodState(
        FundAccountBrokerageSyncActivityDto current,
        FundAccountBrokerageSyncActivityDto? prior,
        bool portfolioMissing,
        bool activityMissing,
        bool minorUnitRefused = false)
    {
        if (minorUnitRefused)
        {
            // An earlier sync of this account may have read the same pence as pounds, and nothing in the
            // retained figures proves it did not. They stay in the raw snapshots and are not shown as current.
            current = current with { Status = current.Status with { IsStale = true } };
            portfolioMissing = false;
        }

        if (prior is null || (!portfolioMissing && !activityMissing))
        {
            return current;
        }

        // State synced for a different provider account is not this link's last good state.
        if (prior.FundAccountId != current.FundAccountId || !SameLink(prior.Link, current.Link)
            || !ConsistentProjection(current.FundAccountId, prior))
        {
            return current;
        }

        var priorSuccess = prior.Status.LastSuccessfulSyncAt;
        var asOf = priorSuccess?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "an earlier attempt";
        var warnings = new List<string>(current.Status.Warnings);
        var status = current.Status;
        var result = current;

        if (portfolioMissing && (prior.Balance is not null || prior.Positions.Count > 0))
        {
            // The broker's account statement is carried with the balance it belongs to; its own
            // ReportedAt still says when the broker was read.
            result = result with
            {
                Balance = prior.Balance,
                Positions = prior.Positions,
                AmountPassportSnapshot = prior.AmountPassportSnapshot,
                AccountAliasDigests = prior.AccountAliasDigests,
                PortfolioRetrievedAt = prior.PortfolioRetrievedAt,
                AccountState = prior.AccountState ?? result.AccountState
            };
            status = status with
            {
                ComparisonAsOf = prior.Status.ComparisonAsOf,
                PositionCount = prior.Positions.Count,
                SecurityMissingCount = prior.Status.SecurityMissingCount
            };
            warnings.Add($"Positions and balance are carried forward from the last successful sync ({asOf}); this attempt returned no portfolio snapshot.");
        }

        if (activityMissing
            && (prior.Orders.Count > 0 || prior.Fills.Count > 0 || prior.CashTransactions.Count > 0
                || prior.CorporateActions is { Count: > 0 }))
        {
            result = result with
            {
                Orders = prior.Orders,
                Fills = prior.Fills,
                CashTransactions = prior.CashTransactions,
                CorporateActions = prior.CorporateActions
            };
            status = status with
            {
                OpenOrderCount = prior.Status.OpenOrderCount,
                FillCount = prior.Fills.Count,
                CashTransactionCount = prior.CashTransactions.Count
            };
            warnings.Add($"Orders, fills, and cash activity are carried forward from the last successful sync ({asOf}); this attempt returned no activity snapshot.");
        }

        if ((portfolioMissing || minorUnitRefused) && activityMissing)
        {
            status = status with { LastSuccessfulSyncAt = priorSuccess };
        }

        // Carried-forward state is not a new observation. The projection's SyncedAt is this
        // attempt, and reconciliation judges provider freshness from SyncedAt and IsStale alone,
        // so without this flag repeatedly failing syncs would keep arbitrarily old balances and
        // positions passing as current provider evidence.
        if (!ReferenceEquals(result, current))
        {
            status = status with { IsStale = true };
        }

        return result with { Status = status with { Warnings = warnings } };
    }

    /// <summary>
    /// Merges the activity this sync observed into the account's retained history. Rows are keyed
    /// by provider id, so a repeated or overlapping sync adds nothing twice and a row the provider
    /// re-reports replaces its earlier copy. The history is supplementary evidence: a failure to
    /// read or write it is logged and never fails the sync or alters the projection.
    /// </summary>
    private async Task AppendActivityHistoryAsync(FundAccountBrokerageSyncActivityDto projection,
        IReadOnlyList<FundAccountBrokerageCorporateActionDto>? corporateActions,
        IReadOnlyList<BrokerageActivityCoverageDto> coveredIntervals,
        IReadOnlyList<RetainedHoldingTransfer>? holdingTransfers, CancellationToken ct)
    {
        try
        {
            var (existing, readable) = await TryLoadActivityHistoryAsync(projection.FundAccountId, ct).ConfigureAwait(false);
            if (!readable)
            {
                // Never overwrite a history that could not be read: it may still be recoverable.
                return;
            }

            // A relinked fund account starts a new history; rows from the previous external
            // account are not this account's activity.
            var sameAccount = existing is not null && HistoryMatches(existing, projection.Link);
            var fills = (sameAccount ? existing!.Fills : [])
                .Concat(projection.Fills)
                .GroupBy(static fill => fill.FillId, StringComparer.Ordinal)
                .Select(static group => group.Last())
                .OrderBy(static fill => fill.FilledAt)
                .ThenBy(static fill => fill.FillId, StringComparer.Ordinal)
                .ToArray();
            var cashTransactions = (sameAccount ? existing!.CashTransactions : [])
                .Concat(projection.CashTransactions)
                .GroupBy(static cash => cash.TransactionId, StringComparer.Ordinal)
                .Select(static group => group.Last())
                .OrderBy(static cash => cash.PostedAt)
                .ThenBy(static cash => cash.TransactionId, StringComparer.Ordinal)
                .ToArray();

            await WriteJsonAsync(
                BuildActivityHistoryPath(projection.FundAccountId),
                new BrokerageActivityHistory(
                    projection.FundAccountId,
                    projection.Link.ProviderId,
                    projection.Link.ExternalAccountId,
                    projection.SyncedAt,
                    fills,
                    cashTransactions,
                    projection.Link.ConnectionId,
                    projection.Link.Environment,
                    projection.Link.LinkId,
                    coveredIntervals,
                    MergeCorporateActions(sameAccount ? existing!.CorporateActions : null, corporateActions),
                    holdingTransfers),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Brokerage activity history could not be updated; the sync projection is unaffected.");
        }
    }

    private async Task<(BrokerageActivityHistory? History, bool Readable)> TryLoadActivityHistoryAsync(
        Guid fundAccountId,
        CancellationToken ct)
    {
        var path = BuildActivityHistoryPath(fundAccountId);
        if (!File.Exists(path))
        {
            return (null, true);
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var history = await JsonSerializer
                .DeserializeAsync<BrokerageActivityHistory>(stream, JsonOptions, ct)
                .ConfigureAwait(false);
            if (history?.CashTransactions is null || history.Fills is null
                || history.CashTransactions.Any(static row => row is null || string.IsNullOrWhiteSpace(row.TransactionId))
                || history.Fills.Any(static row => row is null || string.IsNullOrWhiteSpace(row.FillId))
                || history.HoldingTransfers?.Any(static row => row is null) == true)
                return (null, false);
            return (history, true);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Brokerage activity history could not be read.");
            return (null, false);
        }
    }

    private async Task PersistProjectionAsync(FundAccountBrokerageSyncActivityDto projection, CancellationToken ct)
    {
        await WriteJsonAsync(projection.ProjectionPath, projection, ct).ConfigureAwait(false);
        await WriteJsonAsync(
            BuildCursorPath(projection.FundAccountId),
            new BrokerageSyncCursor(
                FundAccountId: projection.FundAccountId,
                ProviderId: projection.Link.ProviderId,
                ExternalAccountId: projection.Link.ExternalAccountId,
                LastAttemptedSyncAt: projection.Status.LastAttemptedSyncAt,
                LastSuccessfulSyncAt: projection.Status.LastSuccessfulSyncAt,
                LastRawSnapshotPath: projection.RawSnapshotPath,
                LastProjectionPath: projection.ProjectionPath),
            ct).ConfigureAwait(false);
    }

    private async Task RecordSharedSyncHistoryAsync(
        Guid fundAccountId,
        WorkstationBrokerageAccountLinkDto? link,
        WorkstationBrokerageSyncStatusDto status,
        DateTimeOffset attemptedAt,
        string? rawPath,
        string? projectionPath,
        CancellationToken ct)
    {
        // An observation for comparison cannot renew operational readiness or close coverage.
        if (IsComparison(status))
            return;

        var management = _services.GetService<IAccountManagementService>();
        var fundAccountService = _services.GetService<IFundAccountService>();
        if (management is null && fundAccountService is null)
        {
            return;
        }

        var syncStatus = status.Health switch
        {
            WorkstationBrokerageSyncHealth.Healthy => AccountSyncStatusDto.Succeeded,
            WorkstationBrokerageSyncHealth.Degraded or WorkstationBrokerageSyncHealth.Stale => AccountSyncStatusDto.Degraded,
            WorkstationBrokerageSyncHealth.Failed => AccountSyncStatusDto.Failed,
            WorkstationBrokerageSyncHealth.Unlinked => AccountSyncStatusDto.Failed,
            _ => AccountSyncStatusDto.Failed
        };
        var providerLinkStatus = status.Health switch
        {
            WorkstationBrokerageSyncHealth.Healthy => AccountProviderLinkStatusDto.Verified,
            WorkstationBrokerageSyncHealth.Degraded => AccountProviderLinkStatusDto.Degraded,
            WorkstationBrokerageSyncHealth.Stale => AccountProviderLinkStatusDto.Linked,
            WorkstationBrokerageSyncHealth.Unlinked => AccountProviderLinkStatusDto.NotLinked,
            WorkstationBrokerageSyncHealth.Failed => ClassifyProviderLinkFailure(status.LastError, status.Warnings),
            _ => AccountProviderLinkStatusDto.SyncFailed
        };
        var completedAt = status.LastSuccessfulSyncAt ?? status.LastAttemptedSyncAt ?? attemptedAt;
        var freshUntil = syncStatus is AccountSyncStatusDto.Succeeded or AccountSyncStatusDto.Degraded
            ? completedAt.Add(_options.StaleAfter)
            : (DateTimeOffset?)null;

        var request = new RecordAccountSyncHistoryRequest(
            AccountId: fundAccountId,
            Capability: "brokerage-sync",
            Status: syncStatus,
            ProviderLinkStatus: providerLinkStatus,
            ProviderId: link?.ProviderId ?? status.ProviderId,
            ExternalAccountId: link?.ExternalAccountId ?? status.ExternalAccountId,
            AttemptedAt: status.LastAttemptedSyncAt ?? attemptedAt,
            CompletedAt: completedAt,
            FreshUntil: freshUntil,
            FailureKind: syncStatus == AccountSyncStatusDto.Failed
                ? ClassifyFailureKind(status.LastError, status.Warnings)
                : AccountSyncFailureKindDto.None,
            FailureMessage: syncStatus == AccountSyncStatusDto.Failed ? status.LastError ?? status.Warnings.FirstOrDefault() : null,
            CorrelationId: BuildSyncCorrelationId(fundAccountId, link, status, attemptedAt),
            RequestedBy: link?.LinkedBy,
            RawEvidencePath: rawPath,
            ProjectionEvidencePath: projectionPath,
            SecurityMissingCount: status.SecurityMissingCount,
            Warnings: status.Warnings);

        try
        {
            if (management is not null)
            {
                await management.RecordSyncHistoryAsync(request, ct).ConfigureAwait(false);
                return;
            }

            await fundAccountService!.RecordSyncHistoryAsync(request, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(
                "Brokerage sync history could not be recorded; failure type {FailureType}",
                ex.GetType().Name);
        }
    }

    private static string BuildSyncCorrelationId(
        Guid fundAccountId,
        WorkstationBrokerageAccountLinkDto? link,
        WorkstationBrokerageSyncStatusDto status,
        DateTimeOffset attemptedAt)
        => string.Join(
            "|",
            "brokerage-sync",
            fundAccountId.ToString("N"),
            link?.ProviderId ?? status.ProviderId ?? "unlinked",
            link?.ExternalAccountId ?? status.ExternalAccountId ?? "unlinked",
            link?.LinkId?.ToString("N") ?? link?.Environment ?? "unscoped",
            attemptedAt.UtcDateTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static AccountProviderLinkStatusDto ClassifyProviderLinkFailure(
        string? error,
        IReadOnlyList<string> warnings)
    {
        var text = BuildFailureText(error, warnings);
        if (text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || text.Contains("401", StringComparison.OrdinalIgnoreCase)
            || text.Contains("reauthor", StringComparison.OrdinalIgnoreCase))
        {
            return AccountProviderLinkStatusDto.Unauthorized;
        }

        if (text.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || text.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || text.Contains("token", StringComparison.OrdinalIgnoreCase))
        {
            return AccountProviderLinkStatusDto.Expired;
        }

        if (text.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not registered", StringComparison.OrdinalIgnoreCase))
        {
            return AccountProviderLinkStatusDto.Unsupported;
        }

        return AccountProviderLinkStatusDto.SyncFailed;
    }

    private static AccountSyncFailureKindDto ClassifyFailureKind(
        string? error,
        IReadOnlyList<string> warnings)
    {
        var text = BuildFailureText(error, warnings);
        if (text.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || text.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || text.Contains("token", StringComparison.OrdinalIgnoreCase))
        {
            return AccountSyncFailureKindDto.CredentialMissing;
        }

        if (text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || text.Contains("401", StringComparison.OrdinalIgnoreCase)
            || text.Contains("403", StringComparison.OrdinalIgnoreCase))
        {
            return AccountSyncFailureKindDto.Unauthorized;
        }

        if (text.Contains("rate", StringComparison.OrdinalIgnoreCase)
            || text.Contains("429", StringComparison.OrdinalIgnoreCase))
        {
            return AccountSyncFailureKindDto.RateLimited;
        }

        if (text.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            return AccountSyncFailureKindDto.Timeout;
        }

        if (text.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not registered", StringComparison.OrdinalIgnoreCase))
        {
            return AccountSyncFailureKindDto.Unsupported;
        }

        return AccountSyncFailureKindDto.Unknown;
    }

    private static string BuildFailureText(string? error, IReadOnlyList<string> warnings)
        => string.Join(" ", warnings.Prepend(error ?? string.Empty));

    private async Task EnrichSharedReadServicesAsync(
        Guid fundAccountId,
        DateTimeOffset attemptedAt,
        FundAccountBrokerageSyncActivityDto projection,
        CancellationToken ct)
    {
        if (projection.Balance is not { Cash: { } cash, Equity: { } equity })
        {
            return;
        }

        var asOfDate = DateOnly.FromDateTime(attemptedAt.UtcDateTime);
        var source = BalanceSource(projection.Link);
        var externalReference = projection.Link.ExternalAccountId;
        // Provider equity already includes its position accruals. Separate them only when every
        // component has an explicit value in the balance currency; retain the full remainder
        // when the allocation is unknown, without inferring currency or an FX conversion.
        decimal? accruedInterest = projection.Positions.All(position =>
                position.AccruedInterest.HasValue
                && SameUnit(position.Currency, projection.Balance.Currency))
            ? projection.Positions.Sum(static position => position.AccruedInterest!.Value)
            : null;
        var securitiesMarketValue = equity - cash - (accruedInterest ?? 0m);
        var latestSnapshot = await GetLatestBalanceSnapshotAsync(fundAccountId, ct).ConfigureAwait(false);
        var isDuplicateSnapshot = latestSnapshot is not null
            && latestSnapshot.AsOfDate == asOfDate
            && string.Equals(latestSnapshot.Source, source, StringComparison.OrdinalIgnoreCase)
            && string.Equals(latestSnapshot.ExternalReference, externalReference, StringComparison.Ordinal)
            && latestSnapshot.Currency == projection.Balance.Currency
            && latestSnapshot.CashBalance == cash
            && latestSnapshot.SecuritiesMarketValue == securitiesMarketValue
            && latestSnapshot.AccruedInterest == accruedInterest;

        if (isDuplicateSnapshot)
        {
            return;
        }

        var snapshotRecorded = await RecordBalanceSnapshotAsync(
            new RecordAccountBalanceSnapshotRequest(
                AccountId: fundAccountId,
                AsOfDate: asOfDate,
                Currency: projection.Balance.Currency,
                CashBalance: cash,
                SecuritiesMarketValue: securitiesMarketValue,
                AccruedInterest: accruedInterest,
                PendingSettlement: 0m,
                Source: source,
                RecordedBy: projection.Link.LinkedBy ?? "brokerage-sync",
                ExternalReference: externalReference),
            ct).ConfigureAwait(false);

        if (!snapshotRecorded)
        {
            return;
        }

        await ReconcileAccountAsync(
            new ReconcileAccountRequest(
                fundAccountId,
                DateOnly.FromDateTime(attemptedAt.UtcDateTime),
                projection.Link.LinkedBy ?? "brokerage-sync"),
            ct).ConfigureAwait(false);
    }

    private static bool HasDisjointBalanceComponents(string? source)
        // Historical brokerage rows embedded accrual in securities; their performance arithmetic
        // remains unchanged. Only this explicit source version adds the separate component.
        => source is not null
            && source.Length > BrokerageBalanceSourcePrefix.Length + DisjointBalanceSourceSuffix.Length
            && source.StartsWith(BrokerageBalanceSourcePrefix, StringComparison.Ordinal)
            && source.EndsWith(DisjointBalanceSourceSuffix, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(source[BrokerageBalanceSourcePrefix.Length..^DisjointBalanceSourceSuffix.Length]);

    private async Task<FundAccountBrokerageSyncActivityDto?> LoadProjectionAsync(Guid fundAccountId, CancellationToken ct,
        string? tenantId = null, string? companyId = null)
    {
        var path = BuildProjectionPath(fundAccountId);
        if (!File.Exists(path))
        {
            return null;
        }

        var projection = await ReadProjectionFileAsync(path, ct).ConfigureAwait(false);
        if (projection?.Link is not { } link || !MatchesLinkOwner(link, tenantId, companyId))
            return null;
        if (projection.Status?.ComparisonAsOf is not null)
            projection = projection with { Status = RefreshStatus(projection.Status) };
        return projection is not null && projection.FundAccountId == fundAccountId
            && await IsForActiveLinkAsync(projection, ct).ConfigureAwait(false) ? projection : null;
    }

    private async Task<FundAccountBrokerageSyncActivityDto?> ReadProjectionFileAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<FundAccountBrokerageSyncActivityDto>(stream, JsonOptions, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Skipping unreadable brokerage projection {Path}", path);
            return null;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Skipping locked brokerage projection {Path}", path);
            return null;
        }
    }

    private async Task<WorkstationBrokerageAccountLinkDto?> LoadLinkAsync(Guid fundAccountId, CancellationToken ct)
    {
        var path = BuildLinkPath(fundAccountId);
        if (!File.Exists(path))
        {
            return null;
        }

        await using var stream = File.OpenRead(path);
        var link = await JsonSerializer.DeserializeAsync<WorkstationBrokerageAccountLinkDto>(stream, JsonOptions, ct).ConfigureAwait(false);
        if (link is null || link.FundAccountId != fundAccountId || string.IsNullOrWhiteSpace(link.ProviderId)
            || string.IsNullOrWhiteSpace(link.ExternalAccountId))
            throw new InvalidDataException("The brokerage account link is invalid.");
        return link;
    }

    private static IEnumerable<FundAccountBrokerageCashTransactionDto> FilterCashTransactions(
        FundAccountBrokerageSyncActivityDto? projection,
        DateOnly? from,
        DateOnly? to)
    {
        if (projection is null)
        {
            return [];
        }

        return projection.CashTransactions.Where(transaction =>
        {
            var date = DateOnly.FromDateTime(transaction.PostedAt.UtcDateTime);
            return (!from.HasValue || date >= from.Value)
                && (!to.HasValue || date <= to.Value);
        });
    }

    private static BrokerageCashFlowEntryDto ToCashFlowEntry(FundAccountBrokerageCashTransactionDto transaction)
        => new(
            TransactionId: transaction.TransactionId,
            TransactionType: transaction.TransactionType,
            Category: transaction.CanonicalCategory ?? CategorizeCashTransaction(transaction.TransactionType, transaction.Description),
            Amount: transaction.Amount,
            Currency: transaction.Currency,
            PostedAt: transaction.PostedAt,
            Symbol: transaction.Symbol,
            Description: transaction.Description)
        {
            CategoryInferredFromText = transaction.CanonicalCategory is null
        };

    private static string CategorizeCashTransaction(string transactionType, string? description)
    {
        // Legacy observations have no typed event. A known code takes precedence over
        // free text such as "Dividend account funding" on a deposit.
        switch (transactionType?.Trim().ToUpperInvariant())
        {
            case "DEPOSIT" or "ACH_IN":
                return "Deposit";
            case "WITHDRAWAL" or "WITHDRAW" or "ACH_OUT":
                return "Withdrawal";
            case "TRANSFER":
                return "Transfer";
            case "DIV" or "DIVIDEND":
                return "Dividend";
            case "INTEREST":
                return "Interest";
            case "FEE" or "COMMISSION":
                return "Fee";
            // Without these, "BUY" of a dividend fund would be read as a dividend from its name.
            case "TRADE" or "FILL" or "BUY" or "SELL":
                return "Trade";
            case "OPTION" or "PREMIUM":
                return "Option Premium";
        }

        if (NamedDistribution(transactionType) is { } named)
            return named;

        var value = $"{transactionType} {description}".ToUpperInvariant();
        if (value.Contains("DIV", StringComparison.Ordinal) || value.Contains("DIVIDEND", StringComparison.Ordinal))
        {
            return "Dividend";
        }

        if (value.Contains("INTEREST", StringComparison.Ordinal))
        {
            return "Interest";
        }

        if (value.Contains("FEE", StringComparison.Ordinal) || value.Contains("COMM", StringComparison.Ordinal))
        {
            return "Fee";
        }

        if (value.Contains("DEPOSIT", StringComparison.Ordinal) || value.Contains("ACH_IN", StringComparison.Ordinal))
        {
            return "Deposit";
        }

        if (value.Contains("WITHDRAW", StringComparison.Ordinal) || value.Contains("ACH_OUT", StringComparison.Ordinal))
        {
            return "Withdrawal";
        }

        if (value.Contains("OPTION", StringComparison.Ordinal) || value.Contains("PREMIUM", StringComparison.Ordinal))
        {
            return "Option Premium";
        }

        if (value.Contains("TRADE", StringComparison.Ordinal) || value.Contains("FILL", StringComparison.Ordinal))
        {
            return "Trade";
        }

        if (value.Contains("TRANSFER", StringComparison.Ordinal))
        {
            return "Transfer";
        }

        return "Other";
    }

    private async Task<WorkstationBrokerageAccountLinkDto?> ResolveLinkAsync(
        Guid fundAccountId,
        WorkstationBrokerageSyncRunRequestDto? request,
        CancellationToken ct)
    {
        var persistedLink = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false);
        if (persistedLink is not null)
            return persistedLink;
        if (Directory.Exists(BuildLinkHistoryDirectory(fundAccountId)))
            return null;

        var prior = await TryLoadPriorProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        if (prior is not null)
            return prior.Link;

        var requestProviderId = NormalizeProviderId(request?.ProviderId);
        var requestExternalAccountId = NormalizeOptional(request?.ExternalAccountId);
        if (requestProviderId is not null && requestExternalAccountId is not null)
        {
            var requestedAccount = await ResolveFundAccountAsync(fundAccountId, ct).ConfigureAwait(false);
            return new WorkstationBrokerageAccountLinkDto(
                FundAccountId: fundAccountId,
                ProviderId: requestProviderId,
                ExternalAccountId: requestExternalAccountId,
                DisplayName: requestedAccount?.DisplayName ?? $"{requestProviderId}:{requestExternalAccountId}",
                LinkedAt: _timeProvider.GetUtcNow(),
                LinkedBy: request?.RequestedBy,
                AccountKind: request?.AccountKind ?? BrokerageAccountKindDto.Unknown)
            {
                Environment = AdapterEnvironment(requestProviderId)
            };
        }

        var account = await ResolveFundAccountAsync(fundAccountId, ct).ConfigureAwait(false);
        if (account is null)
        {
            return null;
        }

        var providerId = NormalizeProviderId(account.Institution)
            ?? _options.DefaultProviderId;
        var externalAccountId = NormalizeOptional(account.CustodianDetails?.SubAccountNumber)
            ?? NormalizeOptional(account.PortfolioId)
            ?? NormalizeOptional(account.AccountCode);

        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(externalAccountId))
        {
            return null;
        }

        return new WorkstationBrokerageAccountLinkDto(
            FundAccountId: fundAccountId,
            ProviderId: providerId,
            ExternalAccountId: externalAccountId,
            DisplayName: account.DisplayName ?? $"{providerId}:{externalAccountId}",
            LinkedAt: _timeProvider.GetUtcNow(),
            LinkedBy: request?.RequestedBy,
            AccountKind: request?.AccountKind ?? BrokerageAccountKindDto.Unknown)
        {
            Environment = AdapterEnvironment(providerId)
        };
    }

    private async Task<IReadOnlyList<AccountBalanceSnapshotDto>> GetBalanceHistoryAsync(
        Guid fundAccountId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct)
    {
        if (_services.GetService<IAccountQueryService>() is { } query)
        {
            return await query.GetBalanceTimelineAsync(fundAccountId, from, to, ct).ConfigureAwait(false);
        }

        if (_services.GetService<IFundAccountService>() is { } fundAccountService)
        {
            return await fundAccountService.GetBalanceHistoryAsync(fundAccountId, from, to, ct).ConfigureAwait(false);
        }

        return [];
    }

    private async Task<AccountBalanceSnapshotDto?> GetLatestBalanceSnapshotAsync(Guid fundAccountId, CancellationToken ct)
    {
        if (_services.GetService<IAccountQueryService>() is { } query)
        {
            return await query.GetLatestBalanceSnapshotAsync(fundAccountId, ct).ConfigureAwait(false);
        }

        if (_services.GetService<IFundAccountService>() is { } fundAccountService)
        {
            return await fundAccountService.GetLatestBalanceSnapshotAsync(fundAccountId, ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<bool> RecordBalanceSnapshotAsync(RecordAccountBalanceSnapshotRequest request, CancellationToken ct)
    {
        if (_services.GetService<IAccountManagementService>() is { } management)
        {
            await management.RecordBalanceSnapshotAsync(request, ct).ConfigureAwait(false);
            return true;
        }

        if (_services.GetService<IFundAccountService>() is { } fundAccountService)
        {
            await fundAccountService.RecordBalanceSnapshotAsync(request, ct).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private async Task ReconcileAccountAsync(ReconcileAccountRequest request, CancellationToken ct)
    {
        if (_services.GetService<IAccountManagementService>() is { } management)
        {
            await management.ReconcileAccountAsync(request, ct).ConfigureAwait(false);
            return;
        }

        if (_services.GetService<IFundAccountService>() is { } fundAccountService)
        {
            await fundAccountService.ReconcileAccountAsync(request, ct).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<AccountSummaryDto>> ListFundAccountsAsync(CancellationToken ct)
    {
        if (_services.GetService<IAccountQueryService>() is { } query)
        {
            return await query.ListAccountsAsync(null, null, null, ct).ConfigureAwait(false);
        }

        if (_services.GetService<IFundAccountService>() is { } fundAccountService)
        {
            return await fundAccountService.QueryAccountsAsync(new AccountStructureQuery(), ct).ConfigureAwait(false);
        }

        return [];
    }

    private async Task<AccountSummaryDto?> ResolveFundAccountAsync(Guid fundAccountId, CancellationToken ct)
    {
        if (_services.GetService<IAccountQueryService>() is { } query)
        {
            return await query.GetAccountAsync(fundAccountId, ct).ConfigureAwait(false);
        }

        if (_services.GetService<IFundAccountService>() is { } fundAccountService)
        {
            return await fundAccountService.GetAccountAsync(fundAccountId, ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<WorkstationSecurityReference?> ResolveSecurityAsync(string symbol, CancellationToken ct)
    {
        var lookup = _services.GetService(typeof(ISecurityReferenceLookup)) as ISecurityReferenceLookup;
        if (lookup is null || string.IsNullOrWhiteSpace(symbol))
        {
            return null;
        }

        return await lookup.GetBySymbolAsync(symbol, ct).ConfigureAwait(false);
    }

    private WorkstationBrokerageSyncStatusDto UnlinkedStatus(Guid fundAccountId, string warning) => new(
        FundAccountId: fundAccountId,
        ProviderId: null,
        ExternalAccountId: null,
        Health: WorkstationBrokerageSyncHealth.Unlinked,
        IsLinked: false,
        IsStale: true,
        LastAttemptedSyncAt: null,
        LastSuccessfulSyncAt: null,
        LastError: null,
        PositionCount: 0,
        OpenOrderCount: 0,
        FillCount: 0,
        CashTransactionCount: 0,
        SecurityMissingCount: 0,
        Warnings: [warning]);

    private static WorkstationBrokerageSyncStatusDto FailedStatus(
        Guid fundAccountId,
        WorkstationBrokerageAccountLinkDto link,
        DateTimeOffset attemptedAt,
        string error) => new(
            FundAccountId: fundAccountId,
            ProviderId: link.ProviderId,
            ExternalAccountId: link.ExternalAccountId,
            Health: WorkstationBrokerageSyncHealth.Failed,
            IsLinked: true,
            IsStale: true,
            LastAttemptedSyncAt: attemptedAt,
            LastSuccessfulSyncAt: null,
            LastError: error,
            PositionCount: 0,
            OpenOrderCount: 0,
            FillCount: 0,
            CashTransactionCount: 0,
            SecurityMissingCount: 0,
            Warnings: [error],
            AccountKind: link.AccountKind)
        {
            Environment = link.Environment,
            LinkId = link.LinkId,
            PortfolioReceived = false,
            ActivityReceived = false
        };

    private static string? NormalizeProviderId(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        return providerId.Trim().ToLowerInvariant();
    }

    private void LogProviderFailure(string operation, string providerId, Exception exception)
    {
        // Provider calls are scoped by an external account identifier, and provider exceptions may
        // echo that IBAN, bank id, or broker account number. Log only stable, non-account context;
        // passing the original exception object would reintroduce the identifier through its text.
        _logger.LogWarning(
            "{Operation} failed for provider {ProviderId}; failure type {FailureType}",
            operation,
            providerId,
            exception.GetType().Name);
    }

    // A provider exception can contain an entire URL, response body or credential. Classify
    // privately and publish only fixed guidance, including in retained warnings and history.
    private static string SanitizeProviderFailureMessage(Exception exception)
    {
        if (exception is MinorUnitPortfolioException)
            return exception.Message;
        if (exception.Message == "Alpaca credentials are missing.")
            return "Alpaca credentials are missing.";
        if (exception.Message.Contains("more than five minutes after server projection sync time", StringComparison.Ordinal))
            return "Portfolio timestamp is more than five minutes after server projection sync time. Check the provider clock.";
        if (exception is TimeoutException)
            return "Provider request timed out.";
        return ClassifyFailureKind(exception.Message, []) switch
        {
            AccountSyncFailureKindDto.CredentialMissing => "Check provider credentials and retry.",
            AccountSyncFailureKindDto.Unauthorized => "Unauthorized provider access. Check the account grant.",
            AccountSyncFailureKindDto.RateLimited => "Provider rate limit reached. Retry later.",
            AccountSyncFailureKindDto.Timeout => "Provider request timed out.",
            AccountSyncFailureKindDto.Unsupported => "Unsupported provider capability.",
            _ => "Unable to verify provider evidence. Check account identity, currency and source availability."
        };
    }

    internal async Task<bool> MatchesStudyLinkAsync(WorkstationBrokerageSyncStatusDto expected,
        BrokeragePortfolioSnapshotDto? observation, CancellationToken ct)
    {
        var link = await LoadLinkAsync(expected.FundAccountId, ct).ConfigureAwait(false);
        if (link is null || link.LinkId is null || link.LinkId == Guid.Empty || link.LinkId != expected.LinkId ||
            link.FundAccountId != expected.FundAccountId || link.ProviderId != expected.ProviderId ||
            link.ExternalAccountId != expected.ExternalAccountId || link.Environment != expected.Environment)
            return false;
        if (observation != null)
            ValidatePortfolioSnapshot(link, observation, _timeProvider.GetUtcNow());
        return true;
    }

    // Read-only observations do not import accounting rows or establish execution readiness.
    internal async Task<BrokeragePortfolioSnapshotDto> ObserveForStudyAsync(
        Guid account, string provider, string external, CancellationToken ct)
    {
        var link = await ResolveLinkAsync(account, null, ct).ConfigureAwait(false);
        if (link is null || !string.Equals(link.ProviderId, provider, StringComparison.OrdinalIgnoreCase)
            || link.ExternalAccountId != external || !_portfolioAdapters.TryGetValue(provider, out var adapter))
            throw new InvalidOperationException("A matching linked portfolio adapter is required.");
        var snapshot = await adapter.GetPortfolioSnapshotAsync(external, ct).ConfigureAwait(false);
        ValidatePortfolioSnapshot(link, snapshot, _timeProvider.GetUtcNow());
        return snapshot;
    }

    private static void ValidatePortfolioSnapshot(
        WorkstationBrokerageAccountLinkDto link,
        BrokeragePortfolioSnapshotDto snapshot,
        DateTimeOffset projectionSyncedAt)
    {
        if (snapshot is null)
        {
            throw new InvalidOperationException("Portfolio adapter returned no snapshot.");
        }

        if (snapshot.Account is null)
        {
            throw new InvalidOperationException("Portfolio snapshot does not identify its brokerage account.");
        }

        if (snapshot.RetrievedAt == default)
        {
            throw new InvalidOperationException("Portfolio snapshot retrieved timestamp is required for accounting capture.");
        }

        if (snapshot.RetrievedAt > projectionSyncedAt.Add(MaximumProviderFutureSkew))
        {
            throw new InvalidOperationException(
                $"Portfolio snapshot retrieved timestamp '{snapshot.RetrievedAt:O}' is more than five minutes after server projection sync time '{projectionSyncedAt:O}'. Inspect the provider clock, timezone, or timestamp-unit mapping.");
        }

        if (!string.Equals(
                snapshot.Account.ProviderId?.Trim(),
                link.ProviderId.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Portfolio snapshot provider '{snapshot.Account.ProviderId}' does not match requested provider '{link.ProviderId}'.");
        }

        if (!string.Equals(
                snapshot.Account.AccountId,
                link.ExternalAccountId,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Portfolio snapshot account does not match the requested brokerage account.");
        }

        if (snapshot.Balance is null)
        {
            throw new InvalidOperationException("Portfolio snapshot does not include a balance.");
        }

        if (snapshot.AccountSnapshot is { } nested && (!SameProvider(nested.ProviderId, link.ProviderId)
            || nested.AccountId != link.ExternalAccountId
            || !SameUnit(nested.ReportedCurrency, snapshot.Balance.ReportedCurrency)))
            throw new InvalidOperationException("The broker's nested account evidence does not match the linked account.");
        var sourceEnvironment = snapshot.Account.Metadata?.GetValueOrDefault("environment");
        var nestedEnvironment = snapshot.AccountSnapshot?.SourceAttributes?.GetValueOrDefault("environment");
        if (sourceEnvironment != link.Environment || nestedEnvironment is not null && nestedEnvironment != link.Environment)
            throw new InvalidOperationException("The portfolio environment does not match the linked environment.");

        var accountCurrency = snapshot.Account.Currency?.Trim();
        var balanceCurrency = snapshot.Balance.ReportedCurrency?.Trim();
        // Cash, equity and buying power share one currency and are added to the position values, so a
        // minor unit anywhere is refused rather than captured into a book as a major-currency amount.
        if (new[] { accountCurrency, balanceCurrency }.Any(StatesMinorUnit))
            throw new MinorUnitPortfolioException("The broker states the account balance in a minor unit such as pence.");
        if (snapshot.Positions.Count(position => StatesMinorUnit(position.Currency)) is > 0 and var minorPositions)
            throw new MinorUnitPortfolioException($"The broker states {minorPositions} position(s) in a minor unit such as pence.");

        if (string.IsNullOrWhiteSpace(accountCurrency) || CashCurrency(balanceCurrency) is null)
        {
            throw new InvalidOperationException(
                "Portfolio snapshot account and balance currencies are required for accounting capture.");
        }

        if (!SameUnit(accountCurrency, balanceCurrency))
        {
            throw new InvalidOperationException(
                $"Portfolio snapshot account currency '{accountCurrency}' does not match balance currency '{balanceCurrency}'.");
        }

        if (snapshot.Positions is null)
        {
            throw new InvalidOperationException("Portfolio snapshot position collection is missing.");
        }

        var mismatchedPosition = snapshot.Positions.FirstOrDefault(position =>
            !string.IsNullOrWhiteSpace(position.Currency) &&
            !SameUnit(position.Currency, balanceCurrency));
        if (mismatchedPosition is not null)
        {
            throw new InvalidOperationException(
                $"Portfolio snapshot position '{mismatchedPosition.Symbol}' currency '{mismatchedPosition.Currency}' does not match balance currency '{balanceCurrency}'.");
        }
    }

    private static bool StatesMinorUnit(string? currency)
        => !ProviderCurrencyCodes.TryNormalizeMajorUnit(currency, out _, out _);

    /// <summary>A portfolio refused because it states a minor unit. The message is fixed text, safe to show.</summary>
    private sealed class MinorUnitPortfolioException(string reason) : InvalidOperationException(
        $"{reason} No balance or position was taken in, because the amounts could be read 100 times too large. "
        + "Earlier synced figures are withdrawn here, since they may have been read that way. "
        + "Balances already saved from this feed still appear in other views, so check them before relying on them. "
        + "Set the broker feed to report major currency units, then sync again.");

    /// <summary>Compares two stated codes by unit: GBp and GBP differ, usd and USD do not.</summary>
    private static bool SameUnit(string? left, string? right)
        => string.Equals(ProviderCurrencyCodes.Canonicalize(left), ProviderCurrencyCodes.Canonicalize(right), StringComparison.Ordinal);

    private string BuildProjectionPath(Guid fundAccountId)
        => Path.Combine(_options.RootDirectory, "projections", fundAccountId.ToString("N"), "current.json");

    private string BuildLinkPath(Guid fundAccountId)
        => Path.Combine(_options.RootDirectory, "links", $"{fundAccountId:N}.json");

    private string BuildActivityHistoryPath(Guid fundAccountId)
        => Path.Combine(_options.RootDirectory, "activity-history", $"{fundAccountId:N}.json");

    private string BuildCursorPath(Guid fundAccountId)
        => Path.Combine(_options.RootDirectory, "cursors", $"{fundAccountId:N}.json");

    private string BuildRawSnapshotPath(string providerId, string externalAccountId, DateTimeOffset capturedAt)
    {
        var fileName = capturedAt.UtcDateTime.ToString("yyyyMMddTHHmmssfffffffZ", System.Globalization.CultureInfo.InvariantCulture);
        return Path.Combine(
            _options.RootDirectory,
            "raw",
            SanitizePathSegment(providerId),
            SanitizePathSegment(externalAccountId),
            $"{fileName}.json");
    }

    private static string SanitizePathSegment(string value)
    {
        return new string(value.Select(static ch => IsPortablePathSegmentCharacter(ch) ? ch : '_').ToArray());
    }

    private static bool IsPortablePathSegmentCharacter(char ch)
        => ch >= ' '
            && ch is not '<' and not '>' and not ':' and not '"' and not '/' and not '\\' and not '|' and not '?' and not '*';

    private static BrokerageAccountKindDto InferAccountKind(
        IReadOnlyDictionary<string, string>? metadata,
        string displayName)
    {
        var value = metadata?.TryGetValue("accountKind", out var accountKind) == true
            ? accountKind
            : metadata?.TryGetValue("account_type", out var accountType) == true
                ? accountType
                : metadata?.TryGetValue("type", out var type) == true
                    ? type
                    : displayName;
        var normalized = value.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);

        if (normalized.Contains("roth", StringComparison.OrdinalIgnoreCase))
        {
            return BrokerageAccountKindDto.RothIra;
        }

        if (normalized.Contains("traditionalira", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("tradira", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("ira", StringComparison.OrdinalIgnoreCase))
        {
            return BrokerageAccountKindDto.TraditionalIra;
        }

        if (normalized.Contains("taxable", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("brokerage", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("individual", StringComparison.OrdinalIgnoreCase))
        {
            return BrokerageAccountKindDto.TaxableBrokerage;
        }

        return BrokerageAccountKindDto.Unknown;
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(value, JsonOptions);
        await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
    }

    private sealed record BrokerageRawSyncSnapshot(
        DateTimeOffset CapturedAt,
        string ProviderId,
        string ExternalAccountId,
        string? RequestedBy,
        BrokeragePortfolioSnapshotDto? Portfolio,
        BrokerageActivitySnapshotDto? Activity,
        IReadOnlyList<string> Warnings,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AmountPassportScopeDto? PassportScope = null,
        Guid? LinkId = null,
        string? ConnectionId = null,
        string? Environment = null);

    private sealed record BrokerageActivityHistory(
        Guid FundAccountId,
        string ProviderId,
        string ExternalAccountId,
        DateTimeOffset UpdatedAt,
        IReadOnlyList<FundAccountBrokerageFillDto> Fills,
        IReadOnlyList<FundAccountBrokerageCashTransactionDto> CashTransactions,
        string? ConnectionId = null,
        string? Environment = null,
        Guid? LinkId = null,
        IReadOnlyList<BrokerageActivityCoverageDto>? CoveredIntervals = null,
        IReadOnlyList<FundAccountBrokerageCorporateActionDto>? CorporateActions = null,
        IReadOnlyList<RetainedHoldingTransfer>? HoldingTransfers = null);

    private sealed record BrokerageSyncCursor(
        Guid FundAccountId,
        string ProviderId,
        string ExternalAccountId,
        DateTimeOffset? LastAttemptedSyncAt,
        DateTimeOffset? LastSuccessfulSyncAt,
        string LastRawSnapshotPath,
        string LastProjectionPath);
}
