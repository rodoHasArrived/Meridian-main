namespace Meridian.Testing.SyntheticFinance;

/// <summary>
/// SplitMix64 pseudo-random source with integer and decimal helpers only.
/// </summary>
/// <remarks>
/// <see cref="System.Random"/> is deliberately not used: its seeded sequence is an
/// implementation detail of the runtime, so a pinned scenario digest could change on a
/// runtime upgrade. SplitMix64 is fully specified here, uses no floating point, and therefore
/// produces the same sequence on every platform, culture and runtime version.
/// </remarks>
public sealed class SyntheticRandom
{
    private ulong _state;

    public SyntheticRandom(ulong seed) => _state = seed;

    public ulong NextUInt64()
    {
        unchecked
        {
            _state += 0x9E3779B97F4A7C15UL;
            var z = _state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    /// <summary>Uniform integer in [<paramref name="minInclusive"/>, <paramref name="maxExclusive"/>).</summary>
    public int NextInt(int minInclusive, int maxExclusive)
    {
        if (maxExclusive <= minInclusive)
            throw new ArgumentOutOfRangeException(nameof(maxExclusive), "The range must not be empty.");

        var span = (ulong)((long)maxExclusive - minInclusive);
        return (int)((long)minInclusive + (long)(NextUInt64() % span));
    }

    /// <summary>True with probability <paramref name="basisPoints"/> / 10,000.</summary>
    public bool NextChance(int basisPoints) => NextInt(0, 10_000) < basisPoints;

    /// <summary>Uniform value on the grid of <paramref name="scale"/> decimal places between the bounds, inclusive.</summary>
    public decimal NextDecimal(decimal minInclusive, decimal maxInclusive, int scale)
    {
        if (maxInclusive < minInclusive)
            throw new ArgumentOutOfRangeException(nameof(maxInclusive));

        var unit = 1m;
        for (var i = 0; i < scale; i++)
            unit /= 10m;

        var steps = (long)decimal.Truncate((maxInclusive - minInclusive) / unit);
        var pick = steps == 0 ? 0 : (long)(NextUInt64() % (ulong)(steps + 1));
        return minInclusive + pick * unit;
    }

    /// <summary>A stable identifier derived from the sequence, never from the clock or the OS.</summary>
    public Guid NextGuid()
    {
        Span<byte> bytes = stackalloc byte[16];
        BitConverter.TryWriteBytes(bytes, NextUInt64());
        BitConverter.TryWriteBytes(bytes[8..], NextUInt64());
        // Stamp RFC 4122 version 4 / variant bits so the value is a well-formed GUID.
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    /// <summary>Fisher–Yates shuffle of 0..count-1.</summary>
    public int[] Permutation(int count)
    {
        var values = Enumerable.Range(0, count).ToArray();
        for (var i = count - 1; i > 0; i--)
        {
            var j = NextInt(0, i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }

        return values;
    }

    /// <summary>
    /// Derives an independent child stream so adding draws to one generator stage does not
    /// shift the sequence another stage sees.
    /// </summary>
    public static SyntheticRandom ForStage(ulong seed, string stage)
    {
        // FNV-1a over the stage name keeps derivation explicit and platform independent.
        var hash = 14695981039346656037UL;
        foreach (var ch in stage)
        {
            unchecked
            {
                hash ^= ch;
                hash *= 1099511628211UL;
            }
        }

        return new SyntheticRandom(seed ^ hash);
    }
}
