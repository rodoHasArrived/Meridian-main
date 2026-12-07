using FluentAssertions;
using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// An order compared with what a brokerage gateway declares it accepts. Expected outcomes are
/// stated from the declarations themselves, not computed by the code under test.
/// </summary>
public sealed class BrokerOrderTermsTests
{
    private const string Broker = "Synthetic Broker";

    // Market, Limit, StopMarket, StopLimit; Day, GTC, IOC, FOK; no short, no fractional, no extended hours.
    private static readonly BrokerageCapabilities CashEquityOnly =
        BrokerageCapabilities.UsEquity(shortSelling: false, fractional: false, extendedHours: false);

    private static OrderRequest Order(
        OrderType type = OrderType.Limit, OrderSide side = OrderSide.Buy, decimal quantity = 10m) => new()
        {
            Symbol = "AAPL",
            Side = side,
            Type = type,
            Quantity = quantity,
            LimitPrice = 100m
        };

    [Fact]
    public void Assess_LimitDayOrder_IsAcceptedOnBothDeclaredTerms()
    {
        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order());

        findings.Select(finding => (finding.Code, finding.Status)).Should().Equal(
            (BrokerOrderTerms.OrderTypeCode, BrokerOrderTermStatus.Accepted),
            (BrokerOrderTerms.TimeInForceCode, BrokerOrderTermStatus.Accepted));
        BrokerOrderTerms.FirstNotAccepted(findings).Should().BeNull();
    }

    [Theory]
    [InlineData(OrderType.TrailingStop)]
    [InlineData(OrderType.MarketOnClose)]
    [InlineData(OrderType.LimitOnOpen)]
    public void Assess_OrderTypeOutsideDeclaration_IsNotAcceptedAndNamesWhatIs(OrderType type)
    {
        var refused = BrokerOrderTerms.FirstNotAccepted(BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(type)));

        refused.Should().NotBeNull();
        refused!.Code.Should().Be(BrokerOrderTerms.OrderTypeCode);
        refused.Message.Should().Be(
            $"Synthetic Broker does not accept order type {type}. Accepted: Market, Limit, StopMarket, StopLimit.");
    }

    [Fact]
    public void Assess_TimeInForceOutsideDeclaration_IsNotAccepted()
    {
        var dayOnly = new BrokerageCapabilities
        {
            SupportedOrderTypes = new HashSet<OrderType> { OrderType.Limit },
            SupportedTimeInForce = new HashSet<TimeInForce> { TimeInForce.Day }
        };

        var refused = BrokerOrderTerms.FirstNotAccepted(BrokerOrderTerms.Assess(
            dayOnly, Broker, Order() with { TimeInForce = TimeInForce.GoodTilCancelled }));

        refused!.Code.Should().Be(BrokerOrderTerms.TimeInForceCode);
        refused.Message.Should().Contain("Accepted: Day.");
    }

    [Fact]
    public void Assess_GatewayThatDeclaredNothing_IsNotAssessedRatherThanRefused()
    {
        var undeclared = new BrokerageCapabilities
        {
            SupportedOrderTypes = new HashSet<OrderType>(),
            SupportedTimeInForce = new HashSet<TimeInForce>()
        };

        var findings = BrokerOrderTerms.Assess(undeclared, Broker, Order());

        findings.Should().OnlyContain(finding => finding.Status == BrokerOrderTermStatus.NotAssessed);
        BrokerOrderTerms.FirstNotAccepted(findings).Should().BeNull();
    }

    [Fact]
    public void Assess_ExtendedHoursIntent_IsNotAcceptedWhereTheGatewayHasNoExtendedSession()
    {
        var extended = Order() with { SessionIntent = OrderSessionIntent.ExtendedHours };

        BrokerOrderTerms.FirstNotAccepted(BrokerOrderTerms.Assess(CashEquityOnly, Broker, extended))!
            .Code.Should().Be(BrokerOrderTerms.ExtendedHoursCode);
        BrokerOrderTerms.FirstNotAccepted(BrokerOrderTerms.Assess(
            BrokerageCapabilities.UsEquity(extendedHours: true), Broker, extended)).Should().BeNull();
    }

    [Theory]
    [InlineData(OrderSessionIntent.RegularOnly)]
    [InlineData(OrderSessionIntent.QueueNextSession)]
    public void Assess_OtherSessionIntents_SayNothingAboutExtendedHours(OrderSessionIntent intent)
    {
        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order() with { SessionIntent = intent });

        findings.Should().NotContain(finding => finding.Code == BrokerOrderTerms.ExtendedHoursCode);
    }

    [Fact]
    public void Assess_HalfShareOfAKnownShareInstrument_IsNotAccepted()
    {
        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(quantity: 0.5m),
            new BrokerOrderTermFacts(IsWholeShareInstrument: true));

        var refused = BrokerOrderTerms.FirstNotAccepted(findings);
        refused!.Code.Should().Be(BrokerOrderTerms.FractionalQuantityCode);
        refused.Message.Should().Contain("the order is for 0.5");
    }

    [Fact]
    public void Assess_FractionalQuantityOfAnUnclassifiedInstrument_IsNotAssessedAndNotRefused()
    {
        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(quantity: 0.5m));

        findings.Should().ContainSingle(finding => finding.Code == BrokerOrderTerms.FractionalQuantityCode)
            .Which.Status.Should().Be(BrokerOrderTermStatus.NotAssessed);
        BrokerOrderTerms.FirstNotAccepted(findings).Should().BeNull();
    }

    [Fact]
    public void Assess_FractionalQuantity_IsOutsideTheTermForDollarSizedOptionOrNonShareOrders()
    {
        var half = Order(quantity: 0.5m);

        foreach (var facts in new[]
        {
            new BrokerOrderTermFacts(QuantityIsUnits: false, IsWholeShareInstrument: true),
            new BrokerOrderTermFacts(IsWholeShareInstrument: true, IsOptionOrder: true),
            new BrokerOrderTermFacts(IsWholeShareInstrument: false)
        })
        {
            BrokerOrderTerms.Assess(CashEquityOnly, Broker, half, facts)
                .Should().NotContain(finding => finding.Code == BrokerOrderTerms.FractionalQuantityCode);
        }
    }

    [Fact]
    public void Assess_WholeQuantityOrFractionalGateway_SaysNothingAboutFractions()
    {
        var known = new BrokerOrderTermFacts(IsWholeShareInstrument: true);

        BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(quantity: 3.000m), known)
            .Should().NotContain(finding => finding.Code == BrokerOrderTerms.FractionalQuantityCode);
        BrokerOrderTerms.Assess(BrokerageCapabilities.UsEquity(fractional: true), Broker, Order(quantity: 0.5m), known)
            .Should().NotContain(finding => finding.Code == BrokerOrderTerms.FractionalQuantityCode);
    }

    [Fact]
    public void Assess_SellOnAGatewayWithoutShortSales_IsNotComparedWithTheDeclaration()
    {
        // No source reports units available to sell for the brokers that declare no short sales,
        // so the term is left to the account-permission check and the broker.
        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(side: OrderSide.Sell, quantity: 1_000_000m));

        findings.Should().OnlyContain(finding => finding.Status == BrokerOrderTermStatus.Accepted);
    }

    [Fact]
    public void Assess_SeveralTermsRefused_ReportsEachAndStopsAtTheFirstInFixedOrder()
    {
        var order = Order(OrderType.TrailingStop, OrderSide.Sell, 0.5m) with { SessionIntent = OrderSessionIntent.ExtendedHours };

        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, order,
            new BrokerOrderTermFacts(IsWholeShareInstrument: true));

        findings.Where(finding => finding.Status == BrokerOrderTermStatus.NotAccepted).Select(finding => finding.Code)
            .Should().Equal(
                BrokerOrderTerms.OrderTypeCode,
                BrokerOrderTerms.ExtendedHoursCode,
                BrokerOrderTerms.FractionalQuantityCode);
        BrokerOrderTerms.FirstNotAccepted(findings)!.Code.Should().Be(BrokerOrderTerms.OrderTypeCode);
    }
}
