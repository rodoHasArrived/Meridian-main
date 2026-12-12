using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task AccountingPolicyResolutionEndpoints_WithoutLedgerPermission_ReturnForbidden()
    {
        await using var app = await CreateAppAsync(
            RegisterAccountingPolicyService,
            currentUserPermissions: UserPermission.ViewTrades,
            mapLedgerApi: true);
        var client = app.GetTestClient();

        using var list = await client.GetAsync($"{UiApiRoutes.LedgerAccountingPolicies}?fundProfileId=fund-alpha");
        using var explain = await client.GetAsync($"{UiApiRoutes.LedgerAccountingPolicyResolution}?fundProfileId=fund-alpha");

        list.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        explain.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AccountingPolicyResolutionEndpoint_RequiresAFundProfile()
    {
        await using var app = await CreateAppAsync(
            RegisterAccountingPolicyService,
            currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserCompanyId: null,
            mapLedgerApi: true);
        var client = app.GetTestClient();

        using var response = await client.GetAsync(UiApiRoutes.LedgerAccountingPolicyResolution);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AccountingPolicyResolutionEndpoint_ExplainsSelectionAndHidesOtherFundsPolicies()
    {
        await using var app = await CreateAppAsync(
            RegisterAccountingPolicyService,
            currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserCompanyId: null,
            mapLedgerApi: true);
        var policies = app.Services.GetRequiredService<IAccountingPolicyService>();
        await policies.CreatePolicyAsync(new CreateAccountingPolicyRequest(
            AccountingBasisKindDto.Gaap, "alpha-gaap", "v1", "Alpha GAAP", new DateOnly(2026, 1, 1), IsDefault: true,
            FundProfileId: "fund-alpha",
            RulePack: new AccountingPolicyRulePackDto("alpha.rules", "v1",
            [
                new AccountingPolicyRuleDto("alpha.purchase", AccountingTreatmentKindDto.General, "v1", "SecurityPurchase"),
                new AccountingPolicyRuleDto("alpha.fee", AccountingTreatmentKindDto.Expense, "v1", "ManagementFee")
            ])));
        await policies.CreatePolicyAsync(new CreateAccountingPolicyRequest(
            AccountingBasisKindDto.Gaap, "beta-confidential", "v1", "Beta GAAP", new DateOnly(2026, 1, 1), IsDefault: true,
            FundProfileId: "fund-beta"));
        var countBefore = (await policies.ListPoliciesAsync()).Count;
        var client = app.GetTestClient();

        using var response = await client.GetAsync(
            $"{UiApiRoutes.LedgerAccountingPolicyResolution}?fundProfileId=fund-alpha&accountingBasis=Gaap&effectiveDate=2026-03-31&sourceEventType=SecurityPurchase");
        using var list = await client.GetAsync($"{UiApiRoutes.LedgerAccountingPolicies}?fundProfileId=fund-alpha");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var report = await response.Content.ReadFromJsonAsync<AccountingPolicySelectionReportDto>(ServerJsonOptions);
        report!.Resolution.Outcome.Should().Be(AccountingPolicyResolutionOutcomeDto.Selected);
        report.Resolution.SelectedPolicyId.Should().Be("alpha-gaap");
        report.Resolution.Candidates.Should().NotContain(static c => c.PolicyId == "beta-confidential");
        report.RuleSelection!.Rule!.RuleId.Should().Be("alpha.purchase");
        report.RuleSelection.Basis.Should().Be(AccountingPolicyRuleSelectionBasisDto.SourceEventType);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var listed = await list.Content.ReadFromJsonAsync<List<AccountingPolicyDto>>(ServerJsonOptions);
        listed!.Should().Contain(static p => p.PolicyId == "alpha-gaap");
        listed.Should().NotContain(static p => p.PolicyId == "beta-confidential");
        (await policies.ListPoliciesAsync()).Should().HaveCount(countBefore, "inspection must not create or change policies");
    }

    private static void RegisterAccountingPolicyService(IServiceCollection services)
        => services.AddSingleton<IAccountingPolicyService, AccountingPolicyService>();
}
