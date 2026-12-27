namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic
open System.Linq

/// Orders in which open lots can be relieved. Specific-lot selection is the caller's list,
/// and average cost depletes lots in Fifo order.
type LotReliefOrder =
    | Fifo = 0
    | Lifo = 1
    | Hifo = 2

/// The one definition of FIFO, LIFO and HIFO order for the ledger, paper trading and backtests.
[<AbstractClass; Sealed>]
type LotReliefOrdering private () =

    static let unsupported (order: LotReliefOrder) =
        raise (ArgumentOutOfRangeException(nameof order, order, "Unsupported lot relief order."))

    /// Books-of-record order: acquisition date, with same-date ties broken by ascending durable
    /// lot identity in every method. Use only where the identity is retained across runs.
    static member ByDurableIdentity<'Lot, 'Id>
        (lots: IEnumerable<'Lot>, order: LotReliefOrder, acquiredDate: Func<'Lot, DateOnly>,
         unitCost: Func<'Lot, decimal>, lotId: Func<'Lot, 'Id>, idComparer: IComparer<'Id>) : IEnumerable<'Lot> =
        match order with
        | LotReliefOrder.Fifo -> lots.OrderBy(acquiredDate).ThenBy(lotId, idComparer)
        | LotReliefOrder.Lifo -> lots.OrderByDescending(acquiredDate).ThenBy(lotId, idComparer)
        | LotReliefOrder.Hifo -> lots.OrderByDescending(unitCost).ThenBy(acquiredDate).ThenBy(lotId, idComparer)
        | _ -> unsupported order

    /// Order for simulated lots, whose identities are random per run and so cannot break ties
    /// repeatably. The exact opening time refines the acquisition date; lots opened at the same
    /// instant keep their list order (reversed for Lifo). <paramref name="lots"/> must be in opening order.
    static member ByOpeningTime<'Lot>
        (lots: IEnumerable<'Lot>, order: LotReliefOrder, openedAt: Func<'Lot, DateTimeOffset>,
         unitCost: Func<'Lot, decimal>) : IEnumerable<'Lot> =
        match order with
        | LotReliefOrder.Fifo -> lots.OrderBy(openedAt)
        | LotReliefOrder.Lifo -> Enumerable.Reverse(lots).OrderByDescending(openedAt)
        | LotReliefOrder.Hifo -> lots.OrderByDescending(unitCost).ThenBy(openedAt)
        | _ -> unsupported order
