using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task AccountingConfigurationRevisionEndpoints_WithoutLedgerPermission_ReturnForbidden()
    {
        await using var app = await CreateAppAsync(
            RegisterAccountingConfigurationServicesWithRevisions,
            currentUserPermissions: UserPermission.ViewTrades,
            mapLedgerApi: true);
        var client = app.GetTestClient();

        using var list = await client.GetAsync($"{UiApiRoutes.LedgerAccountingConfigurationRevisions}?fundProfileId=fund-alpha");
        using var impact = await client.PostAsJsonAsync(
            UiApiRoutes.LedgerAccountingConfigurationImpact,
            new AccountingConfigurationImpactRequestDto("fund-alpha", "browser-user"),
            ServerJsonOptions);

        list.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        impact.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AccountingConfigurationImpactEndpoint_ComparesDraftWithoutChangingConfiguration()
    {
        await using var app = await CreateAppAsync(
            RegisterAccountingConfigurationServicesWithRevisions,
            currentUserPermissions: UserPermission.ManageLedgerReports,
            currentUserCompanyId: null,
            mapLedgerApi: true);
        var client = app.GetTestClient();
        var store = app.Services.GetRequiredService<InMemoryAccountingConfigurationStore>();
        var auditStore = app.Services.GetRequiredService<IAccountingActionAuditStore>();
        // Seed an active configuration directly; activation itself needs AdminMaintenance.
        var active = new AccountingConfigurationWorkspaceDto(
            "fund-alpha", null, AccountingConfigurationStatusDto.Active, "v-active", DateTimeOffset.UnixEpoch,
            LedgerBooks: [],
            ChartOfAccounts:
            [
                new ChartOfAccountsNodeDto("cash", "Assets:Cash", "Cash", "Asset"),
                new ChartOfAccountsNodeDto("investments", "Assets:Investments", "Investments", "Asset"),
            ],
            JournalTemplates: [],
            PostingRules:
            [
                new PostingRuleDto("rule-purchase", "Purchase", "SecurityPurchase", "", RuleVersion: "v1",
                    Formulas: [new AccountingRuleFormulaDto("source", AccountingRuleFormulaKindDto.SourceAmount, 0m)],
                    GeneratedPostings:
                    [
                        new GeneratedPostingLineDto("dr", "Assets:Investments", AccountingTemplateLineSideDto.Debit, "source", 0m),
                        new GeneratedPostingLineDto("cr", "Assets:Cash", AccountingTemplateLineSideDto.Credit, "source", 0m),
                    ]),
            ],
            ValidationIssues: [],
            AuditTrail: []);
        await store.SaveAsync(active);
        await store.RetainRevisionAsync(AccountingConfigurationRevisions.Capture(
            active, AccountingConfigurationRevisionCaptureDto.Activation, DateTimeOffset.UnixEpoch));
        var auditBefore = (await auditStore.ListAsync("fund-alpha")).Count;

        using var response = await client.PostAsJsonAsync(
            UiApiRoutes.LedgerAccountingConfigurationImpact,
            new AccountingConfigurationImpactRequestDto(
                "fund-alpha",
                "spoofed-actor",
                AdditionalScenarios: [new RuleDryRunRequestDto("fund-alpha", "SecurityPurchase", 10_000m, "USD", new DateOnly(2026, 11, 30), "x")]),
            ServerJsonOptions);
        using var revisions = await client.GetAsync($"{UiApiRoutes.LedgerAccountingConfigurationRevisions}?fundProfileId=fund-alpha");
        using var revision = await client.GetAsync(
            UiApiRoutes.LedgerAccountingConfigurationRevision.Replace("{configurationVersion}", "v-active") + "?fundProfileId=fund-alpha");
        using var missing = await client.GetAsync(
            UiApiRoutes.LedgerAccountingConfigurationRevision.Replace("{configurationVersion}", "v-unknown") + "?fundProfileId=fund-alpha");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var impact = await response.Content.ReadFromJsonAsync<AccountingConfigurationImpactDto>(ServerJsonOptions);
        impact!.Baseline!.ConfigurationVersion.Should().Be("v-active");
        impact.AssessedBy.Should().NotBe("spoofed-actor");
        impact.CandidateMatchesBaseline.Should().BeTrue();
        impact.Scenarios.Should().ContainSingle().Which.Impact.Should().Be(AccountingScenarioImpactKindDto.Unchanged);

        revisions.StatusCode.Should().Be(HttpStatusCode.OK);
        (await revisions.Content.ReadFromJsonAsync<List<AccountingConfigurationRevisionSummaryDto>>(ServerJsonOptions))!
            .Should().ContainSingle().Which.ConfigurationVersion.Should().Be("v-active");
        revision.StatusCode.Should().Be(HttpStatusCode.OK);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await auditStore.ListAsync("fund-alpha")).Should().HaveCount(auditBefore);
        (await store.GetAsync("fund-alpha"))!.ConfigurationVersion.Should().Be("v-active");
    }

    private static void RegisterAccountingConfigurationServicesWithRevisions(IServiceCollection services)
    {
        services.AddSingleton<InMemoryAccountingConfigurationStore>();
        services.AddSingleton<IAccountingConfigurationStore>(sp => sp.GetRequiredService<InMemoryAccountingConfigurationStore>());
        services.AddSingleton<IAccountingConfigurationRevisionStore>(sp => sp.GetRequiredService<InMemoryAccountingConfigurationStore>());
        services.AddSingleton<IAccountingActionAuditStore, InMemoryAccountingActionAuditStore>();
        services.AddSingleton<IAccountingConfigurationService, AccountingConfigurationService>();
    }
}
