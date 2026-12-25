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
    Task ReclaimUnflushedAsync(Func<MarketEvent, CancellationToken, Task> takeOver, CancellationToken ct = default);
}
