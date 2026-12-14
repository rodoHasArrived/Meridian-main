namespace Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

/// <summary>
/// Fixed-length rolling window over a stream of observations, exposing the mean, the sample
/// standard deviation, and the z-score of a value against the window.
/// </summary>
/// <remarks>
/// The window is counted in observations, not calendar days: the caller decides what one
/// observation is (for daily strategies, one trading day). Statistics are recomputed from the
/// retained values on demand rather than maintained incrementally, so a long run cannot
/// accumulate floating-point drift and two runs over the same inputs agree exactly.
/// </remarks>
public sealed class RollingWindowStatistics
{
    private readonly double[] _values;
    private int _next;

    /// <param name="capacity">Number of observations the window retains.</param>
    /// <param name="minimumObservations">
    /// Observations required before <see cref="SampleStandardDeviation"/> and
    /// <see cref="ZScore"/> report a value. Must be at least 2 and at most <paramref name="capacity"/>.
    /// </param>
    public RollingWindowStatistics(int capacity, int minimumObservations = 2)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumObservations, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimumObservations, capacity);
        _values = new double[capacity];
        MinimumObservations = minimumObservations;
    }

    /// <summary>Number of observations the window retains.</summary>
    public int Capacity => _values.Length;

    /// <summary>Observations required before dispersion statistics are reported.</summary>
    public int MinimumObservations { get; }

    /// <summary>Observations currently retained.</summary>
    public int Count { get; private set; }

    /// <summary>True once the window holds <see cref="Capacity"/> observations.</summary>
    public bool IsFull => Count == Capacity;

    /// <summary>Adds an observation, evicting the oldest one when the window is full.</summary>
    public void Add(double value)
    {
        if (!double.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "Observations must be finite.");

        _values[_next] = value;
        _next = (_next + 1) % Capacity;
        if (Count < Capacity)
            Count++;
    }

    /// <summary>Discards every observation, returning the window to its cold-start state.</summary>
    public void Clear()
    {
        Count = 0;
        _next = 0;
    }

    /// <summary>Retained observations, oldest first.</summary>
    public IEnumerable<double> Values
    {
        get
        {
            var start = IsFull ? _next : 0;
            for (var i = 0; i < Count; i++)
                yield return _values[(start + i) % Capacity];
        }
    }

    /// <summary>Arithmetic mean of the retained observations, or <c>null</c> when empty.</summary>
    public double? Mean
    {
        get
        {
            if (Count == 0)
                return null;

            var sum = 0d;
            for (var i = 0; i < Count; i++)
                sum += _values[i];
            return sum / Count;
        }
    }

    /// <summary>
    /// Sample (n − 1) standard deviation, or <c>null</c> below <see cref="MinimumObservations"/>.
    /// </summary>
    public double? SampleStandardDeviation
    {
        get
        {
            if (Count < MinimumObservations)
                return null;

            var mean = Mean!.Value;
            var sumSquares = 0d;
            for (var i = 0; i < Count; i++)
            {
                var deviation = _values[i] - mean;
                sumSquares += deviation * deviation;
            }

            return Math.Sqrt(sumSquares / (Count - 1));
        }
    }

    /// <summary>
    /// Z-score of <paramref name="value"/> against the window, or <c>null</c> when the window is
    /// below <see cref="MinimumObservations"/> or has no dispersion.
    /// </summary>
    public double? ZScore(double value)
    {
        var deviation = SampleStandardDeviation;
        if (deviation is null or <= 0d)
            return null;
        return (value - Mean!.Value) / deviation.Value;
    }
}
