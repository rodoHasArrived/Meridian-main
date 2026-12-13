using FluentAssertions;
using Meridian.Contracts.Treasury;
using Meridian.Instruments.MoneyMarketFunds;
using Meridian.Storage.MoneyMarket;
using Meridian.Tests.Storage;
using Meridian.TestSupport;

namespace Meridian.Tests.Treasury;

public sealed class MmfLiquidityContractTests
{
    private sealed record Fund(
        string Name, int? Wam, bool Active, MmfLiquidityState? Override, MmfLiquidityState Expected)
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    // Treasury's morning liquidity screen. Expected decisions are explicit, not calculated
    // by either backend. A hold and a maturity cap answer different questions.
    private readonly Fund[] _funds =
    [
        new("At limit", 60, true, null, MmfLiquidityState.Liquid),
        new("Beyond limit", 61, true, null, MmfLiquidityState.Restricted),
        new("Missing maturity", null, true, null, MmfLiquidityState.Liquid),
        new("Redemptions suspended", 12, true, MmfLiquidityState.Suspended, MmfLiquidityState.Suspended),
        new("Restricted despite short maturity", 5, true, MmfLiquidityState.Restricted, MmfLiquidityState.Restricted),
        new("Restricted pending data", null, true, MmfLiquidityState.Restricted, MmfLiquidityState.Restricted),
        new("Explicit release", 90, true, MmfLiquidityState.Liquid, MmfLiquidityState.Liquid),
        new("Deactivated after release", 15, false, MmfLiquidityState.Liquid, MmfLiquidityState.Inactive),
        new("Operationally inactive", 30, true, MmfLiquidityState.Inactive, MmfLiquidityState.Inactive)
    ];

    [Fact]
    public async Task Treasury_screen_in_memory_obeys_liquidity_contract()
    {
        var service = new InMemoryMoneyMarketFundService();
        foreach (var fund in _funds)
        {
            await service.RegisterAsync(fund.Id, fund.Name, "USD", "TREASURY", false, fund.Wam,
                hasLiquidityFee: true, isActive: fund.Active, liquidityStateOverride: fund.Override);
        }

        await AssertLiquidityContractAsync(service, service);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Treasury_screen_after_reopening_postgres_obeys_liquidity_contract()
    {
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_LEDGER_CONNECTION_STRING");
        var options = new MoneyMarketStoreOptions
        {
            ConnectionString = server.ConnectionString,
            Schema = server.CreateSchemaName("mmf_liquidity")
        };
        await new MoneyMarketMigrationRunner(options).EnsureMigratedAsync();
        var writer = new PostgresMoneyMarketFundStore(options);
        foreach (var fund in _funds)
        {
            await writer.UpsertFundAsync(fund.Id, fund.Name, "USD", "TREASURY", false, fund.Wam,
                true, fund.Active, DateTimeOffset.UnixEpoch, null, 1);
            if (fund.Override is { } state)
                await writer.UpsertLiquidityOverrideAsync(fund.Id, state);
        }

        var service = new PostgresMoneyMarketFundService(new PostgresMoneyMarketFundStore(options));
        await AssertLiquidityContractAsync(service, service);
    }

    private async Task AssertLiquidityContractAsync(IMoneyMarketFundService funds, IMmfLiquidityService liquidity)
    {
        foreach (var fund in _funds)
        {
            var projection = await funds.GetLiquidityAsync(fund.Id);
            projection.Should().NotBeNull();
            projection!.SecurityId.Should().Be(fund.Id);
            projection.State.Should().Be(fund.Expected, fund.Name);
            projection.WeightedAverageMaturityDays.Should().Be(fund.Wam);
            (await liquidity.GetLiquidityStateAsync(fund.Id)).Should().BeEquivalentTo(
                projection, options => options.Excluding(x => x.AsOf));
        }

        (await funds.GetLiquidityAsync(Guid.NewGuid())).Should().BeNull();
        foreach (var state in Enum.GetValues<MmfLiquidityState>())
        {
            var matches = await funds.SearchAsync(new MmfSearchQuery(LiquidityState: state, ActiveOnly: false));
            matches.Select(f => f.SecurityId).Should().BeEquivalentTo(
                _funds.Where(f => f.Expected == state).Select(f => f.Id));
        }

        var liquid = await liquidity.GetAllLiquidFundsAsync();
        liquid.Select(f => (f.SecurityId, f.WeightedAverageMaturityDays)).Should().BeEquivalentTo(
            _funds.Where(f => f.Expected == MmfLiquidityState.Liquid).Select(f => (f.Id, f.Wam)));
        liquid.Should().OnlyContain(f => f.State == MmfLiquidityState.Liquid);

        var inactive = await funds.SearchAsync(new MmfSearchQuery(LiquidityState: MmfLiquidityState.Inactive));
        inactive.Should().ContainSingle().Which.DisplayName.Should().Be("Operationally inactive");

        var shortMaturities = await funds.SearchAsync(new MmfSearchQuery(MaxWamDays: 60));
        shortMaturities.Select(f => f.DisplayName).Should().BeEquivalentTo(
            "At limit", "Redemptions suspended", "Restricted despite short maturity", "Operationally inactive");

        var capped = await funds.SearchAsync(new MmfSearchQuery(
            LiquidityState: MmfLiquidityState.Liquid, MaxWamDays: 60));
        capped.Should().ContainSingle().Which.DisplayName.Should().Be("At limit");

        var suspended = await funds.SearchAsync(new MmfSearchQuery(
            LiquidityState: MmfLiquidityState.Suspended, MaxWamDays: 60));
        suspended.Should().ContainSingle().Which.DisplayName.Should().Be("Redemptions suspended");
    }
}
