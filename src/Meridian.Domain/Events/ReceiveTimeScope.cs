using System.Diagnostics;

namespace Meridian.Domain.Events;

/// <summary>
/// Carries the time a provider message arrived from the socket to the events made from it, so that
/// <see cref="MarketEvent.StampReceiveTime"/> does not count parsing, or the wait behind earlier events
/// of the same message, as time before arrival.
/// </summary>
/// <remarks>
/// The scope follows the asynchronous flow of the message's handler and ends with it: work the handler
/// leaves running afterwards falls back to the clock.
/// </remarks>
public sealed class ReceiveTimeScope : IDisposable
{
    private static readonly AsyncLocal<ReceiveTimeScope?> Current = new();

    private readonly long _utcTicks = DateTime.UtcNow.Ticks;
    private readonly long _monotonic = Stopwatch.GetTimestamp();
    private int _stamped = -1;
    private volatile bool _ended;

    private ReceiveTimeScope()
    {
    }

    /// <summary>Starts a scope at the current time. Call it as soon as the message is complete.</summary>
    public static ReceiveTimeScope Begin()
    {
        var scope = new ReceiveTimeScope();
        Current.Value = scope;
        return scope;
    }

    public void Dispose()
    {
        _ended = true;
        Current.Value = null;
    }

    /// <summary>
    /// The arrival time of the message being handled, or now. Events of one message are a tick apart:
    /// replay by receipt and corrections rely on the order in which events arrived.
    /// </summary>
    internal static (DateTimeOffset Utc, long Monotonic) Stamp()
    {
        if (Current.Value is not { _ended: false } scope)
            return (DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());

        var index = Interlocked.Increment(ref scope._stamped);
        return (new DateTimeOffset(scope._utcTicks + index, TimeSpan.Zero), scope._monotonic + index);
    }
}
