using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>The source namespace is fixed at admission. It never follows a display name or a loan.</summary>
public sealed record ServicerRemittanceScope(
    string TenantId, string EntityId, string BindingId, string SourceAccountId, Guid? LedgerBookId)
{
    internal static ServicerRemittanceScope From(ServicerSourceBinding binding) =>
        new(binding.TenantId, binding.EntityId, binding.SourceBindingId, binding.SourceAccountId, binding.LedgerBookId);

    internal string Key(string id) => RemittanceIdentity.EventKey(TenantId, EntityId, BindingId, SourceAccountId, id);
}

public sealed record RemittanceAlias(string Key, string SourceId, Guid OwnerId, ServicerRemittanceScope Scope);

public sealed record RemittanceCase(
    ServicerRemittanceScope Scope, ServicerRemittanceReviewDto Review, ServicerStatementImportRequestDto Submission,
    string Digest, DateTimeOffset SubmittedAt, Guid? ResultBatchId = null);

public sealed record RemittanceReservation(
    Guid OperationId, Guid BatchId, string Digest, ServicerRemittanceScope Scope, DateTimeOffset CreatedAt);

public sealed record RetainedFacilityEvidence(
    Guid? SuppliedLoanId, Guid? SuppliedSecurityId, string? SuppliedSymbol, int TermsVersion, string TermsHash,
    long MappingGeneration, Guid? TransactionLineId = null);

public sealed partial record ServicerStatementBatchRecord
{
    public ServicerRemittanceScope? Scope { get; init; }
    public Guid? ImportOperationId { get; init; }
    public string? SubmissionHash { get; init; }
    public string? SubmittedText { get; init; }
    public IReadOnlyDictionary<string, RetainedFacilityEvidence> Facilities { get; init; }
        = new Dictionary<string, RetainedFacilityEvidence>();
}

public sealed partial record ServicerLoanNumberDto
{
    public ServicerRemittanceScope? Scope { get; init; }
    public long Generation { get; init; }
}

public sealed partial record ServicerStatementApplyAttempt
{
    public RemittanceFence? Claim { get; init; }
    public decimal? PenaltyBasis { get; init; }
    public Guid? EventId { get; init; }
    public string? ResolutionEvidence { get; init; }
    public Guid? CallerCommandId { get; init; }
}

public sealed partial record ServicerStatementState
{
    public IReadOnlyList<RemittanceAlias> Aliases { get; init; } = [];
    public IReadOnlyList<RemittanceCase> Reviews { get; init; } = [];
    public IReadOnlyList<RemittanceReservation> Reservations { get; init; } = [];
    public IReadOnlyList<ServicerLoanNumberDto> Revocations { get; init; } = [];

    internal ServicerStatementBatchRecord? Find(Guid batchId) =>
        Batches.SingleOrDefault(b => b.Batch.BatchId == batchId);

    internal ServicerStatementState Replace(ServicerStatementBatchRecord updated) =>
        this with { Batches = Batches.Select(b => b.Batch.BatchId == updated.Batch.BatchId ? updated : b).ToArray() };

    internal IEnumerable<ServicerStatementRowDto> History(Guid owner) =>
        Batches.SelectMany(b => b.Batch.Rows).Where(r => r.Identity?.OwnerId == owner)
            .OrderByDescending(r => r.Identity!.Revision);

    internal bool HasOpenAttempt(Guid owner) =>
        Batches.SelectMany(b => b.ApplyAttempts).Any(a => a.Claim?.OwnerId == owner && a.Applied is null);

    internal bool HasCommitted(Guid owner) =>
        Receipts.Any(r => r.OwnerId == owner) || History(owner).Any(row => row.Status == ServicerStatementRowStatus.Applied);

    internal bool IsHeld(Guid owner) => Reviews.Any(c => c.Review.Decision == null && c.Review.Proposed.Identity?.OwnerId == owner);

    // The storage transaction replaces this set under the snapshot version check. Revocation,
    // review and resolution therefore fence even a worker that already started preparing a command.
    internal IReadOnlyList<RemittanceFence> ActiveClaims() =>
        Batches.SelectMany(record => record.ApplyAttempts
            .Where(a => a.Applied is null && a.Claim is { } claim
                && !IsHeld(claim.OwnerId) && !HasCommitted(claim.OwnerId)
                && record.Batch.Rows.Any(row => row.RowId == a.RowId
                    && row.Status == ServicerStatementRowStatus.ReadyToApply
                    && row.Identity?.OwnerId == claim.OwnerId && row.Identity.Revision == claim.Revision))
            .Select(a => a.Claim!)).ToArray();

    internal void ValidateRemittances()
    {
        static void Require(bool value)
        {
            if (!value)
                throw new InvalidDataException("Inconsistent servicer remittance ownership, revision or attempt history.");
        }

        if (Aliases is null || Reviews is null || Reservations is null || Revocations is null)
            throw new InvalidDataException("Remittance evidence collections are required.");
        Require(Aliases.Select(a => a.Key).Distinct(StringComparer.Ordinal).Count() == Aliases.Count);
        Require(Reservations.Select(r => r.OperationId).Distinct().Count() == Reservations.Count);
        Require(Reviews.Select(r => r.Review.ReviewId).Distinct().Count() == Reviews.Count);
        var revisions = new HashSet<(Guid, long)>();
        var owners = new Dictionary<Guid, ServicerRemittanceScope>();
        var claims = new Dictionary<Guid, ServicerStatementApplyAttempt>();
        var successful = new HashSet<Guid>();
        var open = new HashSet<Guid>();

        foreach (var record in Batches)
        {
            foreach (var row in record.Batch.Rows)
            {
                var identity = row.Identity;
                if (identity is null)
                {
                    Require(record.ImportOperationId is null || row.Kind == ServicerStatementKind.Position);
                    continue;
                }

                if (identity.OwnerId is not Guid owner || row.LoanId is not Guid loan || record.Scope is not { } scope)
                    throw new InvalidDataException("The statement has no remittance owner, facility or scope.");
                Require(owner != Guid.Empty && identity.Revision > 0 && revisions.Add((owner, identity.Revision)));
                Require(owners.TryAdd(owner, scope) || owners[owner] == scope);
                Require(record.Facilities.ContainsKey(row.RowId) && record.ImportOperationId.HasValue);
                Require(identity.ReportedHash == RemittanceIdentity.ReportedHash(row)
                    && identity.AttributionHash == RemittanceIdentity.AttributionHash(scope.TenantId, scope.EntityId,
                        loan, row.FundAccountId, row.CashAccountId));
                Require(Aliases.Any(a => a.OwnerId == owner && a.Key == identity.EventKey));
                if (row.Status == ServicerStatementRowStatus.Applied)
                    Require(successful.Add(owner) && record.ApplyAttempts.Any(a => a.RowId == row.RowId && a.Applied == true));
            }

            foreach (var attempt in record.ApplyAttempts)
            {
                var row = record.Batch.Rows.Single(r => r.RowId == attempt.RowId);
                if (attempt.Claim is not { } claim)
                {
                    Require(row.Identity == null);
                    continue;
                }
                Require(claim.AttemptId != Guid.Empty && claim.CommandId != Guid.Empty && claims.TryAdd(claim.AttemptId, attempt));
                Require(row.Identity?.OwnerId == claim.OwnerId && row.Identity.Revision == claim.Revision && row.LoanId == claim.LoanId);
                if (attempt.Applied is null)
                    Require(open.Add(claim.OwnerId));
                if (attempt.Applied is true)
                    Require(row.Status == ServicerStatementRowStatus.Applied);
            }
        }
        Require(!successful.Overlaps(open));
        foreach (var alias in Aliases)
            Require(owners.TryGetValue(alias.OwnerId, out var scope) && scope == alias.Scope && alias.Scope.Key(alias.SourceId) == alias.Key);
        foreach (var review in Reviews)
            Require(review.Review.Proposed.Identity?.OwnerId is not Guid id || owners.GetValueOrDefault(id) == review.Scope);
        foreach (var receipt in Receipts)
            Require(claims.TryGetValue(receipt.AttemptId, out var attempt) && attempt.Applied != false
                && attempt.Claim is { } c && c.OwnerId == receipt.OwnerId && c.CommandId == receipt.CommandId
                && c.LoanId == receipt.LoanId && c.IntentHash == receipt.IntentHash && receipt.Fence == c);
        foreach (var group in revisions.GroupBy(item => item.Item1))
            Require(group.Count() == group.Max(r => r.Item2));
    }
}
