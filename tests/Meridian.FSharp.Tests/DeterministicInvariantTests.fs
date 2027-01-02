module Meridian.FSharp.Tests.DeterministicInvariantTests

open System
open Xunit
open FsCheck
open FsUnit.Xunit
open Meridian.FSharp.Ledger
open Meridian.FSharp.Domain
open Meridian.FSharp.Operations

let private config = Config.QuickThrowOnFailure.WithMaxTest(128)

let private date = DateOnly(2026, 1, 1)
let private asOf = DateTimeOffset.Parse("2026-01-01T00:00:00Z")

let private mkCandidate expected actual =
    {
        CandidateId = Guid.NewGuid()
        SecurityId = Guid.NewGuid()
        ExpectedAmount = expected
        ActualAmount = actual
        ExpectedCurrency = "USD"
        ActualCurrency = "USD"
        ExpectedDate = asOf
        ActualDate = asOf
        Notes = ""
    }

let private mkProjectedFlow amount ccy dueDate =
    {
        FlowId = Guid.NewGuid()
        SecurityId = SecurityId(Guid.NewGuid())
        EventKind = CouponPayment
        ExpectedAmount = amount
        ExpectedCurrency = ccy
        DueDate = dueDate
        RecordDate = None
        PayableDate = None
        SourceSystem = "test"
        Notes = None
        IsPrincipalFlow = false
        IsIncomeFlow = true
    }

[<Fact>]
let ``Deterministic accounting calendar validates contiguous monthly periods`` () =
    let periods = PeriodManagement.generateCalendarMonthPeriods 2026 asOf
    PeriodCalendarValidation.validate periods |> should be Empty

[<Fact>]
let ``Deterministic accounting posting fails when date matches multiple periods`` () =
    let first =
        {
            PeriodId = Guid.NewGuid()
            FiscalYear = 2026
            PeriodNo = 1
            Label = "2026-P01"
            StartDate = DateOnly(2026, 1, 1)
            EndDate = DateOnly(2026, 1, 31)
            Status = Open
            OpenedAt = asOf
            ClosedAt = None
        }
    let second =
        {
            PeriodId = Guid.NewGuid()
            FiscalYear = 2026
            PeriodNo = 2
            Label = "2026-P02"
            StartDate = DateOnly(2026, 1, 15)
            EndDate = DateOnly(2026, 2, 14)
            Status = Open
            OpenedAt = asOf
            ClosedAt = None
        }
    let result = PeriodManagement.checkPostingDate (DateOnly(2026, 1, 20)) false [ first; second ]
    result |> should equal (Denied "Posting date is ambiguous; multiple ledger periods match this date.")

[<Fact>]
let ``Deterministic accounting close guard blocks hard close before prior period hard-close`` () =
    let first =
        {
            PeriodId = Guid.NewGuid()
            FiscalYear = 2026
            PeriodNo = 1
            Label = "2026-P01"
            StartDate = DateOnly(2026, 1, 1)
            EndDate = DateOnly(2026, 1, 31)
            Status = Open
            OpenedAt = asOf
            ClosedAt = None
        }
    let second =
        {
            PeriodId = Guid.NewGuid()
            FiscalYear = 2026
            PeriodNo = 2
            Label = "2026-P02"
            StartDate = DateOnly(2026, 2, 1)
            EndDate = DateOnly(2026, 2, 28)
            Status = SoftClosed
            OpenedAt = asOf
            ClosedAt = None
        }
    match PeriodManagement.validateCloseTransition second HardClosed [ first; second ] with
    | Error message ->
        message |> should equal "Cannot close period 2026-P02 because prior period 2026-P01 is not hard-closed. Cannot hard-close 2026-P02 before prior period 2026-P01 is hard-closed."
    | Ok () ->
        failwith "Expected hard close to be blocked until the prior period is hard-closed."

[<Fact>]
let ``Deterministic reconciliation materiality thresholds are consistent for candidate profiles`` () =
    let p = MatchingThresholdProfile.conservative
    let baseCase = mkCandidate 1000m 1020m
    let highVariance = mkCandidate 1000m 1500m
    ReconciliationRules.isMaterialAmountMatch baseCase.ExpectedAmount baseCase.ActualAmount p |> should equal true
    ReconciliationRules.isMaterialAmountMatch highVariance.ExpectedAmount highVariance.ActualAmount p |> should equal true

[<Fact>]
let ``ReconciliationRules classifyBreaks keeps non-matches deterministic`` () =
    let rule = MatchingRule.strict
    let candidate = mkCandidate 1000m 1005m
    let breaks = ReconciliationRules.classifyBreaks (Guid.NewGuid()) rule [ candidate ]
    breaks.Length |> should equal 1
    breaks[0].Classification |> should equal "AmountBreak"

[<Fact>]
let ``ReconciliationRules materiality-adjusted classification emits materiality marker`` () =
    let profile = MatchingThresholdProfile.conservative
    let candidate = mkCandidate 10000m 12000m
    let breaks = ReconciliationRules.materialityAdjustedClassifyBreaks profile (Guid.NewGuid()) MatchingRule.strict [ candidate ]
    breaks.Length |> should equal 1
    breaks[0] |> snd |> should equal true

[<Fact>]
let ``Security term validation blocks incomplete private-asset modules`` () =
    let definition =
        {
            SecurityId = SecurityId(Guid.NewGuid())
            Classification = {
                AssetClass = AssetClass.PrivateCredit
                Family = Some AssetFamily.PrivateLoan
                SubType = SecuritySubType.DirectLoan
                TypeName = "Direct private credit note"
                IssuerType = None
                RiskCountry = None
                Taxonomy = None
            }
            Common = {
                DisplayName = "Private Book"
                Currency = "USD"
                CountryOfRisk = None
                IssuerName = None
                Exchange = None
                LotSize = None
                TickSize = None
                RoundLotSize = None
                PrimaryListingMic = None
                CountryOfIncorporation = None
                SettlementCycleDays = None
                HolidayCalendarId = None
            }
            Terms = SecurityTermModules.empty
            Identifiers = []
            Status = SecurityStatus.Active
            Version = 1L
            EffectiveFrom = asOf
            EffectiveTo = None
            Provenance = { SourceSystem = "unit-test"; SourceRecordId = Some "src"; AsOf = asOf; UpdatedBy = "builder"; Reason = Some "unit" }
        }

    let result = SecurityTermValidation.validate definition
    result.IsValid |> should equal false
    result.Errors.Length |> should equal 4

[<Fact>]
let ``Cash-flow settled invariant under exact matches`` () =
    let property (amount: int) (days: int) =
        let expected = decimal amount + 1m
        let due = asOf.AddDays(float (abs days % 30))
        let projected = mkProjectedFlow expected "USD" due
        let actual =
            {
                FlowId = projected.FlowId
                SecurityId = projected.SecurityId
                Amount = expected
                Currency = "USD"
                PostedAt = due
                SourceSystem = "test"
                Notes = None
            }

        let securityId = let (SecurityId value) = projected.SecurityId in value
        let states = CashFlowRules.classifyStates MatchToleranceDefaults.strict [ projected ] (Map.ofList [ (securityId, projected.FlowId), actual ])
        states |> List.exactlyOne |> function
            | Settled (_, _) -> true
            | _ -> false

    Check.One(config, property)

[<Fact>]
let ``Replay preserves reconciliation identities timestamps and canonical reasons`` () =
    let run = Guid.NewGuid()
    let candidate = mkCandidate 100m 150m
    let id = Guid.NewGuid()
    let ids = Map.ofList [candidate.CandidateId,id]
    let replay () = ReconciliationRules.classifyBreaksAt asOf ids run MatchingRule.strict [candidate]
    let first = replay()
    Assert.True((first = replay()))
    Assert.Equal(id, first.Head.BreakId)
    Assert.Equal(asOf, first.Head.CreatedAt)
    let material = ReconciliationRules.materialityAdjustedClassifyBreaksAt asOf ids MatchingThresholdProfile.conservative run MatchingRule.strict [candidate]
    Assert.Equal(id, (fst material.Head).BreakId)

[<Fact>]
let ``Retained calendar and close identities replay exactly and reject duplicate or unrelated closes`` () =
    let ids = [| for i in 1..12 -> Guid(i,0s,0s,Array.zeroCreate 8) |]
    let calendar year = PeriodManagement.generateCalendarMonthPeriodsWithIds ids year asOf
    Assert.Equal<AccountingPeriod list>(calendar 2024,calendar 2024)
    let periods = calendar 2024
    Assert.Equal(DateOnly(2024,2,29),periods.[1].EndDate)
    Assert.Equal(DateOnly.MaxValue,(calendar 9999).[11].EndDate)
    Assert.Empty(PeriodCalendarValidation.validate (calendar 9999))
    let eventId = Guid.Parse "88c7afc5-de15-4b8a-a09f-011c5461f35a"
    let replay () = PeriodManagement.closeWithId eventId periods.Head SoftClosed "operator" "" asOf
    Assert.Equal(replay (),replay ())
    match replay () with
    | CloseAccepted event ->
        Assert.Equal(eventId,event.EventId)
        let updated = PeriodManagement.applyClose periods.Head event
        Assert.Equal(SoftClosed,updated.Status)
        for invalid in [updated;periods.[1]] do
            Assert.Throws<ArgumentException>(fun () -> PeriodManagement.applyClose invalid event |> ignore) |> ignore
    | _ -> failwith "Valid replay failed"
    Assert.Throws<ArgumentException>(fun () ->
        PeriodManagement.generateCalendarMonthPeriodsWithIds (Array.create 12 ids.[0]) 2024 asOf |> ignore) |> ignore

[<Fact>]
let ``Break replay rejects ambiguous candidates and incomplete recording context on both classification paths`` () =
    let id i = Guid(i, 0s, 0s, Array.zeroCreate 8)
    let candidate = { mkCandidate 10m 11m with CandidateId = id 1; SecurityId = id 2 }
    let matched = { candidate with ActualAmount = 10m }
    let ids = Map.ofList [id 1, id 3]
    let reject time run map candidates =
        Assert.Throws<ArgumentException>(fun () ->
            ReconciliationRules.classifyBreaksAt time map run MatchingRule.strict candidates |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () ->
            ReconciliationRules.materialityAdjustedClassifyBreaksAt time map MatchingThresholdProfile.conservative
                run MatchingRule.strict candidates |> ignore) |> ignore
    reject DateTimeOffset.MinValue (id 4) ids [candidate]
    reject asOf Guid.Empty ids [candidate]
    reject asOf (id 4) ids [candidate; matched]
    reject asOf (id 4) Map.empty [{ matched with CandidateId = Guid.Empty }]
    reject asOf (id 4) Map.empty [candidate]
    reject asOf (id 4) (ids.Add(id 5,id 3)) [candidate; { candidate with CandidateId = id 5 }]
    Assert.Empty(ReconciliationRules.classifyBreaksAt asOf Map.empty (id 4) MatchingRule.strict [matched])

[<Fact>]
let ``Candidate permutations keep retained break identities and times without assigning IDs to matches`` () =
    let id i = Guid(i, 0s, 0s, Array.zeroCreate 8)
    let property (deltas: int16 list) =
        let rows =
            deltas |> List.mapi (fun i delta ->
                { mkCandidate 25m (25m + decimal delta) with CandidateId = id (i+10); SecurityId = id 1 })
        let ids =
            rows |> List.mapi (fun i row -> row.CandidateId,id (-1-i)) |> Map.ofList
        let replay input =
            ReconciliationRules.classifyBreaksAt asOf ids (id 2) MatchingRule.strict input |> List.sortBy _.FlowId
        let result = replay rows
        result = replay (List.rev rows) &&
        result.Length = (deltas |> List.filter ((<>) 0s) |> List.length) &&
        result |> List.forall (fun item -> item.CreatedAt = asOf && item.BreakId = ids.[item.FlowId])
    Check.One(config, property)

[<Fact>]
let ``Ledger interop can replay a calendar and a close using retained ids`` () =
    let id i = Guid(i, 0s, 0s, Array.zeroCreate 8)
    let ids = Array.init 12 (fun i -> id (i+1))
    let calendar () = LedgerInterop.GenerateCalendarMonthPeriodsWithIds(2026, asOf, ids)
    Assert.Equal<AccountingPeriodDto array>(calendar(), calendar())
    let close eventId = LedgerInterop.TryClosePeriodWithId((calendar()).[0], "SoftClosed", "operator", "month-end", asOf, eventId)
    let accepted, error = close (id 13)
    Assert.Null(error)
    Assert.Equal(id 13, accepted.EventId)
    Assert.Equal(id 1, accepted.PeriodId)
    Assert.Equal(asOf, accepted.RecordedAt)
    Assert.Equal(accepted, fst (close (id 13)))
    let refused, reason = close Guid.Empty
    Assert.Null(box refused)
    Assert.Contains("identity", reason)

[<Fact>]
let ``Period replay requires a known opening time and a valid ordered close`` () =
    let id i = Guid(i, 0s, 0s, Array.zeroCreate 8)
    let ids = Array.init 12 (fun i -> id (i+1))
    Assert.Throws<ArgumentException>(fun () ->
        LedgerInterop.GenerateCalendarMonthPeriodsWithIds(2026, DateTimeOffset.MinValue, ids) |> ignore) |> ignore
    let month = (LedgerInterop.GenerateCalendarMonthPeriodsWithIds(2026, asOf, ids)).[0]
    for period, time in [ { month with PeriodId = Guid.Empty }, asOf
                          { month with OpenedAt = DateTimeOffset.MinValue }, asOf
                          month, DateTimeOffset.MinValue
                          month, asOf.AddTicks -1L ] do
        let result, reason = LedgerInterop.TryClosePeriodWithId(period, "SoftClosed", "reviewer", "", time, id 13)
        Assert.Null(box result)
        Assert.False(String.IsNullOrWhiteSpace reason)
    let period = (PeriodManagement.generateCalendarMonthPeriodsWithIds ids 2026 asOf).Head
    match PeriodManagement.closeWithId (id 13) period SoftClosed "reviewer" "" asOf with
    | CloseAccepted event ->
        let backdated = { event with RecordedAt = asOf.AddTicks -1L }
        Assert.Throws<ArgumentException>(fun () -> PeriodManagement.applyClose period backdated |> ignore) |> ignore
    | other -> failwithf "Expected a close, got %A" other
