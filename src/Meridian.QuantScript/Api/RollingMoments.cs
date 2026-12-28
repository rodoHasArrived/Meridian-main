namespace Meridian.QuantScript.Api;

/// <summary>
/// A window spans a suffix of the previous block and a prefix of the current block.
/// Build each suffix once, so total work is linear and evicting an outlier never
/// requires subtracting two nearly equal sums of squares.
/// </summary>
internal static class RollingMoments
{
    internal static double[] Calculate(IReadOnlyList<double> values, int window, bool standardDeviation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(window);
        var result = new double[values.Count];
        Array.Fill(result, double.NaN, 0, Math.Min(window - 1, result.Length));
        if (window > values.Count)
            return result;

        if (!standardDeviation)
        {
            Means(values, window, result);
            return result;
        }

        var suffix = window == values.Count ? Array.Empty<Summary>() : new Summary[window];
        var prefix = default(Summary);
        for (var i = 0; i < values.Count; i++)
        {
            var position = i % window;
            if (position == 0 && i > 0)
            {
                var tail = default(Summary);
                for (var j = window - 1; j > 0; j--)
                {
                    tail = tail.Add(values[i - window + j]);
                    suffix[j] = tail;
                }
                prefix = default;
            }

            prefix = prefix.Add(values[i]);
            if (i < window - 1)
                continue;
            var sample = position == window - 1 ? prefix : prefix.Merge(suffix[position + 1]);
            result[i] = window == 1 ? 0 : sample.StandardDeviation();
        }
        return result;
    }

    private static void Means(IReadOnlyList<double> values, int window, double[] result)
    {
        var suffix = window == values.Count ? Array.Empty<double>() : new double[window];
        double prefix = 0;
        for (var i = 0; i < values.Count; i++)
        {
            var position = i % window;
            if (position == 0 && i > 0)
            {
                double tail = 0;
                for (var j = window - 1; j > 0; j--)
                    suffix[j] = tail += values[i - window + j];
                prefix = 0;
            }
            prefix += values[i];
            if (i >= window - 1)
                result[i] = (prefix + (position == window - 1 ? 0 : suffix[position + 1])) / window;
        }
    }

    // Measure deviations from a local origin so that adding a small change to
    // a large price level cannot round the running mean back to that level.
    private readonly record struct Summary(int Count, double Origin, double Offset, double M2, int Exponent)
    {
        internal Summary Add(double value)
        {
            // Power-of-two rescaling only for extreme magnitudes. Even a full
            // Int32-sized window then has enough headroom to accumulate M2.
            var magnitude = Math.Abs(value);
            var exponent = magnitude > 1e130 ? 600 : magnitude < 1e-130 ? -600 : 0;
            var next = new Summary(1, exponent == 0 ? value : Math.ScaleB(value, -exponent), 0, 0, exponent);
            return Count == 0 ? next : Merge(next);
        }

        internal double StandardDeviation()
        {
            var sd = Math.Sqrt(M2 / (Count - 1));
            return Exponent == 0 ? sd : Math.ScaleB(sd, Exponent);
        }

        private Summary Rescale(int exponent)
        {
            var shift = Exponent - exponent;
            return new(Count, Math.ScaleB(Origin, shift), Math.ScaleB(Offset, shift), Math.ScaleB(M2, 2 * shift), exponent);
        }

        // Parallel variance identity (Chan, Golub and LeVeque).
        internal Summary Merge(Summary other)
        {
            if (other.Exponent > Exponent)
                return Rescale(other.Exponent).Merge(other);
            if (other.Exponent < Exponent)
                other = other.Rescale(Exponent);

            var count = Count + other.Count;
            var fraction = (double)other.Count / count;
            var delta = (other.Origin - Origin) + (other.Offset - Offset);
            return new(count, Origin, Offset + delta * fraction, M2 + other.M2 + delta * delta * (Count * fraction), Exponent);
        }
    }
}
