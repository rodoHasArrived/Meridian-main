namespace Meridian.Connectivity.Fix;

/// <summary>Session lifecycle as reported to operators.</summary>
public enum FixDropCopySessionState
{
    /// <summary>Configuration is invalid; the session was never started.</summary>
    NotConfigured,
    Starting,
    LoggedOn,
    Disconnected,
    /// <summary>The engine or journal failed; the book is not being updated.</summary>
    Faulted,
    Stopped
}

/// <summary>Operator-facing health and provenance for the drop-copy session. Contains no secrets.</summary>
public sealed record FixDropCopyStatus(
    string ProviderId,
    string DisplayName,
    FixDropCopySessionState State,
    IReadOnlyList<string> ConfigurationErrors,
    string Engine,
    string EngineVersion,
    string License,
    string? SessionId,
    string AccountId,
    string AccountCurrency,
    DateTimeOffset? LastLogonUtc,
    DateTimeOffset? LastLogoutUtc,
    DateTimeOffset? LastApplicationMessageUtc,
    long ApplicationMessagesReceived,
    long BlockedOutboundApplicationMessages,
    IReadOnlyDictionary<string, long> IgnoredMessageTypes,
    FixDropCopyBookCounts Book,
    bool JournalTornTailDiscarded,
    string? Fault,
    string ReadOnlyGuarantee);
