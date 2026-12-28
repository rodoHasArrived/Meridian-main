using System.Net;
using System.Net.Http;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class ExecutionWriteEndpointsTests
{
    private sealed class ImpactEvidence
    {
        public static readonly Guid Account = Guid.Parse("7a31dbe1-685a-4356-abec-5ce42e6a39bf");
        public static readonly Guid Security = Guid.Parse("c7825372-0e9f-4352-950e-cb87db94e4c5");
        public static readonly DateTimeOffset At = new(2026, 11, 10, 15, 0, 0, TimeSpan.Zero);
        public readonly FakeTimeProvider Clock = new(At);
        public readonly IRiskValidator Risk = Substitute.For<IRiskValidator, IRiskPreviewValidator>();
        public readonly IOrderMarketReferenceSource Prices = Substitute.For<IOrderMarketReferenceSource>();
        public readonly IOrderInstrumentCoverageSource Coverage = Substitute.For<IOrderInstrumentCoverageSource>();

        public ImpactEvidence()
        {
            Prices.GetReference("SPY", OrderSide.Sell).Returns(new OrderMarketReference(10.125m, At, "test bid"));
            Coverage.IsUsdEquityAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(true);
            Coverage.ResolveUsdEquityIdAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns((Guid?)Security);
            Decide(RiskValidationResult.Approved());
        }

        public void Decide(RiskValidationResult decision) =>
            ((IRiskPreviewValidator)Risk).PreviewResolvedOrderAsync(Arg.Any<GatewayResolvedOrder>(), Arg.Any<CancellationToken>())
                .Returns(decision);

        public OrderPreviewService Service(IExecutionGateway gateway, IOrderManager orders) =>
            new(gateway, orders, Risk, Prices, NullLogger<OrderPreviewService>.Instance, clock: Clock, coverage: Coverage);

        public static OrderManagementSystem Manager(IExecutionGateway gateway, PaperTradingPortfolio book) =>
            new(gateway, NullLogger<OrderManagementSystem>.Instance, portfolioState: book,
                options: new OrderManagementSystemOptions
                {
                    PaperIntentScope = new PaperOrderIntentScope
                    {
                        TenantId = "execution-test-tenant",
                        CompanyId = "execution-test-company",
                        FundAccountId = Account
                    }
                });

        public static readonly OrderRequest Order = new()
        {
            FundAccountId = Account,
            Symbol = "SPY",
            Quantity = 9m,
            Side = OrderSide.Sell,
            Type = OrderType.Market,
            ClientOrderId = "preview-test"
        };
    }

    [Fact]
    public async Task Preview_OnlyScopedAndIdentifiedHoldingsEstablishFlatOrReversal_WithoutDispatch()
    {
        var evidence = new ImpactEvidence();
        var book = new PaperTradingPortfolio(100_000m);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        await using var orders = ImpactEvidence.Manager(gateway, book);
        var preview = evidence.Service(gateway, orders);
        var request = ImpactEvidence.Order;
        var empty = await preview.PreviewAsync(request);
        empty.CanSubmit.Should().BeTrue(JsonSerializer.Serialize(empty.Checks));
        empty.Impact!.CurrentQuantity.Should().Be("0");
        empty.Impact.ProjectedQuantity.Should().Be("-9");

        // The same security has changed ticker. Its signed holding must still be counted.
        book.ApplyFill(CreateFill("OLD", 10.125m, 10m) with { SecurityId = ImpactEvidence.Security },
            ImpactEvidence.Account.ToString("D"));
        var reduction = (await preview.PreviewAsync(request)).Impact!;
        reduction.CurrentQuantity.Should().Be("10.125");
        reduction.ProjectedQuantity.Should().Be("1.125");
        reduction.Price.Should().Be("10.125");
        reduction.PriceBasis.Should().Be("Bid");
        reduction.EstimatedNotional.Should().Be("91.125");
        reduction.ExecutionMode.Should().Be("Paper");
        reduction.Currency.Should().Be("USD");
        reduction.Unit.Should().Be("shares");
        reduction.ContractMultiplier.Should().Be("1");
        reduction.SecurityId.Should().Be(ImpactEvidence.Security);
        reduction.Revision.Should().NotBe(empty.Impact.Revision);

        evidence.Clock.Advance(TimeSpan.FromSeconds(2));
        (await preview.PreviewAsync(request)).Impact.Should().Be(reduction);
        book.ApplyFill(CreateFill("SPY", 2m, 11m) with { SecurityId = ImpactEvidence.Security, Side = OrderSide.Sell },
            ImpactEvidence.Account.ToString("D"));
        var reversal = (await preview.PreviewAsync(request)).Impact!;
        reversal.CurrentQuantity.Should().Be("8.125");
        reversal.ProjectedQuantity.Should().Be("-0.875");
        reversal.Revision.Should().NotBe(reduction.Revision);

        var other = (await preview.PreviewAsync(request with { FundAccountId = Guid.NewGuid() })).Impact!;
        other.CurrentQuantity.Should().BeNull();
        other.ProjectedQuantity.Should().BeNull();
        other.UnavailableReason.Should().NotBeNullOrWhiteSpace();
        other.Revision.Should().NotBe(reversal.Revision);
        orders.GetOpenOrders().Should().BeEmpty();
        await evidence.Risk.DidNotReceive().ValidateResolvedOrderAsync(Arg.Any<GatewayResolvedOrder>(), Arg.Any<CancellationToken>());
        await evidence.Risk.DidNotReceive().ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preview_ConflictingTicketAndTickerIdentity_BlocksImpactAndSubmission(bool conflicting)
    {
        // Deterministic and distinct from ImpactEvidence.Security: the ticker now resolves to a
        // different instrument than the one the reviewed ticket names. Without a Security Master
        // admission gate, only the preview's own identity guard stands between this ticket and
        // a plausible position projection and dollar estimate against the wrong instrument.
        var tickerIdentity = conflicting
            ? Guid.Parse("0b7c4f3e-5d1a-4e2b-9c6f-8a1d2e3f4a5b")
            : ImpactEvidence.Security;
        var evidence = new ImpactEvidence();
        evidence.Coverage.ResolveUsdEquityIdAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns((Guid?)tickerIdentity);
        var book = new PaperTradingPortfolio(100_000m);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        await using var orders = ImpactEvidence.Manager(gateway, book);

        var result = await evidence.Service(gateway, orders)
            .PreviewAsync(ImpactEvidence.Order with { SecurityId = ImpactEvidence.Security });

        if (conflicting)
        {
            result.CanSubmit.Should().BeFalse();
            result.Checks.Should().Contain(check => check.Code == "PREVIEW_IDENTITY_CHANGED" && check.Status == "blocked");
            result.Impact!.SecurityId.Should().BeNull();
            result.Impact.CurrentQuantity.Should().BeNull();
            result.Impact.ProjectedQuantity.Should().BeNull();
            result.Impact.EstimatedNotional.Should().BeNull();
            result.EstimatedNotional.Should().BeNull();
        }
        else
        {
            result.CanSubmit.Should().BeTrue(JsonSerializer.Serialize(result.Checks));
            result.Checks.Should().NotContain(check => check.Code == "PREVIEW_IDENTITY_CHANGED");
            result.Impact!.SecurityId.Should().Be(ImpactEvidence.Security);
            result.Impact.CurrentQuantity.Should().Be("0");
            result.Impact.ProjectedQuantity.Should().Be("-9");
            result.Impact.EstimatedNotional.Should().Be("91.125");
            result.EstimatedNotional.Should().Be(91.125m);
        }

        orders.GetOpenOrders().Should().BeEmpty("a preview never dispatches");
    }

    [Fact]
    public async Task Preview_SuppressesDecimalRoundingAndNotionalUnderflow()
    {
        var evidence = new ImpactEvidence();
        evidence.Prices.GetReference("SPY", OrderSide.Sell).Returns(new OrderMarketReference(0.1m, ImpactEvidence.At, "test bid"));
        var book = new PaperTradingPortfolio(100_000m);
        book.ApplyFill(CreateFill("SPY", 10m, 10m) with { SecurityId = ImpactEvidence.Security },
            ImpactEvidence.Account.ToString("D"));
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        await using var orders = ImpactEvidence.Manager(gateway, book);
        var result = await evidence.Service(gateway, orders).PreviewAsync(ImpactEvidence.Order with { Quantity = 1e-28m });

        result.CanSubmit.Should().BeFalse();
        result.Impact!.CurrentQuantity.Should().Be("10");
        result.Impact.ProjectedQuantity.Should().BeNull();
        result.Impact.EstimatedNotional.Should().BeNull();
        result.EstimatedNotional.Should().BeNull();
        result.Checks.Should().Contain(check => check.Code == "POSITION_PRECISION_LOSS");
        result.Checks.Should().Contain(check => check.Code == "NOTIONAL_PRECISION_LOSS");
    }

    [Theory]
    [InlineData("other owner")]
    [InlineData("other security")]
    [InlineData("unknown security")]
    [InlineData("non-unit contract")]
    public async Task Preview_DoesNotInferFlatOrShareValueFromAnAmbiguousBook(string scenario)
    {
        var evidence = new ImpactEvidence();
        var book = new PaperTradingPortfolio(100_000m);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        await using var orders = ImpactEvidence.Manager(gateway, book);
        var report = CreateFill("SPY", 2m, 10m) with
        {
            SecurityId = scenario switch
            {
                "other security" => Guid.NewGuid(),
                "unknown security" => null,
                _ => ImpactEvidence.Security
            }
        };
        book.ApplyFill(report, (scenario == "other owner" ? Guid.NewGuid() : ImpactEvidence.Account).ToString("D"),
            contractMultiplier: scenario == "non-unit contract" ? 100m : 1m);
        var result = await evidence.Service(gateway, orders).PreviewAsync(ImpactEvidence.Order);
        result.Impact!.CurrentQuantity.Should().BeNull();
        result.Impact.ProjectedQuantity.Should().BeNull();
        result.Impact.EstimatedNotional.Should().BeNull();
        result.EstimatedNotional.Should().BeNull();
        result.Impact.UnavailableReason.Should().NotBeNullOrWhiteSpace();
        Sha256Digest.IsCanonical(result.Impact.Revision).Should().BeTrue();
    }

    [Theory]
    [InlineData("annotation", HttpStatusCode.Created)]
    [InlineData("risk", HttpStatusCode.Conflict)]
    [InlineData("warning", HttpStatusCode.Conflict)]
    [InlineData("expired", HttpStatusCode.Conflict)]
    [InlineData("quote time", HttpStatusCode.Conflict)]
    [InlineData("client ID", HttpStatusCode.Conflict)]
    [InlineData("quantity", HttpStatusCode.Conflict)]
    [InlineData("invalid revision", HttpStatusCode.Conflict)]
    [InlineData("named session", HttpStatusCode.Conflict)]
    public async Task Preview_ReviewedTicketIsRecheckedBeforeDispatch_AndPreservesOperatorRationale(
        string change, HttpStatusCode expected)
    {
        var evidence = new ImpactEvidence();
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        var orders = Substitute.For<IOrderManager>();
        orders.SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>())
            .Returns(new OrderResult { Success = true, OrderId = "simulated" });
        using var artifacts = change == "named session" ? TestArtifactDirectory.Create("OrderPreviewScope") : null;
        await using var app = await CreateAppAsync(services =>
        {
            if (artifacts is not null)
                RegisterSessionServices(services, artifacts.RootPath, (_, _) => Task.FromResult<string?>("USD"));
            services.AddSingleton<IAccountQueryService>(new StubAccountQueryService(ImpactEvidence.Account));
            services.AddSingleton<IExecutionGateway>(gateway);
            services.AddSingleton(orders);
            services.AddSingleton<IOrderPreviewService>(evidence.Service(gateway, orders));
            services.AddSingleton<TimeProvider>(evidence.Clock);
        }, allowedAccountScopes: [ImpactEvidence.Account]);
        using var client = app.GetTestClient();
        var ticket = new
        {
            symbol = "SPY",
            side = "Sell",
            type = "Market",
            fundAccountId = ImpactEvidence.Account,
            clientOrderId = "preview-test",
            quantity = "9.125",
            metadata = new Dictionary<string, string>()
        };
        using var preview = await client.PostAsync("/api/execution/orders/preview", JsonContent(ticket));
        var body = await preview.Content.ReadAsStringAsync();
        preview.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("canSubmit").GetBoolean().Should().BeTrue(body);
        var impact = document.RootElement.GetProperty("impact");
        impact.GetProperty("quantity").GetString().Should().Be("9.125");
        impact.GetProperty("estimatedNotional").GetString().Should().Be("92.390625");
        impact.TryGetProperty("currentQuantity", out _).Should().BeFalse();
        var revision = impact.GetProperty("revision").GetString()!;
        Sha256Digest.IsCanonical(revision).Should().BeTrue();
        await orders.DidNotReceive().SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>());

        evidence.Clock.Advance(TimeSpan.FromSeconds(change == "expired" ? 30 : 1));
        if (change == "risk")
            evidence.Decide(RiskValidationResult.Rejected("New restriction"));
        if (change == "warning")
            evidence.Decide(RiskValidationResult.Approved() with { Warnings = ["New concentration warning"] });
        if (change == "quote time")
            evidence.Prices.GetReference("SPY", OrderSide.Sell)
                .Returns(new OrderMarketReference(10.125m, evidence.Clock.GetUtcNow(), "test bid"));
        var route = "/api/execution/orders/submit";
        if (change == "named session")
        {
            var persistence = app.Services.GetRequiredService<PaperSessionPersistenceService>();
            var other = await persistence.CreateSessionAsync(new CreatePaperSessionDto("other", "Other session")
            {
                FinancialAccountId = ImpactEvidence.Account.ToString("D")
            });
            route += "?paperSessionId=" + other.SessionId;
        }
        using var submit = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = JsonContent(ticket with
            {
                quantity = change == "quantity" ? "9.126" : ticket.quantity,
                clientOrderId = change == "client ID" ? "other-ticket" : ticket.clientOrderId,
                metadata = new Dictionary<string, string> { ["operatorRationale"] = "Reduce exposure" }
            })
        };
        submit.Headers.Add("X-Meridian-Preview-Revision", change == "invalid revision" ? "stale" : revision);
        using var result = await client.SendAsync(submit);
        var resultBody = await result.Content.ReadAsStringAsync();
        result.StatusCode.Should().Be(expected, resultBody);
        if (expected == HttpStatusCode.Created)
        {
            await orders.Received(1).SubmitAsync(Arg.Is<OrderSubmitCommand>(command =>
                command.Order.Metadata!["operatorRationale"] == "Reduce exposure" && command.Order.Quantity == 9.125m),
                Arg.Any<CancellationToken>());
        }
        else
        {
            using var problem = JsonDocument.Parse(resultBody);
            problem.RootElement.GetProperty("type").GetString().Should().Be("https://meridian.io/errors/execution-preview-changed");
            await orders.DidNotReceive().SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task PreviewSize_SuggestsASizeThatMustStillBeReviewed_AndHoldsTheSameAccountBoundary()
    {
        var evidence = new ImpactEvidence();
        ((IRiskPreviewValidator)evidence.Risk).PreviewResolvedOrderAsync(Arg.Any<GatewayResolvedOrder>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<GatewayResolvedOrder>().Request.Quantity <= 4m ? RiskValidationResult.Approved()
                : RiskValidationResult.Rejected("Too large.") with
                {
                    Violations = [new RiskViolation("OrderNotional", RiskRuleSeverity.Error, "ORDER_NOTIONAL_EXCEEDED", "Too large.")]
                });
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        var orders = Substitute.For<IOrderManager>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IAccountQueryService>(new StubAccountQueryService(ImpactEvidence.Account));
            services.AddSingleton<IExecutionGateway>(gateway);
            services.AddSingleton(orders);
            services.AddSingleton<IOrderPreviewService>(evidence.Service(gateway, orders));
            services.AddSingleton<TimeProvider>(evidence.Clock);
        }, allowedAccountScopes: [ImpactEvidence.Account]);
        using var client = app.GetTestClient();
        var ticket = new { symbol = "SPY", side = "Sell", type = "Market", fundAccountId = ImpactEvidence.Account, clientOrderId = "size-test", quantity = "9" };

        using var response = await client.PostAsync("/api/execution/orders/preview/size", JsonContent(ticket));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("status").GetString().Should().Be("Found", body);
        document.RootElement.GetProperty("quantity").GetString().Should().Be("4");
        body.Should().NotContainAny("revision", "fingerprint");

        // The answer is not a review: submitting the suggested size on it alone is refused.
        using var submit = new HttpRequestMessage(HttpMethod.Post, "/api/execution/orders/submit") { Content = JsonContent(ticket with { quantity = "4" }) };
        submit.Headers.Add("X-Meridian-Preview-Revision", "4");
        using var refused = await client.SendAsync(submit);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using var foreign = await client.PostAsync("/api/execution/orders/preview/size", JsonContent(ticket with { fundAccountId = Guid.NewGuid() }));
        foreign.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await orders.DidNotReceive().SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>());
    }
}
