namespace Meridian.FSharp.Trading

[<RequireQualifiedAccess>]
module PromotionReadiness =

    let isTerminal state =
        match state with
        | StrategyLifecycleState.Stopped
        | StrategyLifecycleState.Faulted _ -> true
        | _ -> false

    /// Additional evidence checks. The existing governance decision remains authoritative.
    type ReleaseEvidence = {
        Candidate: string
        Baseline: string
        RollbackTarget: string
        EvaluationId: System.Guid
        BaselineLoss: decimal
        CandidateLoss: decimal
        MaxRegression: decimal
        PassedReplay: bool
        GovernanceApproved: bool
    }

    type ReleaseDecision =
        | Ready of evaluationId: System.Guid
        | Blocked of reasons: string list

    let assessRelease (evidence: ReleaseEvidence) =
        let blank = System.String.IsNullOrWhiteSpace
        let reasons =
            [ if not evidence.GovernanceApproved then "ApprovalRequired"
              if evidence.EvaluationId = System.Guid.Empty || blank evidence.Candidate || blank evidence.Baseline ||
                 evidence.Candidate = evidence.Baseline then "MissingComparison"
              if blank evidence.RollbackTarget || evidence.RollbackTarget <> evidence.Baseline then "RollbackUnavailable"
              if not evidence.PassedReplay then "ReplayFailed"
              if min evidence.CandidateLoss evidence.BaselineLoss < 0m || evidence.MaxRegression < 0m then "InvalidLimit"
              elif evidence.CandidateLoss - evidence.BaselineLoss > evidence.MaxRegression then "Regression" ]
        if reasons.IsEmpty then Ready evidence.EvaluationId else Blocked reasons

    /// A downgrade is permitted only to the retained baseline after the strategy has
    /// stopped. No broker commands or lifecycle transitions are performed here.
    let canRollback state activeVersion requestedVersion approved (evidence: ReleaseEvidence) =
        approved && state = StrategyLifecycleState.Stopped && evidence.EvaluationId <> System.Guid.Empty &&
        not (System.String.IsNullOrWhiteSpace requestedVersion) && not (System.String.IsNullOrWhiteSpace activeVersion) &&
        activeVersion = evidence.Candidate && activeVersion <> requestedVersion &&
        requestedVersion = evidence.RollbackTarget && requestedVersion = evidence.Baseline
