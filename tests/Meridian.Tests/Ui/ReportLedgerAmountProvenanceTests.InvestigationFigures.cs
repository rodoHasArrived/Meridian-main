using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace Meridian.Tests.Ui;

/// <summary>A report amount kept with an investigation: a restated report is never reported as unchanged.</summary>
public sealed partial class ReportLedgerAmountProvenanceTests
{
    [Fact]
    public async Task KeptReportFigure_IsUnchangedUntilARestatementReleases_AndIsWithheldWithoutReportAccess()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var permissions = UserPermission.ViewReporting | UserPermission.ViewLedgerReports;
        await using var app = await fixture.CreateAppAsync(permissions);
        var rows = await app.GetTestClient().GetFromJsonAsync<ReportLedgerAmountBindingDto[]>(fixture.AmountsRoute, Json);
        var source = rows!.Single(row => row.SubjectId == fixture.ReportSubject).AmountPassport!.Identity;

        var figure = await InvestigationFigures.CaptureAsync(Caller(app, permissions), source, CancellationToken.None);
        figure.ExactValue.Should().Be("100");
        var unchanged = await CheckAsync(app, permissions);
        unchanged.Status.Should().Be("Unchanged");
        unchanged.Detail.Should().Contain("revisions you can read", "a restatement this caller may not read is not listed");

        await using var restated = await fixture.CreateAppAsync(permissions, includeRestatement: true);
        var after = await CheckAsync(restated, permissions);
        after.Status.Should().Be("NotCheckable", "the restated figure could not be identified");
        after.Detail.Should().Contain("restated");
        after.CurrentValue.Should().BeNull();

        (await CheckAsync(app, UserPermission.ViewLedgerReports)).Status.Should().Be("NoLongerAvailable");

        // Altered retained evidence is reported as such, never as a change of currency.
        var retained = fixture.Manifest.AuthoritativeSource!;
        fixture.Manifest = fixture.Manifest with
        {
            AuthoritativeSource = retained with { LedgerPopulation = retained.LedgerPopulation! with { PayloadJson = "{}" } }
        };
        var broken = await CheckAsync(app, permissions);
        (broken.Status, broken.CurrentValue).Should().Be(("NotCheckable", (string?)null));
        broken.Detail.Should().Contain("could not state a verified amount").And.NotContain("currency");

        async Task<InvestigationFigureFreshnessDto> CheckAsync(WebApplication host, UserPermission permission) =>
            InvestigationFigures.Compare(figure, await InvestigationFigures.ReadCurrentAsync(Caller(host, permission), source, CancellationToken.None));

        HttpContext Caller(WebApplication host, UserPermission permission)
        {
            var context = new DefaultHttpContext { RequestServices = host.Services };
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "controller";
            context.Items[LoginSessionMiddleware.CurrentUserRoleKey] = UserRole.ReportingAnalyst;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = fixture.Scope.TenantId;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = fixture.Scope.CompanyId;
            return context;
        }
    }
}
