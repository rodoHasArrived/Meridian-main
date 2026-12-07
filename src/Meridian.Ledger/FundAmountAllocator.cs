namespace Meridian.Ledger;

/// <summary>One participant in a fund amount allocation and the basis it is weighted by.</summary>
/// <param name="ParticipantId">Investor, share class, sleeve or other allocation target.</param>
/// <param name="Basis">
/// Non-negative weight in the declared basis (units held, beginning capital, an agreed percentage,
/// and so on). The allocator does not interpret the basis; the caller names it in
/// <see cref="FundAmountAllocationRequest.BasisKind"/> so the result says what the split used.
/// </param>
public sealed record FundAmountAllocationParticipant(string ParticipantId, decimal Basis);

/// <summary>A source amount to split across participants in proportion to their basis.</summary>
/// <param name="SourceId">The fund-level record being allocated, such as an expense journal or income line.</param>
/// <param name="Amount">Signed source amount. Negative amounts (a credit) split with the same sign.</param>
/// <param name="Currency">ISO currency of the amount; it sets the default allocation precision.</param>
/// <param name="BasisKind">Plain label for the basis, retained on the result.</param>
/// <param name="Participants">Participants and their basis. Identifiers must be unique.</param>
/// <param name="Decimals">Optional override of the currency's minor-unit precision.</param>
public sealed record FundAmountAllocationRequest(
    string SourceId,
    decimal Amount,
    string Currency,
    string BasisKind,
    IReadOnlyList<FundAmountAllocationParticipant> Participants,
    int? Decimals = null);

/// <summary>One participant's share of an allocated amount.</summary>
/// <param name="ExactAmount">Unrounded pro-rata amount, kept so the rounding is explainable.</param>
/// <param name="AllocatedAmount">Amount at the allocation precision after residual units were distributed.</param>
/// <param name="ResidualUnits">Minor units added to this line by largest-remainder residual distribution.</param>
public sealed record FundAmountAllocationLine(
    string ParticipantId,
    decimal Basis,
    decimal BasisShare,
    decimal ExactAmount,
    decimal AllocatedAmount,
    int ResidualUnits);

/// <summary>
/// The split of one source amount. <see cref="AllocatedTotal"/> always equals
/// <see cref="FundAmountAllocationRequest.Amount"/> rounded to the precision; any rounding of the
/// source itself is retained in <see cref="SourceRoundingDifference"/> rather than hidden.
/// </summary>
public sealed record FundAmountAllocationResult(
    string SourceId,
    string Currency,
    string BasisKind,
    string Method,
    int Decimals,
    decimal SourceAmount,
    decimal AllocatableAmount,
    decimal SourceRoundingDifference,
    decimal AllocatedTotal,
    int ResidualUnitsDistributed,
    IReadOnlyList<FundAmountAllocationLine> Lines);

/// <summary>
/// Deterministic largest-remainder allocation of a fund-level amount across participants.
/// </summary>
/// <remarks>
/// <para>Method <c>largest-remainder-v1</c>: each participant's exact share is
/// <c>amount × basis ÷ total basis</c>; each share is truncated toward zero at the precision and the
/// minor units left over are handed out one at a time to the largest truncated remainders. Ties go
/// to the ordinal-smaller participant identifier, so reordering the input never changes the result.</para>
/// <para>The allocator only splits a figure. It does not post, accrue or pay anything, and it does
/// not decide which basis is contractually right for an event; that stays with the caller's policy.</para>
/// </remarks>
public static class FundAmountAllocator
{
    public const string Method = "largest-remainder-v1";

    /// <summary>Largest precision accepted; beyond this the minor-unit arithmetic loses meaning.</summary>
    public const int MaxDecimals = 8;

    public static FundAmountAllocationResult Allocate(FundAmountAllocationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SourceId))
            throw new ArgumentException("An allocation needs the identifier of the source amount it splits.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.BasisKind))
            throw new ArgumentException("An allocation must name the basis it splits by.", nameof(request));
        var currency = InvestorCommitment.NormalizeCurrency(request.Currency, nameof(request.Currency));
        var decimals = request.Decimals ?? Meridian.Contracts.Ledger.CurrencyMinorUnits.GetPrecision(currency);
        if (decimals < 0 || decimals > MaxDecimals)
            throw new ArgumentOutOfRangeException(nameof(request), decimals, $"Allocation precision must be between 0 and {MaxDecimals} decimals.");

        var participants = request.Participants ?? throw new ArgumentException("An allocation needs participants.", nameof(request));
        if (participants.Count == 0)
            throw new ArgumentException("An allocation needs at least one participant.", nameof(request));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var participant in participants)
        {
            if (participant is null || string.IsNullOrWhiteSpace(participant.ParticipantId))
                throw new ArgumentException("Every allocation participant needs an identifier.", nameof(request));
            if (!seen.Add(participant.ParticipantId.Trim()))
                throw new ArgumentException($"Participant '{participant.ParticipantId.Trim()}' appears more than once.", nameof(request));
            if (participant.Basis < 0m)
                throw new ArgumentException($"Participant '{participant.ParticipantId.Trim()}' has a negative basis.", nameof(request));
        }

        var totalBasis = participants.Sum(static participant => participant.Basis);
        if (totalBasis <= 0m)
            throw new ArgumentException("The participants' total basis is zero, so there is nothing to allocate by.", nameof(request));

        // The ledger rounds posted amounts away from zero; the source is rounded the same way first.
        var allocatable = Math.Round(request.Amount, decimals, MidpointRounding.AwayFromZero);
        var scale = Pow10(decimals);
        var sign = allocatable < 0m ? -1m : 1m;
        var totalUnits = Math.Abs(allocatable) * scale;

        var ordered = participants
            .Select(static participant => participant with { ParticipantId = participant.ParticipantId.Trim() })
            .OrderBy(static participant => participant.ParticipantId, StringComparer.Ordinal)
            .ToArray();
        var exactUnits = ordered.Select(participant => totalUnits * participant.Basis / totalBasis).ToArray();
        var floorUnits = exactUnits.Select(static units => decimal.Truncate(units)).ToArray();
        var residualUnits = (int)(totalUnits - floorUnits.Sum());
        var extra = new int[ordered.Length];
        // Remainders sorted descending; equal remainders keep identifier order because the sort is stable.
        foreach (var index in Enumerable.Range(0, ordered.Length)
            .OrderByDescending(index => exactUnits[index] - floorUnits[index])
            .Take(residualUnits))
        {
            extra[index] = 1;
        }

        var lines = ordered.Select((participant, index) => new FundAmountAllocationLine(
                participant.ParticipantId,
                participant.Basis,
                participant.Basis / totalBasis,
                sign * exactUnits[index] / scale,
                sign * (floorUnits[index] + extra[index]) / scale,
                extra[index]))
            .ToArray();
        var allocatedTotal = lines.Sum(static line => line.AllocatedAmount);
        if (allocatedTotal != allocatable)
            throw new InvalidOperationException("Allocation did not conserve the source amount; no split was produced.");

        return new FundAmountAllocationResult(
            request.SourceId.Trim(),
            currency,
            request.BasisKind.Trim(),
            Method,
            decimals,
            request.Amount,
            allocatable,
            request.Amount - allocatable,
            allocatedTotal,
            residualUnits,
            lines);
    }

    private static decimal Pow10(int decimals)
    {
        var value = 1m;
        for (var i = 0; i < decimals; i++)
            value *= 10m;
        return value;
    }
}
