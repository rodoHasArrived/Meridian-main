using System.Text.Json;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

public sealed record ReviewGrant(string Actor, ReviewScope Scope, string Path);
public sealed record ReviewResult(ReviewSnapshot Snapshot, DateTimeOffset Cutoff, List<ReviewLine> Lines,
    string Version = "investment-review/1");

public sealed class ReviewReader(IEnumerable<ReviewGrant> grants)
{
    public async Task<ReviewResult?> ReadAsync(string actor, ReviewScope scope, DateOnly date,
        DateTimeOffset cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var matches = grants.Where(g => g.Actor == actor && g.Scope == scope).Take(2).ToArray();
        if (matches.Length != 1 || string.IsNullOrWhiteSpace(actor))
            return null;
        // Trusted, read-only, atomically replaced files. Never construct paths from request values.
        await using var file = new FileStream(matches[0].Path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var size = file.Length;
        Review.Require(size is > 0 and <= 8388608);
        var buffer = new byte[(int)size];
        await file.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
        Review.Require(file.Length == buffer.Length);
        var history = JsonSerializer.Deserialize<ReviewSnapshot[]>(buffer, Review.Json);
        var snapshot = Review.Select(history ?? [], scope, date, cutoff);
        return new(snapshot, cutoff, Review.Calculate(snapshot, ct, cutoff).Lines);
    }
}
