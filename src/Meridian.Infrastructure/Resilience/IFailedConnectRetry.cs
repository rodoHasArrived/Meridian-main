namespace Meridian.Infrastructure.Resilience;

/// <summary>
/// A streaming client that can go on trying in the background after its first connection failed.
/// </summary>
internal interface IFailedConnectRetry
{
    /// <summary>
    /// Starts the reconnect that a lost connection gets. Returns false, and starts nothing, when the
    /// last connect did not fail or when a retry cannot fix the failure.
    /// </summary>
    bool TryReconnectAfterFailedConnect();
}
