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

    [Theory]
    [InlineData(10, 10, BrokerOrderTermStatus.Accepted)]    // sells exactly what is held
    [InlineData(10, 25, BrokerOrderTermStatus.Accepted)]
    [InlineData(10, 9, BrokerOrderTermStatus.NotAccepted)]  // one unit short
    [InlineData(10, 0, BrokerOrderTermStatus.NotAccepted)]  // nothing held: an opening short
    public void Assess_SellOnAGatewayWithoutShortSales_DependsOnConfirmedAvailableUnits(
        int quantity, int available, BrokerOrderTermStatus expected)
    {
        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(side: OrderSide.Sell, quantity: quantity),
            new BrokerOrderTermFacts(AvailableUnits: available));

        findings.Should().ContainSingle(finding => finding.Code == BrokerOrderTerms.ShortSaleCode)
            .Which.Status.Should().Be(expected);
    }

    [Fact]
    public void Assess_SellWithUnreportedAvailableUnits_IsNotAssessed_UnknownIsNotZero()
    {
        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(side: OrderSide.Sell));

        findings.Should().ContainSingle(finding => finding.Code == BrokerOrderTerms.ShortSaleCode)
            .Which.Status.Should().Be(BrokerOrderTermStatus.NotAssessed);
        BrokerOrderTerms.FirstNotAccepted(findings).Should().BeNull();
    }

    [Fact]
    public void Assess_DollarSizedSell_CannotBeCompared_WithAvailableUnits()
    {
        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(side: OrderSide.Sell, quantity: 500m),
            new BrokerOrderTermFacts(QuantityIsUnits: false, AvailableUnits: 3m));

        findings.Should().ContainSingle(finding => finding.Code == BrokerOrderTerms.ShortSaleCode)
            .Which.Status.Should().Be(BrokerOrderTermStatus.NotAssessed);
    }

    [Fact]
    public void Assess_BuysOptionOrdersAndShortCapableGateways_SayNothingAboutShortSales()
    {
        var none = new BrokerOrderTermFacts(AvailableUnits: 0m);

        BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(side: OrderSide.Buy), none)
            .Should().NotContain(finding => finding.Code == BrokerOrderTerms.ShortSaleCode);
        BrokerOrderTerms.Assess(CashEquityOnly, Broker, Order(side: OrderSide.Sell), none with { IsOptionOrder = true })
            .Should().NotContain(finding => finding.Code == BrokerOrderTerms.ShortSaleCode);
        BrokerOrderTerms.Assess(BrokerageCapabilities.UsEquity(shortSelling: true), Broker, Order(side: OrderSide.Sell), none)
            .Should().NotContain(finding => finding.Code == BrokerOrderTerms.ShortSaleCode);
    }

    [Fact]
    public void Assess_SeveralTermsRefused_ReportsEachAndStopsAtTheFirstInFixedOrder()
    {
        var order = Order(OrderType.TrailingStop, OrderSide.Sell, 0.5m) with { SessionIntent = OrderSessionIntent.ExtendedHours };

        var findings = BrokerOrderTerms.Assess(CashEquityOnly, Broker, order,
            new BrokerOrderTermFacts(IsWholeShareInstrument: true, AvailableUnits: 0m));

        findings.Where(finding => finding.Status == BrokerOrderTermStatus.NotAccepted).Select(finding => finding.Code)
            .Should().Equal(
                BrokerOrderTerms.OrderTypeCode,
                BrokerOrderTerms.ExtendedHoursCode,
                BrokerOrderTerms.FractionalQuantityCode,
                BrokerOrderTerms.ShortSaleCode);
        BrokerOrderTerms.FirstNotAccepted(findings)!.Code.Should().Be(BrokerOrderTerms.OrderTypeCode);
    }
}
