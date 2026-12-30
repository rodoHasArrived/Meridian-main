using Meridian.Contracts.Operations;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public sealed class ProviderLedgerDailyReconciliationOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionKey = "Ledger:DailyReconciliation";

    public int UtcHour { get; set; } = 23;
    public int RetryMinutes { get; set; } = 15;
    public List<ProviderLedgerDailyReconciliationTarget> Targets { get; set; } = [];

    /// <summary>
    /// Binds the section. The configuration binder silently drops a list entry it cannot build (a
    /// missing or malformed identity), which would leave that account uncompared without a signal,
    /// so a dropped target is refused here.
    /// </summary>
    internal static ProviderLedgerDailyReconciliationOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new ProviderLedgerDailyReconciliationOptions();
        if (configuration?.GetSection(SectionKey) is not { } section)
            return options;
        section.Bind(options);
        if (section.GetSection(nameof(Targets)).GetChildren().Count() != (options.Targets?.Count ?? 0))
            throw new InvalidOperationException(
                $"Every {SectionKey}:{nameof(Targets)} entry needs a TenantId, CompanyId, FundProfileId and AccountId with valid values.");
        return options;
    }
}

public sealed record ProviderLedgerDailyReconciliationTarget(
    string TenantId, string CompanyId, string FundProfileId, Guid AccountId,
    decimal AmountTolerance = 0.01m, int ProviderStaleAfterMinutes = 30);

/// <summary>
/// Daily comparison only. The comparison service durably owns the deterministic operation ID,
/// so restart repeats its receipt lookup rather than creating another run or resolving cases.
/// </summary>
public sealed class ProviderLedgerDailyReconciliationWorker : BackgroundService
{
    private readonly ProviderLedgerDailyReconciliationOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<ProviderLedgerDailyReconciliationWorker> _logger;
    private readonly Func<ProviderLedgerDailyReconciliationTarget, string, CancellationToken, Task<OperationTerminalState>> _run;
    private readonly Func<DateTimeOffset, CancellationToken, Task<OperationTerminalState>>? _runPaper;
    private readonly Dictionary<string, (DateTimeOffset NextAttempt, bool Completed)> _attempts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProviderLedgerDailyReconciliationWorker(IServiceScopeFactory scopes,
        ProviderLedgerDailyReconciliationOptions options, TimeProvider clock,
        ILogger<ProviderLedgerDailyReconciliationWorker> logger)
        : this(options, clock, logger, async (target, operationId, ct) =>
        {
            using var scope = scopes.CreateScope();
            return await RunTargetAsync(scope.ServiceProvider, target, operationId, ct,
                canRetryToday: CanRetryToday(clock.GetUtcNow(), options.RetryMinutes), logger: logger);
        }, async (now, ct) =>
        {
            using var scope = scopes.CreateScope();
            return await PaperSessionDailyReconciliation.RunAsync(scope.ServiceProvider, now, logger, ct);
        })
    { }

    internal ProviderLedgerDailyReconciliationWorker(ProviderLedgerDailyReconciliationOptions options,
        TimeProvider clock, ILogger<ProviderLedgerDailyReconciliationWorker> logger,
        Func<ProviderLedgerDailyReconciliationTarget, string, CancellationToken, Task<OperationTerminalState>> run,
        Func<DateTimeOffset, CancellationToken, Task<OperationTerminalState>>? runPaper = null)
    {
        if (options.UtcHour is < 0 or > 23 || options.RetryMinutes is < 1 or > 1440 || options.Targets is null)
            throw new ArgumentException("Daily reconciliation requires a UTC hour from 0 through 23 and a retry interval from 1 through 1440 minutes.");
        foreach (var target in options.Targets)
        {
            if (!TenantReadPredicate.IsResolvedTenant(target.TenantId) || !TenantReadPredicate.IsResolvedTenant(target.CompanyId)
                || string.IsNullOrWhiteSpace(target.FundProfileId) || target.AccountId == Guid.Empty || target.AmountTolerance < 0
                || target.ProviderStaleAfterMinutes < 1)
                throw new ArgumentException("Each daily reconciliation target needs explicit retained tenant/company/fund/account scope and valid tolerances.");
        }
        if (options.Targets.GroupBy(t => OperationId(t, new DateOnly(2000, 1, 1))).Any(g => g.Count() != 1))
            throw new ArgumentException("Daily reconciliation targets must be unique per retained account and ownership scope.");
        _options = options;
        _clock = clock;
        _logger = logger;
        _run = run;
        _runPaper = runPaper;
    }

    /// <summary>
    /// Whether another attempt will still run this UTC day. The timer ticks once a minute and a tick can
    /// arrive just before the retry is due, so a retry due in the last two minutes may never run.
    /// </summary>
    internal static bool CanRetryToday(DateTimeOffset now, int retryMinutes)
        => now.UtcDateTime.AddMinutes(retryMinutes + 2).Date == now.UtcDateTime.Date;

    internal static async Task<OperationTerminalState> RunTargetAsync(IServiceProvider services,
        ProviderLedgerDailyReconciliationTarget target, string operationId, CancellationToken ct,
        bool canRetryToday = false, ILogger? logger = null)
    {
        var owner = await services.GetRequiredService<IFundProfileTenancyRegistry>().ResolveAsync(target.FundProfileId, ct);
        if (owner is null || !owner.IsHeldBy(target.TenantId)
            || !string.Equals(owner.CompanyId?.Trim(), target.CompanyId.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Daily reconciliation target has no matching retained fund ownership.");
        using var authority = FundScopeTenantAuthority.Enter(owner.TenantId, "daily-provider-ledger-reconciliation:" + operationId);
        var account = await services.GetRequiredService<IFundAccountService>().GetAccountAsync(target.AccountId, ct);
        if (account is null || !Guid.TryParse(target.FundProfileId, out var fundId) || account.FundId != fundId || !account.IsActive)
            throw new UnauthorizedAccessException("Daily reconciliation account does not belong to the configured active fund.");
        if (services.GetService<BrokeragePortfolioSyncService>() is { } brokerage
            && !await RefreshBrokerAsync(brokerage, target, owner.TenantId, owner.CompanyId!, logger, ct) && canRetryToday)
            return OperationTerminalState.Failed;
        var result = await services.GetRequiredService<ProviderLedgerReconciliationService>().RunScheduledAsync(target.AccountId,
            new ReconciliationBreakQueueScope(owner.TenantId, owner.CompanyId!),
            new ProviderLedgerReconciliationRequestDto(target.AmountTolerance, target.ProviderStaleAfterMinutes,
                RequestedBy: "daily-provider-ledger-reconciliation", OperationId: operationId), ct);
        // An authority read that failed says nothing about the account, so it is retried, not settled.
        return result.Outcome is not { } outcome
            || outcome.Issues.Any(static issue => issue.Code == ProviderLedgerReconciliationService.AuthorityUnavailableCode)
                ? OperationTerminalState.Failed
                : outcome.State;
    }

    /// <summary>
    /// Reads the linked broker account when its retained report is older than the target allows, so an
    /// unattended comparison does not depend on someone syncing shortly before it. False means the
    /// report is still old: the caller retries while the day allows and otherwise compares what is
    /// retained, which then shows as stale. An account with no saved broker link that never synced has
    /// nothing to refresh: its status names a guessed broker account. A report without a portfolio is
    /// read again however new it is, because it holds no balance or positions to compare, unless the
    /// provider never reports one: its activity is then all there is to refresh.
    /// </summary>
    internal static async Task<bool> RefreshBrokerAsync(BrokeragePortfolioSyncService brokerage,
        ProviderLedgerDailyReconciliationTarget target, string tenantId, string companyId, ILogger? logger, CancellationToken ct)
    {
        // The retained report carries only what its sync recorded. The displayed status also counts a report
        // as stale past the host's own limit, which can be shorter than the one this target allows.
        var retained = (await brokerage.GetActivityAsync(target.AccountId, ct, tenantId, companyId).ConfigureAwait(false))?.Status
            ?? await brokerage.GetStatusAsync(target.AccountId, ct, tenantId, companyId).ConfigureAwait(false);
        if (BrokeragePortfolioSyncService.IsComparison(retained))
            return false;
        var activityOnly = !brokerage.CanReadPortfolio(retained.ProviderId);
        if (!retained.IsLinked
            || retained.LastSuccessfulSyncAt is null && !brokerage.HasSavedLink(target.AccountId)
            || !retained.IsStale && (activityOnly || retained.PortfolioReceived is not false) && retained.LastSuccessfulSyncAt is { } last
                && brokerage.Now - last <= TimeSpan.FromMinutes(target.ProviderStaleAfterMinutes))
            return true;

        string outcome;
        try
        {
            var status = await brokerage.RunSyncAsync(target.AccountId, new WorkstationBrokerageSyncRunRequestDto(
                RequestedBy: "daily-provider-ledger-reconciliation"), ct, tenantId, companyId).ConfigureAwait(false);
            if (!BrokeragePortfolioSyncService.IsComparison(status) && (status.PortfolioReceived == true || activityOnly && status.ActivityReceived == true))
                return true;
            outcome = status.Health.ToString();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            outcome = exception.GetType().Name;
        }
        // The sync's own text can carry the broker account number, so only its outcome is logged.
        logger?.LogWarning("Broker refresh before the daily comparison of account {AccountId} ended {Outcome}; its retained broker report was not updated.",
            target.AccountId, outcome);
        return false;
    }

    internal async Task RunDueAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        now = now.ToUniversalTime();
        if (now.Hour < _options.UtcHour || (_options.Targets.Count == 0 && _runPaper is null))
            return;
        await _gate.WaitAsync(ct);
        try
        {
            var day = DateOnly.FromDateTime(now.UtcDateTime);
            foreach (var priorKey in _attempts.Keys.Where(key => !key.EndsWith(day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)).ToArray())
                _attempts.Remove(priorKey);
            foreach (var target in _options.Targets)
            {
                var id = OperationId(target, day);
                await RunAttemptAsync(id, now, () => _run(target, id, ct), ct);
            }

            if (_runPaper is not null)
            {
                var id = $"daily-paper-ledger:{day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}";
                await RunAttemptAsync(id, now, () => _runPaper(now, ct), ct);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task RunAttemptAsync(string id, DateTimeOffset now, Func<Task<OperationTerminalState>> run, CancellationToken ct)
    {
        if (_attempts.TryGetValue(id, out var prior) && (prior.Completed || prior.NextAttempt > now))
            return;

        var nextAttempt = now.AddMinutes(_options.RetryMinutes);
        try
        {
            var state = await run();
            _attempts[id] = (nextAttempt,
                state is OperationTerminalState.Succeeded or OperationTerminalState.CompletedWithWarnings or OperationTerminalState.Blocked);
            if (state is OperationTerminalState.Failed or OperationTerminalState.Unknown)
                _logger.LogWarning("Daily reconciliation {OperationId} did not complete; retry follows the configured interval", id);
            else if (state is OperationTerminalState.Blocked)
                _logger.LogWarning("Daily reconciliation {OperationId} was blocked and will not run again today; review the retained result", id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _attempts[id] = (nextAttempt, false);
            _logger.LogError(ex, "Daily reconciliation {OperationId} failed; retry follows the configured interval", id);
        }
    }

    internal static string OperationId(ProviderLedgerDailyReconciliationTarget target, DateOnly date)
        => $"daily-provider-ledger:{Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(target.TenantId.Trim().ToLowerInvariant() + "|" + target.CompanyId.Trim().ToLowerInvariant() + "|" + target.FundProfileId.Trim().ToLowerInvariant())}:{target.AccountId:D}:{date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), _clock);
        try
        {
            do
            { await RunDueAsync(_clock.GetUtcNow(), stoppingToken); }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
