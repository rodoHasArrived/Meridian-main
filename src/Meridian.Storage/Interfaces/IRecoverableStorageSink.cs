namespace Meridian.Storage.Interfaces;

/// <summary>
/// A sink that keeps its own durable record of writes it still owes, and can resume them after a
/// restart. The owner calls <see cref="RecoverAsync"/> once at startup, before new events arrive.
/// </summary>
public interface IRecoverableStorageSink : IStorageSink
{
    /// <summary>
    /// Loads what an earlier run still owed and starts delivering it. A destination that is still
    /// unavailable does not fail recovery: the debt stays recorded and is retried on later flushes.
    /// </summary>
    Task RecoverAsync(CancellationToken ct = default);
}

/// <summary>Startup recovery for callers that hold any <see cref="IStorageSink"/>.</summary>
public static class StorageSinkRecoveryExtensions
{
    /// <summary>Recovers <paramref name="sink"/> when it is an <see cref="IRecoverableStorageSink"/>; otherwise does nothing.</summary>
    public static Task RecoverIfSupportedAsync(this IStorageSink sink, CancellationToken ct = default) =>
        sink is IRecoverableStorageSink recoverable ? recoverable.RecoverAsync(ct) : Task.CompletedTask;
}
