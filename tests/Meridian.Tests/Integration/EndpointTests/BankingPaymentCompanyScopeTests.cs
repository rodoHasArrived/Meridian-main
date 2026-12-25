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
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

/// <summary>
/// A payment belongs to the tenant and company whose session started it. Another company that knows
/// its entity and payment ids can neither see it nor act on it, and is told only that it was not found.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BankingPaymentCompanyScopeTests
{
    private static readonly Guid EntityId = Guid.Parse("9c2e4b7a-1d3f-4a58-8b6c-0e5f7a9d1c24");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Session Owner = new("maker", "tenant-a", "company-a");
    private static readonly Session Checker = new("checker", "Tenant-A", "COMPANY-A");

    /// <summary>Sessions that do not hold the payment: a sibling company, another tenant, and incomplete scopes.</summary>
    public static TheoryData<string?, string?> Outsiders => new()
    {
        { "tenant-a", "company-b" },
        { "tenant-b", "company-a" },
        { "tenant-b", "company-b" },
        { "tenant-a", null },
        { null, null },
        { "all", "all" }
    };

    [Fact]
    public async Task PaymentWithoutABook_RecordsTheSessionTenantAndCompany_NotTheRequests()
    {
        var banking = new InMemoryBankingService();
        await using var app = await CreateAppAsync(banking);

        var payment = await StartAsync(app.GetTestClient(), Owner);

        var retained = (await banking.GetPaymentAsync(payment.PendingPaymentId))!;
        (retained.TenantId, retained.CompanyId, retained.LedgerBookId).Should().Be(("tenant-a", "company-a", (Guid?)null));
    }

    [Theory]
    [MemberData(nameof(Outsiders))]
    public async Task AnotherCompany_CannotListOrActOnThePayment(string? tenant, string? company)
    {
        var banking = new InMemoryBankingService();
        await using var app = await CreateAppAsync(banking);
        var client = app.GetTestClient();
        var outsider = new Session("outsider", tenant, company);
        var pending = await StartAsync(client, Owner);
        var approved = await StartAsync(client, Owner);
        await banking.ApprovePaymentAsync(approved.PendingPaymentId, new ApprovePaymentRequest("reviewed", "checker"));

        (await ListAsync(client, outsider)).Should().BeEmpty();
        foreach (var (payment, action, body) in new[]
                 {
                     (pending, "approve", """{"reviewNotes":"Not mine."}"""),
                     (pending, "reject", """{"reason":"Not mine."}"""),
                     (pending, "currency-remediation", """{"currency":"USD","reason":"Not mine."}"""),
                     (approved, "bank-evidence", """{"evidenceType":"BankConfirmation","evidenceId":"outsider-1"}""")
                 })
        {
            var before = await banking.GetPaymentAsync(payment.PendingPaymentId);
            using var response = await PostAsync(client, outsider, payment.PendingPaymentId, action, body);

            response.StatusCode.Should().Be(HttpStatusCode.NotFound, "{0} must not reach another company's payment", action);
            (await banking.GetPaymentAsync(payment.PendingPaymentId)).Should().Be(before);
        }

        (await banking.GetBankTransactionsAsync(EntityId)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheOwningCompany_ListsAndDecidesItsPayments()
    {
        var banking = new InMemoryBankingService();
        await using var app = await CreateAppAsync(banking);
        var client = app.GetTestClient();
        var toApprove = await StartAsync(client, Owner);
        var toReject = await StartAsync(client, Owner);

        (await ListAsync(client, Checker)).Select(payment => payment.PendingPaymentId)
            .Should().BeEquivalentTo([toApprove.PendingPaymentId, toReject.PendingPaymentId]);

        using var remediated = await PostAsync(client, Checker, toApprove.PendingPaymentId, "currency-remediation", """{"currency":"EUR","reason":"Already recorded."}""");
        remediated.StatusCode.Should().Be(HttpStatusCode.Conflict, "the route reached the payment, whose currency is already recorded");
        using var approved = await PostAsync(client, Checker, toApprove.PendingPaymentId, "approve", """{"reviewNotes":"Matched to the invoice."}""");
        approved.StatusCode.Should().Be(HttpStatusCode.OK);
        using var evidence = await PostAsync(client, Checker, toApprove.PendingPaymentId, "bank-evidence", """{"evidenceType":"BankConfirmation","evidenceId":"bank-1"}""");
        evidence.StatusCode.Should().Be(HttpStatusCode.Created);
        using var rejected = await PostAsync(client, Checker, toReject.PendingPaymentId, "reject", """{"reason":"Duplicate."}""");
        rejected.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PaymentWithNoRecordedCompany_StaysReachableByEntityId()
    {
        var banking = new InMemoryBankingService();
        await using var app = await CreateAppAsync(banking);
        var client = app.GetTestClient();
        var payment = await StartAsync(client, new Session("maker", null, null));
        (await banking.GetPaymentAsync(payment.PendingPaymentId))!.CompanyId.Should().BeNull();

        (await ListAsync(client, Checker)).Should().ContainSingle();
        using var approved = await PostAsync(client, Checker, payment.PendingPaymentId, "approve", """{"reviewNotes":"Matched to the invoice."}""");
        approved.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<PendingPaymentDto> StartAsync(HttpClient client, Session session)
    {
        using var response = await client.SendAsync(Request(HttpMethod.Post, $"/api/banking/payments?entityId={EntityId:D}", session,
            """{"amount":2500,"effectiveDate":"2026-12-02","externalRef":"INV-77","currency":"USD","boundTenantId":"tenant-spoof","boundCompanyId":"company-spoof","tenantId":"tenant-spoof"}"""));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<PendingPaymentDto>(Json))!;
    }

    private static async Task<PendingPaymentDto[]> ListAsync(HttpClient client, Session session)
    {
        using var response = await client.SendAsync(Request(HttpMethod.Get, $"/api/banking/payments/pending?entityId={EntityId:D}", session));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<PendingPaymentDto[]>(Json))!;
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Session session, Guid paymentId, string action, string body)
        => client.SendAsync(Request(HttpMethod.Post, $"/api/banking/payments/{paymentId:D}/{action}?entityId={EntityId:D}", session, body));

    private static HttpRequestMessage Request(HttpMethod method, string path, Session session, string? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Test-User", session.User);
        if (session.Tenant is not null)
            request.Headers.Add("X-Test-Tenant", session.Tenant);
        if (session.Company is not null)
            request.Headers.Add("X-Test-Company", session.Company);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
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
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = context.Request.Headers["X-Test-Tenant"].ToString();
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = context.Request.Headers["X-Test-Company"].ToString();
            await next(context);
        });
        app.MapBankingEndpoints(Json);
        await app.StartAsync();
        return app;
    }

    private sealed record Session(string User, string? Tenant, string? Company);
}
