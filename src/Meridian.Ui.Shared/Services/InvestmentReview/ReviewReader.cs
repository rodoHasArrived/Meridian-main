using System.Text.Json;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

// OwnerId identifies a security, loan or commitment. No request value is a path or a vault locator.
public sealed record ReviewGrant(string Actor, ReviewScope Scope, string OwnerId,
    string? FamilyOfficeId = null, ReviewDocument[]? Documents = null);

public sealed record ReviewDocument(string VaultId, string DocumentId, DateOnly AsOf, DateTimeOffset Known);

public sealed record ReviewResult(ReviewSnapshot Snapshot, DateTimeOffset Cutoff, List<ReviewLine> Lines,
    string Version = "investment-review/3", string? OwnerVersion = null, string? DocumentId = null);

public interface IReviewSource
{
    Task<ReviewResult> ReadAsync(ReviewGrant grant, DateOnly date, DateTimeOffset cutoff, CancellationToken ct);
}

public sealed class ReviewReader(IEnumerable<ReviewGrant> grants, IReviewSource source)
{
    public async Task<ReviewResult?> ReadAsync(string actor, ReviewScope scope, DateOnly date,
        DateTimeOffset cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var matches = grants.Where(g => g.Actor == actor && g.Scope == scope).Take(2).ToArray();
        if (matches.Length != 1 || string.IsNullOrWhiteSpace(actor))
            return null;
        Review.Require(!string.IsNullOrWhiteSpace(matches[0].OwnerId) && date != default &&
            cutoff != default && scope.Currency is "USD" or "CAD" &&
            !new[] { scope.Tenant, scope.Company, scope.Entity, scope.Account, scope.InstrumentRevision, scope.Population }
                .Any(string.IsNullOrWhiteSpace));
        // Two complete collections give independent stores an overlapping stable interval.
        // An amended source, changed acceptance or concurrent reversal invalidates the entire response.
        var first = await source.ReadAsync(matches[0], date, cutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Review.Require(first.Snapshot.Scope == scope && first.Snapshot.AsOf == date &&
            first.Cutoff == cutoff && first.Snapshot.Known <= cutoff);
        var second = await source.ReadAsync(matches[0], date, cutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!JsonSerializer.SerializeToUtf8Bytes(first).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(second)))
            throw new ReviewChangedException();
        return first;
    }
}

public sealed class ReviewChangedException : Exception;
