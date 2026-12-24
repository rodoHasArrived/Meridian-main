using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Intercompany;

namespace Meridian.Tests.FinancialOperations.Intercompany;

/// <summary>
/// A lender and a borrower confirmed a 1,000,000 USD loan balance at June month-end. Settling it is a maker-checker
/// step pinned to that confirmation; netting several such pairs leaves positions that sum to zero (ADR-039).
/// Synthetic values only.
/// </summary>
public sealed class IntercompanySettlementRulesTests
{
    private static readonly DateTimeOffset At = new(2026, 7, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly MonthEnd = new(2026, 6, 30);
    private static readonly Guid Lender = Guid.Parse("a1111111-1111-1111-1111-111111111111");
    private static readonly Guid Borrower = Guid.Parse("b1111111-1111-1111-1111-111111111111");

    [Fact]
    public void AProposalPinsTheConfirmedVersionDigestAndEachSidesBalance_AndNamesTheAccountEachSideClears()
    {
        var confirmed = Confirmed();
        var instruction = Propose(confirmed, 400_000m);

        Assert.Equal((confirmed.ConfirmationId, confirmed.Version, confirmed.BalanceDigest),
            (instruction.ConfirmationId, instruction.ConfirmationVersion, instruction.ConfirmationBalanceDigest));
        Assert.Equal((IntercompanyAccountRoleDto.Receivable, IntercompanyAccountRoleDto.Payable), (instruction.PartyOne.Role, instruction.PartyTwo.Role));
        Assert.Equal((1_000_000m, "lender-cash", "borrower-cash"), (instruction.ConfirmedAmount, instruction.PartyOne.OffsetAccountNodeId, instruction.PartyTwo.OffsetAccountNodeId));
        Assert.Equal(IntercompanySettlementRules.SideDigest(confirmed.PartyOne), instruction.PartyOne.ConfirmedSideDigest);
        Assert.NotEqual(instruction.PartyOne.ConfirmedSideDigest, instruction.PartyTwo.ConfirmedSideDigest);
        Assert.Equal(IntercompanySettlementStatusDto.Proposed, instruction.Status);
    }

    [Fact]
    public void AnUnconfirmedOrMovedBalance_OrAStaleView_IsNotSettled()
    {
        var confirmed = Confirmed();
        var proposed = IntercompanyBalanceConfirmationRules.Propose(null, Guid.NewGuid(), Guid.NewGuid(), "tenant-a", "company-a", Guid.NewGuid(),
            Guid.NewGuid(), MonthEnd, Side(Lender, 1_000_000m), Side(Borrower, -1_000_000m), "ops", At);

        Assert.Contains("both sides confirmed", Refused(() => Propose(proposed, 10m)).Message);
        Assert.Contains("moved since they were confirmed", Refused(() => Propose(confirmed, 10m, currentDigest: "moved")).Message);
        Assert.Contains("changed since it was shown", Refused(() => IntercompanySettlementRules.Propose(confirmed, confirmed.BalanceDigest,
            Request(confirmed, 10m) with { ExpectedConfirmationVersion = confirmed.Version - 1 }, [], Guid.NewGuid(), "tenant-a", "company-a", "maker", At)).Message);
    }

    [Fact]
    public void CrossCurrencySettlement_IsRefusedWithTheAgreementCurrencyNamed()
    {
        var confirmed = Confirmed();
        var refusal = Refused(() => IntercompanySettlementRules.Propose(confirmed, confirmed.BalanceDigest, Request(confirmed, 10m) with { Currency = "EUR" },
            [], Guid.NewGuid(), "tenant-a", "company-a", "maker", At));
        Assert.Contains("Cross-currency settlement is not supported: settle in USD", refusal.Message);
        // A side whose book is kept in another functional currency would realise FX, which this slice does not do.
        var euroBook = Confirmed(two: Side(Borrower, -1_000_000m) with { FunctionalCurrency = "EUR", FunctionalSignedBalance = -920_000m });
        Assert.Contains("Cross-currency", Refused(() => Propose(euroBook, 10m)).Message);
    }

    [Fact]
    public void OutstandingSettlementsOfAProfile_NeverExceedTheConfirmedAmount()
    {
        var confirmed = Confirmed();
        var first = Propose(confirmed, 600_000m);
        var refusal = Refused(() => IntercompanySettlementRules.Propose(confirmed, confirmed.BalanceDigest, Request(confirmed, 400_000.01m), [first],
            Guid.NewGuid(), "tenant-a", "company-a", "maker", At));
        Assert.Contains("at most 400000 remains", refusal.Message);

        // A rejected instruction frees its amount.
        var rejected = IntercompanySettlementRules.Apply(first, Action(first, IntercompanySettlementActionDto.Reject, null, "Wrong value date"), "checker", At);
        Assert.Equal(1_000_000m, IntercompanySettlementRules.Propose(confirmed, confirmed.BalanceDigest, Request(confirmed, 1_000_000m), [rejected],
            Guid.NewGuid(), "tenant-a", "company-a", "maker", At).Amount);
        Assert.Throws<ArgumentException>(() => Propose(confirmed, 0m));
        Assert.Throws<ArgumentException>(() => IntercompanySettlementRules.Propose(confirmed, confirmed.BalanceDigest,
            Request(confirmed, 10m) with { SettlementDate = MonthEnd.AddDays(-1) }, [], Guid.NewGuid(), "tenant-a", "company-a", "maker", At));
    }

    [Fact]
    public void ASettlementPinnedToAnotherDate_IsOutstandingUntilItsJournalsAreInTheConfirmedBalance()
    {
        var june = Confirmed();
        var settled = Propose(june, 1_000_000m);
        // The same unchanged 1,000,000 confirmed again under another identity cannot be settled a second time.
        var again = Confirmed();
        Assert.NotEqual(june.ConfirmationId, again.ConfirmationId);
        Assert.Contains("at most 0 remains", Refused(() => IntercompanySettlementRules.Propose(again, again.BalanceDigest, Request(again, 1m), [settled],
            Guid.NewGuid(), "tenant-a", "company-a", "maker", At)).Message);

        // One posted side is not enough; once both settlement journals are behind the balance, what is left can be settled.
        IntercompanyBalanceConfirmationSideDto After(Guid entity, decimal amount, IntercompanyBalanceConfirmationPartyDto? party) => Side(entity, amount) with
        { JournalEntryIds = party is { } posted ? [IntercompanySettlementRules.DraftId("tenant-a", settled.InstructionId, posted)] : [Guid.NewGuid()] };
        var half = Confirmed(After(Lender, 40m, IntercompanyBalanceConfirmationPartyDto.PartyOne), After(Borrower, -40m, null));
        Assert.Single(IntercompanySettlementRules.Outstanding(half, [settled]));
        var both = Confirmed(After(Lender, 40m, IntercompanyBalanceConfirmationPartyDto.PartyOne), After(Borrower, -40m, IntercompanyBalanceConfirmationPartyDto.PartyTwo));
        Assert.Equal(40m, IntercompanySettlementRules.Propose(both, both.BalanceDigest, Request(both, 40m), [settled],
            Guid.NewGuid(), "tenant-a", "company-a", "maker", At).Amount);
    }

    [Fact]
    public void ASettlementNamesAnOffsetForAtLeastOneSide_AndAReusedRequestKeepsItsTerms()
    {
        var confirmed = Confirmed();
        Assert.Throws<ArgumentException>(() => IntercompanySettlementRules.Propose(confirmed, confirmed.BalanceDigest,
            Request(confirmed, 10m) with { PartyOneOffsetAccountNodeId = " ", PartyTwoOffsetAccountNodeId = null }, [], Guid.NewGuid(), "tenant-a", "company-a", "maker", At));
        var request = Request(confirmed, 10m);
        var retained = IntercompanySettlementRules.Propose(confirmed, confirmed.BalanceDigest, request, [], Guid.NewGuid(), "tenant-a", "company-a", "maker", At);
        IntercompanySettlementRules.RequireSameProposal(retained, request);
        Assert.Throws<InvalidOperationException>(() => IntercompanySettlementRules.RequireSameProposal(retained, request with { Amount = 11m }));
    }

    [Fact]
    public void AnApprovedSettlement_IsCancelledOnlyOnceItsJournalsAreReleased()
    {
        var approved = IntercompanySettlementRules.Apply(Propose(Confirmed(), 10m) is var proposed ? proposed : null!,
            Action(proposed, IntercompanySettlementActionDto.Approve, null), "checker", At);
        var cancel = Action(approved, IntercompanySettlementActionDto.Cancel, null, "Settled outside the group");
        Assert.Contains("live draft or a journal in effect", Refused(() => IntercompanySettlementRules.Apply(approved, cancel, "checker", At)).Message);
        Refused(() => IntercompanySettlementRules.Apply(approved, cancel with { Action = IntercompanySettlementActionDto.Reject }, "checker", At, draftsReleased: true));
        Assert.False(IntercompanySettlementRules.Apply(approved, cancel, "checker", At, draftsReleased: true).IsActive);
    }

    [Fact]
    public void TheProposerCannotApprove_EachSideApprovesOnce_AndBothSidesCompleteApproval()
    {
        var instruction = Propose(Confirmed(), 1_000_000m);
        Assert.Contains("someone other than the person who proposed it", Refused(() =>
            IntercompanySettlementRules.Apply(instruction, Action(instruction, IntercompanySettlementActionDto.Approve, IntercompanyBalanceConfirmationPartyDto.PartyOne), "maker", At)).Message);

        var lender = IntercompanySettlementRules.Apply(instruction, Action(instruction, IntercompanySettlementActionDto.Approve, IntercompanyBalanceConfirmationPartyDto.PartyOne), "lender-controller", At);
        Assert.Equal(IntercompanySettlementStatusDto.ApprovedByPartyOne, lender.Status);
        Assert.Contains("already approved", Refused(() => IntercompanySettlementRules.Apply(lender,
            Action(lender, IntercompanySettlementActionDto.Approve, IntercompanyBalanceConfirmationPartyDto.PartyOne), "lender-controller", At)).Message);
        var both = IntercompanySettlementRules.Apply(lender, Action(lender, IntercompanySettlementActionDto.Approve, IntercompanyBalanceConfirmationPartyDto.PartyTwo), "borrower-controller", At);
        Assert.Equal((IntercompanySettlementStatusDto.Approved, 3L), (both.Status, both.Version));

        // An approved settlement stands; it is corrected through its journals, not cancelled.
        Assert.Contains("approved settlement stands", Refused(() => IntercompanySettlementRules.Apply(both,
            Action(both, IntercompanySettlementActionDto.Cancel, null, "Changed plan"), "maker", At)).Message);
        // One caller holding both books approves both sides at once.
        Assert.Equal(IntercompanySettlementStatusDto.Approved, IntercompanySettlementRules.Apply(instruction,
            Action(instruction, IntercompanySettlementActionDto.Approve, null), "group-controller", At).Status);
    }

    [Fact]
    public void RejectionAndCancellationNeedAReason_AndAStaleVersionIsRefused()
    {
        var instruction = Propose(Confirmed(), 1_000m);
        Assert.Throws<ArgumentException>(() => IntercompanySettlementRules.Apply(instruction, Action(instruction, IntercompanySettlementActionDto.Reject, null), "checker", At));
        Assert.Equal(IntercompanySettlementStatusDto.Cancelled, IntercompanySettlementRules.Apply(instruction,
            Action(instruction, IntercompanySettlementActionDto.Cancel, null, "Paid outside Meridian"), "maker", At).Status);
        Assert.Contains("changed since it was shown", Refused(() => IntercompanySettlementRules.Apply(instruction,
            Action(instruction, IntercompanySettlementActionDto.Approve, null) with { ExpectedVersion = 2 }, "checker", At)).Message);
        var request = Action(instruction, IntercompanySettlementActionDto.Approve, null);
        var approved = IntercompanySettlementRules.Apply(instruction, request, "checker", At);
        Assert.True(IntercompanySettlementRules.IsReplay(approved, request.RequestId, request.Action, request.Party));
        Assert.Throws<InvalidOperationException>(() => IntercompanySettlementRules.IsReplay(approved, request.RequestId,
            IntercompanySettlementActionDto.Reject, null));
    }

    [Fact]
    public void NettingThreeEntities_GivesZeroSumPositionsAndDeterministicTransfers()
    {
        var (a, b, c) = (Guid.Parse("00000000-0000-0000-0000-00000000000a"), Guid.Parse("00000000-0000-0000-0000-00000000000b"),
            Guid.Parse("00000000-0000-0000-0000-00000000000c"));
        IReadOnlyList<IntercompanyNettingPairDto> pairs =
        [
            Pair(a, b, 100m), // B owes A 100
            Pair(b, c, 70m),  // C owes B 70
            Pair(c, a, 20.5m) // A owes C 20.50
        ];

        var (positions, transfers) = IntercompanySettlementRules.Net(pairs);

        Assert.Equal([(a, 79.5m), (b, -30m), (c, -49.5m)], positions.Select(item => (item.EntityId, item.NetPosition)));
        Assert.Equal(0m, positions.Sum(item => item.NetPosition));
        // Largest payer first: C pays A 49.50, then B pays A 30.
        Assert.Equal([(c, a, 49.5m), (b, a, 30m)], transfers.Select(item => (item.PayerEntityId, item.ReceiverEntityId, item.Amount)));
        foreach (var position in positions)
            Assert.Equal(position.NetPosition, transfers.Where(item => item.ReceiverEntityId == position.EntityId).Sum(item => item.Amount)
                - transfers.Where(item => item.PayerEntityId == position.EntityId).Sum(item => item.Amount));
        var reversed = IntercompanySettlementRules.Net([.. pairs.Reverse()]);
        Assert.Equal(transfers, reversed.Transfers);
        Assert.Equal(IntercompanySettlementRules.RunDigest(MonthEnd, MonthEnd, "USD", pairs, positions, transfers),
            IntercompanySettlementRules.RunDigest(MonthEnd, MonthEnd, "USD", [.. pairs.Reverse()], reversed.Positions, reversed.Transfers));
        Assert.Throws<InvalidOperationException>(() => IntercompanySettlementRules.Net([Pair(a, a, 1m)]));
    }

    [Fact]
    public void ANettingPermissionIsApprovedBySomeoneElse_AndOnlyOneIsOpenPerProfile()
    {
        var profile = Guid.NewGuid();
        var proposed = IntercompanySettlementRules.ProposePermission("tenant-a", "company-a", "maker", new(Guid.NewGuid(), profile, "Netting agreement signed 2026-06-01"), null, At);
        Assert.Throws<InvalidOperationException>(() => IntercompanySettlementRules.DecidePermission(proposed, "maker",
            new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Approve, 1), At));
        var active = IntercompanySettlementRules.DecidePermission(proposed, "checker", new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Approve, 1), At);
        Assert.Equal(IntercompanyNettingPermissionStatusDto.Active, active.Status);
        Assert.Throws<InvalidOperationException>(() => IntercompanySettlementRules.ProposePermission("tenant-a", "company-a", "maker",
            new(Guid.NewGuid(), profile, "Again"), active, At));
        Assert.Throws<ArgumentException>(() => IntercompanySettlementRules.DecidePermission(active, "checker",
            new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Disable, 2), At));
        Assert.Equal(IntercompanyNettingPermissionStatusDto.Disabled, IntercompanySettlementRules.DecidePermission(active, "checker",
            new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Disable, 2, "Agreement terminated"), At).Status);
    }

    [Fact]
    public void AnApprovedSettlement_IsReportedUntilTheSettledBalancesAreConfirmedAgain()
    {
        var confirmed = Confirmed();
        var instruction = Propose(confirmed, 1_000_000m);
        var approved = IntercompanySettlementRules.Apply(instruction, Action(instruction, IntercompanySettlementActionDto.Approve, null), "checker", At.AddHours(1));
        var arrangement = confirmed.AccountingArrangementId;

        var julyEnd = new DateOnly(2026, 7, 31);

        Assert.Null(IntercompanySettlementRules.SettledFinding(arrangement, julyEnd, [instruction], confirmed, confirmed.BalanceDigest));
        // The settlement is dated 3 July, so June's position is unaffected.
        Assert.Null(IntercompanySettlementRules.SettledFinding(arrangement, MonthEnd, [approved], confirmed, confirmed.BalanceDigest));
        Assert.Equal(IntercompanySettlementRules.SettledAwaitingConfirmationCode,
            IntercompanySettlementRules.SettledFinding(arrangement, julyEnd, [approved], confirmed, confirmed.BalanceDigest)!.Code);

        // Both sides confirm the settled (zero) balances after the approval.
        var settled = Confirmed(Side(Lender, 0m), Side(Borrower, 0m), At.AddHours(2));
        Assert.Null(IntercompanySettlementRules.SettledFinding(arrangement, julyEnd, [approved], settled, settled.BalanceDigest));
        Assert.NotNull(IntercompanySettlementRules.SettledFinding(arrangement, julyEnd, [approved], settled, "moved-again"));
        Assert.Equal("settled-awaiting-confirmation", IntercompanyConfirmationClosePolicyRules.Code(IntercompanySettlementRules.SettledAwaitingConfirmationCode));
        Assert.Contains("settled-awaiting-confirmation", IntercompanyConfirmationClosePolicyRules.BlockableCodes);
    }

    private static readonly Guid Arrangement = Guid.Parse("c1111111-1111-1111-1111-111111111111");

    private static IntercompanyBalanceConfirmationSideDto Side(Guid entity, decimal amount)
        => new(entity, entity == Lender ? Guid.Parse("a2222222-2222-2222-2222-222222222222") : Guid.Parse("b2222222-2222-2222-2222-222222222222"),
            "USD", amount, "USD", amount, "hash", [Guid.NewGuid()]);

    private static IntercompanyBalanceConfirmationDto Confirmed(IntercompanyBalanceConfirmationSideDto? one = null,
        IntercompanyBalanceConfirmationSideDto? two = null, DateTimeOffset? at = null)
    {
        var when = at ?? At.AddHours(-2);
        var proposed = IntercompanyBalanceConfirmationRules.Propose(null, Guid.NewGuid(), Guid.NewGuid(), "tenant-a", "company-a", Arrangement,
            Guid.NewGuid(), MonthEnd, one ?? Side(Lender, 1_000_000m), two ?? Side(Borrower, -1_000_000m), "ops", when);
        var first = IntercompanyBalanceConfirmationRules.Apply(proposed, new(Guid.NewGuid(), IntercompanyBalanceConfirmationActionDto.Confirm,
            IntercompanyBalanceConfirmationPartyDto.PartyOne, proposed.Version, proposed.BalanceDigest, null), "lender-controller", when);
        return IntercompanyBalanceConfirmationRules.Apply(first, new(Guid.NewGuid(), IntercompanyBalanceConfirmationActionDto.Confirm,
            IntercompanyBalanceConfirmationPartyDto.PartyTwo, first.Version, first.BalanceDigest, null), "borrower-controller", when);
    }

    private static ProposeIntercompanySettlementRequest Request(IntercompanyBalanceConfirmationDto confirmed, decimal amount)
        => new(Guid.NewGuid(), confirmed.ConfirmationId, confirmed.Version, confirmed.BalanceDigest, amount, "usd", new(2026, 7, 3),
            "lender-cash", "borrower-cash");

    private static IntercompanySettlementInstructionDto Propose(IntercompanyBalanceConfirmationDto confirmed, decimal amount, string? currentDigest = null)
        => IntercompanySettlementRules.Propose(confirmed, currentDigest ?? confirmed.BalanceDigest, Request(confirmed, amount), [], Guid.NewGuid(),
            "tenant-a", "company-a", "maker", At);

    private static IntercompanySettlementActionRequest Action(IntercompanySettlementInstructionDto current, IntercompanySettlementActionDto action,
        IntercompanyBalanceConfirmationPartyDto? party, string? reason = null)
        => new(Guid.NewGuid(), action, party, current.Version, reason);

    private static IntercompanyNettingPairDto Pair(Guid receivable, Guid payable, decimal amount)
        => new(Guid.NewGuid(), Guid.NewGuid(), 3, "digest", receivable, payable, amount);

    private static InvalidOperationException Refused(Func<object> action) => Assert.Throws<InvalidOperationException>(action);
}
