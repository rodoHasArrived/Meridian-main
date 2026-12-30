namespace Meridian.FSharp.DirectLending.Aggregates

open System
open Meridian.Contracts.DirectLending
open Meridian.Contracts.Ledger
open Meridian.Contracts.SecurityMaster
open Meridian.Contracts.SecurityMaster.Schedules
open Meridian.FSharp.DirectLendingInterop

[<Struct>]
type LoanPayment =
    { Start: DateOnly
      Due: DateOnly
      Basis: decimal
      Rate: decimal
      Interest: decimal
      Principal: decimal
      YearFraction: decimal }

/// Contractual version 2. Dates are inclusive at the start and exclusive at the end.
[<RequireQualifiedAccess>]
module ContractualLoan =
    let private tenor (terms: DirectLendingTermsDto) =
        let start, finish = terms.OriginationDate, terms.MaturityDate
        if start >= finish then invalidArg "terms" "A positive loan term is required."
        match terms.PaymentFrequency with
        | PaymentFrequency.Monthly -> ScheduleTenor.Months 1
        | PaymentFrequency.Quarterly -> ScheduleTenor.Months 3
        | PaymentFrequency.SemiAnnual -> ScheduleTenor.Months 6
        | PaymentFrequency.Annual -> ScheduleTenor.Months 12
        | PaymentFrequency.Bullet -> ScheduleTenor.Days(finish.DayNumber - start.DayNumber)
        | _ -> invalidArg "terms" "Unsupported payment frequency."

    /// Issue-anchored index of the period containing date. The kernel clamps an
    /// anchor into a short month without changing the anchor for subsequent dates.
    let private indexAt (step: ScheduleTenor) (issue: DateOnly) (date: DateOnly) =
        if step.Unit = ScheduleTenorUnit.Day then 0 // bullet
        else
            let months = 12 * (date.Year - issue.Year) + date.Month - issue.Month
            let candidate = months / step.Count
            if step.Advance(issue, candidate) > date then candidate - 1 else candidate

    let private currentPeriod (terms: DirectLendingTermsDto) (date: DateOnly) =
        let issue, maturity = terms.OriginationDate, terms.MaturityDate
        if date < issue || date >= maturity then invalidArg "date" "Accrual date is outside the contractual term."
        let step = tenor terms
        let index = indexAt step issue date
        let finish =
            match step.TryAdvance(issue, index + 1) with
            | true, next -> min maturity next
            | _ -> maturity
        struct (step.Advance(issue, index), finish)

    // Scale before division to avoid losing half-cent ties. ISDA's common denominator
    // lets us carry exact weighted days even across a leap boundary or a rate change.
    let private dayUnits basis (start: DateOnly) (finish: DateOnly) =
        let days = finish.DayNumber - start.DayNumber
        match basis with
        | DayCountBasis.Act360 -> struct (decimal days, 360m)
        | DayCountBasis.Act365F -> struct (decimal days, 365m)
        | DayCountBasis.Thirty360 -> struct (decimal (DayCountConventions.Thirty360Days(start, finish)), 360m)
        | DayCountBasis.ActualActualISDA ->
            let weight year = if DateTime.IsLeapYear year then 365m else 366m
            let denominator = 365m * 366m
            let units =
                if start.Year = finish.Year then decimal days * weight start.Year
                else
                    let first = DateOnly(start.Year + 1, 1, 1).DayNumber - start.DayNumber
                    let last = finish.DayNumber - DateOnly(finish.Year, 1, 1).DayNumber
                    decimal first * weight start.Year + decimal last * weight finish.Year
                    + decimal (finish.Year - start.Year - 1) * denominator
            struct (units, denominator)
        | _ -> invalidArg "terms" "Unsupported loan day count."

    let private interval basis anchor start finish =
        let struct (after, denominator) = dayUnits basis anchor finish
        let struct (before, _) = dayUnits basis anchor start
        struct (after - before, denominator)

    let private roundAmount (terms: DirectLendingTermsDto) =
        if not (Enum.IsDefined terms.BaseCurrency) || terms.BaseCurrency = CurrencyCode.Other then
            invalidArg "terms" "A known loan currency is required."
        let currency = terms.BaseCurrency.ToString()
        fun (amount: decimal) -> LedgerCurrencyRounding.RoundCurrency(amount, currency)

    let private rate (terms: DirectLendingTermsDto) (state: LoanServicingStateDto) date =
        let raw =
            match terms.RateTypeKind with
            | RateTypeKind.Fixed when terms.FixedAnnualRate.HasValue -> terms.FixedAnnualRate.Value
            | RateTypeKind.Floating ->
                let reset = state.CurrentRateReset
                if isNull (box reset) || reset.EffectiveDate > date then
                    invalidArg "state" "A floating loan requires a reset effective by the calculation date."
                if String.IsNullOrWhiteSpace terms.InterestIndexName || String.IsNullOrWhiteSpace reset.IndexName
                   || not (String.Equals(terms.InterestIndexName.Trim(), reset.IndexName.Trim(), StringComparison.OrdinalIgnoreCase)) then
                    invalidArg "state" "The applied reset does not match the loan index."
                if not (isNull (box terms.RateResetSchedule)) then
                    match DirectLendingServicingSchedule.latestResetOnOrBefore terms.RateResetSchedule terms.MaturityDate date with
                    | Some due when reset.EffectiveDate < due -> invalidArg "state" "The latest scheduled reset is missing."
                    | _ -> ()
                reset.AllInRate
            | _ -> invalidArg "terms" "A contractual rate is required."
        let bounded = DirectLendingInterop.ApplyRateBounds(terms.EffectiveRateFloor, terms.EffectiveRateCap, raw)
        if bounded < 0m then invalidArg "terms" "Negative effective loan rates are unsupported."
        bounded

    /// Forward estimate from the as-of balance. Keep the original contractual grid and
    /// project only the remaining part of the first coupon at the current bounded rate.
    [<CompiledName("Project")>]
    let project (terms: DirectLendingTermsDto) (state: LoanServicingStateDto) (asOf: DateOnly) =
        if asOf > terms.MaturityDate then invalidArg "asOf" "Projection is past maturity."
        if state.IsPikToggled || not (isNull (box terms.PikCapitalization)) then
            invalidArg "terms" "A cash projection cannot assume future PIK elections or capitalization."
        let amortizing =
            match terms.AmortizationType with
            | AmortizationType.StraightLine -> true
            | AmortizationType.Bullet | AmortizationType.InterestOnly -> false
            | _ -> invalidArg "terms" "Custom amortization needs an explicit repayment schedule."
        let round = roundAmount terms
        let initial = state.Balances.PrincipalOutstanding
        if initial < 0m || round initial <> initial then invalidArg "state" "Outstanding principal must be nonnegative and currency-aligned."
        let annual = rate terms state asOf
        let issue, maturity = terms.OriginationDate, terms.MaturityDate
        let step = tenor terms
        if terms.InterestOnlyMonths < 0 then invalidArg "terms" "Interest-only months cannot be negative."
        if asOf = maturity then
            [| { Start = asOf; Due = asOf; Basis = initial; Rate = annual; Interest = 0m; Principal = initial; YearFraction = 0m } |]
        else
            let first = indexAt step issue (max issue asOf)
            let last = indexAt step issue (maturity.AddDays(-1))
            if last >= ScheduleSpec.DefaultMaxPeriods then invalidArg "terms" "Loan exceeds the schedule period limit."
            // The first amortizing payment is strictly after the interest-only window.
            let firstPrincipal =
                if not amortizing then last
                else
                    let cutoff = (ScheduleTenor.Months 1).Advance(issue, terms.InterestOnlyMonths)
                    indexAt step issue cutoff |> max first |> min last
            let payments = decimal (last - firstPrincipal + 1)
            let mutable outstanding = initial
            let mutable anchor = step.Advance(issue, first)
            let rows = Array.zeroCreate<LoanPayment> (last - first + 1)
            // Adjacent coupons often have equal or alternating lengths. The divisor and
            // rate are fixed for this projection. Compare exact day-count units (including
            // leap-year weights), not calendar lengths or rounded year fractions.
            let mutable previousUnits = 0m
            let mutable penultimateUnits = 0m
            for index = first to last do
                let offset = index - first
                let partial = index = first && asOf.DayNumber > anchor.DayNumber
                let start = if partial then asOf else anchor
                let due = if index = last then maturity else step.Advance(issue, index + 1)
                let struct (units, divisor) =
                    if partial then interval terms.DayCountBasis anchor start due
                    else dayUnits terms.DayCountBasis start due
                let matchingRow =
                    if offset >= 1 && units = previousUnits then offset - 1
                    elif offset >= 2 && units = penultimateUnits then offset - 2
                    else -1
                let basis = outstanding
                // The first principal payment still earns interest on the opening balance.
                // After that payment only the year fraction can be reused.
                let interest =
                    if matchingRow >= 0 && index <= firstPrincipal then rows[matchingRow].Interest
                    else round (basis * annual * units / divisor)
                let fraction = if matchingRow >= 0 then rows[matchingRow].YearFraction else units / divisor
                if index = last then outstanding <- 0m
                elif index >= firstPrincipal then
                    outstanding <- initial - round (initial * decimal (index - firstPrincipal + 1) / payments)
                rows[offset] <-
                    { Start = start; Due = due; Basis = basis; Rate = annual
                      Interest = interest; Principal = basis - outstanding; YearFraction = fraction }
                penultimateUnits <- previousUnits
                previousUnits <- units
                anchor <- due
            rows

    /// Accumulate unrounded amounts across balance and rate changes. A posting is the
    /// change in rounded cumulative value. Missing days are never synthesized.
    let internal accrue (terms: DirectLendingTermsDto) (state: LoanServicingStateDto) (date: DateOnly) pikShare =
        let annual = rate terms state date
        let round = roundAmount terms
        let struct (start, periodEnd) = currentPeriod terms date
        let finish = date.AddDays 1
        let struct (units, divisor) = interval terms.DayCountBasis start date finish
        let prior =
            if not state.LastAccrualDate.HasValue || state.LastAccrualDate.Value < start then null
            else
                if state.LastAccrualDate.Value >= date then invalidArg "date" "Accrual dates must increase."
                let last = state.AccrualEntries |> Seq.tryFind (fun entry -> entry.AccrualDate = state.LastAccrualDate.Value)
                match last with
                | Some entry -> entry.PeriodTotals
                | None -> invalidArg "state" "Last posted accrual is unavailable."
        if not (isNull prior)
           && (prior.FormulaVersion <> 2 || prior.Currency <> terms.BaseCurrency || prior.Basis <> terms.DayCountBasis
               || prior.PeriodStart <> start || prior.PeriodEnd <> periodEnd) then
            invalidArg "terms" "Accrual period changed while carrying a rounding balance."
        let previous = if isNull prior then AccrualPeriodTotals(2, start, periodEnd, terms.DayCountBasis, terms.BaseCurrency, 0m, 0m, 0m) else prior
        let fee = terms.CommitmentFeeRate.GetValueOrDefault()
        if fee < 0m || state.Balances.PrincipalOutstanding < 0m then
            invalidArg "terms" "Negative commitment fees or outstanding balances are unsupported."
        let gross = previous.InterestNumerator + state.Balances.PrincipalOutstanding * annual * units
        let fees = previous.FeeNumerator + max 0m (state.CurrentCommitment - state.TotalDrawn) * fee * units
        let change prior current = round (current / divisor) - round (prior / divisor)
        let interest = change previous.InterestNumerator gross
        let deferred = previous.DeferredPik + interest * pikShare
        let totals = AccrualPeriodTotals(2, start, periodEnd, terms.DayCountBasis, terms.BaseCurrency, gross, fees, deferred)
        struct (interest, change previous.FeeNumerator fees, round deferred - round previous.DeferredPik, totals)
