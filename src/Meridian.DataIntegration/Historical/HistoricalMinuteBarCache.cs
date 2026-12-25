namespace Meridian.DataIntegration.Historical;

/// <summary>
/// Keeps the minutes of closed files in memory for repeated chart requests, least recently used out
/// first. One file is read once however many requests ask for it at the same time.
/// </summary>
internal sealed class HistoricalMinuteBarCache(long? capacityBytes = null)
{
    private const long MiB = 1024 * 1024;

    /// <summary>
    /// 1/64 of the memory this process may use, from 64 to 256 MiB. 64 MiB holds about 360 days of
    /// round-the-clock trading, or 1,300 regular US equity sessions.
    /// </summary>
    public static long DefaultCapacityBytes { get; } =
        Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 64, 64 * MiB, 256 * MiB);

    private readonly long _capacityBytes = capacityBytes ?? DefaultCapacityBytes;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Path, string Symbol), LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _recent = [];
    private readonly Dictionary<(string Path, string Symbol, HistoricalFileStamp Stamp), Reading> _readings = [];
    private long _bytes;

    public long Bytes
    {
        get
        {
            lock (_gate)
                return _bytes;
        }
    }

    /// <param name="path">The file.</param>
    /// <param name="symbol">The symbol whose trades are wanted.</param>
    /// <param name="stamp">The file's version now. An entry for any other version is not used.</param>
    /// <param name="request">
    /// The chart request this file is read for. Files kept for a request are not dropped for its later
    /// files. A range that is larger than the memory limit thus reuses the part that fits, each time.
    /// </param>
    /// <param name="read">
    /// Reads the file. A complete result is kept under <paramref name="stamp"/>. If the file changes during
    /// the read, that is a stamp it never has again, so no later request is given the result. A failed
    /// result is given only to the requests that waited for it.
    /// </param>
    /// <param name="ct">Cancels this request only. Another request that waits for the same file reads it instead.</param>
    public async Task<HistoricalMinuteBars> GetOrReadAsync(
        string path, string symbol, HistoricalFileStamp stamp, object request,
        Func<CancellationToken, Task<HistoricalMinuteBars>> read, CancellationToken ct)
    {
        var key = (path, symbol, stamp);
        Reading? reading;
        lock (_gate)
        {
            if (TryGet((path, symbol), stamp, request) is { } known)
                return known;
            if (!_readings.TryGetValue(key, out reading))
                _readings.Add(key, reading = new Reading());
            reading.Requests++;
        }

        try
        {
            await reading.Turn.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_gate)
                {
                    if ((TryGet((path, symbol), stamp, request) ?? reading.Result) is { } finished)
                        return finished;
                }

                var bars = await read(ct).ConfigureAwait(false);
                lock (_gate)
                {
                    reading.Result = bars;
                    // A request that comes from now on did not wait for this result.
                    Forget(key, reading);
                    if (bars.Failure is null)
                        Add((path, symbol), stamp, request, bars);
                }

                return bars;
            }
            finally
            {
                reading.Turn.Release();
            }
        }
        finally
        {
            lock (_gate)
            {
                if (--reading.Requests == 0)
                    Forget(key, reading);
            }
        }
    }

    private void Forget((string, string, HistoricalFileStamp) key, Reading reading)
    {
        if (_readings.TryGetValue(key, out var current) && ReferenceEquals(current, reading))
            _readings.Remove(key);
    }

    private HistoricalMinuteBars? TryGet((string, string) key, HistoricalFileStamp stamp, object request)
    {
        if (!_entries.TryGetValue(key, out var node) || node.Value.Stamp != stamp)
            return null;
        node.Value.LastRequest = request;
        _recent.Remove(node);
        _recent.AddFirst(node);
        return node.Value.Bars;
    }

    private void Add((string Path, string Symbol) key, HistoricalFileStamp stamp, object request, HistoricalMinuteBars bars)
    {
        if (_entries.TryGetValue(key, out var old))
            Remove(old);
        var entry = new Entry(key, stamp, bars, bars.EstimatedBytes + 2L * key.Path.Length) { LastRequest = request };
        if (entry.Bytes > _capacityBytes)
            return;
        while (_bytes + entry.Bytes > _capacityBytes)
        {
            var last = _recent.Last!;
            if (ReferenceEquals(last.Value.LastRequest, request))
                return;
            Remove(last);
        }

        _entries.Add(key, _recent.AddFirst(entry));
        _bytes += entry.Bytes;
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _recent.Remove(node);
        _entries.Remove(node.Value.Key);
        _bytes -= node.Value.Bytes;
    }

    private sealed record Entry((string Path, string Symbol) Key, HistoricalFileStamp Stamp, HistoricalMinuteBars Bars, long Bytes)
    {
        public required object LastRequest { get; set; }
    }

    private sealed class Reading
    {
        public SemaphoreSlim Turn { get; } = new(1, 1);
        public int Requests { get; set; }
        public HistoricalMinuteBars? Result { get; set; }
    }
}
