namespace Meridian.FSharp.Ledger

open System

// Which step may follow which in the governed workflows. States cross the C# boundary as tokens
// that equal the C# enum member (or state constant) names; WorkflowTransitionVocabularyTests guards
// that parity. An unknown token has no legal step, so a rename fails closed.

module private WorkflowTransitionTable =

    let targets (table: Map<string, string array>) (state: string) =
        if isNull state then
            Array.empty
        else
            table |> Map.tryFind state |> Option.map Array.copy |> Option.defaultValue Array.empty

    let allows table (fromState: string) (toState: string) =
        targets table fromState |> Array.exists (fun target -> String.Equals(target, toState, StringComparison.Ordinal))

    let states (table: Map<string, string array>) =
        table |> Map.toArray |> Array.map fst

/// Steps of an automated journal approval (AutomatedJournalApprovalStatus).
[<AbstractClass; Sealed>]
type JournalApprovalTransitions private () =

    static let table =
        Map [
            "Draft", [| "Submitted" |]
            "Submitted", [| "Approved"; "Rejected" |]
            "Approved", [| "Posted" |]
            "Rejected", [||]
            "Posted", [||]
        ]

    static member States = WorkflowTransitionTable.states table

    static member CanTransition(fromState: string, toState: string) =
        WorkflowTransitionTable.allows table fromState toState

/// Steps of a ledger financial report pack (LedgerReportPackLifecycleStatus). This lifecycle is
/// deliberately separate from the operator-facing one in ReportPackWorkflowTransitions.
[<AbstractClass; Sealed>]
type LedgerReportPackTransitions private () =

    static let table =
        Map [
            "Draft", [| "Validated"; "Archived" |]
            "Validated", [| "Approved"; "Archived" |]
            "Approved", [| "Published"; "Archived" |]
            "Published", [| "Restated"; "Archived" |]
            "Restated", [| "Archived" |]
            "Archived", [||]
        ]

    static member States = WorkflowTransitionTable.states table

    static member CanTransition(fromState: string, toState: string) =
        WorkflowTransitionTable.allows table fromState toState

    /// A restatement records its own evidence and may be repeated on an already restated pack,
    /// which the ordinary step table does not allow.
    static member CanRestate(state: string) =
        state = "Published" || state = "Restated"

/// Steps of an operator-facing report pack (ReportPackWorkflowStateDto).
[<AbstractClass; Sealed>]
type ReportPackWorkflowTransitions private () =

    static let table =
        Map [
            "Draft", [| "InReview"; "Validated" |]
            "Validated", [| "InReview"; "PendingApproval"; "Draft" |]
            "InReview", [| "Approved"; "PendingApproval"; "Rejected"; "Draft" |]
            "PendingApproval", [| "Approved"; "Draft" |]
            "Rejected", [| "Draft" |]
            "Approved", [| "Published" |]
            "Published", [| "Restated"; "Archived" |]
            "Restated", [| "Archived" |]
            "Archived", [||]
        ]

    static member States = WorkflowTransitionTable.states table

    static member CanTransition(fromState: string, toState: string) =
        WorkflowTransitionTable.allows table fromState toState

/// Steps an operator may take on a corporate-action processing case (CorporateActionCaseStates).
/// Outcomes owned by accounting, posting and reporting controls are known states but never targets
/// of the generic command.
[<AbstractClass; Sealed>]
type CorporateActionCaseTransitions private () =

    static let table =
        Map [
            "Detected", [| "NeedsTerms"; "Disputed"; "TermsConfirmed"; "Blocked"; "Cancelled"; "Superseded" |]
            "NeedsTerms", [| "TermsConfirmed"; "Disputed"; "Blocked"; "Cancelled"; "Superseded" |]
            "Disputed", [| "NeedsTerms"; "TermsConfirmed"; "Blocked"; "Cancelled"; "Superseded" |]
            "TermsConfirmed", [| "ElectionPending"; "AllocationPending"; "AccountingReview"; "Blocked"; "Cancelled"; "Superseded" |]
            "ElectionPending", [| "ElectionSubmitted"; "Blocked"; "Cancelled"; "Superseded" |]
            "ElectionSubmitted", [| "AllocationPending"; "AccountingReview"; "Blocked"; "Cancelled"; "Superseded" |]
            "AllocationPending", [| "AccountingReview"; "Blocked"; "Cancelled"; "Superseded" |]
            "AccountingReview", [| "ReadyForApproval"; "Blocked"; "RestatementRequired"; "Cancelled"; "Superseded" |]
            "ReadyForApproval", [| "AccountingReview"; "Blocked"; "RestatementRequired"; "Cancelled"; "Superseded" |]
            // Returning to AccountingReview withdraws the approval candidate for rework; the durable
            // store voids the maker-checker approval. It never grants a downstream outcome, and
            // re-entering ReadyForApproval requires a freshly attached exact-version projection.
            "Approved", [| "AccountingReview" |]
            "PreparerAttested", [| "AccountingReview" |]
            "Scheduled", [||]
            // Posted journals stay immutable; the only continuation is a restatement decision.
            "Posted", [| "RestatementRequired" |]
            "Reconciled", [||]
            "Reported", [||]
            "Closed", [| "RestatementRequired" |]
            "Blocked", [| "NeedsTerms"; "Disputed"; "AccountingReview"; "Cancelled"; "Superseded" |]
            "Cancelled", [||]
            "Superseded", [||]
            "RestatementRequired", [| "AccountingReview"; "Blocked"; "Cancelled"; "Superseded" |]
        ]

    static member States = WorkflowTransitionTable.states table

    /// Legal next states, in the order they are offered to the operator.
    static member GetAllowedTargets(state: string) =
        WorkflowTransitionTable.targets table state

    static member CanTransition(fromState: string, toState: string) =
        WorkflowTransitionTable.allows table fromState toState
