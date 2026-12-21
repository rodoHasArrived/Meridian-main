module Meridian.FSharp.Tests.LedgerReversalPropertyTests

open System
open Xunit
open FsCheck
open FsUnit.Xunit
open Meridian.Ledger

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(200).WithReplay(Some { Rnd = Rnd(20261217UL); Size = None })

let private timestamp = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
let private policy = LedgerPolicy.Trading("USD")
let private cash = policy.Chart.Resolve(LedgerAccountRole.Cash, null, (null: string))
let private income = policy.Chart.Resolve(LedgerAccountRole.CashInterestIncome, null, (null: string))
let private identity kind index = Guid(kind * 1000 + index + 1, 0s, 0s, Array.zeroCreate<byte> 8)

let private journal index cents =
    let id = identity 1 index
    let at = timestamp.AddDays(float (index / 2))
    let amount = decimal (abs (int64 cents) % 100000L + 1L) / 100m
    let debit, credit = if cents >= 0 then amount, 0m else 0m, amount
    let description = "Synthetic interest"
    let lines =
        [|
            LedgerEntry(identity 2 index, id, at, cash, debit, credit, description, null, policy.FunctionalAmount(debit, credit))
            LedgerEntry(identity 3 index, id, at, income, credit, debit, description, null, policy.FunctionalAmount(credit, debit))
        |]
    JournalEntry(id, at, description, lines), debit - credit

[<Fact>]
let ``Generated interest histories and reversals conserve cash through reconstruction`` () =
    let property (seeds: int array) =
        let inputs = if seeds.Length = 0 then [| 0 |] else seeds |> Array.truncate 25
        let ledger = Ledger(policy)
        let originals = inputs |> Array.mapi journal
        for entry, _ in Array.rev originals do ledger.Post(entry)

        let expected = originals |> Array.sumBy snd
        ledger.GetBalance(cash) |> should equal expected
        ledger.GetBalance(income) |> should equal expected

        let reversals =
            originals
            |> Array.mapi (fun index (original, _) ->
                LedgerJournalReversal.Reverse(original, identity 4 index, timestamp.AddDays(float (100 + index)), "synthetic correction"))
        for index = 0 to reversals.Length - 1 do
            let original = fst originals[index]
            let reversal = reversals[index]
            reversal.Metadata.Tags[LedgerJournalReversal.ReversalOfTag] |> should equal (original.JournalEntryId.ToString("D"))
            ledger.Post(reversal)

        for index = 0 to originals.Length - 1 do
            let at = timestamp.AddDays(float (index / 2))
            let expectedAtDate = originals |> Array.filter (fun (entry, _) -> entry.Timestamp <= at) |> Array.sumBy snd
            ledger.GetBalanceAsOf(cash, at) |> should equal expectedAtDate
            ledger.GetBalanceAsOf(income, at) |> should equal expectedAtDate

        for index = 0 to reversals.Length - 1 do
            let expectedAfterReversal = expected - (originals |> Array.take (index + 1) |> Array.sumBy snd)
            let at = timestamp.AddDays(float (100 + index))
            ledger.GetBalanceAsOf(cash, at) |> should equal expectedAfterReversal
            ledger.GetBalanceAsOf(income, at) |> should equal expectedAfterReversal

        ledger.GetBalance(cash) |> should equal 0m
        ledger.GetBalance(income) |> should equal 0m
        ledger.JournalEntryCount |> should equal (originals.Length * 2)

        let expectedOrder =
            originals
            |> Array.mapi (fun index (entry, _) -> index, entry.JournalEntryId)
            |> Array.sortBy (fun (index, _) -> index / 2, -index)
            |> Array.map snd
        let journalIds (book: Ledger) = book.Journal |> Seq.map (fun entry -> entry.JournalEntryId) |> Seq.toArray
        let lineIds (book: Ledger) = book.Journal |> Seq.collect (fun entry -> entry.Lines) |> Seq.map (fun line -> line.EntryId) |> Seq.toArray
        journalIds ledger |> should equal (Array.append expectedOrder (reversals |> Array.map (fun entry -> entry.JournalEntryId)))

        let rebuilt = Ledger(policy)
        for entry in ledger.Journal do rebuilt.Post(entry)
        rebuilt.GetBalance(cash) |> should equal 0m
        rebuilt.GetBalance(income) |> should equal 0m
        rebuilt.JournalEntryCount |> should equal ledger.JournalEntryCount
        journalIds rebuilt |> should equal (journalIds ledger)
        lineIds rebuilt |> should equal (lineIds ledger)

        let duplicateRejected =
            try
                rebuilt.Post(fst originals[0])
                false
            with :? LedgerValidationException -> true
        duplicateRejected |> should equal true
        rebuilt.GetBalance(cash) |> should equal 0m
        rebuilt.JournalEntryCount |> should equal ledger.JournalEntryCount

    Check.One(config, property)

[<Fact>]
let ``Balanced but incorrect correction leaves a detectable cash discrepancy`` () =
    let ledger = Ledger(policy)
    let original, _ = journal 0 0
    let reversal = LedgerJournalReversal.Reverse(original, identity 4 0, timestamp.AddDays(1), "synthetic correction")
    let wrongAmount = 0.02m
    let incorrectCorrection =
        JournalEntry(reversal.JournalEntryId, reversal.Timestamp, reversal.Description,
            [|
                LedgerEntry(reversal.Lines[0].EntryId, reversal.JournalEntryId, reversal.Timestamp, cash, 0m, wrongAmount,
                    reversal.Description, null, policy.FunctionalAmount(0m, wrongAmount))
                LedgerEntry(reversal.Lines[1].EntryId, reversal.JournalEntryId, reversal.Timestamp, income, wrongAmount, 0m,
                    reversal.Description, null, policy.FunctionalAmount(wrongAmount, 0m))
            |], reversal.Metadata)

    original.IsBalanced |> should equal true
    incorrectCorrection.IsBalanced |> should equal true
    incorrectCorrection.Metadata.Tags[LedgerJournalReversal.ReversalOfTag] |> should equal (original.JournalEntryId.ToString("D"))
    ledger.Post(original)
    ledger.Post(incorrectCorrection)

    ledger.GetBalance(cash) |> should equal -0.01m
    ledger.GetBalance(income) |> should equal -0.01m
