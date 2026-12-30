module Meridian.FSharp.Promotion.PromotionEligibility

open System
open System.Collections.Generic
open System.Globalization
open Meridian.Execution.Sdk
open Meridian.FSharp.Promotion.PromotionPolicy
open Meridian.FSharp.Promotion.PromotionTypes

[<Struct>]
type TrustStatus = { Complete: bool; Fresh: bool }

/// Trust belongs to the exact input revision. A current but incomplete observation
/// must still pass the freshness gate independently of the completeness gate.
[<CompiledName("AssessTrust")>]
let assessTrust runId inputHash evaluatedAt evidenceRunId evidenceHash source observedAt validUntil complete =
    let bound =
        String.Equals(evidenceRunId, runId, StringComparison.Ordinal)
        && not (String.IsNullOrWhiteSpace inputHash)
        && String.Equals(evidenceHash, inputHash, StringComparison.Ordinal)
        && not (String.IsNullOrWhiteSpace source)

    { Complete = bound && complete
      Fresh =
        bound && observedAt <> DateTimeOffset.MinValue
        && observedAt <= evaluatedAt && validUntil > observedAt && validUntil > evaluatedAt }

[<Struct>]
type OverrideScope = { Kind: string; StrategyId: string; RunId: string }

[<Struct>]
type OverrideStatus = { Conflicting: bool; Allowed: bool }

/// Snapshot matching is for eligibility only. Approval rechecks the specific
/// override id against the current controls under the execution service lock.
[<CompiledName("AssessOverrides")>]
let assessOverrides strategyId runId blockKind allowKind (overrides: seq<OverrideScope>) =
    let same a b = String.Equals(a, b, StringComparison.OrdinalIgnoreCase)
    let matches scope target = String.IsNullOrWhiteSpace scope || same scope target
    let apply status entry =
        if matches entry.StrategyId strategyId && matches entry.RunId runId then
            { Conflicting = status.Conflicting || same entry.Kind blockKind
              Allowed = status.Allowed || same entry.Kind allowKind }
        else status
    Seq.fold apply { Conflicting = false; Allowed = false } overrides

[<CompiledName("SelectionHold")>]
let selectionHold (trials: int) (probability: Nullable<double>) (floor: Nullable<double>) =
    if not floor.HasValue || trials <= 1 || not probability.HasValue || probability.Value >= floor.Value then
        null
    else
        String.Format(CultureInfo.InvariantCulture,
            "The run was chosen from {0} recorded variants. The probability that its true Sharpe ratio beats the best that many variants would show by chance is {1:0}% (deflated Sharpe), below the {2:0}% the promotion criteria require.",
            trials, probability.Value * 100.0, floor.Value * 100.0)

type EligibilityDecision =
    { IsEligible: bool
      Reason: string
      RequiresHumanApproval: bool
      RequiresManualOverride: bool
      RequiredManualOverrideKind: string
      BlockingReasons: string array }

/// Keep the policy outcome typed until all review evidence has been applied.
/// Findings and report diagnostics can be informational even on an eligible run.
[<CompiledName("Evaluate")>]
let evaluate (input: PromotionPolicyInput) (brokerage: BrokerageValidationReport)
             (walkForwardRefusal: string) (paperReviewHold: string) (selectionHold: string) =
    let policy = evaluatePolicy input
    let hasBrokerage = input.IsLiveTarget && not (isNull brokerage)
    let gap = hasBrokerage && brokerage.HasBlockingGap
    let review = input.IsLiveTarget && not (isNull paperReviewHold)
    let selection = not (isNull selectionHold)

    let summary =
        match policy.Outcome with
        | Approved when gap -> brokerage.Summary
        | Approved when review -> "Promotion is held by the latest retained review of the paper run."
        | Approved when selection -> "Promotion is held because the run was selected from variants and may be luck."
        | Approved -> policy.Summary
        | RequiresHumanReview -> "Promotion requires operator promotion review."
        | RequiresManualOverride _ -> "Promotion requires a manual override."
        | Blocked -> "Promotion is blocked by policy."

    let manual =
        match policy.Outcome with
        | RequiresManualOverride _ -> true
        | _ -> gap
    let seen = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let reasons =
        [| yield! policy.BlockingReasons
           if not (isNull walkForwardRefusal) then yield walkForwardRefusal
           if hasBrokerage then yield! brokerage.Findings
           if review then yield paperReviewHold
           if selection then yield selectionHold |]
        |> Array.filter seen.Add

    { IsEligible = policy.IsEligible && not (gap || review || selection)
      Reason = summary
      RequiresHumanApproval = policy.Outcome = RequiresHumanReview || manual
      RequiresManualOverride = manual
      RequiredManualOverrideKind = if manual then input.RequiredManualOverrideKind else null
      BlockingReasons = if reasons.Length = 0 then null else reasons }
