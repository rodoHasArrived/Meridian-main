using System.Text.Json;
using System.Text.Json.Serialization;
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
/// a durable workstation projection. This service is operator-triggered and intentionally
/// avoids live-trading readiness decisions.
/// </summary>
public sealed partial class BrokeragePortfolioSyncService
{
    // Keep the accounting-boundary tolerance aligned with ProviderDataQualityValidator:
    // small provider clock drift is accepted, but timestamps beyond five minutes fail closed.
    private static readonly TimeSpan MaximumProviderFutureSkew = TimeSpan.FromMinutes(5);
    private const string BrokerageBalanceSourcePrefix = "brokerage-sync:";
    private const string DisjointBalanceSourceSuffix = ":disjoint-components-v2";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _linkWriteGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _activityHistoryGates = new();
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

    public async Task<IReadOnlyList<WorkstationBrokerageAccountDto>> DiscoverAccountsAsync(
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>> authorizeFundAccounts,
        bool includeUnlinkedAccounts = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(authorizeFundAccounts);
        var authorizedExternalAccounts = includeUnlinkedAccounts
            ? null
            : await ResolveAuthorizedExternalAccountsAsync(authorizeFundAccounts, ct).ConfigureAwait(false);
        if (!includeUnlinkedAccounts && authorizedExternalAccounts!.Count == 0)
        {
            return [];
        }

        var accounts = new List<WorkstationBrokerageAccountDto>();

        foreach (var catalog in _catalogs.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (!includeUnlinkedAccounts && !authorizedExternalAccounts!.ContainsKey(catalog.ProviderId))
            {
                continue;
            }

            try
            {
                var providerAccounts = await catalog.GetAccountsAsync(ct).ConfigureAwait(false);
                accounts.AddRange(providerAccounts
                    .Where(account => includeUnlinkedAccounts || IsAuthorizedExternalAccount(account, authorizedExternalAccounts!))
                    .Select(static account => new WorkstationBrokerageAccountDto(
                        ProviderId: account.ProviderId,
                        AccountId: account.AccountId,
                        DisplayName: account.DisplayName,
                        Status: account.Status,
                        Currency: account.Currency,
                        RetrievedAt: account.RetrievedAt,
                        AccountKind: InferAccountKind(account.Metadata, account.DisplayName))));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Brokerage account discovery failed for provider {ProviderId}", catalog.ProviderId);
            }
        }

        return accounts
            .OrderBy(static account => account.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static account => account.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<WorkstationBrokerageSyncStatusDto> GetStatusAsync(Guid fundAccountId, CancellationToken ct = default)
    {
        var retainedLink = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false);
        var link = retainedLink ?? await ResolveLinkAsync(fundAccountId, request: null, ct).ConfigureAwait(false);
        var projection = await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        // Explicit sync requests historically retain their identity in the projection itself.
        // An explicit account relink takes precedence; inferred account-code defaults do not
        // erase a previously imported broker identity or its freshness history.
        if (projection is not null && projection.FundAccountId == fundAccountId
            && (retainedLink is null || SameBrokerageLink(projection.Link, retainedLink)))
        {
            return RefreshStatus(projection.Status);
        }

        if (link is null)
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
            AccountKind: link.AccountKind);
    }

    public async Task<WorkstationBrokerageSyncStatusDto> RunSyncAsync(
        Guid fundAccountId,
        WorkstationBrokerageSyncRunRequestDto? request = null,
        CancellationToken ct = default,
        string? passportTenantId = null,
        string? passportCompanyId = null)
    {
        ct.ThrowIfCancellationRequested();
        request ??= new WorkstationBrokerageSyncRunRequestDto();

        var attemptedAt = _timeProvider.GetUtcNow();
        var link = await ResolveLinkAsync(fundAccountId, request, ct).ConfigureAwait(false);
        if (link is null)
        {
            var requestProviderId = NormalizeProviderId(request.ProviderId);
            var requestExternalAccountId = NormalizeOptional(request.ExternalAccountId);
            if (requestProviderId is not null && requestExternalAccountId is not null)
            {
                link = new WorkstationBrokerageAccountLinkDto(
                    FundAccountId: fundAccountId,
                    ProviderId: requestProviderId,
                    ExternalAccountId: requestExternalAccountId,
                    DisplayName: $"{requestProviderId}:{requestExternalAccountId}",
                    LinkedAt: attemptedAt,
                    LinkedBy: request.RequestedBy,
                    AccountKind: request.AccountKind);
            }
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

        if (!_portfolioAdapters.TryGetValue(link.ProviderId, out var portfolioAdapter)
            && !_activityAdapters.TryGetValue(link.ProviderId, out _))
        {
            var status = FailedStatus(
                fundAccountId,
                link,
                attemptedAt,
                $"Provider credentials are missing or no brokerage sync adapter is registered for provider '{link.ProviderId}'.");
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

        _portfolioAdapters.TryGetValue(link.ProviderId, out portfolioAdapter);
        _activityAdapters.TryGetValue(link.ProviderId, out var activityAdapter);

        var warnings = new List<string>();
        BrokeragePortfolioSnapshotDto? portfolio = null;
        BrokerageActivitySnapshotDto? activity = null;
        BrokerageActivitySnapshotDto? retainedActivity = null;

        if (portfolioAdapter is not null)
        {
            try
            {
                var receivedPortfolio = await portfolioAdapter
                    .GetPortfolioSnapshotAsync(link.ExternalAccountId, ct)
                    .ConfigureAwait(false);
                ValidatePortfolioSnapshot(link, receivedPortfolio, _timeProvider.GetUtcNow());
                portfolio = receivedPortfolio;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add($"Portfolio snapshot failed: {SanitizeProviderFailureMessage(ex, link.ExternalAccountId)}");
                LogProviderFailure("Brokerage portfolio sync", link.ProviderId, ex);
            }
        }
        else
        {
            warnings.Add($"Provider '{link.ProviderId}' has no portfolio sync adapter registered.");
        }

        if (activityAdapter is not null)
        {
            try
            {
                var imported = await new BrokerActivityImportService(Path.Combine(_options.RootDirectory, "activity-inbox"))
                    .ImportWithHistoryAsync(activityAdapter, link.ExternalAccountId, request.Since, ct).ConfigureAwait(false);
                activity = imported.Current;
                retainedActivity = imported.Retained;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add($"Activity snapshot failed: {SanitizeProviderFailureMessage(ex, link.ExternalAccountId)}");
                LogProviderFailure("Brokerage activity sync", link.ProviderId, ex);
            }
        }
        else
        {
            warnings.Add($"Provider '{link.ProviderId}' has no activity sync adapter registered.");
        }

        var passportScope = portfolio is null ? null
            : await BuildPassportScopeAsync(fundAccountId, passportTenantId, passportCompanyId, ct).ConfigureAwait(false);
        var raw = new BrokerageRawSyncSnapshot(
            CapturedAt: attemptedAt,
            ProviderId: link.ProviderId,
            ExternalAccountId: link.ExternalAccountId,
            RequestedBy: request.RequestedBy,
            Portfolio: portfolio,
            Activity: activity,
            Warnings: warnings,
            PassportScope: passportScope);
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
            await TryLoadPriorProjectionAsync(projection.FundAccountId, ct).ConfigureAwait(false),
            portfolioMissing: portfolio is null,
            activityMissing: activity is null);

        await PersistProjectionAsync(projection, ct).ConfigureAwait(false);
        if (activity is not null)
        {
            // The merge is read-modify-write; overlapping syncs of one account must not interleave
            // or the later write would drop rows only the earlier one retained.
            var historyGate = _activityHistoryGates.GetOrAdd(projection.FundAccountId, static _ => new SemaphoreSlim(1, 1));
            await historyGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var history = retainedActivity ?? activity;
                await AppendActivityHistoryAsync(projection with
                {
                    Fills = MapFills(history.Fills),
                    CashTransactions = MapCashTransactions(history.CashTransactions)
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                historyGate.Release();
            }
        }

        if (portfolio is not null &&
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
        if (portfolio is not null)
        {
            // Only a balance fetched in this attempt may be recorded as a balance snapshot; a
            // balance carried forward from an earlier sync is not a new observation.
            await EnrichSharedReadServicesAsync(fundAccountId, attemptedAt, projection, ct).ConfigureAwait(false);
        }

        return projection.Status;
    }

    public async Task<IReadOnlyList<FundAccountBrokeragePositionDto>> GetPositionsAsync(
        Guid fundAccountId,
        CancellationToken ct = default)
    {
        var projection = await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        return projection?.Positions ?? [];
    }

    public async Task<FundAccountBrokerageSyncActivityDto?> GetActivityAsync(Guid fundAccountId, CancellationToken ct = default)
        => await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);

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
    public async Task<FundAccountBrokerageSyncActivityDto?> GetActivityForActiveLinkAsync(
        Guid fundAccountId,
        CancellationToken ct = default)
    {
        var projection = await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        if (projection is null)
        {
            return null;
        }

        return projection.FundAccountId == fundAccountId && await IsForActiveLinkAsync(projection, ct).ConfigureAwait(false)
            ? projection
            : null;
    }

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

        // An explicit link wins; a sync run directly from a request has no link file, and its
        // identity is then the one on the current projection.
        var link = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false)
            ?? (await TryLoadPriorProjectionAsync(fundAccountId, ct).ConfigureAwait(false))?.Link;
        return link is not null
               && string.Equals(history.ProviderId, link.ProviderId, StringComparison.OrdinalIgnoreCase)
               && string.Equals(history.ExternalAccountId, link.ExternalAccountId, StringComparison.Ordinal)
            ? history
            : null;
    }

    public async Task<FundAccountBrokerageSyncActivityDto?> GetViewAsync(Guid fundAccountId, CancellationToken ct = default)
        => await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);

    public async Task<WorkstationBrokerageAccountLinkDto?> LinkAccountAsync(
        Guid fundAccountId,
        BrokerageAccountLinkRequestDto request,
        CancellationToken ct = default)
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
            ConnectionId: NormalizeOptional(request.ConnectionId));

        var liveSync = _services.GetService<LiveBrokeragePortfolioSyncService>();
        await _linkWriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            liveSync?.InvalidateAccountBinding(fundAccountId, providerId, externalAccountId, committed: false);
            // The immutable history record is written before the current-link pointer moves, so every
            // link the pointer ever named is in the history.
            await AppendLinkRecordAsync(link, ct).ConfigureAwait(false);
            await WriteJsonAsync(BuildLinkPath(fundAccountId), link, ct).ConfigureAwait(false);
            liveSync?.InvalidateAccountBinding(fundAccountId, providerId, externalAccountId);
        }
        finally
        {
            _linkWriteGate.Release();
        }
        return link;
    }

    public async Task<BrokerageCashFlowSummaryDto> GetCashFlowAsync(
        Guid fundAccountId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var projection = await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        var entries = FilterCashTransactions(projection, from, to)
            .Select(ToCashFlowEntry)
            .OrderByDescending(static entry => entry.PostedAt)
            .ToArray();
        var currency = projection?.Balance?.Currency
            ?? entries.Select(static entry => entry.Currency).FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))
            ?? "USD";
        var warnings = projection is null
            ? ["No brokerage sync projection exists for this fund account."]
            : Array.Empty<string>();

        return new BrokerageCashFlowSummaryDto(
            FundAccountId: fundAccountId,
            ProviderId: projection?.Link.ProviderId,
            ExternalAccountId: projection?.Link.ExternalAccountId,
            AccountKind: projection?.Link.AccountKind ?? BrokerageAccountKindDto.Unknown,
            From: from,
            To: to,
            TotalInflows: entries.Where(static entry => entry.Amount > 0m).Sum(static entry => entry.Amount),
            TotalOutflows: Math.Abs(entries.Where(static entry => entry.Amount < 0m).Sum(static entry => entry.Amount)),
            NetCashFlow: entries.Sum(static entry => entry.Amount),
            Currency: currency,
            TransactionCount: entries.Length,
            Entries: entries,
            Warnings: warnings);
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
                    && (providerFilter is null || string.Equals(projection.Link.ProviderId, providerFilter, StringComparison.OrdinalIgnoreCase))
                    && MatchesHouseholdScope(projection, passportTenantId, passportCompanyId)
                    && await IsForActiveLinkAsync(projection, ct).ConfigureAwait(false))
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
                Health: projection.Status.Health,
                Cash: projection.Balance?.Cash,
                Equity: projection.Balance?.Equity,
                BuyingPower: projection.Balance?.BuyingPower,
                Currency: string.IsNullOrWhiteSpace(projection.Balance?.Currency) ? null : projection.Balance!.Currency.Trim().ToUpperInvariant(),
                SyncedAt: projection.SyncedAt,
                PositionCount: projection.Positions.Count,
                CashTransactionCount: projection.CashTransactions.Count,
                Warnings: projection.Status.Warnings,
                CashValue: BalanceValue(projection, projection.Balance?.Cash, "Cash"),
                EquityValue: BalanceValue(projection, projection.Balance?.Equity, "Equity"),
                BuyingPowerValue: BalanceValue(projection, projection.Balance?.BuyingPower, "BuyingPower")))
            .ToArray();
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
                ValuationBasis = position.ValuationBasis,
                AmountPassports = BuildPositionReferences(projection, position, index, passportTenantId, passportCompanyId)
            }))
            .OrderBy(static position => position.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var warnings = new List<string>();
        if (projections.Count == 0)
            warnings.Add("No brokerage sync projections match the requested provider.");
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

    private async Task<IReadOnlyDictionary<string, HashSet<string>>> ResolveAuthorizedExternalAccountsAsync(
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
            return new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        }

        var authorizedIds = await authorizeFundAccounts(candidateIds.ToArray(), ct).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(authorizedIds);
        var externalAccounts = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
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
                link = await ResolveLinkAsync(fundAccountId, request: null, ct).ConfigureAwait(false)
                    ?? await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning("Skipping unreadable brokerage link; failure type {FailureType}", ex.GetType().Name);
                continue;
            }
            catch (IOException ex)
            {
                _logger.LogWarning("Skipping locked brokerage link; failure type {FailureType}", ex.GetType().Name);
                continue;
            }

            var providerId = NormalizeProviderId(link?.ProviderId);
            var externalAccountId = NormalizeOptional(link?.ExternalAccountId);
            if (link is null || link.FundAccountId != fundAccountId || providerId is null || externalAccountId is null)
            {
                continue;
            }

            if (!externalAccounts.TryGetValue(providerId, out var providerAccounts))
            {
                providerAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                externalAccounts[providerId] = providerAccounts;
            }

            providerAccounts.Add(externalAccountId);
        }

        return externalAccounts;
    }

    private static bool IsAuthorizedExternalAccount(
        BrokerageExternalAccountDto account,
        IReadOnlyDictionary<string, HashSet<string>> authorizedExternalAccounts)
    {
        var providerId = NormalizeProviderId(account.ProviderId);
        var externalAccountId = NormalizeOptional(account.AccountId);
        if (providerId is null
            || externalAccountId is null
            || !authorizedExternalAccounts.TryGetValue(providerId, out var providerAccounts))
        {
            return false;
        }

        if (providerAccounts.Contains(externalAccountId))
            return true;

        // A provider can name one account in more than one way. The filter is unchanged: an alias
        // counts only when the caller is authorized for a link retained under that exact alias.
        return account.Metadata is not null
            && account.Metadata.TryGetValue(BrokerageExternalAccountMetadata.AccountIdAliases, out var aliases)
            && aliases.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(providerAccounts.Contains);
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
                AverageEntryPrice: position.AverageEntryPrice,
                MarketPrice: position.MarketPrice,
                MarketValue: position.MarketValue,
                UnrealizedPnl: position.UnrealizedPnl,
                AssetClass: position.AssetClass,
                Security: security,
                Description: position.Description,
                PositionId: position.PositionId,
                Currency: position.Currency)
            {
                AccruedInterest = position.AccruedInterest,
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
            AccountKind: link.AccountKind);

        var projectionPath = BuildProjectionPath(fundAccountId);
        return new FundAccountBrokerageSyncActivityDto(
            FundAccountId: fundAccountId,
            Link: link,
            Status: status,
            Balance: portfolio?.Balance is null
                ? null
                : new FundAccountBrokerageBalanceSnapshotDto(
                    Cash: portfolio.Balance.Cash,
                    Equity: portfolio.Balance.Equity,
                    BuyingPower: portfolio.Balance.BuyingPower,
                    Currency: portfolio.Balance.Currency,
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
            CashTransactions: MapCashTransactions(activity?.CashTransactions ?? []),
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
            PortfolioRetrievedAt = portfolio?.RetrievedAt,
            AccountState = BrokerReportedAccountState.From(fundAccountId, link, portfolio, attemptedAt)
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

    private static FundAccountBrokerageCashTransactionDto[] MapCashTransactions(IEnumerable<BrokerageCashTransactionDto> cashTransactions) =>
        cashTransactions.Select(static cash => new FundAccountBrokerageCashTransactionDto(
            TransactionId: cash.TransactionId,
            TransactionType: cash.TransactionType,
            Amount: cash.Amount,
            Currency: cash.Currency,
            PostedAt: cash.PostedAt,
            Symbol: cash.Symbol,
            Description: cash.Description)).ToArray();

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
            await TryLoadPriorProjectionAsync(projection.FundAccountId, ct).ConfigureAwait(false),
            portfolioMissing: true,
            activityMissing: true);

        await PersistProjectionAsync(projection, ct).ConfigureAwait(false);
    }

    private async Task<FundAccountBrokerageSyncActivityDto?> TryLoadPriorProjectionAsync(
        Guid fundAccountId,
        CancellationToken ct)
    {
        try
        {
            return await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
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
    /// a fully failed attempt must not erase when the account last synced successfully.
    /// </summary>
    internal static FundAccountBrokerageSyncActivityDto CarryForwardLastGoodState(
        FundAccountBrokerageSyncActivityDto current,
        FundAccountBrokerageSyncActivityDto? prior,
        bool portfolioMissing,
        bool activityMissing)
    {
        if (prior is null || (!portfolioMissing && !activityMissing))
        {
            return current;
        }

        // State synced for a different provider account is not this link's last good state.
        if (prior.FundAccountId != current.FundAccountId || !SameBrokerageLink(prior.Link, current.Link))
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
                PortfolioRetrievedAt = prior.PortfolioRetrievedAt,
                AccountState = prior.AccountState ?? result.AccountState
            };
            status = status with
            {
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

        if (portfolioMissing && activityMissing)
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
    private async Task AppendActivityHistoryAsync(FundAccountBrokerageSyncActivityDto projection, CancellationToken ct)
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
            var sameAccount = existing is not null
                && string.Equals(existing.ProviderId, projection.Link.ProviderId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.ExternalAccountId, projection.Link.ExternalAccountId, StringComparison.Ordinal);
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
                    cashTransactions),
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
            return (history, history is not null);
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
        if (projection.Balance is null)
        {
            return;
        }

        var asOfDate = DateOnly.FromDateTime(attemptedAt.UtcDateTime);
        var source = $"{BrokerageBalanceSourcePrefix}{projection.Link.ProviderId}{DisjointBalanceSourceSuffix}";
        var externalReference = projection.Link.ExternalAccountId;
        // Provider equity already includes its position accruals. Separate them only when every
        // component has an explicit value in the balance currency; retain the full remainder
        // when the allocation is unknown, without inferring currency or an FX conversion.
        decimal? accruedInterest = projection.Positions.All(position =>
                position.AccruedInterest.HasValue
                && string.Equals(position.Currency?.Trim(), projection.Balance.Currency.Trim(), StringComparison.OrdinalIgnoreCase))
            ? projection.Positions.Sum(static position => position.AccruedInterest!.Value)
            : null;
        var securitiesMarketValue = projection.Balance.Equity - projection.Balance.Cash - (accruedInterest ?? 0m);
        var latestSnapshot = await GetLatestBalanceSnapshotAsync(fundAccountId, ct).ConfigureAwait(false);
        var isDuplicateSnapshot = latestSnapshot is not null
            && latestSnapshot.AsOfDate == asOfDate
            && string.Equals(latestSnapshot.Source, source, StringComparison.OrdinalIgnoreCase)
            && string.Equals(latestSnapshot.ExternalReference, externalReference, StringComparison.OrdinalIgnoreCase)
            && latestSnapshot.Currency == projection.Balance.Currency
            && latestSnapshot.CashBalance == projection.Balance.Cash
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
                CashBalance: projection.Balance.Cash,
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

    private async Task<FundAccountBrokerageSyncActivityDto?> LoadProjectionAsync(Guid fundAccountId, CancellationToken ct)
    {
        var path = BuildProjectionPath(fundAccountId);
        if (!File.Exists(path))
        {
            return null;
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<FundAccountBrokerageSyncActivityDto>(stream, JsonOptions, ct).ConfigureAwait(false);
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
        return await JsonSerializer.DeserializeAsync<WorkstationBrokerageAccountLinkDto>(stream, JsonOptions, ct).ConfigureAwait(false);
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
            Category: CategorizeCashTransaction(transaction.TransactionType, transaction.Description),
            Amount: transaction.Amount,
            Currency: transaction.Currency,
            PostedAt: transaction.PostedAt,
            Symbol: transaction.Symbol,
            Description: transaction.Description);

    private static string CategorizeCashTransaction(string transactionType, string? description)
    {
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

    private WorkstationBrokerageSyncStatusDto RefreshStatus(WorkstationBrokerageSyncStatusDto status)
    {
        if (!status.IsLinked || status.LastSuccessfulSyncAt is null)
        {
            return status;
        }

        var age = _timeProvider.GetUtcNow() - status.LastSuccessfulSyncAt.Value;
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

    private async Task<WorkstationBrokerageAccountLinkDto?> ResolveLinkAsync(
        Guid fundAccountId,
        WorkstationBrokerageSyncRunRequestDto? request,
        CancellationToken ct)
    {
        var requestProviderId = NormalizeProviderId(request?.ProviderId);
        var requestExternalAccountId = NormalizeOptional(request?.ExternalAccountId);
        if (requestProviderId is not null && requestExternalAccountId is not null)
        {
            var requestedAccount = await ResolveFundAccountAsync(fundAccountId, ct).ConfigureAwait(false);
            // An explicit request supplies no connection. Preserve a binding only for
            // the exact same account and provider as the saved link.
            var saved = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false);
            return new WorkstationBrokerageAccountLinkDto(
                FundAccountId: fundAccountId,
                ProviderId: requestProviderId,
                ExternalAccountId: requestExternalAccountId,
                DisplayName: requestedAccount?.DisplayName ?? $"{requestProviderId}:{requestExternalAccountId}",
                LinkedAt: _timeProvider.GetUtcNow(),
                LinkedBy: request?.RequestedBy,
                AccountKind: request?.AccountKind ?? BrokerageAccountKindDto.Unknown,
                ConnectionId: saved is not null && SameBrokerageAccount(saved, fundAccountId, requestProviderId, requestExternalAccountId)
                    ? saved.ConnectionId : null);
        }

        var account = await ResolveFundAccountAsync(fundAccountId, ct).ConfigureAwait(false);
        if (account is null)
        {
            return null;
        }

        var persistedLink = await LoadLinkAsync(fundAccountId, ct).ConfigureAwait(false);
        if (persistedLink is not null)
        {
            return persistedLink;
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
            AccountKind: request?.AccountKind ?? BrokerageAccountKindDto.Unknown);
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
            AccountKind: link.AccountKind);

    private static string? NormalizeProviderId(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        var value = providerId.Trim();
        return value.Contains("alpaca", StringComparison.OrdinalIgnoreCase)
            ? "alpaca"
            : value.ToLowerInvariant();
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

    private static string SanitizeProviderFailureMessage(Exception exception, string externalAccountId)
    {
        var message = string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().Name
            : exception.Message;
        return string.IsNullOrWhiteSpace(externalAccountId)
            ? message
            : message.Replace(
                externalAccountId.Trim(),
                "[account identifier redacted]",
                StringComparison.OrdinalIgnoreCase);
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
                snapshot.Account.AccountId?.Trim(),
                link.ExternalAccountId.Trim(),
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Portfolio snapshot account does not match the requested brokerage account.");
        }

        if (snapshot.Balance is null)
        {
            throw new InvalidOperationException("Portfolio snapshot does not include a balance.");
        }

        var accountCurrency = snapshot.Account.Currency?.Trim();
        var balanceCurrency = snapshot.Balance.Currency?.Trim();
        if (string.IsNullOrWhiteSpace(accountCurrency) || string.IsNullOrWhiteSpace(balanceCurrency))
        {
            throw new InvalidOperationException(
                "Portfolio snapshot account and balance currencies are required for accounting capture.");
        }

        if (!string.Equals(accountCurrency, balanceCurrency, StringComparison.OrdinalIgnoreCase))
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
            !string.Equals(position.Currency.Trim(), balanceCurrency, StringComparison.OrdinalIgnoreCase));
        if (mismatchedPosition is not null)
        {
            throw new InvalidOperationException(
                $"Portfolio snapshot position '{mismatchedPosition.Symbol}' currency '{mismatchedPosition.Currency}' does not match balance currency '{balanceCurrency}'.");
        }
    }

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
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AmountPassportScopeDto? PassportScope = null);

    private sealed record BrokerageActivityHistory(
        Guid FundAccountId,
        string ProviderId,
        string ExternalAccountId,
        DateTimeOffset UpdatedAt,
        IReadOnlyList<FundAccountBrokerageFillDto> Fills,
        IReadOnlyList<FundAccountBrokerageCashTransactionDto> CashTransactions);

    private sealed record BrokerageSyncCursor(
        Guid FundAccountId,
        string ProviderId,
        string ExternalAccountId,
        DateTimeOffset? LastAttemptedSyncAt,
        DateTimeOffset? LastSuccessfulSyncAt,
        string LastRawSnapshotPath,
        string LastProjectionPath);
}
