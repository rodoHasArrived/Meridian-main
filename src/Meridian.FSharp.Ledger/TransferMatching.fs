namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic
open System.Threading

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

    // At 256 debits × 256 credits a complete graph first reaches the cap.
    [<Literal>]
    let private DenseThreshold = 512

    let private unresolved treatment = { Treatment = treatment; Counterparty = -1 }

    // A unique perfect matching in a bipartite graph always has a degree-one
    // vertex. Peel forced pairs. A cycle or a stranded leg means we cannot
    // establish the component as a whole, so do not publish any tentative pair.
    let private resolve (ct: CancellationToken) invalid (adjacent: ResizeArray<int> array) (partners: int array) =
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
                    ct.ThrowIfCancellationRequested()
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
                    ct.ThrowIfCancellationRequested()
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
    let private pairGroup (ct: CancellationToken) (legs: TransferLeg array) (indices: int array) (decisions: TransferDecision array) =
        let credits = Dictionary<int, ResizeArray<int>>()
        for i = 0 to indices.Length - 1 do
            ct.ThrowIfCancellationRequested()
            let leg = legs[indices[i]]
            if leg.Amount > 0m then
                let day = leg.Date.DayNumber
                match credits.TryGetValue(day) with
                | true, entries -> entries.Add(i)
                | _ -> credits.Add(day, ResizeArray([| i |]))
        // Request bound: disjoint groups of n legs spend at most 128n comparisons.
        // For n <= 512, debits * credits <= n²/4 <= 128n. Above 512 the
        // existing cap is <= 128n. No shared counter depends on group order.
        let half = int64 DenseThreshold / 2L
        let limit = max (half * half) (int64 indices.Length * 32L)
        let visitCredits visit =
            for i = 0 to indices.Length - 1 do
                ct.ThrowIfCancellationRequested()
                let leg = legs[indices[i]]
                if leg.Amount < 0m then
                    for day = leg.Date.DayNumber - WindowDays to leg.Date.DayNumber + WindowDays do
                        match credits.TryGetValue(day) with
                        | true, entries -> visit i entries
                        | _ -> ()

        // Count whole buckets before allocating edges. Preserve the original
        // inclusive cutoff and count same-account comparisons in the budget.
        let mutable comparisons = 0L
        if indices.Length >= DenseThreshold then
            visitCredits (fun _ entries -> comparisons <- comparisons + int64 entries.Count)
        let limited = comparisons >= limit
        let adjacent =
            if limited then [||]
            else Array.init indices.Length (fun _ -> ResizeArray<int>())
        if not limited then
            visitCredits (fun i entries ->
                for j in entries do
                    ct.ThrowIfCancellationRequested()
                    if legs[indices[i]].AccountId <> legs[indices[j]].AccountId then
                        adjacent[i].Add(j)
                        adjacent[j].Add(i))
        let partners = Array.create indices.Length -1
        let invalid i = decisions[indices[i]].Treatment <> FlowTreatment.External
        if not limited then resolve ct invalid adjacent partners
        for i = 0 to indices.Length - 1 do
            let index = indices[i]
            decisions[index] <-
                if invalid i then decisions[index]
                elif limited then unresolved FlowTreatment.SearchLimit
                elif partners[i] >= 0 then
                    { Treatment = FlowTreatment.Internal; Counterparty = indices[partners[i]] }
                elif adjacent[i].Count = 0 then unresolved FlowTreatment.MissingCounterparty
                else unresolved FlowTreatment.Ambiguous

    // The common case is a single pair. Avoid allocating a graph and work queues.
    let private pairAmount ct (legs: TransferLeg array) (indices: int array) (decisions: TransferDecision array) =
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
        | _ -> pairGroup ct legs indices decisions

    // Discover only components reachable from measured observations. A day
    // bucket contains unvisited legs of one sign. With accounts ordered, either
    // endpoint supplies a different account, or the entire bucket is ineligible.
    // Each observation leaves the index once, even for a dense graph.
    let private pairComponents (ct: CancellationToken) measured (legs: TransferLeg array) (indices: int array) decisions =
        let unseen = Dictionary<struct (int * bool), SortedSet<struct (Guid * int)>>()
        let key (leg: TransferLeg) = struct (leg.Date.DayNumber, leg.Amount > 0m)
        for i in indices do
            ct.ThrowIfCancellationRequested()
            let bucket = key legs[i]
            match unseen.TryGetValue(bucket) with
            | true, entries -> entries.Add(struct (legs[i].AccountId, i)) |> ignore
            | _ -> unseen.Add(bucket, SortedSet([| struct (legs[i].AccountId, i) |]))

        let members = ResizeArray<int>()
        for root in indices do
            let seed = legs[root]
            ct.ThrowIfCancellationRequested()
            if measured seed && unseen[key seed].Remove(struct (seed.AccountId, root)) then
                members.Clear()
                members.Add(root)
                let mutable cursor = 0
                while cursor < members.Count do
                    ct.ThrowIfCancellationRequested()
                    let leg = legs[members[cursor]]
                    cursor <- cursor + 1
                    for day = leg.Date.DayNumber - WindowDays to leg.Date.DayNumber + WindowDays do
                        match unseen.TryGetValue(struct (day, leg.Amount < 0m)) with
                        | true, entries ->
                            let mutable searching = true
                            while searching && entries.Count > 0 do
                                ct.ThrowIfCancellationRequested()
                                let minimum = entries.Min
                                let struct (first, _) = minimum
                                let struct (account, j) = if first <> leg.AccountId then minimum else entries.Max
                                if account = leg.AccountId then searching <- false
                                else
                                    entries.Remove(struct (account, j)) |> ignore
                                    members.Add(j)
                        | _ -> ()
                pairAmount ct legs (members.ToArray()) decisions

    // A gap greater than WindowDays cuts every possible edge. Keep whole
    // chains on either side, including disputed and out-of-period observations.
    let private pairRelevant (ct: CancellationToken) measured (legs: TransferLeg array) (indices: int array) decisions =
        ct.ThrowIfCancellationRequested()
        if indices.Length <= 2 then
            if Array.exists (fun i -> measured legs[i]) indices then pairAmount ct legs indices decisions
        else
            let day i = legs[i].Date.DayNumber
            Array.sortInPlaceWith (fun a b -> compare (day a) (day b)) indices
            let mutable start = 0
            let mutable relevant = false
            for k = 0 to indices.Length - 1 do
                ct.ThrowIfCancellationRequested()
                relevant <- relevant || measured legs[indices[k]]
                if k + 1 = indices.Length || day indices[k + 1] - day indices[k] > WindowDays then
                    if relevant then
                        let group = indices[start..k]
                        // Below 512 legs even a complete bipartite graph fits.
                        // The ordinary resolver already isolates its components.
                        if group.Length < DenseThreshold then pairAmount ct legs group decisions
                        else pairComponents ct measured legs group decisions
                    start <- k + 1
                    relevant <- false

    let private postedPairs (ct: CancellationToken) (legs: TransferLeg array) (links: TransferLink array) (decisions: TransferDecision array) =
        let reciprocal i j =
            let a, b = links[i], links[j]
            decisions[i].Treatment = FlowTreatment.External
            && legs[i].Evidence = TransferEvidence.Declared
            && legs[i].AccountId <> legs[j].AccountId && a.Counterparty = legs[j].AccountId
            && legs[i].Amount = -legs[j].Amount && legs[i].Date = legs[j].Date
            && not (String.IsNullOrWhiteSpace a.EconomicId || String.IsNullOrWhiteSpace a.Revision)
            && a.EconomicId = b.OtherEconomicId && a.Revision = b.OtherRevision
        [| for i = 0 to links.Length - 1 do
               ct.ThrowIfCancellationRequested()
               let link = links[i]
               if link.Journal <> Guid.Empty then yield i
               elif legs[i].Evidence = TransferEvidence.Declared && decisions[i].Treatment = FlowTreatment.External
                    && (link.Counterparty <> Guid.Empty || not (isNull link.EconomicId && isNull link.Revision
                        && isNull link.OtherEconomicId && isNull link.OtherRevision)) then
                   // A partial posted identity is disputed, never a broker declaration.
                   // Keep it in the candidate graph so it cannot clear a competing pair.
                   decisions[i] <- unresolved FlowTreatment.DisputedJournal |]
        |> Array.groupBy (fun i -> links[i].Journal)
        |> Array.iter (fun (_, group) ->
            ct.ThrowIfCancellationRequested()
            match group with
            | [| i; j |] when reciprocal i j && reciprocal j i ->
                decisions[i] <- { Treatment = FlowTreatment.Internal; Counterparty = j }
                decisions[j] <- { Treatment = FlowTreatment.Internal; Counterparty = i }
            | _ ->
                for i in group do
                    ct.ThrowIfCancellationRequested()
                    if decisions[i].Treatment = FlowTreatment.External then
                        decisions[i] <- unresolved FlowTreatment.DisputedJournal)

    /// Supply all retained household observations. The five-day bound applies to
    /// each edge, not to the whole chain of possible competing matches.
    /// Only dates in (opening, closing] on selected accounts can affect this return.
    [<CompiledName("ClassifyLinkedWithCancellation")>]
    let classifyLinkedWithCancellation (currency: string) (accounts: Guid array) (period: DateOnly array)
                       (legs: TransferLeg array) (links: TransferLink array) (ct: CancellationToken) =
        ct.ThrowIfCancellationRequested()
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
            ct.ThrowIfCancellationRequested()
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
            if links.Length > 0 then postedPairs ct legs links decisions
            [| for i = 0 to legs.Length - 1 do
                   // A repeated or unverified alternative must not turn an ambiguous
                   // component into a unique pair by disappearing from the graph.
                   ct.ThrowIfCancellationRequested()
                   let leg = legs[i]
                   if leg.Evidence <> TransferEvidence.OtherCapital && leg.Amount <> 0m
                      && (links.Length = 0 || links[i].Journal = Guid.Empty)
                      && (String.IsNullOrWhiteSpace leg.Currency || leg.Currency = currency) then yield i |]
            |> Array.groupBy (fun i -> abs legs[i].Amount)
            |> Array.iter (fun (_, indices) -> pairRelevant ct measured legs indices decisions)

        let interval date =
            let index = Array.BinarySearch(period, date)
            if index < 0 then ~~~index else index
        for i = 0 to legs.Length - 1 do
            ct.ThrowIfCancellationRequested()
            let j = decisions[i].Counterparty
            if not (measured legs[i]) then decisions[i] <- unresolved FlowTreatment.OutsideScope
            elif j >= 0 then
                let treatment =
                    if not (measured legs[j]) then FlowTreatment.External
                    elif interval legs[i].Date = interval legs[j].Date then FlowTreatment.Internal
                    else FlowTreatment.InTransit
                decisions[i] <- { Treatment = treatment; Counterparty = j }
        decisions

    [<CompiledName("ClassifyLinked")>]
    let classifyLinked currency accounts period legs links =
        classifyLinkedWithCancellation currency accounts period legs links CancellationToken.None

    /// Broker-only observations carry no journal links.
    [<CompiledName("Classify")>]
    let classify currency accounts period legs = classifyLinked currency accounts period legs [||]
