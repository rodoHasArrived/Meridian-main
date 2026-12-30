namespace Meridian.FSharp.Ledger

open System

[<RequireQualifiedAccess>]
module WaterfallRules =
    [<Struct>]
    type Tier =
        { Cap: Nullable<decimal>
          Weights: decimal array }

    [<Struct>]
    type Allocation =
        { TierIndex: int
          RuleIndex: int
          Amount: decimal }

    /// Tiers and weights are validated by the ledger. Attribute the exact
    /// remainder to the final rule, even when it is smaller than a minor unit.
    let Allocate (profit: decimal, tiers: Tier array, decimals: int) =
        let rows = ResizeArray<Allocation>()
        let mutable remaining = profit
        let mutable i = 0
        while remaining > 0m && i < tiers.Length do
            let tier = tiers[i]
            let amount = Math.Min(remaining, tier.Cap.GetValueOrDefault remaining)
            let mutable allocated = 0m
            for j = 0 to tier.Weights.Length - 1 do
                let residual = amount - allocated
                let share =
                    if j = tier.Weights.Length - 1 then residual
                    else
                        // Earlier shares may already have rounded up to the entire cap.
                        Math.Min(residual, FundEconomics.roundTo decimals (amount * tier.Weights[j]))
                allocated <- allocated + share
                if share <> 0m then
                    rows.Add { TierIndex = i; RuleIndex = j; Amount = share }
            remaining <- remaining - amount
            i <- i + 1
        rows.ToArray()

    [<Struct>]
    type PriorDistribution =
        { Capital: decimal
          Preferred: decimal
          GpCatchUp: decimal
          CatchUpPool: decimal }

    [<Struct>]
    type Distribution =
        { ReturnOfCapital: decimal
          PreferredReturn: decimal
          GpCatchUp: decimal
          LpCatchUp: decimal
          LpCarry: decimal
          GpCarry: decimal }

    /// Whole-fund waterfall. Capital and preferred return are paid at their
    /// exact remaining targets. Only computed splits use currency rounding.
    let Distribute (capital: decimal, preferred: decimal, amount: decimal,
                    carryRate: decimal, catchUpRate: decimal, prior: PriorDistribution, decimals: int) =
        let round = FundEconomics.roundTo decimals
        let take (remaining: decimal) (target: decimal) =
            if remaining <= 0m || target <= 0m then 0m else Math.Min(remaining, target)
        let capitalPaid = take amount (capital - prior.Capital)
        let afterCapital = amount - capitalPaid
        let preferredPaid = take afterCapital (preferred - prior.Preferred)
        let profit = afterCapital - preferredPaid
        let totalPreferred = prior.Preferred + preferredPaid
        let pool =
            if carryRate > 0m && catchUpRate > carryRate && profit > 0m then
                // catchUpRate * pool = carryRate * (preferred + pool).
                // Use the retained pool when available. Re-deriving it from a
                // rounded GP share can shift a penny between distributions.
                let target = round (carryRate * totalPreferred / (catchUpRate - carryRate))
                let paid =
                    if prior.CatchUpPool > 0m then prior.CatchUpPool
                    else round (prior.GpCatchUp / catchUpRate)
                Math.Min(profit, Math.Max(0m, target - paid))
            else 0m
        let split (value: decimal) rate =
            if value <= 0m then 0m, 0m
            else
                let gp = Math.Min(value, round (value * rate))
                value - gp, gp
        let lpCatchUp, gpCatchUp = split pool catchUpRate
        let residual = if pool > 0m then profit - pool else profit
        let lpCarry, gpCarry = split residual carryRate
        { ReturnOfCapital = capitalPaid
          PreferredReturn = preferredPaid
          GpCatchUp = gpCatchUp
          LpCatchUp = lpCatchUp
          LpCarry = lpCarry
          GpCarry = gpCarry }
