namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic

/// A description alone cannot establish a transfer.
type TransferEvidence =
    | OtherCapital = 0
    | Declared = 1
    | Unconfirmed = 2

/// One signed cash observation, before choosing a measurement scope.
[<Struct>]
type TransferLeg =
    { AccountId: Guid
      TransactionId: string
      Date: DateOnly
      Amount: decimal
      Currency: string
      Evidence: TransferEvidence }

/// A posted transfer binds both current event revisions to one journal.
/// The empty struct denotes a broker observation with no journal.
[<Struct>]
type TransferLink =
    { Journal: Guid
      Counterparty: Guid
      EconomicId: string
      Revision: string
      OtherEconomicId: string
      OtherRevision: string }

type FlowTreatment =
    | OutsideScope = 0
    | External = 1
    | Internal = 2
    | InTransit = 3
    | MissingCounterparty = 4
    | Ambiguous = 5
    | DuplicateIdentity = 6
    | InvalidEvidence = 7
    | SearchLimit = 8
    | DisputedJournal = 9

/// Counterparty indexes the original array. -1 means that no pairing is asserted.
[<Struct>]
type TransferDecision =
    { Treatment: FlowTreatment
      Counterparty: int }

/// A match requires two declared transfers and a unique complete pairing in their
/// connected component. Neither account order nor proximity breaks an economic tie.
[<RequireQualifiedAccess>]
module TransferMatching =
    [<Literal>]
    let WindowDays = 5

    let private unresolved treatment = { Treatment = treatment; Counterparty = -1 }

    // A unique perfect matching in a bipartite graph always has a degree-one
    // vertex. Peel forced pairs. A cycle or a stranded leg means we cannot
    // establish the component as a whole, so do not publish any tentative pair.
    let private resolve invalid (adjacent: ResizeArray<int> array) (partners: int array) =
        let degrees = adjacent |> Array.map (fun edges -> edges.Count)
        let visited = Array.zeroCreate<bool> adjacent.Length
        let pending = Queue<int>()
        let forced = Queue<int>()
        let members = ResizeArray<int>()
        for root = 0 to adjacent.Length - 1 do
            if not visited[root] && degrees[root] > 0 then
                members.Clear()
                let mutable disputed = false
                pending.Enqueue(root)
                visited[root] <- true
                while pending.Count > 0 do
                    let i = pending.Dequeue()
                    members.Add(i)
                    if invalid i then disputed <- true
                    if degrees[i] = 1 then forced.Enqueue(i)
                    for j in adjacent[i] do
                        if not visited[j] then
                            visited[j] <- true
                            pending.Enqueue(j)
                let mutable remaining = members.Count
                while forced.Count > 0 do
                    let i = forced.Dequeue()
                    if degrees[i] = 1 then
                        let j = adjacent[i] |> Seq.find (fun k -> partners[k] < 0)
                        partners[i] <- j
                        partners[j] <- i
                        remaining <- remaining - 2
                        degrees[i] <- 0
                        degrees[j] <- 0
                        for k in adjacent[j] do
                            if partners[k] < 0 then
                                degrees[k] <- degrees[k] - 1
                                if degrees[k] = 1 then forced.Enqueue(k)
                if disputed || remaining <> 0 then
                    for i in members do partners[i] <- -1

    // The input is a single absolute amount in a single currency. Limit work on
    // pathological batches of identical transfers. Never keep a partial result.
    let private pairGroup (legs: TransferLeg array) (indices: int array) (decisions: TransferDecision array) =
        let adjacent = Array.init indices.Length (fun _ -> ResizeArray<int>())
        let credits = Dictionary<int, ResizeArray<int>>()
        for i = 0 to indices.Length - 1 do
            let leg = legs[indices[i]]
            if leg.Amount > 0m then
                let day = leg.Date.DayNumber
                match credits.TryGetValue(day) with
                | true, entries -> entries.Add(i)
                | _ -> credits.Add(day, ResizeArray([| i |]))
        let mutable budget = max 65536L (int64 indices.Length * 32L)
        for i = 0 to indices.Length - 1 do
            let leg = legs[indices[i]]
            if leg.Amount < 0m && budget > 0L then
                for day = leg.Date.DayNumber - WindowDays to leg.Date.DayNumber + WindowDays do
                    match credits.TryGetValue(day) with
                    | true, entries ->
                        let mutable k = 0
                        while k < entries.Count && budget > 0L do
                            let j = entries[k]
                            budget <- budget - 1L
                            if leg.AccountId <> legs[indices[j]].AccountId then
                                adjacent[i].Add(j)
                                adjacent[j].Add(i)
                            k <- k + 1
                    | _ -> ()
        let partners = Array.create indices.Length -1
        let invalid i = decisions[indices[i]].Treatment <> FlowTreatment.External
        if budget > 0L then resolve invalid adjacent partners
        for i = 0 to indices.Length - 1 do
            let index = indices[i]
            decisions[index] <-
                if invalid i then decisions[index]
                elif budget = 0L then unresolved FlowTreatment.SearchLimit
                elif partners[i] >= 0 then
                    { Treatment = FlowTreatment.Internal; Counterparty = indices[partners[i]] }
                elif adjacent[i].Count = 0 then unresolved FlowTreatment.MissingCounterparty
                else unresolved FlowTreatment.Ambiguous

    // The common case is a single pair. Avoid allocating a graph and work queues.
    let private pairAmount (legs: TransferLeg array) (indices: int array) (decisions: TransferDecision array) =
        let valid i = decisions[i].Treatment = FlowTreatment.External
        let missing i = if valid i then decisions[i] <- unresolved FlowTreatment.MissingCounterparty
        match indices with
        | [| i |] -> missing i
        | [| i; j |] ->
            let left, right = legs[i], legs[j]
            if left.AccountId = right.AccountId || Math.Sign(left.Amount) = Math.Sign(right.Amount)
               || abs (left.Date.DayNumber - right.Date.DayNumber) > WindowDays then
                missing i
                missing j
            elif valid i && valid j then
                decisions[i] <- { Treatment = FlowTreatment.Internal; Counterparty = j }
                decisions[j] <- { Treatment = FlowTreatment.Internal; Counterparty = i }
            else
                if valid i then decisions[i] <- unresolved FlowTreatment.Ambiguous
                if valid j then decisions[j] <- unresolved FlowTreatment.Ambiguous
        | _ -> pairGroup legs indices decisions

    let private postedPairs (legs: TransferLeg array) (links: TransferLink array) (decisions: TransferDecision array) =
        let reciprocal i j =
            let a, b = links[i], links[j]
            decisions[i].Treatment = FlowTreatment.External
            && legs[i].Evidence = TransferEvidence.Declared
            && legs[i].AccountId <> legs[j].AccountId && a.Counterparty = legs[j].AccountId
            && legs[i].Amount = -legs[j].Amount && legs[i].Date = legs[j].Date
            && not (String.IsNullOrWhiteSpace a.EconomicId || String.IsNullOrWhiteSpace a.Revision)
            && a.EconomicId = b.OtherEconomicId && a.Revision = b.OtherRevision
        [| for i = 0 to links.Length - 1 do
               if links[i].Journal <> Guid.Empty then yield i |]
        |> Array.groupBy (fun i -> links[i].Journal)
        |> Array.iter (fun (_, group) ->
            match group with
            | [| i; j |] when reciprocal i j && reciprocal j i ->
                decisions[i] <- { Treatment = FlowTreatment.Internal; Counterparty = j }
                decisions[j] <- { Treatment = FlowTreatment.Internal; Counterparty = i }
            | _ ->
                for i in group do
                    if decisions[i].Treatment = FlowTreatment.External then
                        decisions[i] <- unresolved FlowTreatment.DisputedJournal)

    /// Supply all retained household observations. The five-day bound applies to
    /// each edge, not to the whole chain of possible competing matches.
    /// Only dates in (opening, closing] on selected accounts can affect this return.
    [<CompiledName("ClassifyLinked")>]
    let classifyLinked (currency: string) (accounts: Guid array) (period: DateOnly array)
                       (legs: TransferLeg array) (links: TransferLink array) =
        if links.Length <> 0 && links.Length <> legs.Length then invalidArg "links" "Supply a link slot for each observation."
        if String.IsNullOrWhiteSpace currency then invalidArg "currency" "A reporting currency is required."
        if period.Length < 2 then invalidArg "period" "At least two valuation dates are required."
        for i = 1 to period.Length - 1 do
            if period[i] <= period[i - 1] then invalidArg "period" "Valuation dates must be strictly ascending."
        let scope = HashSet<Guid>(accounts)
        let measured (leg: TransferLeg) =
            scope.Contains leg.AccountId && leg.Date > period[0] && leg.Date <= period[period.Length - 1]
        let decisions = Array.create legs.Length (unresolved FlowTreatment.External)
        let ids = Dictionary<struct (Guid * string), int>()
        for i = 0 to legs.Length - 1 do
            let leg = legs[i]
            let id = struct (leg.AccountId, leg.TransactionId)
            if not (ids.TryAdd(id, i)) then
                decisions[ids[id]] <- unresolved FlowTreatment.DuplicateIdentity
                decisions[i] <- unresolved FlowTreatment.DuplicateIdentity
            elif String.IsNullOrWhiteSpace leg.TransactionId || leg.AccountId = Guid.Empty
                 || not (String.Equals(currency, leg.Currency, StringComparison.Ordinal))
                 || (leg.Evidence <> TransferEvidence.OtherCapital
                     && (leg.Amount = 0m || leg.Evidence <> TransferEvidence.Declared)) then
                decisions[i] <- unresolved FlowTreatment.InvalidEvidence

        // Every movement is external to an individual account. Only a group
        // needs proof of which other account received the money.
        if scope.Count > 1 then
            if links.Length > 0 then postedPairs legs links decisions
            [| for i = 0 to legs.Length - 1 do
                   // A repeated or unverified alternative must not turn an ambiguous
                   // component into a unique pair by disappearing from the graph.
                   let leg = legs[i]
                   if leg.Evidence <> TransferEvidence.OtherCapital && leg.Amount <> 0m
                      && (links.Length = 0 || links[i].Journal = Guid.Empty)
                      && (String.IsNullOrWhiteSpace leg.Currency || leg.Currency = currency) then yield i |]
            |> Array.groupBy (fun i -> abs legs[i].Amount)
            |> Array.iter (fun (_, indices) -> pairAmount legs indices decisions)

        let interval date =
            let index = Array.BinarySearch(period, date)
            if index < 0 then ~~~index else index
        for i = 0 to legs.Length - 1 do
            let j = decisions[i].Counterparty
            if not (measured legs[i]) then decisions[i] <- unresolved FlowTreatment.OutsideScope
            elif j >= 0 then
                let treatment =
                    if not (measured legs[j]) then FlowTreatment.External
                    elif interval legs[i].Date = interval legs[j].Date then FlowTreatment.Internal
                    else FlowTreatment.InTransit
                decisions[i] <- { Treatment = treatment; Counterparty = j }
        decisions

    /// Broker-only observations carry no journal links.
    [<CompiledName("Classify")>]
    let classify currency accounts period legs = classifyLinked currency accounts period legs [||]
