namespace Meridian.Strategies.Models;

/// <summary>Whether a run was ever active, read from everything retained about it.</summary>
public enum StrategyRunActivationHistory : byte
{
    /// <summary>
    /// What is retained does not say. Treat the run as if it may already have traded: assuming it
    /// had not could make it buy again what it holds.
    /// </summary>
    Unknown = 0,

    /// <summary>Every state since the run was created is known, and none of them was active.</summary>
    NeverActive = 1,

    /// <summary>The run was active at least once, whatever happened to it since.</summary>
    WasActive = 2
}

public sealed partial record StrategyRunEntry
{
    /// <summary>
    /// What this snapshot alone says about whether the run was ever active. A deferral or a new
    /// start request replaces the state that would say so, so prefer
    /// <see cref="Interfaces.IStrategyRepository.GetActivationHistoryAsync"/>.
    /// </summary>
    internal StrategyRunActivationHistory ReadActivationHistory() =>
        ShowsActivity || LastLifecycleEvent == StrategyRunLifecycleEventType.Suspended
            ? StrategyRunActivationHistory.WasActive
            : IsKnownNeverActivated ? StrategyRunActivationHistory.NeverActive : StrategyRunActivationHistory.Unknown;

    /// <summary>
    /// What is known once this snapshot follows <paramref name="previous"/>, for which
    /// <paramref name="history"/> was known. Activity, once retained, is never forgotten.
    /// </summary>
    internal StrategyRunActivationHistory AdvanceActivationHistory(
        StrategyRunEntry previous, StrategyRunActivationHistory history)
    {
        if (history == StrategyRunActivationHistory.WasActive || ShowsActivity)
            return StrategyRunActivationHistory.WasActive;

        return LastLifecycleEvent switch
        {
            // A host can also stop during warmup, before the run's first activation.
            StrategyRunLifecycleEventType.Suspended when previous.LastLifecycleEvent is not
                (StrategyRunLifecycleEventType.StartRequested or StrategyRunLifecycleEventType.Suspended) =>
                StrategyRunActivationHistory.WasActive,
            // Older hosts retained an external start as Started without the facts that say so.
            StrategyRunLifecycleEventType.Started when previous.LastLifecycleEvent != StrategyRunLifecycleEventType.Started =>
                StrategyRunActivationHistory.Unknown,
            // The action it reports may have been a start.
            StrategyRunLifecycleEventType.EvidencePersistenceFailed => StrategyRunActivationHistory.Unknown,
            _ => history
        };
    }

    // An external start retains Started, which is also the state a run is created in; its facts differ.
    private bool ShowsActivity => TerminalStatus == Contracts.Workstation.StrategyRunStatus.Paused ||
        LastLifecycleEvent is StrategyRunLifecycleEventType.Activated or
            StrategyRunLifecycleEventType.Recovered or
            StrategyRunLifecycleEventType.Resumed or
            StrategyRunLifecycleEventType.PauseRequested or
            StrategyRunLifecycleEventType.Paused or
            StrategyRunLifecycleEventType.PauseFailed ||
        (LastLifecycleEvent == StrategyRunLifecycleEventType.Started && LifecycleFacts.Contains("strategy-running-entered"));
}
