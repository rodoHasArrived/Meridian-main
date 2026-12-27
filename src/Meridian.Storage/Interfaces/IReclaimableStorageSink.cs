using Meridian.Domain.Events;

namespace Meridian.Storage.Interfaces;

/// <summary>
/// A sink that can hand back events it accepted but has not stored. Without this, a caller that
/// records those events elsewhere cannot stop the sink from storing them too, for example when it
/// writes its buffers at shutdown, and they end up stored twice.
/// </summary>
public interface IReclaimableStorageSink : IStorageSink
{
    /// <summary>
    /// Passes each buffered event to <paramref name="takeOver"/> and forgets it once that succeeds.
    /// Nothing is written meanwhile. When a call fails, that event and the rest stay buffered and
    /// the failure is thrown.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when every accepted event that was not handed back is durably stored.
    /// <see langword="false"/> when some reached a file but the disk has not confirmed them, so the
    /// caller must keep its own record of them.
    /// </returns>
    Task<bool> ReclaimUnflushedAsync(Func<MarketEvent, CancellationToken, Task> takeOver, CancellationToken ct = default);
}
