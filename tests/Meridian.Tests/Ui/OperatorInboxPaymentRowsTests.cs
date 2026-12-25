using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Banking;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Ui;

/// <summary>
/// What the inbox says about bank payments waiting for approval: only the caller's company, who must
/// act, a stated amount or none, and never an empty list standing in for a failed read.
/// </summary>
public sealed class OperatorInboxPaymentRowsTests
{
    private const string Actor = "inbox-operator";
    private const string Tenant = "tenant-inbox";
    private const string Company = "company-inbox";
    private const UserPermission CanDecide = UserPermission.ViewDirectLending | UserPermission.ManageDirectLending;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task TwoPaymentsFromAnotherOperator_AreEachOneLinkAwayFromToday()
    {
        var banking = new InMemoryBankingService();
        var older = await StartAsync(banking, "maker");
        var newer = await StartAsync(banking, "maker", reference: null, amount: 1234.5m);

        var items = await PaymentsAsync(banking);

        items.Should().HaveCount(2).And.OnlyContain(item => item.Tone == OperatorWorkItemToneDto.Warning && item.Capabilities.CanAssign == false);
        var item = items.Single(candidate => candidate.WorkItemId == $"payment-approval-{older.PendingPaymentId:N}");
        item.Label.Should().Be("Payment waiting for approval: 2,500.00 USD");
        item.Detail.Should().Be("Effective 2 Dec 2026, reference INV-77. Started by maker.");
        item.Amount.Should().Be(new OperatorWorkItemAmountDto(2500m, "USD"));
        item.TargetRoute.Should().Be($"/accounting/approvals?entityId={older.EntityId:D}");
        item.Workspace.Should().Be("Accounting");
        item.FundAccountId.Should().BeNull("an opaque entity id is not claimed to be a fund account");
        items.Single(candidate => candidate != item).Should().Match<OperatorTriageItemDto>(candidate =>
            candidate.TargetRoute == $"/accounting/approvals?entityId={newer.EntityId:D}" && candidate.Detail.Contains("no reference"));

        await banking.ApprovePaymentAsync(older.PendingPaymentId, new ApprovePaymentRequest("reviewed", "checker"));
        await banking.RejectPaymentAsync(newer.PendingPaymentId, new RejectPaymentRequest("refused", "checker"));
        (await PaymentsAsync(banking)).Should().BeEmpty();
    }

    [Fact]
    public async Task OwnPayment_IsInformationForTheOperatorWhoStartedIt()
    {
        var banking = new InMemoryBankingService();
        await StartAsync(banking, Actor.ToUpperInvariant());

        var item = (await PaymentsAsync(banking)).Should().ContainSingle().Subject;

        item.Tone.Should().Be(OperatorWorkItemToneDto.Info, "it is not something they can approve");
        item.Label.Should().Be("Your payment is waiting for another approver: 2,500.00 USD");
        item.Detail.Should().Contain("another operator must approve it");
    }

    [Theory]
    [InlineData(UserPermission.ViewDirectLending, Tenant, Company)]
    [InlineData(UserPermission.ManageDirectLending, Tenant, Company)]
    [InlineData(CanDecide, Tenant, "company-other")]
    [InlineData(CanDecide, "tenant-other", Company)]
    public async Task Payment_IsWithheldWithoutBothPermissionsOrForAnotherCompany(UserPermission permissions, string tenant, string company)
    {
        var banking = new InMemoryBankingService();
        await StartAsync(banking, "maker");

        (await PaymentsAsync(banking, permissions, tenant, company)).Should().BeEmpty();
    }

    [Fact]
    public void MissingCurrency_IsSaid_AndGivesNoAmount()
    {
        var item = WorkstationEndpoints.BuildPaymentApprovalWorkItem(new PendingPaymentDto(Guid.NewGuid(), Guid.NewGuid(), 2500.0000m,
            new DateOnly(2026, 12, 2), "INV-77", null, PaymentApprovalStatus.Pending, null, null, DateTimeOffset.UtcNow, null,
            TenantId: Tenant, CompanyId: Company), startedByCaller: false);

        item.Label.Should().Be("Payment waiting for approval: 2,500.00, currency not recorded");
        item.Detail.Should().Contain("Who started it is not recorded.").And.Contain("cannot be approved until its currency is recorded");
        item.Amount.Should().BeNull();
    }

    [Fact]
    public void Amount_KeepsEveryDigit_WithoutStoragePadding()
    {
        static OperatorWorkItemDto Build(decimal amount) => WorkstationEndpoints.BuildPaymentApprovalWorkItem(new PendingPaymentDto(
            Guid.NewGuid(), Guid.NewGuid(), amount, new DateOnly(2026, 12, 2), new string('x', 500), null, PaymentApprovalStatus.Pending,
            null, null, DateTimeOffset.UtcNow, null, "USD"), startedByCaller: false);

        Build(2500.0000m).Amount!.ValueExact.Should().Be("2500");
        Build(10.0050m).Amount!.ValueExact.Should().Be("10.005");
        Build(10.0050m).Label.Should().EndWith("10.005 USD");
        Build(1m).Detail.Length.Should().BeLessThan(200, "a long reference is cut");
    }

    [Fact]
    public async Task PaymentsBeyondTheLimit_AreCountedInFull()
    {
        var banking = new InMemoryBankingService();
        await StartAsync(banking, Actor);
        for (var index = 0; index < WorkstationEndpoints.PaymentApprovalInboxLimit + 1; index++)
            await StartAsync(banking, "maker");

        var items = await PaymentsAsync(banking);

        items.Should().HaveCount(WorkstationEndpoints.PaymentApprovalInboxLimit + 1);
        var more = items.Should().ContainSingle(item => item.WorkItemId == "payment-approval-more").Subject;
        more.Label.Should().Be("2 more payments waiting for approval");
        more.Detail.Should().Be("12 payments are waiting; 10 are listed, those you can approve first. Decide those to see the rest.");
        more.Tone.Should().Be(OperatorWorkItemToneDto.Warning, "one of the rest can be approved by this operator");
        items.Should().NotContain(item => item.Label.StartsWith("Your payment"), "payments the operator can approve are listed first");
    }

    [Theory]
    [InlineData(0, "12 payments are waiting; 10 are listed. You started all of them, so another operator must approve them.")]
    [InlineData(1, "12 payments are waiting; 10 are listed, those you can approve first. You started the ones not listed, so another operator must approve them.")]
    public async Task UnlistedPaymentsTheCallerStarted_AreNotOfferedForDecision(int fromOthers, string expected)
    {
        var banking = new InMemoryBankingService();
        for (var index = 0; index < 12; index++)
            await StartAsync(banking, index < fromOthers ? "maker" : Actor);

        var more = (await PaymentsAsync(banking)).Should().ContainSingle(item => item.WorkItemId == "payment-approval-more").Subject;

        more.Label.Should().Be("2 more payments waiting for approval");
        more.Detail.Should().Be(expected);
        more.Tone.Should().Be(OperatorWorkItemToneDto.Info, "this operator can approve none of the rest");
    }

    [Fact]
    public async Task FailedRead_IsReported_NotShownAsAnEmptyQueue()
    {
        var banking = Substitute.For<IBankingService>();
        banking.GetPendingPaymentsForCompanyAsync(Tenant, Company, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("database unavailable"));

        var item = (await PaymentsAsync(banking)).Should().ContainSingle().Subject;

        item.WorkItemId.Should().Be("payment-approval-unavailable");
        item.Tone.Should().Be(OperatorWorkItemToneDto.Warning);
        item.Label.Should().Be("Pending payments could not be read");
        item.Detail.Should().Be("This is not evidence that none are waiting.").And.NotContain("database");
    }

    [Fact]
    public async Task PaymentsWithNoRecordedCompany_AreAnnouncedWithoutDetails()
    {
        var banking = new InMemoryBankingService();
        var unowned = await StartAsync(banking, "maker", tenant: null, company: null);
        await StartAsync(banking, "maker", tenant: null, company: null);

        var item = (await PaymentsAsync(banking)).Should().ContainSingle().Subject;

        item.WorkItemId.Should().Be("payment-approval-unattributed");
        item.Tone.Should().Be(OperatorWorkItemToneDto.Info);
        item.Label.Should().Be("Some payments are not listed here");
        item.Amount.Should().BeNull();
        item.TargetRoute.Should().Be("/accounting/approvals");
        JsonSerializer.Serialize(item, Json).Should().NotContain(unowned.EntityId.ToString("D")).And.NotContain(unowned.PendingPaymentId.ToString("D"))
            .And.NotContain("INV-77").And.NotContain("2,500").And.NotContain("maker");
    }

    private static Task<PendingPaymentDto> StartAsync(InMemoryBankingService banking, string startedBy, string? reference = "INV-77",
        decimal amount = 2500m, string? tenant = Tenant, string? company = Company)
        => banking.InitiatePaymentAsync(Guid.NewGuid(), new InitiatePaymentRequest(amount, new DateOnly(2026, 12, 2), reference, null, "USD")
        {
            BoundTenantId = tenant,
            BoundCompanyId = company,
            BoundInitiatedBy = startedBy
        });

    private static async Task<IReadOnlyList<OperatorTriageItemDto>> PaymentsAsync(IBankingService banking,
        UserPermission permissions = CanDecide, string tenant = Tenant, string company = Company)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(banking);
        builder.Services.AddRateLimiter(static options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
            static _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("inbox-payments")));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = Actor;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            await next();
        });
        app.UseRouting();
        app.UseRateLimiter();
        typeof(WorkstationEndpoints).GetMethod("MapOperatorTriageEndpoints", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [app.MapGroup("/api/workstation"), Json]);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var inbox = await client.GetFromJsonAsync<OperatorInboxTriageDto>("/api/workstation/operator/triage", Json);
        return inbox!.Items.Where(item => item.Kind == OperatorWorkItemKindDto.PaymentApproval).ToArray();
    }
}
