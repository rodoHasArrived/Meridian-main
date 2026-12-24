using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using GatewayExecutionMode = Meridian.Execution.Sdk.ExecutionMode;

namespace Meridian.Tests.Ui;

/// <summary>
/// <c>GET /api/execution/order-terms</c> states what the routed gateway declares it accepts, read
/// from the same declaration order admission enforces, and <c>GET /api/execution/health</c> states
/// whether that same gateway is connected rather than only that one is configured.
/// </summary>
public sealed class ExecutionOrderTermsEndpointTests
{
    [Fact]
    public async Task OrderTerms_ForTheRobinhoodAdapter_StateItsOwnDeclaration()
    {
        await using var robinhood = new RobinhoodBrokerageGateway(
            Substitute.For<IHttpClientFactory>(), NullLogger<RobinhoodBrokerageGateway>.Instance, accessToken: "test-token");
        await using var app = await CreateAppAsync(View("Robinhood (unofficial)", GatewayExecutionMode.Live), robinhood);

        var response = await app.GetTestClient().GetAsync("/api/execution/order-terms");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var terms = json.RootElement;
        terms.GetProperty("gatewayId").GetString().Should().Be("robinhood");
        terms.GetProperty("basis").GetString().Should().Be("BrokerageAdapterDeclaration");
        // Short sales are declared and shown; admission does not refuse on them.
        Strings(terms, "termsEnforcedAtAdmission").Should().Equal("OrderType", "TimeInForce", "ExtendedHours", "FractionalShares");
        Strings(terms, "orderTypes").Should().Equal("Market", "Limit", "StopMarket", "StopLimit");
        Strings(terms, "timeInForce").Should().Equal("Day", "GoodTilCancelled", "ImmediateOrCancel", "FillOrKill");
        // The adapter cancels and resubmits, sells only what is held, and has no extended session.
        terms.GetProperty("supportsOrderModification").GetBoolean().Should().BeFalse();
        terms.GetProperty("supportsShortSelling").GetBoolean().Should().BeFalse();
        terms.GetProperty("supportsExtendedHours").GetBoolean().Should().BeFalse();
        terms.GetProperty("supportsEarlyCloseLateSession").GetBoolean().Should().BeFalse();
        terms.GetProperty("supportsFractionalShares").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task OrderTerms_ForABrokerageInAPaperSession_StateThePaperModeTheGatewayReports()
    {
        // The read-only view reports Live for every brokerage gateway.
        var paperSession = Substitute.For<IBrokerageGateway, IExecutionGatewayModeProvider>();
        paperSession.GatewayId.Returns("ib");
        paperSession.BrokerDisplayName.Returns("Interactive Brokers");
        paperSession.BrokerageCapabilities.Returns(BrokerageCapabilities.UsEquity());
        ((IExecutionGatewayModeProvider)paperSession).ExecutionMode.Returns(Meridian.Execution.Sdk.ExecutionMode.Paper);
        await using var app = await CreateAppAsync(View("Interactive Brokers", GatewayExecutionMode.Live), paperSession);

        using var json = JsonDocument.Parse(await app.GetTestClient().GetStringAsync("/api/execution/order-terms"));

        json.RootElement.GetProperty("mode").GetString().Should().Be("Paper");
    }

    [Fact]
    public async Task OrderTerms_ForAGatewayThatIsNotABrokerage_LeaveUndeclaredTermsNull()
    {
        var view = View("Paper simulator", GatewayExecutionMode.Paper);
        view.Capabilities.Returns(new OrderGatewayCapabilities(
            new HashSet<OrderType> { OrderType.Limit, OrderType.Market },
            new HashSet<TimeInForce> { TimeInForce.Day },
            new HashSet<GatewayExecutionMode> { GatewayExecutionMode.Paper },
            SupportsOrderModification: true,
            SupportsPartialFills: true));
        var routed = Substitute.For<IExecutionGateway>();
        routed.GatewayId.Returns("paper");
        await using var app = await CreateAppAsync(view, routed);

        using var json = JsonDocument.Parse(await app.GetTestClient().GetStringAsync("/api/execution/order-terms"));
        var terms = json.RootElement;

        terms.GetProperty("basis").GetString().Should().Be("GatewayDeclaration");
        Strings(terms, "termsEnforcedAtAdmission").Should().BeEmpty();
        Strings(terms, "orderTypes").Should().Equal("Market", "Limit");
        Strings(terms, "timeInForce").Should().Equal("Day");
        // Not declared is null: it must not read as "does not accept" or as "accepts".
        terms.GetProperty("supportsShortSelling").ValueKind.Should().Be(JsonValueKind.Null);
        terms.GetProperty("supportsFractionalShares").ValueKind.Should().Be(JsonValueKind.Null);
        terms.GetProperty("supportsExtendedHours").ValueKind.Should().Be(JsonValueKind.Null);
        terms.GetProperty("supportsEarlyCloseLateSession").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task OrderTerms_WithoutAGateway_IsUnavailable()
    {
        await using var app = await CreateAppAsync(null, null);

        (await app.GetTestClient().GetAsync("/api/execution/order-terms"))
            .StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task OrderTerms_WithoutTradeViewPermission_IsRefused()
    {
        await using var app = await CreateAppAsync(
            View("Paper simulator", GatewayExecutionMode.Paper), null, UserPermission.None);

        (await app.GetTestClient().GetAsync("/api/execution/order-terms"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(true, "Interactive Brokers reports a live connection.")]
    [InlineData(false, "Interactive Brokers is not connected. Orders routed to it are refused until it connects.")]
    public async Task Health_ReportsTheRoutedBrokerGatewaysOwnConnection_NotJustThatOneIsConfigured(bool connected, string detail)
    {
        var brokerage = Substitute.For<IBrokerageGateway>();
        brokerage.GatewayId.Returns("ib");
        brokerage.BrokerDisplayName.Returns("Interactive Brokers");
        brokerage.IsConnected.Returns(connected);
        await using var app = await CreateAppAsync(View("Interactive Brokers", GatewayExecutionMode.Live), brokerage);

        using var json = JsonDocument.Parse(await app.GetTestClient().GetStringAsync("/api/execution/health"));
        var health = json.RootElement;

        health.GetProperty("isAvailable").GetBoolean().Should().BeTrue("a gateway is configured and answered");
        health.GetProperty("isConnected").GetBoolean().Should().Be(connected);
        health.GetProperty("connectionDetail").GetString().Should().Be(detail);
        health.GetProperty("selectedGatewayId").GetString().Should().Be("ib");
    }

    [Fact]
    public async Task Health_ForTheInProcessPaperGateway_DoesNotClaimABrokerConnection()
    {
        var routed = Substitute.For<IExecutionGateway>();
        routed.GatewayId.Returns("paper");
        routed.IsConnected.Returns(false);
        await using var app = await CreateAppAsync(View("Paper simulator", GatewayExecutionMode.Paper), routed);

        using var json = JsonDocument.Parse(await app.GetTestClient().GetStringAsync("/api/execution/health"));
        var health = json.RootElement;

        health.GetProperty("isConnected").ValueKind.Should().Be(JsonValueKind.Null,
            "there is no broker connection to report, so neither connected nor disconnected is true");
        health.GetProperty("connectionDetail").GetString().Should().Contain("there is no broker connection");
    }

    [Fact]
    public async Task Health_WithoutARoutedGateway_SaysNoConnectionStateIsReported()
    {
        await using var app = await CreateAppAsync(View("Paper simulator", GatewayExecutionMode.Paper), null);

        using var json = JsonDocument.Parse(await app.GetTestClient().GetStringAsync("/api/execution/health"));

        json.RootElement.GetProperty("isConnected").ValueKind.Should().Be(JsonValueKind.Null);
        json.RootElement.GetProperty("connectionDetail").GetString().Should().Be("No routed gateway reports a connection state.");
    }

    private static IOrderGateway View(string brokerName, GatewayExecutionMode mode)
    {
        var view = Substitute.For<IOrderGateway>();
        view.BrokerName.Returns(brokerName);
        view.Mode.Returns(mode);
        return view;
    }

    private static string[] Strings(JsonElement element, string property) =>
        [.. element.GetProperty(property).EnumerateArray().Select(static item => item.GetString()!)];

    private static async Task<WebApplication> CreateAppAsync(
        IOrderGateway? view, IExecutionGateway? routed, UserPermission permissions = UserPermission.ViewTrades)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        if (view is not null)
            builder.Services.AddSingleton(view);
        if (routed is not null)
            builder.Services.AddSingleton<IExecutionGateway>(routed);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "ops-user";
            await next(context);
        });
        app.MapExecutionEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
