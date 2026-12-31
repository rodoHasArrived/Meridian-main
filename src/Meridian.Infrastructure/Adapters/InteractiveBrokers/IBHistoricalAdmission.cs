using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.InteractiveBrokers;

/// <summary>Identity of a TWS historical bar request, independent of caller and request id.</summary>
internal sealed record IBHistoricalRequest(
    string Contract, string Exchange, string Measurement, string Size, string End, string Duration, bool RegularHours)
{
    internal int Units => Measurement == "BID_ASK" ? IBApiLimits.BidAskRequestWeight : 1;
    internal bool Small => Size is IBBarSizes.Secs1 or IBBarSizes.Secs5 or IBBarSizes.Secs10
        or IBBarSizes.Secs15 or IBBarSizes.Secs30;

    internal bool SameStream(IBHistoricalRequest other) =>
        Contract == other.Contract && Exchange == other.Exchange && Measurement == other.Measurement;
}

/// <summary>
/// One rolling budget per connection manager, surviving transport reconnects. Meridian keeps its
/// conservative ten-minute ceiling for all bar sizes. TWS adds two restrictions for small bars.
/// </summary>
internal sealed class IBHistoricalAdmission(TimeProvider clock)
{
    private static readonly TimeSpan MessageWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan IdenticalWindow = TimeSpan.FromSeconds(IBApiLimits.MinSecondsBetweenIdenticalRequests);
    internal static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _open = new(IBApiLimits.MaxConcurrentHistoricalRequests, IBApiLimits.MaxConcurrentHistoricalRequests);
    // Ordered by submission time with outstanding reservations at the end.
    private sealed class Charge(IBHistoricalRequest request)
    {
        public IBHistoricalRequest Request { get; } = request;
        public long? Submitted { get; set; }
        public TimeSpan Age(TimeProvider time, long now) =>
            Submitted is { } at ? time.GetElapsedTime(at, now) : TimeSpan.Zero;
    }

    private readonly List<Charge> _charges = [];
    private long? _violation;

    internal void NotifyViolation()
    {
        lock (_gate)
            _violation = clock.GetTimestamp();
    }

    internal RateLimitInfo Snapshot()
    {
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            Prune(now);
            var delay = ConnectionDelay(now);
            var used = _charges.Sum(c => c.Request.Units);
            if (used >= IBApiLimits.MaxHistoricalRequestsPer10Min)
                delay = Max(delay, IBApiLimits.HistoricalRequestWindow - _charges[0].Age(clock, now));
            return new RateLimitInfo("ibkr", used,
                IBApiLimits.MaxHistoricalRequestsPer10Min, IBApiLimits.HistoricalRequestWindow,
                delay > TimeSpan.Zero ? clock.GetUtcNow() + delay : null,
                delay > TimeSpan.Zero, delay > TimeSpan.Zero ? delay : null);
        }
    }

    internal async Task<T> RunAsync<T>(IBHistoricalRequest request, int headroomPercent,
        Action<TimeSpan>? onWait, Func<Task<T>> dispatch, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(headroomPercent);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(headroomPercent, 99);
        var capacity = Math.Max(request.Units,
            IBApiLimits.MaxHistoricalRequestsPer10Min * (100 - headroomPercent) / 100);

        var reservation = new Charge(request);
        while (true)
        {
            await _open.WaitAsync(ct).ConfigureAwait(false);
            TimeSpan delay;
            try
            {
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    var now = clock.GetTimestamp();
                    Prune(now);
                    delay = RequiredDelay(request, capacity, now);
                    if (delay <= TimeSpan.Zero)
                        _charges.Add(reservation);
                }

                // Failed sends and broker rejections consume budget too. Never wait for
                // a socket callback under the admission lock.
                if (delay <= TimeSpan.Zero)
                    return await Submit(reservation, dispatch).ConfigureAwait(false);
            }
            finally
            {
                _open.Release();
            }

            // A cooling stream does not occupy an open-request slot. Recheck all
            // limits atomically on wake, including when several timers fire together.
            onWait?.Invoke(delay);
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), clock, ct)
                .ConfigureAwait(false);
        }
    }

    // dispatch submits synchronously and returns a task for the response. A stalled
    // submission cannot age out of the budget before reaching the socket.
    private Task<T> Submit<T>(Charge reservation, Func<Task<T>> dispatch)
    {
        try
        {
            return dispatch();
        }
        finally
        {
            lock (_gate)
            {
                var firstPending = _charges.FindIndex(c => c.Submitted is null);
                _charges.Remove(reservation);
                reservation.Submitted = clock.GetTimestamp();
                _charges.Insert(firstPending, reservation);
            }
        }
    }

    private void Prune(long now)
    {
        while (_charges.Count > 0 && _charges[0].Age(clock, now) >= IBApiLimits.HistoricalRequestWindow)
            _charges.RemoveAt(0);
    }

    private TimeSpan ConnectionDelay(long now)
    {
        var delay = _violation is { } at ? Max(TimeSpan.Zero, Cooldown - clock.GetElapsedTime(at, now)) : TimeSpan.Zero;
        // BID_ASK is one socket message even though it costs two historical units.
        if (_charges.Count >= IBApiLimits.MaxMessagesPerSecond)
        {
            var oldest = _charges[^IBApiLimits.MaxMessagesPerSecond];
            delay = Max(delay, MessageWindow - oldest.Age(clock, now));
        }
        return delay;
    }

    private TimeSpan RequiredDelay(IBHistoricalRequest request, int capacity, long now)
    {
        var delay = ConnectionDelay(now);
        var total = request.Units;
        var stream = request.Units;
        // At most 60 entries. Walking newest first finds the expiry of the
        // last charge that must roll off, even for a two-unit BID_ASK request.
        for (var i = _charges.Count - 1; i >= 0; i--)
        {
            var prior = _charges[i].Request;
            var age = _charges[i].Age(clock, now);
            total += prior.Units;
            if (total > capacity)
                delay = Max(delay, IBApiLimits.HistoricalRequestWindow - age);

            if (!request.Small || !prior.Small || !request.SameStream(prior))
                continue;
            if (request == prior)
                delay = Max(delay, IdenticalWindow - age);
            if (age < IBApiLimits.SameContractWindow)
            {
                stream += prior.Units;
                if (stream > IBApiLimits.MaxSameContractRequestsPer2Sec)
                    delay = Max(delay, IBApiLimits.SameContractWindow - age);
            }
        }
        return delay;
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;
}
