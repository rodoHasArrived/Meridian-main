namespace Meridian.DataIntegration.Historical;

/// <summary>Builds one bar from files in reading order, each added by single trades or by whole minutes.</summary>
internal sealed class HistoricalBarAccumulator
{
    private readonly HashSet<string> _sources = new(StringComparer.OrdinalIgnoreCase);
    private decimal _open;
    private decimal _high;
    private decimal _low;
    private decimal _close;
    private long _volume;
    private decimal _pxVolume;
    private int _tradeCount;
    private bool _initialized;
    private bool _hasUnattributedEvents;
    private bool _adjustmentInitialized;
    private bool? _isAdjusted;

    // The positions behind the prices that AddMinute set. Add needs none: files come in reading order, and
    // one file is added either by minute or by trade, so what Add saw is always older than the next minute.
    private long _closeAt;
    private long _highAt;
    private long _lowAt;

    /// <summary>The scale an exact sum has.</summary>
    private byte _pxVolumeScale;

    public HistoricalBarAccumulator(DateTimeOffset start)
    {
        Start = start;
    }

    public DateTimeOffset Start { get; }

    /// <summary>Distinct non-null provenance labels of the events folded into this bucket.</summary>
    public IReadOnlyCollection<string> Sources => _sources;

    public void Add(decimal price, long size, string? source, bool? isAdjusted)
    {
        if (!_initialized)
        {
            _open = price;
            _high = price;
            _low = price;
            _initialized = true;
        }
        else
        {
            if (price > _high)
                _high = price;
            if (price < _low)
                _low = price;
        }

        _close = price;
        if (size > 0)
        {
            _volume += size;
            var value = price * size;
            _pxVolume += value;
            _pxVolumeScale = Math.Max(_pxVolumeScale, value.Scale);
        }
        _tradeCount++;

        if (source is null)
        {
            _hasUnattributedEvents = true;
        }
        else
        {
            _sources.Add(source);
        }

        // Regime folding: the bucket keeps a regime only while every contributing event
        // agrees on one; any disagreement or undeclared regime collapses to null (unknown).
        if (!_adjustmentInitialized)
        {
            _isAdjusted = isAdjusted;
            _adjustmentInitialized = true;
        }
        else if (_isAdjusted != isAdjusted)
        {
            _isAdjusted = null;
        }
    }

    /// <summary>
    /// Whether nothing was rounded up to the last whole minute, so the result equals adding single trades.
    /// Rounding in trades added after that is the same in both.
    /// </summary>
    public bool IsExact { get; private set; } = true;

    /// <summary>The positions of the first and last file added by minute.</summary>
    public int FirstMinuteFile { get; private set; } = -1;
    public int LastMinuteFile { get; private set; } = -1;

    /// <summary>
    /// Adds one minute of a file. Files come in reading order, and a file's minutes in the order of
    /// <see cref="HistoricalMinuteBars.Minutes"/>, so the first minute added holds the bar's first trade.
    /// </summary>
    /// <param name="minute">The minute.</param>
    /// <param name="sources">The source labels of the minute's file.</param>
    /// <param name="fileIndex">The position of the file in reading order.</param>
    /// <exception cref="OverflowException">The bar must be built from single trades.</exception>
    public void AddMinute(in HistoricalMinuteBar minute, string[] sources, int fileIndex)
    {
        var file = (long)fileIndex << 32;
        if (!_initialized)
            _open = minute.Open;
        if (!_initialized || file + minute.CloseAt > _closeAt)
            (_close, _closeAt) = (minute.Close, file + minute.CloseAt);
        if (!_initialized || minute.High > _high || (minute.High == _high && file + minute.HighAt < _highAt))
            (_high, _highAt) = (minute.High, file + minute.HighAt);
        if (!_initialized || minute.Low < _low || (minute.Low == _low && file + minute.LowAt < _lowAt))
            (_low, _lowAt) = (minute.Low, file + minute.LowAt);
        _volume += minute.Volume;
        _pxVolume += minute.PxVolume;
        _pxVolumeScale = Math.Max(_pxVolumeScale, minute.PxVolumeScale);
        IsExact &= _pxVolume.Scale == _pxVolumeScale;
        if (FirstMinuteFile < 0)
            FirstMinuteFile = fileIndex;
        LastMinuteFile = fileIndex;
        _tradeCount += minute.TradeCount;
        _hasUnattributedEvents |= (minute.Sources & HistoricalMinuteBar.Unattributed) != 0;
        for (var index = 0; index < sources.Length; index++)
        {
            if ((minute.Sources & (1UL << index)) != 0)
                _sources.Add(sources[index]);
        }

        // As in Add. A trade whose value overflowed starts the bar but not its regime.
        if (!_adjustmentInitialized)
            _isAdjusted = minute.IsAdjusted;
        else if (_isAdjusted != minute.IsAdjusted)
            _isAdjusted = null;
        _adjustmentInitialized = true;
        _initialized = true;
    }

    public HistoricalBarPoint ToPoint()
    {
        var vwap = _volume > 0 ? _pxVolume / _volume : _close;
        var source = _sources.Count switch
        {
            0 => null,
            1 when !_hasUnattributedEvents => _sources.First(),
            _ => HistoricalBarPoint.MixedSources
        };
        return new HistoricalBarPoint(Start, _open, _high, _low, _close, _volume, vwap, _tradeCount, source, _isAdjusted);
    }
}
