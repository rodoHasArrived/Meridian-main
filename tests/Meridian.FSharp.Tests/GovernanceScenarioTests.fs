module Meridian.FSharp.Tests.GovernanceScenarioTests

open System
open Xunit
open Meridian.FSharp.Domain
open Meridian.FSharp.Ledger
open Meridian.FSharp.Trading
open Meridian.FSharp.Operations
open Meridian.FSharp.Pricing.PriceSelection
open Meridian.Contracts.SecurityMaster

let private get = function Ok x -> x | Error e -> failwithf "%A" e
let private at = DateTimeOffset.UnixEpoch
let private start = DateOnly(2026,1,1)
let private loan: LoanScenarios.Terms =
    { AsOf=start; Principal=1000m; Rate=DirectLendingRateType.Floating("Index",100m,Some 0.02m,Some 0.08m)
      MinCollateralCoverage=Some 1.2m; PrepaymentAllowed=true; PrepaymentPenalty=0.02m; CurrencyDecimals=2 }
let private period: LoanScenarios.Period =
    { Due=start.AddYears(1); YearFraction=1m; IndexRate=Some 0.04m; ScheduledPrincipal=100m
      Prepayment=100m; CapitalizeInterest=false; DiscountFactor=0.95m; CollateralValue=Some 900m }
let private path: LoanScenarios.Path =
    { Name="base"; Probability=1m; IndexShockBps=0m; Periods=[|period|]; TerminalRecovery=1m }

[<Fact>]
let ``Probability weighted loan cash flows account for caps prepayment impairment and collateral`` () =
    let loss = { path with Name="loss"; Probability=0.25m; IndexShockBps=500m; TerminalRecovery=0.5m }
    let paths = [|loss;{path with Probability=0.75m}|]
    let review = LoanScenarios.evaluate loan paths |> get
    Assert.True((review = (LoanScenarios.evaluate loan (Array.rev paths) |> get)))
    let first = review.Scenarios.[0].Payments.[0]
    Assert.Equal(50m,first.Interest)
    Assert.Equal(2m,first.Penalty)
    Assert.Equal(800m,first.Closing)
    Assert.True(first.CoverageBreach)
    Assert.Equal(80m,review.Scenarios.[1].Payments.[0].Interest)
    Assert.Equal(100m,review.ExpectedPrincipalLoss)
    Assert.Equal(0.95m * (0.75m * 1052m + 0.25m * 682m),review.ExpectedPresentValue)
    Assert.Equal(1000m-review.ExpectedPresentValue,review.ImpairmentEstimate)
    Assert.True(LoanScenarios.evaluate loan [|loss|] |> Result.isError)
    Assert.True(LoanScenarios.evaluate {loan with PrepaymentAllowed=false} [|path|] |> Result.isError)
    for invalid in [ {period with IndexRate=None}; {period with ScheduledPrincipal=999m}
                     {period with CollateralValue=None}; {period with Due=start} ] do
        Assert.True(LoanScenarios.evaluate loan [|{path with Periods=[|invalid|]}|] |> Result.isError)

[<Fact>]
let ``Loan principal and each repayment component must fit the currency precision`` () =
    let evaluate terms payment = LoanScenarios.evaluate terms [|{ path with Periods=[|payment|] }|]
    // Full recovery rounded to 800.01 would imply a negative loss on 800.009 outstanding.
    match evaluate { loan with Principal=1000.009m } period with
    | Error LoanScenarios.InvalidTerms -> ()
    | other -> failwithf "%A" other
    // Even if the total is exact, the prepayment amount determines its own penalty.
    let split = {period with ScheduledPrincipal=99.999m; Prepayment=100.001m}
    match evaluate loan split with
    | Error (LoanScenarios.InvalidPeriod(name,due)) ->
        Assert.Equal(path.Name,name)
        Assert.Equal(period.Due,due)
    | other -> failwithf "%A" other
    let threeDecimals = {loan with Principal=1000.009m; CurrencyDecimals=3}
    Assert.Equal(0m, (evaluate threeDecimals split |> get).ExpectedPrincipalLoss)

[<Fact>]
let ``Principal roll forward reconciles under generated amortizations and PIK`` () =
    let property (n:byte) (pik:bool) =
        let payment = { period with ScheduledPrincipal=decimal n; CapitalizeInterest=pik }
        let projection = LoanScenarios.evaluate loan [|{path with Periods=[|payment|]}|] |> get
        let line = projection.Scenarios.[0].Payments.[0]
        line.Opening + line.Capitalized - line.PrincipalPaid = line.Closing &&
        line.Cash + line.Capitalized = line.Interest + line.PrincipalPaid + line.Penalty
    FsCheck.Check.One(FsCheck.Config.QuickThrowOnFailure.WithMaxTest(250),property)

[<Fact>]
let ``Grouped matching consumes each leg once and never crosses account or currency`` () =
    let security = Guid.NewGuid()
    let leg n : ReconciliationRules.GroupLeg =
        { LegId=Guid.NewGuid(); SecurityId=security; Account="a"; SettlementReference="r"
          Currency="USD"; SettledAt=at; Amount=n }
    let expected = [|leg 45m;leg 55m|]
    let actual = [|leg 70m;leg 30m|]
    let review = ReconciliationRules.reviewGroups 0.01m (TimeSpan.FromDays 1.)
    let rows = review expected actual
    Assert.Equal("Exact",rows.[0].Reason)
    Assert.Equal(1m,rows.[0].Confidence)
    Assert.True((rows = review (Array.rev expected) (Array.rev actual)))
    let separated = review expected [|{actual.[0] with Currency="CAD"};{actual.[1] with Account="b"}|]
    Assert.Equal(3,separated.Length)
    Assert.True(separated |> Array.forall (fun r -> r.Confidence=0m))
    Assert.Throws<ArgumentException>(fun () -> review expected expected |> ignore) |> ignore
    let residual = review expected [|leg 99.99m|] |> Array.exactlyOne
    Assert.Equal("ReviewResidual",residual.Recommendation)

[<Fact>]
let ``Zero expected cash never matches a nonzero receipt and replay retains break identity`` () =
    let id,flow,breakId = Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid()
    let projected: ProjectedCashEvent =
        { FlowId=flow; SecurityId=SecurityId id; EventKind=CouponPayment; ExpectedAmount=0m
          ExpectedCurrency="USD"; DueDate=at; RecordDate=None; PayableDate=None; SourceSystem="fixture"
          Notes=None; IsPrincipalFlow=false; IsIncomeFlow=true }
    let actual: Meridian.FSharp.Domain.ActualCashEvent =
        { FlowId=flow; SecurityId=SecurityId id; Amount=1m; Currency="USD"; PostedAt=at; SourceSystem="fixture"; Notes=None }
    let replay () =
        CashFlowRules.classifyAllWithIds (Map.ofList [(id,flow),breakId]) MatchToleranceDefaults.strict [projected]
            (Map.ofList [(id,flow),actual])
    Assert.Equal(breakId,(replay()).Head.BreakId)
    Assert.Equal("UnplannedCash",(replay()).Head.ClassificationLabel)
    Assert.Equal(1m,(replay()).Head.BreakAmount)
    let matching = Map.ofList [(id,flow),{actual with Amount=0m}]
    Assert.Empty(CashFlowRules.classifyAllWithIds Map.empty MatchToleranceDefaults.strict [projected] matching)
    Assert.True((replay() = replay()))
    let wrong = { actual with FlowId=Guid.NewGuid(); Amount=0m }
    let mismatched = Map.ofList [(id,flow),wrong]
    let invalid = CashFlowRules.classifyAllWithIds (Map.ofList [(id,flow),breakId]) MatchToleranceDefaults.strict [projected] mismatched
    Assert.Equal("ClassificationGap",invalid.Head.ClassificationLabel)
    match CashFlowRules.classifyState MatchToleranceDefaults.strict projected wrong with
    | CashFlowState.Broken (_,ClassificationGap _) -> ()
    | _ -> failwith "A receipt cannot settle an unrelated flow"
    Assert.Throws<ArgumentException>(fun () ->
        CashFlowRules.classifyStates MatchToleranceDefaults.strict [projected;projected] matching |> ignore) |> ignore
    let candidate: MatchCandidate =
        { CandidateId=flow; SecurityId=id; ExpectedAmount=0m; ActualAmount=1m; ExpectedCurrency="USD"
          ActualCurrency="USD"; ExpectedDate=at; ActualDate=at; Notes="" }
    match ReconciliationRules.apply MatchingRule.strict candidate with
    | NoMatch (AmountBreak _) -> ()
    | _ -> failwith "Unexpected cash must produce a break"

[<Fact>]
let ``Promotion requires evidence and rollback requires a stopped strategy and approved baseline`` () =
    let evidence: PromotionReadiness.ReleaseEvidence =
        { Candidate="v2"; Baseline="v1"; RollbackTarget="v1"; EvaluationId=Guid.NewGuid()
          BaselineLoss=10m; CandidateLoss=11m; MaxRegression=1m; PassedReplay=true; GovernanceApproved=true }
    Assert.Equal(PromotionReadiness.Ready evidence.EvaluationId,PromotionReadiness.assessRelease evidence)
    let denied = {evidence with CandidateLoss=12m; GovernanceApproved=false; PassedReplay=false}
    match PromotionReadiness.assessRelease denied with
    | PromotionReadiness.Blocked reasons -> Assert.Equal(3,reasons.Length)
    | _ -> failwith "An unapproved regression passed"
    let check state version = PromotionReadiness.canRollback state "v2" version true evidence
    Assert.True(check StrategyLifecycleState.Stopped "v1")
    Assert.False(check StrategyLifecycleState.Stopped "v0")
    Assert.False(check StrategyLifecycleState.Running "v1")

[<Fact>]
let ``Provider symbol quality counts a conflict only once per evaluation`` () =
    let issue code = PriceSourceEvidenceDto("source",null,code,Nullable(),false)
    let read rows = PriceSelectionEvidenceDto(1,"RequiresReview","Low",1m,Nullable(),0,rows)
    let evidence =
        [read [|issue "Stale"|]; read [|issue "ConflictingObservations";issue "ConflictingObservations"|]
         read [|issue "Selected"|]; read [|issue "Missing"|]]
    let result = QuoteHealth.summarize "ABC" "SOURCE" 0.75m evidence |> Option.get
    Assert.Equal(4,result.Evaluations)
    Assert.Equal(0.75m,result.FailureFraction)
    Assert.True(result.Degraded)
    Assert.True((QuoteHealth.summarize "ABC" "other" 0.75m evidence).IsNone)
