using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class TradingBrokerageRecoveryEndpointTests
{
    private static object ShortInput() => new
    {
        @short = new
        {
            symbol = "AAPL",
            days = 90,
            basis = 360,
            target = 94m,
            dividendPerShare = 1m,
            incrementalExitCost = 0m,
            assumedAnnualRate = 0.24m
        }
    };

    private static async Task<object> ReviewAsync(Harness h)
    {
        using var client = h.App.GetTestClient();
        var response = await client.PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy,
            new { fundAccountId = h.AccountId, assumptions = ShortInput(), refresh = true });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var portfolio = payload.GetProperty("portfolio");
        Assert.Equal(-5m, portfolio.GetProperty("result").GetProperty("short").GetProperty("remainingNet").GetDecimal());
        Assert.Equal("Operator assumption", portfolio.GetProperty("rateSource").GetString());
        var review = payload.GetProperty("review");
        Assert.Equal("paper", review.GetProperty("environment").GetString());
        Assert.Equal(5m, review.GetProperty("quantity").GetDecimal());
        await h.App.Services.GetRequiredService<IOrderManager>().DidNotReceiveWithAnyArgs().PlaceOrderAsync(default!);
        return new
        {
            fundAccountId = h.AccountId,
            reviewId = review.GetProperty("id").GetGuid(),
            evidenceVersion = review.GetProperty("evidenceVersion").GetString(),
            confirmMarketBuy = true
        };
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DecisionStudy_RefusesUnauthorizedRefreshBeforeBrokerIo(bool account, bool write)
    {
        await using var h = await Harness.CreateAsync(hasAccountGrant: account,
            permissions: write ? TradingPermissions : UserPermission.ViewTrades);
        var response = await h.App.GetTestClient().PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy,
            new { fundAccountId = h.AccountId, assumptions = ShortInput(), refresh = true });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        h.AssertNoBrokerIo();
    }

    [Fact]
    public async Task DecisionStudy_SpoofedPositionAndUnscopedRunAreRejected()
    {
        await using var h = await Harness.CreateAsync();
        var client = h.App.GetTestClient();
        var response = await client.PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy,
            new { fundAccountId = h.AccountId, assumptions = new { holdings = new[] { "FAKE" } }, refresh = true });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var withdrawal = new
        {
            runId = "foreign",
            priceChange = 0m,
            marginFraction = 1m,
            annualShortRate = 0m,
            days = 30,
            exitCost = 0m
        };
        response = await client.PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy,
            new { fundAccountId = h.AccountId, assumptions = new { withdrawal }, refresh = true });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        h.AssertNoBrokerIo();
    }

    [Fact]
    public async Task DecisionStudy_ConfirmedReviewIsSingleUseAndPreservesApprovalState()
    {
        await using var h = await Harness.CreateAsync(study: true);
        var client = h.App.GetTestClient();
        var request = await ReviewAsync(h);
        var oms = h.App.Services.GetRequiredService<IOrderManager>();
        oms.SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>())
            .Returns(new OrderResult { OrderId = "parked", Success = false, RequiresApproval = true });
        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            client.PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudyConfirm, request)));
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Accepted);
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Conflict);
        var command = (OrderSubmitCommand)oms.ReceivedCalls().Single(call =>
            call.GetMethodInfo().Name == nameof(IOrderManager.SubmitAsync)).GetArguments()[0]!;
        var order = command.Order;
        Assert.Equal(5m, order.Quantity);
        Assert.Equal(h.AccountId, order.FundAccountId);
        Assert.Equal("AAPL", order.Symbol);
        Assert.Equal(OrderSide.Buy, order.Side);
        Assert.Null(order.PositionIntent);
        Assert.Equal(PositionIntent.BuyToClose, PositionIntentMetadata.Resolve(order));
        Assert.True(order.Metadata!.ContainsKey("decisionStudy"));
        var queue = h.App.Services.GetRequiredService<RiskEscalationQueueService>();
        var parked = queue.Park(order, "Requires approval", actor: "recovery-operator");
        var context = new DefaultHttpContext { RequestServices = h.App.Services };
        context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "recovery-tenant";
        context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "recovery-company";
        Assert.True(ExecutionEndpoints.CanReleaseStudy(context, order));
        Assert.NotNull(queue.Approve(parked.EscalationId, "another-operator", "Checked position"));
        Assert.True(ExecutionEndpoints.CanReleaseStudy(context, parked.Request));
        Assert.False(ExecutionEndpoints.CanReleaseStudy(context, order with { Quantity = 10 }));
        oms.GetCompletedOrders(Arg.Any<int>()).Returns(new[] { new OrderState
        {
            OrderId = "other", FundAccountId = h.AccountId, Symbol = "OTHER", Side = OrderSide.Buy,
            Type = OrderType.Market, Status = OrderStatus.Filled, Quantity = 1, FilledQuantity = 1
        } });
        Assert.False(ExecutionEndpoints.CanReleaseStudy(context, order));
        oms.GetCompletedOrders(Arg.Any<int>()).Returns(Array.Empty<OrderState>());
        h.Gateway.IsConnected.Returns(false);
        Assert.False(ExecutionEndpoints.CanReleaseStudy(context, order));
        h.AssertNoOrderMutation();
    }

    [Fact]
    public async Task DecisionStudy_LinkedReadOnlyFeedNeverProducesAnOrderReview()
    {
        await using var h = await Harness.CreateAsync(study: true, linkedProvider: "robinhood");
        var response = await h.App.GetTestClient().PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy,
            new { fundAccountId = h.AccountId, assumptions = ShortInput(), refresh = true });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var portfolio = payload.GetProperty("portfolio");
        Assert.Equal("robinhood", portfolio.GetProperty("provider").GetString());
        Assert.False(portfolio.GetProperty("reconciled").GetBoolean());
        Assert.Equal(-500m, portfolio.GetProperty("netExposure").GetDecimal());
        Assert.True(!payload.TryGetProperty("review", out var review) || review.ValueKind == JsonValueKind.Null);
        h.AssertNoBrokerIo();
    }

    [Fact]
    public async Task DecisionStudy_ProfitableReevaluationRetiresTheOldReview()
    {
        await using var h = await Harness.CreateAsync(study: true);
        using var client = h.App.GetTestClient();
        var request = await ReviewAsync(h);
        var profitable = new
        {
            symbol = "AAPL",
            days = 90,
            basis = 360,
            target = 50m,
            dividendPerShare = 1m,
            incrementalExitCost = 0m,
            assumedAnnualRate = 0.24m
        };
        var reevaluated = await client.PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudy,
            new { fundAccountId = h.AccountId, assumptions = new { @short = profitable } });
        Assert.Equal(HttpStatusCode.OK, reevaluated.StatusCode);
        var response = await client.PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudyConfirm, request);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await h.App.Services.GetRequiredService<IOrderManager>().DidNotReceiveWithAnyArgs().PlaceOrderAsync(default!);
    }

    [Fact]
    public async Task DecisionStudy_UnverifiableEscalationCannotBeApprovedEvenWithoutRelease()
    {
        var permissions = TradingPermissions | UserPermission.ManageOrders;
        await using var h = await Harness.CreateAsync(study: true, permissions: permissions, scopedPermissions: permissions);
        var queue = h.App.Services.GetRequiredService<RiskEscalationQueueService>();
        var entry = queue.Park(new OrderRequest
        {
            FundAccountId = h.AccountId,
            Symbol = "AAPL",
            Type = OrderType.Market,
            Side = OrderSide.Buy,
            Quantity = 5,
            Metadata = new Dictionary<string, string> { ["studyReview"] = "expired" }
        }, "Requires approval", actor: "other-operator");
        using var client = h.App.GetTestClient();
        var response = await client.PostAsJsonAsync($"/api/risk/escalations/{entry.EscalationId}/approve",
            new { reason = "Review completed", release = false });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(RiskEscalationStatus.PendingApproval, queue.TryGet(entry.EscalationId)!.Status);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("parked")]
    [InlineData("routing")]
    public async Task DecisionStudy_RechecksControlsBeforeSubmission(string failure)
    {
        await using var h = await Harness.CreateAsync(study: true);
        var request = await ReviewAsync(h);
        if (failure == "disconnect")
            h.Gateway.IsConnected.Returns(false);
        if (failure == "routing")
            h.App.Services.GetRequiredService<BrokerageConfiguration>().LiveExecutionEnabled = false;
        if (failure == "parked")
            h.App.Services.GetRequiredService<RiskEscalationQueueService>().Park(new OrderRequest
            {
                FundAccountId = h.AccountId,
                Symbol = "AAPL",
                Side = OrderSide.Buy,
                Type = OrderType.Market,
                Quantity = 1
            }, "pending");
        var response = await h.App.GetTestClient().PostAsJsonAsync(UiApiRoutes.WorkstationDecisionStudyConfirm, request);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await h.App.Services.GetRequiredService<IOrderManager>().DidNotReceiveWithAnyArgs().PlaceOrderAsync(default!);
    }
}
