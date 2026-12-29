using System.Collections.Concurrent;
using System.Threading.Channels;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;

namespace Meridian.Strategies.Live;

/// <summary>
/// What the session lets others see of a run before it ends: an observation retained when the
/// activation begins, at each day close and when the activation ends, and the activity the engine reports on request.
/// </summary>
internal sealed partial class LiveStrategyRunSession
{
    /// <summary>How long an ended session waits for its captured observations to be written.</summary>
    private static readonly TimeSpan ObservationDrainTimeout = TimeSpan.FromSeconds(5);

    // An observation is added once under its identifier, so writing one again cannot count it twice.
    private static readonly TimeSpan FirstObservationRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestObservationRetry = TimeSpan.FromMinutes(1);

    // One entry per day close, so the queue stays small however slow the store is.
    private readonly Channel<StrategyRunObservationDto> _pendingObservations =
        Channel.CreateUnbounded<StrategyRunObservationDto>(new UnboundedChannelOptions { SingleReader = true });
    // Kept until written, so an ended session can say which ones it could not save.
    private readonly ConcurrentDictionary<int, StrategyRunObservationDto> _unwrittenObservations = new();
    // The first ends a wait between attempts when the session ends; the second ends the attempts.
    private readonly CancellationTokenSource _observationsEnding = new();
    private readonly CancellationTokenSource _observationWritesStopped = new();
    private TimeProvider _observationTime = TimeProvider.System;
    private Task? _observationWriter;

    private readonly string _activationId = Guid.NewGuid().ToString("N");
    private IStrategyRunObservationStore? _observations;
    private StrategyRunObservationSignal? _observationSignal;
    private bool _resumesRun;
    private bool _continuesRunBook;
    private string? _runBookGap;
    private int _observationSequence;
    private int _ordersPlaced;
    private int _ordersRefused;
    private int _ordersNotAccounted;
    private long _marketEventsSeen;
    private long _lastMarketEventUtcTicks;

    /// <summary>
    /// Retains this run's observations in <paramref name="store"/> and says so on
    /// <paramref name="signal"/>. Set before execution starts.
    /// </summary>
    internal void SetObservationStore(
        IStrategyRunObservationStore? store, StrategyRunObservationSignal? signal = null, TimeProvider? timeProvider = null)
    {
        _observationTime = timeProvider ?? TimeProvider.System;
        _observations = store;
        _observationSignal = signal;
    }

    /// <summary>What the session is doing now. Safe to call from any thread.</summary>
    internal StrategyRunActivity ReadActivity() =>
        new(IsPaused, _activatedAt, LastMarketEventAt, Interlocked.Read(ref _marketEventsSeen));

    private DateTimeOffset? LastMarketEventAt =>
        Interlocked.Read(ref _lastMarketEventUtcTicks) is var ticks and > 0
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;

    private DateOnly LastSeenDate =>
        DateOnly.FromDateTime((LastMarketEventAt ?? _activatedAt).UtcDateTime);

    private void NoteMarketEvent(DateTimeOffset at)
    {
        _metrics.EventsProcessed++;
        Interlocked.Increment(ref _marketEventsSeen);
        // Events can arrive out of order; the latest one seen is what says the feed is alive.
        if (at.UtcTicks > Interlocked.Read(ref _lastMarketEventUtcTicks))
            Interlocked.Exchange(ref _lastMarketEventUtcTicks, at.UtcTicks);
    }

    /// <summary>
    /// Captures what the run has done so far and hands it to the background writer. Nothing here
    /// waits on storage: the event loop, its fills and the strategy never wait on monitoring.
    /// </summary>
    private void CaptureObservation(DateOnly sessionDate, LivePortfolioObservation? captured, string kind)
    {
        if (_observations is not { } store)
            return;

        try
        {
            var portfolio = captured ?? CapturePortfolio();
            var progress = _metrics.ReadProgress();
            var sequence = ++_observationSequence;
            var awaitingApproval = _parkedClientOrderIds.Count;
            var observation = new StrategyRunObservationDto(
                $"{_activationId}-{sequence}",
                _run.RunId,
                _activationId,
                progress.StartedAt,
                _resumesRun,
                kind,
                sequence,
                sessionDate,
                DateTimeOffset.UtcNow,
                progress.StartingCapital,
                portfolio.Cash,
                portfolio.Equity,
                DescribesWholeAccount: _book is null,
                progress.MaxDrawdown,
                progress.MaxDrawdownFraction,
                portfolio.Positions.Values.Count(static position => position.Quantity != 0),
                progress.FillCount,
                progress.TradedNotional,
                progress.FillPrincipal,
                progress.Commissions,
                progress.FillsWithReportedCommission,
                Interlocked.Read(ref _marketEventsSeen),
                LastMarketEventAt,
                _ordersPlaced,
                _ordersRefused,
                awaitingApproval,
                Math.Max(0, _ordersByClientId.Count - awaitingApproval),
                _run.LastActivationId,
                portfolio.Marks,
                _continuesRunBook,
                _runBookGap,
                _ordersNotAccounted);

            _observationWriter ??= Task.Run(() => WriteObservationsAsync(store));
            _unwrittenObservations[sequence] = observation;
            _pendingObservations.Writer.TryWrite(observation);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Run {RunId} could not capture its observation for {SessionDate}; the run continues without it.",
                _run.RunId, sessionDate);
        }
    }

    /// <summary>
    /// Writes captured observations in order. A failure is logged, tried again, and never reaches
    /// the run: the run's own journal and result do not depend on it, but a pause its draft asks for
    /// does. When the session ends, a waiting write is tried again at once and then until
    /// <see cref="DrainObservationsAsync"/> gives up.
    /// </summary>
    private async Task WriteObservationsAsync(IStrategyRunObservationStore store)
    {
        await foreach (var observation in _pendingObservations.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var wait = FirstObservationRetry;
            while (true)
            {
                try
                {
                    await store.AppendAsync(observation, _observationWritesStopped.Token).ConfigureAwait(false);
                    _unwrittenObservations.TryRemove(observation.Sequence, out _);
                    // An activation that ended has nothing left to pause.
                    if (observation.Kind is StrategyRunMonitoringTokens.ObservationOpened or StrategyRunMonitoringTokens.ObservationDayClose)
                        _observationSignal?.Retained(observation.RunId);
                    break;
                }
                catch (OperationCanceledException) when (_observationWritesStopped.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Run {RunId} could not retain its observation for {SessionDate}; the run continues, and a pause at its loss tolerance waits for it.",
                        _run.RunId, observation.SessionDate);
                }

                var ending = _observationsEnding.IsCancellationRequested;
                try
                {
                    await Task.Delay(wait, _observationTime, ending ? _observationWritesStopped.Token : _observationsEnding.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (ending)
                        return;
                    // The session ended during the wait, which can be longer than the time left to write.
                    wait = FirstObservationRetry;
                    continue;
                }

                wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, LongestObservationRetry.Ticks));
            }
        }
    }

    /// <summary>
    /// Has the captured observations written without further waiting, bounded, and logs those that
    /// were not. Called once the run's own outcome is retained, so a slow store cannot delay that.
    /// </summary>
    private async Task DrainObservationsAsync()
    {
        _pendingObservations.Writer.TryComplete();
        if (_observationWriter is not { } writer)
            return;

        // Waking the writer can run its next attempt, so that is inside the bound too.
        var written = Task.WhenAll(_observationsEnding.CancelAsync(), writer);
        try
        {
            await written.WaitAsync(ObservationDrainTimeout, _observationTime).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await _observationWritesStopped.CancelAsync().ConfigureAwait(false);
            var unwritten = _unwrittenObservations.Values
                .OrderBy(static observation => observation.Sequence)
                .Select(static observation => $"{observation.Kind} {observation.SessionDate:yyyy-MM-dd}")
                .ToArray();
            _logger.LogError(
                "Run {RunId} ended and {Count} of its observations could not be confirmed as saved: {Observations}.",
                _run.RunId, unwritten.Length, string.Join(", ", unwritten));
        }
    }
}
