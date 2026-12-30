module Meridian.FSharp.Tests.PromotionPolicyTests

open Xunit
open FsUnit.Xunit
open Meridian.FSharp.Interop
open Meridian.FSharp.Promotion.PromotionPolicy

let private livePolicyInput hasOverride =
    {
        IsRunCompleted = true
        HasMetrics = true
        SharpeRatio = 1.4
        MaxDrawdownPercent = 0.08m
        TotalReturn = 0.18m
        MinSharpeRatio = 0.5
        MaxAllowedDrawdownPercent = 0.25m
        MinTotalReturn = 0.0m
        IsLiveTarget = true
        HasCompleteTrustEvidence = true
        HasFreshTrustEvidence = true
        IsLiveExecutionEnabled = true
        IsCircuitBreakerOpen = false
        HasConflictingOverride = false
        HasActiveLivePromotionOverride = hasOverride
        RequiredManualOverrideKind = "AllowLivePromotion"
        RequireWalkForwardEvidence = true
        HasWalkForwardEvidence = true
        OutOfSampleSharpeRatio = 1.0
        WalkForwardDegradationRatio = 0.8
        MinOutOfSampleSharpe = 0.0
        MinWalkForwardDegradationRatio = 0.5
        OutOfSampleMaxDrawdownPercent = 0.10m
        MaxOutOfSampleDrawdownPercent = 0.25m
    }

[<Fact>]
let ``Live promotion policy rejects excessive out-of-sample drawdown`` () =
    let input = { livePolicyInput true with OutOfSampleMaxDrawdownPercent = 0.40m }
    let decision = PromotionInterop.EvaluatePromotionPolicy(input)

    decision.Eligible |> should equal false
    decision.Outcome |> should equal "requires_human_review"

    decision.Reasons
    |> Array.exists (fun reason -> reason.Contains("Out-of-sample max drawdown"))
    |> should equal true

[<Fact>]
let ``Live promotion policy requires walk-forward evidence when none is recorded`` () =
    let input = { livePolicyInput true with HasWalkForwardEvidence = false }
    let decision = PromotionInterop.EvaluatePromotionPolicy(input)

    decision.Eligible |> should equal false
    decision.Outcome |> should equal "requires_human_review"
    decision.Reasons |> should contain "No walk-forward/out-of-sample evidence is recorded for this run."

[<Fact>]
let ``Live promotion policy rejects weak out-of-sample sharpe`` () =
    let input =
        { livePolicyInput true with
            OutOfSampleSharpeRatio = -0.3
            MinOutOfSampleSharpe = 0.0 }
    let decision = PromotionInterop.EvaluatePromotionPolicy(input)

    decision.Eligible |> should equal false
    decision.Outcome |> should equal "requires_human_review"

[<Fact>]
let ``Live promotion policy rejects excessive walk-forward degradation`` () =
    let input = { livePolicyInput true with WalkForwardDegradationRatio = 0.2 }
    let decision = PromotionInterop.EvaluatePromotionPolicy(input)

    decision.Eligible |> should equal false
    decision.Outcome |> should equal "requires_human_review"

[<Fact>]
let ``Promotion policy skips walk-forward gates when evidence is not required and absent`` () =
    let input =
        { livePolicyInput true with
            RequireWalkForwardEvidence = false
            HasWalkForwardEvidence = false }
    let decision = PromotionInterop.EvaluatePromotionPolicy(input)

    decision.Eligible |> should equal true

[<Fact>]
let ``Live promotion policy requires manual override when override is missing`` () =
    let decision = PromotionInterop.EvaluatePromotionPolicy(livePolicyInput false)

    decision.Eligible |> should equal false
    decision.Outcome |> should equal "requires_manual_override"
    decision.RequiredManualOverrideKind |> should equal "AllowLivePromotion"
    decision.Reasons |> should contain "Paper -> Live promotion requires an active AllowLivePromotion manual override."

[<Fact>]
let ``Live promotion policy approves when override is active`` () =
    let decision = PromotionInterop.EvaluatePromotionPolicy(livePolicyInput true)

    decision.Eligible |> should equal true
    decision.Outcome |> should equal "approved"
    decision.Reasons.Length |> should equal 0

[<Fact>]
let ``Live promotion policy blocks stale trust evidence independently`` () =
    let input = { livePolicyInput true with HasFreshTrustEvidence = false }
    let decision = PromotionInterop.EvaluatePromotionPolicy(input)

    decision.Eligible |> should equal false
    decision.Outcome |> should equal "blocked"
    decision.Reasons |> should equal [| "Provider trust evidence is stale." |]

[<Fact>]
let ``Live promotion policy blocks incomplete trust evidence independently`` () =
    let input = { livePolicyInput true with HasCompleteTrustEvidence = false }
    let decision = PromotionInterop.EvaluatePromotionPolicy(input)

    decision.Eligible |> should equal false
    decision.Outcome |> should equal "blocked"
    decision.Reasons |> should equal [| "Provider trust evidence is incomplete." |]

[<Fact>]
let ``Paper promotion does not require live provider trust evidence`` () =
    let input =
        { livePolicyInput true with
            IsLiveTarget = false
            HasFreshTrustEvidence = false
            HasCompleteTrustEvidence = false }
    let decision = PromotionInterop.EvaluatePromotionPolicy(input)

    decision.Eligible |> should equal true
    decision.Reasons.Length |> should equal 0

open System
open Meridian.Execution.Sdk
open Meridian.FSharp.Promotion.PromotionEligibility

let private brokerage state findings =
    BrokerageValidationReport(state, "test", "Test", "Brokerage gap.", findings)

[<Fact>]
let ``A brokerage gap adds manual approval without overriding a higher priority policy summary`` () =
    let report = brokerage BrokerageValidationState.Gap [| "Broker unavailable." |]
    let input = { livePolicyInput false with SharpeRatio = 0.1 }
    let blocked = evaluate { input with HasFreshTrustEvidence = false } report null "Review" "Selection"
    let review = evaluate input report null "Review" "Selection"
    let approvedPolicy = evaluate (livePolicyInput true) report null "Review" "Selection"
    blocked.Reason |> should equal "Promotion is blocked by policy."
    review.Reason |> should equal "Promotion requires operator promotion review."
    approvedPolicy.Reason |> should equal "Brokerage gap."
    for decision in [ blocked; review; approvedPolicy ] do
        decision.IsEligible |> should equal false
        decision.RequiresHumanApproval |> should equal true
        decision.RequiresManualOverride |> should equal true
        decision.RequiredManualOverrideKind |> should equal "AllowLivePromotion"

[<Fact>]
let ``Report diagnostics and nonblocking brokerage findings preserve eligibility and first spelling`` () =
    let report = brokerage BrokerageValidationState.Required [| "REPORT"; "Warning" |]
    let decision = evaluate (livePolicyInput true) report "Report" null null
    decision.IsEligible |> should equal true
    decision.RequiresHumanApproval |> should equal false
    decision.BlockingReasons |> should equal [| "Report"; "Warning" |]
    let held = evaluate (livePolicyInput true) report "Report" "Review" "Selection"
    held.IsEligible |> should equal false
    held.Reason |> should equal "Promotion is held by the latest retained review of the paper run."
    held.BlockingReasons |> should equal [| "Report"; "Warning"; "Review"; "Selection" |]

[<Fact>]
let ``Paper promotion can be held by selection alone and has null reasons when clear`` () =
    let input = { livePolicyInput false with IsLiveTarget = false }
    let clear = evaluate input null null null null
    clear.IsEligible |> should equal true
    Assert.Null(clear.BlockingReasons)
    Assert.Null(clear.RequiredManualOverrideKind)
    let held = evaluate input null null null "Selection"
    held.IsEligible |> should equal false
    held.RequiresHumanApproval |> should equal false
    held.Reason |> should equal "Promotion is held because the run was selected from variants and may be luck."

[<Fact>]
let ``Override scope requires both identifiers and retains simultaneous allow and block`` () =
    let assess = assessOverrides "Strategy" "Run" "Block" "Allow"
    let unrelated =
        [ { Kind = "Allow"; StrategyId = "other"; RunId = "Run" }
          { Kind = "Block"; StrategyId = "Strategy"; RunId = "other" } ]
    assess unrelated |> should equal { Conflicting = false; Allowed = false }
    let matching =
        [ { Kind = "ALLOW"; StrategyId = "strategy"; RunId = "RUN" }
          { Kind = "block"; StrategyId = null; RunId = " " } ]
    assess matching |> should equal { Conflicting = true; Allowed = true }

[<Fact>]
let ``Trust is bound ordinally and expires exactly at the validity boundary`` () =
    let now = DateTimeOffset.UnixEpoch
    let assess = assessTrust "Run" "Hash" now
    let later = now.AddSeconds 1.0
    let earlier = now.AddSeconds -1.0
    let unbound = { Complete = false; Fresh = false }
    assess "run" "Hash" "source" now later true |> should equal unbound
    assess "Run" "hash" "source" now later true |> should equal unbound
    assess "Run" "Hash" " " now later true |> should equal unbound
    assess "Run" "Hash" "source" earlier now true |> should equal { Complete = true; Fresh = false }
    assess "Run" "Hash" "source" now later false |> should equal { Complete = false; Fresh = true }
