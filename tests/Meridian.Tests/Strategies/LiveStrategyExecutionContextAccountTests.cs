using FluentAssertions;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Strategies.Live;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The live account snapshot a strategy reads must describe the book it actually holds: the
/// market values of its longs and shorts, its margin draw, and what the state proves about
/// short selling and margin, rather than fixed zeros and "not permitted".
/// </summary>
public sealed class LiveStrategyExecutionContextAccountTests
{
    [Fact]
    public void Accounts_ReportLongAndShortMarketValuesAndInferredPermissions()
    {
        var positions = new Dictionary<string, IPosition>(StringComparer.OrdinalIgnoreCase)
        {
            // Long 100 bought at 50, now worth 55: market value 5,500.
            ["AAPL"] = new ExecutionPosition("AAPL", 100, 50m, UnrealisedPnl: 500m, RealisedPnl: 0m),
            // Short 20 sold at 100, now quoted 90: market value -1,800 (a liability).
            ["TSLA"] = new ExecutionPosition("TSLA", -20, 100m, UnrealisedPnl: 200m, RealisedPnl: 0m),
        };
        var portfolio = Substitute.For<IPortfolioState>();
        portfolio.Cash.Returns(-1_000m);
        portfolio.BuyingPower.Returns(20_000m);
        portfolio.PortfolioValue.Returns(2_700m);
        portfolio.Positions.Returns(positions);
        var gateway = Substitute.For<IOrderGateway>();
        gateway.BrokerName.Returns("Paper");
        var context = new LiveStrategyExecutionContext(gateway, new LiveMarketDataCache(),
            portfolio, new HashSet<string> { "AAPL", "TSLA" });

        var account = context.Accounts.Values.Single();

        account.LongMarketValue.Should().Be(5_500m);
        account.ShortMarketValue.Should().Be(-1_800m);
        account.MarginBalance.Should().Be(-1_000m, "negative cash is a margin draw");
        account.Rules.AllowMargin.Should().BeFalse("buying power above cash is not evidence of a margin entitlement");
        account.Rules.AllowShortSelling.Should().BeTrue("an account holding a short evidently permits shorting");
    }

    [Theory]
    [InlineData(BrokerageMarginRegime.RegulationT, true, true, true)]
    [InlineData(BrokerageMarginRegime.PortfolioMargin, null, true, false)]
    [InlineData(BrokerageMarginRegime.RegulationT, false, true, false)]
    [InlineData(BrokerageMarginRegime.Cash, true, false, false)]
    [InlineData(BrokerageMarginRegime.Unknown, true, false, false)]
    public void Accounts_WithBrokerSnapshot_TakePermissionsFromTheBroker(
        BrokerageMarginRegime regime,
        bool? shortingEnabled,
        bool expectedMargin,
        bool expectedShort)
    {
        var positions = new Dictionary<string, IPosition>(StringComparer.OrdinalIgnoreCase)
        {
            // A held short is not entitlement evidence once the broker has reported the account.
            ["TSLA"] = new ExecutionPosition("TSLA", -20, 100m, UnrealisedPnl: 0m, RealisedPnl: 0m),
        };
        var portfolio = Substitute.For<IPortfolioState>();
        portfolio.Cash.Returns(10_000m);
        portfolio.BuyingPower.Returns(40_000m);
        portfolio.PortfolioValue.Returns(8_000m);
        portfolio.Positions.Returns(positions);
        var gateway = Substitute.For<IOrderGateway>();
        gateway.BrokerName.Returns("Alpaca");
        var brokerSnapshot = new BrokerageAccountSnapshotDto(
            "alpaca", "acct-1", DateTimeOffset.UtcNow, "USD", "ACTIVE", regime,
            Cash: 10_000m, Equity: 8_000m, BuyingPower: 40_000m, ShortingEnabled: shortingEnabled);
        var context = new LiveStrategyExecutionContext(gateway, new LiveMarketDataCache(),
            portfolio, new HashSet<string> { "TSLA" })
        {
            AccountSnapshotAccessor = () => brokerSnapshot
        };

        var account = context.Accounts.Values.Single();

        account.Rules.AllowMargin.Should().Be(expectedMargin);
        account.Rules.AllowShortSelling.Should().Be(expectedShort);
    }

    [Fact]
    public void Accounts_WithoutEvidence_StayConservative()
    {
        var portfolio = Substitute.For<IPortfolioState>();
        portfolio.Cash.Returns(10_000m);
        portfolio.BuyingPower.Returns(10_000m);
        portfolio.PortfolioValue.Returns(10_000m);
        portfolio.Positions.Returns(new Dictionary<string, IPosition>());
        var gateway = Substitute.For<IOrderGateway>();
        gateway.BrokerName.Returns("Paper");
        var context = new LiveStrategyExecutionContext(gateway, new LiveMarketDataCache(),
            portfolio, new HashSet<string>());

        var account = context.Accounts.Values.Single();

        account.LongMarketValue.Should().Be(0m);
        account.ShortMarketValue.Should().Be(0m);
        account.MarginBalance.Should().Be(0m);
        account.Rules.AllowMargin.Should().BeFalse();
        account.Rules.AllowShortSelling.Should().BeFalse();
    }

    [Fact]
    public void Accounts_FractionalShort_IsCountedAsShort()
    {
        // Whole-share Quantity rounds -0.5 to 0, which used to file the short's negative value
        // under long market value.
        var positions = new Dictionary<string, IPosition>(StringComparer.OrdinalIgnoreCase)
        {
            ["BRK.A"] = new ExecutionPosition("BRK.A", 0, 600_000m, UnrealisedPnl: 0m, RealisedPnl: 0m)
            {
                ExactQuantity = -0.5m
            },
        };
        var portfolio = Substitute.For<IPortfolioState>();
        portfolio.Cash.Returns(400_000m);
        portfolio.BuyingPower.Returns(400_000m);
        portfolio.PortfolioValue.Returns(100_000m);
        portfolio.Positions.Returns(positions);
        var gateway = Substitute.For<IOrderGateway>();
        gateway.BrokerName.Returns("Paper");
        var context = new LiveStrategyExecutionContext(gateway, new LiveMarketDataCache(),
            portfolio, new HashSet<string> { "BRK.A" });

        var account = context.Accounts.Values.Single();

        account.ShortMarketValue.Should().Be(-300_000m);
        account.LongMarketValue.Should().Be(0m);
        account.Rules.AllowShortSelling.Should().BeTrue();
    }
}
