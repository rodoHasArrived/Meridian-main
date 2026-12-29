namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Maximum cardinality, seeded by the canonical ranking. A partner vector is symmetric,
/// with -1 denoting an unmatched row. Discrepancy and score are evidence, not offsets.
/// </summary>
internal sealed class CashAssignmentSearch
{
    internal sealed record Deficiency(int[] Members, int[] Neighbors);
    internal sealed record Result(int[] Greedy, int[] Maximum, int[]? Alternative, Deficiency[] Deficiencies);

    private readonly List<int>[] _neighbors;
    private readonly int[][] _sides;

    internal CashAssignmentSearch(int[] side, IEnumerable<(int Left, int Right)> ranked)
    {
        _neighbors = side.Select(_ => new List<int>()).ToArray();
        _sides = [.. Enumerable.Range(0, 2).Select(s => Enumerable.Range(0, side.Length).Where(i => side[i] == s).ToArray())];
        Greedy = Enumerable.Repeat(-1, side.Length).ToArray();
        foreach (var (left, right) in ranked)
        {
            _neighbors[left].Add(right);
            _neighbors[right].Add(left);
            if (Greedy[left] == -1 && Greedy[right] == -1)
            {
                Greedy[left] = right;
                Greedy[right] = left;
            }
        }
    }

    private int[] Greedy { get; }

    internal Result Solve()
    {
        var maximum = (int[])Greedy.Clone();
        while (Augment(maximum, -1, -1))
        {
            // Each successful alternating path adds exactly one pair.
        }

        // Every distinct maximum must omit at least one chosen edge. Remove
        // each in turn and try to restore cardinality without that edge.
        int[]? alternative = null;
        foreach (var left in _sides[0])
        {
            var right = maximum[left];
            if (right < 0 || (_neighbors[left].Count == 1 && _neighbors[right].Count == 1))
                continue;
            var trial = (int[])maximum.Clone();
            trial[left] = trial[right] = -1;
            if (Augment(trial, left, right))
            {
                alternative = trial;
                break;
            }
        }

        var witnesses = new List<Deficiency>();
        foreach (var side in _sides)
        {
            // With no augmenting path, the reachable opposite rows are all
            // matched. Their partners plus our free roots form a Hall witness.
            if (side.All(i => maximum[i] >= 0))
                continue;
            var reached = new HashSet<int>(side.Where(i => maximum[i] < 0));
            var queue = new Queue<int>(reached);
            var neighbors = new HashSet<int>();
            while (queue.TryDequeue(out var row))
            {
                foreach (var neighbor in _neighbors[row])
                {
                    if (neighbors.Add(neighbor) && reached.Add(maximum[neighbor]))
                        queue.Enqueue(maximum[neighbor]);
                }
            }
            witnesses.Add(new([.. reached.Order()], [.. neighbors.Order()]));
        }
        return new(Greedy, maximum, alternative, [.. witnesses]);
    }

    private bool Augment(int[] partner, int omitLeft, int omitRight)
    {
        var parent = Enumerable.Repeat(-1, partner.Length).ToArray();
        var queue = new Queue<int>(_sides[0].Where(i => partner[i] < 0));
        while (queue.TryDequeue(out var left))
        {
            foreach (var right in _neighbors[left])
            {
                if ((left == omitLeft && right == omitRight) || parent[right] >= 0 || partner[left] == right)
                    continue;
                parent[right] = left;
                if (partner[right] >= 0)
                {
                    queue.Enqueue(partner[right]);
                    continue;
                }

                var end = right;
                while (end >= 0)
                {
                    var row = parent[end];
                    var previous = partner[row];
                    partner[row] = end;
                    partner[end] = row;
                    end = previous;
                }
                return true;
            }
        }
        return false;
    }
}
