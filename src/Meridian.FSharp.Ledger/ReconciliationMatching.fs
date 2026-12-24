namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic

type SplitSearchStatus =
    | NotFound = 0
    | Found = 1
    /// More than one split qualifies, or the candidate set was too large to rule that out.
    | Ambiguous = 2

/// Outcome of a split search. Legs index into the caller's candidate arrays, largest amount first.
[<Sealed>]
type SplitSearchResult internal (status: SplitSearchStatus, legs: int array, residual: decimal) =
    member _.Status = status
    member _.Legs = legs
    member _.Residual = residual

/// Matching decisions shared by the reconciliation engines. Results depend only on the inputs, never
/// on clocks, randomness or the order in which equal candidates arrive.
[<AbstractClass; Sealed>]
type ReconciliationMatching private () =

    static let ordinal = StringComparer.Ordinal

    static let nothing = SplitSearchResult(SplitSearchStatus.NotFound, Array.empty, 0m)
    static let ambiguous = SplitSearchResult(SplitSearchStatus.Ambiguous, Array.empty, 0m)

    /// Walks pairs already ordered best-first and takes each one whose members are all still free.
    static member SelectAssignment<'TPair>(orderedPairs: IEnumerable<'TPair>, memberKeys: Func<'TPair, IReadOnlyList<string>>) =
        let consumed = HashSet<string>(ordinal)
        let selected = List<'TPair>()

        for pair in orderedPairs do
            let keys = memberKeys.Invoke pair

            if not (keys |> Seq.exists consumed.Contains) then
                for key in keys do
                    consumed.Add key |> ignore

                selected.Add pair

        selected :> IReadOnlyList<'TPair>

    /// Finds the best group of two to maxLegs candidates, all with the target's sign, whose sum is
    /// within tolerance of the target: smallest absolute residual, then fewest legs, then the
    /// ordinally smallest sorted ids. With requireUnique, a second qualifying group or a candidate
    /// set over maxCandidates is ambiguous; without it, only the largest maxCandidates compete. A null accept
    /// approves every group; otherwise only groups it approves compete.
    static member FindSplit
        (
            target: decimal,
            ids: string array,
            amounts: decimal array,
            tolerance: decimal,
            maxLegs: int,
            maxCandidates: int,
            accept: Func<int array, bool>,
            requireUnique: bool
        ) =
        let pool =
            if target = 0m || maxLegs < 2 then
                Array.empty
            else
                let targetSign = Math.Sign target

                let sameSign =
                    [| for i in 0 .. amounts.Length - 1 do
                           if Math.Sign amounts[i] = targetSign then
                               yield i |]

                sameSign
                |> Array.sortWith (fun a b ->
                    match compare (abs amounts[b]) (abs amounts[a]) with
                    | 0 ->
                        match ordinal.Compare(ids[a], ids[b]) with
                        | 0 -> compare a b
                        | byId -> byId
                    | byAmount -> byAmount)

        if requireUnique && pool.Length > maxCandidates then
            ambiguous
        elif pool.Length < 2 then
            nothing
        else
            let pool = Array.truncate maxCandidates pool
            let sizes = pool |> Array.map (fun i -> abs amounts[i])
            let tolerance = abs tolerance
            let targetSize = abs target
            let current = Array.zeroCreate<int> (min maxLegs pool.Length)
            let best = ref Array.empty<int>
            let bestResidual = ref 0m
            let multiple = ref false

            let sortedIds (legs: int array) =
                let result = legs |> Array.map (fun i -> ids[i])
                Array.Sort(result, ordinal)
                result

            // Only asked about groups of equal size.
            let precedes left right =
                Array.compareWith (fun (a: string) b -> ordinal.Compare(a, b)) (sortedIds left) (sortedIds right) < 0

            let consider count residual =
                let couldWin =
                    requireUnique
                    || best.Value.Length = 0
                    || residual < bestResidual.Value
                    || (residual = bestResidual.Value && count <= best.Value.Length)

                if couldWin then
                    let legs = Array.init count (fun i -> pool[current[i]])

                    let wins =
                        requireUnique
                        || best.Value.Length = 0
                        || residual < bestResidual.Value
                        || count < best.Value.Length
                        || precedes legs best.Value

                    if wins && (isNull accept || accept.Invoke(Array.copy legs)) then
                        if requireUnique && best.Value.Length > 0 then
                            multiple.Value <- true
                        else
                            best.Value <- legs
                            bestResidual.Value <- residual

            // Whether the largest remaining candidates that fit the leg limit can still reach the
            // lower edge of the tolerance band.
            let canReach index count sum =
                let mutable reachable = sum

                for i in index .. min (sizes.Length - 1) (index + (current.Length - count) - 1) do
                    reachable <- reachable + sizes[i]

                reachable >= targetSize - tolerance

            // Each group is considered once, when its last leg is added. Amounts share a sign, so
            // the sum only grows and passing the upper edge of the band ends the branch.
            let rec search index count sum =
                if not multiple.Value
                   && index < pool.Length
                   && count < maxLegs
                   && sum <= targetSize + tolerance
                   && canReach index count sum then
                    current[count] <- index
                    let withLeg = sum + sizes[index]

                    if count >= 1 then
                        let residual = abs (targetSize - withLeg)

                        if residual <= tolerance then
                            consider (count + 1) residual

                    search (index + 1) (count + 1) withLeg
                    search (index + 1) count sum

            search 0 0 0m

            if multiple.Value then
                ambiguous
            elif best.Value.Length = 0 then
                nothing
            else
                let total = best.Value |> Array.fold (fun sum i -> sum + amounts[i]) 0m
                SplitSearchResult(SplitSearchStatus.Found, best.Value, target - total)
