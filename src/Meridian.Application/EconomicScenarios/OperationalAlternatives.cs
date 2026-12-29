using Meridian.Contracts.EconomicScenarios;

namespace Meridian.Application.EconomicScenarios;

public sealed record ResponseResult(string Action, string? Blocker, decimal? Borrowed, decimal? EconomicCost);
public sealed record CreditPeriod(int Quarter, decimal CashInterest, decimal Capitalized, decimal Balance, decimal Cash);
public sealed record CreditResult(decimal CashFraction, int PikPeriods, decimal Fee, CreditPeriod[] Schedule);
public sealed record RedemptionResult(string Plan, string? Blocker, decimal? Proceeds,
    decimal? RemainingLiquidAssets, decimal? RemainingNav, decimal[]? RemainingCosts);

/// <summary>Bounded comparisons under supplied permissions. Results never create instructions.</summary>
public static class OperationalAlternatives
{
    public static IEnumerable<ResponseResult> Dispute(DisputeCase input)
    {
        var result = EconomicReplay.Compare(input.Snapshot);
        var mark = new[] { result.First, result.Second }.FirstOrDefault(m => m?.Source == input.Source);
        var c = input.Snapshot;
        if (mark == null || input.BorrowLimit < 0 || input.EligibleInventory < 0)
            throw new ArgumentException(result.Blocker ?? "Unknown observation or invalid capacity.");
        ValidateNames(input.Responses.Select(r => r?.Action));
        foreach (var r in input.Responses)
        {
            var blocker = Permission(r.Permitted, r.Authority);
            if (r.Haircut is < 0 or > 1 || r.CashPosted < 0 || r.SecuritiesPosted < 0 ||
                r.RequiredCoverage < 0 || r.AnnualOpportunityRate < 0 || r.HandlingFee < 0 || r.ResolutionDays <= 0)
                blocker ??= "Invalid response terms.";
            else if (r.DeliverableAt < c.Cutoff || r.DeliverableAt > c.Deadline)
                blocker ??= "Outside settlement window.";
            else if (r.SecuritiesPosted > input.EligibleInventory ||
                r.CashPosted + r.SecuritiesPosted * (1 - r.Haircut) < (r.RequiredCoverage ?? mark.Delivery))
                blocker ??= "Insufficient eligible collateral.";
            if (blocker != null)
            {
                yield return new(r.Action, blocker, null, null);
                continue;
            }
            var draw = Math.Max(0, r.CashPosted + r.HandlingFee + c.Reserve - c.AvailableCash!.Value);
            if (draw > input.BorrowLimit || (draw > 0 && !c.AnnualRate.HasValue))
            {
                yield return new(r.Action, "Insufficient or unpriced funding.", null, null);
                continue;
            }
            var carry = draw * c.AnnualRate.GetValueOrDefault() + r.SecuritiesPosted * r.AnnualOpportunityRate;
            yield return new(r.Action, null, draw, r.HandlingFee + carry * r.ResolutionDays / 360m);
        }
    }

    public static IEnumerable<CreditResult> Amendments(AmendmentCase input)
    {
        var periods = input.OtherNetFlows.Length;
        if (periods is < 1 or > 120 || input.Principal <= 0 || input.QuarterlyCoupon < 0 ||
            input.CashFractions.Any(f => f is < 0 or > 1) || input.UpfrontFees.Any(f => f < 0) ||
            input.PikPeriods.Any(p => p < 0 || p > periods) ||
            (decimal)input.CashFractions.Length * input.UpfrontFees.Length * input.PikPeriods.Length > 10_000)
            throw new ArgumentException("Invalid quarterly credit grid.");

        foreach (var fraction in input.CashFractions.Distinct().Order())
            foreach (var count in input.PikPeriods.Distinct().Order())
                foreach (var fee in input.UpfrontFees.Distinct().Order())
                {
                    var balance = input.Principal;
                    var cash = input.Cash + fee;
                    var schedule = new List<CreditPeriod>();
                    for (var i = 0; i < periods && cash >= input.CashFloor; i++)
                    {
                        var interest = balance * input.QuarterlyCoupon;
                        var paid = i < count ? interest * fraction : interest;
                        balance += interest - paid;
                        cash += input.OtherNetFlows[i] + paid;
                        schedule.Add(new(i + 1, paid, interest - paid, balance, cash));
                    }
                    if (schedule.Count == periods && cash >= input.CashFloor)
                        yield return new(fraction, count, fee, schedule.ToArray());
                }
    }

    public static IEnumerable<RedemptionResult> Redemption(RedemptionCase input)
    {
        var nav = input.Cash + input.LiquidAssets + input.IlliquidAssets;
        if (input.Request <= 0 || input.Request >= nav || input.Cash < 0 || input.LiquidAssets < 0 ||
            input.IlliquidAssets < 0 || input.BorrowLimit < 0 || input.RemainingOwnership.Sum() != 1 ||
            input.RemainingOwnership.Any(x => x < 0))
            throw new ArgumentException("Invalid holdings, ownership or request.");

        ValidateNames(input.Plans.Select(p => p?.Name));
        foreach (var p in input.Plans)
        {
            var reason = Permission(p.Permitted, p.Authority);
            if (p.CashUsed < 0 || p.LiquidSales < 0 || p.IlliquidSales < 0 || p.Borrowed < 0 ||
                p.ExecutionCost < 0 || p.FinancingCost < 0 || p.DepartingCostShare is < 0 or > 1 ||
                p.CashUsed > input.Cash || p.LiquidSales > input.LiquidAssets ||
                p.IlliquidSales > input.IlliquidAssets || p.Borrowed > input.BorrowLimit)
                reason ??= "Invalid allocation or capacity.";
            if (reason != null)
            {
                yield return new(p.Name, reason, null, null, null, null);
                continue;
            }
            var costs = p.ExecutionCost + p.FinancingCost;
            var departing = costs * p.DepartingCostShare;
            var proceeds = input.Request - departing;
            var residual = nav - input.Request - (costs - departing);
            var surplus = p.CashUsed + p.LiquidSales + p.IlliquidSales + p.Borrowed - proceeds - costs;
            if (proceeds < 0 || surplus < 0 || residual <= 0)
            {
                yield return new(p.Name, "Unfunded plan or exhausted fund.", null, null, null, null);
                continue;
            }
            var liquid = input.Cash - p.CashUsed + surplus + input.LiquidAssets - p.LiquidSales;
            yield return new(p.Name, null, proceeds, liquid, residual,
                input.RemainingOwnership.Select(w => w * (costs - departing)).ToArray());
        }
    }

    private static void ValidateNames(IEnumerable<string?> names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
            if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
                throw new ArgumentException("Each alternative needs a distinct name.");
    }

    private static string? Permission(bool? permitted, string? authority) =>
        permitted == false ? "Prohibited." :
        permitted != true || string.IsNullOrWhiteSpace(authority) ? "Unknown permission." : null;
}
