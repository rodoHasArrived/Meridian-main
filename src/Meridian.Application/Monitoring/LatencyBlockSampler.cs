using System.Numerics;

namespace Meridian.Application.Monitoring;

/// <summary>
/// Selects one eligible event at a pseudorandom offset in each full power-of-two block.
/// A counter-based draw keeps simultaneous consumers on the same offset without locks.
/// Partial blocks may contribute zero or one sample.
/// </summary>
internal sealed class LatencyBlockSampler
{
    private readonly int _shift;
    private readonly ulong _mask;
    private readonly ulong _seed;
    private long _sequence = -1;

    internal LatencyBlockSampler(int size, long? seed = null)
    {
        if (!BitOperations.IsPow2(size))
            throw new ArgumentOutOfRangeException(nameof(size));
        _shift = BitOperations.Log2((uint)size);
        _mask = (ulong)(size - 1);
        _seed = unchecked((ulong)(seed ?? Random.Shared.NextInt64()));
    }

    internal bool ShouldSample()
    {
        unchecked
        {
            var index = (ulong)Interlocked.Increment(ref _sequence);
            var block = index >> _shift;
            // SplitMix64 gives each block a repeatable draw even if adjacent
            // consumer threads process their indices out of order.
            var z = _seed + (block + 1) * 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (index & _mask) == (z & _mask);
        }
    }
}
