using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows;

/// <summary>
/// One retained run of a subject as the store holds it: the verified replay packet, or the reason it
/// could not be verified. An unverifiable file is reported rather than hidden.
/// </summary>
public sealed record ContractualCashFlowRunListing(Guid RunId, ContractualCashFlowRun? Run, string? Failure);

/// <summary>
/// The facts an operator needs to choose a retained run of a subject without its identity in hand:
/// what was asked (valuation date, cutoff, horizon, scenario, profile, hypothetical override), who retained
/// it, and the retained output identity. Every value is read from the retained packet; nothing is
/// recalculated against current terms, calendars or curves. <c>TotalNetCash</c> is the signed sum of
/// the retained events' net cash (receive positive, pay negative) in <c>Currency</c>.
/// </summary>
public sealed record ContractualCashFlowRunSummary(
    Guid RunId,
    bool Verified,
    string? VerificationFailure,
    DateTimeOffset? RecordedAt = null,
    string? Actor = null,
    DateOnly? ValuationDate = null,
    DateTimeOffset? KnowledgeCutoff = null,
    DateOnly? Horizon = null,
    StructuredCashFlowScenario? RateScenario = null,
    string? CalculationProfile = null,
    bool? HypotheticalContract = null,
    int? ExerciseCount = null,
    int? PrepaymentCount = null,
    int? CurvePinCount = null,
    string? Currency = null,
    int? EventCount = null,
    decimal? TotalNetCash = null,
    string? OutputHash = null,
    string? SourceTermsHash = null,
    string? SourceVersion = null)
{
    public static ContractualCashFlowRunSummary From(ContractualCashFlowRunListing listing)
    {
        ArgumentNullException.ThrowIfNull(listing);
        if (listing.Run is not { } run)
            return new(listing.RunId, false, listing.Failure ?? "The retained packet could not be verified.");
        var request = run.Request;
        return new(run.RunId, true, null,
            run.RecordedAt, run.Actor,
            request.ValuationDate, request.KnowledgeCutoff, request.Horizon, request.RateScenario,
            request.CalculationProfile, request.ContractOverride is not null,
            request.Exercises?.Count ?? 0, request.Prepayments?.Count ?? 0, request.CurvePins?.Count ?? 0,
            run.Contract.Currency, run.Result.Events.Count, run.Result.Events.Sum(static e => e.NetCash),
            run.Result.Evidence.OutputHash, run.Result.Evidence.SourceTermsHash, run.Result.Evidence.SourceVersion);
    }
}
