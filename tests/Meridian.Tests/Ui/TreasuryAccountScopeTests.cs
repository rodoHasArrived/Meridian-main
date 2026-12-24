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

    private static TreasuryAccountScopeResult Resolve(FundAccountSummary[] accounts, params BrokerReportedAccountStateDto[] states)
        => TreasuryAccountScope.Resolve(accounts, states.ToDictionary(static state => state.FundAccountId));

    private static FundAccountSummary Account(decimal cash, AccountTypeDto type = AccountTypeDto.Brokerage)
        => new(Guid.NewGuid(), type, "A", "Synthetic", "USD", null, true, cash, 0m, cash, new DateOnly(2026, 12, 23), 0, 0, null, null, null, null);

    private static BrokerReportedAccountStateDto State(FundAccountSummary account, string external, string? environment, DateTimeOffset at)
        => BrokerReportedAccountState.NotReported(account.AccountId,
            new WorkstationBrokerageAccountLinkDto(account.AccountId, "alpaca", external, "Synthetic", at, "tests"), at) with
        { ReportedAt = at, Currency = "USD", Environment = environment };
}
