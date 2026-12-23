using System.Globalization;

namespace Meridian.Optimization.Portfolio;

public sealed partial class WholeUnitAllocator
{
    private static List<string> Validate(WholeUnitAllocationRequest request)
    {
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(request.Currency))
            issues.Add("A request currency is required.");
        if (request.AvailableCash < 0m)
            issues.Add("Available cash must not be negative.");
        if (request.MinimumCash < 0m)
            issues.Add("The cash reserve must not be negative.");
        if (request.MonetaryTolerance < 0m)
            issues.Add("The monetary tolerance must not be negative.");
        if (request.SaleProceedsFundPurchases && !request.AllowSales)
            issues.Add("Sale proceeds cannot fund purchases when sales are not allowed.");
        if (request.MaximumGrossExposure <= 0m)
            issues.Add("The gross exposure limit must be positive.");
        if (request.AllowShortPositions)
        {
            if (!request.AllowSales)
                issues.Add("Short positions require sales to be allowed.");
            if (request.ShortMarginRate is not >= 1m)
                issues.Add("Short positions require a short margin rate of at least 1, so that sale proceeds stay in cash.");
            if (request.MaximumGrossExposure is null)
                issues.Add("Short positions require a gross exposure limit.");
        }
        if (request.Assets is null || request.Assets.Count == 0)
        {
            issues.Add("At least one target asset is required.");
            return issues;
        }
        if (request.Assets.Any(static a => a is null))
        {
            issues.Add("Target assets must not contain an empty entry.");
            return issues;
        }
        if (request.Assets.Count > MaxAssets)
            issues.Add($"At most {MaxAssets} assets are supported.");
        foreach (var duplicate in request.Assets.GroupBy(static a => a.AssetId, StringComparer.Ordinal).Where(static g => g.Count() > 1))
            issues.Add($"Asset '{duplicate.Key}' is listed more than once.");
        foreach (var asset in request.Assets)
            ValidateAsset(asset, request, issues);

        var total = request.Assets.Sum(static a => a.TargetWeight);
        if (total > 1m + WeightTolerance)
            issues.Add($"Target weights sum to {total}, above 1; they are not rescaled.");
        ValidatePriceAge(request, issues);
        var dated = request.Assets.Count(static a => a.SettlesOn is not null);
        if (dated > 0 && dated < request.Assets.Count)
            issues.Add("Give a settlement date for every asset or for none.");
        if (request.EvaluatedAt is { } now && request.Assets.Any(a => a.SettlesOn < DateOnly.FromDateTime(now.UtcDateTime)))
            issues.Add("A settlement date is earlier than the evaluation date.");
        return issues;
    }

    private static void ValidateAsset(WholeUnitAsset asset, WholeUnitAllocationRequest request, List<string> issues)
    {
        var id = asset.AssetId;
        if (string.IsNullOrWhiteSpace(id))
            issues.Add("Every asset needs an id.");
        if (!string.Equals(asset.Currency, request.Currency, StringComparison.Ordinal))
            issues.Add($"'{id}' is in {asset.Currency}, not {request.Currency}; supply FX-converted prices explicitly.");
        if (asset.Price <= 0m || asset.Multiplier <= 0m || asset.QuantityIncrement <= 0m)
            issues.Add($"'{id}' needs a positive price, multiplier and quantity increment.");
        if (asset.Bid is <= 0m || asset.Bid > asset.Price || asset.Ask < asset.Price)
            issues.Add($"'{id}' needs a positive bid at or below its price and an ask at or above it.");
        if (asset.AccruedInterestPerUnit < 0m)
            issues.Add($"'{id}' has negative accrued interest, which is not supported.");
        if (asset.FeePerUnit < 0m || asset.MinimumFee < 0m || asset.FeePerOrder < 0m || asset.FeeRate is < 0m or >= 1m
            || asset.PurchaseTaxRate is < 0m or >= 1m || asset.GainTaxRate is < 0m or > 1m)
            issues.Add($"'{id}' needs nonnegative fees, and fee and tax rates between 0 and 1.");
        if (asset.GainTaxRate > 0m && asset.CurrentQuantity > 0m && request.AllowSales && asset.CostPrice is null)
            issues.Add($"'{id}' has a gain tax rate but no cost, so the tax on a sale is unknown.");
        if (asset.CostPrice < 0m)
            issues.Add($"'{id}' has a negative cost.");
        if (asset.MinQuantity > asset.MaxQuantity)
            issues.Add($"'{id}' has contradictory quantity limits.");

        if (!request.AllowShortPositions)
        {
            if (asset.TargetWeight < -WeightTolerance || asset.TargetWeight > 1m + WeightTolerance)
                issues.Add($"'{id}' has target weight {asset.TargetWeight}; without short positions, weights must be between 0 and 1.");
            if (asset.CurrentQuantity < 0m)
                issues.Add($"'{id}' is held short, but short positions are not allowed.");
            if (asset.MinQuantity < 0m || asset.MaxQuantity < 0m)
                issues.Add($"'{id}' has a negative quantity limit, but short positions are not allowed.");
            return;
        }
        if (Math.Abs(asset.TargetWeight) > request.MaximumGrossExposure)
            issues.Add($"'{id}' has target weight {asset.TargetWeight}, beyond the gross exposure limit.");
        if (asset.GainTaxRate > 0m && (asset.TargetWeight < 0m || asset.CurrentQuantity < 0m))
            issues.Add($"'{id}' combines a gain tax rate with a short position. Tax is modelled for long holdings only.");
    }

    private static void ValidatePriceAge(WholeUnitAllocationRequest request, List<string> issues)
    {
        if (request.AcceptUncheckedPrices)
            return;
        if (request.EvaluatedAt is not { } now || request.MaximumPriceAge is not { } limit)
        {
            issues.Add("Supply an evaluation time and a maximum price age, or accept unchecked prices explicitly.");
            return;
        }
        if (limit < TimeSpan.Zero)
            issues.Add("The maximum price age must not be negative.");
        foreach (var asset in request.Assets)
        {
            if ((asset.PriceAsOf ?? request.PricesAsOf) is not { } observed)
                issues.Add($"'{asset.AssetId}' has no price time, so its age cannot be checked.");
            else if (observed > now)
                issues.Add($"The price of '{asset.AssetId}' is dated {observed:O}, after the evaluation time.");
            else if (now - observed > limit)
                issues.Add($"The price of '{asset.AssetId}' is stale: observed {observed:O}, {Hours(now - observed)} hours before evaluation; the limit is {Hours(limit)}.");
        }
    }

    private static string Hours(TimeSpan span) => span.TotalHours.ToString("0.##", CultureInfo.InvariantCulture);

    private static List<string> Assumptions(WholeUnitAllocationRequest request)
    {
        List<string> list =
        [
            $"All amounts are in {request.Currency}; other currencies are rejected, never converted.",
            "Weights are fractions of cash plus current holdings at the supplied prices. Any remainder below 1 is the cash target; weights are not rescaled.",
            "Objective: minimise the sum of absolute differences between final and target value across every asset and cash (before costs), plus fees, spread and tax. The solver stops within its relative gap (1e-9 by default) of the proven bound.",
            "Purchases trade at the ask and sales at the bid when supplied. Market impact and price moves are not modelled.",
            "Fees are unrounded. Tax on gains uses the average cost supplied, gives no credit for losses and is set aside in cash immediately.",
            !request.AllowSales ? "Existing holdings are never reduced."
                : !request.SaleProceedsFundPurchases ? "Purchases use available cash only; sale proceeds are left in cash."
                : (request.Assets ?? []).Any(static a => a?.SettlesOn is not null) ? "A purchase may use sale proceeds only if they settle on or before the purchase settles. Settlement is assumed to complete on the stated dates."
                : "Sale proceeds may fund purchases. No settlement dates were given, so every trade is assumed to settle together.",
            request.AcceptUncheckedPrices ? "Price age was not checked, at the caller's request."
                : $"Prices older than {(request.MaximumPriceAge is { } age ? Hours(age) : "the stated")} hours at evaluation are refused. Source: {(string.IsNullOrWhiteSpace(request.PriceSource) ? "not supplied" : request.PriceSource)}.",
        ];
        if (request.AllowShortPositions)
            list.Add($"Short positions keep {request.ShortMarginRate} times their value in cash, on every settlement date given. Borrow availability, borrow fees and dividends owed are not modelled.");
        list.Add("This is a proposal. It places no order and changes no portfolio or accounting record.");
        return list;
    }

    private static OptimizationResult WithoutSolver(OptimizationStatus status, OptimizationTolerances tolerances, IReadOnlyList<string> reasons) =>
        new("whole-unit-allocation", status, null, null, null, null, null, null, tolerances, reasons, 0, TimeSpan.Zero);

    private static WholeUnitAllocationResult Refused(WholeUnitAllocationRequest request, OptimizationTolerances tolerances, decimal portfolioValue, IReadOnlyList<string> issues) =>
        Unusable(request, OptimizationStatus.InvalidProblem, WithoutSolver(OptimizationStatus.InvalidProblem, tolerances, issues), portfolioValue, [], issues, Assumptions(request));

    private static WholeUnitAllocationResult Unusable(WholeUnitAllocationRequest request, OptimizationStatus status, OptimizationResult optimization,
        decimal portfolioValue, IReadOnlyList<WholeUnitPlan> comparison, IReadOnlyList<string> diagnostics, IReadOnlyList<string> assumptions) =>
        new(status, optimization, request.Currency ?? string.Empty, portfolioValue, null, comparison, diagnostics, assumptions);
}
