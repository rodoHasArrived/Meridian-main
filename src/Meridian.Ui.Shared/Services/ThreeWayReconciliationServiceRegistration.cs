using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public static class ThreeWayReconciliationServiceRegistration
{
    public static IServiceCollection AddThreeWayReconciliationServices(this IServiceCollection services,
        IConfiguration? configuration, Func<IServiceProvider, string> rootDirectory)
    {
        services.TryAddSingleton(sp =>
        {
            var options = new ThreeWayReconciliationOptions();
            (configuration ?? sp.GetService<IConfiguration>())?.GetSection(ThreeWayReconciliationOptions.SectionKey).Bind(options);
            // Storage roots are host-owned, never accepted from a reconciliation HTTP request.
            options.RootDirectory = rootDirectory(sp);
            if (options.MaximumSourceAge <= TimeSpan.Zero || options.MaximumSourceDrift < TimeSpan.Zero)
                throw new InvalidOperationException("Three-way source age/drift configuration is invalid.");
            if (options.BrokerRefreshInterval is { } refresh && refresh <= TimeSpan.Zero)
                throw new InvalidOperationException("Three-way broker refresh interval must be positive when set.");
            if (options.FillPriceTolerance < 0m || options.FillFeeTolerance < 0m)
                throw new InvalidOperationException("Three-way fill tolerances cannot be negative.");
            if (options.CashTolerance < 0m || options.QuantityTolerance < 0m || options.CostBasisTolerance < 0m
                || options.CorporateActionDateToleranceDays < 0)
                throw new InvalidOperationException("Three-way cash, quantity, cost-basis and corporate-action tolerances cannot be negative.");
            if (options.IntradayRunInterval is { } intraday && (intraday < TimeSpan.FromMinutes(1) || intraday > TimeSpan.FromDays(1)))
                throw new InvalidOperationException("Three-way intraday run interval must be between one minute and one day when set.");
            return options;
        });
        services.TryAddSingleton<ThreeWayReconciliationMetrics>();
        services.TryAddSingleton<FileThreeWayReconciliationEvidenceStore>();
        services.TryAddSingleton<IThreeWayReconciliationSourceReader, ThreeWayReconciliationSourceReader>();
        services.TryAddSingleton<ThreeWayReconciliationService>();
        services.TryAddSingleton<ThreeWayAdjustmentDraftService>();
        services.TryAddSingleton<ThreeWayReconciliationScheduleRunner>();
        return services;
    }
}

/// <summary>Uses the existing shared scheduler tick; retains one operation per configured scope/day, plus opted-in intraday ones.</summary>
public sealed class ThreeWayReconciliationScheduleRunner(
    IThreeWayReconciliationSourceReader sources,
    ThreeWayReconciliationService reconciliation,
    ThreeWayReconciliationOptions options,
    ILogger<ThreeWayReconciliationScheduleRunner> logger,
    BrokeragePortfolioSyncService? brokerage = null,
    ThreeWayReconciliationMetrics? metrics = null,
    TimeProvider? timeProvider = null)
{
    // In-memory throttle only: after a restart the first tick refreshes again, which is harmless.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTimeOffset> _lastBrokerRefresh = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTimeOffset> _lastIntradayRun = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<int> RunDueAsync(DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        var completed = 0;
        foreach (var schedule in options.Schedules.Where(schedule => schedule.Enabled))
        {
            ct.ThrowIfCancellationRequested();
            // Runs before the attempt, so a schedule that keeps failing still reports as overdue.
            metrics?.ObserveSchedule(schedule.FinancialAccountId);
            try
            {
                using var authority = FundScopeTenantAuthority.Enter(schedule.TenantId, "three-way-reconciliation-schedule");
                var access = new ReconciliationBreakQueueScope(schedule.TenantId, schedule.CompanyId);
                var scope = await sources.AuthorizeAsync(schedule.FinancialAccountId, access, schedule.LedgerBookId,
                    schedule.AccountingPeriodId, ct).ConfigureAwait(false);
                if (metrics?.HasRun(schedule.FinancialAccountId) == false
                    && await reconciliation.GetLatestAsync(schedule.FinancialAccountId, access, scope.LedgerBookId,
                        scope.AccountingPeriodId, ct).ConfigureAwait(false) is { } latest)
                    metrics.RestoreRun(latest);
                var intraday = IntradayBucket(schedule.FinancialAccountId, nowUtc);
                await RefreshBrokerIfDueAsync(scope, nowUtc, intraday is not null, ct).ConfigureAwait(false);
                // Retain independent current observations on every shared minute tick so yesterday's
                // cutoff can select its own operands instead of using tomorrow's newest projection.
                await sources.CaptureAsync(scope, ct).ConfigureAwait(false);
                if (intraday is { } bucket && await RunIntradayAsync(scope, access, bucket, ct).ConfigureAwait(false))
                    completed++;
                if (TimeOnly.FromDateTime(nowUtc.UtcDateTime) < options.DailyRunAfterUtc)
                    continue;
                var businessDate = DateOnly.FromDateTime(nowUtc.UtcDateTime).AddDays(-1);
                var cutoff = new DateTimeOffset(businessDate.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
                await reconciliation.RunAsync(schedule.FinancialAccountId, access,
                    new(scope.LedgerBookId, scope.AccountingPeriodId, $"daily:{businessDate:yyyy-MM-dd}", cutoff), ct)
                    .ConfigureAwait(false);
                completed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Account/provider details may occur in storage paths; log type and exact internal
                // scope only, not exception messages containing external account evidence.
                logger.LogWarning("Three-way reconciliation schedule for account {AccountId}, book {BookId} was blocked ({FailureType}).",
                    schedule.FinancialAccountId, schedule.LedgerBookId, exception.GetType().Name);
            }
        }
        return completed;
    }

    /// <summary>The start of the current intraday interval when it is still to be compared, else null.</summary>
    private DateTimeOffset? IntradayBucket(Guid accountId, DateTimeOffset nowUtc)
    {
        if (options.IntradayRunInterval is not { } interval)
            return null;
        var bucket = new DateTimeOffset(nowUtc.UtcTicks - nowUtc.UtcTicks % interval.Ticks, TimeSpan.Zero);
        return _lastIntradayRun.TryGetValue(accountId, out var last) && last >= bucket ? null : bucket;
    }

    /// <summary>
    /// Compares the sources as they stand now. A fill that has reached one source but not yet the other
    /// would raise false cash and share breaks, so the run waits for the next tick while one is newer
    /// than the drift window; an older unposted fill no longer waits and is reported. A failure is
    /// logged and not retried until the next interval, and never stops the daily comparison.
    /// </summary>
    private async Task<bool> RunIntradayAsync(ThreeWayReconciliationScopeDto scope, ReconciliationBreakQueueScope access,
        DateTimeOffset bucket, CancellationToken ct)
    {
        try
        {
            var now = _time.GetUtcNow();
            if (HasFillInFlight(await sources.ReadAsync(scope, now, ct).ConfigureAwait(false), now))
            {
                logger.LogInformation("Intraday three-way comparison for account {AccountId} is waiting for a recent fill to post.",
                    scope.FinancialAccountId);
                return false;
            }
            _lastIntradayRun[scope.FinancialAccountId] = bucket;
            await reconciliation.RunAsync(scope.FinancialAccountId, access, new(scope.LedgerBookId, scope.AccountingPeriodId,
                $"intraday:{bucket.UtcDateTime:yyyy-MM-ddTHH:mm}"), ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _lastIntradayRun[scope.FinancialAccountId] = bucket;
            logger.LogWarning("Intraday three-way comparison for account {AccountId}, book {BookId} was blocked ({FailureType}).",
                scope.FinancialAccountId, scope.LedgerBookId, exception.GetType().Name);
            return false;
        }
    }

    private bool HasFillInFlight(IReadOnlyList<ThreeWaySourceSnapshotDto> snapshots, DateTimeOffset now)
    {
        var ledger = snapshots.SingleOrDefault(source => source.Source == "ledger");
        var broker = snapshots.SingleOrDefault(source => source.Source == "broker");
        if (ledger is null || broker is null)
            return false;
        var recent = ledger.Fills.Concat(broker.Fills)
            .Where(fill => now - fill.ExecutedAtUtc <= options.MaximumSourceDrift)
            .Select(fill => "fill:" + (fill.BrokerActivityId ?? fill.FillKey)).ToHashSet(StringComparer.Ordinal);
        return recent.Count > 0 && ThreeWayFillMatcher.Match(ledger, broker, options.FillPriceTolerance, options.FillFeeTolerance,
                options.MaximumSourceDrift)
            // Only a fill found on one side has a missing operand; a paired fill has both.
            .Any(check => (check.LeftAmount is null || check.RightAmount is null) && recent.Contains(check.CheckId));
    }

    /// <summary>
    /// Re-syncs the linked broker account through the same path as the operator endpoint. A failed
    /// refresh is not compared around: the retained broker observation simply stays old, and the
    /// comparison's source-age check then blocks the daily run instead of reading stale evidence.
    /// </summary>
    private async Task RefreshBrokerIfDueAsync(ThreeWayReconciliationScopeDto scope, DateTimeOffset nowUtc, bool force, CancellationToken ct)
    {
        var accountId = scope.FinancialAccountId;
        if (brokerage is null || (options.BrokerRefreshInterval is null && !force))
            return;
        if (!force && options.BrokerRefreshInterval is { } interval
            && _lastBrokerRefresh.TryGetValue(accountId, out var last) && nowUtc - last < interval)
            return;
        _lastBrokerRefresh[accountId] = nowUtc;
        try
        {
            // An owned connection is read only for its owner, and the sync compares the owner exactly, so
            // this passes the retained spelling the authorization returned, not the schedule's.
            var status = await brokerage.RunSyncAsync(accountId, new WorkstationBrokerageSyncRunRequestDto(
                RequestedBy: "three-way-reconciliation-schedule"), ct, scope.TenantId, scope.CompanyId).ConfigureAwait(false);
            // A refused or failed read returns a status instead of throwing. Only the outcome is logged,
            // without the account: its own sync status and blocked daily run name it.
            if (status.Health is not WorkstationBrokerageSyncHealth.Healthy)
                logger.LogWarning("A scheduled broker refresh ended {Health}; portfolio received: {PortfolioReceived}, activity received: {ActivityReceived}. Review the sync status of the scheduled accounts.",
                    status.Health, status.PortfolioReceived, status.ActivityReceived);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // No account identity in the log: the affected account surfaces through its blocked daily run.
            logger.LogWarning("Scheduled broker refresh failed ({FailureType}); the retained broker observation was not updated.",
                exception.GetType().Name);
        }
    }
}
