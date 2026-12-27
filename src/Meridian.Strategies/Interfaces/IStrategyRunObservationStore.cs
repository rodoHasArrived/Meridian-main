using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Interfaces;

/// <summary>What the store holds for one run. A line that cannot be read is counted, never repaired or ignored.</summary>
public sealed record StrategyRunObservationLoad(IReadOnlyList<StrategyRunObservationDto> Observations, int UnreadableLines);

/// <summary>
/// Append-only store of what paper and live runs had done at each day close. It is monitoring
/// evidence: no order check, promotion or ledger reads it.
/// </summary>
public interface IStrategyRunObservationStore
{
    /// <summary>Appends one observation. An observation already retained under its identifier is not added again.</summary>
    Task AppendAsync(StrategyRunObservationDto observation, CancellationToken ct = default);

    /// <summary>The run's readable observations in the order recorded, and how many lines could not be read.</summary>
    Task<StrategyRunObservationLoad> LoadAsync(string runId, CancellationToken ct = default);
}

/// <summary>What the trading engine is doing with a run now.</summary>
public sealed record StrategyRunActivity(
    bool IsPaused,
    DateTimeOffset ActivationStartedAt,
    DateTimeOffset? LastMarketEventAt,
    long EventsProcessed);

/// <summary>Reads the trading engine of this host. It cannot start, pause or stop a run.</summary>
public interface IStrategyRunActivitySource
{
    /// <summary>The run's current activity, or null when this engine is not running it.</summary>
    StrategyRunActivity? ReadActivity(string runId);
}

/// <summary>Ends a run that is retained as open but is not executing, such as one whose restart was deferred.</summary>
public interface IStrategyIdleRunCloser
{
    /// <summary>True when this host's engine is executing the run.</summary>
    bool IsExecuting(string runId);

    /// <summary>
    /// Records the run as cancelled, so it is not started again. Returns the ended run, or null when
    /// it is executing, unknown, or the host is starting a run or shutting down. It places and cancels no order.
    /// </summary>
    Task<Meridian.Strategies.Models.StrategyRunEntry?> EndIdleRunAsync(string runId, string reason, string actor, CancellationToken ct = default);
}
