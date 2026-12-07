using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meridian.Ui.Shared.Services;

/// <summary>Options for the paper stock-split adjustment job.</summary>
public sealed class PaperStockSplitOptions
{
    /// <summary>Configuration section bound to these options.</summary>
    public const string SectionKey = "PaperTrading:StockSplits";

    /// <summary>Whether the job runs. Off by default, so hosts opt in.</summary>
    public bool Enabled { get; set; }

    /// <summary>How often the job looks for newly effective splits.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Applies Security Master stock splits and reverse splits to open paper positions. Each pass
/// walks the active paper sessions; for every open equity-style position it finds effective
/// (non-cancelled, amendment-collapsed) split actions whose ex-date has arrived and falls after the
/// position opened, and records each through <see cref="PaperSessionPersistenceService.RecordSplitAsync"/>.
/// That persists the split before applying it and rebuilds the book by replay, so a split applies
/// once, survives restart, and lands at its ex-date among the fills. Other corporate-action types
/// (mergers, spin-offs, paydowns, dividends) change cost or cash and are not applied here.
/// </summary>
public sealed class PaperStockSplitService(
    IServiceProvider serviceProvider,
    IOptions<PaperStockSplitOptions> options,
    ILogger<PaperStockSplitService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogDebug("Paper stock-split adjustment is disabled ({Section}:Enabled is false).", PaperStockSplitOptions.SectionKey);
            return;
        }

        if (serviceProvider.GetService<PaperSessionPersistenceService>() is null
            || serviceProvider.GetService<ISecurityMasterQueryService>() is null)
        {
            logger.LogWarning("Paper stock-split adjustment is enabled but idle: paper sessions or the Security Master are not registered in this host.");
            return;
        }

        var interval = options.Value.PollInterval > TimeSpan.Zero ? options.Value.PollInterval : TimeSpan.FromHours(1);
        using var timer = new PeriodicTimer(interval, _timeProvider);
        do
        {
            try
            {
                var applied = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                if (applied > 0)
                    logger.LogInformation("Paper stock-split adjustment applied {Count} split(s).", applied);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Paper stock-split pass failed; retrying on the next interval.");
            }
        }
        while (await WaitForNextTickAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Runs one pass at the current time and returns how many splits it applied. Does nothing when
    /// the job is disabled or its dependencies are not registered.
    /// </summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        if (!options.Value.Enabled)
            return 0;

        var persistence = serviceProvider.GetService<PaperSessionPersistenceService>();
        var securityMaster = serviceProvider.GetService<ISecurityMasterQueryService>();
        if (persistence is null || securityMaster is null)
            return 0;

        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var applied = 0;
        foreach (var session in persistence.GetSessions())
        {
            ct.ThrowIfCancellationRequested();
            if (!session.IsActive || persistence.GetActivePortfolio(session.SessionId) is not { } portfolio)
                continue;

            var recorded = persistence.GetRecordedSplitKeys(session.SessionId);
            foreach (var position in portfolio.GetOpenSplitEligiblePositions())
            {
                foreach (var split in await FindDueSplitsAsync(securityMaster, position, now, today, ct).ConfigureAwait(false))
                {
                    if (recorded.Contains(split.Key))
                        continue;
                    try
                    {
                        if (await persistence.RecordSplitAsync(session.SessionId, split, ct).ConfigureAwait(false))
                            applied++;
                    }
                    catch (NotSupportedException ex)
                    {
                        logger.LogWarning(
                            "Paper session {SessionId} cannot take split {CorporateActionId} for {Symbol}: {Reason}",
                            session.SessionId, split.CorporateActionId, split.Symbol, ex.Message);
                        break;
                    }
                }
            }
        }

        return applied;
    }

    private async Task<IReadOnlyList<PaperSessionSplitRecord>> FindDueSplitsAsync(
        ISecurityMasterQueryService securityMaster,
        SplitEligiblePositionSnapshot position,
        DateTimeOffset now,
        DateOnly today,
        CancellationToken ct)
    {
        var securityId = position.SecurityId;
        if (securityId is null)
        {
            var security = await securityMaster
                .GetByIdentifierAsync(SecurityIdentifierKind.Ticker, position.Symbol.Trim().ToUpperInvariant(), provider: null, ct, now)
                .ConfigureAwait(false);
            securityId = security?.SecurityId;
        }

        if (securityId is null)
        {
            logger.LogDebug("Paper position {Symbol} has no Security Master identity; no splits checked.", position.Symbol);
            return [];
        }

        var openedOn = position.OpenedAt is { } opened ? DateOnly.FromDateTime(opened.UtcDateTime) : today;
        var actions = await securityMaster.GetCorporateActionsAsync(securityId.Value, ct).ConfigureAwait(false);
        return CorporateActionEffectiveStateProjector.Project(actions, now)
            .Where(static state => !state.IsCancelled)
            .Select(state => (State: state, Terms: CorporateActionTerms.From(state.Effective) as SplitCorporateActionTerms))
            .Where(candidate => candidate.Terms is { Ratio: > 0m and not 1m }
                && candidate.State.Effective.ExDate > openedOn
                && candidate.State.Effective.ExDate <= today)
            .OrderBy(static candidate => candidate.State.Effective.ExDate)
            .Select(candidate => PaperSessionSplitRecord.Create(
                position.AccountId,
                position.Symbol,
                candidate.State.Effective.CorpActId,
                candidate.Terms!.Ratio!.Value,
                candidate.State.Effective.ExDate,
                new DateTimeOffset(candidate.State.Effective.ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)))
            .ToArray();
    }

    private static async Task<bool> WaitForNextTickAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>Registers the paper stock-split adjustment job.</summary>
public static class PaperStockSplitServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="PaperStockSplitOptions"/> from <see cref="PaperStockSplitOptions.SectionKey"/>
    /// and registers the job as a singleton and hosted service. It stays idle unless enabled.
    /// </summary>
    public static IServiceCollection AddPaperStockSplits(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<PaperStockSplitOptions>(configuration.GetSection(PaperStockSplitOptions.SectionKey));
        services.TryAddSingleton<PaperStockSplitService>();
        services.AddHostedService(sp => sp.GetRequiredService<PaperStockSplitService>());
        return services;
    }
}
