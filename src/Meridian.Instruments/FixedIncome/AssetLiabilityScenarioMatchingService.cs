using Meridian.Contracts.FixedIncome;
using Meridian.Instruments.FixedIncome.Verification;
using Meridian.Optimization;
using Meridian.Optimization.CashFlowMatching;

namespace Meridian.Instruments.FixedIncome;

/// <summary>One complete path. Haircuts are fractions of all future receipts lost, including principal.</summary>
public sealed record AlmMatchingScenario(string Id, AlmLiabilityProfileDto Liabilities,
    IReadOnlyDictionary<DateOnly, decimal>? CommittedFlows = null,
    IReadOnlyDictionary<Guid, decimal>? ReceiptHaircuts = null);

/// <summary>One funding decision at settlement. Prices are clean per 100, limits and lot sizes are face amounts.</summary>
public sealed record AlmScenarioMatchingRequest(BondCalculationContext Context, AlmOpeningLiquidityDto Opening,
    IReadOnlyList<AlmDedicationCandidateDto> Candidates, IReadOnlyList<AlmMatchingScenario> Scenarios,
    decimal LotFace = 100m, decimal? MaxNewMoney = null, decimal? MaxPurchaseCost = null,
    decimal? MaxSecurityCostShare = null);

public sealed record AlmScenarioLedger(string ScenarioId, string ProfileHash,
    IReadOnlyList<AlmDedicationLedgerRowDto> Rows);

/// <summary>Research only. An unsuccessful result never contains purchases or funded ledgers.</summary>
public sealed record AlmScenarioMatchingResult(AlmScenarioMatchingRequest Request, OptimizationStatus Status,
    decimal? NewMoney, decimal? PurchaseCost, IReadOnlyList<AlmDedicationPurchaseDto> Purchases,
    IReadOnlyList<AlmScenarioLedger> Ledgers, IReadOnlyList<BondAnalyticsResult> BondEvidence,
    SolverIdentity? Solver, IReadOnlyList<string> Diagnostics)
{
    public string MethodologyVersion => "alm-scenario-matching-v1";
    public bool IsPostable => false;
}

/// <summary>
/// Uses QLNet-checked fixed/zero bond analytics and one shared whole-lot HiGHS decision.
/// Cash is carried at zero interest. No borrowing, reinvestment, liquidation or scenario switching.
/// </summary>
public sealed partial class AssetLiabilityScenarioMatchingService(IBondAnalyticsService bonds, OptimizationEngine engine,
    TimeProvider? clock = null)
{
    public async Task<AlmScenarioMatchingResult> ProposeAsync(AlmScenarioMatchingRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        Validate(request, (clock ?? TimeProvider.System).GetUtcNow());
        var start = request.Context.SettlementDate!.Value;
        var evidence = new List<BondAnalyticsResult>();
        var instruments = new List<MatchingInstrument>();
        foreach (var candidate in request.Candidates.OrderBy(c => c.SecurityId))
        {
            var result = await bonds.CalculateAsync(new(candidate.SecurityId, request.Context, candidate.CleanPricePer100,
                YieldConvention: BondYieldConvention.AnnualEffective)
            { IncludeIndependentCheck = true }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result is not null)
                evidence.Add(result);
            if (result is null || result.IsBlocked || result.SecurityId != candidate.SecurityId
                || result.Context.SettlementDate != start || result.Context.KnownAt != request.Context.KnownAt
                || result.Context.AsOf != request.Context.AsOf || result.Currency != request.Opening.Currency
                || result.DirtyPrice is not > 0 || result.AccruedInterest is null
                || Math.Abs(result.DirtyPrice.Value - result.AccruedInterest.Value - candidate.CleanPricePer100!.Value)
                    > QlNetBondScheduleCheck.PriceTolerance
                || result.ExerciseYields.Count != 0 || result.CashFlows.Count == 0
                || result.CashFlows.Any(f => f.FloatingCoupon is not null || f.PaymentDate <= start || f.Interest + f.Principal < 0)
                || result.IndependentScheduleCheck is not
                {
                    Engine: QlNetBondPricingCheck.EngineName, EngineVersion.Length: > 0,
                    Status: BondPricingIndependentCheckStatus.Agreed, CashFlows.Count: > 0
                })
                return new(request, OptimizationStatus.InvalidProblem, null, null, [], [], evidence, null,
                    [$"Security {candidate.SecurityId} requires eligible fixed or zero-coupon terms, a dirty price and QLNet schedule agreement."]);

            var flows = result.CashFlows.GroupBy(f => f.PaymentDate)
                .ToDictionary(g => g.Key, g => g.Sum(f => f.Interest + f.Principal));
            // Settle at the stated clean price plus accrued, avoiding round-trip yield solver noise.
            var price = candidate.CleanPricePer100!.Value + result.AccruedInterest.Value;
            instruments.Add(new(candidate.SecurityId.ToString("D"), result.Currency, price,
                flows, candidate.MaxFace / 100m, request.LotFace / 100m));
        }
        try
        {
            return Solve(request, instruments, evidence, ct);
        }
        catch (ArithmeticException)
        {
            return new(request, OptimizationStatus.VerificationFailed, null, null, [], [], evidence, null,
                ["Scenario amounts exceed the supported decimal range."]);
        }
    }

    private static void Validate(AlmScenarioMatchingRequest request, DateTimeOffset now)
    {
        if (request.Context is not { SettlementDate: { } start, KnownAt: { } known }
            || start == default || known == default || known.Offset != TimeSpan.Zero || known > now
            || request.Context.AsOf == default || request.Context.AsOf.Offset != TimeSpan.Zero || request.Context.AsOf > now)
            throw new ArgumentException("Explicit settlement, UTC economic and UTC knowledge dates are required.");
        if (request.Opening is not { Currency.Length: 3, Amount: >= 0, MinimumReserve: >= 0 }
            || !request.Opening.Currency.All(char.IsAsciiLetterUpper) || string.IsNullOrWhiteSpace(request.Opening.Source)
            || request.LotFace <= 0 || request.LotFace / 100m * 100m != request.LotFace
            || request.MaxNewMoney < 0 || request.MaxPurchaseCost < 0
            || request.MaxSecurityCostShare is <= 0 or > 1)
            throw new ArgumentException("Invalid opening liquidity, lot size or funding limits.");
        if (request.Candidates is null || request.Candidates.Count > AssetLiabilityDedicationService.MaxCandidates
            || request.Candidates.Any(c => c is null || c.SecurityId == Guid.Empty || c.CleanPricePer100 is not > 0
                || c.MaxFace < 0) || request.Candidates.DistinctBy(c => c.SecurityId).Count() != request.Candidates.Count)
            throw new ArgumentException("Require distinct securities, positive stated prices and nonnegative inventory.");
        if (request.Scenarios is not { Count: > 0 and <= 100 }
            || request.Scenarios.Any(s => s is null || string.IsNullOrWhiteSpace(s.Id))
            || request.Scenarios.DistinctBy(s => s.Id, StringComparer.Ordinal).Count() != request.Scenarios.Count)
            throw new ArgumentException("Supply one to 100 uniquely named scenarios.");
        var ids = request.Candidates.Select(c => c.SecurityId).ToHashSet();
        foreach (var scenario in request.Scenarios)
        {
            var errors = AssetLiabilityEngine.ValidateProfile(scenario.Liabilities);
            if (errors.Count != 0)
                throw new ArgumentException(string.Join(" ", errors));
            if (scenario.Liabilities.Flows.Any(f => f.Amount is null || f.PaymentDate < start || f.Currency != request.Opening.Currency)
                || scenario.CommittedFlows?.Keys.Any(d => d < start) == true
                || scenario.ReceiptHaircuts?.Any(h => !ids.Contains(h.Key) || h.Value is < 0 or > 1) == true)
                throw new ArgumentException($"Invalid date, amount, currency or receipt haircut in scenario {scenario.Id}.");
        }
    }
}
