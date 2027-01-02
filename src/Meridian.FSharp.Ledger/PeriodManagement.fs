namespace Meridian.FSharp.Ledger

open System

/// Lifecycle status of a ledger accounting period.
type PeriodStatus =
    /// Period is open; postings are accepted and adjustments are free.
    | Open
    /// Period is soft-closed; no new originating entries, but approved adjustments are accepted.
    | SoftClosed
    /// Period is hard-closed; no further postings or adjustments are permitted.
    | HardClosed

/// An accounting period identified by a fiscal year and period number.
[<CLIMutable>]
type AccountingPeriod = {
    PeriodId   : Guid
    FiscalYear : int
    PeriodNo   : int
    Label      : string
    StartDate  : DateOnly
    EndDate    : DateOnly
    Status     : PeriodStatus
    OpenedAt   : DateTimeOffset
    ClosedAt   : DateTimeOffset option
}

/// A recorded close event for one accounting period.
[<CLIMutable>]
type PeriodCloseEvent = {
    EventId      : Guid
    PeriodId     : Guid
    PriorStatus  : PeriodStatus
    NewStatus    : PeriodStatus
    ClosedBy     : string
    Notes        : string
    RecordedAt   : DateTimeOffset
}

/// Result of attempting a period-close operation.
type PeriodCloseResult =
    | CloseAccepted  of event: PeriodCloseEvent
    | AlreadyClosed
    | InvalidTransition of reason: string

/// Result of checking whether a posting date is acceptable in a period.
type PostingCheck =
    | Allowed
    | PeriodNotFound
    | Denied of reason: string

[<RequireQualifiedAccess>]
module PeriodCalendarValidation =

    let private overlaps (left: AccountingPeriod) (right: AccountingPeriod) =
        not (left.EndDate < right.StartDate || right.EndDate < left.StartDate)

    let private isGap (left: AccountingPeriod) (right: AccountingPeriod) =
        right.StartDate.DayNumber - left.EndDate.DayNumber > 1

    let validate (periods: AccountingPeriod list) =
        let ordered =
            periods
            |> List.sortBy (fun period ->
                period.StartDate.DayNumber, period.FiscalYear, period.PeriodNo)

        let invalidDates =
            ordered
            |> List.choose (fun period ->
                if period.StartDate > period.EndDate then
                    Some (sprintf "Period %s has StartDate after EndDate." period.Label)
                else
                    None)

        let duplicateIds =
            ordered
            |> List.map (fun period -> period.PeriodId)
            |> List.countBy id
            |> List.choose (fun (periodId, count) ->
                if count > 1 then
                    Some (sprintf "Duplicate period Id detected: %O" periodId)
                else
                    None)

        let outOfOrderIds =
            ordered
            |> List.choose (fun period ->
                if period.PeriodNo <= 0 then
                    Some (sprintf "Period '%s' has non-positive PeriodNo." period.Label)
                else
                    None)

        let overlapErrors =
            ordered
            |> List.pairwise
            |> List.choose (fun (left, right) ->
                if overlaps left right then
                    Some (sprintf "Period '%s' overlaps '%s'." left.Label right.Label)
                else
                    None)

        let gapErrors =
            ordered
            |> List.pairwise
            |> List.choose (fun (left, right) ->
                if isGap left right then
                    Some (sprintf "Gap between period '%s' and '%s'." left.Label right.Label)
                else
                    None)

        let fiscalConsistencyErrors =
            ordered
            |> List.choose (fun period ->
                if period.EndDate <= period.StartDate then
                    None
                elif ordered |> List.exists (fun other -> other.PeriodId <> period.PeriodId && other.FiscalYear <> period.FiscalYear && overlaps period other) then
                    Some (sprintf "Period '%s' overlaps a different fiscal year period." period.Label)
                else
                    None)

        invalidDates
        |> List.append duplicateIds
        |> List.append outOfOrderIds
        |> List.append overlapErrors
        |> List.append gapErrors
        |> List.append fiscalConsistencyErrors

[<RequireQualifiedAccess>]
module PeriodStatus =

    let asString = function
        | Open       -> "Open"
        | SoftClosed -> "SoftClosed"
        | HardClosed -> "HardClosed"

    let fromString = function
        | "Open"       -> Some Open
        | "SoftClosed" -> Some SoftClosed
        | "HardClosed" -> Some HardClosed
        | _            -> None

    /// Returns true when the period accepts ordinary new originating postings.
    /// Soft-closed and hard-closed periods reject ordinary postings; only approved
    /// adjustment entries are allowed through the soft-close guard (see <c>isAdjustable</c>).
    let isPostable = function
        | Open       -> true
        | SoftClosed -> false
        | HardClosed -> false

    /// Returns true when the period accepts approved adjustment entries.
    /// Hard-closed periods reject all postings, including adjustments.
    let isAdjustable = function
        | Open | SoftClosed -> true
        | HardClosed        -> false

    /// Returns true when the requested close transition is valid.
    let isValidTransition (from: PeriodStatus) (``to``: PeriodStatus) =
        match from, ``to`` with
        | Open, SoftClosed
        | SoftClosed, HardClosed -> true
        | _ -> false

/// Whether an entry may post to a period, or why not.
type PeriodPostingDecision =
    | Allowed = 0
    /// Closing entries post only while the period is soft-closed.
    | ClosingEntryNeedsSoftClose = 1
    /// A soft-closed period takes only closing entries and approved adjustments.
    | SoftClosed = 2
    | AdjustmentNeedsApproval = 3
    | HardClosed = 4
    | UnknownStatus = 5

/// Pure accounting-period rules shared by the ledger posting guard, posting service, loan
/// accounting and period close. Approval evidence, messages and persistence stay with the callers.
[<AbstractClass; Sealed>]
type PeriodRules private () =

    static member internal Decide(status: PeriodStatus, isAdjustment: bool, isClosingEntry: bool, isApproved: bool) =
        match status with
        | Open when isClosingEntry -> PeriodPostingDecision.ClosingEntryNeedsSoftClose
        | Open -> PeriodPostingDecision.Allowed
        | SoftClosed when isClosingEntry -> PeriodPostingDecision.Allowed
        | SoftClosed when not isAdjustment -> PeriodPostingDecision.SoftClosed
        | SoftClosed when not isApproved -> PeriodPostingDecision.AdjustmentNeedsApproval
        | SoftClosed -> PeriodPostingDecision.Allowed
        | HardClosed -> PeriodPostingDecision.HardClosed

    /// The canonical status name for a name in any letter case. Unknown names are returned unchanged.
    static member NormalizeStatus(status: string) =
        [ Open; SoftClosed; HardClosed ]
        |> List.map PeriodStatus.asString
        |> List.tryFind (fun name -> String.Equals(name, status, StringComparison.OrdinalIgnoreCase))
        |> Option.defaultValue status

    /// Decide whether an entry may post. Status names are matched exactly.
    static member DecidePosting(status: string, isAdjustment: bool, isClosingEntry: bool, isApproved: bool) =
        match PeriodStatus.fromString status with
        | Some known -> PeriodRules.Decide(known, isAdjustment, isClosingEntry, isApproved)
        | None -> PeriodPostingDecision.UnknownStatus

    /// A period closes in two steps: open to soft-closed, then soft-closed to hard-closed.
    static member CanClose(status: string, targetStatus: string) =
        match PeriodStatus.fromString status, PeriodStatus.fromString targetStatus with
        | Some from, Some target -> PeriodStatus.isValidTransition from target
        | _ -> false

    /// Only a hard-closed period can be reopened, through governed restatement.
    static member CanReopen(status: string) = PeriodStatus.fromString status = Some HardClosed

[<RequireQualifiedAccess>]
module AccountingPeriod =

    /// Build a calendar-month period label such as "2025-Q1" or "2025-P03".
    let monthlyLabel (fiscalYear: int) (periodNo: int) =
        sprintf "%d-P%02d" fiscalYear periodNo

    /// Build a quarterly period label such as "2025-Q1".
    let quarterlyLabel (fiscalYear: int) (quarter: int) =
        sprintf "%d-Q%d" fiscalYear quarter

    /// Create an open period from the retained identity and opening clock.
    let createWithId periodId (fiscalYear: int) (periodNo: int) (startDate: DateOnly) (endDate: DateOnly) (now: DateTimeOffset) : AccountingPeriod =
        if periodId = Guid.Empty then invalidArg (nameof periodId) "A period requires a retained identity."
        if now = DateTimeOffset.MinValue then invalidArg (nameof now) "A period requires an opening time."
        { PeriodId   = periodId
          FiscalYear = fiscalYear
          PeriodNo   = periodNo
          Label      = monthlyLabel fiscalYear periodNo
          StartDate  = startDate
          EndDate    = endDate
          Status     = Open
          OpenedAt   = now
          ClosedAt   = None }

    let create fiscalYear periodNo startDate endDate now =
        createWithId (Guid.NewGuid()) fiscalYear periodNo startDate endDate now

    /// Returns true when the given date falls inside the period's date range (inclusive).
    let contains (date: DateOnly) (period: AccountingPeriod) =
        date >= period.StartDate && date <= period.EndDate

    /// Returns true when the period can accept ordinary new postings.
    let acceptsPostings (period: AccountingPeriod) =
        PeriodStatus.isPostable period.Status

    /// Returns true when the period can accept approved adjustment entries.
    let acceptsAdjustments (period: AccountingPeriod) =
        PeriodStatus.isAdjustable period.Status

[<RequireQualifiedAccess>]
module PeriodManagement =

    /// Attempt to close a period to the requested next status.
    let closeWithId eventId
            (period: AccountingPeriod)
            (newStatus: PeriodStatus)
            (closedBy: string)
            (notes: string)
            (now: DateTimeOffset)
            : PeriodCloseResult =

        match period.Status with
        | HardClosed -> AlreadyClosed
        | _ when period.PeriodId = Guid.Empty -> InvalidTransition "A close requires a retained period identity."
        | _ when eventId = Guid.Empty -> InvalidTransition "A close requires a retained event identity."
        | _ when now = DateTimeOffset.MinValue || period.OpenedAt = DateTimeOffset.MinValue || now < period.OpenedAt ->
            InvalidTransition "A close requires a recording time at or after the period opened."
        | from when not (PeriodStatus.isValidTransition from newStatus) ->
            InvalidTransition (sprintf "Cannot transition from %s to %s." (PeriodStatus.asString from) (PeriodStatus.asString newStatus))
        | _ ->
            // Normalise null/whitespace notes to empty string so downstream storage is consistent.
            let normalisedNotes = if String.IsNullOrWhiteSpace notes then "" else notes
            let event : PeriodCloseEvent =
                { EventId     = eventId
                  PeriodId    = period.PeriodId
                  PriorStatus = period.Status
                  NewStatus   = newStatus
                  ClosedBy    = closedBy
                  Notes       = normalisedNotes
                  RecordedAt  = now }
            CloseAccepted event

    let close period newStatus closedBy notes now =
        closeWithId (Guid.NewGuid()) period newStatus closedBy notes now

    /// A close event applies exactly once to its own period in the recorded prior state.
    let applyClose (period: AccountingPeriod) (event: PeriodCloseEvent) : AccountingPeriod =
        if event.EventId = Guid.Empty || period.PeriodId = Guid.Empty || event.PeriodId <> period.PeriodId ||
           period.OpenedAt = DateTimeOffset.MinValue || event.RecordedAt < period.OpenedAt || event.PriorStatus <> period.Status ||
           not (PeriodStatus.isValidTransition period.Status event.NewStatus) then
            invalidArg (nameof event) "The close event is inconsistent with the current period."
        { period with
            Status   = event.NewStatus
            ClosedAt = if event.NewStatus = HardClosed then Some event.RecordedAt else period.ClosedAt }

    let validateCloseTransition
            (period: AccountingPeriod)
            (newStatus: PeriodStatus)
            (allPeriods: AccountingPeriod list) =
        match PeriodStatus.isValidTransition period.Status newStatus with
        | false ->
            Error (sprintf "Cannot transition from %s to %s." (PeriodStatus.asString period.Status) (PeriodStatus.asString newStatus))
        | true ->
            let sameFiscal = allPeriods |> List.filter (fun p -> p.FiscalYear = period.FiscalYear)
            let previous =
                sameFiscal
                |> List.filter (fun candidate -> candidate.PeriodNo = period.PeriodNo - 1)
                |> List.tryHead

            let next =
                sameFiscal
                |> List.filter (fun candidate -> candidate.PeriodNo = period.PeriodNo + 1)
                |> List.tryHead

            let openPrior =
                match previous with
                | Some prev when prev.Status = Open || prev.Status = SoftClosed ->
                    Some (sprintf "Cannot close period %s because prior period %s is not hard-closed." period.Label prev.Label)
                | _ -> None

            let hardBeforeSoft =
                if newStatus = HardClosed then
                    match previous with
                    | Some prev when prev.Status <> HardClosed ->
                        Some (sprintf "Cannot hard-close %s before prior period %s is hard-closed." period.Label prev.Label)
                    | _ -> None
                else
                    None

            let blockedByNext =
                match newStatus = SoftClosed, next with
                | true, Some nextPeriod when nextPeriod.Status = HardClosed ->
                    Some (sprintf "Cannot soft-close %s because next period %s is already hard-closed." period.Label nextPeriod.Label)
                | _ -> None

            match openPrior, hardBeforeSoft, blockedByNext with
            | None, None, None -> Ok()
            | _ ->
                let reasons =
                    [ openPrior; hardBeforeSoft; blockedByNext ]
                    |> List.choose id
                Error (String.concat " " reasons)

    /// Check whether a posting at the given date is acceptable.
    /// Pass <c>isAdjustment = true</c> to apply soft-close override rules.
    let checkPostingDate
            (date: DateOnly)
            (isAdjustment: bool)
            (periods: AccountingPeriod list)
            : PostingCheck =

        let matching =
            periods
            |> List.filter (AccountingPeriod.contains date)
            |> List.sortBy (fun p -> p.StartDate.DayNumber)

        match matching with
        | [] -> PeriodNotFound
        | [ period ] ->
            match PeriodRules.Decide(period.Status, isAdjustment, isClosingEntry = false, isApproved = true) with
            | PeriodPostingDecision.Allowed -> Allowed
            | PeriodPostingDecision.HardClosed ->
                Denied (sprintf "Period '%s' is hard-closed; no postings or adjustments are permitted." period.Label)
            | _ ->
                Denied (sprintf "Period '%s' is soft-closed; only approved adjustment entries are accepted." period.Label)
        | _ ->
            Denied "Posting date is ambiguous; multiple ledger periods match this date."

    /// Return all open periods from a list, sorted by start date ascending.
    let openPeriods (periods: AccountingPeriod list) =
        periods
        |> List.filter (fun p -> p.Status = Open)
        |> List.sortBy (fun p -> p.StartDate)

    /// Return the most recent hard-closed period, if any.
    let lastHardClosed (periods: AccountingPeriod list) =
        periods
        |> List.filter (fun p -> p.Status = HardClosed)
        |> List.sortByDescending (fun p -> p.EndDate)
        |> List.tryHead

    /// Rebuild a fiscal calendar with the original January through December identities.
    let generateCalendarMonthPeriodsWithIds (ids: Guid array) (fiscalYear: int) (now: DateTimeOffset) =
        if isNull ids || ids.Length <> 12 || Array.contains Guid.Empty ids || (Array.distinct ids).Length <> 12 then
            invalidArg (nameof ids) "Specify twelve distinct month identities."
        [ for month in 1 .. 12 do
            let startDate = DateOnly(fiscalYear, month, 1)
            let endDate = DateOnly(fiscalYear, month, DateTime.DaysInMonth(fiscalYear,month))
            yield AccountingPeriod.createWithId ids.[month-1] fiscalYear month startDate endDate now ]

    let generateCalendarMonthPeriods fiscalYear now =
        generateCalendarMonthPeriodsWithIds (Array.init 12 (fun _ -> Guid.NewGuid())) fiscalYear now
