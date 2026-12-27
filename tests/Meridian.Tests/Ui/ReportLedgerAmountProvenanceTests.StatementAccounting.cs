using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class ReportLedgerAmountProvenanceTests
{
    // Preserve the real posted metadata, lines, amount and scope at the reporting boundary.
    internal static async Task VerifyStatementReportAsync(LedgerAmountScopeDto scope, LedgerJournalEntryRecord journal,
        string economicId, string batchId)
    {
        var organization = journal.Entry.Lines.Select(line => line.Dimensions?.OrganizationId).Distinct().Single();
        foreach (var line in journal.Entry.Lines)
        {
            line.Dimensions.Should().NotBeNull();
            line.Dimensions!.FundId.Should().Be(scope.FundProfileId);
            line.Dimensions.BookId.Should().Be(scope.LedgerBookId.ToString("D"));
        }
        organization.Should().NotBeNullOrWhiteSpace();
        using var fixture = new Fixture { Scope = scope, Basis = journal.AccountingBasis, OrganizationId = organization! };
        await fixture.CaptureAsync();
        var manifest = ControlManifest(fixture, "statement-interest", [journal]);
        var membership = FinancialDependencyProjection.Build(manifest);
        membership.Links.Should().Contain(link => link.From == new FinancialReferenceDto("FinancialTransaction", economicId));
        var source = manifest.AuthoritativeSource!;
        var original = source.LedgerPopulation!.PayloadJson;
        var authority = Substitute.For<IFinancialCorrectionAuthority>();
        authority.ReadAsync(Arg.Any<ReportingOutputManifest>(), Arg.Any<ReportAccessQueryContext>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FinancialCorrectionAuthorityDto(source.CheckpointHash, 1, "Open")));
        var service = ImpactReader([manifest], authority: authority);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(service);
        var deployment = Substitute.For<IReportingDeploymentReadinessService>();
        deployment.Evaluate().Returns(new ReportingDeploymentCapabilityDto(
            IsReady: true, DurableGovernance: true, DurableArtifacts: true, DurableReconciliationEvidence: true,
            DurableRuns: true, DurableScheduling: true, DurableDelivery: true, RecipientDestinationsConfigured: true,
            ClientDocumentsConfigured: true, MigrationsManaged: true, Components: [], BlockingReasons: []));
        builder.Services.AddSingleton(deployment);
        await using var app = builder.Build();
        var permission = UserPermission.ViewReporting;
        var company = scope.CompanyId;
        app.Use(async (http, next) =>
        {
            http.Items[LoginSessionMiddleware.CurrentUserKey] = "controller";
            http.Items[LoginSessionMiddleware.CurrentUserRoleKey] = UserRole.ReportingAnalyst;
            http.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            http.Items[LoginSessionMiddleware.CurrentTenantIdKey] = scope.TenantId;
            http.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            await next();
        });
        app.MapReportingIncomeComparisonEndpoints(Json);
        await app.StartAsync();
        using var client = app.GetTestClient();
        const string root = "/api/fund-structure/reporting/impact";
        var query = new FinancialDependencyRequestDto(manifest.RunId, new("FinancialTransaction", economicId));
        foreach (var key in new[] { query.Source, new FinancialReferenceDto("FinancialImportBatch", batchId) })
        {
            using var response = await client.PostAsJsonAsync(root + "/dependencies", query with { Source = key });
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var result = await response.Content.ReadFromJsonAsync(FinancialDependencyJsonContext.Default.FinancialDependencyResultDto);
            var target = result!.Runs.Should().ContainSingle().Which;
            target.Confidence.Should().Be("Exact");
            target.Links.Should().Contain(link => link.To.Kind == "Journal" && link.To.Id == journal.Entry.JournalEntryId.ToString("D"));
            target.Links.Should().Contain(link => link.To.Kind == "Amount");
        }

        var proposal = new FinancialCorrectionRequestDto(manifest.RunId, journal.Entry.JournalEntryId,
            "ReplaceAmount", 4.25m, "Revised interest advice");
        using var denied = await client.PostAsJsonAsync(root + "/simulations", proposal);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        permission = UserPermission.ManageReporting;
        using var preview = await client.PostAsJsonAsync(root + "/simulations", proposal);
        preview.StatusCode.Should().Be(HttpStatusCode.Created, await preview.Content.ReadAsStringAsync());
        var simulation = await preview.Content.ReadFromJsonAsync(FinancialCorrectionJsonContext.Default.FinancialCorrectionSimulationDto);
        simulation!.Status.Should().Be("Current");
        simulation.Result.Postings.Should().Contain(row => row.Debit == 4.25m);
        simulation.Result.Postings.Sum(row => row.Debit - row.Credit).Should().Be(0m);
        source.LedgerPopulation.PayloadJson.Should().Be(original);
        company = "foreign";
        using var crossCompany = await client.PostAsJsonAsync(root + "/dependencies", query);
        crossCompany.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
