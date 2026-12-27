using Meridian.Contracts.Integrity;
using Meridian.FSharp.Ledger;
using MatchingRules = Meridian.FSharp.Ledger.ReconciliationMatching;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Deterministic matching primitives shared by the canonical reconciliation floor and, by design,
/// the W9-INGEST-009 statement/ledger sided matcher: stable best-first assignment over scored
/// candidate pairs, bounded same-sign split (one-to-many / many-to-one) discovery, and
/// content-derived identifiers so identical inputs reproduce identical match artifacts across
/// re-runs. Nothing here allocates randomness or reads clocks — determinism is the contract.
/// Assignment and split discovery are decided by the F# <c>ReconciliationMatching</c> kernel.
/// </summary>
public static class ReconciliationMatchKernel
{
    /// <summary>
    /// Upper bound on the candidate set a split search will consider. Callers pre-rank candidates;
    /// anything beyond this bound is deterministically ignored rather than exploding the search.
    /// </summary>
    public const int MaxSplitSearchCandidates = 24;

    /// <summary>
    /// Selects a non-overlapping assignment from candidate pairs that MUST already be ordered
    /// best-first with a total, deterministic order (score, then domain tie-breakers, then member
    /// ids). Walks the ranking once and takes each pair whose member keys are all unconsumed. Member
    /// keys must be unique across both populations — prefix keys per side when raw ids can collide.
    /// </summary>
    public static IReadOnlyList<TPair> SelectDeterministicAssignment<TPair>(
        IEnumerable<TPair> orderedAdmissiblePairs,
        Func<TPair, IReadOnlyList<string>> memberKeys)
    {
        ArgumentNullException.ThrowIfNull(orderedAdmissiblePairs);
        ArgumentNullException.ThrowIfNull(memberKeys);

        return MatchingRules.SelectAssignment(orderedAdmissiblePairs, memberKeys);
    }

    /// <summary>One candidate leg in a bounded split search.</summary>
    public sealed record SplitCandidate(string Id, decimal Amount);

    /// <summary>
    /// Searches for the best bounded subset of same-sign candidate legs whose sum lands within
    /// <paramref name="tolerance"/> of <paramref name="targetAmount"/>. "Best" is total and
    /// deterministic: smallest absolute residual, then fewest legs, then the lexicographically
    /// smallest sorted leg-id sequence. A split needs at least two legs — single-leg matches belong
    /// to the pair stages. Candidates whose sign differs from the target are ignored (netting
    /// mixed-sign groups is casework, not floor matching), and only the
    /// <see cref="MaxSplitSearchCandidates"/> largest candidates by magnitude participate.
    /// </summary>
    public static bool TryFindSplit(
        decimal targetAmount,
        IReadOnlyList<SplitCandidate> candidates,
        decimal tolerance,
        int maxLegs,
        out IReadOnlyList<SplitCandidate> legs,
        out decimal residual) =>
        TryFindSplit(targetAmount, candidates, tolerance, maxLegs, accept: null, out legs, out residual);

    /// <summary>
    /// <see cref="TryFindSplit(decimal, IReadOnlyList{SplitCandidate}, decimal, int, out IReadOnlyList{SplitCandidate}, out decimal)"/>
    /// with a caller-supplied acceptance validator: only subsets the validator approves compete for
    /// "best", so a subset that wins on the summed amount but fails a secondary constraint (for
    /// example aggregate market value on a position split) does not shadow a fully valid subset.
    /// </summary>
    public static bool TryFindSplit(
        decimal targetAmount,
        IReadOnlyList<SplitCandidate> candidates,
        decimal tolerance,
        int maxLegs,
        Func<IReadOnlyList<SplitCandidate>, bool>? accept,
        out IReadOnlyList<SplitCandidate> legs,
        out decimal residual) =>
        FindSplit(targetAmount, candidates, tolerance, maxLegs, accept, requireUnique: false,
            out legs, out residual, out _);

    /// <summary>Finds a single admissible split. More than one split, or a truncated search, requires review.</summary>
    internal static bool TryFindUniqueSplit(
        decimal targetAmount,
        IReadOnlyList<SplitCandidate> candidates,
        decimal tolerance,
        int maxLegs,
        Func<IReadOnlyList<SplitCandidate>, bool>? accept,
        out IReadOnlyList<SplitCandidate> legs,
        out decimal residual,
        out bool ambiguous) =>
        FindSplit(targetAmount, candidates, tolerance, maxLegs, accept, requireUnique: true,
            out legs, out residual, out ambiguous);

    private static bool FindSplit(
        decimal targetAmount,
        IReadOnlyList<SplitCandidate> candidates,
        decimal tolerance,
        int maxLegs,
        Func<IReadOnlyList<SplitCandidate>, bool>? accept,
        bool requireUnique,
        out IReadOnlyList<SplitCandidate> legs,
        out decimal residual,
        out bool ambiguous)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var pool = candidates.Where(static candidate => candidate is not null).ToArray();
        var result = MatchingRules.FindSplit(
            targetAmount,
            Array.ConvertAll(pool, static candidate => candidate.Id),
            Array.ConvertAll(pool, static candidate => candidate.Amount),
            tolerance,
            maxLegs,
            MaxSplitSearchCandidates,
            accept is null ? null : indexes => accept(Array.ConvertAll(indexes, index => pool[index])),
            requireUnique);
        legs = Array.ConvertAll(result.Legs, index => pool[index]);
        residual = result.Residual;
        ambiguous = result.Status == SplitSearchStatus.Ambiguous;
        return result.Status == SplitSearchStatus.Found;
    }

    /// <summary>
    /// Derives a stable identifier from match content (idempotency seed, rule, member ids…): the
    /// same inputs always produce the same id, so re-evaluating a cached run re-produces identical
    /// match-group, break, and evidence identifiers instead of minting fresh GUIDs per call.
    /// </summary>
    public static string CreateDeterministicId(string prefix, IReadOnlyList<string> parts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentNullException.ThrowIfNull(parts);
        var payload = string.Join('\u001f', parts);
        return $"{prefix}-{Sha256Digest.ComputeUtf8(payload)[..24]}";
    }
}
