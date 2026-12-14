using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.FinancialOperations.Banking;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

/// <summary>
/// Payment approval is maker-checker: the operator who initiated a payment cannot approve it, the
/// pending listing states that before the operator acts, and an approval must carry notes.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BankingPaymentSeparationTests
{
    private static readonly Guid EntityId = Guid.Parse("7a0c1f52-3d4e-4b6a-8f19-5e2d0c9b7a31");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Initiator_IsRecorded_AndCannotApprove_ButADifferentOperatorCan()
    {
        var banking = new InMemoryBankingService();
        await using var app = await CreateAppAsync(banking);
        var client = app.GetTestClient();

        using var initiate = Send(HttpMethod.Post, $"/api/banking/payments?entityId={EntityId:D}", "maker",
            """{"amount":2500,"effectiveDate":"2026-12-02","externalRef":"INV-77","notes":"Vendor invoice","currency":"USD"}""");
        using var created = await client.SendAsync(initiate);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var pending = (await created.Content.ReadFromJsonAsync<PendingPaymentDto>(Json))!;
        pending.InitiatedBy.Should().Be("maker", "the initiator is the authenticated operator, not the request body");

        var makerView = await ListAsync(client, "maker");
        makerView.Single().ApproverSeparation.Should().Be(
            new PaymentApproverSeparationDto(false, PaymentApproverSeparation.SelfApprovalRefusal, "maker"));
        var checkerView = await ListAsync(client, "checker");
        checkerView.Single().ApproverSeparation.Should().Be(new PaymentApproverSeparationDto(true, null, "checker"));

        using var selfApprove = await client.SendAsync(Send(HttpMethod.Post, ApprovePath(pending), "maker",
            """{"reviewNotes":"Approving my own payment."}"""));
        selfApprove.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await banking.GetPaymentAsync(pending.PendingPaymentId))!.Status.Should().Be(PaymentApprovalStatus.Pending);

        using var noNotes = await client.SendAsync(Send(HttpMethod.Post, ApprovePath(pending), "checker", "{}"));
        noNotes.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "an approval has to say why");

        using var approved = await client.SendAsync(Send(HttpMethod.Post, ApprovePath(pending), "checker",
            """{"reviewNotes":"  Matched to the signed invoice.  "}"""));
        approved.StatusCode.Should().Be(HttpStatusCode.OK);
        var receipt = (await approved.Content.ReadFromJsonAsync<PendingPaymentDto>(Json))!;
        receipt.Status.Should().Be(PaymentApprovalStatus.Approved);
        receipt.ReviewedBy.Should().Be("checker");
        receipt.ReviewNotes.Should().Be("Matched to the signed invoice.");
        receipt.InitiatedBy.Should().Be("maker");
    }

    [Fact]
    public async Task Initiator_CanStillRejectTheirOwnPayment()
    {
        var banking = new InMemoryBankingService();
        await using var app = await CreateAppAsync(banking);
        var pending = await banking.InitiatePaymentAsync(
            EntityId,
            new InitiatePaymentRequest(100m, new DateOnly(2026, 12, 2), "REF-2", null, "USD") { BoundInitiatedBy = "maker" });

        using var response = await app.GetTestClient().SendAsync(Send(HttpMethod.Post,
            $"/api/banking/payments/{pending.PendingPaymentId:D}/reject?entityId={EntityId:D}", "maker",
            """{"reason":"Entered against the wrong vendor."}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK, "withdrawing your own payment needs no second operator");
    }

    [Fact]
    public async Task LegacyIntentWithoutInitiator_StaysApprovable()
    {
        var banking = new InMemoryBankingService();
        await using var app = await CreateAppAsync(banking);
        var pending = await banking.InitiatePaymentAsync(
            EntityId, new InitiatePaymentRequest(100m, new DateOnly(2026, 12, 2), "REF-3", null, "USD"));
        pending.InitiatedBy.Should().BeNull();

        var view = await ListAsync(app.GetTestClient(), "checker");
        view.Single().ApproverSeparation!.CanApprove.Should().BeTrue();
    }

    private static string ApprovePath(PendingPaymentDto pending) =>
        $"/api/banking/payments/{pending.PendingPaymentId:D}/approve?entityId={EntityId:D}";

    private static async Task<PendingPaymentDto[]> ListAsync(HttpClient client, string user)
    {
        using var response = await client.SendAsync(Send(HttpMethod.Get, $"/api/banking/payments/pending?entityId={EntityId:D}", user));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<PendingPaymentDto[]>(Json))!;
    }

    private static HttpRequestMessage Send(HttpMethod method, string path, string user, string? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Test-User", user);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static async Task<WebApplication> CreateAppAsync(InMemoryBankingService banking)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IBankingService>(banking);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] =
                UserPermission.ViewDirectLending | UserPermission.ManageDirectLending;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = context.Request.Headers["X-Test-User"].ToString();
            context.Items[LoginSessionMiddleware.CurrentUserRoleKey] = UserRole.Accounting;
            await next(context);
        });
        app.MapBankingEndpoints(Json);
        await app.StartAsync();
        return app;
    }
}
