using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.PrivateCapital;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;
using NSubstitute;
using static Meridian.Tests.FinancialOperations.PrivateCapital.FundUnitRegisterScenario;

namespace Meridian.Tests.FinancialOperations.PrivateCapital;

/// <summary>
/// The retained unit register over its real file store. Expected figures are worked by hand in
/// <see cref="FundUnitRegisterScenario"/> or beside the assertion, never taken from a calculator.
/// </summary>
public sealed class FundUnitRegisterServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fund-unit-register-" + Guid.NewGuid().ToString("N"));
    private readonly FilePrivateCapitalRecordStore _store;
    private readonly FundUnitRegisterScenario _fund;

    public FundUnitRegisterServiceTests()
    {
        _store = new FilePrivateCapitalRecordStore(_root);
        _fund = new FundUnitRegisterScenario(_store);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static decimal Units(FundUnitRegisterView view, string investor) =>
        view.Holdings.SingleOrDefault(item => item.InvestorId == investor)?.Units ?? 0m;

    [Fact]
    public async Task Dealings_AtDifferentNav_SeparateContributionsFromInvestmentGain()
    {
        var view = await _fund.BuildAsync();

        view.UnitsOutstanding.Should().Be(110_000m);
        view.LastStrikeNavPerUnit.Should().Be(11m);
        Units(view, "investor-a").Should().Be(90_000m);
        Units(view, "investor-b").Should().Be(20_000m);
        view.Holdings.Single(item => item.InvestorId == "investor-b").Ownership.Should().Be(0.1818181818m);
        view.Movements.Single(item => item.MovementId == "red-a").CashAmount.Should().Be(110_000m);

        // 200,000 came in at the second dealing and 110,000 went out at the third; only 120,000 was earned.
        var dealings = view.Activities.Where(item => item.Dealing is not null).ToArray();
        dealings.Select(item => item.InvestmentMovementSincePrior).Should().Equal(null, 0m, 120_000m);
        dealings[2].Dealing!.Strike.NetAssetsAfter.Should().Be(1_210_000m);
        view.Activities.Should().OnlyContain(item => item.Review == null);
    }

    [Fact]
    public async Task ProposedDealing_ChangesNoUnits_UntilAnotherOperatorApproves()
    {
        await _fund.OpenAsync();
        var proposed = await _fund.ProposeAsync(Dealing(Inception, 0m, Subscribe("sub-a", "investor-a", 1_000m)));
        proposed.UnitsOutstanding.Should().Be(0m);
        proposed.Movements.Should().BeEmpty();
        var id = proposed.Activities.Single().ActivityId;

        var self = () => _fund.Service.DecideAsync(_fund.Scope, Class, id, new(Guid.NewGuid(), proposed.Revision, true, "Looks right"), " MAKER ");
        await self.Should().ThrowAsync<UnauthorizedAccessException>();
        (await _fund.Service.GetAsync(_fund.Scope, Class)).Revision.Should().Be(proposed.Revision, "a refused approval leaves nothing behind");

        var second = () => _fund.ProposeAsync(Dealing(SecondDealing, 1_000m));
        await second.Should().ThrowAsync<InvalidOperationException>().WithMessage("*undecided*");

        (await _fund.ApproveOpenAsync()).UnitsOutstanding.Should().Be(100m);
    }

    [Fact]
    public async Task RejectedDealing_StaysOnRecordWithoutEffect_AndItsDateCanBeDealtAgain()
    {
        await _fund.OpenAsync();
        var proposed = await _fund.ProposeAsync(Dealing(Inception, 0m, Subscribe("sub-a", "investor-a", 1_000m)));
        var rejected = await _fund.Service.DecideAsync(_fund.Scope, Class, proposed.Activities.Single().ActivityId,
            new(Guid.NewGuid(), proposed.Revision, false, "Wrong amount"), Maker);

        rejected.Activities.Single().Status.Should().Be(FundUnitActivityStatus.Rejected);
        rejected.UnitsOutstanding.Should().Be(0m);
        (await _fund.DealAsync(Dealing(Inception, 0m, Subscribe("sub-a", "investor-a", 2_000m)))).UnitsOutstanding.Should().Be(200m);
    }

    [Fact]
    public async Task UnconfirmedSubscription_StaysPending_ThenDealsAtTheLaterPrice()
    {
        await _fund.OpenAsync();
        await _fund.DealAsync(Dealing(Inception, 0m, Subscribe("sub-a", "investor-a", 1_000m), Subscribe("sub-b", "investor-b", 600m, confirmed: false)));
        var pending = await _fund.Service.GetAsync(_fund.Scope, Class);
        pending.PendingSubscriptions.Should().ContainSingle().Which.Should().Be(new FundUnitPendingSubscription("sub-b", "investor-b", 600m, Inception));
        Units(pending, "investor-b").Should().Be(0m);

        // 1,200 over 100 units is 12, so 600 buys 50 units, not the 60 the first price would have given.
        var settled = await _fund.DealAsync(Dealing(SecondDealing, 1_200m, Subscribe("sub-b", "investor-b", 600m)));
        settled.PendingSubscriptions.Should().BeEmpty();
        settled.Activities.Should().OnlyContain(item => item.Review == null, "waiting for cash at the first dealing was right then");
        (await _fund.Service.PreviewStatementAsync(_fund.Scope, Class, new(Inception, SecondDealing))).RetentionBlockers.Should().BeEmpty();
        Units(settled, "investor-b").Should().Be(50m);
    }

    [Fact]
    public async Task MissingValuation_IsRefused_AndRetainsNothing()
    {
        await _fund.BuildAsync();
        var before = await _fund.Service.GetAsync(_fund.Scope, Class);
        var input = Dealing(RecordDate, null, Subscribe("sub-c", "investor-c", 1_000m));

        var preview = await _fund.Service.PreviewDealingAsync(_fund.Scope, Class, input);
        preview.Status.Should().Be(FundDealingStrikeStatus.Blocked);
        preview.NavPerUnit.Should().BeNull();
        preview.MissingValuationLineIds.Should().Equal("net-investments");

        var propose = () => _fund.ProposeAsync(input);
        await propose.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not zero*");
        (await _fund.Service.GetAsync(_fund.Scope, Class)).Revision.Should().Be(before.Revision);
    }

    [Fact]
    public async Task DuplicateActivity_CannotIssueUnitsTwice()
    {
        await _fund.BuildAsync();

        var sameOrder = () => _fund.ProposeAsync(Dealing(RecordDate, 1_210_000m, Subscribe("SUB-B", "investor-b", 200_000m)));
        await sameOrder.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already dealt*");

        var sameCash = () => _fund.ProposeAsync(Dealing(RecordDate, 1_210_000m,
            Subscribe("sub-new", "investor-b", 200_000m) with { CashReceiptReference = "receipt-sub-b" }));
        await sameCash.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already paid for another order*");

        var tooMany = () => _fund.ProposeAsync(Dealing(RecordDate, 1_210_000m, Redeem("red-b", "investor-b", 20_000.000001m)));
        await tooMany.Should().ThrowAsync<InvalidOperationException>().WithMessage("*holds 20000*");
    }

    [Fact]
    public async Task RepeatedCommand_IsAppliedOnce_AndItsIdentityCannotCarryOtherInput()
    {
        await _fund.OpenAsync();
        var request = new ProposeFundUnitDealingRequest(Guid.NewGuid(), 1, Dealing(Inception, 0m, Subscribe("sub-a", "investor-a", 1_000m)), "Dealing sheet");
        var first = await _fund.Service.ProposeDealingAsync(_fund.Scope, Class, request, Maker);
        var replay = await _fund.Service.ProposeDealingAsync(_fund.Scope, Class, request, Maker);
        replay.Revision.Should().Be(first.Revision).And.Be(2);
        replay.Activities.Should().ContainSingle();

        var altered = () => _fund.Service.ProposeDealingAsync(_fund.Scope, Class, request with { Rationale = "Something else" }, Maker);
        await altered.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already used*");
        var stale = () => _fund.Service.ProposeDealingAsync(_fund.Scope, Class, request with { CommandId = Guid.NewGuid() }, Maker);
        await stale.Should().ThrowAsync<InvalidOperationException>().WithMessage("*revision 2, not 1*");
    }

    [Fact]
    public async Task ConcurrentProposals_AgainstOneRevision_KeepExactlyOne()
    {
        await _fund.OpenAsync();
        var attempts = Enumerable.Range(0, 6).Select(async index =>
        {
            try
            {
                // Each attempt has its own store, as separate processes sharing the directory would.
                var service = new FundUnitRegisterService(new FilePrivateCapitalRecordStore(_root), null, _fund.Time);
                await service.ProposeDealingAsync(_fund.Scope, Class, new(Guid.NewGuid(), 1,
                    Dealing(Inception, 0m, Subscribe("sub-" + index, "investor-a", 1_000m)), "Dealing sheet"), Maker);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        });

        (await Task.WhenAll(attempts)).Count(static accepted => accepted).Should().Be(1);
        (await _fund.Service.GetAsync(_fund.Scope, Class)).Activities.Should().ContainSingle();
    }

    [Fact]
    public async Task ActivityOutOfDateOrder_IsRefused_InFavourOfACorrection()
    {
        await _fund.BuildAsync();
        await _fund.DistributeAsync();

        var before = () => _fund.ProposeAsync(Dealing(new(2026, 5, 1), 1_200_000m));
        await before.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Correct that activity*");
        var onRecordDate = () => _fund.ProposeAsync(Dealing(RecordDate, 1_199_000m, Subscribe("sub-c", "investor-c", 1_000m)));
        await onRecordDate.Should().ThrowAsync<InvalidOperationException>("a dealing on the record date would change who holds of record");
        var view = await _fund.Service.GetAsync(_fund.Scope, Class);
        var late = () => _fund.Service.ProposeDistributionAsync(_fund.Scope, Class, new(Guid.NewGuid(), view.Revision,
            new("dist-0", new(2026, 5, 1), new(2026, 5, 8), 100m, null, "late"), "late"), Maker);
        await late.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already priced without this distribution*");
    }

    [Fact]
    public async Task Statement_AcrossDealingsAndDistribution_ReconcilesToTheClassGain()
    {
        await _fund.BuildAsync();
        var distributed = await _fund.DistributeAsync();
        distributed.Activities.Single(item => item.Distribution is not null).Distribution!.Allocation.Lines
            .Select(line => (line.InvestorId, line.Amount)).Should().Equal(("investor-a", 9_000m), ("investor-b", 2_000m));

        var preview = await _fund.Service.PreviewStatementAsync(_fund.Scope, Class, new(Inception, RecordDate));

        // (1,210,000 − 11,000) ÷ 110,000 = 10.90 closing; opening is the 10.00 the first dealing struck.
        preview.OpeningNavSource.Should().Be(FundUnitRegisterNavSource.RetainedDealing);
        preview.ClosingNavSource.Should().Be(FundUnitRegisterNavSource.RetainedDistribution);
        preview.Statement.ClosingNavPerUnit.Should().Be(10.9m);
        preview.RetentionBlockers.Should().BeEmpty();
        var a = preview.Statement.Lines.Single(line => line.InvestorId == "investor-a");
        a.ClosingValue.Should().Be(981_000m);
        a.InvestmentResult.Should().Be(100_000m); // 981,000 − 1,000,000 + 110,000 + 9,000
        preview.Statement.Lines.Single(line => line.InvestorId == "investor-b").InvestmentResult.Should().Be(20_000m); // 218,000 − 200,000 + 2,000
        preview.Statement.TotalInvestmentResult.Should().Be(120_000m);
    }

    [Fact]
    public async Task Statement_WithNoRetainedPriceAtItsEnd_StaysUnavailableAndIsNotRetained()
    {
        var view = await _fund.BuildAsync();
        var input = new FundUnitRegisterStatementInput(Inception, new(2026, 7, 31));

        var preview = await _fund.Service.PreviewStatementAsync(_fund.Scope, Class, input);
        preview.ClosingNavSource.Should().Be(FundUnitRegisterNavSource.Unavailable);
        preview.Statement.TotalInvestmentResult.Should().BeNull();
        preview.RetentionBlockers.Should().NotBeEmpty();
        var retain = () => _fund.Service.RetainStatementAsync(_fund.Scope, Class, new(Guid.NewGuid(), view.Revision, input, "Period end"), Maker);
        await retain.Should().ThrowAsync<InvalidOperationException>();

        var contradicting = () => _fund.Service.PreviewStatementAsync(_fund.Scope, Class, new(Inception, RedemptionDate, null, 11.05m));
        await contradicting.Should().ThrowAsync<InvalidOperationException>().WithMessage("*contradicts the retained*");
    }

    [Fact]
    public async Task Correction_LeavesTheRetainedStatementAlone_AndNamesWhoItAffects()
    {
        await _fund.BuildAsync();
        var view = await _fund.DistributeAsync();
        var statementId = Guid.NewGuid();
        view = await _fund.Service.RetainStatementAsync(_fund.Scope, Class, new(statementId, view.Revision, new(Inception, RecordDate), "Third quarter"), Maker);
        view.Statements.Single().MatchesCurrentRegister.Should().BeTrue();
        var before = await _fund.Service.GetStatementAsync(_fund.Scope, Class, statementId);
        var knownBefore = _fund.Time.Now;
        _fund.Time.Now = knownBefore.AddDays(3);

        // Net assets on 30 June were 1,308,000, not 1,320,000: 10.90 a unit, so 10,000 units were worth 109,000.
        var original = ActivityOn(view, RedemptionDate);
        view = await _fund.DealAsync(Dealing(RedemptionDate, 1_308_000m, Redeem("red-a", "investor-a", 10_000m)) with { CorrectsActivityId = original });

        view.Movements.Single(item => item.MovementId == "red-a").CashAmount.Should().Be(109_000m);
        var replaced = view.Activities.Single(item => item.ActivityId == original);
        replaced.Status.Should().Be(FundUnitActivityStatus.Superseded);
        replaced.SupersededByActivityId.Should().Be(ActivityOn(view, RedemptionDate));
        replaced.Dealing!.Strike.NavPerUnit.Should().Be(11m, "the superseded dealing keeps its own figures");
        view.Statements.Single().MatchesCurrentRegister.Should().BeFalse();

        var after = await _fund.Service.GetStatementAsync(_fund.Scope, Class, statementId);
        after!.Retained.Should().BeEquivalentTo(before!.Retained);
        var change = after.Restatement!.Changes.Should().ContainSingle().Subject;
        change.InvestorId.Should().Be("investor-a");
        change.InvestmentResultChange.Should().Be(-1_000m);
        after.Restatement.UnchangedInvestorIds.Should().Equal("investor-b");

        var asKnown = await _fund.Service.GetAsync(_fund.Scope, Class, RecordDate, knownBefore);
        asKnown.Movements.Single(item => item.MovementId == "red-a").CashAmount.Should().Be(110_000m);
        asKnown.Activities.Should().NotContain(item => item.Status == FundUnitActivityStatus.Superseded);
    }

    [Fact]
    public async Task CorrectingAnEarlierDealing_FlagsLaterActivity_WithoutRepricingIt()
    {
        await _fund.BuildAsync();
        var view = await _fund.DistributeAsync();

        // At 10.50 B's 200,000 buys 19,047.619048 units, so 1,320,000 over 119,047.619048 units is 11.088.
        view = await _fund.DealAsync(Dealing(SecondDealing, 1_050_000m, Subscribe("sub-b", "investor-b", 200_000m)) with { CorrectsActivityId = ActivityOn(view, SecondDealing) });

        Units(view, "investor-b").Should().Be(19_047.619048m);
        view.Movements.Single(item => item.MovementId == "red-a").CashAmount.Should().Be(110_000m, "the redemption was dealt at 11 and stays so");
        var redemption = view.Activities.Single(item => item.ActivityId == ActivityOn(view, RedemptionDate));
        redemption.Review!.RetainedNavPerUnit.Should().Be(11m);
        redemption.Review.RecomputedNavPerUnit.Should().Be(11.088m);
        view.Activities.Single(item => item.Distribution is not null).Review!.Reason.Should().Contain("2 entitlement(s)");
        (await _fund.Service.PreviewStatementAsync(_fund.Scope, Class, new(Inception, RecordDate))).RetentionBlockers.Should().HaveCount(2);
        (await _fund.Service.ListAsync(_fund.Scope)).Single().ActivitiesNeedingReview.Should().Be(2);

        // Correcting the redemption in turn clears its flag.
        view = await _fund.DealAsync(Dealing(RedemptionDate, 1_320_000m, Redeem("red-a", "investor-a", 10_000m)) with { CorrectsActivityId = redemption.ActivityId });
        view.Activities.Single(item => item.ActivityId == ActivityOn(view, RedemptionDate)).Review.Should().BeNull();
        view.Movements.Single(item => item.MovementId == "red-a").CashAmount.Should().Be(110_880m);
    }

    [Fact]
    public async Task CorrectionThatWouldLeaveNegativeUnits_IsRefused()
    {
        var view = await _fund.BuildAsync();
        var reduced = () => _fund.ProposeAsync(Dealing(Inception, 0m, Subscribe("sub-a", "investor-a", 90_000m)) with { CorrectsActivityId = ActivityOn(view, Inception) });

        // 9,000 units could not cover the 10,000 redeemed in June.
        await reduced.Should().ThrowAsync<InvalidOperationException>().WithMessage("*contradicts later activity*");
        (await _fund.Service.GetAsync(_fund.Scope, Class)).Revision.Should().Be(view.Revision);
    }

    [Fact]
    public async Task Register_IsReadBackAfterRestart_ScopedToItsBook_AndRefusedWhenAltered()
    {
        var view = await _fund.BuildAsync();
        var restarted = new FundUnitRegisterService(new FilePrivateCapitalRecordStore(_root), null, _fund.Time);
        (await restarted.GetAsync(_fund.Scope, Class)).Should().BeEquivalentTo(await _fund.Service.GetAsync(_fund.Scope, Class));
        (await restarted.GetAsync(_fund.Scope, Class, SecondDealing)).UnitsOutstanding.Should().Be(120_000m);

        foreach (var foreign in new[] { _fund.Scope with { LedgerBookId = Guid.NewGuid() }, _fund.Scope with { TenantId = "tenant-2" } })
        {
            var read = () => restarted.GetAsync(foreign, Class);
            await read.Should().ThrowAsync<KeyNotFoundException>();
            (await restarted.ListAsync(foreign)).Should().BeEmpty();
        }

        var file = Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).Single();
        var text = await File.ReadAllTextAsync(file);
        text.Should().Contain("1320000");
        await File.WriteAllTextAsync(file, text.Replace("1320000", "1330000"));
        var altered = () => restarted.GetAsync(_fund.Scope, Class);
        await altered.Should().ThrowAsync<InvalidDataException>();
        var append = () => restarted.ProposeDealingAsync(_fund.Scope, Class, new(Guid.NewGuid(), view.Revision, Dealing(RecordDate, 1m), "x"), Maker);
        await append.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task WithdrawnDistribution_LeavesNoEntitlement_AndReleasesItsDate()
    {
        await _fund.BuildAsync();
        var view = await _fund.DistributeAsync();
        var id = view.Activities.Single(item => item.Distribution is not null).ActivityId;
        var proposed = await _fund.Service.ProposeWithdrawalAsync(_fund.Scope, Class, id, new(Guid.NewGuid(), view.Revision, "Declared for another class"), Maker);
        proposed.Activities.Single(item => item.ActivityId == id).Status.Should().Be(FundUnitActivityStatus.Approved, "a proposal changes nothing");

        view = await _fund.ApproveOpenAsync();
        view.Activities.Single(item => item.ActivityId == id).Status.Should().Be(FundUnitActivityStatus.Superseded);
        var statement = await _fund.Service.PreviewStatementAsync(_fund.Scope, Class, new(Inception, RecordDate, null, 11m));
        statement.Statement.TotalDistributions.Should().Be(0m);
        statement.RetentionBlockers.Should().BeEmpty();
        (await _fund.DealAsync(Dealing(RecordDate, 1_210_000m))).LastStrikeDate.Should().Be(RecordDate);

        var needed = () => _fund.Service.ProposeWithdrawalAsync(_fund.Scope, Class, ActivityOn(view, Inception), new(Guid.NewGuid(), view.Revision + 2, "x"), Maker);
        await needed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*contradicts later activity*");
    }

    [Fact]
    public async Task OrdersAndReceipts_AreUniqueAcrossTheClassesOfABook()
    {
        await _fund.BuildAsync();
        await _fund.Service.OpenAsync(_fund.Scope, new(Guid.NewGuid(), "class-b", new("Class B", 10m, Inception), "Second class"), Maker);
        foreach (var order in new[] { Subscribe("sub-a", "investor-z", 100m) with { CashReceiptReference = "fresh" }, Subscribe("sub-z", "investor-z", 100m) with { CashReceiptReference = "RECEIPT-SUB-A" } })
        {
            var act = () => _fund.Service.ProposeDealingAsync(_fund.Scope, "class-b", new(Guid.NewGuid(), 1, Dealing(Inception, 0m, order), "x"), Maker);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already dealt in class 'class-a'*");
        }
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData(" ")]
    public async Task Open_WithAnIdentifierARouteCannotCarry_IsRefused(string shareClassId)
    {
        var act = () => _fund.Service.OpenAsync(_fund.Scope, new(Guid.NewGuid(), shareClassId, new("Class", 10m, Inception), "x"), Maker);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task UndefinedValuationKind_IsRefused_RatherThanLeftOutOfNetAssets()
    {
        await _fund.OpenAsync();
        var input = Dealing(Inception, 0m) with { Valuation = [new("odd", (FundValuationLineKind)2, 5m, "synthetic")] };
        await ((Func<Task>)(() => _fund.Service.PreviewDealingAsync(_fund.Scope, Class, input))).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task DamagedClass_IsListedAsUnreadable_WithoutHidingTheOthers()
    {
        await _fund.BuildAsync();
        await _fund.Service.OpenAsync(_fund.Scope, new(Guid.NewGuid(), "class-b", new("Class B", 10m, Inception), "Second class"), Maker);
        var file = Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace("1320000", "1330000"));

        (await _fund.Service.ListAsync(_fund.Scope)).Select(item => (item.ShareClassId, item.IsReadable)).Should().Equal(("class-a", false), ("class-b", true));
        (await _fund.Service.GetAsync(_fund.Scope, "class-b")).Revision.Should().Be(1);
    }

    [Fact]
    public async Task CancelledCommand_RetainsNothing()
    {
        await _fund.OpenAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var act = () => _fund.Service.ProposeDealingAsync(_fund.Scope, Class, new(Guid.NewGuid(), 1, Dealing(Inception, 0m), "x"), Maker, cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _fund.Service.GetAsync(_fund.Scope, Class)).Revision.Should().Be(1);
    }

    [Fact]
    public async Task TieOut_SeparatesPostedUnpostedAndUnknownCapital()
    {
        var journals = Substitute.For<ILedgerJournalStore>();
        var fund = new FundUnitRegisterScenario(_store, journals);
        await fund.BuildAsync();
        var posted = Journal("sub-a", "investor-a", Inception, 1_000_000m);
        journals.QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query => query.LedgerBookId == fund.Scope.LedgerBookId), Arg.Any<CancellationToken>())
            .Returns([posted, Journal("SUB-B", "investor-b", SecondDealing, 199_000m), Journal("sub-x", "investor-x", SecondDealing, 5_000m)]);

        var tie = await fund.Service.TieOutAsync(fund.Scope, Class);

        tie.Rows.Select(row => (row.FundEventId.ToLowerInvariant(), row.Status)).Should().Equal(
            ("sub-a", FundUnitLedgerTieStatus.Matched), ("sub-b", FundUnitLedgerTieStatus.Differs),
            ("red-a", FundUnitLedgerTieStatus.NotPosted), ("sub-x", FundUnitLedgerTieStatus.NotInRegister));
        tie.RegisterNetCapital.Should().Be(1_090_000m); // 1,000,000 + 200,000 − 110,000
        tie.LedgerNetCapital.Should().Be(1_204_000m); // 1,000,000 + 199,000 + 5,000
        tie.Difference.Should().Be(114_000m);
        tie.IsTied.Should().BeFalse();

        journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(
            [posted, Journal("sub-b", "investor-b", SecondDealing, 200_000m), Journal("red-a", "investor-a", RedemptionDate, -110_000m)]);
        (await fund.Service.TieOutAsync(fund.Scope, Class)).IsTied.Should().BeTrue();

        // Posted to the wrong investor, reversed, and posted again correctly; plus an unknown event fully reversed.
        var wrong = Journal("sub-b", "investor-x", SecondDealing, 200_000m);
        var stray = Journal("sub-x", "investor-x", SecondDealing, 5_000m);
        journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(
            [posted, wrong, Reversal(wrong, "sub-b", -200_000m), Journal("sub-b", "investor-b", SecondDealing, 200_000m),
             Journal("red-a", "investor-a", RedemptionDate, -110_000m), stray, Reversal(stray, "sub-x", -5_000m)]);
        var reposted = await fund.Service.TieOutAsync(fund.Scope, Class);
        reposted.IsTied.Should().BeTrue();
        reposted.Rows.Should().HaveCount(3);
        await journals.DidNotReceiveWithAnyArgs().AppendAsync(default!, default);
    }

    private static LedgerJournalEntryRecord Reversal(LedgerJournalEntryRecord original, string fundEvent, decimal capital) =>
        Journal(fundEvent, "investor-x", SecondDealing, capital) with { PostingKind = LedgerPostingKindDto.Adjustment, SourceJournalEntryId = original.Entry.JournalEntryId };

    private static LedgerJournalEntryRecord Journal(string fundEvent, string investor, DateOnly date, decimal capital)
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var (cashDebit, cashCredit) = capital > 0m ? (capital, 0m) : (0m, -capital);
        var entry = new JournalEntry(id, at, "Synthetic capital",
        [
            new(Guid.NewGuid(), id, at, new LedgerAccount("Cash", LedgerAccountType.Asset), cashDebit, cashCredit, "Synthetic capital"),
            new(Guid.NewGuid(), id, at, new LedgerAccount("Investor Capital", LedgerAccountType.Equity), cashCredit, cashDebit, "Synthetic capital")
        ], new JournalEntryMetadata(EffectiveDate: date, FundEventId: fundEvent, FundEventType: capital > 0m ? "Subscription" : "Redemption", InvestorId: investor));
        return new(entry, Guid.NewGuid(), Guid.NewGuid(), null, null, 1, at);
    }
}
