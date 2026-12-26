using System.Collections.Concurrent;
using Npgsql;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Limits how many postings of this process hold a database connection at once. A posting keeps its
/// own connection while its entity, structure and agreement checks open more from the same pool. When
/// every connection belongs to a posting that is waiting for another one, none can finish.
/// </summary>
/// <remarks>
/// Postings run one at a time behind the audit head anyway, so holding the rest back before they
/// connect costs no throughput. The wait is bounded because a caller may hold rows that the posting
/// ahead needs; after it the posting goes ahead without a place, as it did before this limit.
/// </remarks>
internal static class LedgerPostingAdmission
{
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

    // A posting's own connection plus its structure, lifecycle, agreement and close-authority reads.
    internal const int ConnectionsPerPosting = 8;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Places = new(StringComparer.Ordinal);

    /// <summary>Waits for a place. Enter before opening the posting's connection and dispose after closing it.</summary>
    public static async Task<IDisposable> EnterAsync(string connectionString, TimeSpan longestWait, CancellationToken ct)
    {
        // Npgsql keeps one pool per connection string, so the limit has the same scope.
        var places = Places.GetOrAdd(connectionString, static value =>
        {
            var count = PlacesFor(value);
            return new SemaphoreSlim(count, count);
        });
        return new Place(await places.WaitAsync(longestWait, ct).ConfigureAwait(false) ? places : null);
    }

    internal static int PlacesFor(string connectionString)
        => Math.Max(1, new NpgsqlConnectionStringBuilder(connectionString).MaxPoolSize / ConnectionsPerPosting);

    private sealed class Place(SemaphoreSlim? places) : IDisposable
    {
        private SemaphoreSlim? _places = places;

        public void Dispose() => Interlocked.Exchange(ref _places, null)?.Release();
    }
}
