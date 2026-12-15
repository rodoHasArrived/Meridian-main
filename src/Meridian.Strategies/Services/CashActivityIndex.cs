using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>Invocation-local candidate rows in original cash activity order.</summary>
internal sealed class CashActivityIndex
{
    private readonly int _count;
    private readonly Dictionary<AccountDate, Buckets>? _groups;

    private readonly record struct AccountDate(string Account, DateOnly Date)
    {
        public bool Equals(AccountDate other)
            => Date == other.Date && string.Equals(Account, other.Account, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode()
            => HashCode.Combine(Date, StringComparer.OrdinalIgnoreCase.GetHashCode(Account ?? string.Empty));
    }

    private sealed class Buckets
    {
        public Dictionary<Guid, List<int>> ById { get; } = new();
        public Dictionary<string, List<int>> BySymbol { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public CashActivityIndex(IReadOnlyList<SecurityActualCashActivity> rows, int expectedCount)
    {
        _count = rows.Count;
        if (expectedCount < 8 || rows.Count < 16)
        {
            return;
        }

        _groups = new();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var key = new AccountDate(row.AccountId, row.PayDate);
            if (!_groups.TryGetValue(key, out var buckets))
            {
                buckets = new();
                _groups.Add(key, buckets);
            }

            if (row.SecurityId is Guid id)
            {
                Add(buckets.ById, id, i);
            }

            if (!string.IsNullOrWhiteSpace(row.Symbol))
            {
                Add(buckets.BySymbol, row.Symbol, i);
            }
        }

        static void Add<T>(Dictionary<T, List<int>> map, T key, int position) where T : notnull
        {
            if (!map.TryGetValue(key, out var positions))
            {
                positions = new();
                map.Add(key, positions);
            }

            positions.Add(position);
        }
    }

    public IEnumerable<int> CandidatePositions(ExpectedAccountingEventDto expected)
    {
        if (_groups is not null)
        {
            var key = new AccountDate(expected.AccountId, expected.EventDate);
            if (!_groups.TryGetValue(key, out var buckets))
            {
                yield break;
            }

            var ids = buckets.ById.GetValueOrDefault(expected.SecurityId);
            var symbols = string.IsNullOrWhiteSpace(expected.Symbol) ? null : buckets.BySymbol.GetValueOrDefault(expected.Symbol);
            var idCount = ids?.Count ?? 0;
            var symbolCount = symbols?.Count ?? 0;
            // Dense buckets cost more to merge than to scan. Both paths recheck the same predicate.
            if (idCount + symbolCount < _count)
            {
                // Lists are appended in input order. Advance both cursors on a shared occurrence.
                int i = 0, j = 0;
                while (i < idCount || j < symbolCount)
                {
                    int byId = i < idCount ? ids![i] : _count;
                    int bySymbol = j < symbolCount ? symbols![j] : _count;
                    if (byId <= bySymbol)
                    {
                        i++;
                    }

                    if (bySymbol <= byId)
                    {
                        j++;
                    }

                    yield return Math.Min(byId, bySymbol);
                }

                yield break;
            }
        }

        for (int i = 0; i < _count; i++)
        {
            yield return i;
        }
    }
}
