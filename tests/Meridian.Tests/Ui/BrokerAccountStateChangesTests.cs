using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Changes = Meridian.Ui.Shared.Services.BrokerAccountStateChanges;

namespace Meridian.Tests.Ui;

/// <summary>
/// What changed at a broker between two syncs. Each test states the two reports and the expected
/// finding by hand. The rules under test: a value the broker stops reporting is its own finding and
/// never "allowed" or zero; a sync that retained no account report says nothing; balances that
/// merely move are not history; and a history that cannot be read is unknown, not empty.
/// </summary>
public sealed class BrokerAccountStateChangesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
    private static readonly Guid A = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    [Fact]
    public void ATradingBlockThatAppears_IsNarrowed_AndNeedsAttention()
    {
        var before = State(T0);
        var after = State(T0.AddHours(1)) with { TradingBlocked = true };

        var change = Changes.Compare(before, after).Should().ContainSingle().Subject;

        change.Subject.Should().Be("Trading block");
        change.Kind.Should().Be(BrokerAccountChangeKindDto.Narrowed);
        change.Previous.Should().Be("Not blocked");
        change.Current.Should().Be("Blocked");
        change.NeedsAttention.Should().BeTrue();
        change.Summary.Should().Be("Trading block: the broker reported \"Not blocked\" and now reports \"Blocked\".");
    }

    [Fact]
    public void ABlockThatIsLifted_IsWidened_AndIsNotFlagged()
    {
        var before = State(T0) with { AccountBlocked = true };
        var after = State(T0.AddHours(1));

        var change = Changes.Compare(before, after).Should().ContainSingle().Subject;

        change.Subject.Should().Be("Account block");
        change.Kind.Should().Be(BrokerAccountChangeKindDto.Widened);
        change.NeedsAttention.Should().BeFalse();
    }

    // A blocked account whose next report omits the flag has not been unblocked.
    [Fact]
    public void AFlagTheBrokerStopsReporting_IsStoppedReporting_AndNeverReadAsNotBlocked()
    {
        var before = State(T0) with { TradingBlocked = true };
        var after = State(T0.AddHours(1)) with { TradingBlocked = null };

        var change = Changes.Compare(before, after).Should().ContainSingle().Subject;

        change.Kind.Should().Be(BrokerAccountChangeKindDto.StoppedReporting);
        change.Previous.Should().Be("Blocked");
        change.Current.Should().BeNull();
        change.NeedsAttention.Should().BeTrue();
        change.Summary.Should().EndWith("Not reported is not \"Not blocked\".");
    }

    [Fact]
    public void AFlagThatStartsBeingReported_IsFlaggedOnlyWhenItIsRestrictive()
    {
        var silent = State(T0) with { TransfersBlocked = null, ShortingEnabled = null };

        var changes = Changes.Compare(silent, State(T0.AddHours(1)) with { TransfersBlocked = true, ShortingEnabled = true });

        changes.Should().HaveCount(2);
        changes.Single(change => change.Subject == "Transfer block").Should().Match<BrokerAccountChangeDto>(change =>
            change.Kind == BrokerAccountChangeKindDto.StartedReporting && change.Current == "Blocked" && change.NeedsAttention);
        changes.Single(change => change.Subject == "Short selling").Should().Match<BrokerAccountChangeDto>(change =>
            change.Kind == BrokerAccountChangeKindDto.StartedReporting && change.Current == "Enabled" && !change.NeedsAttention);
    }

    [Fact]
    public void ShortSellingWithdrawn_AndAnOptionsLevelCut_AreNarrowed_AndARaisedLevelIsWidened()
    {
        var before = State(T0) with { ShortingEnabled = true, OptionsApprovedLevel = 3, OptionsTradingLevel = 1 };
        var after = State(T0.AddHours(1)) with { ShortingEnabled = false, OptionsApprovedLevel = 2, OptionsTradingLevel = 2 };

        var changes = Changes.Compare(before, after);

        changes.Select(change => (change.Subject, change.Kind, change.NeedsAttention)).Should().Equal(
            ("Short selling", BrokerAccountChangeKindDto.Narrowed, true),
            ("Approved options level", BrokerAccountChangeKindDto.Narrowed, true),
            ("Options trading level", BrokerAccountChangeKindDto.Widened, false));
        changes[1].Summary.Should().Be("Approved options level: the broker reported level 3 and now reports level 2.");
    }

    [Fact]
    public void ARestrictionAdded_IsNarrowed_ARestrictionGoneIsWidened_AndCaseOrOrderIsNotAChange()
    {
        var before = State(T0) with { Restrictions = ["pattern_day_trader"] };

        Changes.Compare(before, State(T0.AddHours(1)) with { Restrictions = [" PATTERN_DAY_TRADER "] })
            .Should().BeEmpty("the same restriction spelled differently is the same restriction");

        var added = Changes.Compare(before, State(T0.AddHours(1)) with { Restrictions = ["pattern_day_trader", "closing_only"] })
            .Should().ContainSingle().Subject;
        added.Kind.Should().Be(BrokerAccountChangeKindDto.Narrowed);
        added.NeedsAttention.Should().BeTrue();
        added.Summary.Should().Be("Restrictions: the broker added closing_only.");

        var removed = Changes.Compare(before, State(T0.AddHours(1)) with { Restrictions = [] }).Should().ContainSingle().Subject;
        removed.Kind.Should().Be(BrokerAccountChangeKindDto.Widened);
        removed.Current.Should().BeNull();
        removed.NeedsAttention.Should().BeFalse();

        var swapped = Changes.Compare(before, State(T0.AddHours(1)) with { Restrictions = ["closing_only"] }).Should().ContainSingle().Subject;
        swapped.Kind.Should().Be(BrokerAccountChangeKindDto.Changed);
        swapped.NeedsAttention.Should().BeTrue("a new restriction is flagged whatever else was lifted");
    }

    [Fact]
    public void AStatusOrMarginTypeChange_IsReportedAsChanged_WithoutJudgingItsDirection()
    {
        var after = State(T0.AddHours(1)) with { Status = "account_updated", MarginRegime = "Cash" };

        var changes = Changes.Compare(State(T0), after);

        changes.Select(change => (change.Subject, change.Kind, change.Previous, change.Current, change.NeedsAttention)).Should().Equal(
            ("Account status", BrokerAccountChangeKindDto.Changed, "active", "account_updated", true),
            ("Margin type", BrokerAccountChangeKindDto.Changed, "RegulationT", "Cash", true));
    }

    // Equity 100,000 less maintenance 95,000 is 5,000 of room. Equity 93,800 less the same
    // requirement is -1,200. Equity 96,000 is 1,000 of room again.
    [Fact]
    public void CrossingTheMaintenanceRequirement_IsFound_InBothDirections_FromTheReportedFigures()
    {
        var above = State(T0) with { Equity = 100_000m, MaintenanceMargin = 95_000m };
        var below = State(T0.AddHours(1)) with { Equity = 93_800m, MaintenanceMargin = 95_000m };
        var recovered = State(T0.AddHours(2)) with { Equity = 96_000m, MaintenanceMargin = 95_000m };

        var fell = Changes.Compare(above, below).Should().ContainSingle().Subject;
        fell.Kind.Should().Be(BrokerAccountChangeKindDto.FellBelowMaintenance);
        fell.Previous.Should().Be("5,000.00 USD");
        fell.Current.Should().Be("-1,200.00 USD");
        fell.NeedsAttention.Should().BeTrue();

        var back = Changes.Compare(below, recovered).Should().ContainSingle().Subject;
        back.Kind.Should().Be(BrokerAccountChangeKindDto.RecoveredAboveMaintenance);
        back.Current.Should().Be("1,000.00 USD");
        back.NeedsAttention.Should().BeFalse();
    }

    [Fact]
    public void HeadroomOfExactlyZero_IsNotBelowTheRequirement()
    {
        var above = State(T0) with { Equity = 100_000m, MaintenanceMargin = 95_000m };
        var atRequirement = State(T0.AddHours(1)) with { Equity = 95_000m, MaintenanceMargin = 95_000m };

        Changes.Compare(above, atRequirement).Should().BeEmpty();
    }

    [Fact]
    public void Borrowing_IsFoundWhenItStartsAndEnds_AndAChangedAmountIsNotAChange()
    {
        var none = State(T0) with { MarginDebit = 0m };
        var owing = State(T0.AddHours(1)) with { MarginDebit = 12_500m };
        var owingMore = State(T0.AddHours(2)) with { MarginDebit = 20_000m };
        var repaid = State(T0.AddHours(3)) with { MarginDebit = 0m };

        var started = Changes.Compare(none, owing).Should().ContainSingle().Subject;
        started.Kind.Should().Be(BrokerAccountChangeKindDto.BorrowingStarted);
        started.Previous.Should().Be("0.00 USD");
        started.Current.Should().Be("12,500.00 USD");
        started.NeedsAttention.Should().BeTrue();

        Changes.Compare(owing, owingMore).Should().BeEmpty("a loan that grows is a balance, read on the borrowing panel");

        var ended = Changes.Compare(owingMore, repaid).Should().ContainSingle().Subject;
        ended.Kind.Should().Be(BrokerAccountChangeKindDto.BorrowingEnded);
        ended.NeedsAttention.Should().BeFalse();
    }

    // Interactive Brokers reports one net cash figure; a net credit cannot show a debit in another
    // currency, so its loan figure goes from a number to unknown. That is not a repayment.
    [Fact]
    public void ALoanTheFiguresCanNoLongerShow_IsStoppedReporting_AndNeverRepaid()
    {
        var owing = State(T0) with { MarginDebit = 12_500m };
        var unknown = State(T0.AddHours(1)) with { MarginDebit = null };

        var change = Changes.Compare(owing, unknown).Should().ContainSingle().Subject;

        change.Kind.Should().Be(BrokerAccountChangeKindDto.StoppedReporting);
        change.Previous.Should().Be("12,500.00 USD");
        change.Current.Should().BeNull();
        change.NeedsAttention.Should().BeTrue();
        change.Summary.Should().EndWith("Unknown is not repaid.");

        var shown = Changes.Compare(unknown, State(T0.AddHours(2)) with { MarginDebit = 0m }).Should().ContainSingle().Subject;
        shown.Kind.Should().Be(BrokerAccountChangeKindDto.StartedReporting);
        shown.NeedsAttention.Should().BeFalse();

        var appeared = Changes.Compare(unknown, State(T0.AddHours(2)) with { MarginDebit = 800m }).Should().ContainSingle().Subject;
        appeared.Kind.Should().Be(BrokerAccountChangeKindDto.BorrowingStarted);
        appeared.Previous.Should().BeNull("the earlier figures did not show a loan either way");
    }

    [Fact]
    public void AFigureTheBrokerStopsReporting_IsFound_AndIsNotAZero()
    {
        var before = State(T0) with { MaintenanceMargin = 40_000m, SettledCash = 9_000m };
        var after = State(T0.AddHours(1)) with { MaintenanceMargin = null, SettledCash = 0m };

        var change = Changes.Compare(before, after).Should().ContainSingle("a settled figure of zero is still a reported figure").Subject;

        change.Subject.Should().Be("Maintenance margin");
        change.Kind.Should().Be(BrokerAccountChangeKindDto.StoppedReporting);
        change.NeedsAttention.Should().BeTrue();
        change.Summary.Should().EndWith("Unknown is not zero.");
    }

    [Fact]
    public void AReportWithNoCurrency_ShowsTheCurrencyGone_AndNoLoanOrMaintenanceFinding()
    {
        var before = State(T0) with { MarginDebit = 0m, Equity = 100_000m, MaintenanceMargin = 95_000m };
        var after = State(T0.AddHours(1)) with { Currency = null, MarginDebit = 12_500m, Equity = 90_000m, MaintenanceMargin = 95_000m };

        var changes = Changes.Compare(before, after);

        changes.Select(change => (change.Subject, change.Kind)).Should().Equal(
            ("Reporting currency", BrokerAccountChangeKindDto.StoppedReporting),
            ("Margin borrowing", BrokerAccountChangeKindDto.StoppedReporting));
        changes.Should().NotContain(change => change.Kind == BrokerAccountChangeKindDto.BorrowingStarted
            || change.Kind == BrokerAccountChangeKindDto.FellBelowMaintenance,
            "an amount with no currency cannot be read as a loan or a shortfall");
    }

    // The snapshot's account and transfer flags default to "not blocked". A read the broker did not
    // certify complete may carry that default, so it cannot show a block was lifted.
    [Fact]
    public void ABlockThatDisappearsInAnUncertifiedRead_IsNotTakenAsLifted_UntilACertifiedReadSaysSo()
    {
        var blocked = State(T0) with { AccountBlocked = true, Restrictions = ["closing_only"] };
        var uncertified = State(T0.AddHours(1)) with { IsComplete = false };
        var certified = State(T0.AddHours(2));

        var doubtful = Changes.Compare(blocked, uncertified);

        doubtful.Select(change => (change.Subject, change.Kind, change.NeedsAttention)).Should().Equal(
            ("Account block", BrokerAccountChangeKindDto.StoppedReporting, true),
            ("Restrictions", BrokerAccountChangeKindDto.StoppedReporting, true));
        doubtful[0].Current.Should().BeNull();
        doubtful[1].Summary.Should().EndWith("The restriction is not taken as lifted.");

        // The certified read is the first to say each permissive value in a way that is relied on.
        var confirmed = Changes.Compare(uncertified, certified);
        confirmed.Select(change => (change.Subject, change.Kind, change.Current, change.NeedsAttention)).Should().Equal(
            ("Trading block", BrokerAccountChangeKindDto.StartedReporting, "Not blocked", false),
            ("Account block", BrokerAccountChangeKindDto.StartedReporting, "Not blocked", false),
            ("Transfer block", BrokerAccountChangeKindDto.StartedReporting, "Not blocked", false),
            ("Short selling", BrokerAccountChangeKindDto.StartedReporting, "Enabled", false));
    }

    [Fact]
    public void AnUncertifiedRead_StillShowsANewBlock_AndDoesNotUnsayWhatACertifiedReadSaid()
    {
        var clear = State(T0);

        Changes.Compare(clear, State(T0.AddHours(1)) with { IsComplete = false })
            .Should().BeEmpty("the broker has said nothing different");
        Changes.Compare(clear, State(T0.AddHours(1)) with { IsComplete = false, TradingBlocked = true })
            .Should().ContainSingle().Which.Kind.Should().Be(BrokerAccountChangeKindDto.Narrowed);
    }

    // Equity 40,000 against maintenance 46,500 is 6,500 short, whatever the earlier report lacked.
    [Fact]
    public void AShortfallIsSaid_EvenWhenTheEarlierReportGaveNoHeadroomFigure()
    {
        var silent = State(T0) with { Equity = 40_000m, MaintenanceMargin = null };
        var shortfall = State(T0.AddHours(1)) with { Equity = 40_000m, MaintenanceMargin = 46_500m };

        var changes = Changes.Compare(silent, shortfall);

        changes.Select(change => (change.Subject, change.Kind)).Should().Equal(
            ("Maintenance margin", BrokerAccountChangeKindDto.StartedReporting),
            ("Maintenance requirement", BrokerAccountChangeKindDto.FellBelowMaintenance));
        changes[1].Previous.Should().BeNull();
        changes[1].Current.Should().Be("-6,500.00 USD");
        changes[1].NeedsAttention.Should().BeTrue();

        var comfortable = State(T0.AddHours(1)) with { Equity = 40_000m, MaintenanceMargin = 30_000m };
        Changes.Compare(silent, comfortable).Should().ContainSingle("room with nothing to compare it with is not a recovery")
            .Which.Subject.Should().Be("Maintenance margin");
    }

    // The sync's excess-liquidity figure and equity less maintenance are differently defined.
    [Fact]
    public void HeadroomOnTwoDifferentBases_IsNeverReadAsARecovery()
    {
        var onExcess = State(T0) with { Equity = 50_000m, MaintenanceMargin = 49_950m, ExcessLiquidity = -100m };
        var onEquity = State(T0.AddHours(1)) with { Equity = 50_000m, MaintenanceMargin = 49_950m, ExcessLiquidity = null };

        var changes = Changes.Compare(onExcess, onEquity);

        changes.Should().ContainSingle().Which.Subject.Should().Be("Excess liquidity");
        changes.Should().NotContain(change => change.Kind == BrokerAccountChangeKindDto.RecoveredAboveMaintenance);
    }

    [Fact]
    public void ALoanFigureThatWasZeroAndIsNowUnknown_IsFlagged_BecauseALoanMayNowExist()
    {
        var change = Changes.Compare(State(T0) with { MarginDebit = 0m }, State(T0.AddHours(1)) with { MarginDebit = null })
            .Should().ContainSingle().Subject;

        change.Kind.Should().Be(BrokerAccountChangeKindDto.StoppedReporting);
        change.NeedsAttention.Should().BeTrue();
    }

    // A loan first seen at 5,000 grows to 50,000 and is then repaid. The row gives the 50,000 that
    // was owed at the last report before the repayment.
    [Fact]
    public void BuildLog_GivesTheAmountAtTheLastReportBeforeTheChange_NotAtTheFirst()
    {
        var history = Changes.Append(null, State(T0) with { MarginDebit = 5_000m })!;
        history = Changes.Append(history, State(T0.AddHours(6)) with { MarginDebit = 50_000m })!;
        history = Changes.Append(history, State(T0.AddHours(7)) with { MarginDebit = 0m })!;

        var log = Changes.BuildLog([new(history.Conditions[^1].State, history, Readable: true)], T0.AddHours(8));

        var transition = log.Transitions.Should().ContainSingle().Subject;
        transition.PreviousReportedAt.Should().Be(T0);
        transition.PreviousConfirmedAt.Should().Be(T0.AddHours(6));
        transition.Changes.Should().ContainSingle().Which.Previous.Should().Be("50,000.00 USD");
        log.TotalTransitionCount.Should().Be(1);
    }

    [Fact]
    public void BuildLog_ReturnsTheNewestTransitions_AndSaysHowManyThereAre()
    {
        var conditions = Enumerable.Range(0, Changes.TransitionLimit + 3)
            .Select(index => State(T0.AddMinutes(index)) with { TradingBlocked = index % 2 == 1 })
            .Select(state => new BrokerAccountConditionEntry(state, state.ReportedAt!.Value))
            .ToArray();
        var history = new BrokerAccountConditionHistory(A, "alpaca", "PA-1", "alpaca-paper", "paper", null, conditions);

        var log = Changes.BuildLog([new(conditions[^1].State, history, Readable: true)], T0.AddDays(1));

        log.TotalTransitionCount.Should().Be(Changes.TransitionLimit + 2);
        log.Transitions.Should().HaveCount(Changes.TransitionLimit);
        log.Transitions[0].ReportedAt.Should().Be(T0.AddMinutes(Changes.TransitionLimit + 2));
        log.Notes.Should().Contain($"The newest {Changes.TransitionLimit} of {Changes.TransitionLimit + 2} changes are shown.");
    }

    [Fact]
    public void BalancesThatMerelyMove_AreNotAChange()
    {
        var before = State(T0);
        var after = State(T0.AddHours(1)) with { Cash = 2_000m, Equity = 7_500m, BuyingPower = 15_000m, IsComplete = false };

        Changes.Compare(before, after).Should().BeEmpty();
    }

    // A failed sync retains no account report. It is not the broker saying everything is unknown.
    [Fact]
    public void ASyncThatRetainedNoAccountReport_SaysNothing_AndAddsNothingToTheHistory()
    {
        var blocked = State(T0) with { TradingBlocked = true };
        var failed = State(T0.AddHours(1)) with { ReportedAt = null, TradingBlocked = null, Status = null };

        Changes.Compare(blocked, failed).Should().BeEmpty();
        Changes.Compare(failed, blocked).Should().BeEmpty();
        var history = Changes.Append(null, blocked)!;
        Changes.Append(history, failed).Should().BeNull();
        Changes.Append(null, failed).Should().BeNull();
    }

    [Fact]
    public void Append_KeepsOneConditionWhileNothingChanges_AndRecordsWhenItWasLastConfirmed()
    {
        var history = Changes.Append(null, State(T0))!;
        history = Changes.Append(history, State(T0.AddMinutes(30)) with { Cash = 1_500m })!;
        history = Changes.Append(history, State(T0.AddMinutes(60)) with { Cash = 900m })!;

        var only = history.Conditions.Should().ContainSingle().Subject;
        only.State.ReportedAt.Should().Be(T0, "the condition began at the first report");
        only.State.Cash.Should().Be(1_000m, "the first report is kept as the broker gave it");
        only.LastConfirmedAt.Should().Be(T0.AddMinutes(60));

        history = Changes.Append(history, State(T0.AddMinutes(90)) with { TradingBlocked = true })!;

        history.Conditions.Should().HaveCount(2);
        history.Conditions[0].LastConfirmedAt.Should().Be(T0.AddMinutes(60));
        history.Conditions[1].State.ReportedAt.Should().Be(T0.AddMinutes(90));
        history.EarlierDropped.Should().BeFalse();
    }

    [Fact]
    public void Append_IgnoresAReplayedOrEarlierReport_AndOneDatedAheadOfItsOwnSync()
    {
        var history = Changes.Append(null, State(T0))!;
        history = Changes.Append(history, State(T0.AddMinutes(30)))!;

        Changes.Append(history, State(T0.AddMinutes(30)) with { TradingBlocked = true })
            .Should().BeNull("a report already compared is not compared again");
        Changes.Append(history, State(T0.AddMinutes(10)) with { TradingBlocked = true })
            .Should().BeNull("an earlier report cannot be placed after a later one");

        var ahead = State(T0.AddHours(8)) with { SyncedAt = T0.AddMinutes(45), TradingBlocked = true };
        Changes.Append(history, ahead).Should().BeNull(
            "a report dated eight hours ahead of its own sync would make every later report look like a replay");
    }

    [Fact]
    public void Append_DropsTheOldestConditionBeyondTheLimit_AndSaysSo()
    {
        var history = Changes.Append(null, State(T0), limit: 2)!;
        history = Changes.Append(history, State(T0.AddHours(1)) with { TradingBlocked = true }, limit: 2)!;
        history.EarlierDropped.Should().BeFalse();

        history = Changes.Append(history, State(T0.AddHours(2)), limit: 2)!;

        history.Conditions.Select(condition => condition.State.ReportedAt).Should().Equal(T0.AddHours(1), T0.AddHours(2));
        history.EarlierDropped.Should().BeTrue();
        var act = () => Changes.Append(history, State(T0.AddHours(3)), limit: 1);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void BuildLog_ListsChangesNewestFirst_WithTheWindowEachChangeHappenedIn()
    {
        var first = Changes.Append(null, State(T0))!;
        first = Changes.Append(first, State(T0.AddMinutes(30)))!;
        first = Changes.Append(first, State(T0.AddMinutes(60)) with { TradingBlocked = true })!;
        var secondStart = State(T0, B, "PA-2") with { MarginDebit = 0m };
        var second = Changes.Append(null, secondStart)!;
        second = Changes.Append(second, State(T0.AddMinutes(90), B, "PA-2") with { MarginDebit = 4_000m, IsComplete = false })!;

        var log = Changes.BuildLog(
            [
                new(first.Conditions[^1].State, first, Readable: true),
                new(second.Conditions[^1].State, second, Readable: true)
            ],
            T0.AddHours(2));

        log.Transitions.Select(transition => transition.ExternalAccountId).Should().Equal("PA-2", "PA-1");
        var block = log.Transitions[1];
        block.PreviousReportedAt.Should().Be(T0);
        block.PreviousConfirmedAt.Should().Be(T0.AddMinutes(30), "the block appeared after the 14:30 report and by the 15:00 one");
        block.ReportedAt.Should().Be(T0.AddMinutes(60));
        block.Environment.Should().Be("Paper");
        block.NeedsAttention.Should().BeTrue();
        log.Transitions[0].CurrentReadComplete.Should().BeFalse();
        log.AttentionCount.Should().Be(2);
        log.AccountsWithUnreadableHistory.Should().Be(0);
        log.Accounts.Select(account => (account.ExternalAccountId, account.RetainedConditionCount, account.EarliestReportedAt, account.LatestConfirmedAt))
            .Should().Equal(("PA-1", 2, T0, T0.AddMinutes(60)), ("PA-2", 2, T0, T0.AddMinutes(90)));
        log.Notes.Should().Contain(note => note.StartsWith("Some changes come from a read the broker did not certify complete."));
        log.Notes.Should().Contain(Changes.AuthorityNote);
    }

    [Fact]
    public void BuildLog_SaysWhenAHistoryCannotBeRead_OrHasNotStarted_AndNeverShowsEitherAsNoChange()
    {
        var log = Changes.BuildLog(
            [
                new(State(T0), History: null, Readable: false),
                new(State(T0, B, "PA-2") with { ReportedAt = null }, History: null, Readable: true)
            ],
            T0.AddHours(1));

        log.Transitions.Should().BeEmpty();
        log.AccountsWithUnreadableHistory.Should().Be(1);
        log.Accounts.Single(account => account.ExternalAccountId == "PA-1").HistoryReadable.Should().BeFalse();
        log.Accounts.Single(account => account.ExternalAccountId == "PA-2").RetainedConditionCount.Should().Be(0);
        log.Notes.Should().Contain("1 account's retained history could not be read. Changes for it are unknown, not absent.");
        log.Notes.Should().Contain(note => note.StartsWith("1 account has no answered report retained"));
    }

    // The whole path: three syncs through the real sync service, the middle one failing at the
    // broker. The block that appears on the third is found, and the failure in between is not a change.
    [Fact]
    public async Task ThreeSyncs_WithAFailedOneBetween_RetainTwoConditions_AndTheChangeSurvivesARestart()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-account-conditions-{Guid.NewGuid():N}");
        try
        {
            var clock = new SettableClock(T0);
            var adapter = new ScriptedPortfolioAdapter();
            var fundAccount = Guid.NewGuid();
            var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).BuildServiceProvider();
            BrokeragePortfolioSyncService Service() => new(
                new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "alpaca"),
                catalogs: [], portfolioAdapters: [adapter], activityAdapters: [],
                services: services, logger: NullLogger<BrokeragePortfolioSyncService>.Instance);
            var request = new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-1", "tests");
            Task<IReadOnlySet<Guid>> All(IReadOnlyCollection<Guid> ids, CancellationToken _)
                => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet());

            var sync = Service();
            adapter.Next = Snapshot(clock.Now, tradingBlocked: false);
            await sync.RunSyncAsync(fundAccount, request);

            clock.Now = T0.AddMinutes(20);
            adapter.Next = null;
            await sync.RunSyncAsync(fundAccount, request);
            var afterFailure = await sync.GetAccountChangeLogAsync(All, clock.Now);
            afterFailure.Transitions.Should().BeEmpty("a broker that did not answer has not changed anything");
            afterFailure.Accounts.Should().ContainSingle().Which.LatestConfirmedAt.Should().Be(T0);

            clock.Now = T0.AddMinutes(40);
            adapter.Next = Snapshot(clock.Now, tradingBlocked: true);
            await sync.RunSyncAsync(fundAccount, request);
            // The same report again, as a repeated sync would deliver it.
            await sync.RunSyncAsync(fundAccount, request);

            var log = await Service().GetAccountChangeLogAsync(All, clock.Now);

            var transition = log.Transitions.Should().ContainSingle("a repeated report adds no second change").Subject;
            transition.ExternalAccountId.Should().Be("PA-1");
            transition.PreviousConfirmedAt.Should().Be(T0);
            transition.ReportedAt.Should().Be(T0.AddMinutes(40));
            transition.Changes.Should().ContainSingle().Which.Summary.Should().Be(
                "Trading block: the broker reported \"Not blocked\" and now reports \"Blocked\".");
            log.AttentionCount.Should().Be(1);
            log.Accounts.Should().ContainSingle().Which.RetainedConditionCount.Should().Be(2);

            (await Service().GetAccountChangeLogAsync((_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()), clock.Now))
                .Should().Match<BrokerAccountChangeLogDto>(hidden => hidden.Transitions.Count == 0 && hidden.Accounts.Count == 0,
                    "an account the caller may not see contributes no history");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AHistoryFileThatCannotBeRead_IsReportedUnreadable_AndIsNotOverwrittenByTheNextSync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"meridian-account-conditions-{Guid.NewGuid():N}");
        try
        {
            var clock = new SettableClock(T0);
            var adapter = new ScriptedPortfolioAdapter { Next = Snapshot(T0, tradingBlocked: false) };
            var fundAccount = Guid.NewGuid();
            var sync = new BrokeragePortfolioSyncService(
                new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "alpaca"),
                catalogs: [], portfolioAdapters: [adapter], activityAdapters: [],
                services: new ServiceCollection().AddSingleton<TimeProvider>(clock).BuildServiceProvider(),
                logger: NullLogger<BrokeragePortfolioSyncService>.Instance);
            var request = new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-1", "tests");
            Task<IReadOnlySet<Guid>> All(IReadOnlyCollection<Guid> ids, CancellationToken _)
                => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet());
            await sync.RunSyncAsync(fundAccount, request);
            var file = Directory.EnumerateFiles(Path.Combine(root, "account-condition-history"), "*.json", SearchOption.AllDirectories)
                .Should().ContainSingle().Subject;
            await File.WriteAllTextAsync(file, "{ not json");

            clock.Now = T0.AddMinutes(10);
            adapter.Next = Snapshot(clock.Now, tradingBlocked: true);
            await sync.RunSyncAsync(fundAccount, request);

            (await File.ReadAllTextAsync(file)).Should().Be("{ not json", "an unreadable history may still be recoverable");
            var log = await sync.GetAccountChangeLogAsync(All, clock.Now);
            log.AccountsWithUnreadableHistory.Should().Be(1);
            log.Transitions.Should().BeEmpty();
            log.Accounts.Should().ContainSingle().Which.HistoryReadable.Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    // ---- Fixtures ----

    private static BrokerReportedAccountStateDto State(DateTimeOffset reportedAt, Guid? fundAccountId = null, string externalAccountId = "PA-1")
        => new(
            fundAccountId ?? A, "alpaca", externalAccountId, "alpaca-paper", SyncedAt: reportedAt.AddSeconds(20), ReportedAt: reportedAt,
            Status: "active", MarginRegime: "RegulationT", TradingBlocked: false, AccountBlocked: false,
            TransfersBlocked: false, ShortingEnabled: true, OptionsApprovedLevel: 2, OptionsTradingLevel: 2,
            Restrictions: [], Currency: "USD", Cash: 1_000m, Equity: 5_000m, BuyingPower: 10_000m,
            MarginDebit: null, MaintenanceMargin: null, ExcessLiquidity: null, IsComplete: true, CompletenessIssues: [])
        { Environment = "paper" };

    private static BrokeragePortfolioSnapshotDto Snapshot(DateTimeOffset asOf, bool tradingBlocked)
        => new(
            new BrokerageExternalAccountDto("alpaca", "PA-1", "PA-1", "active", "USD", asOf),
            new BrokerageBalanceSnapshotDto(1_000m, 5_000m, 10_000m, "USD"),
            [],
            asOf,
            AccountSnapshot: new BrokerageAccountSnapshotDto("alpaca", "PA-1", asOf, "USD", "active",
                BrokerageMarginRegime.RegulationT, Cash: 1_000m, Equity: 5_000m, BuyingPower: 10_000m,
                TradingBlocked: tradingBlocked),
            IsComplete: true);

    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Returns the scripted snapshot, or fails as an unreachable broker would when none is set.</summary>
    private sealed class ScriptedPortfolioAdapter : IBrokeragePortfolioSync
    {
        public BrokeragePortfolioSnapshotDto? Next { get; set; }

        public string ProviderId => "alpaca";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
            => Next is { } snapshot
                ? Task.FromResult(snapshot)
                : Task.FromException<BrokeragePortfolioSnapshotDto>(new HttpRequestException("The broker did not answer."));
    }
}
