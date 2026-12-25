using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class TreasuryAccountScopeTests
{
    private static readonly DateTimeOffset Reported = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OneBrokerAccountLinkedTwice_IsCountedOnce_AndSaid()
    {
        var older = Account(100m);
        var newer = Account(100m);
        var bank = Account(40m, AccountTypeDto.Bank);

        var scope = Resolve([older, newer, bank],
            State(older, "PA-1", "live", Reported.AddHours(-1)), State(newer, "PA-1", "live", Reported));

        scope.Counted.Should().Equal(newer, bank);
        scope.Notes.Should().ContainSingle().Which.Should().StartWith("1 account(s) repeat a broker account");
    }

    [Theory]
    [InlineData("paper")]
    [InlineData("Sandbox")]
    public void PaperMoney_IsNeverAddedToRealMoney(string environment)
    {
        var paper = Account(100_000m);
        var bank = Account(40m, AccountTypeDto.Bank);

        var scope = Resolve([paper, bank], State(paper, "PA-1", environment, Reported));

        scope.Counted.Should().Equal(bank);
        scope.Notes.Should().ContainSingle().Which.Should().Contain("paper or test");
    }

    [Fact]
    public void BankTestBalance_IsLeftOutOnceARealBalanceExists_AndLabelledWhenItIsAllThereIs()
    {
        var test = Account(5m, AccountTypeDto.Bank) with { IsTestBalance = true };
        var real = Account(40m, AccountTypeDto.Bank);

        Resolve([test, real]).Counted.Should().Equal(real);
        var alone = Resolve([test]);
        alone.Counted.Should().Equal(test);
        alone.Notes.Should().Equal("Every balance here comes from a paper or test account.");
    }

    [Fact]
    public void UnstatedEnvironment_AndDifferentAccounts_StayCounted()
    {
        var first = Account(1m);
        var second = Account(2m);

        var scope = Resolve([first, second], State(first, "PA-1", null, Reported), State(second, "PA-2", "live", Reported));

        scope.Counted.Should().Equal(first, second);
        scope.Notes.Should().BeEmpty();
    }

    // The latest report normally stands for a broker account. A row without a balance never does while
    // another link has one, because the money would drop out of every total.
    [Theory]
    [InlineData(false, false)] // Neither link has a report time, so only the account id would decide.
    [InlineData(false, true)]  // The link without a balance has the newer report.
    [InlineData(true, false)]
    public void TheLinkWithABalance_StandsForTheBrokerAccount(bool observedReported, bool emptyReported)
    {
        var observed = Account(500_000m) with { AccountId = Guid.Parse("ffffffff-0000-0000-0000-000000000001"), AccountCode = "HAS-CASH" };
        var empty = Account(0m) with { AccountId = Guid.Parse("00000000-0000-0000-0000-000000000001"), AccountCode = "EMPTY", LastSnapshotDate = null };

        var scope = Resolve([empty, observed],
            State(empty, "U-1", "live", Reported) with { ReportedAt = emptyReported ? Reported : null },
            State(observed, "U-1", "live", Reported) with { ReportedAt = observedReported ? Reported.AddHours(-1) : null });

        scope.Counted.Should().Equal(observed);
        scope.Notes.Should().Equal("1 account(s) repeat a broker account that is already counted and are left out of the totals: EMPTY (counted as HAS-CASH).");
        scope.LeftOut.Values.Should().Equal("Same broker account as HAS-CASH, which is counted.");
    }

    [Fact]
    public void WithoutReportTimes_TheLatestBalanceCounts_WhateverTheAccountIds()
    {
        var old = Account(400_000m) with { AccountId = Guid.Parse("00000000-0000-0000-0000-000000000001"), LastSnapshotDate = new DateOnly(2026, 12, 1) };
        var today = Account(500_000m) with { AccountId = Guid.Parse("ffffffff-0000-0000-0000-000000000001") };

        var scope = Resolve([old, today],
            State(old, "U-1", "live", Reported) with { ReportedAt = null }, State(today, "U-1", "live", Reported) with { ReportedAt = null });

        scope.Counted.Should().Equal(today);
    }

    [Fact]
    public void OnTheSameDay_TheBalanceOfTheLinkInForce_ComesBeforeAnEarlierLinks()
    {
        var frozen = Account(400_000m) with { AccountId = Guid.Parse("00000000-0000-0000-0000-000000000001") };
        var synced = Account(500_000m) with { AccountId = Guid.Parse("ffffffff-0000-0000-0000-000000000001") };
        var states = new[] { frozen, synced }.ToDictionary(static account => account.AccountId,
            static account => State(account, "U-1", "live", Reported) with { ReportedAt = null });

        var scope = TreasuryAccountScope.Resolve([frozen, synced],
            new TreasuryAccountEvidence(states, states, new HashSet<Guid>()) { EarlierLink = new HashSet<Guid> { frozen.AccountId } });

        scope.Counted.Should().Equal(synced);
    }

    [Fact]
    public void ARepeatOfAPaperAccount_IsNeverSaidToBeCounted()
    {
        var unstated = Account(10m) with { AccountCode = "UNSTATED" };
        var paper = Account(10m) with { AccountCode = "PAPER" };
        var bank = Account(40m, AccountTypeDto.Bank);

        var scope = Resolve([unstated, paper, bank],
            State(unstated, "PA-1", null, Reported.AddHours(-1)), State(paper, "PA-1", "paper", Reported));

        scope.Counted.Should().Equal(bank);
        scope.Notes.Should().Equal("2 paper or test account(s) are left out of the totals: UNSTATED, PAPER.");
        scope.LeftOut.Values.Should().OnlyContain(static reason => reason == "Paper or test balance, kept apart from real money.");
    }

    [Fact]
    public void APaperAccountLinkedTwice_IsLeftOutAsPaperBothTimes()
    {
        var first = Account(10m) with { AccountCode = "P-1" };
        var second = Account(10m) with { AccountCode = "P-2" };
        var bank = Account(40m, AccountTypeDto.Bank);

        var scope = Resolve([first, second, bank], State(first, "PA-1", "paper", Reported), State(second, "PA-1", "paper", Reported.AddHours(-1)));

        scope.Counted.Should().Equal(bank);
        scope.Notes.Should().Equal("2 paper or test account(s) are left out of the totals: P-1, P-2.");
    }

    private static TreasuryAccountScopeResult Resolve(FundAccountSummary[] accounts, params BrokerReportedAccountStateDto[] states)
    {
        var byAccount = states.ToDictionary(static state => state.FundAccountId);
        return TreasuryAccountScope.Resolve(accounts, new TreasuryAccountEvidence(byAccount, byAccount, new HashSet<Guid>()));
    }

    private static FundAccountSummary Account(decimal cash, AccountTypeDto type = AccountTypeDto.Brokerage)
        => new(Guid.NewGuid(), type, "A", "Synthetic", "USD", null, true, cash, 0m, cash, new DateOnly(2026, 12, 23), 0, 0, null, null, null, null);

    private static BrokerReportedAccountStateDto State(FundAccountSummary account, string external, string? environment, DateTimeOffset at)
        => BrokerReportedAccountState.NotReported(account.AccountId,
            new WorkstationBrokerageAccountLinkDto(account.AccountId, "alpaca", external, "Synthetic", at, "tests"), at) with
        { ReportedAt = at, Currency = "USD", Environment = environment };
}
