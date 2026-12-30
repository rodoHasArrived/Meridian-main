using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed partial class FamilyOfficeAccountCoverageTests
{
    [Fact]
    public async Task Returns_CoverTheCountedAccountsAndNameTheOthers()
    {
        var household = await Household.CreateAsync();
        var first = await household.AddAsync("First", 100m, 400m);
        var second = await household.AddAsync("Second", 100m, 0m);
        await household.AddAsync("Euro", 50m, 0m, currency: "EUR");
        var bank = await household.AddAsync("Checking", 900m, 0m, type: AccountTypeDto.Bank);
        await household.AddAsync("Unassigned", 1_000m, 0m, linked: false);
        var history = new HouseholdReturnsTests.FakeHistory();
        foreach (var id in new[] { first, second })
            history.Valuations[id] = [new(Today.AddDays(-30), 100m), new(Today, 110m)];

        var returns = (await household.ReturnsAsync(history))!;

        returns.Scopes.Select(scope => (scope.ScopeKind, scope.AccountCount)).Should()
            .Equal(("Total", 2), ("Entity", 2), ("Account", 1), ("Account", 1));
        returns.Scopes.Should().OnlyContain(scope => scope.Figures[0].Value == 0.1m);
        returns.Scopes.Should().NotContain(scope => scope.ScopeId == bank.ToString("D"));
        returns.Notes.Should().HaveCount(2)
            .And.Contain(note => note.StartsWith("Bank accounts are not measured."))
            .And.Contain("2 of 3 investment accounts are counted in the total and measured. Left out: Euro.");
    }

    [Fact]
    public async Task Returns_NeedAccessToEveryInvestmentAccount()
    {
        var household = await Household.CreateAsync();
        await household.AddAsync("First", 100m, 400m);
        var second = await household.AddAsync("Second", 100m, 0m);

        (await household.ReturnsAsync(new HouseholdReturnsTests.FakeHistory(), id => id != second)).Should().BeNull();

        var unavailable = (await household.ReturnsAsync(history: null))!;
        unavailable.Scopes.Should().BeEmpty();
        unavailable.Notes.Should().ContainSingle().Which.Should().Contain("cannot be measured");
    }
}
