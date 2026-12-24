using FluentAssertions;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Tests;

/// <summary>Whose terms and corporate actions a replay uses when the ticker's record names more than one security.</summary>
public sealed partial class ReplayTermsRecordedLaterTests
{
    private static readonly DateOnly SplitDay = new(2020, 8, 31);

    [Theory]
    [InlineData("Equity", true)]
    [InlineData("Bond", false)]
    public async Task RetiredHolder_IsNotTheOwner_OnceTheTickerIsRecordedForAnother(string later, bool runs)
    {
        // The first company was delisted in 2015 and its ticker was never ended. The bars are the second one's.
        WriteBars("REUSE", 98m);
        var master = new FakeSecurityMaster();
        var retired = master.Add("REUSE", status: SecurityStatusDto.Inactive, endedAt: new DateOnly(2015, 1, 1));
        master.WithAction(retired, CorporateActionEventTypes.StockSplit, SplitDay, splitRatio: 4m)
            .RecordedOn(retired, new DateOnly(2012, 1, 1), (Issued, "Equity", new { }, null));
        var current = master.AddClaimant("REUSE", later);
        master.RecordedOn(current, Loaded, (Loaded, later, new { }, null)).TickerDated(current, Loaded);

        if (!runs)
        {
            await FluentActions.Awaiting(() => RunAsync(master, "REUSE", 10)).Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*2 securities*Bond*not assumed to be shares*");
            (await PreflightAsync(master, "REUSE")).Status.Should().Be(BacktestPreflightCheckStatusDto.Failed);
            return;
        }

        var result = await RunAsync(master, "REUSE", 10);
        result.EngineMetadata!.InputCoverage!.SecurityInputs!.Single().SecurityId.Should().BeNull();
        result.BiasDisclosure!.Items.Should().ContainSingle(item => item.Code == "security-owner-unknown");
        result.Snapshots[^1].Positions["REUSE"].Quantity.Should().Be(10, "the split belongs to a company that was gone");
    }

    [Fact]
    public void RetiredHolders_LastOneWins_AndMergedDuplicatesAreNotAnotherHolder()
    {
        static DateTimeOffset On(int year) => new(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        static SecurityIdentityClaimWindow Retired(Guid id, int from, int ended, Guid? into = null) =>
            new(id, false, On(from), null) { SecurityEndedAt = On(ended), MergedInto = into is { } survivor ? new(survivor, true) : null };
        var (first, second, survivor) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        SecurityIdentityClaims.InWindow([Retired(first, 2000, 2010), Retired(second, 2011, 2015)], On(2020), On(2021))
            .Should().Equal(new SecurityIdentityClaim(second, false));
        SecurityIdentityClaims.InWindow([Retired(first, 2000, 2010), new(second, true, On(2011), On(2012))], On(2020), On(2021))
            .Should().BeEmpty("the ticker passed on and was given up again");
        SecurityIdentityClaims.InWindow([Retired(first, 2000, 2010, survivor), new(survivor, true, On(2025), null)], On(2020), On(2021))
            .Should().Equal(new SecurityIdentityClaim(first, false));
    }
}
