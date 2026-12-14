using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using PaperTradingGateway = Meridian.Execution.PaperTradingGateway;

namespace Meridian.Tests.Execution;

/// <summary>
/// Order validation and acceptance rules of the paper <see cref="IExecutionGateway"/>, the only
/// paper matcher a host composes. Pre-flight (<c>ValidateOrderAsync</c>) and submission must agree.
/// </summary>
public sealed class PaperTradingGatewayTests
{
    [Fact]
    public async Task ValidateOrderAsync_RejectsStopLimitWithoutPrices()
    {
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        var request = new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.StopLimit,
            Quantity = 10,
            StopPrice = 401m
        };

        var result = await gateway.ValidateOrderAsync(request, CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("limit price");
    }

    [Fact]
    public async Task SubmitOrderAsync_RefusesWhatValidationRefuses()
    {
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        var request = new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.StopMarket,
            Quantity = 10
        };

        var validation = await gateway.ValidateOrderAsync(request, CancellationToken.None);
        Func<Task> submit = async () => await gateway.SubmitOrderAsync(request);

        validation.IsValid.Should().BeFalse();
        await submit.Should().ThrowAsync<InvalidOperationException>().WithMessage(validation.Reason!);
    }

    [Fact]
    public async Task SubmitOrderAsync_AcceptsStopLimitOrders_WhenFullySpecified()
    {
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        var request = new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.StopLimit,
            Quantity = 10,
            LimitPrice = 402m,
            StopPrice = 401m,
            TimeInForce = TimeInForce.GoodTilCancelled
        };

        var report = await gateway.SubmitOrderAsync(request);

        report.OrderStatus.Should().Be(OrderStatus.Accepted, "with no observed market data the order rests");
        report.FilledQuantity.Should().Be(0m);
        gateway.Capabilities.SupportedOrderTypes.Should().Contain(OrderType.StopLimit);
        gateway.Capabilities.SupportedTimeInForce.Should().Contain(TimeInForce.GoodTilCancelled);
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsMarketOnCloseBecauseTimingIsNotPreserved()
    {
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        var request = new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.MarketOnClose,
            Quantity = 10
        };

        var result = await gateway.ValidateOrderAsync(request, CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("MarketOnClose");
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsLimitOnOpenAsUnsupportedBeforePriceValidation()
    {
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        var request = new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.LimitOnOpen,
            Quantity = 10
        };

        var result = await gateway.ValidateOrderAsync(request, CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("LimitOnOpen");
    }

    // ── Lot-size validation tests ─────────────────────────────────────────

    [Fact]
    public async Task ValidateOrderAsync_WithSecurityMaster_NoLotSize_AcceptsAnyQuantity()
    {
        // Security found but has no lot size → validation passes for any qty
        var sm = new StubSecurityMaster(securityId: Guid.NewGuid(), lotSize: null);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, sm);

        var result = await gateway.ValidateOrderAsync(MarketBuy("XYZ", 7), CancellationToken.None);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateOrderAsync_WithSecurityMaster_ValidLot_Accepts()
    {
        var sm = new StubSecurityMaster(securityId: Guid.NewGuid(), lotSize: 100m);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, sm);

        var result = await gateway.ValidateOrderAsync(MarketBuy("XYZ", 300), CancellationToken.None);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateOrderAsync_WithSecurityMaster_SubLotQuantity_Rejects()
    {
        var sm = new StubSecurityMaster(securityId: Guid.NewGuid(), lotSize: 100m);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, sm);

        var result = await gateway.ValidateOrderAsync(MarketBuy("XYZ", 150), CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("lot-size");
        result.Reason.Should().Contain("100");
    }

    [Fact]
    public async Task ValidateOrderAsync_WithSeparateIdentityAndTradingContracts_EnforcesLotSize()
    {
        var securityId = Guid.NewGuid();
        var identity = Substitute.For<ISecurityIdentityQueryService>();
        var trading = Substitute.For<ISecurityTradingParametersQueryService>();
        var fixture = new StubSecurityMaster(securityId, lotSize: 100m);
        identity.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "XYZ", null, Arg.Any<CancellationToken>())
            .Returns(await fixture.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "XYZ", null));
        trading.GetTradingParametersAsync(securityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call => fixture.GetTradingParametersAsync(securityId, call.Arg<DateTimeOffset>()));
        await using var gateway = new PaperTradingGateway(
            NullLogger<PaperTradingGateway>.Instance, trading, securityIdentity: identity);

        var result = await gateway.ValidateOrderAsync(MarketBuy("XYZ", 150), CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("lot-size");
        await identity.Received(1).GetByIdentifierAsync(
            SecurityIdentifierKind.Ticker, "XYZ", null, Arg.Any<CancellationToken>());
        await trading.Received(1).GetTradingParametersAsync(
            securityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ValidateOrderAsync_WithSecurityMaster_SellOrderSubLot_Rejects()
    {
        var sm = new StubSecurityMaster(securityId: Guid.NewGuid(), lotSize: 100m);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, sm);

        var result = await gateway.ValidateOrderAsync(SellMarket("XYZ", 50), CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("lot-size");
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsNonPositiveQuantity_BeforeLotSize()
    {
        // Direction is carried by Side; a signed quantity is not a sell.
        var sm = new StubSecurityMaster(securityId: Guid.NewGuid(), lotSize: 100m);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, sm);

        var result = await gateway.ValidateOrderAsync(SellMarket("XYZ", -100), CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("positive");
    }

    [Fact]
    public async Task ValidateOrderAsync_WithSecurityMaster_SecurityNotFound_Accepts()
    {
        // When the symbol is not in Security Master, validation is non-blocking.
        var sm = new StubSecurityMaster(securityId: null, lotSize: null);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance, sm);

        var result = await gateway.ValidateOrderAsync(MarketBuy("UNKNOWN", 7), CancellationToken.None);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateOrderAsync_WithoutSecurityMaster_AcceptsAnyQuantity()
    {
        // Without Security Master injection, no lot-size constraint is applied.
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);

        var result = await gateway.ValidateOrderAsync(MarketBuy("XYZ", 7), CancellationToken.None);

        result.IsValid.Should().BeTrue();
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static OrderRequest SellMarket(string symbol, decimal qty) => MarketBuy(symbol, qty) with { Side = OrderSide.Sell };

    private static OrderRequest MarketBuy(string symbol, decimal qty) => new()
    {
        Symbol = symbol,
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = qty,
        TimeInForce = TimeInForce.Day
    };

    /// <summary>
    /// Stub Security Master that returns a fixed security ID (or null) and optional lot size.
    /// </summary>
    private sealed class StubSecurityMaster : ISecurityMasterQueryService
    {
        private readonly Guid? _securityId;
        private readonly decimal? _lotSize;

        public StubSecurityMaster(Guid? securityId, decimal? lotSize)
        {
            _securityId = securityId;
            _lotSize = lotSize;
        }

        public Task<SecurityDetailDto?> GetByIdentifierAsync(
            SecurityIdentifierKind kind, string value, string? provider, CancellationToken ct = default, DateTimeOffset? asOfUtc = null)
        {
            if (_securityId is null)
                return Task.FromResult<SecurityDetailDto?>(null);

            var detail = new SecurityDetailDto(
                SecurityId: _securityId.Value,
                AssetClass: "Equity",
                Status: SecurityStatusDto.Active,
                DisplayName: value,
                Currency: "USD",
                CommonTerms: System.Text.Json.JsonDocument.Parse("{}").RootElement,
                AssetSpecificTerms: System.Text.Json.JsonDocument.Parse("{}").RootElement,
                Identifiers: Array.Empty<SecurityIdentifierDto>(),
                Aliases: Array.Empty<SecurityAliasDto>(),
                Version: 1L,
                EffectiveFrom: DateTimeOffset.UtcNow.AddYears(-1),
                EffectiveTo: null);
            return Task.FromResult<SecurityDetailDto?>(detail);
        }

        public Task<TradingParametersDto?> GetTradingParametersAsync(
            Guid securityId, DateTimeOffset asOf, CancellationToken ct = default)
        {
            var dto = new TradingParametersDto(
                SecurityId: securityId,
                LotSize: _lotSize,
                TickSize: null,
                ContractMultiplier: null,
                MarginRequirementPct: null,
                TradingHoursUtc: null,
                CircuitBreakerThresholdPct: null,
                AsOf: asOf);
            return Task.FromResult<TradingParametersDto?>(dto);
        }

        public Task<SecurityDetailDto?> GetByIdAsync(Guid securityId, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task<SecurityDetailDto?> GetByIdAsOfAsync(Guid securityId, DateTimeOffset asOfUtc, CancellationToken ct = default)
            => GetByIdAsync(securityId, ct);
        public Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<SecurityMasterEventEnvelope>> GetHistoryAsync(SecurityHistoryRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<SecurityEconomicDefinitionRecord?> GetEconomicDefinitionByIdAsync(Guid securityId, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<PreferredEquityTermsDto?> GetPreferredEquityTermsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<PreferredEquityTermsDto?>(null);
        public Task<ConvertibleEquityTermsDto?> GetConvertibleEquityTermsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<ConvertibleEquityTermsDto?>(null);
    }
}
