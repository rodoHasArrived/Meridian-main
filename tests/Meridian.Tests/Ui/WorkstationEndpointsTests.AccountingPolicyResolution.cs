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

    [Fact]
    public async Task AccountingPolicyComparisonEndpoint_WithoutLedgerPermission_ReturnsForbidden()
    {
        await using var app = await CreateAppAsync(
            RegisterAccountingPolicyService,
            currentUserPermissions: UserPermission.ViewTrades,
            mapLedgerApi: true);
        var client = app.GetTestClient();

        using var response = await client.GetAsync(
            $"{UiApiRoutes.LedgerAccountingPolicyComparison}?fundProfileId=fund-alpha&baselinePolicyId=p&baselineVersion=v1&candidateVersion=v2");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AccountingPolicyComparisonEndpoint_ComparesVersionsWithoutChangingPoliciesAndHidesOtherFunds()
    {
        await using var app = await CreateAppAsync(
            RegisterAccountingPolicyService,
            currentUserPermissions: UserPermission.ViewLedgerReports,
            currentUserCompanyId: null,
            mapLedgerApi: true);
        var policies = app.Services.GetRequiredService<IAccountingPolicyService>();
        await policies.CreatePolicyAsync(new CreateAccountingPolicyRequest(
            AccountingBasisKindDto.Gaap, "alpha-gaap", "v1", "Alpha GAAP", new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30), IsDefault: true,
            FundProfileId: "fund-alpha",
            RulePack: new AccountingPolicyRulePackDto("alpha.rules", "v1",
            [
                new AccountingPolicyRuleDto("alpha.fill", AccountingTreatmentKindDto.General, "v1", "execution.trade-fill"),
                new AccountingPolicyRuleDto("alpha.coupon", AccountingTreatmentKindDto.Accrual, "v1", "bond.coupon-receipt")
            ])));
        await policies.CreatePolicyAsync(new CreateAccountingPolicyRequest(
            AccountingBasisKindDto.Gaap, "alpha-gaap", "v2", "Alpha GAAP", new DateOnly(2026, 7, 1), IsDefault: true,
            FundProfileId: "fund-alpha",
            RulePack: new AccountingPolicyRulePackDto("alpha.rules", "v2",
            [
                new AccountingPolicyRuleDto("alpha.fill", AccountingTreatmentKindDto.General, "v2", "execution.trade-fill",
                    RequiresApproval: false, AllowsAutoPosting: true)
            ])));
        await policies.CreatePolicyAsync(new CreateAccountingPolicyRequest(
            AccountingBasisKindDto.Gaap, "beta-confidential", "v1", "Beta GAAP", new DateOnly(2026, 1, 1), IsDefault: true,
            FundProfileId: "fund-beta"));
        var before = await policies.ListPoliciesAsync();
        var client = app.GetTestClient();

        using var response = await client.GetAsync(
            $"{UiApiRoutes.LedgerAccountingPolicyComparison}?fundProfileId=fund-alpha&accountingBasis=Gaap&baselinePolicyId=alpha-gaap&baselineVersion=v1&candidateVersion=v2");
        using var otherFund = await client.GetAsync(
            $"{UiApiRoutes.LedgerAccountingPolicyComparison}?fundProfileId=fund-alpha&accountingBasis=Gaap&baselinePolicyId=alpha-gaap&baselineVersion=v1&candidatePolicyId=beta-confidential&candidateVersion=v1");
        using var missingVersion = await client.GetAsync(
            $"{UiApiRoutes.LedgerAccountingPolicyComparison}?fundProfileId=fund-alpha&baselinePolicyId=alpha-gaap");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var comparison = await response.Content.ReadFromJsonAsync<AccountingPolicyComparisonDto>(ServerJsonOptions);
        comparison!.Baseline.Version.Should().Be("v1");
        comparison.Candidate.Version.Should().Be("v2");
        comparison.Rules.Select(static r => (r.RuleId, r.Change)).Should().Equal(
            ("alpha.coupon", AccountingPolicyRuleChangeKindDto.Removed),
            ("alpha.fill", AccountingPolicyRuleChangeKindDto.Modified));
        comparison.Routing.Single(static r => r.SourceEventType == "execution.trade-fill").CandidateAuthorizesAutomaticPosting.Should().BeTrue();
        // v2 keeps one rule, so it becomes the pack's catch-all: coupons silently fall through to the
        // trade-fill rule. The comparison must surface that rather than report the coupon as unchanged.
        var coupon = comparison.Routing.Single(static r => r.SourceEventType == "bond.coupon-receipt");
        coupon.Change.Should().Be(AccountingPolicyRoutingChangeDto.Rerouted);
        coupon.Candidate.Basis.Should().Be(AccountingPolicyRuleSelectionBasisDto.SinglePackDefault);
        coupon.CandidateAuthorizesAutomaticPosting.Should().BeFalse("the catch-all never authorizes automatic posting");
        comparison.Findings.Select(static f => f.Code).Should().Contain(["automatic-posting-granted", "governance-relaxed", "routes-to-catch-all"]);

        otherFund.StatusCode.Should().Be(HttpStatusCode.NotFound, "another fund's policy must not be confirmed or compared");
        (await otherFund.Content.ReadAsStringAsync()).Should().NotContain("Beta GAAP");
        missingVersion.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await policies.ListPoliciesAsync()).Should().BeEquivalentTo(before, "comparison must not create, change or activate policies");
    }

    private static void RegisterAccountingPolicyService(IServiceCollection services)
        => services.AddSingleton<IAccountingPolicyService, AccountingPolicyService>();
}
