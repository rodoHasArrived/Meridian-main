using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Short, options, and margin-dependent orders are refused before dispatch unless the broker's
/// account snapshot shows the account is entitled to them. Unknown permissions refuse on a live
/// account and only warn on a paper account.
/// </summary>
public sealed class AccountEntitlementRuleTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 3, 14, 30, 0, TimeSpan.Zero);
    private static readonly Guid FundAccountId = Guid.NewGuid();

    [Fact]
    public async Task ShortSale_InCashAccount_IsRejectedCitingTheSnapshotTime()
    {
        var rule = Rule(Entitlements(margin: BrokerageMarginRegime.Cash, shorting: true));

        var result = await rule.EvaluateAsync(Sell("TSLA", 10m));

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.NotEntitledShortCode);
        result.RejectReason.Should().Contain("cash account").And.Contain("2026-12-03T14:30:00");
    }

    [Fact]
    public async Task ShortSale_WhenBrokerReportsShortingDisabled_IsRejected()
    {
        var rule = Rule(Entitlements(shorting: false));

        var result = await rule.EvaluateAsync(Sell("TSLA", 10m));

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.NotEntitledShortCode);
    }

    [Fact]
    public async Task ShortSale_WithUnreportedShortingOnLiveAccount_IsRejectedAsUnknown()
    {
        var rule = Rule(Entitlements(shorting: null, live: true));

        var result = await rule.EvaluateAsync(Sell("TSLA", 10m));

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.UnknownCode);
    }

    [Fact]
    public async Task ShortSale_WithUnreportedShortingOnPaperAccount_IsApprovedWithWarning()
    {
        var rule = Rule(Entitlements(shorting: null, live: false));

        var result = await rule.EvaluateAsync(Sell("TSLA", 10m));

        result.IsApproved.Should().BeTrue();
        result.Warnings.Should().ContainSingle().Which.Should().StartWith("Paper account:");
    }

    [Theory]
    [InlineData(BrokerageMarginRegime.RegulationT)]
    [InlineData(BrokerageMarginRegime.PortfolioMargin)]
    public async Task ShortSale_InEntitledMarginAccount_IsApproved(BrokerageMarginRegime regime)
    {
        var rule = Rule(Entitlements(margin: regime, shorting: true));

        var result = await rule.EvaluateAsync(Sell("TSLA", 10m));

        result.IsApproved.Should().BeTrue();
        result.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task CoveredSale_IsNotTreatedAsShort()
    {
        var rule = Rule(Entitlements(margin: BrokerageMarginRegime.Cash, shorting: false), covered: new() { ["AAPL"] = 50m });

        var result = await rule.EvaluateAsync(Sell("AAPL", 50m));

        result.IsApproved.Should().BeTrue();
    }

    [Fact]
    public async Task AmendingACoveredWorkingSell_CountsItsOwnReservationAsCoverage()
    {
        // 100 shares held, all reserved by the working sell being repriced.
        var rule = Rule(
            Entitlements(margin: BrokerageMarginRegime.Cash, shorting: false),
            covered: new() { ["AAPL"] = 0m },
            reservations: new() { ["working-sell"] = 100m });

        var result = await rule.EvaluateAsync(Sell("AAPL", 100m) with { ClientOrderId = "working-sell" });

        result.IsApproved.Should().BeTrue();
    }

    [Fact]
    public async Task AmendingAPartlyFilledCoveredSell_CountsItsFillsAsCoverage()
    {
        // 100 held, 60 sold by the working sell: 40 held and reserved, coverage credit 40 + 60.
        var rule = Rule(
            Entitlements(margin: BrokerageMarginRegime.Cash, shorting: false),
            covered: new() { ["AAPL"] = 0m },
            reservations: new() { ["working-sell"] = 100m });

        var repriced = await rule.EvaluateAsync(Sell("AAPL", 100m) with { ClientOrderId = "working-sell" });
        var increased = await rule.EvaluateAsync(Sell("AAPL", 101m) with { ClientOrderId = "working-sell" });

        repriced.IsApproved.Should().BeTrue();
        increased.Code.Should().Be(AccountEntitlementRule.NotEntitledShortCode);
    }

    [Fact]
    public async Task AmendingAWorkingSell_DoesNotBorrowAnotherOrdersReservation()
    {
        var rule = Rule(
            Entitlements(margin: BrokerageMarginRegime.Cash, shorting: false),
            covered: new() { ["AAPL"] = 0m },
            reservations: new() { ["working-sell"] = 50m, ["other-sell"] = 50m });

        var increased = await rule.EvaluateAsync(Sell("AAPL", 100m) with { ClientOrderId = "working-sell" });
        var newOrder = await rule.EvaluateAsync(Sell("AAPL", 10m));

        increased.Code.Should().Be(AccountEntitlementRule.NotEntitledShortCode);
        newOrder.Code.Should().Be(AccountEntitlementRule.NotEntitledShortCode);
    }

    [Theory]
    [InlineData("1000", 1000, 100, true)]     // $1,000 at $100 = 10 of 100 held shares
    [InlineData("true", 1000, 100, true)]     // quantity field carries the dollars
    [InlineData("20000", 1, 100, false)]      // $20,000 at $100 = 200 shares, 100 held
    [InlineData("1000", 1000, null, false)]   // no price: the share count is unknown
    public async Task NotionalSell_IsMeasuredInSharesAtTheExecutablePrice(string notional, int quantity, int? price, bool approved)
    {
        var rule = Rule(
            Entitlements(margin: BrokerageMarginRegime.Cash, shorting: false),
            covered: new() { ["AAPL"] = 100m },
            price: price);

        var result = await rule.EvaluateAsync(Sell("AAPL", quantity) with
        {
            Metadata = new Dictionary<string, string> { ["notional"] = notional }
        });

        result.IsApproved.Should().Be(approved);
        if (!approved)
            result.Code.Should().Be(AccountEntitlementRule.NotEntitledShortCode);
    }

    [Fact]
    public async Task StaleSnapshot_MakesShortEntitlementUnknown()
    {
        var rule = Rule(Entitlements(shorting: true, fresh: false, live: true));

        var result = await rule.EvaluateAsync(Sell("TSLA", 10m));

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.UnknownCode);
        result.RejectReason.Should().Contain("stale");
    }

    [Theory]
    [InlineData(1, PositionIntent.SellToOpen, true)]
    [InlineData(1, PositionIntent.BuyToOpen, false)]
    [InlineData(2, PositionIntent.BuyToOpen, true)]
    [InlineData(0, PositionIntent.SellToOpen, false)]
    public async Task OptionOrder_RequiresTheApprovalLevelForItsIntent(int approvedLevel, PositionIntent intent, bool approved)
    {
        var rule = Rule(Entitlements(optionsLevel: approvedLevel));

        var result = await rule.EvaluateAsync(Option(intent));

        result.IsApproved.Should().Be(approved);
        if (!approved)
            result.Code.Should().Be(AccountEntitlementRule.NotEntitledOptionsCode);
    }

    [Fact]
    public async Task OptionOrder_WithUnreportedLevelOnLiveAccount_IsRejectedAsUnknown()
    {
        var rule = Rule(Entitlements(optionsLevel: null, live: true));

        var result = await rule.EvaluateAsync(Option(PositionIntent.SellToOpen));

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.UnknownCode);
    }

    [Fact]
    public async Task OccSymbolWithoutContract_IsCheckedAsAnOption()
    {
        var rule = Rule(Entitlements(optionsLevel: 0));
        var order = Option(PositionIntent.BuyToOpen) with { OptionContract = null };

        var result = await rule.EvaluateAsync(order);

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.NotEntitledOptionsCode);
    }

    [Fact]
    public async Task OptionAssetClassInMetadata_IsCheckedAsAnOption()
    {
        var rule = Rule(Entitlements(optionsLevel: null, live: true));
        var order = Buy("SPXW-WEEKLY", 1m, limit: 1m) with
        {
            Metadata = new Dictionary<string, string> { ["asset_class"] = "us_option" }
        };

        var result = await rule.EvaluateAsync(order);

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.UnknownCode);
    }

    [Theory]
    [InlineData("buy_to_open")]
    [InlineData("BuyToOpen")]
    public async Task BuyToOpenIntentInMetadata_NeedsLevelTwo(string metadataIntent)
    {
        var rule = Rule(Entitlements(optionsLevel: 1));
        var order = Option(PositionIntent.BuyToOpen) with
        {
            PositionIntent = null,
            Metadata = new Dictionary<string, string> { ["position_intent"] = metadataIntent }
        };

        var result = await rule.EvaluateAsync(order);

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.NotEntitledOptionsCode);
        result.RejectReason.Should().Contain("level 2");
    }

    [Fact]
    public async Task RepricingAClosingOptionBuy_NeedsOnlyLevelOne()
    {
        // A level-1 account closing a covered call: the amendment probe carries the admitted intent.
        var rule = Rule(Entitlements(optionsLevel: 1));
        var working = new OrderState
        {
            OrderId = "closing-buy",
            Symbol = "AAPL261218C00200000",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 1m,
            FundAccountId = FundAccountId,
            OptionContract = Contract(),
            PositionIntent = PositionIntent.BuyToClose,
            Status = OrderStatus.Accepted,
            CreatedAt = AsOf
        };
        var probe = Meridian.Execution.OrderManagement.OrderRiskSizingPolicy.BuildAmendmentProbe(
            working, new OrderModification { NewLimitPrice = 1.25m });

        var result = await rule.EvaluateAsync(probe);

        result.IsApproved.Should().BeTrue();
    }

    [Theory]
    [InlineData(OrderSide.Buy, false)]
    [InlineData(OrderSide.Sell, true)]
    public async Task OptionWithoutStatedIntent_TreatsABuyAsOpeningALongOption(OrderSide side, bool approved)
    {
        var rule = Rule(Entitlements(optionsLevel: 1));
        var order = Option(PositionIntent.BuyToOpen) with { PositionIntent = null, Side = side };

        var result = await rule.EvaluateAsync(order);

        result.IsApproved.Should().Be(approved);
    }

    [Fact]
    public async Task MultiLegOptionOrder_NeedsLevelThree()
    {
        var rule = Rule(Entitlements(optionsLevel: 2));
        var order = Option(PositionIntent.BuyToOpen) with
        {
            OptionContract = null,
            Legs =
            [
                Leg(OrderSide.Buy, PositionIntent.BuyToOpen),
                Leg(OrderSide.Sell, PositionIntent.SellToOpen)
            ]
        };

        var result = await rule.EvaluateAsync(order);

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.NotEntitledOptionsCode);
        result.RejectReason.Should().Contain("level 3");
    }

    [Theory]
    [InlineData("sec_type", "OPT")]
    [InlineData("option_instrument_url", "option/123")]
    [InlineData("alpaca:asset_class", "us_option")]
    public async Task AmbiguousOptionHintsNeverWaiveEquityShortOrBorrowingChecks(string key, string value)
    {
        var rule = Rule(Entitlements(optionsLevel: 2, margin: BrokerageMarginRegime.Cash, cash: 10m, settledCash: 10m));
        var metadata = new Dictionary<string, string> { ["asset_class"] = "us_equity", [key] = value };
        var buy = await rule.EvaluateAsync(Buy("AAPL", 1m, limit: 100m) with { Metadata = metadata });
        buy.Code.Should().Be(AccountEntitlementRule.NotEntitledMarginCode);
        var sell = await rule.EvaluateAsync(Sell("AAPL", 1m) with { Metadata = metadata });
        sell.IsApproved.Should().BeFalse();
    }

    [Fact]
    public async Task BuyAboveSettledCash_InCashAccount_IsRejectedAsMargin()
    {
        var rule = Rule(Entitlements(margin: BrokerageMarginRegime.Cash, cash: 10_000m, settledCash: 4_000m));

        var result = await rule.EvaluateAsync(Buy("AAPL", 50m, limit: 100m));

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.NotEntitledMarginCode);
    }

    [Fact]
    public async Task BuyWithinSettledCash_IsApproved()
    {
        var rule = Rule(Entitlements(margin: BrokerageMarginRegime.Cash, cash: 10_000m, settledCash: 10_000m));

        var result = await rule.EvaluateAsync(Buy("AAPL", 50m, limit: 100m));

        result.IsApproved.Should().BeTrue();
    }

    [Fact]
    public async Task BuyAboveCash_InRegTAccount_IsApproved()
    {
        var rule = Rule(Entitlements(margin: BrokerageMarginRegime.RegulationT, cash: 1_000m));

        var result = await rule.EvaluateAsync(Buy("AAPL", 50m, limit: 100m));

        result.IsApproved.Should().BeTrue();
    }

    [Fact]
    public async Task TradingBlocked_RejectsAnEntitlementDependentOrder()
    {
        var rule = Rule(Entitlements(shorting: true) with { TradingBlocked = true });

        var result = await rule.EvaluateAsync(Sell("TSLA", 10m));

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.TradingBlockedCode);
    }

    [Fact]
    public async Task BrokerageSnapshotWithoutEntitlements_RejectsAShort()
    {
        var rule = Rule(entitlements: null);

        var result = await rule.EvaluateAsync(Sell("TSLA", 10m));

        result.IsApproved.Should().BeFalse();
        result.Code.Should().Be(AccountEntitlementRule.UnknownCode);
    }

    [Fact]
    public async Task NonBrokerageSnapshot_IsNotChecked()
    {
        var rule = new AccountEntitlementRule(new FixedExposureProvider(PortfolioExposureSnapshot.Empty));

        var result = await rule.EvaluateAsync(Sell("TSLA", 10m));

        result.IsApproved.Should().BeTrue();
    }

    private static AccountEntitlementRule Rule(
        BrokerageAccountEntitlements? entitlements,
        Dictionary<string, decimal>? covered = null,
        Dictionary<string, decimal>? reservations = null,
        decimal? price = null)
    {
        var snapshot = PortfolioExposureSnapshot.Empty with
        {
            AsOf = AsOf,
            IsBrokerageSnapshot = true,
            FundAccountId = FundAccountId,
            Cash = entitlements?.Cash,
            Entitlements = entitlements,
            BrokerAvailableCoveredSaleQuantities = new Dictionary<string, decimal>(
                covered ?? new Dictionary<string, decimal>(),
                StringComparer.OrdinalIgnoreCase),
            BrokerWorkingSellCoverageByOrderId = reservations ?? new Dictionary<string, decimal>()
        };
        return new AccountEntitlementRule(new FixedExposureProvider(snapshot, price));
    }

    private static BrokerageAccountEntitlements Entitlements(
        BrokerageMarginRegime margin = BrokerageMarginRegime.RegulationT,
        bool? shorting = true,
        int? optionsLevel = 2,
        bool live = true,
        bool fresh = true,
        decimal? cash = 100_000m,
        decimal? settledCash = null)
        => new(
            AsOf: AsOf,
            IsFresh: fresh,
            IsLiveAccount: live,
            MarginRegime: margin,
            ShortingEnabled: shorting,
            EffectiveOptionsLevel: optionsLevel,
            TradingBlocked: false,
            Cash: cash,
            SettledCash: settledCash);

    private static OrderRequest Sell(string symbol, decimal quantity) => new()
    {
        Symbol = symbol,
        Side = OrderSide.Sell,
        Type = OrderType.Limit,
        Quantity = quantity,
        LimitPrice = 100m,
        FundAccountId = FundAccountId
    };

    private static OrderRequest Buy(string symbol, decimal quantity, decimal limit) => new()
    {
        Symbol = symbol,
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = quantity,
        LimitPrice = limit,
        FundAccountId = FundAccountId
    };

    private static OrderRequest Option(PositionIntent intent) => new()
    {
        Symbol = "AAPL261218C00200000",
        Side = intent == PositionIntent.BuyToOpen ? OrderSide.Buy : OrderSide.Sell,
        Type = OrderType.Limit,
        Quantity = 1m,
        LimitPrice = 1m,
        PositionIntent = intent,
        OptionContract = Contract(),
        FundAccountId = FundAccountId
    };

    private static OrderLeg Leg(OrderSide side, PositionIntent intent) => new()
    {
        Symbol = "AAPL261218C00200000",
        Side = side,
        RatioQuantity = 1m,
        PositionIntent = intent,
        OptionContract = Contract()
    };

    private static OptionContractIdentity Contract() => new()
    {
        UnderlyingSymbol = "AAPL",
        ExpirationDate = new DateOnly(2026, 12, 18),
        StrikePrice = 200m,
        Right = "C"
    };

    private sealed class FixedExposureProvider(PortfolioExposureSnapshot snapshot, decimal? price = null) : IPortfolioExposureProvider
    {
        public PortfolioExposureSnapshot GetSnapshot() => snapshot;

        public decimal? TryGetReferencePrice(string symbol) => price;
    }
}
