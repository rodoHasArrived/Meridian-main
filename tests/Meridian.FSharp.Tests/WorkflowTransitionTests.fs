module Meridian.FSharp.Tests.WorkflowTransitionTests

open Xunit
open FsUnit.Xunit
open Meridian.FSharp.Ledger

let private steps (states: string array) (canTransition: string * string -> bool) =
    [ for a in states do
          for b in states do
              if canTransition (a, b) then
                  yield a, b ]
    |> Set.ofList

[<Fact>]
let ``journal approval allows exactly submit, approve or reject, then post`` () =
    steps JournalApprovalTransitions.States JournalApprovalTransitions.CanTransition
    |> should equal (Set [ "Draft", "Submitted"; "Submitted", "Approved"; "Submitted", "Rejected"; "Approved", "Posted" ])

[<Fact>]
let ``report packs cannot be published without approval in either lifecycle`` () =
    let sourcesOf target steps = steps |> Set.filter (fun (_, b) -> b = target) |> Set.map fst

    steps LedgerReportPackTransitions.States LedgerReportPackTransitions.CanTransition
    |> sourcesOf "Published"
    |> should equal (Set [ "Approved" ])

    steps ReportPackWorkflowTransitions.States ReportPackWorkflowTransitions.CanTransition
    |> sourcesOf "Published"
    |> should equal (Set [ "Approved" ])

[<Fact>]
let ``only published or restated ledger packs can be restated`` () =
    LedgerReportPackTransitions.States
    |> Array.filter LedgerReportPackTransitions.CanRestate
    |> Set.ofArray
    |> should equal (Set [ "Published"; "Restated" ])

[<Fact>]
let ``unknown, differently cased and missing states have no legal step`` () =
    for state in [ "Unknown"; "detected"; ""; null ] do
        CorporateActionCaseTransitions.GetAllowedTargets state |> should be Empty
        JournalApprovalTransitions.CanTransition(state, "Submitted") |> should equal false
        CorporateActionCaseTransitions.CanTransition("Detected", state) |> should equal false

[<Fact>]
let ``changing a returned target list does not change the rules`` () =
    let targets = CorporateActionCaseTransitions.GetAllowedTargets "Posted"
    targets[0] <- "Closed"
    CorporateActionCaseTransitions.CanTransition("Posted", "Closed") |> should equal false
