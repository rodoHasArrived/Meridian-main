namespace Meridian.FSharp.Domain

open System

/// A single identified break between a projected and an actual cash event
[<CLIMutable>]
type CashFlowBreak = {
    BreakId            : Guid
    SecurityId         : Guid
    FlowId             : Guid
    EventKind          : string
    ClassificationLabel: string
    SeverityLabel      : string
    BreakAmount        : decimal
    Currency           : string
    AsOf               : DateTimeOffset
    Notes              : string option
}

[<RequireQualifiedAccess>]
module MatchToleranceDefaults =

    let ``default`` : MatchTolerance = {
        AmountTolerancePct   = 0.01m
        TimingToleranceDays  = 2
        RequireCurrencyExact = true
    }

    let strict : MatchTolerance = {
        AmountTolerancePct   = 0m
        TimingToleranceDays  = 0
        RequireCurrencyExact = true
    }

[<RequireQualifiedAccess>]
module BreakSeverityInfo =

    let asString = function
        | Critical -> "Critical"
        | High     -> "High"
        | Medium   -> "Medium"
        | Low      -> "Low"
        | Info     -> "Info"

    /// Derive severity from the break classification and the projected nominal amount.
    let ofClassification (nominalAmount: decimal) = function
        | CurrencyMismatch _                                                    -> Critical
        | UnplannedCash _                                                       -> High
        | AmountMismatch(_, _, pct) when abs pct > 0.05m                        -> Critical
        | AmountMismatch(_, _, pct) when abs pct > 0.01m                        -> High
        | AmountMismatch _                                                       -> Medium
        | TimingMismatch(_, _, days) when days > 30                              -> High
        | TimingMismatch(_, _, days) when days > 5                               -> Medium
        | TimingMismatch _                                                       -> Low
        | MissingActual when abs nominalAmount > 10_000m                         -> High
        | MissingActual                                                          -> Medium
        | ClassificationGap _                                                    -> High
        | OtherBreak _                                                           -> Medium

[<RequireQualifiedAccess>]
module BreakClassificationInfo =

    let asString = function
        | UnplannedCash _     -> "UnplannedCash"
        | AmountMismatch _    -> "AmountMismatch"
        | CurrencyMismatch _  -> "CurrencyMismatch"
        | TimingMismatch _    -> "TimingMismatch"
        | MissingActual       -> "MissingActual"
        | ClassificationGap _ -> "ClassificationGap"
        | OtherBreak _        -> "OtherBreak"

[<RequireQualifiedAccess>]
module CashFlowRules =

    /// Attempt to match a projected cash event against the actual outcome values.
    /// Returns <c>None</c> when within tolerance (matched), or <c>Some(BreakClassification)</c> on break.
    let applyTolerance
            (tolerance: MatchTolerance)
            (projected: ProjectedCashEvent)
            (actualAmount: decimal)
            (actualCurrency: string)
            (actualDate: DateTimeOffset) : BreakClassification option =

        if tolerance.RequireCurrencyExact
           && not (String.Equals(projected.ExpectedCurrency, actualCurrency, StringComparison.OrdinalIgnoreCase)) then
            Some (CurrencyMismatch(projected.ExpectedCurrency, actualCurrency))
        elif projected.ExpectedAmount = 0m && actualAmount <> 0m then
            // Relative variance from zero is undefined, and cannot be within a percentage band.
            Some (UnplannedCash actualAmount)
        else
            let daysLate = int (actualDate - projected.DueDate).TotalDays
            let timingOk = abs daysLate <= tolerance.TimingToleranceDays

            let variancePct =
                if projected.ExpectedAmount <> 0m then
                    abs ((actualAmount - projected.ExpectedAmount) / projected.ExpectedAmount)
                else 0m

            let amountOk = variancePct <= tolerance.AmountTolerancePct

            match timingOk, amountOk with
            | true, true  -> None
            | false, _    -> Some (TimingMismatch(projected.DueDate, actualDate, abs daysLate))
            | true, false -> Some (AmountMismatch(projected.ExpectedAmount, actualAmount, variancePct))

    /// Build a <see cref="CashFlowBreak"/> record from a classified break.
    let buildBreakWithId (breakId: Guid)
            (securityIdRaw: Guid)
            (projected: ProjectedCashEvent)
            (classification: BreakClassification) : CashFlowBreak =

        if breakId = Guid.Empty then invalidArg (nameof breakId) "A break needs a retained identity."
        let sev = BreakSeverityInfo.ofClassification projected.ExpectedAmount classification
        {
            BreakId             = breakId
            SecurityId          = securityIdRaw
            FlowId              = projected.FlowId
            EventKind           = CashFlowEventKind.label projected.EventKind
            ClassificationLabel = BreakClassificationInfo.asString classification
            SeverityLabel       = BreakSeverityInfo.asString sev
            BreakAmount         = match classification with UnplannedCash actual -> actual | _ -> projected.ExpectedAmount
            Currency            = projected.ExpectedCurrency
            AsOf                = projected.DueDate
            Notes               = projected.Notes
        }

    let buildBreak securityId projected classification =
        buildBreakWithId (Guid.NewGuid()) securityId projected classification

    let private compareEvent tolerance (projected: ProjectedCashEvent) (actual: ActualCashEvent) =
        if actual.SecurityId <> projected.SecurityId || actual.FlowId <> projected.FlowId then
            Some (ClassificationGap "Receipt identity differs from the projected cash event.")
        else applyTolerance tolerance projected actual.Amount actual.Currency actual.PostedAt

    // A single receipt cannot settle two projections with the same composite key.
    let private validatePopulation (events: ProjectedCashEvent list) =
        let keys = Collections.Generic.HashSet<SecurityId * Guid>()
        for event in events do
            if not (keys.Add((event.SecurityId,event.FlowId))) then
                invalidArg (nameof events) "Duplicate projected cash event."

    /// Evaluate a projected event against a single actual, yielding a strongly-typed state.
    let classifyState
            (tolerance: MatchTolerance)
            (projected: ProjectedCashEvent)
            (actual: ActualCashEvent) : CashFlowState =

        match compareEvent tolerance projected actual with
        | None -> CashFlowState.Settled(projected, actual)
        | Some classification -> CashFlowState.Broken(projected, classification)

    /// Evaluate a list of projected events against supplied actuals, returning all breaks.
    /// <paramref name="actuals"/> is a map from (securityId, flowId) to <see cref="ActualCashEvent"/>.
    let private classifyUsing (identity: Guid * Guid -> Guid)
            (tolerance: MatchTolerance)
            (events: ProjectedCashEvent list)
            (actuals: Map<Guid * Guid, ActualCashEvent>) : CashFlowBreak list =

        validatePopulation events
        let used = Collections.Generic.HashSet<Guid>()
        events
        |> List.choose (fun projected ->
            let (SecurityId sid) = projected.SecurityId
            let key = sid,projected.FlowId
            let reason =
                match Map.tryFind key actuals with
                | None -> Some MissingActual
                | Some actual -> compareEvent tolerance projected actual
            reason |> Option.map (fun classification ->
                let id = identity key
                if not (used.Add id) then invalidArg "breakIds" "Duplicate break identity."
                buildBreakWithId id sid projected classification))

    let classifyAllWithIds (breakIds: Map<Guid * Guid,Guid>) tolerance events actuals =
        let resolve key =
            breakIds |> Map.tryFind key |> Option.defaultWith (fun () -> invalidArg "breakIds" "Missing break identity.")
        classifyUsing resolve tolerance events actuals

    /// Evaluate a list of projected events and return their state machine representation.
    let classifyStates
            (tolerance: MatchTolerance)
            (events: ProjectedCashEvent list)
            (actuals: Map<Guid * Guid, ActualCashEvent>) : CashFlowState list =

        validatePopulation events
        events
        |> List.map (fun projected ->
            let (SecurityId sid) = projected.SecurityId
            match actuals |> Map.tryFind (sid, projected.FlowId) with
            | Some actual -> classifyState tolerance projected actual
            | None -> CashFlowState.Broken(projected, MissingActual))

    let classifyAll tolerance (events: ProjectedCashEvent list) actuals =
        classifyUsing (fun _ -> Guid.NewGuid()) tolerance events actuals
