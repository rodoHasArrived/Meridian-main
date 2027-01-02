namespace Meridian.FSharp.Pricing

open System
open System.Collections.Generic
open Meridian.Contracts.FixedIncome
open Meridian.Contracts.SecurityMaster

[<Measure>] type private BasisPoint

/// Flows and accrued interest are per pricing unit on the same settlement basis.
[<Struct>]
type BondTerms =
    { Flows: IReadOnlyList<BondPricingCashFlow>
      Yield: decimal
      Convention: BondYieldConvention
      PaymentsPerYear: int
      AccruedInterest: decimal }

[<Struct>]
type BondRevaluation =
    { Baseline: BondPriceMeasures
      Stressed: BondPriceMeasures
      CleanPrice: decimal
      Change: decimal }

[<Struct>]
type CurveValue =
    { PresentValue: Nullable<decimal>
      UncoveredPayment: Nullable<DateOnly> }

/// The contracts library owns the calibrated yield convention, day counts and
/// interpolation of stored curve versions. Shocks never rewrite a retained version.
[<RequireQualifiedAccess>]
module FixedIncome =
    /// Pricing identity for schedule-based revaluations.
    [<Literal>]
    let BondPricingModelVersion = BondPricingMathV2.ModelVersion

    let RateChange (basisPoints: decimal) =
        let move = basisPoints * 1m<BasisPoint>
        move / 10000m<BasisPoint>

    let private price (terms: BondTerms) annualYield =
        ArgumentNullException.ThrowIfNull terms.Flows
        let ok, measures, reason =
            BondPricingMathV2.TryPrice(terms.Flows, annualYield, terms.Convention, terms.PaymentsPerYear)
        if not ok then invalidArg (nameof terms) reason
        measures

    /// Reprice from the full schedule. Accrued interest is already in the dirty value.
    let Revalue (terms: BondTerms, rateMoveBps: decimal, spreadMoveBps: decimal) =
        let initial = price terms terms.Yield
        let move = RateChange(rateMoveBps + spreadMoveBps)
        let changed = if move = 0m then initial else price terms (terms.Yield + move)
        { Baseline = initial; Stressed = changed
          CleanPrice = initial.DirtyPrice - terms.AccruedInterest
          Change = changed.DirtyPrice - initial.DirtyPrice }

    let Attribute (initial: decimal, rates: decimal, spreads: decimal, combined: decimal) =
        let rateEffect = rates - initial
        let spreadEffect = spreads - initial
        let total = combined - initial
        BondPortfolioRateSpreadAttribution(rateEffect, spreadEffect, total - rateEffect - spreadEffect, total)

    /// Discount signed payments on the supplied version. For a scenario, add a
    /// continuous zero-rate shift that varies linearly from valuation to the last
    /// pillar. Equal end moves give a parallel shift. Return no partial valuation.
    let Discount (version: SecurityCurveVersionDto, valuationDate: DateOnly,
                  schedule: IReadOnlyList<StructuredCashFlowScheduleEntry>, shortMoveBps: decimal, longMoveBps: decimal) =
        ArgumentNullException.ThrowIfNull version
        ArgumentNullException.ThrowIfNull schedule
        if schedule.Count = 0 then invalidArg (nameof schedule) "At least one projected payment is required."
        let shifted = shortMoveBps <> 0m || longMoveBps <> 0m
        let lastDay =
            if shifted && version.Points.Count > 0 then (version.Points |> Seq.maxBy _.Date).Date.DayNumber
            else valuationDate.DayNumber
        let mutable total = 0m
        let mutable missing = Nullable<DateOnly>()
        let mutable i = 0
        while i < schedule.Count && not missing.HasValue do
            let payment = schedule[i]
            let date = DateOnly.FromDateTime(payment.PeriodDate.UtcDateTime)
            let factor = SecurityCurveRules.DiscountFactorAt(version, valuationDate, date)
            if not factor.HasValue || factor.Value <= 0m then missing <- Nullable date
            else
                let discount =
                    if not shifted || date <= valuationDate then factor.Value
                    else
                        let weight = decimal (date.DayNumber - valuationDate.DayNumber) / decimal (lastDay - valuationDate.DayNumber)
                        let move = RateChange(shortMoveBps + (longMoveBps - shortMoveBps) * weight)
                        let years = DayCountConventions.Fraction(DayCountConvention.Actual365, valuationDate, date)
                        let adjusted = factor.Value * decimal (exp (double (-move * years)))
                        if adjusted <= 0m then raise (ArithmeticException("Discount factor below decimal precision."))
                        adjusted
                total <- total + (payment.PrincipalAmount + payment.InterestAmount) * discount
            i <- i + 1
        { PresentValue = if missing.HasValue then Nullable() else Nullable total
          UncoveredPayment = missing }
