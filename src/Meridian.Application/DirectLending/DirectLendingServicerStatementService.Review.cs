using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

public sealed partial class DirectLendingServicerStatementService
{
    private bool Visible(RemittanceCase entry)
    {
        var source = _sourcePolicy?.Resolve(entry.Scope.BindingId, entry.Scope.SourceAccountId);
        bool Allowed(ServicerStatementRowDto row) =>
            row.LoanId is Guid loan && source!.Allows(loan, row.FundAccountId, row.CashAccountId);
        return source != null && ServicerRemittanceScope.From(source) == entry.Scope &&
            Allowed(entry.Review.Proposed) && (entry.Review.Prior == null || Allowed(entry.Review.Prior));
    }

    private static ServicerRemittanceReviewDto Show(RemittanceCase entry, long version) => entry.Review with
    {
        ExpectedVersion = version,
        SourceBindingId = entry.Scope.BindingId,
        SourceAccountId = entry.Scope.SourceAccountId
    };

    public async Task<IReadOnlyList<ServicerRemittanceReviewDto>> ListReviewsAsync(CancellationToken ct = default)
    {
        var state = await _store.LoadAsync(ct).ConfigureAwait(false);
        return state.Reviews.Where(c => c.Review.Decision == null && Visible(c))
            .Select(c => Show(c, state.Version)).ToArray();
    }

    public async Task<ServicerRemittanceReviewDto?> GetReviewAsync(Guid reviewId, CancellationToken ct = default)
    {
        var state = await _store.LoadAsync(ct).ConfigureAwait(false);
        var entry = state.Reviews.SingleOrDefault(c => c.Review.ReviewId == reviewId);
        return entry != null && Visible(entry) ? Show(entry, state.Version) : null;
    }

    private static ServicerStatementState Decide(ServicerStatementState state, RemittanceCase entry,
        ServicerRemittanceReviewRequestDto decision, string actor, Guid? result)
    {
        var closed = entry with
        {
            ResultBatchId = result,
            Review = entry.Review with
            {
                Status = "Resolved",
                Decision = decision.Decision,
                Actor = actor,
                DecidedAt = DateTimeOffset.UtcNow,
                Evidence = decision.Evidence,
                Note = decision.Note,
                LinkedOwnerId = decision.LinkOwnerId,
                ExpectedVersion = state.Version
            }
        };
        return state with
        {
            Reviews = state.Reviews.Select(c => c.Review.ReviewId == entry.Review.ReviewId ? closed : c).ToArray()
        };
    }

    private ServicerStatementImportResultDto Reviewed(ServicerStatementState state, RemittanceCase entry)
    {
        if (entry.ResultBatchId is Guid id && state.Find(id) is { } batch && CanRead(batch))
            return Accepted(Present(state, batch)) with { ReviewId = entry.Review.ReviewId, ExpectedVersion = state.Version };
        var row = entry.Review.Proposed;
        var preview = BuildPreview(null, entry.Submission, entry.Digest, [row], row.Issues ?? []);
        return new(Guid.Empty, entry.Review.Decision!, string.Empty, preview, entry.Review.ReviewId, state.Version);
    }

    public async Task<ServicerStatementImportResultDto?> ReviewAsync(Guid reviewId,
        ServicerRemittanceReviewRequestDto request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(request.Evidence) ||
            string.IsNullOrWhiteSpace(request.Note) || request.Decision is not
                ("AcceptReplacement" or "RejectCorrection" or "LinkExisting" or "ConfirmDistinct") ||
            (request.Decision == "LinkExisting") != request.LinkOwnerId.HasValue)
            throw Conflict("Supply an authorized decision, evidence and rationale.");

        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await _store.LoadAsync(ct).ConfigureAwait(false);
            var entry = state.Reviews.SingleOrDefault(c => c.Review.ReviewId == reviewId);
            if (entry == null || !Visible(entry))
                return null;
            var review = entry.Review;
            if (review.Decision != null)
            {
                if (review.Decision == request.Decision && review.Evidence == request.Evidence &&
                    review.Note == request.Note && review.Actor == actor && review.LinkedOwnerId == request.LinkOwnerId)
                    return Reviewed(state, entry);
                throw Conflict("This decision has already been recorded.");
            }
            if (state.IsLegacy || state.Version != request.ExpectedVersion)
                throw Conflict("The receipt history changed. Refresh the review.");
            var identity = review.Proposed.Identity!;
            if (identity.OwnerId is Guid pending && state.HasOpenAttempt(pending))
                throw Conflict("Resolve the exact outstanding attempt before deciding a correction.");
            var plan = await PlanAsync(entry.Submission, state, ct).ConfigureAwait(false);
            var candidate = plan.Preview.Rows.SingleOrDefault();
            if (request.Decision != "RejectCorrection" &&
                (!plan.Valid || candidate?.Identity == null || candidate.Identity.Disposition is "Forbidden" or "InvalidPredecessor" ||
                 Differences(review.Proposed, candidate).Length != 0 || candidate.SecurityId != review.Proposed.SecurityId))
                throw Conflict("Revalidate the source, facility and reported facts before deciding.");

            if (request.Decision is "RejectCorrection" or "LinkExisting")
            {
                var next = state;
                if (request.LinkOwnerId is Guid linked)
                {
                    var prior = state.History(linked).FirstOrDefault();
                    if (prior == null || state.HasOpenAttempt(linked) || identity.OwnerId is Guid previous && previous != linked ||
                        !state.Aliases.Any(a => a.OwnerId == linked && a.Scope == entry.Scope) ||
                        Differences(prior, candidate!).Length != 0)
                        throw Conflict("The evidence does not match an authorized receipt.");
                    if (identity.EventKey is { } key && review.Proposed.SourceEventId is { } sourceId)
                    {
                        var alias = state.Aliases.SingleOrDefault(a => a.Key == key);
                        if (alias != null && alias.OwnerId != linked)
                            throw Conflict("This source ID belongs to a different receipt.");
                        if (alias == null)
                            next = next with { Aliases = [.. next.Aliases, new(key, sourceId, linked, entry.Scope)] };
                    }
                }
                next = Decide(next, entry, request, actor, null);
                if (!await _store.TryCommitAsync(state.Version, next, ct: ct).ConfigureAwait(false))
                    throw Conflict("Concurrent review. Refresh the receipt.");
                return Reviewed(next with { Version = state.Version + 1 }, next.Reviews.Single(c => c.Review.ReviewId == reviewId));
            }

            Guid owner;
            long revision;
            string eventId;
            if (request.Decision == "AcceptReplacement")
            {
                if (identity.OwnerId is not Guid known || review.Status is "IdentityReview" or "AppliedCorrection" or "InFileConflict" ||
                    state.HasCommitted(known) || state.HasOpenAttempt(known) || state.History(known).First().Identity!.Revision != identity.Revision ||
                    candidate!.Identity!.OwnerId != known || candidate.Identity.Disposition is not
                        ("AttributionConflict" or "EconomicConflict" or "OperationConflict") ||
                    candidate.SourceEventId == null || plan.Source?.StableEventIds != true)
                    throw Conflict("Only a verified, current, unapplied receipt may be superseded.");
                owner = known;
                revision = identity.Revision + 1;
                eventId = candidate.SourceEventId;
            }
            else
            {
                if (review.Status != "IdentityReview" || identity.OwnerId != null || candidate!.Identity!.OwnerId != null ||
                    candidate.CorrectsSourceEventId != null ||
                    state.Batches.Any(b => b.ApplyAttempts.Any(a => a.Applied == null && (a.Claim == null || b.Scope == entry.Scope))) ||
                    state.Reviews.Any(c => c.Scope == entry.Scope && c.Review.Decision == "ConfirmDistinct" &&
                        c.Review.Evidence!.Trim() == request.Evidence.Trim()))
                    throw Conflict("Verify distinct, unused receipt evidence and reconcile open attempts first.");
                owner = Guid.NewGuid();
                revision = 1;
                eventId = identity.EventKey != null && candidate.SourceEventId != null
                    ? candidate.SourceEventId : "manual-" + ComputeHash(request.Evidence.Trim());
                if (state.Aliases.Any(a => a.Key == entry.Scope.Key(eventId)))
                    throw Conflict("This source ID already belongs to a receipt.");
            }

            // Only classification errors may be cleared after the original claims passed all checks again.
            var accepted = candidate! with
            {
                Status = ServicerStatementRowStatus.ReadyToApply,
                Issues = candidate!.Issues?.Where(i => !IsHardIssue(i)).ToArray(),
                RawPayloadJson = review.Proposed.RawPayloadJson,
                RowHash = review.Proposed.RowHash,
                Identity = identity
            };
            var ready = BuildPreview(null, entry.Submission, plan.Preview.RawPayloadHash, [accepted], accepted.Issues ?? [])
                with
            { SourceBindingId = entry.Scope.BindingId, SourceAccountId = entry.Scope.SourceAccountId };
            var result = await AdmitAsync(state, plan with { Preview = ready }, entry.Submission, reviewId, entry.Digest, null,
                new(entry, owner, revision, eventId, request, actor), ct).ConfigureAwait(false);
            if (result == null)
                throw Conflict("The receipt changed before authorization. Refresh the review.");
            return result with { ReviewId = reviewId, ExpectedVersion = result.Preview.Rows.Single().Identity!.ExpectedVersion };
        }
        finally
        {
            _mutationGate.Release();
        }
    }
}
