namespace Meridian.FSharp.Domain

open System

/// Deterministic performing-loan projections. Each scenario supplies dated contractual
/// fractions, rate fixings, prepayments and recoveries. No projection posts to servicing.
[<RequireQualifiedAccess>]
module LoanScenarios =
    type Period = {
        Due: DateOnly
        YearFraction: decimal
        IndexRate: decimal option
        ScheduledPrincipal: decimal
        Prepayment: decimal
        CapitalizeInterest: bool
        DiscountFactor: decimal
        CollateralValue: decimal option
    }

    type Path = {
        Name: string
        Probability: decimal
        IndexShockBps: decimal
        Periods: Period array
        TerminalRecovery: decimal
    }

    type Terms = {
        AsOf: DateOnly
        Principal: decimal
        Rate: DirectLendingRateType
        MinCollateralCoverage: decimal option
        PrepaymentAllowed: bool
        PrepaymentPenalty: decimal
        CurrencyDecimals: int
    }

    type Failure =
        | InvalidTerms
        | InvalidProbabilities
        | InvalidPeriod of string * DateOnly
        | MissingFixing of string * DateOnly
        | PrepaymentDisallowed of string * DateOnly
        | MissingCollateral of string * DateOnly
        | NumericRange

    type Payment = {
        Due: DateOnly
        Opening: decimal
        Interest: decimal
        Capitalized: decimal
        PrincipalPaid: decimal
        Penalty: decimal
        Closing: decimal
        Cash: decimal
        CoverageBreach: bool
    }

    type Projection = {
        Name: string
        Payments: Payment array
        PresentValue: decimal
        UnrecoveredPrincipal: decimal
    }

    type Review = {
        Scenarios: Projection array
        ExpectedPresentValue: decimal
        ExpectedPrincipalLoss: decimal
        ImpairmentEstimate: decimal
    }

    let private rate (terms: Terms) (path: Path) (period: Period) =
        match terms.Rate with
        | DirectLendingRateType.Fixed r -> Some r
        | DirectLendingRateType.Floating(_,spread,floor,cap) ->
            period.IndexRate |> Option.map (fun r ->
                DirectLending.calculateAllInRate r (spread + path.IndexShockBps) floor cap)

    let private roundAmount (terms: Terms) (amount: decimal) =
        Decimal.Round(amount,terms.CurrencyDecimals,MidpointRounding.AwayFromZero)

    let private project (terms: Terms) (path: Path) =
        let round = roundAmount terms
        let payments = ResizeArray<Payment>()
        let mutable principal = terms.Principal
        let mutable previous = terms.AsOf
        let mutable presentValue = 0m
        let mutable failure = None
        for period in path.Periods do
            if failure.IsNone then
                let day = period.Due
                if day <= previous || period.YearFraction <= 0m || period.DiscountFactor <= 0m ||
                   period.ScheduledPrincipal < 0m || period.Prepayment < 0m ||
                   round period.ScheduledPrincipal <> period.ScheduledPrincipal || round period.Prepayment <> period.Prepayment ||
                   period.CollateralValue |> Option.exists (fun c -> c < 0m) then
                    failure <- Some (InvalidPeriod(path.Name,day))
                elif period.Prepayment > 0m && not terms.PrepaymentAllowed then
                    failure <- Some (PrepaymentDisallowed(path.Name,day))
                else
                    match rate terms path period with
                    | None -> failure <- Some (MissingFixing(path.Name,day))
                    | Some annual when annual < 0m -> failure <- Some (InvalidPeriod(path.Name,day))
                    | Some annual ->
                        let interest = round (principal * annual * period.YearFraction)
                        let pik = if period.CapitalizeInterest then interest else 0m
                        let payment = period.ScheduledPrincipal + period.Prepayment
                        let closing = principal + pik - payment
                        let penalty = round (period.Prepayment * terms.PrepaymentPenalty)
                        let cash = payment + interest - pik + penalty
                        let breach =
                            match terms.MinCollateralCoverage,period.CollateralValue with
                            | Some _,None when closing > 0m ->
                                failure <- Some (MissingCollateral(path.Name,day))
                                false
                            | Some minimum,Some collateral -> collateral < closing * minimum
                            | _ -> false
                        if closing < 0m then failure <- Some (InvalidPeriod(path.Name,day))
                        payments.Add { Due=day; Opening=principal; Interest=interest; Capitalized=pik
                                       PrincipalPaid=payment; Penalty=penalty; Closing=closing; Cash=cash; CoverageBreach=breach }
                        presentValue <- presentValue + cash * period.DiscountFactor
                        principal <- closing
                        previous <- day
        match failure with
        | Some reason -> Error reason
        | None ->
            let recovery = round (principal * path.TerminalRecovery)
            Ok { Name=path.Name; Payments=payments.ToArray()
                 PresentValue=presentValue + recovery * (Array.last path.Periods).DiscountFactor
                 UnrecoveredPrincipal=principal-recovery }

    /// Recovery is a fraction of the residual principal on the final date.
    /// The impairment estimate is a scenario shortfall, never an accounting instruction.
    [<CompiledName("Evaluate")>]
    let evaluate (terms: Terms) (paths: Path array) =
        let invalidRate =
            match terms.Rate with
            | DirectLendingRateType.Fixed r -> r < 0m
            | DirectLendingRateType.Floating(index,_,floor,cap) ->
                String.IsNullOrWhiteSpace index ||
                (match floor,cap with Some lo,Some hi -> lo > hi | _ -> false)
        if terms.Principal <= 0m || invalidRate || terms.CurrencyDecimals < 0 || terms.CurrencyDecimals > 4 ||
           roundAmount terms terms.Principal <> terms.Principal ||
           terms.PrepaymentPenalty < 0m || terms.MinCollateralCoverage |> Option.exists (fun c -> c <= 0m) then
            Error InvalidTerms
        elif isNull paths || paths.Length = 0 ||
             paths |> Array.exists (fun p -> String.IsNullOrWhiteSpace p.Name || p.Probability <= 0m || p.Probability > 1m ||
                                              p.TerminalRecovery < 0m || p.TerminalRecovery > 1m ||
                                              isNull p.Periods || p.Periods.Length = 0) ||
             (Array.distinctBy (fun (p: Path) -> p.Name.Trim()) paths).Length <> paths.Length ||
             Array.sumBy _.Probability paths <> 1m then Error InvalidProbabilities
        else
            try
                let results = paths |> Array.sortBy _.Name |> Array.map (fun p -> p.Probability,project terms p)
                match results |> Array.tryPick (function _,Error reason -> Some reason | _ -> None) with
                | Some reason -> Error reason
                | None ->
                    let complete = results |> Array.choose (function w,Ok p -> Some(w,p) | _ -> None)
                    let pv = complete |> Array.sumBy (fun (w,p) -> w * p.PresentValue)
                    Ok { Scenarios=Array.map snd complete; ExpectedPresentValue=pv
                         ExpectedPrincipalLoss=complete |> Array.sumBy (fun (w,p) -> w * p.UnrecoveredPrincipal)
                         ImpairmentEstimate=max 0m (terms.Principal-pv) }
            with :? OverflowException -> Error NumericRange
