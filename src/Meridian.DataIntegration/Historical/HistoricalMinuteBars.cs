using System.Runtime.CompilerServices;

namespace Meridian.DataIntegration.Historical;

/// <summary>One minute of trades from one file, holding what any whole-minute bar needs from them.</summary>
internal struct HistoricalMinuteBar
{
    public long StartTicks;
    public decimal Open;
    public decimal High;
    public decimal Low;
    public decimal Close;
    public decimal PxVolume;
    public long Volume;
    public int TradeCount;

    // Where in the file these trades were, so that a longer bar closes on the trade read last, and a tie
    // for high or low keeps the price as it was first written (1.0 or 1.00).
    public int CloseAt;
    public int HighAt;
    public int LowAt;

    /// <summary>Bit n is source n of the file. The top bit marks a trade that names no source.</summary>
    public ulong Sources;
    public byte PxVolumeScale;
    public bool? IsAdjusted;

    public const ulong Unattributed = 1UL << 63;
}

/// <summary>
/// One symbol's trades in one file, by minute. Every bar interval is a whole number of minutes and every
/// date bound is a UTC midnight, so any requested bar can be built from these.
/// </summary>
internal sealed class HistoricalMinuteBars(
    HistoricalMinuteBar[] minutes, string[] sources, bool isOrderDependent, bool readAsText, Exception? failure)
{
    /// <summary>In the order of each minute's first trade in the file, which is not always the order of time.</summary>
    public HistoricalMinuteBar[] Minutes { get; } = minutes;
    public string[] Sources { get; } = sources;

    /// <summary>
    /// The result depends on adding up single trades in file order: a sum was rounded or overflowed, or
    /// one source is spelled in two letter cases. Bars must then be built from the trades, and there are no
    /// minutes here.
    /// </summary>
    public bool IsOrderDependent { get; } = isOrderDependent;

    /// <summary>The UTF-8 reader could not read this file to its end, so only the text reader may be used.</summary>
    public bool ReadAsText { get; } = readAsText;

    /// <summary>Why reading stopped early. The minutes hold the trades read before that.</summary>
    public Exception? Failure { get; } = failure;

    public long EstimatedBytes =>
        256L + (long)Minutes.Length * Unsafe.SizeOf<HistoricalMinuteBar>() + Sources.Sum(static source => 32L + source.Length * 2L);

    internal sealed class Builder
    {
        private readonly Dictionary<long, int> _indexes = [];
        private readonly List<string> _sources = [];
        private HistoricalMinuteBar[] _minutes = new HistoricalMinuteBar[64];
        private int _count;
        private int _trades;
        private int _current = -1;
        private string? _lastSource;
        private int _lastSourceIndex;
        private bool _isOrderDependent;

        public void Add(HistoricalTradePrint trade)
        {
            if (_isOrderDependent)
                return;

            ref var minute = ref MinuteAt(trade.Timestamp.UtcTicks - trade.Timestamp.UtcTicks % TimeSpan.TicksPerMinute);
            var at = _trades++;
            if (minute.TradeCount == 0)
            {
                minute.Open = minute.High = minute.Low = trade.Price;
                minute.HighAt = minute.LowAt = at;
                minute.IsAdjusted = trade.IsAdjusted;
            }
            else
            {
                if (trade.Price > minute.High)
                    (minute.High, minute.HighAt) = (trade.Price, at);
                if (trade.Price < minute.Low)
                    (minute.Low, minute.LowAt) = (trade.Price, at);
                if (minute.IsAdjusted != trade.IsAdjusted)
                    minute.IsAdjusted = null;
            }

            minute.Close = trade.Price;
            minute.CloseAt = at;
            minute.TradeCount++;
            minute.Sources |= SourceBit(trade.Source);
            if (trade.Size > 0)
            {
                minute.Volume += trade.Size;
                try
                {
                    var value = trade.Price * trade.Size;
                    minute.PxVolume += value;
                    minute.PxVolumeScale = Math.Max(minute.PxVolumeScale, value.Scale);
                }
                catch (OverflowException)
                {
                    _isOrderDependent = true;
                }

                // Decimal addition keeps the larger scale unless it has to round.
                if (minute.PxVolume.Scale != minute.PxVolumeScale)
                    _isOrderDependent = true;
            }

            if (_trades == int.MaxValue)
                _isOrderDependent = true;
        }

        public HistoricalMinuteBars Build(bool readAsText, Exception? failure = null) => _isOrderDependent
            ? new([], [], isOrderDependent: true, readAsText, failure)
            : new(_minutes[.._count], [.. _sources], isOrderDependent: false, readAsText, failure);

        private ref HistoricalMinuteBar MinuteAt(long startTicks)
        {
            if (_current >= 0 && _minutes[_current].StartTicks == startTicks)
                return ref _minutes[_current];
            if (!_indexes.TryGetValue(startTicks, out _current))
            {
                if (_count == _minutes.Length)
                    Array.Resize(ref _minutes, _count * 2);
                _current = _count++;
                _indexes.Add(startTicks, _current);
                _minutes[_current].StartTicks = startTicks;
            }

            return ref _minutes[_current];
        }

        private ulong SourceBit(string? source)
        {
            if (source is null)
                return HistoricalMinuteBar.Unattributed;
            // Nearly every trade names the source of the one before it.
            if (!string.Equals(source, _lastSource, StringComparison.Ordinal))
            {
                var index = IndexOfSource(source);
                if (index >= 63 || !string.Equals(_sources[index], source, StringComparison.Ordinal))
                {
                    _isOrderDependent = true;
                    return 0;
                }

                (_lastSource, _lastSourceIndex) = (source, index);
            }

            return 1UL << _lastSourceIndex;
        }

        private int IndexOfSource(string source)
        {
            var index = _sources.FindIndex(known => string.Equals(known, source, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                return index;
            _sources.Add(source);
            return _sources.Count - 1;
        }
    }
}
