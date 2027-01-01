namespace Meridian.FSharp.Ledger

open System

/// Read-only fund analysis. Weights and returns are fractions and include cash as a segment.
[<RequireQualifiedAccess>]
module FundReview =
    type Segment = {
        Key: string
        Weight: decimal
        BenchmarkWeight: decimal
        Return: decimal
        BenchmarkReturn: decimal
    }

    type Contribution = {
        Key: string
        Portfolio: decimal
        Benchmark: decimal
        Allocation: decimal
        Selection: decimal
        Interaction: decimal
    }

    /// Brinson-Fachler attribution for one period. Short weights are allowed.
    let attribute (segments: Segment array) =
        if isNull segments || segments.Length = 0 ||
           segments |> Array.exists (fun s -> String.IsNullOrWhiteSpace s.Key) ||
           (Array.distinctBy (fun (s: Segment) -> s.Key.Trim()) segments).Length <> segments.Length then
            invalidArg (nameof segments) "Each segment needs a distinct key."
        if Array.sumBy _.Weight segments <> 1m || Array.sumBy _.BenchmarkWeight segments <> 1m then
            invalidArg (nameof segments) "Both portfolios must include the complete allocation."
        let benchmark = segments |> Array.sumBy (fun s -> s.BenchmarkWeight * s.BenchmarkReturn)
        segments |> Array.sortBy _.Key |> Array.map (fun s ->
            let activeWeight = s.Weight - s.BenchmarkWeight
            let excess = s.Return - s.BenchmarkReturn
            { Key = s.Key
              Portfolio = s.Weight * s.Return
              Benchmark = s.BenchmarkWeight * s.BenchmarkReturn
              Allocation = activeWeight * (s.BenchmarkReturn - benchmark)
              Selection = s.BenchmarkWeight * excess
              Interaction = activeWeight * excess })

    type MergerConsideration = {
        ReplacementShares: decimal
        Cash: decimal
        MarketValue: decimal
    }

    /// Economic consideration only. Tax basis requires the governing reorganization terms.
    let merger quantity exchangeRatio cashPerShare replacementPrice =
        if exchangeRatio < 0m || cashPerShare < 0m || (exchangeRatio = 0m && cashPerShare = 0m) ||
           replacementPrice < 0m || (exchangeRatio > 0m && replacementPrice = 0m) then
            invalidArg (nameof exchangeRatio) "Incomplete merger consideration."
        let shares = quantity * exchangeRatio
        let cash = quantity * cashPerShare
        { ReplacementShares = shares; Cash = cash; MarketValue = cash + shares * replacementPrice }

    type FeePolicy = {
        CurrencyDecimals: int
        AnnualManagementRate: decimal
        PerformanceRate: decimal
        DayCount: int
        YearBasis: int
        HighWaterMark: decimal
        HurdleAmount: decimal
    }

    type FeeProjection = {
        PreFeeNav: decimal
        ManagementFee: decimal
        PerformanceFee: decimal
        ClosingNav: decimal
        Allocations: WaterfallRules.Allocation array
    }

    /// Compute gross NAV once, then charge fees. Only positive profit after fees is allocable.
    /// Missing marks and invalid tiers prevent partial distributions.
    let project (policy: FeePolicy) (portfolio: PortfolioValue) (tiers: WaterfallRules.Tier array) =
        if not portfolio.NetAssetValue.HasValue || portfolio.Failures.Length > 0 then Error "IncompleteValuation"
        elif policy.DayCount < 0 || policy.YearBasis <= 0 || policy.CurrencyDecimals < 0 || policy.CurrencyDecimals > 4 ||
             policy.AnnualManagementRate < 0m || policy.PerformanceRate < 0m || policy.PerformanceRate > 1m ||
             policy.HighWaterMark < 0m || policy.HurdleAmount < 0m then Error "InvalidFeePolicy"
        elif isNull tiers || tiers.Length = 0 ||
             tiers |> Array.indexed |> Array.exists (fun (i,t) ->
                isNull t.Weights || t.Weights.Length = 0 || (t.Weights |> Array.exists (fun w -> w < 0m || w > 1m)) ||
                Array.sum t.Weights <> 1m || (if i = tiers.Length-1 then t.Cap.HasValue else not t.Cap.HasValue || t.Cap.Value <= 0m)) then
            Error "InvalidWaterfall"
        else
            try
                let round = FundEconomics.roundTo policy.CurrencyDecimals
                let gross = portfolio.NetAssetValue.Value
                let management = round (max 0m gross * policy.AnnualManagementRate * decimal policy.DayCount / decimal policy.YearBasis)
                let baseAmount = max 0m (gross - management - policy.HighWaterMark - policy.HurdleAmount)
                let performance = round (baseAmount * policy.PerformanceRate)
                let net = gross - management - performance
                let profit = max 0m (round (net - policy.HighWaterMark))
                Ok { PreFeeNav = gross; ManagementFee = management; PerformanceFee = performance; ClosingNav = net
                     Allocations = WaterfallRules.Allocate(profit,tiers,policy.CurrencyDecimals) }
            with :? OverflowException -> Error "NumericRange"
