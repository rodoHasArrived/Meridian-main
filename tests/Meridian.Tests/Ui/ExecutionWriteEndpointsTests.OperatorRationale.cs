using System.Collections.Generic;
using System.Net;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Execution.Sdk;
using Microsoft.AspNetCore.TestHost;
using Xunit;
using ExecutionOrderRequest = Meridian.Execution.Sdk.OrderRequest;

namespace Meridian.Tests.Ui;

/// <summary>
/// The submit endpoint bounds the operator's order reason (#3885). An over-long reason is refused
/// before any account, session or OMS work; a reason at the limit, or padded beyond it with
/// whitespace, passes this check and the ticket continues to the next gate (here, the missing fund
/// account), which proves the limit check let it through.
/// </summary>
public sealed partial class ExecutionWriteEndpointsTests
{
    private const string FundAccountRequiredMessage = "Select a fund account before submitting a Paper ticket.";

    [Theory]
    [InlineData(ExecutionOrderMetadataPolicy.OperatorRationaleKey)]
    [InlineData("OperatorRationale")]
    public async Task SubmitOrder_WithReasonOverTheLimit_Returns400AndDoesNotSubmit(string key)
    {
        var gateway = new RecordingBrokerageGateway(CreateRobinhoodOptionPosition("opt-reason"));
        await using var app = await CreateAppAsync(services => RegisterBrokerageOms(services, gateway));

        var response = await app.GetTestClient().PostAsync(
            UiApiRoutes.ExecutionOrderSubmit,
            JsonContent(ReasonedTicket(key, new string('r', ExecutionOrderMetadataPolicy.OperatorRationaleMaxLength + 1))));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await ReadAsync<OrderResult>(response);
        result.Success.Should().BeFalse();
        result.OrderId.Should().Be("ticket-reason-001");
        result.ErrorMessage.Should().Be(
            $"The order reason is longer than {ExecutionOrderMetadataPolicy.OperatorRationaleMaxLength} characters.");
        gateway.SubmittedRequests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("      ")]
    public async Task SubmitOrder_WithReasonAtTheLimit_PassesTheReasonCheck(string padding)
    {
        var gateway = new RecordingBrokerageGateway(CreateRobinhoodOptionPosition("opt-reason"));
        await using var app = await CreateAppAsync(services => RegisterBrokerageOms(services, gateway));
        var atLimit = new string('r', ExecutionOrderMetadataPolicy.OperatorRationaleMaxLength);

        var response = await app.GetTestClient().PostAsync(
            UiApiRoutes.ExecutionOrderSubmit,
            JsonContent(ReasonedTicket(ExecutionOrderMetadataPolicy.OperatorRationaleKey, padding + atLimit + padding)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await ReadAsync<OrderResult>(response);
        result.ErrorMessage.Should().Be(FundAccountRequiredMessage,
            "a reason within the limit is not refused for length, so the ticket reaches the fund-account gate");
        gateway.SubmittedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task SubmitOrder_WithServerOwnedKeyAndOverLongReason_ReportsTheServerOwnedKeyFirst()
    {
        var gateway = new RecordingBrokerageGateway(CreateRobinhoodOptionPosition("opt-reason"));
        await using var app = await CreateAppAsync(services => RegisterBrokerageOms(services, gateway));
        var ticket = ReasonedTicket(
            ExecutionOrderMetadataPolicy.OperatorRationaleKey,
            new string('r', ExecutionOrderMetadataPolicy.OperatorRationaleMaxLength + 1),
            ("broker_account_id", "attacker-account"));

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ExecutionOrderSubmit, JsonContent(ticket));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "an attempt to steer routing outranks an over-long note");
        (await ReadAsync<OrderResult>(response)).ErrorMessage.Should().Contain("server-side");
        gateway.SubmittedRequests.Should().BeEmpty();
    }

    private static ExecutionOrderRequest ReasonedTicket(
        string key, string reason, params (string Key, string Value)[] extra)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["tag"] = "manual-trim",
            [key] = reason
        };
        foreach (var (extraKey, value) in extra)
        {
            metadata[extraKey] = value;
        }

        return new ExecutionOrderRequest
        {
            ClientOrderId = "ticket-reason-001",
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = Meridian.Execution.Sdk.OrderType.Limit,
            Quantity = 25m,
            LimitPrice = 231.40m,
            Metadata = metadata
        };
    }
}
