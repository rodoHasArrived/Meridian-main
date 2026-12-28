namespace Meridian.QuantScript.Api;

/// <summary>
/// Extension methods on <see cref="PriceSeries"/> to produce return series.
/// </summary>
public static class PriceSeriesExtensions
{
    // Converting the closes first can create spurious variance in a constant
    // growth series (e.g. 100, 110, 121, 133.10). Callers exclude zero bases.
    internal static double SimpleReturn(decimal start, decimal end)
    {
        if (start == end)
            return 0;
        try
        {
            var change = end - start;
            var rate = change / start;
            // Keep enough significant digits even when the unscaled quotient
            // would round to zero at decimal's 28 fractional places.
            var scale = 1d;
            while (Math.Abs(rate) < 1e-12m)
            {
                change *= 1e12m;
                scale *= 1e12;
                rate = change / start;
            }
            // Remove trailing zeros before converting. Identical decimal values
            // with different scales can otherwise round to different doubles.
            return (double)(rate / 1.0000000000000000000000000000m) / scale;
        }
        catch (OverflowException)
        {
            // Opposite extremes or a very small base can exceed decimal range.
            return ((double)end - (double)start) / (double)start;
        }
    }

    /// <summary>Day-over-day arithmetic returns: (Close[t] - Close[t-1]) / Close[t-1].</summary>
    public static ReturnSeries DailyReturns(this PriceSeries series)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.Count < 2)
            return new ReturnSeries(series.Symbol, ReturnKind.Arithmetic, []);

        var pts = new List<ReturnPoint>(series.Count - 1);
        for (var i = 1; i < series.Bars.Count; i++)
        {
            var prev = series.Bars[i - 1].Close;
            var curr = series.Bars[i].Close;
            if (prev == 0)
                continue;
            pts.Add(new ReturnPoint(series.Bars[i].Date, SimpleReturn(prev, curr)));
        }
        return new ReturnSeries(series.Symbol, ReturnKind.Arithmetic, pts);
    }

    /// <summary>Day-over-day log returns: ln(Close[t] / Close[t-1]).</summary>
    public static ReturnSeries LogReturns(this PriceSeries series)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.Count < 2)
            return new ReturnSeries(series.Symbol, ReturnKind.Log, []);

        var pts = new List<ReturnPoint>(series.Count - 1);
        for (var i = 1; i < series.Bars.Count; i++)
        {
            var prev = (double)series.Bars[i - 1].Close;
            var curr = (double)series.Bars[i].Close;
            if (prev <= 0 || curr <= 0)
                continue;
            pts.Add(new ReturnPoint(series.Bars[i].Date, Math.Log(curr / prev)));
        }
        return new ReturnSeries(series.Symbol, ReturnKind.Log, pts);
    }

    /// <summary>Compounded cumulative return starting from 1.0.</summary>
    public static ReturnSeries CumulativeReturns(this PriceSeries series)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.Count < 2)
            return new ReturnSeries(series.Symbol, ReturnKind.Cumulative, []);

        double running = 1.0;
        var pts = new List<ReturnPoint>(series.Count - 1);
        for (var i = 1; i < series.Bars.Count; i++)
        {
            var prev = (double)series.Bars[i - 1].Close;
            var curr = (double)series.Bars[i].Close;
            if (prev == 0)
                continue;
            running *= curr / prev;
            pts.Add(new ReturnPoint(series.Bars[i].Date, running - 1.0));
        }
        return new ReturnSeries(series.Symbol, ReturnKind.Cumulative, pts);
    }

    /// <summary>Non-overlapping rolling returns over <paramref name="window"/> days.</summary>
    public static ReturnSeries RollingReturns(this PriceSeries series, int window)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (window < 1)
            throw new ArgumentOutOfRangeException(nameof(window), "Window must be >= 1");
        if (series.Count <= window)
            return new ReturnSeries(series.Symbol, ReturnKind.Rolling, []);

        var pts = new List<ReturnPoint>();
        for (var i = window; i < series.Bars.Count; i += window)
        {
            var start = series.Bars[i - window].Close;
            var end = series.Bars[i].Close;
            if (start == 0)
                continue;
            pts.Add(new ReturnPoint(series.Bars[i].Date, SimpleReturn(start, end)));
        }
        return new ReturnSeries(series.Symbol, ReturnKind.Rolling, pts);
    }
}
